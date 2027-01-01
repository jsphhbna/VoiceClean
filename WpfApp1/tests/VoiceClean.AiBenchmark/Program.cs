using System.Diagnostics;
using VoiceClean.Audio.Denoising;
using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;

// Milestone 2 real-hardware benchmark on this i5-8250U:
// Tests all 3 downloaded ONNX models (Low CPU / Balanced / High) for:
//  - Load validity, exact SampleRate, FrameShiftInSamples, calibrated AlgorithmicDelaySamples
//  - Single-stream (1 thread, NumThreads=1) & concurrent dual-stream (2 worker threads, NumThreads=1 each)
//  - Mean/P95 hop time, RTF, CPU %, RAM working set, and native leak stability (RSS across iterations)
//  - Estimated isolated software latency (M1 baseline 28.1 ms + FIFO + algorithmic delay + mean hop)

const double M1PassthroughBaselineMs = 28.1;
const int BenchmarkSeconds = 6;

var manager = new ModelManager();
Console.WriteLine($"Models directory: {manager.ModelsDirectory}");
Console.WriteLine($"CPU LPs: {Environment.ProcessorCount}, OS: {Environment.OSVersion}\n");

PerformanceTier[] tiers = [PerformanceTier.LowCpu, PerformanceTier.Balanced, PerformanceTier.High];

// Generate 6 seconds of realistic 48 kHz voiced speech-band signal + broadband noise
var input48k = GenerateNoisySpeech48k(BenchmarkSeconds);

