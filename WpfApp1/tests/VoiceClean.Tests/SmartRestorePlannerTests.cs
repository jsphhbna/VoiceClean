using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class SmartRestorePlannerTests
{
    private static EndpointFormatInfo Ep(string id, string name, EndpointFlow flow, string? containerId = null) =>
        new(id, name, flow, 48_000, 2, 32, containerId);

    [Fact]
    public void BuildPlan_RestoresOriginalRealtekEndpoints_WhenStillActive()
    {
        var state = new RecoveryState
        {
            IsActive = true,
            OriginalRender =
            {
                [AudioRole.Console] = new("realtek-out", "Speakers (Realtek)", null),
                [AudioRole.Multimedia] = new("realtek-out", "Speakers (Realtek)", null),
                [AudioRole.Communications] = new("realtek-out", "Speakers (Realtek)", null),
            },
            OriginalCapture =
            {
                [AudioRole.Console] = new("realtek-in", "Microphone (Realtek)", null),
                [AudioRole.Multimedia] = new("realtek-in", "Microphone (Realtek)", null),
                [AudioRole.Communications] = new("realtek-in", "Microphone (Realtek)", null),
            },
        };

        var active = new[]
        {
            Ep("realtek-out", "Speakers (Realtek)", EndpointFlow.Render),
            Ep("vb-16ch", "CABLE In 16ch (VB-Audio Virtual Cable)", EndpointFlow.Render),
            Ep("hf-in", "Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render),
            Ep("realtek-in", "Microphone (Realtek)", EndpointFlow.Capture),
            Ep("vb-out", "CABLE Output (VB-Audio Virtual Cable)", EndpointFlow.Capture),
        };

        var current = new Dictionary<(EndpointFlow, AudioRole), string?>
        {
            [(EndpointFlow.Render, AudioRole.Console)] = "realtek-out",
            [(EndpointFlow.Render, AudioRole.Multimedia)] = "realtek-out",
            [(EndpointFlow.Render, AudioRole.Communications)] = "hf-in",
            [(EndpointFlow.Capture, AudioRole.Console)] = "vb-out",
            [(EndpointFlow.Capture, AudioRole.Multimedia)] = "vb-out",
            [(EndpointFlow.Capture, AudioRole.Communications)] = "vb-out",
        };

        var plan = SmartRestorePlanner.BuildPlan(state, active, current);

        // Render Console & Multimedia already match Realtek -> no redundant action; Comms + all 3 Capture restore
        Assert.Equal(4, plan.Actions.Count);
        Assert.All(plan.Actions.Where(a => a.Flow == EndpointFlow.Render), a => Assert.Equal("realtek-out", a.TargetDeviceId));
        Assert.All(plan.Actions.Where(a => a.Flow == EndpointFlow.Capture), a => Assert.Equal("realtek-in", a.TargetDeviceId));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void BuildPlan_KeepsBluetoothHeadset_WhenUserConnectedItWhileActive()
    {
        var state = new RecoveryState
        {
            IsActive = true,
            OriginalRender =
            {
                [AudioRole.Console] = new("realtek-out", "Speakers (Realtek)", null),
                [AudioRole.Multimedia] = new("realtek-out", "Speakers (Realtek)", null),
                [AudioRole.Communications] = new("realtek-out", "Speakers (Realtek)", null),
            },
        };

        var active = new[]
        {
            Ep("realtek-out", "Speakers (Realtek)", EndpointFlow.Render),
            Ep("bt-stereo", "Headphones (UGREEN HiTune Max5c Stereo)", EndpointFlow.Render, "bt-cid-1"),
            Ep("hf-in", "Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render),
        };

        var current = new Dictionary<(EndpointFlow, AudioRole), string?>
        {
            [(EndpointFlow.Render, AudioRole.Console)] = "bt-stereo",
            [(EndpointFlow.Render, AudioRole.Multimedia)] = "bt-stereo",
            [(EndpointFlow.Render, AudioRole.Communications)] = "hf-in",
        };

        var plan = SmartRestorePlanner.BuildPlan(state, active, current, renderRolesToRestore: [AudioRole.Console, AudioRole.Multimedia, AudioRole.Communications], captureRolesToRestore: []);

        Assert.Equal("bt-stereo", plan.Actions.Single(a => a.Role == AudioRole.Console).TargetDeviceId);
        Assert.Equal("bt-stereo", plan.Actions.Single(a => a.Role == AudioRole.Multimedia).TargetDeviceId);
        Assert.Equal("realtek-out", plan.Actions.Single(a => a.Role == AudioRole.Communications).TargetDeviceId);
    }

    [Fact]
    public void BuildPlan_FallsBackByContainerId_ThenPhysical_NeverVirtualCable()
    {
        var state = new RecoveryState
        {
            IsActive = true,
            OriginalRender =
            {
                [AudioRole.Console] = new("usb-old-id", "Headphones (Old USB)", "usb-cid-99"),
                [AudioRole.Communications] = new("vb-16ch", "CABLE In 16ch (VB-Audio Virtual Cable)", null),
            },
        };

        var active = new[]
        {
            Ep("vb-16ch", "CABLE In 16ch (VB-Audio Virtual Cable)", EndpointFlow.Render),
            Ep("hf-in", "Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render),
            Ep("usb-new-id", "Headphones (USB Re-enumerated)", EndpointFlow.Render, "usb-cid-99"),
            Ep("realtek-out", "Speakers (Realtek)", EndpointFlow.Render),
        };

        var plan = SmartRestorePlanner.BuildPlan(state, active, currentDefaults: null, renderRolesToRestore: [AudioRole.Console, AudioRole.Communications], captureRolesToRestore: []);

        Assert.Equal("usb-new-id", plan.Actions.Single(a => a.Role == AudioRole.Console).TargetDeviceId);
        // Saved virtual cable MUST NOT be restored -> falls back to active physical endpoint
        Assert.NotEqual("vb-16ch", plan.Actions.Single(a => a.Role == AudioRole.Communications).TargetDeviceId);
        Assert.NotEqual("hf-in", plan.Actions.Single(a => a.Role == AudioRole.Communications).TargetDeviceId);
    }
}
