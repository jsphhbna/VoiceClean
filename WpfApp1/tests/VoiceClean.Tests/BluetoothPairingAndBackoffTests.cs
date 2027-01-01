using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class BluetoothPairingAndBackoffTests
{
    private const string BaseusCid = "15f8befb-7f0e-5d84-bcec-3935a9359b2b";
    private const string UgreenCid = "aaaaaaaa-bbbb-cccc-dddd-111111111111";
    private const string SysCid = BluetoothPairing.GenericSystemContainerId;

    private static EndpointFormatInfo Ep(string id, string name, EndpointFlow flow, int rate, int ch, string cid) =>
        new(id, name, flow, rate, ch, 32, cid);

    [Fact]
    public void FindActivePairs_PairsStrictlyByContainerId_AndIgnoresSystemAndVirtual()
    {
        var active = new[]
        {
            Ep("rtk-out", "Speakers (Realtek High Definition Audio)", EndpointFlow.Render, 48_000, 2, SysCid),
            Ep("rtk-in", "Microphone (Realtek High Definition Audio)", EndpointFlow.Capture, 48_000, 2, SysCid),
            Ep("vb-16ch", "CABLE In 16ch (VB-Audio Virtual Cable)", EndpointFlow.Render, 48_000, 2, BaseusCid),
            Ep("baseus-stereo", "Headphones (Baseus Bowie E19 Stereo)", EndpointFlow.Render, 44_100, 2, BaseusCid),
            Ep("baseus-hfp-out", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Render, 16_000, 1, BaseusCid),
            Ep("baseus-hfp-in", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Capture, 16_000, 1, BaseusCid),
            Ep("ugreen-stereo", "Headphones (UGREEN HiTune Max5c Stereo)", EndpointFlow.Render, 48_000, 2, UgreenCid),
        };

        var pairs = BluetoothPairing.FindActivePairs(active);
        Assert.Equal(2, pairs.Count);

        var baseus = pairs.Single(p => p.ContainerId == BaseusCid);
        Assert.Equal("baseus-stereo", baseus.StereoRender?.Id);
        Assert.Equal("baseus-hfp-out", baseus.HandsFreeRender?.Id);
        Assert.Equal("baseus-hfp-in", baseus.HandsFreeCapture?.Id);
    }

    [Fact]
    public void ResolveSelection_PairsHandsFreeRender_WhenBtHfpMicSelected()
    {
        var active = new[]
        {
            Ep("rtk-in", "Microphone (Realtek)", EndpointFlow.Capture, 48_000, 2, SysCid),
            Ep("baseus-stereo", "Headphones (Baseus Bowie E19 Stereo)", EndpointFlow.Render, 44_100, 2, BaseusCid),
            Ep("baseus-hfp-out", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Render, 16_000, 1, BaseusCid),
            Ep("baseus-hfp-in", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Capture, 16_000, 1, BaseusCid),
        };

        var resolved = BluetoothPairing.ResolveSelection(
            active,
            preferredCapture: active[3],
            preferredRender: active[1], // even if user previously had Stereo selected
            preferLaptopMicWithBtOutput: false);

        Assert.True(resolved.UsedHandsFreePairing);
        Assert.Equal("baseus-hfp-in", resolved.Capture.Id);
        Assert.Equal("baseus-hfp-out", resolved.Render.Id);
    }

    [Fact]
    public void ResolveSelection_UpgradesToStereoA2dp_InLaptopMicPlusBtMode()
    {
        var active = new[]
        {
            Ep("rtk-in", "Microphone (Realtek)", EndpointFlow.Capture, 48_000, 2, SysCid),
            Ep("baseus-stereo", "Headphones (Baseus Bowie E19 Stereo)", EndpointFlow.Render, 44_100, 2, BaseusCid),
            Ep("baseus-hfp-out", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Render, 16_000, 1, BaseusCid),
            Ep("baseus-hfp-in", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Capture, 16_000, 1, BaseusCid),
        };

        var resolved = BluetoothPairing.ResolveSelection(
            active,
            preferredCapture: active[3],
            preferredRender: active[2], // even if previously on Hands-Free
            preferLaptopMicWithBtOutput: true);

        Assert.True(resolved.UsedLaptopMicWithBtOutput);
        Assert.Equal("rtk-in", resolved.Capture.Id);
        Assert.Equal("baseus-stereo", resolved.Render.Id);
    }

    [Fact]
    public void DeviceMatcher_FallsBackByContainerIdAndRole()
    {
        var active = new[]
        {
            Ep("rtk-out", "Speakers (Realtek)", EndpointFlow.Render, 48_000, 2, SysCid),
            Ep("baseus-stereo-new", "Headphones (Baseus Bowie E19 Stereo)", EndpointFlow.Render, 44_100, 2, BaseusCid),
            Ep("baseus-hfp-new", "Headset (Baseus Bowie E19 Hands-Free AG Audio)", EndpointFlow.Render, 16_000, 1, BaseusCid),
        };

        var pref = new DevicePreference("old-repaired-id", "Headphones (Old Name)", BaseusCid);
        var match = DeviceMatcher.MatchPhysicalEndpoint(active, EndpointFlow.Render, pref, preferBluetoothStereo: true);
        Assert.Equal("baseus-stereo-new", match?.Id);
    }

    [Fact]
    public void RecoveryBackoff_RespectsBoundsAndMaxAttempts()
    {
        var backoff = new RecoveryBackoff(initialMs: 300, maxMs: 1200, maxAttempts: 4, factor: 2.0);
        Assert.True(backoff.TryGetNextDelay(out var d1)); Assert.Equal(300, d1.TotalMilliseconds);
        Assert.True(backoff.TryGetNextDelay(out var d2)); Assert.Equal(600, d2.TotalMilliseconds);
        Assert.True(backoff.TryGetNextDelay(out var d3)); Assert.Equal(1200, d3.TotalMilliseconds);
        Assert.True(backoff.TryGetNextDelay(out var d4)); Assert.Equal(1200, d4.TotalMilliseconds);
        Assert.False(backoff.TryGetNextDelay(out _));

        backoff.Reset();
        Assert.True(backoff.TryGetNextDelay(out var d5)); Assert.Equal(300, d5.TotalMilliseconds);
    }

    [Fact]
    public void MicConsumerDisplayFormatter_FormatsKnownCallApps()
    {
        Assert.Equal("Chrome (web call)", MicConsumerDisplayFormatter.FormatFriendlyName("chrome"));
        Assert.Equal("Edge (web call)", MicConsumerDisplayFormatter.FormatFriendlyName("msedge"));
        Assert.Equal("Discord", MicConsumerDisplayFormatter.FormatFriendlyName("Discord"));
        Assert.Equal("Zoom", MicConsumerDisplayFormatter.FormatFriendlyName("Zoom"));
        Assert.Equal("CustomApp", MicConsumerDisplayFormatter.FormatFriendlyName("CustomApp"));
    }
}
