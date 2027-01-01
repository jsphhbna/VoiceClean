using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using Xunit;

namespace VoiceClean.Tests;

public sealed class PassASafetyTests
{
    [Fact]
    public void P1_9_OverdriveCeiling_IsMinus1dBfs_ForOpusWebRtcSafety()
    {
        Assert.Equal(-1.0f, VoiceClarityChain.OverdriveLimiterCeilingDb, 4);
        var expectedLinear = MathF.Pow(10.0f, -1.0f / 20.0f);
        Assert.InRange(AdaptiveGainCompressor.OverdriveCeilingLinear, expectedLinear - 1e-4f, expectedLinear + 1e-4f);

        AdaptiveGainCompressor.ComputeBoostCurve(1.0f, isInbound: false, out _, out _, out _, out _, out _, out _, out var micCeil);
        AdaptiveGainCompressor.ComputeBoostCurve(1.0f, isInbound: true, out _, out _, out _, out _, out _, out _, out var inCeil);
        Assert.Equal(-1.0f, micCeil, 4);
        Assert.Equal(-1.0f, inCeil, 4);

        var chain = new VoiceClarityChain();
        chain.Configure(48_000, boostAmount: 1.0f, includeInternalHpf: false, isInbound: false);
        Assert.InRange(chain.LimiterCeiling, expectedLinear - 1e-4f, expectedLinear + 1e-4f);
    }

    [Fact]
    public void P2_5_DriftController_TimeScaledSmoothing_IsConsistentAcrossChunkSizes()
    {
        // Feed identical step error (fill=0.45 vs target=0.25) for 0.80 s total
        // using 10 ms (DPDFNet2), 16 ms (GTCRN), and 20 ms (sleep/bypass) intervals.
        var skew10 = RunStep(dt: 0.010, steps: 80);
        var skew16 = RunStep(dt: 0.016, steps: 50);
        var skew20 = RunStep(dt: 0.020, steps: 40);

        // Within ~3% across a 2x chunk-size change (previously ~40%+ drift)
        Assert.InRange(Math.Abs(skew16 - skew10) / skew10, 0.0, 0.05);
        Assert.InRange(Math.Abs(skew20 - skew10) / skew10, 0.0, 0.05);

        static double RunStep(double dt, int steps)
        {
            var d = new DriftController(targetFill: 0.25);
            double last = 0.0;
            for (var i = 0; i < steps; i++)
            {
                last = d.Update(0.45, dt);
            }

            return last;
        }
    }

    [Fact]
    public void P2_1_DeviceMatcher_UsesInterfaceIdForLocalizedHandsFreeEndpoints()
    {
        // Simulate non-English Windows friendly name without English "Hands-Free" token
        var localizedMic = new EndpointFormatInfo(
            Id: "mic-localized-1",
            FriendlyName: "Kopfhörer (Freisprech-AG-Audio)",
            Flow: EndpointFlow.Capture,
            SampleRate: 16_000,
            Channels: 1,
            BitsPerSample: 16,
            ContainerId: "cid-bt-1",
            InterfaceId: "{1}.\\bthhfenum#dev_1234");
        var wiredMic = new EndpointFormatInfo(
            Id: "mic-wired-1",
            FriendlyName: "USB Microphone",
            Flow: EndpointFlow.Capture,
            SampleRate: 48_000,
            Channels: 1,
            BitsPerSample: 24,
            ContainerId: "cid-bt-1",
            InterfaceId: "{1}.\\usb#vid_1234");

        var matched = DeviceMatcher.MatchPhysicalEndpoint(
            [wiredMic, localizedMic],
            EndpointFlow.Capture,
            new DevicePreference("stale-id", "Old Name", "cid-bt-1"),
            preferBluetoothHandsFree: true);

        Assert.NotNull(matched);
        Assert.Equal("mic-localized-1", matched!.Id);
    }
}
