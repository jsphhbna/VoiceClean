using SherpaOnnx;
using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Denoising;

/// <summary>
/// Streaming wrapper around verified org.k2fsa.sherpa.onnx 2.0.4 OnlineSpeechDenoiser.
/// Always uses NumThreads = 1 per pipeline and using-disposes every DenoisedAudio returned
/// by Run()/Flush() to prevent native memory leaks.
/// </summary>
public sealed class SherpaOnlineDenoiser : IDenoiser
{
    private readonly OnlineSpeechDenoiser _denoiser;
    private readonly float[] _inputScratch;
    private bool _disposed;

    public SherpaOnlineDenoiser(
        string modelPath,
        PerformanceTier tier,
        bool isGtcrn,
        int numThreads = 1,
        bool calibrateDelay = true,
        int? knownDelaySamples = null)
    {
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException($"ONNX denoiser model not found: {modelPath}", modelPath);
        }

        Tier = tier;
        ModelName = Path.GetFileName(modelPath);

        var modelConfig = new OfflineSpeechDenoiserModelConfig
        {
            NumThreads = Math.Max(1, numThreads),
            Debug = 0,
            Provider = "cpu",
        };

        if (isGtcrn)
        {
            modelConfig.Gtcrn = new OfflineSpeechDenoiserGtcrnModelConfig
            {
                Model = modelPath,
            };
        }
        else
        {
            modelConfig.Dpdfnet = new OfflineSpeechDenoiserDpdfNetModelConfig
            {
                Model = modelPath,
                // Keep AttenuationLimitDb at 0 (model default) so live Denoise Strength is driven
                // smoothly by the latency-aligned dry/wet blend instead of init-time model config.
                AttenuationLimitDb = 0f,
            };
        }

        var config = new OnlineSpeechDenoiserConfig
        {
            Model = modelConfig,
        };

        _denoiser = new OnlineSpeechDenoiser(config);
        SampleRate = _denoiser.SampleRate;
        FrameShiftInSamples = Math.Max(1, _denoiser.FrameShiftInSamples);
        _inputScratch = new float[FrameShiftInSamples];

