using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Audio.Devices;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;

// Silent Milestone 1 live virtual-cable verification harness.
// Uses ONLY VB-CABLE and Hi-Fi Cable (never modifies Windows defaults or plays to physical speakers).

var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
var cableCheck = DeviceCatalog.CheckVirtualCables(endpoints);

Console.WriteLine($"VirtualCableCheck: {cableCheck.Status} — {cableCheck.Message}");
if (cableCheck.Status != VirtualCableStatus.Ready)
{
    Console.Error.WriteLine("Aborting live loopback probe: virtual cables are not ready.");
    return 1;
}

var vbIn = cableCheck.VbCableInput!;
var vbOut = cableCheck.VbCableOutput!;
var hfIn = cableCheck.HiFiCableInput!;
var hfOut = cableCheck.HiFiCableOutput!;

Console.WriteLine($"VB-CABLE Input : {vbIn.FriendlyName} ({vbIn.SampleRate} Hz, {vbIn.Channels}ch, {vbIn.BitsPerSample}-bit)");
Console.WriteLine($"VB-CABLE Output: {vbOut.FriendlyName} ({vbOut.SampleRate} Hz, {vbOut.Channels}ch, {vbOut.BitsPerSample}-bit)");
Console.WriteLine($"Hi-Fi Input    : {hfIn.FriendlyName} ({hfIn.SampleRate} Hz, {hfIn.Channels}ch, {hfIn.BitsPerSample}-bit)");
Console.WriteLine($"Hi-Fi Output   : {hfOut.FriendlyName} ({hfOut.SampleRate} Hz, {hfOut.Channels}ch, {hfOut.BitsPerSample}-bit)");

// 1. Verify loop guard blocks virtual endpoint when RequirePhysicalCapture = true
try
{
    await using var guarded = new AudioPipeline(new PipelineOptions(
        Name: "GuardTest",
        CaptureDeviceId: vbOut.Id,
        RenderDeviceId: vbIn.Id,
        RequirePhysicalCapture: true,
        RequirePhysicalRender: false));
    await guarded.StartAsync();
    Console.Error.WriteLine("FAIL: Loop guard did not block virtual capture endpoint!");
    return 2;
}
catch (InvalidOperationException ex)
{
    Console.WriteLine($"PASS LoopGuard: {ex.Message}");
}

// 2. Measure bare virtual cable transit latency (VB-CABLE Input -> VB-CABLE Output)
var bareVbMs = await MeasureCableLatencyAsync(vbIn.Id, vbOut.Id, "VB-CABLE bare");
var bareHfMs = await MeasureCableLatencyAsync(hfIn.Id, hfOut.Id, "Hi-Fi Cable bare");

// 3. Measure full AudioPipeline passthrough latency (VB-CABLE Input -> VB-CABLE Output -> AudioPipeline -> Hi-Fi Cable Input -> Hi-Fi Cable Output)
await using var pipeline = new AudioPipeline(new PipelineOptions(
    Name: "M1-Passthrough",
    CaptureDeviceId: vbOut.Id,
    RenderDeviceId: hfIn.Id,
    RequirePhysicalCapture: false,
    RequirePhysicalRender: false,
    BufferMilliseconds: 10,
    RenderTargetPrefillMs: 12,
    AllowSameVirtualCableForLoopbackTest: true));

await pipeline.StartAsync();
await Task.Delay(350); // let worker + ring prefill stabilize

var fullChainMs = await MeasureCableLatencyAsync(vbIn.Id, hfOut.Id, "Full chain w/ AudioPipeline", checkDualMono: true);

if (bareVbMs.HasValue && bareHfMs.HasValue && fullChainMs.HasValue)
{
    var estimatedPipelineMs = fullChainMs.Value - bareVbMs.Value - bareHfMs.Value;
    Console.WriteLine($"\nEstimated isolated AudioPipeline software latency: {estimatedPipelineMs:F1} ms "
        + $"(Full {fullChainMs.Value:F1} - VB {bareVbMs.Value:F1} - HiFi {bareHfMs.Value:F1})");
}

