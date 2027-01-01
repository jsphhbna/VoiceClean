using VoiceClean.Audio.Com;
using VoiceClean.Audio.Devices;
using VoiceClean.Audio.Engine;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

// Milestone 3 live IPolicyConfig switch-and-restore smoke test on Windows 10 Build 19045.
// Uses an isolated temporary recovery_state.json and guarantees Realtek defaults are restored in finally.

AudioRole[] allRoles = [AudioRole.Console, AudioRole.Multimedia, AudioRole.Communications];
var policy = new PolicyConfigService();
var tempDir = Path.Combine(Path.GetTempPath(), $"voiceclean_smoke_{Guid.NewGuid():N}");
var recoveryPath = Path.Combine(tempDir, "recovery_state.json");
var store = new RecoveryStateStore(recoveryPath);
var controller = new SystemRoutingController(policy, store);

var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
var cableCheck = DeviceCatalog.CheckVirtualCables(endpoints);
if (cableCheck.Status != VirtualCableStatus.Ready)
{
    Console.Error.WriteLine($"Virtual cables not ready: {cableCheck.Message}");
    return 1;
}

var vbOutId = cableCheck.VbCableOutput!.Id;
var hfInId = cableCheck.HiFiCableInput!.Id;

var origRender = allRoles.ToDictionary(r => r, r => policy.GetDefaultEndpointId(EndpointFlow.Render, r));
var origCapture = allRoles.ToDictionary(r => r, r => policy.GetDefaultEndpointId(EndpointFlow.Capture, r));

Console.WriteLine("Original defaults:");
foreach (var r in allRoles)
{
    Console.WriteLine($"  Render/{r}: {origRender[r]} | Capture/{r}: {origCapture[r]}");
}

try
{
    // 1. Apply CallsOnly routing
    var r1 = controller.ApplyRouting(vbOutId, hfInId, OutputRoutingMode.CallsOnly);
    Assert(r1.Succeeded, $"ApplyRouting(CallsOnly) failed: {string.Join("; ", r1.Errors)}");
    Assert(store.Exists && store.TryLoad()?.IsActive == true, "recovery_state.json not active on disk!");
    await Task.Delay(150);

    foreach (var r in allRoles)
    {
        AssertEq(vbOutId, policy.GetDefaultEndpointId(EndpointFlow.Capture, r), $"CallsOnly Capture/{r}");
    }

    AssertEq(hfInId, policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Communications), "CallsOnly Render/Communications");
    AssertEq(origRender[AudioRole.Console], policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Console), "CallsOnly Render/Console preserved");
    AssertEq(origRender[AudioRole.Multimedia], policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Multimedia), "CallsOnly Render/Multimedia preserved");
    Console.WriteLine("PASS [1/4]: CallsOnly switched all 3 capture roles + Render/Communications only.");

    // 2. Switch live to ForceAllOutput
    var r2 = controller.SwitchOutputMode(hfInId, OutputRoutingMode.ForceAllOutput);
    Assert(r2.Succeeded, $"SwitchOutputMode(ForceAllOutput) failed: {string.Join("; ", r2.Errors)}");
    await Task.Delay(150);

    foreach (var r in allRoles)
    {
        AssertEq(hfInId, policy.GetDefaultEndpointId(EndpointFlow.Render, r), $"ForceAllOutput Render/{r}");
    }
    Console.WriteLine("PASS [2/4]: ForceAllOutput switched all 3 render roles to Hi-Fi Cable Input.");

    // 3. Switch back to CallsOnly -> Console & Multimedia return to Realtek immediately
    var r3 = controller.SwitchOutputMode(hfInId, OutputRoutingMode.CallsOnly);
    Assert(r3.Succeeded, $"SwitchOutputMode(CallsOnly) failed: {string.Join("; ", r3.Errors)}");
    await Task.Delay(150);

    AssertEq(origRender[AudioRole.Console], policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Console), "Return CallsOnly Render/Console");
    AssertEq(origRender[AudioRole.Multimedia], policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Multimedia), "Return CallsOnly Render/Multimedia");
    AssertEq(hfInId, policy.GetDefaultEndpointId(EndpointFlow.Render, AudioRole.Communications), "Return CallsOnly Render/Communications");
    Console.WriteLine("PASS [3/4]: Returning to CallsOnly restored Console & Multimedia immediately.");

    // 4. Full restore
    var r4 = controller.RestoreDefaults();
    Assert(r4.Succeeded, $"RestoreDefaults failed: {string.Join("; ", r4.Errors)}");
    Assert(!store.Exists, "recovery_state.json should be cleared after restore!");
    await Task.Delay(150);

    VerifyMatchesOriginals("After RestoreDefaults");
    Console.WriteLine("PASS [4/4]: RestoreDefaults matched all 6 original Realtek role slots & cleared recovery file.");

    // 5. Simulated crash recovery on a brand-new SystemRoutingController instance
    var dirty = new RecoveryState
    {
        IsActive = true,
        SessionStartedUtc = DateTimeOffset.UtcNow,
        OutputMode = OutputRoutingMode.CallsOnly,
    };
    foreach (var r in allRoles)
    {
        if (origRender[r] is not null) dirty.OriginalRender[r] = new(origRender[r]!, string.Empty, null);
        if (origCapture[r] is not null) dirty.OriginalCapture[r] = new(origCapture[r]!, string.Empty, null);
    }

    store.SaveAtomic(dirty);
    Assert(policy.SetDefaultEndpoint(hfInId, AudioRole.Communications) == 0, "Simulate dirty comms switch");
    Assert(policy.SetDefaultEndpoint(vbOutId, AudioRole.Console) == 0, "Simulate dirty capture switch");
    await Task.Delay(150);

    var relaunched = new SystemRoutingController(policy, new RecoveryStateStore(recoveryPath));
    var crashReport = relaunched.RecoverDirtySessionIfNeeded();
    Assert(crashReport is not null && crashReport.Succeeded, "RecoverDirtySessionIfNeeded failed!");
    Assert(!store.Exists, "recovery_state.json should be cleared after crash recovery!");
    await Task.Delay(150);

    VerifyMatchesOriginals("After simulated crash recovery");
    Console.WriteLine("PASS [Crash Recovery]: Relaunched controller detected dirty recovery_state.json and restored all 6 slots.");
    return 0;
}
finally
{
    // Absolute safety net: guarantee original Realtek defaults are back even if an assertion throws
    foreach (var r in allRoles)
    {
        if (origRender[r] is not null) _ = policy.SetDefaultEndpoint(origRender[r]!, r);
        if (origCapture[r] is not null) _ = policy.SetDefaultEndpoint(origCapture[r]!, r);
    }

    if (Directory.Exists(tempDir))
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    Console.WriteLine("\nFinal OS defaults confirmed:");
    foreach (var r in allRoles)
    {
        Console.WriteLine($"  Render/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Render, r)} | Capture/{r}: {policy.GetDefaultEndpointId(EndpointFlow.Capture, r)}");
    }
}

void VerifyMatchesOriginals(string stage)
{
    foreach (var r in allRoles)
    {
        AssertEq(origRender[r], policy.GetDefaultEndpointId(EndpointFlow.Render, r), $"{stage} Render/{r}");
        AssertEq(origCapture[r], policy.GetDefaultEndpointId(EndpointFlow.Capture, r), $"{stage} Capture/{r}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException($"ASSERT FAILED: {message}");
    }
}

static void AssertEq(string? expected, string? actual, string label)
{
    if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException($"ASSERT FAILED [{label}]: expected '{expected}', got '{actual}'.");
    }
}