foreach (var tier in tiers)
{
    var desc = ModelManager.Models[tier];
    var path = manager.GetModelPath(tier);
    Console.WriteLine($"=== {desc.DisplayName} ({desc.FileName}) ===");
    if (!File.Exists(path))
    {
        Console.WriteLine("  MISSING FILE — skipped.\n");
        continue;
    }

    var rssBeforeLoadMb = GetWorkingSetMb();
    SherpaOnlineDenoiser? probe;
    try
    {
        probe = (SherpaOnlineDenoiser)manager.CreateDenoiser(tier, numThreads: 1, calibrateDelay: true);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  LOAD FAILED: {ex.Message}\n");
        continue;
    }

    using (probe)
    {
        var rssLoadedMb = GetWorkingSetMb();
        var hopMs = (probe.FrameShiftInSamples * 1000.0) / probe.SampleRate;
        var delayMs = (probe.AlgorithmicDelaySamples * 1000.0) / probe.SampleRate;
        var speechCheck = VerifyDelayOnRealSpeech(probe, Path.Combine(manager.ModelsDirectory, "speech_with_noise.wav"));
        Console.WriteLine($"  Loaded OK | Rate={probe.SampleRate} Hz | FrameShift={probe.FrameShiftInSamples} smp ({hopMs:F2} ms) "
            + $"| Delay={probe.AlgorithmicDelaySamples} smp ({delayMs:F2} ms) | SpeechVerify={speechCheck} "
            + $"| LoadDeltaRAM={(rssLoadedMb - rssBeforeLoadMb):F1} MB (WS={rssLoadedMb:F1} MB)");

        // Single-stream benchmark
        var single = RunStreamBenchmark(probe, input48k);
        var estTotalSingleMs = M1PassthroughBaselineMs + hopMs + delayMs + single.MeanHopMs;
        Console.WriteLine($"  [1-Stream] MeanHop={single.MeanHopMs:F3} ms | P95Hop={single.P95HopMs:F3} ms (budget {hopMs:F2} ms) "
            + $"| MeanRTF={single.MeanRtf:F3} | P95RTF={single.P95Rtf:F3} | CPU={single.CpuPct:F1}% | WS={single.EndRssMb:F1} MB "
            + $"| RSSDrift={single.RssDriftMb:+0.0;-0.0;0.0} MB | EstPipelineLat={estTotalSingleMs:F1} ms");
    }

    // Concurrent dual-stream benchmark (2 independent worker threads, NumThreads=1 each)
    var proc = Process.GetCurrentProcess();
    using var outDenoiser = (SherpaOnlineDenoiser)manager.CreateDenoiser(tier, numThreads: 1, calibrateDelay: false);
    using var inDenoiser = (SherpaOnlineDenoiser)manager.CreateDenoiser(tier, numThreads: 1, calibrateDelay: false);

    // Quick warm-up frame
    WarmUp(outDenoiser);
    WarmUp(inDenoiser);

    var cpuStart = proc.TotalProcessorTime;
    var wallStart = Stopwatch.GetTimestamp();
    var wsStart = GetWorkingSetMb();

    StreamBenchResult? resOut = null;
    StreamBenchResult? resIn = null;

    var tOut = new Thread(() => resOut = RunStreamBenchmark(outDenoiser, input48k)) { Priority = ThreadPriority.AboveNormal };
    var tIn = new Thread(() => resIn = RunStreamBenchmark(inDenoiser, input48k)) { Priority = ThreadPriority.AboveNormal };
    tOut.Start();
    tIn.Start();
    tOut.Join();
    tIn.Join();

    var wallSec = Stopwatch.GetElapsedTime(wallStart).TotalSeconds;
    var cpuSec = (proc.TotalProcessorTime - cpuStart).TotalSeconds;
    var totalCpuPct = (cpuSec / (wallSec * Environment.ProcessorCount)) * 100.0;
    var wsEnd = GetWorkingSetMb();
    var worstMeanRtf = Math.Max(resOut!.MeanRtf, resIn!.MeanRtf);
    var worstP95Rtf = Math.Max(resOut.P95Rtf, resIn.P95Rtf);
    var hopBudgetMs = (outDenoiser.FrameShiftInSamples * 1000.0) / outDenoiser.SampleRate;
    var verdict = worstMeanRtf >= 0.85 ? "OVERLOAD RISK" : worstP95Rtf >= 0.85 ? "HEADROOM TIGHT" : "PASS";

    Console.WriteLine($"  [2-Stream] OutRTF={resOut.MeanRtf:F3} (p95 {resOut.P95Rtf:F3}) | InRTF={resIn.MeanRtf:F3} (p95 {resIn.P95Rtf:F3}) "
        + $"| WorstMeanHop={Math.Max(resOut.MeanHopMs, resIn.MeanHopMs):F3} ms / {hopBudgetMs:F2} ms "
        + $"| EstLiveCPU={((resOut.MeanRtf + resIn.MeanRtf) * 12.5):F1}% (sat-loop {totalCpuPct:F1}%) "
        + $"| WS={wsEnd:F1} MB (delta {(wsEnd - wsStart):+0.0;-0.0;0.0} MB) | Verdict={verdict}\n");
}

return 0;

