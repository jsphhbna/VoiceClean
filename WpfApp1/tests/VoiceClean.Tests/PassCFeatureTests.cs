using VoiceClean.Core.Dsp;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class PassCFeatureTests
{
    [Fact]
    public void Eq5Band_Flat_IsBitExactZeroBypass()
    {
        var eq = new GraphicEqualizer5Band();
        eq.Configure(48_000);
        eq.SetGains(GraphicEqualizer5Band.GetPresetGains(EqPreset.Flat));
        Assert.True(eq.IsBypassed);

        var stereo = new float[2048];
        for (var i = 0; i < stereo.Length; i++)
        {
            stereo[i] = MathF.Sin(i * 0.13f) * 0.4f;
        }

        var expected = stereo.ToArray();
        eq.ProcessInterleavedStereoInPlace(stereo);
        Assert.Equal(expected, stereo);

        var mono = new float[1024];
        for (var i = 0; i < mono.Length; i++) mono[i] = MathF.Cos(i * 0.07f) * 0.3f;
        var expectedMono = mono.ToArray();
        eq.ProcessInPlace(mono);
        Assert.Equal(expectedMono, mono);
    }

    [Fact]
    public void Eq5Band_BassBoostAndGamingPresets_ShapeIntendedFrequencies()
    {
        const int rate = 48_000;

        // Bass Boost: low shelf midpoint at 60 Hz is +3.0 dB (half of +6 dB) -> ~+3.3 dB at 60 Hz, ~+5.5 dB at 35 Hz
        var bassEq = new GraphicEqualizer5Band();
        bassEq.Configure(rate);
        bassEq.SetGains(GraphicEqualizer5Band.GetPresetGains(EqPreset.BassBoost));
        var gain35 = MeasureToneGainDb(bassEq, rate, 35.0);
        bassEq.Reset();
        var gain60 = MeasureToneGainDb(bassEq, rate, 60.0);
        bassEq.Reset();
        var gain3600 = MeasureToneGainDb(bassEq, rate, 3_600.0);
        Assert.True(gain60 > gain3600 + 3.0, $"Expected BassBoost 60 Hz > 3.6 kHz + 3 dB, got {gain60:F2} vs {gain3600:F2}");
        Assert.True(gain35 > gain3600 + 4.5, $"Expected BassBoost 35 Hz shelf > 3.6 kHz + 4.5 dB, got {gain35:F2} vs {gain3600:F2}");

        // Gaming / Footsteps lifts 3.6 kHz relative to 60 Hz
        var gameEq = new GraphicEqualizer5Band();
        gameEq.Configure(rate);
        gameEq.SetGains(GraphicEqualizer5Band.GetPresetGains(EqPreset.GamingFootsteps));
        var game60 = MeasureToneGainDb(gameEq, rate, 60.0);
        gameEq.Reset();
        var game3600 = MeasureToneGainDb(gameEq, rate, 3_600.0);
        Assert.True(game3600 > game60 + 4.0, $"Expected Gaming 3.6 kHz > 60 Hz + 4 dB, got {game3600:F2} vs {game60:F2}");
    }

    [Fact]
    public void Eq5Band_AsymmetricStereo_PreservesFullIsolation_AndMonoFallback()
    {
        const int rate = 48_000;
        const int frames = 4096;
        var eq = new GraphicEqualizer5Band();
        eq.Configure(rate);
        eq.SetGains(8.0f, -6.0f, 4.0f, 9.0f, -5.0f);
        Assert.False(eq.IsBypassed);

        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            stereo[i * 2] = 0.25f * MathF.Sin(2f * MathF.PI * 1_000f * i / rate);
            stereo[(i * 2) + 1] = 0.0f;
        }

        eq.ProcessInterleavedStereoInPlace(stereo);
        var maxR = 0f;
        var maxL = 0f;
        for (var i = 0; i < frames; i++)
        {
            maxL = MathF.Max(maxL, MathF.Abs(stereo[i * 2]));
            maxR = MathF.Max(maxR, MathF.Abs(stereo[(i * 2) + 1]));
        }

        Assert.True(maxL > 0.1f);
        Assert.Equal(0.0f, maxR, 6);

        // Mono 1-ch fallback
        eq.Reset();
        var mono = new float[frames];
        for (var i = 0; i < frames; i++) mono[i] = 0.25f * MathF.Sin(2f * MathF.PI * 1_000f * i / rate);
        eq.ProcessInPlace(mono);
        Assert.All(mono, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void Eq5Band_ClampsOutOfRangeGains_AndChainLimitsPositiveBoostBelowMinus1dBfs()
    {
        var eq = new GraphicEqualizer5Band();
        eq.Configure(48_000);
        eq.SetGains(99.0f, -99.0f, float.NaN, float.PositiveInfinity, 15.0f);
        Assert.Equal(12.0f, eq.GetGainDb(0), 4);
        Assert.Equal(-12.0f, eq.GetGainDb(1), 4);
        Assert.Equal(0.0f, eq.GetGainDb(2), 4);
        Assert.Equal(0.0f, eq.GetGainDb(3), 4);
        Assert.Equal(12.0f, eq.GetGainDb(4), 4);

        // Positive EQ boost on VoiceClarityChain (Inbound) must stay <= -1.0 dBFS via BrickwallLimiter
        var chain = new VoiceClarityChain();
        chain.Configure(48_000, boostAmount: 0.0f, includeInternalHpf: false, isInbound: true);
        chain.SetGraphicEqGains(12.0f, 12.0f, 12.0f, 12.0f, 12.0f);

        var buf = new float[16_000 * 2];
        for (var i = 0; i < 16_000; i++)
        {
            var s = 0.65f * MathF.Sin(2f * MathF.PI * 230f * i / 48_000f);
            buf[i * 2] = s;
            buf[(i * 2) + 1] = -s;
        }

        chain.ProcessInterleavedStereoInPlace(buf, boostAmount: 0.0f);
        var ceiling = MathF.Pow(10.0f, -1.0f / 20.0f);
        Assert.All(buf, s => Assert.InRange(s, -ceiling - 1e-4f, ceiling + 1e-4f));
    }

    [Fact]
    public void MicTestBuffer_CapsAt5Seconds_Under2MB_AndClearsOnClose()
    {
        var buf = new MicTestBuffer();
        buf.BeginRecording(rawSampleRate: 48_000, cleanedSampleRate: 48_000);
        Assert.True(buf.IsRecording);
        Assert.Equal(240_000, buf.RawCapacity);
        Assert.Equal(240_000, buf.CleanedCapacity);
        // Combined buffer RAM <= 2 MB (2 * 240,000 * 4 B = 1,920,000 B)
        Assert.True(((buf.RawCapacity + buf.CleanedCapacity) * sizeof(float)) <= 2 * 1024 * 1024);

        var chunk = new float[48_000];
        Array.Fill(chunk, 0.25f);
        for (var i = 0; i < 7; i++)
        {
            buf.WriteRaw(chunk);
            buf.WriteCleaned(chunk);
        }

        Assert.False(buf.IsRecording); // auto-stopped at 5 s
        Assert.True(buf.IsFull);
        Assert.Equal(240_000, buf.RawRecordedSamples);
        Assert.Equal(240_000, buf.CleanedRecordedSamples);
        Assert.InRange(buf.RawPeakDb, -12.2f, -11.9f);
        Assert.Contains("Healthy", buf.LevelHint);

        buf.ClearAndFree();
        Assert.Equal(0, buf.RawCapacity);
        Assert.Equal(0, buf.CleanedCapacity);
        Assert.Equal(0, buf.RawRecordedSamples);
        Assert.Equal(0, buf.CleanedRecordedSamples);
    }

    [Fact]
    public void HotkeysAndSettings_DefaultUnbound_ValidateDuplicates_AndMigrateLegacySchema3()
    {
        var fresh = new AppSettings();
        Assert.Equal(EqPreset.Flat, fresh.InboundEqPreset);
        Assert.False(fresh.AutoSwitchCallCleanOnCalls);
        Assert.False(fresh.HotkeyToggleAudioPreset.IsBound);
        Assert.False(fresh.HotkeyToggleMicDenoise.IsBound);
        Assert.False(fresh.HotkeyToggleAllBypass.IsBound);
        Assert.False(fresh.HotkeyTogglePower.IsBound);

        // Multiple unbound slots are NOT duplicates
        Assert.False(HotkeyBinding.HasDuplicate([new(), new(), new(), new()], out _, out _));

        // Duplicate bound slots ARE caught
        var b1 = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0x42 };
        var b2 = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0x42 };
        Assert.True(HotkeyBinding.HasDuplicate([b1, new(), b2, new()], out var i0, out var i1));
        Assert.Equal(0, i0);
        Assert.Equal(2, i1);

        // Round-trip + backward-compatible migration of legacy SchemaVersion 3 JSON missing Pass C keys
        var dir = Path.Combine(Path.GetTempPath(), $"vc_passC_settings_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """
                {
                  "SchemaVersion": 3,
                  "OutboundTier": "Balanced",
                  "InboundTierMode": "LowCpu",
                  "VoiceBoost": 0.4
                }
                """);

            var store = new JsonSettingsStore(path);
            var migrated = store.LoadOrDefault();
            Assert.Equal(EqPreset.Flat, migrated.InboundEqPreset);
            Assert.False(migrated.AutoSwitchCallCleanOnCalls);
            Assert.False(migrated.HotkeyToggleAudioPreset.IsBound);

            migrated.InboundEqPreset = EqPreset.BassBoost;
            migrated.InboundEqBand0Db = 6.0f;
            migrated.AutoSwitchCallCleanOnCalls = true;
            migrated.HotkeyToggleAudioPreset = b1;
            store.SaveAtomic(migrated);

            var reloaded = store.LoadOrDefault();
            Assert.Equal(EqPreset.BassBoost, reloaded.InboundEqPreset);
            Assert.Equal(6.0f, reloaded.InboundEqBand0Db, 4);
            Assert.True(reloaded.AutoSwitchCallCleanOnCalls);
            Assert.True(reloaded.HotkeyToggleAudioPreset.Matches(b1));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AutoProfileController_Debounces5Enter10Exit_AndHonorsManualOverride()
    {
        var ctrl = new AutoProfileController(enterTicks: 5, exitTicks: 10);

        // Brief 4-tick call spike (< 1.5 s) does NOT switch
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: true));
        }

        // Release resets active streak
        Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: false));

        // 5 consecutive active ticks switches Speaker Boost -> Call Clean
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: true));
        }

        Assert.Equal(AutoProfileAction.SwitchToCallClean, ctrl.OnPollTick(true, true, true, hasActiveCall: true));
        Assert.True(ctrl.IsAutoCallCleanActive);

        // 9 idle ticks keep Call Clean; 10th idle tick (3.0 s) restores Speaker Boost
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: false));
        }

        Assert.Equal(AutoProfileAction.RestoreToSpeakerBoost, ctrl.OnPollTick(true, true, true, hasActiveCall: false));
        Assert.False(ctrl.IsAutoCallCleanActive);

        // Manual override during active call pauses auto-switching until that call ends
        for (var i = 0; i < 5; i++) ctrl.OnPollTick(true, true, true, hasActiveCall: true);
        Assert.True(ctrl.IsAutoCallCleanActive);
        ctrl.NotifyManualOverride(callCurrentlyActive: true);
        Assert.True(ctrl.IsManualOverridePaused);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: true));
        }

        // Call ends (10 idle ticks) clears override -> next call auto-switches again
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(AutoProfileAction.None, ctrl.OnPollTick(true, true, true, hasActiveCall: false));
        }

        Assert.False(ctrl.IsManualOverridePaused);
        for (var i = 0; i < 4; i++) ctrl.OnPollTick(true, true, true, hasActiveCall: true);
        Assert.Equal(AutoProfileAction.SwitchToCallClean, ctrl.OnPollTick(true, true, true, hasActiveCall: true));
    }

    private static double MeasureToneGainDb(GraphicEqualizer5Band eq, int sampleRate, double freqHz)
    {
        var frames = sampleRate / 2;
        var stereo = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var s = 0.25f * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / sampleRate));
            stereo[i * 2] = s;
            stereo[(i * 2) + 1] = s;
        }

        double inSq = 0, outSq = 0;
        var start = frames / 2;
        for (var i = start; i < frames; i++) inSq += stereo[i * 2] * stereo[i * 2];

        eq.ProcessInterleavedStereoInPlace(stereo);
        for (var i = start; i < frames; i++) outSq += stereo[i * 2] * stereo[i * 2];

        return 10.0 * Math.Log10(Math.Max(outSq, 1e-12) / Math.Max(inSq, 1e-12));
    }
}
