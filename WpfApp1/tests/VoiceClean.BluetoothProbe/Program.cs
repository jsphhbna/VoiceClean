using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Audio.Com;
using VoiceClean.Audio.Devices;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Routing;

// Milestone 4 live verification probe against the connected Bluetooth headset (Baseus Bowie E19).
// Leaves Realtek / BT defaults untouched and immediately releases HFP via DisposeAsync().

AudioRole[] allRoles = [AudioRole.Console, AudioRole.Multimedia, AudioRole.Communications];
var policy = new PolicyConfigService();
Console.WriteLine("Initial defaults:");
foreach (var r in allRoles)
{
    Console.WriteLine($"  Render/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Render, r)} | Capture/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Capture, r)}");
}

var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
var formats = endpoints.Select(e => e.Format).ToList();
var pairs = BluetoothPairing.FindActivePairs(formats);

Console.WriteLine($"\nActive Bluetooth Headset Pairs found: {pairs.Count}");
foreach (var p in pairs)
{
    Console.WriteLine($"  ContainerId: {p.ContainerId}");
    Console.WriteLine($"    Stereo Render : {p.StereoRender?.FriendlyName ?? "(none)"} ({p.StereoRender?.SampleRate} Hz, {p.StereoRender?.Channels}ch)");
    Console.WriteLine($"    HFP Render    : {p.HandsFreeRender?.FriendlyName ?? "(none)"} ({p.HandsFreeRender?.SampleRate} Hz, {p.HandsFreeRender?.Channels}ch)");
    Console.WriteLine($"    HFP Capture   : {p.HandsFreeCapture?.FriendlyName ?? "(none)"} ({p.HandsFreeCapture?.SampleRate} Hz, {p.HandsFreeCapture?.Channels}ch)");
}

var btPair = pairs.FirstOrDefault(p => p.HandsFreeCapture is not null && p.StereoRender is not null);
if (btPair is null)
{
    Console.Error.WriteLine("No active Bluetooth headset with both Stereo Render and HFP Capture found.");
    return 1;
}

// 1. Verify pairing resolution rules on real endpoints
var hfpResolved = BluetoothPairing.ResolveSelection(formats, btPair.HandsFreeCapture, btPair.StereoRender, preferLaptopMicWithBtOutput: false);
Console.WriteLine($"\nPASS [Rule HFP]: {hfpResolved.Note}");
if (hfpResolved.Render.Id != btPair.HandsFreeRender?.Id)
{
    throw new InvalidOperationException("Expected HFP mic selection to pair with matching HFP render endpoint!");
}

var laptopResolved = BluetoothPairing.ResolveSelection(formats, btPair.HandsFreeCapture, btPair.HandsFreeRender, preferLaptopMicWithBtOutput: true);
Console.WriteLine($"PASS [Rule LaptopMic+BT]: {laptopResolved.Note}");
if (btPair.StereoRender is null || laptopResolved.Render.Id != btPair.StereoRender.Id)
{
    throw new InvalidOperationException("Expected Laptop Mic + BT mode to select Stereo A2DP render endpoint!");
}

// 2. Open real BT HFP capture stream via AudioPipeline (16 kHz mono -> CABLE Input 48 kHz dual-mono),
//    verify MicConsumerMonitor excludes own PID & handles NAudio 3.x Sessions safely, then release via DisposeAsync().
var cableCheck = DeviceCatalog.CheckVirtualCables(endpoints);
if (cableCheck.Status != VirtualCableStatus.Ready)
{
    Console.Error.WriteLine($"Virtual cables not ready: {cableCheck.Message}");
    return 2;
}

using var monitor = new MicConsumerMonitor();
await using (var btPipe = new AudioPipeline(new PipelineOptions(
    Name: "M4-BT-HFP-Probe",
    CaptureDeviceId: btPair.HandsFreeCapture!.Id,
    RenderDeviceId: cableCheck.VbCableInput!.Id,
    RequirePhysicalCapture: true,
    RequirePhysicalRender: false,
    EnableHpf: true,
    HpfCutoffHz: 85.0)))
{
    Console.WriteLine($"\nOpening BT HFP capture '{btPair.HandsFreeCapture.FriendlyName}' -> CABLE Input (48 kHz)...");
    await btPipe.StartAsync();
    await Task.Delay(2200); // Allow Windows 10 Bluetooth eSCO link negotiation (~0.8-1.2s) to spin up

    var snap = monitor.ScanOnce(cableCheck.VbCableOutput!.Id, btPair.HandsFreeCapture.Id, checkAllBtHfpMics: true);
    var ownSeen = snap.Consumers.Any(c => c.ProcessId == (uint)Environment.ProcessId);
    Console.WriteLine($"  HFP live metrics: CapRate={btPipe.Metrics.CaptureSampleRate} Hz, RenRate={btPipe.Metrics.RenderSampleRate} Hz, "
        + $"Frames={btPipe.Metrics.FramesProcessed}, Overflows={btPipe.Metrics.CaptureOverflows}, Underruns={btPipe.Metrics.RenderUnderruns}, "
        + $"MicConsumers={snap.Consumers.Count} (ownPidExcluded={!ownSeen}), ExtBtLock={snap.HasExternalBluetoothMicLock}");

    if (btPipe.Metrics.FramesProcessed <= 0)
    {
        throw new InvalidOperationException("BT HFP AudioPipeline produced 0 frames after 2.2s warmup!");
    }

    if (ownSeen)
    {
        throw new InvalidOperationException("MicConsumerMonitor failed to exclude our own PID!");
    }

    var sw = Stopwatch.StartNew();
    await btPipe.StopAsync();
    sw.Stop();
    Console.WriteLine($"PASS [HFP Release]: AudioPipeline.StopAsync (DisposeAsync) completed in {sw.ElapsedMilliseconds} ms.");
}

// Allow Windows 10 to settle A2DP back
await Task.Delay(500);
var postEndpoints = DeviceCatalog.EnumerateActiveEndpoints();
var postPair = BluetoothPairing.FindPairForContainer(postEndpoints.Select(e => e.Format).ToList(), btPair.ContainerId);
Console.WriteLine($"Post-release BT state: Stereo={(postPair?.StereoRender is not null ? $"ACTIVE ({postPair.StereoRender.SampleRate} Hz)" : "missing")}, "
    + $"HfpRender={(postPair?.HandsFreeRender is not null ? "ACTIVE" : "missing")}");

var postSnap = monitor.ScanOnce(cableCheck.VbCableOutput!.Id, btPair.HandsFreeCapture!.Id, checkAllBtHfpMics: true);
Console.WriteLine($"Post-release external BT HFP lock: {postSnap.HasExternalBluetoothMicLock} (consumers={postSnap.Consumers.Count})");

Console.WriteLine("\nFinal defaults confirmed:");
foreach (var r in allRoles)
{
    Console.WriteLine($"  Render/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Render, r)} | Capture/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Capture, r)}");
}

return 0;