        if (knownDelaySamples.HasValue)
        {
            AlgorithmicDelaySamples = Math.Max(0, knownDelaySamples.Value);
            CalibrationCorrelation = 1.0;
        }
        else if (calibrateDelay)
        {
            var (delaySamples, correlation) = CalibrateDelayInternal();
            AlgorithmicDelaySamples = delaySamples;
            CalibrationCorrelation = correlation;
            _denoiser.Reset();
        }
    }

    public string ModelName { get; }

    public PerformanceTier? Tier { get; }

    public int SampleRate { get; }

    public int FrameShiftInSamples { get; }

    public int AlgorithmicDelaySamples { get; private set; }

    public double CalibrationCorrelation { get; private set; }

    public int Process(ReadOnlySpan<float> inputFrame, Span<float> outputBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (inputFrame.IsEmpty || outputBuffer.IsEmpty)
        {
            return 0;
        }

        float[] toFeed;
        if (inputFrame.Length == _inputScratch.Length)
        {
            inputFrame.CopyTo(_inputScratch);
            toFeed = _inputScratch;
        }
        else
        {
            toFeed = inputFrame.ToArray();
        }

        // CRITICAL: DenoisedAudio exposes public Dispose() without implementing IDisposable in 2.0.4,
        // so use try/finally to release its native handle immediately on every frame!
        var result = _denoiser.Run(toFeed, SampleRate);
        try
        {
            var count = result.NumSamples;
            if (count <= 0)
            {
                return 0;
            }

            var samples = result.Samples;
            var toCopy = Math.Min(Math.Min(count, samples.Length), outputBuffer.Length);
            CopySanitized(samples.AsSpan(0, toCopy), outputBuffer[..toCopy]);
            return toCopy;
        }
        finally
        {
            result.Dispose();
        }
    }

    public int Flush(Span<float> outputBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var result = _denoiser.Flush();
        try
        {
            var count = result.NumSamples;
            if (count <= 0)
            {
                return 0;
            }

            var samples = result.Samples;
            var toCopy = Math.Min(Math.Min(count, samples.Length), outputBuffer.Length);
            CopySanitized(samples.AsSpan(0, toCopy), outputBuffer[..toCopy]);
            return toCopy;
        }
        finally
        {
            result.Dispose();
        }
    }

    private static void CopySanitized(ReadOnlySpan<float> src, Span<float> dst)
    {
        // Guard non-finite neural outputs (NaN/Inf -> 0) without hard-clamping so the
        // downstream 4 ms look-ahead limiter handles any > 0 dBFS overshoots smoothly.
        for (var i = 0; i < src.Length; i++)
        {
            var s = src[i];
            dst[i] = float.IsFinite(s) ? s : 0f;
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _denoiser.Reset();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _denoiser.Dispose();
    }

    /// <summary>
    /// Measures total concatenated input->output sample lag via normalized cross-correlation
    /// using an aperiodic speech-band linear chirp (180 -> 2400 Hz). Unlike periodic tones,
    /// a chirp produces a single sharp correlation peak without harmonic sidelobe aliasing.
    /// </summary>
    private (int LagSamples, double PeakCorrelation) CalibrateDelayInternal()
    {
        _denoiser.Reset();

        const double totalSec = 0.60;
        const double burstStartSec = 0.12;
        const double burstLenSec = 0.10;
        const double f0 = 180.0;
        const double f1 = 2400.0;

        var totalSamples = (int)(SampleRate * totalSec);
        var burstStart = (int)(SampleRate * burstStartSec);
        var burstLen = (int)(SampleRate * burstLenSec);

        var probe = new float[totalSamples];
        var k = (f1 - f0) / burstLenSec;
        for (var i = 0; i < burstLen; i++)
        {
            var t = (double)i / SampleRate;
            var window = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (burstLen - 1)));
            var phase = 2.0 * Math.PI * ((f0 * t) + (0.5 * k * t * t));
            probe[burstStart + i] = (float)(0.45 * window * Math.Sin(phase));
        }

        var output = new List<float>(totalSamples + (FrameShiftInSamples * 4));
        var chunkOut = new float[Math.Max(FrameShiftInSamples * 4, 4096)];

        for (var offset = 0; offset + FrameShiftInSamples <= probe.Length; offset += FrameShiftInSamples)
        {
            var produced = Process(probe.AsSpan(offset, FrameShiftInSamples), chunkOut);
            for (var i = 0; i < produced; i++)
            {
                output.Add(chunkOut[i]);
            }
        }

        var flushed = Flush(chunkOut);
        for (var i = 0; i < flushed; i++)
        {
            output.Add(chunkOut[i]);
        }

        if (output.Count < burstStart + burstLen)
        {
            return (0, 0.0);
        }

        var maxLag = Math.Min((int)(SampleRate * 0.12), output.Count - burstStart - burstLen);
        if (maxLag <= 0)
        {
            return (0, 0.0);
        }

        double refEnergy = 0.0;
        for (var i = 0; i < burstLen; i++)
        {
            var x = probe[burstStart + i];
            refEnergy += x * x;
        }

        var bestLag = 0;
        var bestCorr = -1.0;

        for (var lag = 0; lag <= maxLag; lag++)
        {
            double dot = 0.0;
            double outEnergy = 0.0;
            for (var i = 0; i < burstLen; i++)
            {
                var x = probe[burstStart + i];
                var y = output[burstStart + lag + i];
                dot += x * y;
                outEnergy += y * y;
            }

            var denom = Math.Sqrt(refEnergy * outEnergy);
            var corr = denom > 1e-9 ? dot / denom : 0.0;
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        // Fall back to envelope lag if a model alters carrier phase heavily
        if (bestCorr < 0.30)
        {
            double refEnvEnergy = 0.0;
            for (var i = 0; i < burstLen; i++)
            {
                var ax = Math.Abs(probe[burstStart + i]);
                refEnvEnergy += ax * ax;
            }

            var envLag = 0;
            var envCorr = -1.0;
            for (var lag = 0; lag <= maxLag; lag++)
            {
                double dot = 0.0;
                double outEnvEnergy = 0.0;
                for (var i = 0; i < burstLen; i++)
                {
                    var ax = Math.Abs(probe[burstStart + i]);
                    var ay = Math.Abs(output[burstStart + lag + i]);
                    dot += ax * ay;
                    outEnvEnergy += ay * ay;
                }

                var denom = Math.Sqrt(refEnvEnergy * outEnvEnergy);
                var corr = denom > 1e-9 ? dot / denom : 0.0;
                if (corr > envCorr)
                {
                    envCorr = corr;
                    envLag = lag;
                }
            }

            if (envCorr > bestCorr)
            {
                bestLag = envLag;
                bestCorr = envCorr;
            }
        }

        return bestCorr >= 0.25 ? (bestLag, bestCorr) : (0, bestCorr);
    }
}
