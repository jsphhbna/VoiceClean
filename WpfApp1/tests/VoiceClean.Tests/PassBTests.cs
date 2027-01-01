using System.Buffers.Binary;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class PassBTests
{
    [Fact]
    public void P0_1_ChannelTools_NormalizeToInterleavedStereo_PreservesLR_AndSupportsMonoFallback()
    {
        // 2-channel float32: L = 0.5, R = 0.0 (frame 0); L = -0.25, R = 0.75 (frame 1); NaN sanitized
        var bytes = new byte[3 * 2 * 4];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(0, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4, 4), 0.0f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8, 4), -0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), 0.75f);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(16, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(20, 4), float.PositiveInfinity);

        var dst = new float[6];
        var frames = ChannelTools.NormalizeToInterleavedStereo(bytes, SampleFormatKind.IeeeFloat32, channels: 2, isSilentFlag: false, dst);
        Assert.Equal(3, frames);
        Assert.Equal(0.5f, dst[0], 5);
        Assert.Equal(0.0f, dst[1], 5);
        Assert.Equal(-0.25f, dst[2], 5);
        Assert.Equal(0.75f, dst[3], 5);
        Assert.Equal(0.0f, dst[4], 5);
        Assert.Equal(0.0f, dst[5], 5);

        // 1-channel mono fallback duplicates cleanly into L = R
        var monoBytes = new byte[2 * 4];
        BinaryPrimitives.WriteSingleLittleEndian(monoBytes.AsSpan(0, 4), 0.35f);
        BinaryPrimitives.WriteSingleLittleEndian(monoBytes.AsSpan(4, 4), -0.60f);
        var monoDst = new float[4];
        var monoFrames = ChannelTools.NormalizeToInterleavedStereo(monoBytes, SampleFormatKind.IeeeFloat32, channels: 1, isSilentFlag: false, monoDst);
        Assert.Equal(2, monoFrames);
        Assert.Equal(0.35f, monoDst[0], 5);
        Assert.Equal(0.35f, monoDst[1], 5);
        Assert.Equal(-0.60f, monoDst[2], 5);
        Assert.Equal(-0.60f, monoDst[3], 5);
    }

    [Fact]
    public void P0_1_VoiceClarityChain_StereoIsolation_ZeroCrosstalk_AndInvertedPreserved()
    {
        const int rate = 48_000;
        const int frames = 16_000;

        // Case A: L = 440 Hz sine, R = exact 0 -> R must stay strictly 0.0 (zero bleed/crosstalk)
        var chainA = new VoiceClarityChain();
        chainA.Configure(rate, boostAmount: 0.70f, includeInternalHpf: true, isInbound: true);
        var leftOnly = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            leftOnly[i * 2] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / rate);
            leftOnly[(i * 2) + 1] = 0.0f;
        }

        chainA.ProcessInterleavedStereoInPlace(leftOnly, boostAmount: 0.70f);
        var maxRight = 0.0f;
        var maxLeft = 0.0f;
        for (var i = 0; i < frames; i++)
        {
            maxLeft = MathF.Max(maxLeft, MathF.Abs(leftOnly[i * 2]));
            maxRight = MathF.Max(maxRight, MathF.Abs(leftOnly[(i * 2) + 1]));
        }

        Assert.True(maxLeft > 0.2f, $"Expected boosted left channel signal, got {maxLeft}");
        Assert.Equal(0.0f, maxRight, 6);

        // Case B: L = sine, R = -sine (would cancel to exact 0 if collapsed to mono) -> R == -L preserved
        var chainB = new VoiceClarityChain();
        chainB.Configure(rate, boostAmount: 0.70f, includeInternalHpf: true, isInbound: true);
        var inverted = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var s = 0.25f * MathF.Sin(2f * MathF.PI * 880f * i / rate);
            inverted[i * 2] = s;
            inverted[(i * 2) + 1] = -s;
        }

        chainB.ProcessInterleavedStereoInPlace(inverted, boostAmount: 0.70f);
        var maxSumErr = 0.0f;
        var maxOut = 0.0f;
        for (var i = 500; i < frames; i++)
        {
            var l = inverted[i * 2];
            var r = inverted[(i * 2) + 1];
            maxOut = MathF.Max(maxOut, MathF.Abs(l));
            maxSumErr = MathF.Max(maxSumErr, MathF.Abs(l + r));
        }

        Assert.True(maxOut > 0.2f, "Inverted stereo must NOT cancel out.");
        Assert.True(maxSumErr < 1e-4f, $"Expected L == -R symmetry preserved, max |L+R| = {maxSumErr}");
    }

    [Fact]
    public void P0_1_ExpandStereoToChannels_PreservesStereoAndHandlesMonoFallback()
    {
        ReadOnlySpan<float> l = [0.2f, -0.4f];
        ReadOnlySpan<float> r = [0.6f, 0.8f];

        var stereoOut = new float[4];
        Assert.Equal(4, ChannelTools.ExpandStereoToChannels(l, r, 2, stereoOut));
        Assert.Equal(0.2f, stereoOut[0], 5);
        Assert.Equal(0.6f, stereoOut[1], 5);
        Assert.Equal(-0.4f, stereoOut[2], 5);
        Assert.Equal(0.8f, stereoOut[3], 5);

        var monoOut = new float[2];
        Assert.Equal(2, ChannelTools.ExpandStereoToChannels(l, r, 1, monoOut));
        Assert.Equal(0.4f, monoOut[0], 5);
        Assert.Equal(0.2f, monoOut[1], 5);
    }

    [Fact]
    public void P1_4_ModeTransitionFader_BoundsSampleToSampleDelta_OnBridgeAndDip()
    {
        const int rate = 48_000;
        var fader = new ModeTransitionFader();
        fader.Configure(rate);

        // Seed previous steady output at +0.8 (L) and -0.8 (R)
        var seed = new float[4] { 0.8f, -0.8f, 0.8f, -0.8f };
        fader.ApplyInterleavedInPlace(seed, channels: 2);

        // Sudden mode flip to opposite polarity (-0.8 L, +0.8 R) — step would be 1.6 without bridge!
        fader.TriggerBridge(fadeMs: 12.0);
        var buf = new float[1024 * 2];
        for (var i = 0; i < 1024; i++)
        {
            buf[i * 2] = -0.8f;
            buf[(i * 2) + 1] = 0.8f;
        }

        fader.ApplyInterleavedInPlace(buf, channels: 2);

        var prevL = 0.8f;
        var prevR = -0.8f;
        var maxDelta = 0.0f;
        for (var i = 0; i < 1024; i++)
        {
            var l = buf[i * 2];
            var r = buf[(i * 2) + 1];
            maxDelta = MathF.Max(maxDelta, MathF.Max(MathF.Abs(l - prevL), MathF.Abs(r - prevR)));
            prevL = l;
            prevR = r;
        }

        Assert.True(maxDelta < 0.02f, $"Expected smooth bounded bridge delta < 0.02, got {maxDelta}");
        Assert.Equal(-0.8f, buf[^2], 4);
        Assert.Equal(0.8f, buf[^1], 4);

        // Capture-ring discard dip (3 ms out + 3 ms in) from -0.8 -> 0 -> +0.8
        fader.TriggerDip(halfFadeMs: 3.0);
        var dipBuf = new float[512 * 2];
        for (var i = 0; i < 512; i++)
        {
            dipBuf[i * 2] = 0.8f;
            dipBuf[(i * 2) + 1] = -0.8f;
        }

        fader.ApplyInterleavedInPlace(dipBuf, channels: 2);
        prevL = -0.8f;
        var maxDipDelta = 0.0f;
        var minAbsMid = float.MaxValue;
        for (var i = 0; i < 512; i++)
        {
            var l = dipBuf[i * 2];
            maxDipDelta = MathF.Max(maxDipDelta, MathF.Abs(l - prevL));
            minAbsMid = MathF.Min(minAbsMid, MathF.Abs(l));
            prevL = l;
        }

        Assert.True(maxDipDelta < 0.03f, $"Expected smooth dip delta < 0.03, got {maxDipDelta}");
        Assert.True(minAbsMid < 0.05f, $"Expected midpoint fade through zero, min |L| = {minAbsMid}");
    }

    [Fact]
    public void P1_10_AutoDowngradeController_IgnoresShortSpikes_AndStepsDownOnSustainedOverload()
    {
        var ctrl = new AutoDowngradeController(
            sustainedSeconds: 4.5,
            rtfP90Trigger: 0.85,
            rtfClear: 0.70,
            underrunsPerSecTrigger: 3.0,
            cooldownSeconds: 5.0);

        ctrl.Reset(0);

        // Short 1 s spike must NOT downgrade
        Assert.False(ctrl.Evaluate(1.0, rtfP90: 0.95, totalUnderruns: 0, isActiveAndDenoising: true, PerformanceTier.High, out var spike));
        Assert.Null(spike);

        // Healthy reading clears elapsed counter
        Assert.False(ctrl.Evaluate(1.0, rtfP90: 0.45, totalUnderruns: 0, isActiveAndDenoising: true, PerformanceTier.High, out _));
        Assert.Equal(0.0, ctrl.OverloadElapsedSeconds, 5);

        // Sustained 5 s overload steps High -> Balanced
        PerformanceTier? next = null;
        var triggered = false;
        for (var i = 0; i < 5; i++)
        {
            triggered = ctrl.Evaluate(1.0, rtfP90: 0.91, totalUnderruns: 0, isActiveAndDenoising: true, PerformanceTier.High, out next);
        }

        Assert.True(triggered);
        Assert.Equal(PerformanceTier.Balanced, next);

        // Cooldown prevents instant double-drop
        for (var i = 0; i < 4; i++)
        {
            Assert.False(ctrl.Evaluate(1.0, rtfP90: 0.95, totalUnderruns: 0, isActiveAndDenoising: true, PerformanceTier.Balanced, out _));
        }

        // Wait out remaining 1 s cooldown, then trigger Balanced -> LowCpu via persistent underruns (>= 3/s)
        Assert.False(ctrl.Evaluate(1.0, rtfP90: 0.50, totalUnderruns: 0, isActiveAndDenoising: true, PerformanceTier.Balanced, out _));
        long ur = 0;
        triggered = false;
        for (var i = 0; i < 5; i++)
        {
            ur += 4;
            triggered = ctrl.Evaluate(1.0, rtfP90: 0.50, totalUnderruns: ur, isActiveAndDenoising: true, PerformanceTier.Balanced, out next);
        }

        Assert.True(triggered);
        Assert.Equal(PerformanceTier.LowCpu, next);

        // Cannot step below LowCpu
        for (var i = 0; i < 12; i++)
        {
            Assert.False(ctrl.Evaluate(1.0, rtfP90: 0.99, totalUnderruns: ur + (i * 5), isActiveAndDenoising: true, PerformanceTier.LowCpu, out next));
        }

        Assert.Null(next);
    }

    [Fact]
    public void P1_10_PipelineMetrics_RenderOverflows_IncrementsAndResets()
    {
        var m = new PipelineMetrics();
        Assert.Equal(0, m.RenderOverflows);
        m.IncrementRenderOverflows();
        m.IncrementRenderOverflows();
        Assert.Equal(2, m.RenderOverflows);
        m.Reset();
        Assert.Equal(0, m.RenderOverflows);
    }
}