// 4. Short 10-second steady-state stability check
Console.WriteLine("\nRunning 10-second steady-state passthrough stability check...");
var proc = Process.GetCurrentProcess();
var cpuStart = proc.TotalProcessorTime;
var wallStart = Stopwatch.GetTimestamp();
var startUnderruns = pipeline.Metrics.RenderUnderruns;
var startOverflows = pipeline.Metrics.CaptureOverflows;

await Task.Delay(10_000);

var wallSec = Stopwatch.GetElapsedTime(wallStart).TotalSeconds;
var cpuSec = (proc.TotalProcessorTime - cpuStart).TotalSeconds;
var cpuPct = (cpuSec / (wallSec * Environment.ProcessorCount)) * 100.0;
var deltaUnderruns = pipeline.Metrics.RenderUnderruns - startUnderruns;
var deltaOverflows = pipeline.Metrics.CaptureOverflows - startOverflows;

Console.WriteLine($"Steady-state (10s): CPU={cpuPct:F2}% (of {Environment.ProcessorCount} LPs), "
    + $"Overflows={deltaOverflows}, Underruns={deltaUnderruns}, "
    + $"DriftSkew={pipeline.Metrics.DriftSkewPpm:F1} ppm, "
    + $"CapFill={pipeline.Metrics.CaptureFillRatio:P1}, RenFill={pipeline.Metrics.RenderFillRatio:P1}, "
    + $"LastProcMs={pipeline.Metrics.LastProcessingMs:F3} ms, Frames={pipeline.Metrics.FramesProcessed}");

// 5. Measure non-blocking async dispose time
var disposeSw = Stopwatch.StartNew();
await pipeline.StopAsync();
disposeSw.Stop();
Console.WriteLine($"Async Stop+DisposeAsync completed in {disposeSw.ElapsedMilliseconds} ms.");

return 0;