static string VerifyDelayOnRealSpeech(SherpaOnlineDenoiser denoiser, string wavPath)
{
    if (!File.Exists(wavPath))
    {
        return "SKIPPED (no wav)";
    }

    var bytes = File.ReadAllBytes(wavPath);
    var wavRate = BitConverter.ToInt32(bytes, 24);
    var dataIdx = 12;
    while (dataIdx < bytes.Length - 8 && System.Text.Encoding.ASCII.GetString(bytes, dataIdx, 4) != "data")
    {
        dataIdx += 8 + BitConverter.ToInt32(bytes, dataIdx + 4);
    }

    var dataLen = BitConverter.ToInt32(bytes, dataIdx + 4);
    var wav16k = new float[dataLen / 2];
    for (var i = 0; i < wav16k.Length; i++)
    {
        wav16k[i] = BitConverter.ToInt16(bytes, dataIdx + 8 + (i * 2)) / 32768f;
    }

    var rs = new StreamingResampler();
    var probe = new float[(int)(wav16k.Length * ((double)denoiser.SampleRate / wavRate)) + 64];
    var n = rs.Process(wav16k, probe, wavRate, denoiser.SampleRate, 0.0, out _);
    probe = probe[..n];

    denoiser.Reset();
    var outList = new List<float>(n + 4096);
    var buf = new float[Math.Max(4096, denoiser.FrameShiftInSamples * 4)];
    for (var off = 0; off + denoiser.FrameShiftInSamples <= probe.Length; off += denoiser.FrameShiftInSamples)
    {
        var got = denoiser.Process(probe.AsSpan(off, denoiser.FrameShiftInSamples), buf);
        for (var i = 0; i < got; i++) outList.Add(buf[i]);
    }

    var fl = denoiser.Flush(buf);
    for (var i = 0; i < fl; i++) outList.Add(buf[i]);
    denoiser.Reset();

    var start = denoiser.SampleRate / 10;
    var win = Math.Min(denoiser.SampleRate, Math.Min(probe.Length, outList.Count) - start - (denoiser.SampleRate / 10));
    var maxLag = denoiser.SampleRate / 10;
    double refE = 0, refEnvE = 0;
    for (var i = 0; i < win; i++)
    {
        var x = probe[start + i];
        refE += x * x;
        refEnvE += Math.Abs(x) * Math.Abs(x);
    }

    int wavLag = 0, envLag = 0;
    double wavCorr = -2, envCorr = -2;
    for (var lag = 0; lag < maxLag; lag++)
    {
        double dw = 0, ow = 0, de = 0, oe = 0;
        for (var i = 0; i < win; i++)
        {
            var x = probe[start + i];
            var y = outList[start + lag + i];
            dw += x * y;
            ow += y * y;
            var ax = Math.Abs(x);
            var ay = Math.Abs(y);
            de += ax * ay;
            oe += ay * ay;
        }

        var cw = dw / Math.Sqrt((refE * ow) + 1e-12);
        var ce = de / Math.Sqrt((refEnvE * oe) + 1e-12);
        if (cw > wavCorr) { wavCorr = cw; wavLag = lag; }
        if (ce > envCorr) { envCorr = ce; envLag = lag; }
    }

    var matches = wavLag == denoiser.AlgorithmicDelaySamples && envLag == denoiser.AlgorithmicDelaySamples && wavCorr > 0.0;
    // Verify 0.95 wet / 0.05 dry blend preserves high positive correlation (no polarity-inversion comb filtering)
    double blendDot = 0, blendOutE = 0;
    for (var i = 0; i < win; i++)
    {
        var dry = probe[start + i];
        var wet = outList[start + denoiser.AlgorithmicDelaySamples + i];
        var mixed = (0.05 * dry) + (0.95 * wet);
        blendDot += dry * mixed;
        blendOutE += mixed * mixed;
    }

    var blendCorr = blendDot / Math.Sqrt((refE * blendOutE) + 1e-12);
    return $"{(matches ? "MATCH" : "DRIFT")} wav={wavLag}(r={wavCorr:+0.000;-0.000})/env={envLag}(r={envCorr:F3})/blend95={blendCorr:+0.000;-0.000}";
}

static void WarmUp(SherpaOnlineDenoiser d)
{
    var zeros = new float[d.FrameShiftInSamples];
    var outBuf = new float[d.FrameShiftInSamples * 4];
    _ = d.Process(zeros, outBuf);
    d.Reset();
}

