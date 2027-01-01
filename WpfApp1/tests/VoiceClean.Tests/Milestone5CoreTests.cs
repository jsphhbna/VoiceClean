using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class Milestone5CoreTests
{
    [Fact]
    public void OverloadDetector_WarmupGrace_IgnoresColdBtHfpUnderrunsAndSpikes()
    {
        var detector = new OverloadDetector(
            windowSeconds: 1.0,
            rtfTrigger: 0.85,
            rtfClear: 0.65,
            underrunTrigger: 3,
            warmupSeconds: 2.0);

        Assert.True(detector.IsInWarmup);

        // Simulate 1.8 s of cold Bluetooth eSCO spin-up with 82 underruns and 2.5x RTF spikes
        for (var i = 0; i < 180; i++)
        {
            var underruns = i < 82 ? i + 1 : 82;
            Assert.False(detector.RecordHop(0.01, 0.025, underruns));
        }

        // Complete warmup (next 0.25 s) — still must stay clear
        for (var i = 0; i < 25; i++)
        {
            Assert.False(detector.RecordHop(0.01, 0.002, 82));
        }

        Assert.False(detector.IsInWarmup);

        // Normal healthy stream after warmup stays clear
        for (var i = 0; i < 120; i++)
        {
            Assert.False(detector.RecordHop(0.01, 0.003, 82));
        }

        // Sustained overload AFTER warmup triggers cleanly across a full rolling window
        var overloaded = false;
        for (var i = 0; i < 200; i++)
        {
            overloaded = detector.RecordHop(0.01, 0.0095, 82);
        }

        Assert.True(overloaded);
    }

    [Fact]
    public void AppSettings_ResolveInboundTier_MatchesExpectedModes()
    {
        Assert.Equal(PerformanceTier.Balanced, AppSettings.ResolveInboundTier(PerformanceTier.Balanced, InboundTierSelection.MatchMic));
        Assert.Equal(PerformanceTier.LowCpu, AppSettings.ResolveInboundTier(PerformanceTier.Balanced, InboundTierSelection.LowCpu));
        Assert.Equal(PerformanceTier.High, AppSettings.ResolveInboundTier(PerformanceTier.LowCpu, InboundTierSelection.High));
        Assert.Equal(PerformanceTier.Balanced, AppSettings.ResolveInboundTier(PerformanceTier.High, InboundTierSelection.Balanced));
    }

    [Fact]
    public void JsonSettingsStore_RoundTripsAtomicallyAndHandlesCorruptFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"voiceclean_settings_{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "settings.json");
        try
        {
            var store = new JsonSettingsStore(path);
            var defaults = store.LoadOrDefault();
            Assert.True(defaults.MicCleanEnabled);
            Assert.True(defaults.OutboundVoiceBoostEnabled);
            Assert.True(defaults.InboundCleanEnabled);
            Assert.Equal(0.65f, defaults.DenoiseStrength, 3);
            Assert.Equal(0.45f, defaults.VoiceBoost, 3);
            Assert.Equal(PerformanceTier.Balanced, defaults.OutboundTier);
            Assert.Equal(InboundTierSelection.LowCpu, defaults.InboundTierMode);
            Assert.Equal(OutputRoutingMode.CallsOnly, defaults.OutputMode);
            Assert.True(defaults.CallsOnlySleep);
            Assert.False(defaults.StartWithWindows);

            // Turning both outbound toggles OFF preserves stored slider values across save/reload
            defaults.MicCleanEnabled = false;
            defaults.OutboundVoiceBoostEnabled = false;
            store.SaveAtomic(defaults);
            var afterOff = store.LoadOrDefault();
            Assert.False(afterOff.MicCleanEnabled);
            Assert.False(afterOff.OutboundVoiceBoostEnabled);
            Assert.Equal(0.65f, afterOff.DenoiseStrength, 3);
            Assert.Equal(0.45f, afterOff.VoiceBoost, 3);
            Assert.True(afterOff.InboundCleanEnabled);

            defaults.MicCleanEnabled = true;
            defaults.OutboundVoiceBoostEnabled = true;
            defaults.DenoiseStrength = 1.5f; // clamped on save
            defaults.VoiceBoost = -0.2f;
            defaults.InboundTierMode = InboundTierSelection.LowCpu;
            defaults.TipBannerDismissed = true;
            defaults.SelectedCaptureDevice = new DevicePreference("cap-1", "Mic", "cid-1");
            store.SaveAtomic(defaults);

            var reloaded = store.LoadOrDefault();
            Assert.Equal(1.0f, reloaded.DenoiseStrength, 3);
            Assert.Equal(0.0f, reloaded.VoiceBoost, 3);
            Assert.Equal(InboundTierSelection.LowCpu, reloaded.InboundTierMode);
            Assert.True(reloaded.TipBannerDismissed);
            Assert.Equal("cap-1", reloaded.SelectedCaptureDevice?.DeviceId);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp.*"));

            // Corrupt JSON safely falls back to defaults
            File.WriteAllText(path, "{ broken");
            var fallback = store.LoadOrDefault();
            Assert.Equal(PerformanceTier.Balanced, fallback.OutboundTier);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