static async Task<double?> MeasureCableLatencyAsync(
    string renderId,
    string captureId,
    string label,
    bool checkDualMono = false)
{
    using var enumerator = new MMDeviceEnumerator();
    using var renderDev = enumerator.GetDevice(renderId);
    using var captureDev = enumerator.GetDevice(captureId);

    await using var player = await new WasapiPlayerBuilder()
        .WithDevice(renderDev)
        .WithSharedMode()
        .WithEventSync()
        .WithLatency(10)
        .WithMmcssThreadPriority("Pro Audio")
        .BuildAsync();

    await using var recorder = await new WasapiRecorderBuilder()
        .WithDevice(captureDev)
        .WithSharedMode()
        .WithEventSync()
        .WithBufferLength(10)
        .WithMmcssThreadPriority("Pro Audio")
        .BuildAsync();

    var capFmt = WaveFormatHelper.GetSampleFormatKind(recorder.WaveFormat);
    var capCh = recorder.WaveFormat.Channels;
    var renFmt = player.DeviceMixFormat;
    var renWaveFmt = player.IsFormatSupported(WaveFormat.CreateIeeeFloatWaveFormat(renFmt.SampleRate, renFmt.Channels))
        ? WaveFormat.CreateIeeeFloatWaveFormat(renFmt.SampleRate, renFmt.Channels)
        : renFmt;

    var provider = new ImpulseWaveProvider(renWaveFmt, WaveFormatHelper.GetSampleFormatKind(renWaveFmt));
    player.Init(provider);
    recorder.StartRecording();
    player.Play();
    await Task.Delay(150);

    var samples = new List<double>();
    for (var trial = 0; trial < 3; trial++)
    {
        var tDetected = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        long injectedTicks = 0;
        var maxLrDiff = 0.0f;

        CaptureDataAvailableHandler handler = (buffer, flags, _, _) =>
        {
            if (flags.HasFlag(AudioClientBufferFlags.Silent) || Volatile.Read(ref injectedTicks) == 0)
            {
                return;
            }

            if (tDetected.Task.IsCompleted)
            {
                return;
            }

            var frames = buffer.Length / (ChannelTools.GetBytesPerSample(capFmt) * capCh);
            var mono = new float[frames];
            ChannelTools.NormalizeAndDownmixToMono(buffer, capFmt, capCh, false, mono, out _);

            if (checkDualMono && capCh >= 2 && capFmt == SampleFormatKind.IeeeFloat32)
            {
                var flt = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer);
                for (var f = 0; f < frames; f++)
                {
                    var d = MathF.Abs(flt[f * capCh] - flt[(f * capCh) + 1]);
                    if (d > maxLrDiff) maxLrDiff = d;
                }
            }

            for (var i = 0; i < frames; i++)
            {
                if (MathF.Abs(mono[i]) > 0.25f)
                {
                    var detectTicks = Stopwatch.GetTimestamp();
                    var ms = Stopwatch.GetElapsedTime(Volatile.Read(ref injectedTicks), detectTicks).TotalMilliseconds;
                    // Subtract offset from end-of-buffer vs sample i
                    ms -= ((frames - i) * 1000.0) / recorder.WaveFormat.SampleRate;
                    tDetected.TrySetResult(Math.Max(0.0, ms));
                    return;
                }
            }
        };

        recorder.DataAvailable += handler;

        // Fire impulse on next player pull
        provider.Arm(() => Volatile.Write(ref injectedTicks, Stopwatch.GetTimestamp()));

        var completed = await Task.WhenAny(tDetected.Task, Task.Delay(600));
        recorder.DataAvailable -= handler;

        if (completed == tDetected.Task)
        {
            var ms = await tDetected.Task;
            samples.Add(ms);
            if (checkDualMono && trial == 0)
            {
                Console.WriteLine($"  [{label}] Dual-mono max(|L-R|) = {maxLrDiff:E2}");
            }
        }
        else
        {
            Console.WriteLine($"  [{label}] Trial {trial + 1} timed out waiting for impulse.");
        }

        await Task.Delay(120);
    }

    recorder.StopRecording();
    player.Stop();

    if (samples.Count == 0)
    {
        Console.WriteLine($"FAIL [{label}]: no impulse detected.");
        return null;
    }

    var median = samples.OrderBy(x => x).ElementAt(samples.Count / 2);
    Console.WriteLine($"PASS [{label}]: median latency = {median:F1} ms (trials: {string.Join(", ", samples.Select(s => $"{s:F1}"))})");
    return median;
}

sealed class ImpulseWaveProvider(WaveFormat format, SampleFormatKind kind) : IWaveProvider
{
    private readonly int _bytesPerSample = ChannelTools.GetBytesPerSample(kind);
    private Action? _onInject;
    private int _remainingPulseFrames;
    private float[] _scratch = new float[16_384];

    public WaveFormat WaveFormat => format;

    public void Arm(Action onInject)
    {
        _onInject = onInject;
        Volatile.Write(ref _remainingPulseFrames, 48); // 1 ms clean 0.6 amplitude pulse
    }

    public int Read(Span<byte> buffer)
    {
        var ch = format.Channels;
        var bytesPerFrame = _bytesPerSample * ch;
        var frames = Math.Min(buffer.Length / bytesPerFrame, _scratch.Length / ch);
        var floats = _scratch.AsSpan(0, frames * ch);
        floats.Clear();

        var pulse = Volatile.Read(ref _remainingPulseFrames);
        if (pulse > 0)
        {
            var cb = Interlocked.Exchange(ref _onInject, null);
            cb?.Invoke();

            var count = Math.Min(pulse, frames);
            for (var i = 0; i < count; i++)
            {
                for (var c = 0; c < ch; c++)
                {
                    floats[(i * ch) + c] = 0.6f;
                }
            }

            Volatile.Write(ref _remainingPulseFrames, pulse - count);
        }

        return ChannelTools.WriteFloatsAsFormat(floats, kind, buffer);
    }
}
