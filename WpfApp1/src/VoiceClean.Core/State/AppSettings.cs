using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;

namespace VoiceClean.Core.State;

public sealed class HotkeyBinding
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    public uint Modifiers { get; set; }

    public uint VirtualKey { get; set; }

    [JsonIgnore]
    public bool IsBound => VirtualKey != 0;

    public bool Matches(HotkeyBinding? other) =>
        other is not null && IsBound && other.IsBound && Modifiers == other.Modifiers && VirtualKey == other.VirtualKey;

    public static bool HasDuplicate(IReadOnlyList<HotkeyBinding> bindings, out int firstIndex, out int secondIndex)
    {
        for (var i = 0; i < bindings.Count; i++)
        {
            if (!bindings[i].IsBound) continue;
            for (var j = i + 1; j < bindings.Count; j++)
            {
                if (bindings[i].Matches(bindings[j]))
                {
                    firstIndex = i;
                    secondIndex = j;
                    return true;
                }
            }
        }

        firstIndex = -1;
        secondIndex = -1;
        return false;
    }

    public static string Format(HotkeyBinding binding, Func<uint, string> vkToName)
    {
        if (!binding.IsBound)
        {
            return "Unbound";
        }

        var parts = new List<string>(5);
        if ((binding.Modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((binding.Modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((binding.Modifiers & ModShift) != 0) parts.Add("Shift");
        if ((binding.Modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(vkToName(binding.VirtualKey));
        return string.Join(" + ", parts);
    }
}

public enum InboundTierSelection
{
    MatchMic = 0,
    LowCpu = 1,
    Balanced = 2,
    High = 3,
}

public readonly record struct EffectiveDspState(
    bool DenoiseEnabled,
    float DenoiseStrength,
    bool VoiceBoostEnabled,
    float VoiceBoostLevel)
{
    public bool IsDenoiseActive => DenoiseEnabled && DenoiseStrength > 0.001f;

    public bool IsBoostActive => VoiceBoostEnabled && VoiceBoostLevel > 0.001f;

    public float EffectiveBoost => IsBoostActive ? VoiceBoostLevel : 0.0f;
}

public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 3;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    // Outbound (Mic Clean)
    public bool OutboundCleanEnabled { get; set; } = true; // Master bypass for Mic Clean (You)

    public bool MicCleanEnabled { get; set; } = true; // Child AI Denoise toggle

    public bool OutboundVoiceBoostEnabled { get; set; } = true; // Child Voice Boost toggle

    public float DenoiseStrength { get; set; } = 0.65f;

    public float VoiceBoost { get; set; } = 0.45f;

    // Inbound (Other Side Clean) — strictly independent from Mic controls
    public bool InboundCleanEnabled { get; set; } = true; // Master bypass for Other Side Clean

    public bool InboundDenoiseEnabled { get; set; } = true;

    public float InboundDenoiseStrength { get; set; } = 1.0f; // 100%

    public bool InboundBoostEnabled { get; set; } // Default false so loud media isn't blasted unexpectedly

    public float InboundBoostLevel { get; set; } // Default 0%

    public PerformanceTier OutboundTier { get; set; } = PerformanceTier.Balanced;

    public InboundTierSelection InboundTierMode { get; set; } = InboundTierSelection.LowCpu;

    public OutputRoutingMode OutputMode { get; set; } = OutputRoutingMode.CallsOnly;

    public bool CallsOnlySleep { get; set; } = true;

    public bool AutoFollowDeviceChanges { get; set; } = true;

    public bool PreferLaptopMicWithBtOutput { get; set; }

    public DevicePreference? SelectedCaptureDevice { get; set; }

    public DevicePreference? SelectedRenderDevice { get; set; }

    public bool StartWithWindows { get; set; }

    public bool LockMicAndCableVolume100 { get; set; }

    public bool UiAnimationsEnabled { get; set; } = true;

    public bool TipBannerDismissed { get; set; }

    // Pass C: 5-band stereo graphic EQ (Speakers & Calls) — defaults Flat (zero-CPU bypass)
    public EqPreset InboundEqPreset { get; set; } = EqPreset.Flat;

    public float InboundEqBand0Db { get; set; } // 60 Hz

    public float InboundEqBand1Db { get; set; } // 230 Hz

    public float InboundEqBand2Db { get; set; } // 910 Hz

    public float InboundEqBand3Db { get; set; } // 3.6 kHz

    public float InboundEqBand4Db { get; set; } // 14 kHz

    // Pass C: Opt-in smart auto-profile switching on active calls (default OFF)
    public bool AutoSwitchCallCleanOnCalls { get; set; }

    // Pass C: Global keyboard hotkeys (all default Unbound)
    public HotkeyBinding HotkeyToggleAudioPreset { get; set; } = new();

    public HotkeyBinding HotkeyToggleMicDenoise { get; set; } = new();

    public HotkeyBinding HotkeyToggleAllBypass { get; set; } = new();

    public HotkeyBinding HotkeyTogglePower { get; set; } = new();

    public static bool ShouldSleepOutbound(
        OutputRoutingMode outputMode,
        bool callsOnlySleep,
        bool hasActiveVirtualMicConsumer) =>
        outputMode == OutputRoutingMode.CallsOnly
        && callsOnlySleep
        && !hasActiveVirtualMicConsumer;

    public static PerformanceTier ResolveInboundTier(PerformanceTier outboundTier, InboundTierSelection selection) =>
        selection switch
        {
            InboundTierSelection.LowCpu => PerformanceTier.LowCpu,
            InboundTierSelection.Balanced => PerformanceTier.Balanced,
            InboundTierSelection.High => PerformanceTier.High,
            _ => outboundTier,
        };

    public EffectiveDspState GetEffectiveOutboundDsp() => OutboundCleanEnabled
        ? new(
            DenoiseEnabled: MicCleanEnabled,
            DenoiseStrength: Math.Clamp(DenoiseStrength, 0.0f, 1.0f),
            VoiceBoostEnabled: OutboundVoiceBoostEnabled,
            VoiceBoostLevel: Math.Clamp(VoiceBoost, 0.0f, 1.0f))
        : new(
            DenoiseEnabled: false,
            DenoiseStrength: Math.Clamp(DenoiseStrength, 0.0f, 1.0f),
            VoiceBoostEnabled: false,
            VoiceBoostLevel: Math.Clamp(VoiceBoost, 0.0f, 1.0f));

    public EffectiveDspState GetEffectiveInboundDsp() => InboundCleanEnabled
        ? new(
            DenoiseEnabled: InboundDenoiseEnabled,
            DenoiseStrength: Math.Clamp(InboundDenoiseStrength, 0.0f, 1.0f),
            VoiceBoostEnabled: InboundBoostEnabled,
            VoiceBoostLevel: Math.Clamp(InboundBoostLevel, 0.0f, 1.0f))
        : new(
            DenoiseEnabled: false,
            DenoiseStrength: Math.Clamp(InboundDenoiseStrength, 0.0f, 1.0f),
            VoiceBoostEnabled: false,
            VoiceBoostLevel: Math.Clamp(InboundBoostLevel, 0.0f, 1.0f));

    /// <summary>
    /// Applies Outbound "Clean" preset (100% Noise Removal + 40% Volume Boost)
    /// symmetrically with Call Clean, without touching any Speakers &amp; Calls setting.
    /// </summary>
    public void ApplyStudioPreset()
    {
        OutboundCleanEnabled = true;
        MicCleanEnabled = true;
        DenoiseStrength = 1.0f;
        OutboundVoiceBoostEnabled = true;
        VoiceBoost = 0.40f;
    }

    /// <summary>
    /// Applies Outbound "Loud Mic" preset (100% Noise Removal + 100% Volume Boost)
    /// for quiet built-in laptop mics or Bluetooth headsets, without touching Speakers &amp; Calls.
    /// </summary>
    public void ApplyBtBoostPreset()
    {
        OutboundCleanEnabled = true;
        MicCleanEnabled = true;
        DenoiseStrength = 1.0f;
        OutboundVoiceBoostEnabled = true;
        VoiceBoost = 1.0f;
    }

    /// <summary>
    /// Applies Inbound "Speaker Boost" preset without touching any Your Microphone setting.
    /// Disables Speaker Noise Removal (unloads ONNX model, near-0% CPU, keeps music/game SFX intact)
    /// and sets Volume Boost to 70% clean punch.
    /// </summary>
    public void ApplySpeakerBoostPreset()
    {
        InboundCleanEnabled = true;
        InboundDenoiseEnabled = false;
        InboundBoostEnabled = true;
        InboundBoostLevel = 0.70f;
    }

    /// <summary>
    /// Applies Inbound "Call Clean" preset without touching any Your Microphone setting.
    /// Enables Speaker Noise Removal at 100% and sets Volume Boost to 40%.
    /// </summary>
    public void ApplyCallCleanPreset()
    {
        InboundCleanEnabled = true;
        InboundDenoiseEnabled = true;
        InboundDenoiseStrength = 1.0f;
        InboundBoostEnabled = true;
        InboundBoostLevel = 0.40f;
    }

    public AppSettings ClampValues()
    {
        DenoiseStrength = Math.Clamp(DenoiseStrength, 0.0f, 1.0f);
        VoiceBoost = Math.Clamp(VoiceBoost, 0.0f, 1.0f);
        InboundDenoiseStrength = Math.Clamp(InboundDenoiseStrength, 0.0f, 1.0f);
        InboundBoostLevel = Math.Clamp(InboundBoostLevel, 0.0f, 1.0f);
        InboundEqBand0Db = GraphicEqualizer5Band.ClampGain(InboundEqBand0Db);
        InboundEqBand1Db = GraphicEqualizer5Band.ClampGain(InboundEqBand1Db);
        InboundEqBand2Db = GraphicEqualizer5Band.ClampGain(InboundEqBand2Db);
        InboundEqBand3Db = GraphicEqualizer5Band.ClampGain(InboundEqBand3Db);
        InboundEqBand4Db = GraphicEqualizer5Band.ClampGain(InboundEqBand4Db);
        HotkeyToggleAudioPreset ??= new HotkeyBinding();
        HotkeyToggleMicDenoise ??= new HotkeyBinding();
        HotkeyToggleAllBypass ??= new HotkeyBinding();
        HotkeyTogglePower ??= new HotkeyBinding();
        return this;
    }
}

/// <summary>
/// Atomically persists user preferences in %LocalAppData%\VoiceClean\settings.json
/// (kept strictly separate from recovery_state.json).
/// </summary>
public sealed class JsonSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;

    public JsonSettingsStore(string? filePath = null)
    {
        _filePath = filePath ?? GetDefaultPath();
    }

    public string FilePath => _filePath;

    public static string GetDefaultPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VoiceClean", "settings.json");
    }

    public AppSettings LoadOrDefault()
    {
        if (!File.Exists(_filePath))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            return (JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings()).ClampValues();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void SaveAtomic(AppSettings settings)
    {
        settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
        settings.ClampValues();
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }
}
