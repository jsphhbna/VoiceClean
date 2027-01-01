using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class ToggleAndInboundTests
{
    [Fact]
    public void AppSettings_InboundDefaults_MatchSafeIndependentSpec()
    {
        var s = new AppSettings();

        Assert.True(s.InboundCleanEnabled);
        Assert.True(s.InboundDenoiseEnabled);
        Assert.Equal(1.0f, s.InboundDenoiseStrength, 4);
        Assert.False(s.InboundBoostEnabled);
        Assert.Equal(0.0f, s.InboundBoostLevel, 4);
        Assert.True(s.UiAnimationsEnabled);
        Assert.False(s.LockMicAndCableVolume100);

        var effIn = s.GetEffectiveInboundDsp();
        Assert.True(effIn.IsDenoiseActive);
        Assert.Equal(1.0f, effIn.DenoiseStrength, 4);
        Assert.False(effIn.IsBoostActive);
        Assert.Equal(0.0f, effIn.EffectiveBoost, 4);
    }

    [Fact]
    public void MicAndInboundSettings_AreCompletelyIndependent_AndInboundBoostWorksWithoutDenoise()
    {
        var s = new AppSettings
        {
            MicCleanEnabled = true,
            DenoiseStrength = 0.65f,
            OutboundVoiceBoostEnabled = true,
            VoiceBoost = 0.75f,
            InboundCleanEnabled = true,
            InboundDenoiseEnabled = true,
            InboundDenoiseStrength = 0.90f,
            InboundBoostEnabled = true,
            InboundBoostLevel = 0.55f,
        };

        // Turning Mic Denoise & Boost OFF + zeroing sliders must NEVER mutate Inbound
        s.MicCleanEnabled = false;
        s.OutboundVoiceBoostEnabled = false;
        s.DenoiseStrength = 0.0f;
        s.VoiceBoost = 0.0f;

        var effIn = s.GetEffectiveInboundDsp();
        Assert.True(effIn.IsDenoiseActive);
        Assert.Equal(0.90f, effIn.DenoiseStrength, 4);
        Assert.True(effIn.IsBoostActive);
        Assert.Equal(0.55f, effIn.EffectiveBoost, 4);

        // Turning Inbound Denoise OFF skips ONNX while keeping Inbound Boost live
        s.InboundDenoiseEnabled = false;
        effIn = s.GetEffectiveInboundDsp();
        Assert.False(effIn.IsDenoiseActive);
        Assert.True(effIn.IsBoostActive);
        Assert.Equal(0.55f, effIn.EffectiveBoost, 4);

        // Setting Inbound Denoise strength to 0% also triggers true zero-inference bypass
        s.InboundDenoiseEnabled = true;
        s.InboundDenoiseStrength = 0.0f;
        Assert.False(s.GetEffectiveInboundDsp().IsDenoiseActive);
    }

    [Fact]
    public void InboundMasterSwitch_OffThenOn_BypassesBothAndPreservesAllChildStates()
    {
        var s = new AppSettings
        {
            InboundCleanEnabled = true,
            InboundDenoiseEnabled = true,
            InboundDenoiseStrength = 0.37f,
            InboundBoostEnabled = true,
            InboundBoostLevel = 0.82f,
        };

        // Master OFF bypasses BOTH Inbound ONNX and Boost immediately
        s.InboundCleanEnabled = false;
        var offEff = s.GetEffectiveInboundDsp();
        Assert.False(offEff.DenoiseEnabled);
        Assert.False(offEff.IsDenoiseActive);
        Assert.False(offEff.VoiceBoostEnabled);
        Assert.False(offEff.IsBoostActive);
        Assert.Equal(0.0f, offEff.EffectiveBoost, 4);

        // Saved child values remain completely untouched
        Assert.True(s.InboundDenoiseEnabled);
        Assert.Equal(0.37f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.82f, s.InboundBoostLevel, 4);

        // Master ON restores exact child state cleanly
        s.InboundCleanEnabled = true;
        var restored = s.GetEffectiveInboundDsp();
        Assert.True(restored.IsDenoiseActive);
        Assert.Equal(0.37f, restored.DenoiseStrength, 4);
        Assert.True(restored.IsBoostActive);
        Assert.Equal(0.82f, restored.EffectiveBoost, 4);
    }

    [Fact]
    public void AllBooleanToggles_CycleOnOffOn_WithoutCrossCorruption()
    {
        var s = new AppSettings();

        // Cycle every boolean setting ON -> OFF -> ON cleanly
        s.MicCleanEnabled = false; Assert.False(s.MicCleanEnabled); s.MicCleanEnabled = true; Assert.True(s.MicCleanEnabled);
        s.OutboundVoiceBoostEnabled = false; Assert.False(s.OutboundVoiceBoostEnabled); s.OutboundVoiceBoostEnabled = true; Assert.True(s.OutboundVoiceBoostEnabled);
        s.InboundCleanEnabled = false; Assert.False(s.InboundCleanEnabled); s.InboundCleanEnabled = true; Assert.True(s.InboundCleanEnabled);
        s.InboundDenoiseEnabled = false; Assert.False(s.InboundDenoiseEnabled); s.InboundDenoiseEnabled = true; Assert.True(s.InboundDenoiseEnabled);
        s.InboundBoostEnabled = true; Assert.True(s.InboundBoostEnabled); s.InboundBoostEnabled = false; Assert.False(s.InboundBoostEnabled); s.InboundBoostEnabled = true; Assert.True(s.InboundBoostEnabled);
        s.LockMicAndCableVolume100 = true; Assert.True(s.LockMicAndCableVolume100); s.LockMicAndCableVolume100 = false; Assert.False(s.LockMicAndCableVolume100); s.LockMicAndCableVolume100 = true; Assert.True(s.LockMicAndCableVolume100);
        s.UiAnimationsEnabled = false; Assert.False(s.UiAnimationsEnabled); s.UiAnimationsEnabled = true; Assert.True(s.UiAnimationsEnabled);
    }

    [Fact]
    public void StudioAndBtBoostPresets_DoNotOverwriteOtherSideSettingsOrSliders()
    {
        var s = new AppSettings
        {
            DenoiseStrength = 0.72f,
            VoiceBoost = 0.80f,
            InboundCleanEnabled = false,
            InboundDenoiseEnabled = false,
            InboundDenoiseStrength = 0.44f,
            InboundBoostEnabled = true,
            InboundBoostLevel = 0.61f,
        };

        s.ApplyBtBoostPreset();
        Assert.True(s.OutboundCleanEnabled);
        Assert.True(s.MicCleanEnabled);
        Assert.Equal(1.0f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(1.0f, s.VoiceBoost, 4);
        Assert.False(s.InboundCleanEnabled);
        Assert.False(s.InboundDenoiseEnabled);
        Assert.Equal(0.44f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.61f, s.InboundBoostLevel, 4);

        s.ApplyStudioPreset();
        Assert.True(s.OutboundCleanEnabled);
        Assert.True(s.MicCleanEnabled);
        Assert.Equal(1.0f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(0.40f, s.VoiceBoost, 4);
        Assert.False(s.InboundCleanEnabled);
        Assert.False(s.InboundDenoiseEnabled);
        Assert.Equal(0.44f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.61f, s.InboundBoostLevel, 4);
    }

    [Fact]
    public void JsonSettingsStore_PersistsAllInboundAndUiAnimationSettings_AndClampsRanges()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vc_inbound_settings_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var store = new JsonSettingsStore(path);
            var settings = new AppSettings
            {
                InboundCleanEnabled = true,
                InboundDenoiseEnabled = false,
                InboundDenoiseStrength = 1.4f, // clamps -> 1.0
                InboundBoostEnabled = true,
                InboundBoostLevel = 0.68f,
                UiAnimationsEnabled = false,
                LockMicAndCableVolume100 = true,
            };

            store.SaveAtomic(settings);
            var loaded = store.LoadOrDefault();

            Assert.True(loaded.InboundCleanEnabled);
            Assert.False(loaded.InboundDenoiseEnabled);
            Assert.Equal(1.0f, loaded.InboundDenoiseStrength, 4);
            Assert.True(loaded.InboundBoostEnabled);
            Assert.Equal(0.68f, loaded.InboundBoostLevel, 4);
            Assert.False(loaded.UiAnimationsEnabled);
            Assert.True(loaded.LockMicAndCableVolume100);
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
    public void OutboundMasterSwitch_OffThenOn_BypassesBothAndPreservesChildStatesAndInbound()
    {
        var s = new AppSettings
        {
            OutboundCleanEnabled = true,
            MicCleanEnabled = true,
            DenoiseStrength = 0.62f,
            OutboundVoiceBoostEnabled = true,
            VoiceBoost = 0.78f,
            InboundCleanEnabled = true,
            InboundDenoiseEnabled = true,
            InboundDenoiseStrength = 0.91f,
            InboundBoostEnabled = true,
            InboundBoostLevel = 0.50f,
        };

        // Master OFF bypasses BOTH Outbound ONNX & Boost without altering children or Inbound
        s.OutboundCleanEnabled = false;
        var offOut = s.GetEffectiveOutboundDsp();
        Assert.False(offOut.DenoiseEnabled);
        Assert.False(offOut.IsDenoiseActive);
        Assert.False(offOut.VoiceBoostEnabled);
        Assert.False(offOut.IsBoostActive);
        Assert.Equal(0.0f, offOut.EffectiveBoost, 4);

        Assert.True(s.MicCleanEnabled);
        Assert.Equal(0.62f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(0.78f, s.VoiceBoost, 4);

        var effIn = s.GetEffectiveInboundDsp();
        Assert.True(effIn.IsDenoiseActive);
        Assert.Equal(0.91f, effIn.DenoiseStrength, 4);
        Assert.True(effIn.IsBoostActive);
        Assert.Equal(0.50f, effIn.EffectiveBoost, 4);

        // Master ON restores exact child state cleanly
        s.OutboundCleanEnabled = true;
        var restored = s.GetEffectiveOutboundDsp();
        Assert.True(restored.IsDenoiseActive);
        Assert.Equal(0.62f, restored.DenoiseStrength, 4);
        Assert.True(restored.IsBoostActive);
        Assert.Equal(0.78f, restored.EffectiveBoost, 4);
    }

    [Fact]
    public void SchemaV2Migration_DefaultsOutboundCleanEnabledTrue_AndPersistsAllInboundTierModes()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vc_schema_v2_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            // Simulate an existing SchemaVersion = 2 JSON file without OutboundCleanEnabled
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 2,
                  "MicCleanEnabled": false,
                  "OutboundVoiceBoostEnabled": true,
                  "DenoiseStrength": 0.70,
                  "VoiceBoost": 0.55,
                  "InboundCleanEnabled": true,
                  "InboundDenoiseEnabled": true,
                  "InboundDenoiseStrength": 1.0,
                  "InboundBoostEnabled": false,
                  "InboundBoostLevel": 0.0
                }
                """);

            var store = new JsonSettingsStore(path);
            var migrated = store.LoadOrDefault();
            Assert.True(migrated.OutboundCleanEnabled);
            Assert.False(migrated.MicCleanEnabled); // child AI Denoise toggle preserved!
            Assert.True(migrated.OutboundVoiceBoostEnabled);
            Assert.Equal(0.70f, migrated.DenoiseStrength, 4);

            // Round-trip every InboundTierSelection pill option cleanly
            foreach (var mode in Enum.GetValues<InboundTierSelection>())
            {
                migrated.InboundTierMode = mode;
                migrated.SchemaVersion = 3;
                store.SaveAtomic(migrated);
                var reloaded = store.LoadOrDefault();
                Assert.Equal(mode, reloaded.InboundTierMode);
                Assert.Equal(3, reloaded.SchemaVersion);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
