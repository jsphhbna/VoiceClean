using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class CpuOptAndSleepTests
{
    [Fact]
    public void OverloadDetector_RecordIdle_DecaysRtfToZeroAndClearsHighCpu()
    {
        var detector = new OverloadDetector(
            windowSeconds: 1.5,
            rtfTrigger: 0.75,
            rtfClear: 0.60,
            underrunTrigger: 6,
            warmupSeconds: 0.0);

        // Drive into sustained High CPU state (0.90x for 3.2 s)
        var overloaded = false;
        for (var i = 0; i < 320; i++)
        {
            overloaded = detector.RecordHop(0.01, 0.0090, 0);
        }

        Assert.True(overloaded);
        Assert.True(detector.LastWindowMedianRtf >= 0.85);
        Assert.True(detector.LastWindowP90Rtf >= 0.85);

        // Feed sustained idle ticks (~3.2 s @ 10 ms hop) — RTF must decay to 0.00 and High CPU must clear
        for (var i = 0; i < 320; i++)
        {
            overloaded = detector.RecordIdle(0.01, 0);
        }

        Assert.False(overloaded);
        Assert.False(detector.IsOverloaded);
        Assert.Equal(0.0, detector.LastWindowMedianRtf, 6);
        Assert.Equal(0.0, detector.LastWindowP90Rtf, 6);
    }

    [Fact]
    public void CallsOnlySleep_EvaluatesConsumerAndOverrideFlagCorrectly()
    {
        // Empty snapshot -> no virtual mic consumer
        Assert.False(MicConsumerSnapshot.Empty.HasActiveVirtualMicConsumer);

        // App bypassing CABLE Output directly on physical mic does NOT count as virtual mic consumer
        var bypassOnly = new MicConsumerSnapshot(
            [new MicConsumerEntry(1234, "discord", "Discord", IsBypassingVirtualMic: true)],
            HasExternalBluetoothMicLock: false);
        Assert.False(bypassOnly.HasActiveVirtualMicConsumer);

        // Active call app consuming CABLE Output wakes Outbound
        var activeCall = new MicConsumerSnapshot(
            [new MicConsumerEntry(5678, "msedge", "Edge (web call)", IsBypassingVirtualMic: false)],
            HasExternalBluetoothMicLock: false);
        Assert.True(activeCall.HasActiveVirtualMicConsumer);

        // Matrix across OutputRoutingMode x CallsOnlySleep x hasActiveVirtualMicConsumer
        Assert.True(AppSettings.ShouldSleepOutbound(OutputRoutingMode.CallsOnly, callsOnlySleep: true, hasActiveVirtualMicConsumer: false));
        Assert.False(AppSettings.ShouldSleepOutbound(OutputRoutingMode.CallsOnly, callsOnlySleep: true, hasActiveVirtualMicConsumer: true));
        Assert.False(AppSettings.ShouldSleepOutbound(OutputRoutingMode.CallsOnly, callsOnlySleep: false, hasActiveVirtualMicConsumer: false));
        Assert.False(AppSettings.ShouldSleepOutbound(OutputRoutingMode.ForceAllOutput, callsOnlySleep: true, hasActiveVirtualMicConsumer: false));
    }

    [Fact]
    public void AppSettings_SafeSharingDefaults_AndSaveAtomicWritesSchemaVersion3()
    {
        var fresh = new AppSettings();
        Assert.Equal(AppSettings.CurrentSchemaVersion, fresh.SchemaVersion);
        Assert.Equal(3, fresh.SchemaVersion);
        Assert.Equal(PerformanceTier.Balanced, fresh.OutboundTier);
        Assert.Equal(InboundTierSelection.LowCpu, fresh.InboundTierMode);
        Assert.False(fresh.InboundBoostEnabled);
        Assert.Equal(0.0f, fresh.InboundBoostLevel, 4);
        Assert.True(fresh.CallsOnlySleep);
        Assert.True(fresh.OutboundCleanEnabled);
        Assert.True(fresh.InboundCleanEnabled);

        var dir = Path.Combine(Path.GetTempPath(), $"vc_schema_v1_upgrade_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            // Simulate user's existing SchemaVersion = 1 file — preferences must NOT be wiped,
            // and SaveAtomic must stamp SchemaVersion = 3 cleanly.
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 1,
                  "OutboundTier": "Balanced",
                  "InboundTierMode": "Balanced",
                  "InboundBoostEnabled": true,
                  "InboundBoostLevel": 1.0,
                  "LockMicAndCableVolume100": true
                }
                """);

            var store = new JsonSettingsStore(path);
            var loaded = store.LoadOrDefault();
            Assert.Equal(PerformanceTier.Balanced, loaded.OutboundTier);
            Assert.Equal(InboundTierSelection.Balanced, loaded.InboundTierMode);
            Assert.True(loaded.InboundBoostEnabled);
            Assert.Equal(1.0f, loaded.InboundBoostLevel, 4);
            Assert.True(loaded.CallsOnlySleep); // safe default for newly added field
            Assert.True(loaded.LockMicAndCableVolume100);

            store.SaveAtomic(loaded);
            var upgraded = store.LoadOrDefault();
            Assert.Equal(3, upgraded.SchemaVersion);
            Assert.Equal(InboundTierSelection.Balanced, upgraded.InboundTierMode);
            Assert.True(upgraded.InboundBoostEnabled);
            Assert.Equal(1.0f, upgraded.InboundBoostLevel, 4);
            Assert.True(upgraded.CallsOnlySleep);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void PipelineMetrics_SleepAndDenoiserFlags_ResetCleanly()
    {
        var metrics = new PipelineMetrics
        {
            IsSleeping = true,
            IsDenoiserLoaded = true,
            CurrentRtf = 0.73f,
            RtfP90 = 0.89f,
            IsCpuOverloaded = true,
        };

        metrics.Reset();

        Assert.False(metrics.IsSleeping);
        Assert.False(metrics.IsDenoiserLoaded);
        Assert.Equal(0.0f, metrics.CurrentRtf, 4);
        Assert.Equal(0.0f, metrics.RtfP90, 4);
        Assert.False(metrics.IsCpuOverloaded);
    }
}
