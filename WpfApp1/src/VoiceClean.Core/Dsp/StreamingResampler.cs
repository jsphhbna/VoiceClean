namespace VoiceClean.Core.Dsp;

/// <summary>
/// Pure C# zero-allocation streaming resampler using 4-point Catmull-Rom cubic interpolation.
/// - Same-rate zero-skew (e.g., 48 -> 48 kHz) uses a bit-exact passthrough copy.
/// - Strictly keeps fractional interpolation phase t in [0, 1) across chunk boundaries when downsampling.
/// - Applies a lightweight 6th-order Butterworth anti-aliasing / anti-imaging low-pass filter strictly
///   when inputRate != outputRate (cutoff ~0.42 * min(inputRate, outputRate)).
/// </summary>
public sealed class StreamingResampler
{
    public const double DefaultMaxSkew = 0.001; // +/- 1000 ppm (+/- 0.1%)
    private const double AntiAliasCutoffRatio = 0.42;

    // 6th-order Butterworth Q values (3 cascaded biquads; < 0.05% CPU, bypassed when rates match)
    private static readonly double[] Butterworth6Q = [0.5176380902050415, 0.7071067811865476, 1.9318516525781366];

    private readonly BiquadFilter _lp0 = new();
    private readonly BiquadFilter _lp1 = new();
    private readonly BiquadFilter _lp2 = new();
    private int _configuredInRate;
    private int _configuredOutRate;

    // 4-sample history window for cubic interpolation across chunk boundaries
    private float _s0;
    private float _s1;
    private float _s2;
    private float _s3;
    private int _historyCount;
    private double _fractionalPos;

    public double MaxSkew { get; set; } = DefaultMaxSkew;

    public void Reset()
    {
        _s0 = 0f;
        _s1 = 0f;
        _s2 = 0f;
        _s3 = 0f;
        _historyCount = 0;
        _fractionalPos = 0.0;
        _lp0.Reset();
        _lp1.Reset();
        _lp2.Reset();
    }

    /// <summary>
    /// Resamples mono float32 input from <paramref name="inputRate"/> to <paramref name="outputRate"/>.
    /// Positive <paramref name="driftSkew"/> consumes input slightly faster (draining an overfull buffer).
    /// Returns the number of output samples written.
    /// </summary>
    public int Process(
        ReadOnlySpan<float> input,
        Span<float> output,
        int inputRate,
        int outputRate,
        double driftSkew,
        out int inputConsumed)
    {
        if (inputRate <= 0 || outputRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputRate), "Sample rates must be positive.");
        }

        if (input.IsEmpty || output.IsEmpty)
        {
            inputConsumed = 0;
            return 0;
        }

        var clampedSkew = Math.Clamp(driftSkew, -MaxSkew, MaxSkew);

        // Bit-exact fast path when rates match and no drift correction is needed
        if (inputRate == outputRate && Math.Abs(clampedSkew) < 1e-9 && _historyCount == 0 && _fractionalPos == 0.0)
        {
            var count = Math.Min(input.Length, output.Length);
            input[..count].CopyTo(output[..count]);
            inputConsumed = count;
            return count;
        }

        EnsureFilterConfigured(inputRate, outputRate);
        var filterInput = inputRate > outputRate;
        var filterOutput = inputRate < outputRate;

        var step = ((double)inputRate / outputRate) * (1.0 + clampedSkew);
        var inIndex = 0;
        var outIndex = 0;

        while (outIndex < output.Length)
        {
            // Keep 4 history samples loaded before interpolating
            while (_historyCount < 4)
            {
                if (inIndex >= input.Length)
                {
                    inputConsumed = inIndex;
                    return outIndex;
                }

                var sample = input[inIndex++];
                PushSample(filterInput ? FilterSample(sample) : sample);
            }

            // Guarantee _fractionalPos is strictly in [0, 1) before CubicHermite evaluates.
            // On downsampling (step > 1) at chunk boundaries, return cleanly so the next chunk
            // supplies the skipped input samples instead of extrapolating at t >= 1.0.
            while (_fractionalPos >= 1.0)
            {
                if (inIndex >= input.Length)
                {
                    inputConsumed = inIndex;
                    return outIndex;
                }

                _fractionalPos -= 1.0;
                var sample = input[inIndex++];
                PushSample(filterInput ? FilterSample(sample) : sample);
            }

            var interpolated = CubicHermite(_s0, _s1, _s2, _s3, (float)_fractionalPos);
            output[outIndex++] = filterOutput ? FilterSample(interpolated) : interpolated;
            _fractionalPos += step;
        }

        inputConsumed = inIndex;
        return outIndex;
    }

    private void EnsureFilterConfigured(int inputRate, int outputRate)
    {
        if (inputRate == _configuredInRate && outputRate == _configuredOutRate)
        {
            return;
        }

        _configuredInRate = inputRate;
        _configuredOutRate = outputRate;

        if (inputRate == outputRate)
        {
            _lp0.SetBypass();
            _lp1.SetBypass();
            _lp2.SetBypass();
        }
        else
        {
            // Anti-aliasing runs at inputRate on downsample; anti-imaging runs at outputRate on upsample.
            var filterRate = Math.Max(inputRate, outputRate);
            var cutoffHz = Math.Min(inputRate, outputRate) * AntiAliasCutoffRatio;
            _lp0.ConfigureLowPass(filterRate, cutoffHz, Butterworth6Q[0]);
            _lp1.ConfigureLowPass(filterRate, cutoffHz, Butterworth6Q[1]);
            _lp2.ConfigureLowPass(filterRate, cutoffHz, Butterworth6Q[2]);
        }

        _lp0.Reset();
        _lp1.Reset();
        _lp2.Reset();
    }

    private float FilterSample(float x) => _lp2.ProcessSample(_lp1.ProcessSample(_lp0.ProcessSample(x)));

    private void PushSample(float sample)
    {
        if (_historyCount < 4)
        {
            switch (_historyCount)
            {
                case 0: _s0 = sample; break;
                case 1: _s1 = sample; break;
                case 2: _s2 = sample; break;
                case 3: _s3 = sample; break;
            }

            _historyCount++;
            return;
        }

        _s0 = _s1;
        _s1 = _s2;
        _s2 = _s3;
        _s3 = sample;
    }

    private static float CubicHermite(float y0, float y1, float y2, float y3, float t)
    {
        var c0 = y1;
        var c1 = 0.5f * (y2 - y0);
        var c2 = y0 - (2.5f * y1) + (2.0f * y2) - (0.5f * y3);
        var c3 = (0.5f * (y3 - y0)) + (1.5f * (y1 - y2));
        return (((((c3 * t) + c2) * t) + c1) * t) + c0;
    }
}