static StreamBenchResult RunStreamBenchmark(SherpaOnlineDenoiser denoiser, float[] input48k)
{
    var modelRate = denoiser.SampleRate;
    var frameSize = denoiser.FrameShiftInSamples;
    var hopBudgetMs = (frameSize * 1000.0) / modelRate;

    var inResampler = new StreamingResampler();
    var outResampler = new StreamingResampler();
    var hpf = new BiquadFilter();
    hpf.ConfigureHighPass(modelRate, 85.0);
    var fifo = new FifoFrameAccumulator(16_384, frameSize);
    var dryDelay = new DelayLine(12_000, denoiser.AlgorithmicDelaySamples);
    var dryRing = new SpscRingBuffer(16_384);
    var xf = new Crossfader();
    xf.Configure(modelRate, 10.0);
    xf.SnapTo(true);
    var clarity = new VoiceClarityChain();
    clarity.Configure(modelRate, 0.5f);

    var chunk48k = 480; // 10 ms WASAPI chunk
    var modelIn = new float[4096];
    var frame = new float[frameSize];
    var dryDelayed = new float[frameSize];
    var dryAligned = new float[frameSize * 4];
    var wet = new float[frameSize * 4];
    var out48k = new float[8192];
    var stereo = new float[16_384];

    var hopTimesMs = new List<double>(1000);
    var proc = Process.GetCurrentProcess();
    var cpuStart = proc.TotalProcessorTime;
    var wallStart = Stopwatch.GetTimestamp();
    var wsStart = GetWorkingSetMb();

    for (var offset = 0; offset + chunk48k <= input48k.Length; offset += chunk48k)
    {
        var tHopStart = Stopwatch.GetTimestamp();

        var mCount = inResampler.Process(input48k.AsSpan(offset, chunk48k), modelIn, 48_000, modelRate, 0.0, out _);
        if (mCount <= 0) continue;

        var mSpan = modelIn.AsSpan(0, mCount);
        hpf.ProcessInPlace(mSpan);
        fifo.Push(mSpan);

        while (fifo.TryPopFrame(frame))
        {
            dryDelay.ProcessBlock(frame, dryDelayed);
            dryRing.Write(dryDelayed);

            var t0 = Stopwatch.GetTimestamp();
            var wetCount = denoiser.Process(frame, wet);
            var hopMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            if (wetCount > 0)
            {
                var wetSpan = wet.AsSpan(0, wetCount);
                dryRing.Read(dryAligned.AsSpan(0, wetCount));
                xf.BlendInPlace(dryAligned.AsSpan(0, wetCount), wetSpan, 0.65f);
                clarity.ProcessInPlace(wetSpan, 0.5f);
                var oCount = outResampler.Process(wetSpan, out48k, modelRate, 48_000, 0.0, out _);
                _ = ChannelTools.ExpandMonoToDualMonoStereo(out48k.AsSpan(0, oCount), stereo);
            }

            hopTimesMs.Add(hopMs);
        }

        _ = tHopStart;
    }

    var wallSec = Stopwatch.GetElapsedTime(wallStart).TotalSeconds;
    var cpuSec = (proc.TotalProcessorTime - cpuStart).TotalSeconds;
    var cpuPct = (cpuSec / (wallSec * Environment.ProcessorCount)) * 100.0;
    var wsEnd = GetWorkingSetMb();

    hopTimesMs.Sort();
    var meanHop = hopTimesMs.Count > 0 ? hopTimesMs.Average() : 0.0;
    var p95Hop = hopTimesMs.Count > 0 ? hopTimesMs[(int)(hopTimesMs.Count * 0.95)] : 0.0;

    return new StreamBenchResult(
        MeanHopMs: meanHop,
        P95HopMs: p95Hop,
        MeanRtf: meanHop / hopBudgetMs,
        P95Rtf: p95Hop / hopBudgetMs,
        CpuPct: cpuPct,
        EndRssMb: wsEnd,
        RssDriftMb: wsEnd - wsStart);
}

static float[] GenerateNoisySpeech48k(int seconds)
{
    var rng = new Random(42);
    var samples = new float[seconds * 48_000];
    for (var i = 0; i < samples.Length; i++)
    {
        var t = (double)i / 48_000.0;
        var env = (Math.Sin(2.0 * Math.PI * 2.5 * t) > -0.2) ? 1.0 : 0.05;
        var voice = 0.25 * env * (
            0.5 * Math.Sin(2.0 * Math.PI * 180.0 * t)
            + 0.3 * Math.Sin(2.0 * Math.PI * 540.0 * t)
            + 0.2 * Math.Sin(2.0 * Math.PI * 1620.0 * t));
        var noise = 0.06 * ((rng.NextDouble() * 2.0) - 1.0);
        samples[i] = (float)(voice + noise);
    }

    return samples;
}

static double GetWorkingSetMb()
{
    using var p = Process.GetCurrentProcess();
    return p.WorkingSet64 / (1024.0 * 1024.0);
}

sealed record StreamBenchResult(
    double MeanHopMs,
    double P95HopMs,
    double MeanRtf,
    double P95Rtf,
    double CpuPct,
    double EndRssMb,
    double RssDriftMb);
