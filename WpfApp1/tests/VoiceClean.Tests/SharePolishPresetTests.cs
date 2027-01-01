using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class SharePolishPresetTests
{
    [Fact]
    public void SpeakerBoostPreset_DisablesInboundDenoiseSets70PctBoost_AndNeverTouchesOutbound()
    {
        var s = new AppSettings
        {
            OutboundCleanEnabled = true,
            MicCleanEnabled = true,
            DenoiseStrength = 0.83f,
            OutboundVoiceBoostEnabled = false,
            VoiceBoost = 0.52f,
            InboundCleanEnabled = false,
            InboundDenoiseEnabled = true,
            InboundDenoiseStrength = 0.91f,
            InboundBoostEnabled = false,
            InboundBoostLevel = 0.15f,
        };

        s.ApplySpeakerBoostPreset();

        Assert.True(s.InboundCleanEnabled);
        Assert.False(s.InboundDenoiseEnabled);
        Assert.Equal(0.91f, s.InboundDenoiseStrength, 4); // saved strength preserved
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.70f, s.InboundBoostLevel, 4);

        var effIn = s.GetEffectiveInboundDsp();
        Assert.False(effIn.IsDenoiseActive);
        Assert.True(effIn.IsBoostActive);
        Assert.Equal(0.70f, effIn.EffectiveBoost, 4);

        // Outbound completely untouched
        Assert.True(s.OutboundCleanEnabled);
        Assert.True(s.MicCleanEnabled);
        Assert.Equal(0.83f, s.DenoiseStrength, 4);
        Assert.False(s.OutboundVoiceBoostEnabled);
        Assert.Equal(0.52f, s.VoiceBoost, 4);
    }

    [Fact]
    public void CallCleanPreset_EnablesInboundDenoise100PctAnd40PctBoost_AndNeverTouchesOutbound()
    {
        var s = new AppSettings
        {
            OutboundCleanEnabled = false,
            MicCleanEnabled = false,
            DenoiseStrength = 0.35f,
            OutboundVoiceBoostEnabled = true,
            VoiceBoost = 0.77f,
            InboundCleanEnabled = false,
            InboundDenoiseEnabled = false,
            InboundDenoiseStrength = 0.40f,
            InboundBoostEnabled = false,
            InboundBoostLevel = 0.88f,
        };

        s.ApplyCallCleanPreset();

        Assert.True(s.InboundCleanEnabled);
        Assert.True(s.InboundDenoiseEnabled);
        Assert.Equal(1.0f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.40f, s.InboundBoostLevel, 4);

        var effIn = s.GetEffectiveInboundDsp();
        Assert.True(effIn.IsDenoiseActive);
        Assert.Equal(1.0f, effIn.DenoiseStrength, 4);
        Assert.True(effIn.IsBoostActive);
        Assert.Equal(0.40f, effIn.EffectiveBoost, 4);

        // Outbound completely untouched
        Assert.False(s.OutboundCleanEnabled);
        Assert.False(s.MicCleanEnabled);
        Assert.Equal(0.35f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(0.77f, s.VoiceBoost, 4);
    }

    [Fact]
    public void MicCleanAndLoudMicPresets_SetExactValuesAndNeverTouchInbound()
    {
        var s = new AppSettings
        {
            OutboundCleanEnabled = false,
            MicCleanEnabled = false,
            DenoiseStrength = 0.68f,
            OutboundVoiceBoostEnabled = false,
            VoiceBoost = 0.75f,
            InboundCleanEnabled = true,
            InboundDenoiseEnabled = false,
            InboundDenoiseStrength = 0.33f,
            InboundBoostEnabled = true,
            InboundBoostLevel = 0.70f,
        };

        // Loud Mic (ApplyBtBoostPreset): 100% Noise Removal + 100% Volume Boost
        s.ApplyBtBoostPreset();
        Assert.True(s.OutboundCleanEnabled);
        Assert.True(s.MicCleanEnabled);
        Assert.Equal(1.0f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(1.0f, s.VoiceBoost, 4);
        Assert.True(s.InboundCleanEnabled);
        Assert.False(s.InboundDenoiseEnabled);
        Assert.Equal(0.33f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.70f, s.InboundBoostLevel, 4);

        // Clean (ApplyStudioPreset): 100% Noise Removal + 40% Volume Boost
        s.OutboundCleanEnabled = false;
        s.MicCleanEnabled = false;
        s.DenoiseStrength = 0.20f;
        s.ApplyStudioPreset();
        Assert.True(s.OutboundCleanEnabled);
        Assert.True(s.MicCleanEnabled);
        Assert.Equal(1.0f, s.DenoiseStrength, 4);
        Assert.True(s.OutboundVoiceBoostEnabled);
        Assert.Equal(0.40f, s.VoiceBoost, 4);
        Assert.True(s.InboundCleanEnabled);
        Assert.False(s.InboundDenoiseEnabled);
        Assert.Equal(0.33f, s.InboundDenoiseStrength, 4);
        Assert.True(s.InboundBoostEnabled);
        Assert.Equal(0.70f, s.InboundBoostLevel, 4);
    }

    [Fact]
    public void ExistingSettingsJsonKeys_LoadAndSaveCleanlyWithoutSchemaBreak()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"vc_share_polish_json_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 3,
                  "OutboundCleanEnabled": true,
                  "MicCleanEnabled": true,
                  "OutboundVoiceBoostEnabled": true,
                  "DenoiseStrength": 0.90,
                  "VoiceBoost": 0.75,
                  "InboundCleanEnabled": true,
                  "InboundDenoiseEnabled": false,
                  "InboundDenoiseStrength": 1.0,
                  "InboundBoostEnabled": true,
                  "InboundBoostLevel": 0.70,
                  "OutboundTier": "Balanced",
                  "InboundTierMode": "LowCpu",
                  "OutputMode": "CallsOnly",
                  "CallsOnlySleep": true,
                  "LockMicAndCableVolume100": true,
                  "UiAnimationsEnabled": true
                }
                """);

            var store = new JsonSettingsStore(path);
            var loaded = store.LoadOrDefault();
            Assert.Equal(PerformanceTier.Balanced, loaded.OutboundTier);
            Assert.Equal(InboundTierSelection.LowCpu, loaded.InboundTierMode);
            Assert.True(loaded.CallsOnlySleep);
            Assert.False(loaded.InboundDenoiseEnabled);
            Assert.Equal(0.70f, loaded.InboundBoostLevel, 4);

            store.SaveAtomic(loaded);
            var raw = File.ReadAllText(path);
            Assert.Contains("\"MicCleanEnabled\"", raw);
            Assert.Contains("\"OutboundVoiceBoostEnabled\"", raw);
            Assert.Contains("\"InboundDenoiseEnabled\"", raw);
            Assert.Contains("\"InboundBoostLevel\"", raw);
            Assert.Contains("\"CallsOnlySleep\"", raw);
            Assert.Contains("\"LockMicAndCableVolume100\"", raw);
            Assert.Contains("\"UiAnimationsEnabled\"", raw);
            Assert.Contains("\"SchemaVersion\": 3", raw);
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
