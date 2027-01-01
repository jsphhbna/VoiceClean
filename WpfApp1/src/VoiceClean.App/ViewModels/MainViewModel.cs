using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using VoiceClean.App.Controls;
using VoiceClean.App.Services;
using VoiceClean.App.Tray;
using VoiceClean.Audio.Devices;
using VoiceClean.Audio.Engine;
using VoiceClean.Audio.Logging;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace VoiceClean.App.ViewModels;

public sealed record DeviceItem(string Id, string FriendlyName, string? ContainerId, int SampleRate, int Channels, bool IsBtHfp, bool IsBtStereo)
{
    public string DisplayLabel => IsBtHfp
        ? $"{FriendlyName}  [HFP {SampleRate / 1000.0:0.#} kHz]"
        : IsBtStereo
            ? $"{FriendlyName}  [A2DP {SampleRate / 1000.0:0.#} kHz]"
            : $"{FriendlyName}  [{SampleRate / 1000.0:0.#} kHz]";

    public override string ToString() => DisplayLabel;
}

public sealed record InboundTierChoice(InboundTierSelection Value, string Label)
{
    public override string ToString() => Label;
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush BrushOff = Freeze(new(Color.FromRgb(100, 112, 130)));
    private static readonly SolidColorBrush BrushActive = Freeze(new(Color.FromRgb(20, 227, 194)));
    private static readonly SolidColorBrush BrushWarn = Freeze(new(Color.FromRgb(245, 158, 11)));
    private static readonly SolidColorBrush BrushErr = Freeze(new(Color.FromRgb(239, 68, 68)));

    private readonly DualPipelineHost _host;
    private readonly JsonSettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly BoundedFileLogger _logger;
    private readonly TrayIconService _tray;
    private readonly Action<Action> _dispatchToUi;
    private readonly AutoProfileController _autoProfile = new();
    private readonly MicTestBuffer _micTestBuffer = new();
    private readonly MicTestPlaybackService _micTestPlayer = new();
    private Func<Dictionary<int, string>>? _hotkeyApplier;
    private Timer? _micTestTimer;

    private readonly Process _selfProcess = Process.GetCurrentProcess();
    private TimeSpan _lastCpuTime;
    private long _lastCpuTimestamp;
    private double _cachedCpuPct;
    private Timer? _backgroundGuardTimer;
    private int _volumePollInFlight;
    private string? _lowCaptureId;
    private string? _lowCableOutputId;
    private string? _lowRenderId;
    private bool _isHfpVolumeLow;
    private bool _isCableVolumeLow;
    private bool _isRenderVolumeLow;
    private bool _isOutboundSleeping;
    private string _hfpVolumeBadgeText = string.Empty;
    private string _cableVolumeBadgeText = string.Empty;
    private string _renderVolumeBadgeText = string.Empty;

    private bool _isBusy;
    private bool _isActive;
    private string _statusBadgeText = "Off";
    private Brush _statusBadgeBrush = BrushOff;
    private string _statusSubtitle = "Ready — hit Turn ON to route calls cleanly";
    private string _activeSampleRateBadge = "—";
    private string _cableWarningText = string.Empty;
    private bool _hasCableWarning;
    private bool _isCpuOverloaded;
    private string _micConsumerText = "Press power to start";
    private bool _micConsumerWarning;
    private string _inboundStatusBarText = "Press power to start";
    private double _micRawMeter;
    private double _micCleanMeter;
    private double _inRawMeter;
    private double _inCleanMeter;
    private string _micRawDbText = "-∞ dB";
    private string _micCleanDbText = "-∞ dB";
    private string _inRawDbText = "-∞ dB";
    private string _inCleanDbText = "-∞ dB";
    private string _telemetryText = "CPU: 0.0%   |   Out RTF: —   |   In RTF: —   |   Est. Latency: —   |   Underruns: 0";
    private string _cpuReadout = "0.0%";
    private string _outRtfReadout = "—";
    private string _inRtfReadout = "—";
    private string _latencyReadout = "—";
    private long _underrunsCount;
    private long _renderOverflowsCount;
    private long _discontinuitiesCount;
    private bool _hasDowngradeNotice;
    private string _downgradeNoticeText = string.Empty;
    private bool _isMicHoldRaw;
    private bool _isSpeakerHoldRaw;
    private bool _isMicTestRecording;
    private bool _isMicTestPlaying;
    private bool _hasMicTestClip;
    private bool _micTestUseCleaned = true;
    private double _micTestProgressSeconds;
    private string _micTestLevelHint = "Press Record (5 s) and speak naturally.";
    private string _micTestStatusText = "Ready";
    private bool _micTestWarning;
    private bool _isAutoProfileCallCleanActive;
    private string _hotkeyWarningText = string.Empty;
    private bool _hasHotkeyWarning;
    private bool _suppressAutoProfileOverride;
    private string _runtimeErrorText = string.Empty;
    private bool _hasRuntimeError;
    private DeviceItem? _selectedInputDevice;
    private DeviceItem? _selectedOutputDevice;
    private bool _suppressDeviceSwitch;

    public MainViewModel(
        DualPipelineHost host,
        JsonSettingsStore settingsStore,
        AppSettings settings,
        BoundedFileLogger logger,
        TrayIconService tray,
        Action<Action> dispatchToUi)
    {
        _host = host;
        _settingsStore = settingsStore;
        _settings = settings;
        _logger = logger;
        _tray = tray;
        _dispatchToUi = dispatchToUi;

        _lastCpuTime = _selfProcess.TotalProcessorTime;
        _lastCpuTimestamp = Stopwatch.GetTimestamp();
        UiMotion.AnimationsEnabled = _settings.UiAnimationsEnabled;

        InboundTierChoices =
        [
            new(InboundTierSelection.MatchMic, "Same as Mic"),
            new(InboundTierSelection.LowCpu, "Light 16k"),
            new(InboundTierSelection.Balanced, "Balanced 48k"),
            new(InboundTierSelection.High, "Ultra 48k"),
        ];

        _host.StatusChanged += OnHostStatusChanged;
        _host.RecoveryMessage += OnHostRecoveryMessage;
        _host.AutoDowngradeChanged += OnAutoDowngradeChanged;
        _host.MicConsumers.SnapshotUpdated += OnMicConsumersUpdated;
        _micTestPlayer.PlaybackEnded += OnMicTestPlaybackEnded;

        RefreshDevicesAndCables();
        SyncTrayState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DeviceItem> InputDevices { get; } = [];

    public ObservableCollection<DeviceItem> OutputDevices { get; } = [];

    public IReadOnlyList<InboundTierChoice> InboundTierChoices { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set { if (SetField(ref _isBusy, value)) OnPropertyChanged(nameof(MasterButtonText)); }
    }

    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (SetField(ref _isActive, value))
            {
                OnPropertyChanged(nameof(MasterButtonText));
                OnPropertyChanged(nameof(CanStartMicTest));
            }
        }
    }

    public string MasterButtonText => IsBusy
        ? "Working..."
        : IsActive
            ? "ACTIVE  —  Click to Turn OFF"
            : "Turn ON";

    public string PowerHeadline => IsBusy
        ? "SWITCHING"
        : _host.Status == EngineStatus.Recovering
            ? "RECOVERING"
            : _host.Status == EngineStatus.Error
                ? "ERROR"
                : IsActive
                    ? "ACTIVE"
                    : "READY";

    public string RouteSummaryText
    {
        get
        {
            var cap = IsActive ? _host.ActiveCaptureEndpoint?.FriendlyName : SelectedInputDevice?.FriendlyName;
            var ren = IsActive ? _host.ActiveRenderEndpoint?.FriendlyName : SelectedOutputDevice?.FriendlyName;
            if (string.IsNullOrWhiteSpace(cap) || string.IsNullOrWhiteSpace(ren))
            {
                return "Select physical mic and output in Settings";
            }

            return $"{cap}  →  {ren}";
        }
    }

    public string RouteTooltipText => $"Input: {(IsActive ? _host.ActiveCaptureEndpoint?.FriendlyName : SelectedInputDevice?.FriendlyName) ?? "—"}\nOutput: {(IsActive ? _host.ActiveRenderEndpoint?.FriendlyName : SelectedOutputDevice?.FriendlyName) ?? "—"}\nMode: {(_settings.OutputMode == OutputRoutingMode.ForceAllOutput ? "Force All Output" : "Calls Only")}";

    public string StatusBadgeText { get => _statusBadgeText; private set => SetField(ref _statusBadgeText, value); }
    public Brush StatusBadgeBrush { get => _statusBadgeBrush; private set => SetField(ref _statusBadgeBrush, value); }
    public string StatusSubtitle { get => _statusSubtitle; private set => SetField(ref _statusSubtitle, value); }
    public string ActiveSampleRateBadge { get => _activeSampleRateBadge; private set => SetField(ref _activeSampleRateBadge, value); }
    public bool HasCableWarning { get => _hasCableWarning; private set { if (SetField(ref _hasCableWarning, value)) OnPropertyChanged(nameof(CableStatusLabel)); } }
    public string CableStatusLabel => HasCableWarning ? "Cable Warn" : "Cables OK";
    public string CableWarningText { get => _cableWarningText; private set => SetField(ref _cableWarningText, value); }
    public bool IsCpuOverloaded { get => _isCpuOverloaded; private set => SetField(ref _isCpuOverloaded, value); }
    public bool HasRuntimeError { get => _hasRuntimeError; private set => SetField(ref _hasRuntimeError, value); }
    public string RuntimeErrorText { get => _runtimeErrorText; private set => SetField(ref _runtimeErrorText, value); }

    public string MicConsumerText { get => _micConsumerText; private set => SetField(ref _micConsumerText, value); }
    public bool MicConsumerWarning { get => _micConsumerWarning; private set => SetField(ref _micConsumerWarning, value); }
    public string InboundStatusBarText { get => _inboundStatusBarText; private set => SetField(ref _inboundStatusBarText, value); }

    public double MicRawMeter { get => _micRawMeter; private set => SetField(ref _micRawMeter, value); }
    public double MicCleanMeter { get => _micCleanMeter; private set => SetField(ref _micCleanMeter, value); }
    public double InRawMeter { get => _inRawMeter; private set => SetField(ref _inRawMeter, value); }
    public double InCleanMeter { get => _inCleanMeter; private set => SetField(ref _inCleanMeter, value); }

    public string MicRawDbText { get => _micRawDbText; private set => SetField(ref _micRawDbText, value); }
    public string MicCleanDbText { get => _micCleanDbText; private set => SetField(ref _micCleanDbText, value); }
    public string InRawDbText { get => _inRawDbText; private set => SetField(ref _inRawDbText, value); }
    public string InCleanDbText { get => _inCleanDbText; private set => SetField(ref _inCleanDbText, value); }
    public string TelemetryText { get => _telemetryText; private set => SetField(ref _telemetryText, value); }
    public string CpuReadout { get => _cpuReadout; private set => SetField(ref _cpuReadout, value); }
    public string OutRtfReadout { get => _outRtfReadout; private set => SetField(ref _outRtfReadout, value); }
    public string InRtfReadout { get => _inRtfReadout; private set => SetField(ref _inRtfReadout, value); }
    public string LatencyReadout { get => _latencyReadout; private set => SetField(ref _latencyReadout, value); }
    public long UnderrunsCount { get => _underrunsCount; private set { if (SetField(ref _underrunsCount, value)) OnPropertyChanged(nameof(IsUnderrunAlert)); } }
    public bool IsUnderrunAlert => _underrunsCount > 0;
    public long RenderOverflowsCount { get => _renderOverflowsCount; private set { if (SetField(ref _renderOverflowsCount, value)) OnPropertyChanged(nameof(IsOverflowAlert)); } }
    public bool IsOverflowAlert => _renderOverflowsCount > 0;
    public long DiscontinuitiesCount { get => _discontinuitiesCount; private set { if (SetField(ref _discontinuitiesCount, value)) OnPropertyChanged(nameof(IsDiscontinuityAlert)); } }
    public bool IsDiscontinuityAlert => _discontinuitiesCount > 0;
    public bool HasDowngradeNotice { get => _hasDowngradeNotice; private set => SetField(ref _hasDowngradeNotice, value); }
    public string DowngradeNoticeText { get => _downgradeNoticeText; private set => SetField(ref _downgradeNoticeText, value); }

    // -------------------------------------------------------------------------
    // Pass C: 5-Band Stereo Graphic EQ (Speakers & Calls)
    // -------------------------------------------------------------------------
    public EqPreset InboundEqPreset => _settings.InboundEqPreset;
    public bool IsEqNonFlat =>
        MathF.Abs(_settings.InboundEqBand0Db) > 0.05f
        || MathF.Abs(_settings.InboundEqBand1Db) > 0.05f
        || MathF.Abs(_settings.InboundEqBand2Db) > 0.05f
        || MathF.Abs(_settings.InboundEqBand3Db) > 0.05f
        || MathF.Abs(_settings.InboundEqBand4Db) > 0.05f;

    public bool IsEqFlatActive => _settings.InboundEqPreset == EqPreset.Flat;
    public bool IsEqMusicActive => _settings.InboundEqPreset == EqPreset.Music;
    public bool IsEqGamingActive => _settings.InboundEqPreset == EqPreset.GamingFootsteps;
    public bool IsEqBassActive => _settings.InboundEqPreset == EqPreset.BassBoost;
    public bool IsEqVoiceActive => _settings.InboundEqPreset == EqPreset.VoicePodcast;
    public bool IsEqMoviesActive => _settings.InboundEqPreset == EqPreset.Movies;

    public double EqBand0Db { get => _settings.InboundEqBand0Db; set => SetEqBand(0, value); }
    public double EqBand1Db { get => _settings.InboundEqBand1Db; set => SetEqBand(1, value); }
    public double EqBand2Db { get => _settings.InboundEqBand2Db; set => SetEqBand(2, value); }
    public double EqBand3Db { get => _settings.InboundEqBand3Db; set => SetEqBand(3, value); }
    public double EqBand4Db { get => _settings.InboundEqBand4Db; set => SetEqBand(4, value); }

    public string EqBand0Label => FormatEqDb(_settings.InboundEqBand0Db);
    public string EqBand1Label => FormatEqDb(_settings.InboundEqBand1Db);
    public string EqBand2Label => FormatEqDb(_settings.InboundEqBand2Db);
    public string EqBand3Label => FormatEqDb(_settings.InboundEqBand3Db);
    public string EqBand4Label => FormatEqDb(_settings.InboundEqBand4Db);

    public void ApplyEqPreset(EqPreset preset)
    {
        var g = GraphicEqualizer5Band.GetPresetGains(preset);
        _settings.InboundEqPreset = preset;
        _settings.InboundEqBand0Db = g[0];
        _settings.InboundEqBand1Db = g[1];
        _settings.InboundEqBand2Db = g[2];
        _settings.InboundEqBand3Db = g[3];
        _settings.InboundEqBand4Db = g[4];
        ApplyLiveInboundEq();
        SaveSettings();
        NotifyEqChanged();
    }

    public void ResetEq() => ApplyEqPreset(EqPreset.Flat);

    private void SetEqBand(int index, double value)
    {
        var clamped = GraphicEqualizer5Band.ClampGain((float)Math.Round(value * 2.0) / 2.0f);
        switch (index)
        {
            case 0: if (MathF.Abs(_settings.InboundEqBand0Db - clamped) < 0.01f) return; _settings.InboundEqBand0Db = clamped; break;
            case 1: if (MathF.Abs(_settings.InboundEqBand1Db - clamped) < 0.01f) return; _settings.InboundEqBand1Db = clamped; break;
            case 2: if (MathF.Abs(_settings.InboundEqBand2Db - clamped) < 0.01f) return; _settings.InboundEqBand2Db = clamped; break;
            case 3: if (MathF.Abs(_settings.InboundEqBand3Db - clamped) < 0.01f) return; _settings.InboundEqBand3Db = clamped; break;
            case 4: if (MathF.Abs(_settings.InboundEqBand4Db - clamped) < 0.01f) return; _settings.InboundEqBand4Db = clamped; break;
            default: return;
        }

        ReadOnlySpan<float> all =
        [
            _settings.InboundEqBand0Db,
            _settings.InboundEqBand1Db,
            _settings.InboundEqBand2Db,
            _settings.InboundEqBand3Db,
            _settings.InboundEqBand4Db,
        ];
        _settings.InboundEqPreset = GraphicEqualizer5Band.MatchPreset(all);
        ApplyLiveInboundEq();
        SaveSettings();
        NotifyEqChanged();
    }

    private void NotifyEqChanged()
    {
        OnPropertyChanged(nameof(InboundEqPreset));
        OnPropertyChanged(nameof(IsEqNonFlat));
        OnPropertyChanged(nameof(IsEqFlatActive));
        OnPropertyChanged(nameof(IsEqMusicActive));
        OnPropertyChanged(nameof(IsEqGamingActive));
        OnPropertyChanged(nameof(IsEqBassActive));
        OnPropertyChanged(nameof(IsEqVoiceActive));
        OnPropertyChanged(nameof(IsEqMoviesActive));
        OnPropertyChanged(nameof(EqBand0Db));
        OnPropertyChanged(nameof(EqBand1Db));
        OnPropertyChanged(nameof(EqBand2Db));
        OnPropertyChanged(nameof(EqBand3Db));
        OnPropertyChanged(nameof(EqBand4Db));
        OnPropertyChanged(nameof(EqBand0Label));
        OnPropertyChanged(nameof(EqBand1Label));
        OnPropertyChanged(nameof(EqBand2Label));
        OnPropertyChanged(nameof(EqBand3Label));
        OnPropertyChanged(nameof(EqBand4Label));
    }

    private void ApplyLiveInboundEq() =>
        _host.SetInboundGraphicEq(
            _settings.InboundEqBand0Db,
            _settings.InboundEqBand1Db,
            _settings.InboundEqBand2Db,
            _settings.InboundEqBand3Db,
            _settings.InboundEqBand4Db);

    private static string FormatEqDb(float db) => MathF.Abs(db) < 0.05f ? "0.0 dB" : $"{db:+0.0;-0.0} dB";

    // -------------------------------------------------------------------------
    // Pass C: Hold-for-RAW A/B Bypass (never mutates AppSettings)
    // -------------------------------------------------------------------------
    public bool IsMicHoldRaw { get => _isMicHoldRaw; private set { if (SetField(ref _isMicHoldRaw, value)) { OnPropertyChanged(nameof(MicOutputMeterLabel)); OnPropertyChanged(nameof(MicCardStatusLabel)); } } }
    public bool IsSpeakerHoldRaw { get => _isSpeakerHoldRaw; private set { if (SetField(ref _isSpeakerHoldRaw, value)) { OnPropertyChanged(nameof(InboundOutputMeterLabel)); OnPropertyChanged(nameof(InboundCardStatusLabel)); } } }

    public void SetMicHoldRaw(bool held)
    {
        if (IsMicHoldRaw == held) return;
        IsMicHoldRaw = held;
        if (_host.Outbound is not null)
        {
            _host.Outbound.DspSettings.HoldRawBypass = held;
        }
    }

    public void SetSpeakerHoldRaw(bool held)
    {
        if (IsSpeakerHoldRaw == held) return;
        IsSpeakerHoldRaw = held;
        if (_host.Inbound is not null)
        {
            _host.Inbound.DspSettings.HoldRawBypass = held;
        }
    }

    // -------------------------------------------------------------------------
    // Pass C: Built-In 5s Zero-Feedback Mic Test (preserves warm Standby)
    // -------------------------------------------------------------------------
    public bool CanStartMicTest => IsActive;
    public bool IsMicTestRecording { get => _isMicTestRecording; private set { if (SetField(ref _isMicTestRecording, value)) OnPropertyChanged(nameof(MicTestRecordButtonText)); } }
    public string MicTestRecordButtonText => IsMicTestRecording ? "Stop" : "Record 5 s";
    public bool IsMicTestPlaying { get => _isMicTestPlaying; private set { if (SetField(ref _isMicTestPlaying, value)) OnPropertyChanged(nameof(MicTestPlayButtonText)); } }
    public string MicTestPlayButtonText => IsMicTestPlaying ? "Stop" : "Play";
    public bool HasMicTestClip { get => _hasMicTestClip; private set => SetField(ref _hasMicTestClip, value); }
    public bool MicTestUseCleaned
    {
        get => _micTestUseCleaned;
        set
        {
            if (SetField(ref _micTestUseCleaned, value))
            {
                _micTestPlayer.SetUseCleaned(value);
                OnPropertyChanged(nameof(MicTestUseRaw));
            }
        }
    }
    public bool MicTestUseRaw
    {
        get => !_micTestUseCleaned;
        set { if (value) MicTestUseCleaned = false; }
    }
    public double MicTestProgressSeconds { get => _micTestProgressSeconds; private set { if (SetField(ref _micTestProgressSeconds, value)) OnPropertyChanged(nameof(MicTestTimeLabel)); } }
    public string MicTestTimeLabel => $"{MicTestProgressSeconds:0.0} / {MicTestBuffer.MaxDurationSeconds:0.0} s";
    public string MicTestLevelHint { get => _micTestLevelHint; private set => SetField(ref _micTestLevelHint, value); }
    public string MicTestStatusText { get => _micTestStatusText; private set => SetField(ref _micTestStatusText, value); }
    public bool MicTestWarning { get => _micTestWarning; private set => SetField(ref _micTestWarning, value); }

    public async Task ToggleMicTestRecordingAsync()
    {
        if (IsMicTestRecording)
        {
            StopMicTestRecording();
            return;
        }

        if (!_host.IsRunning || _host.Outbound is null)
        {
            MicTestStatusText = "Turn VoiceClean ON first";
            return;
        }

        await StopMicTestPlaybackAsync().ConfigureAwait(true);

        var capRate = Math.Max(8_000, _host.Outbound.Metrics.CaptureSampleRate);
        var renRate = Math.Max(8_000, _host.Outbound.Metrics.RenderSampleRate);
        _micTestBuffer.BeginRecording(capRate, renRate);
        _host.Outbound.AttachMicTestBuffer(_micTestBuffer);
        _host.Outbound.DspSettings.ForceWakeForTest = true;

        IsMicTestRecording = true;
        HasMicTestClip = false;
        MicTestProgressSeconds = 0.0;
        MicTestStatusText = "Recording… speak normally";
        MicTestLevelHint = "Recording in memory (zero disk writes)…";
        MicTestWarning = false;

        _micTestTimer?.Dispose();
        _micTestTimer = new Timer(_ => _dispatchToUi(PollMicTestProgress), null, 100, 100);
    }

    public void StopMicTestRecording()
    {
        _micTestTimer?.Dispose();
        _micTestTimer = null;
        _micTestBuffer.StopRecording();

        if (_host.Outbound is not null)
        {
            _host.Outbound.AttachMicTestBuffer(null);
            // Return cleanly to warm Standby (never unloads the T=1 ONNX model)
            _host.Outbound.DspSettings.ForceWakeForTest = false;
        }

        IsMicTestRecording = false;
        MicTestProgressSeconds = Math.Min(MicTestBuffer.MaxDurationSeconds, _micTestBuffer.RecordedSeconds);
        HasMicTestClip = _micTestBuffer.RawRecordedSamples > 0;
        MicTestLevelHint = _micTestBuffer.LevelHint;
        MicTestWarning = HasMicTestClip && _micTestBuffer.RawPeakDb < -30f;
        MicTestStatusText = HasMicTestClip ? "Clip ready — compare Cleaned vs Raw" : "Ready";
    }

    public async Task ToggleMicTestPlaybackAsync()
    {
        if (IsMicTestPlaying)
        {
            await StopMicTestPlaybackAsync().ConfigureAwait(true);
            return;
        }

        if (IsMicTestRecording)
        {
            StopMicTestRecording();
        }

        if (!HasMicTestClip)
        {
            return;
        }

        var renderId = _host.ActiveRenderEndpoint?.Id ?? SelectedOutputDevice?.Id;
        if (string.IsNullOrWhiteSpace(renderId))
        {
            MicTestStatusText = "No output device selected";
            return;
        }

        try
        {
            var raw = _micTestBuffer.SnapshotRaw();
            var cleaned = _micTestBuffer.SnapshotCleaned();
            IsMicTestPlaying = true;
            MicTestStatusText = MicTestUseCleaned ? "Playing Cleaned…" : "Playing Raw…";
            await _micTestPlayer.PlayAsync(
                renderId,
                raw,
                _micTestBuffer.RawSampleRate,
                cleaned,
                _micTestBuffer.CleanedSampleRate,
                MicTestUseCleaned).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            IsMicTestPlaying = false;
            MicTestStatusText = $"Playback failed: {ex.Message}";
            _logger.Warn($"Mic test playback error: {ex.Message}");
        }
    }

    public async Task StopMicTestPlaybackAsync()
    {
        await _micTestPlayer.StopAsync().ConfigureAwait(true);
        IsMicTestPlaying = false;
        if (HasMicTestClip && !IsMicTestRecording)
        {
            MicTestStatusText = "Clip ready — compare Cleaned vs Raw";
        }
    }

    public void CloseMicTest()
    {
        _micTestTimer?.Dispose();
        _micTestTimer = null;
        _micTestBuffer.StopRecording();
        if (_host.Outbound is not null)
        {
            _host.Outbound.AttachMicTestBuffer(null);
            // Keeps T=1 warm in Standby when Power and Your Microphone stay ON
            _host.Outbound.DspSettings.ForceWakeForTest = false;
        }

        _ = _micTestPlayer.StopAsync();
        _micTestBuffer.ClearAndFree();
        IsMicTestRecording = false;
        IsMicTestPlaying = false;
        HasMicTestClip = false;
        MicTestProgressSeconds = 0.0;
        MicTestStatusText = "Ready";
        MicTestLevelHint = "Press Record (5 s) and speak naturally.";
        MicTestWarning = false;
    }

    private void PollMicTestProgress()
    {
        if (!IsMicTestRecording)
        {
            return;
        }

        MicTestProgressSeconds = Math.Min(MicTestBuffer.MaxDurationSeconds, _micTestBuffer.RecordedSeconds);
        if (!_micTestBuffer.IsRecording || _micTestBuffer.IsFull)
        {
            StopMicTestRecording();
        }
    }

    private void OnMicTestPlaybackEnded(object? sender, EventArgs e) =>
        _dispatchToUi(() =>
        {
            IsMicTestPlaying = false;
            if (HasMicTestClip && !IsMicTestRecording)
            {
                MicTestStatusText = "Clip ready — compare Cleaned vs Raw";
            }
        });

    // -------------------------------------------------------------------------
    // Pass C: Smart Auto-Profile Switching (opt-in, default OFF)
    // -------------------------------------------------------------------------
    public bool AutoSwitchCallCleanOnCalls
    {
        get => _settings.AutoSwitchCallCleanOnCalls;
        set
        {
            if (_settings.AutoSwitchCallCleanOnCalls == value) return;
            _settings.AutoSwitchCallCleanOnCalls = value;
            if (!value)
            {
                _autoProfile.Reset();
                IsAutoProfileCallCleanActive = false;
            }

            SaveSettings();
            OnPropertyChanged();
            UpdateInboundStatusBar();
        }
    }

    public bool IsAutoProfileCallCleanActive
    {
        get => _isAutoProfileCallCleanActive;
        private set
        {
            if (SetField(ref _isAutoProfileCallCleanActive, value))
            {
                UpdateInboundStatusBar();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Pass C: Global Keyboard Hotkeys (all default Unbound)
    // -------------------------------------------------------------------------
    public string HotkeyAudioPresetText => HotkeyBinding.Format(_settings.HotkeyToggleAudioPreset, GlobalHotkeyService.FormatKeyName);
    public string HotkeyMicDenoiseText => HotkeyBinding.Format(_settings.HotkeyToggleMicDenoise, GlobalHotkeyService.FormatKeyName);
    public string HotkeyAllBypassText => HotkeyBinding.Format(_settings.HotkeyToggleAllBypass, GlobalHotkeyService.FormatKeyName);
    public string HotkeyPowerText => HotkeyBinding.Format(_settings.HotkeyTogglePower, GlobalHotkeyService.FormatKeyName);
    public string HotkeyWarningText { get => _hotkeyWarningText; private set => SetField(ref _hotkeyWarningText, value); }
    public bool HasHotkeyWarning { get => _hasHotkeyWarning; private set => SetField(ref _hasHotkeyWarning, value); }

    public void SetHotkeyApplier(Func<Dictionary<int, string>> applier) => _hotkeyApplier = applier;

    public void ApplyConfiguredHotkeys()
    {
        var errors = _hotkeyApplier?.Invoke() ?? [];
        if (errors.Count > 0)
        {
            HotkeyWarningText = string.Join(" ", errors.Values.Distinct());
            HasHotkeyWarning = true;
        }
        else
        {
            HotkeyWarningText = string.Empty;
            HasHotkeyWarning = false;
        }
    }

    public bool SetHotkeyBinding(int actionId, HotkeyBinding binding)
    {
        var candidate = new List<HotkeyBinding>
        {
            actionId == GlobalHotkeyService.HotkeyIdAudioPreset ? binding : _settings.HotkeyToggleAudioPreset,
            actionId == GlobalHotkeyService.HotkeyIdMicDenoise ? binding : _settings.HotkeyToggleMicDenoise,
            actionId == GlobalHotkeyService.HotkeyIdAllBypass ? binding : _settings.HotkeyToggleAllBypass,
            actionId == GlobalHotkeyService.HotkeyIdPower ? binding : _settings.HotkeyTogglePower,
        };

        if (HotkeyBinding.HasDuplicate(candidate, out _, out _))
        {
            HotkeyWarningText = $"{HotkeyBinding.Format(binding, GlobalHotkeyService.FormatKeyName)} is already assigned to another VoiceClean action.";
            HasHotkeyWarning = true;
            return false;
        }

        switch (actionId)
        {
            case GlobalHotkeyService.HotkeyIdAudioPreset: _settings.HotkeyToggleAudioPreset = binding; break;
            case GlobalHotkeyService.HotkeyIdMicDenoise: _settings.HotkeyToggleMicDenoise = binding; break;
            case GlobalHotkeyService.HotkeyIdAllBypass: _settings.HotkeyToggleAllBypass = binding; break;
            case GlobalHotkeyService.HotkeyIdPower: _settings.HotkeyTogglePower = binding; break;
            default: return false;
        }

        SaveSettings();
        ApplyConfiguredHotkeys();
        OnPropertyChanged(nameof(HotkeyAudioPresetText));
        OnPropertyChanged(nameof(HotkeyMicDenoiseText));
        OnPropertyChanged(nameof(HotkeyAllBypassText));
        OnPropertyChanged(nameof(HotkeyPowerText));
        return !HasHotkeyWarning;
    }

    public void ClearHotkeyBinding(int actionId) => SetHotkeyBinding(actionId, new HotkeyBinding());

    public void HandleHotkeyTriggered(int actionId)
    {
        switch (actionId)
        {
            case GlobalHotkeyService.HotkeyIdAudioPreset:
                if (IsCallCleanPresetActive) ApplySpeakerBoostPreset();
                else ApplyCallCleanPreset();
                break;
            case GlobalHotkeyService.HotkeyIdMicDenoise:
                MicCleanEnabled = !MicCleanEnabled;
                break;
            case GlobalHotkeyService.HotkeyIdAllBypass:
                var enableNext = !(OutboundCleanEnabled || InboundCleanEnabled);
                OutboundCleanEnabled = enableNext;
                InboundCleanEnabled = enableNext;
                break;
            case GlobalHotkeyService.HotkeyIdPower:
                _ = ToggleMasterAsync();
                break;
        }
    }

    public bool IsStudioPresetActive =>
        OutboundCleanEnabled
        && MicCleanEnabled
        && Math.Abs(DenoiseStrengthPercent - 100.0) < 0.5
        && OutboundVoiceBoostEnabled
        && Math.Abs(VoiceBoostPercent - 40.0) < 0.5;

    public bool IsBtBoostPresetActive =>
        OutboundCleanEnabled
        && MicCleanEnabled
        && Math.Abs(DenoiseStrengthPercent - 100.0) < 0.5
        && OutboundVoiceBoostEnabled
        && Math.Abs(VoiceBoostPercent - 100.0) < 0.5;

    public bool IsSpeakerBoostPresetActive =>
        InboundCleanEnabled
        && !InboundDenoiseEnabled
        && InboundBoostEnabled
        && Math.Abs(InboundBoostLevelPercent - 70.0) < 0.5;

    public bool IsCallCleanPresetActive =>
        InboundCleanEnabled
        && InboundDenoiseEnabled
        && Math.Abs(InboundDenoiseStrengthPercent - 100.0) < 0.5
        && InboundBoostEnabled
        && Math.Abs(InboundBoostLevelPercent - 40.0) < 0.5;

    public bool OutboundCleanEnabled
    {
        get => _settings.OutboundCleanEnabled;
        set
        {
            if (_settings.OutboundCleanEnabled == value) return;
            _settings.OutboundCleanEnabled = value;
            ApplyLiveOutboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            OnPropertyChanged(nameof(IsOutboundDenoiseVisuallyActive));
            OnPropertyChanged(nameof(IsOutboundBoostVisuallyActive));
            OnPropertyChanged(nameof(IsStudioPresetActive));
            OnPropertyChanged(nameof(IsBtBoostPresetActive));
            RefreshConsumerBadge(_host.MicConsumers.LatestSnapshot);
            SyncTrayState();
        }
    }

    public bool IsOutboundDenoiseVisuallyActive => OutboundCleanEnabled && MicCleanEnabled;

    public bool IsOutboundBoostVisuallyActive => OutboundCleanEnabled && OutboundVoiceBoostEnabled;

    public bool MicCleanEnabled
    {
        get => _settings.MicCleanEnabled;
        set
        {
            if (_settings.MicCleanEnabled == value) return;
            _settings.MicCleanEnabled = value;
            ApplyLiveOutboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            OnPropertyChanged(nameof(IsOutboundDenoiseVisuallyActive));
            OnPropertyChanged(nameof(IsStudioPresetActive));
            OnPropertyChanged(nameof(IsBtBoostPresetActive));
            SyncTrayState();
        }
    }

    public bool OutboundVoiceBoostEnabled
    {
        get => _settings.OutboundVoiceBoostEnabled;
        set
        {
            if (_settings.OutboundVoiceBoostEnabled == value) return;
            _settings.OutboundVoiceBoostEnabled = value;
            ApplyLiveOutboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            OnPropertyChanged(nameof(IsOutboundBoostVisuallyActive));
            OnPropertyChanged(nameof(IsStudioPresetActive));
            OnPropertyChanged(nameof(IsBtBoostPresetActive));
            SyncTrayState();
        }
    }

    public bool IsOutboundSleeping
    {
        get => _isOutboundSleeping;
        private set
        {
            if (SetField(ref _isOutboundSleeping, value))
            {
                OnPropertyChanged(nameof(MicCardStatusLabel));
                OnPropertyChanged(nameof(MicOutputMeterLabel));
            }
        }
    }

    public string MicCardStatusLabel => IsMicHoldRaw
        ? "RAW"
        : !IsActive
            ? "Inactive"
            : !OutboundCleanEnabled
                ? "Bypassed"
                : IsOutboundSleeping
                    ? "Standby"
                    : (MicCleanEnabled && DenoiseStrengthPercent > 0, OutboundVoiceBoostEnabled && VoiceBoostPercent > 0) switch
                    {
                        (true, true) => "Clean + Boost",
                        (true, false) => "Clean Only",
                        (false, true) => "Boost Only",
                        _ => "Bypassed",
                    };

    public string MicOutputMeterLabel => IsMicHoldRaw
        ? "OUTPUT · RAW BYPASS"
        : !OutboundCleanEnabled
            ? "OUTPUT · BYPASSED"
            : IsActive && IsOutboundSleeping
                ? "OUTPUT · IDLE"
                : (MicCleanEnabled && DenoiseStrengthPercent > 0, OutboundVoiceBoostEnabled && VoiceBoostPercent > 0) switch
                {
                    (true, true) => "OUTPUT · CLEAN + BOOST",
                    (true, false) => "OUTPUT · CLEAN",
                    (false, true) => "OUTPUT · BOOST",
                    _ => "OUTPUT · BYPASSED",
                };

    public string InboundCardStatusLabel => IsSpeakerHoldRaw
        ? "RAW"
        : !IsActive
            ? "Inactive"
            : !InboundCleanEnabled
                ? "Bypassed"
                : (InboundDenoiseEnabled && InboundDenoiseStrengthPercent > 0, InboundBoostEnabled && InboundBoostLevelPercent > 0) switch
                {
                    (true, true) => "Clean + Boost",
                    (true, false) => "Clean Only",
                    (false, true) => "Boost Only",
                    _ => "Bypassed",
                };

    public string InboundOutputMeterLabel => IsSpeakerHoldRaw
        ? "OUTPUT · RAW BYPASS"
        : !InboundCleanEnabled
            ? "OUTPUT · BYPASSED"
            : (InboundDenoiseEnabled && InboundDenoiseStrengthPercent > 0, InboundBoostEnabled && InboundBoostLevelPercent > 0) switch
            {
                (true, true) => "OUTPUT · CLEAN + BOOST",
                (true, false) => "OUTPUT · CLEAN",
                (false, true) => "OUTPUT · BOOST",
                _ => "OUTPUT · BYPASSED",
            };

    public bool IsInboundDenoiseVisuallyActive => InboundCleanEnabled && InboundDenoiseEnabled;

    public bool IsInboundBoostVisuallyActive => InboundCleanEnabled && InboundBoostEnabled;

    public void ApplyStudioPreset()
    {
        _settings.ApplyStudioPreset();
        ApplyLiveOutboundDsp();
        SaveSettings();
        NotifyOutboundPresetChanged();
    }

    public void ApplyBtBoostPreset()
    {
        _settings.ApplyBtBoostPreset();
        ApplyLiveOutboundDsp();
        SaveSettings();
        NotifyOutboundPresetChanged();
    }

    public void ApplySpeakerBoostPreset() => ApplySpeakerBoostPresetInternal(isManual: true);

    public void ApplyCallCleanPreset() => ApplyCallCleanPresetInternal(isManual: true);

    private void ApplySpeakerBoostPresetInternal(bool isManual)
    {
        if (isManual && !_suppressAutoProfileOverride)
        {
            _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
            IsAutoProfileCallCleanActive = false;
        }

        _settings.ApplySpeakerBoostPreset();
        ApplyLiveInboundDsp();
        SaveSettings();
        NotifyInboundPresetChanged();
    }

    private void ApplyCallCleanPresetInternal(bool isManual)
    {
        if (isManual && !_suppressAutoProfileOverride)
        {
            _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
            IsAutoProfileCallCleanActive = false;
        }

        _settings.ApplyCallCleanPreset();
        ApplyLiveInboundDsp();
        SaveSettings();
        NotifyInboundPresetChanged();
    }

    private void NotifyOutboundPresetChanged()
    {
        OnPropertyChanged(nameof(OutboundCleanEnabled));
        OnPropertyChanged(nameof(MicCleanEnabled));
        OnPropertyChanged(nameof(DenoiseStrengthPercent));
        OnPropertyChanged(nameof(DenoiseStrengthLabel));
        OnPropertyChanged(nameof(OutboundVoiceBoostEnabled));
        OnPropertyChanged(nameof(VoiceBoostPercent));
        OnPropertyChanged(nameof(VoiceBoostLabel));
        OnPropertyChanged(nameof(VoiceBoostReadoutBrush));
        OnPropertyChanged(nameof(VoiceBoostModeTooltip));
        OnPropertyChanged(nameof(IsOutboundDenoiseVisuallyActive));
        OnPropertyChanged(nameof(IsOutboundBoostVisuallyActive));
        OnPropertyChanged(nameof(MicCardStatusLabel));
        OnPropertyChanged(nameof(MicOutputMeterLabel));
        OnPropertyChanged(nameof(IsStudioPresetActive));
        OnPropertyChanged(nameof(IsBtBoostPresetActive));
        RefreshConsumerBadge(_host.MicConsumers.LatestSnapshot);
        SyncTrayState();
    }

    private void NotifyInboundPresetChanged()
    {
        OnPropertyChanged(nameof(InboundCleanEnabled));
        OnPropertyChanged(nameof(InboundDenoiseEnabled));
        OnPropertyChanged(nameof(InboundDenoiseStrengthPercent));
        OnPropertyChanged(nameof(InboundDenoiseStrengthLabel));
        OnPropertyChanged(nameof(InboundBoostEnabled));
        OnPropertyChanged(nameof(InboundBoostLevelPercent));
        OnPropertyChanged(nameof(InboundBoostLevelLabel));
        OnPropertyChanged(nameof(InboundBoostReadoutBrush));
        OnPropertyChanged(nameof(InboundBoostModeTooltip));
        OnPropertyChanged(nameof(IsInboundDenoiseVisuallyActive));
        OnPropertyChanged(nameof(IsInboundBoostVisuallyActive));
        OnPropertyChanged(nameof(InboundCardStatusLabel));
        OnPropertyChanged(nameof(InboundOutputMeterLabel));
        OnPropertyChanged(nameof(IsSpeakerBoostPresetActive));
        OnPropertyChanged(nameof(IsCallCleanPresetActive));
        UpdateInboundStatusBar();
    }

    public void ToggleAiDenoise() => MicCleanEnabled = !MicCleanEnabled;

    public void ToggleVoiceBoost() => OutboundVoiceBoostEnabled = !OutboundVoiceBoostEnabled;

    public void DismissRuntimeError()
    {
        HasRuntimeError = false;
        RuntimeErrorText = string.Empty;
    }

    public void DismissDowngradeNotice()
    {
        HasDowngradeNotice = false;
        DowngradeNoticeText = string.Empty;
    }

    public async Task RestoreDowngradedTierAsync()
    {
        try
        {
            if (_host.OutboundDowngradedTier.HasValue)
            {
                await _host.RestoreDowngradedTierAsync(isOutbound: true).ConfigureAwait(true);
            }

            if (_host.InboundDowngradedTier.HasValue)
            {
                await _host.RestoreDowngradedTierAsync(isOutbound: false).ConfigureAwait(true);
            }

            DismissDowngradeNotice();
        }
        catch (Exception ex)
        {
            _logger.Error("Failed restoring downgraded AI model tier", ex);
            StatusSubtitle = $"Restore failed: {ex.Message}";
        }
    }

    public const string HeavyModelWarningText = "Heavy model — may stutter on laptop CPUs";

    public bool IsHfpModeActive => _host.IsRunning && _host.IsOutboundNarrowband;

    public string HfpModeNote => "16 kHz device — Light 16k mode";

    public bool OutboundPerfNoteVisible => IsHfpModeActive || IsHighSelected;

    public string OutboundPerfNoteText => IsHfpModeActive ? HfpModeNote : HeavyModelWarningText;

    public bool CallsOnlySleep
    {
        get => _settings.CallsOnlySleep;
        set
        {
            if (_settings.CallsOnlySleep == value) return;
            _settings.CallsOnlySleep = value;
            SaveSettings();
            _host.SetCallsOnlySleep(value);
            IsOutboundSleeping = _host.IsRunning && _host.IsOutboundSleeping;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            RefreshConsumerBadge(_host.MicConsumers.LatestSnapshot);
        }
    }

    public bool IsHfpVolumeLow { get => _isHfpVolumeLow; private set => SetField(ref _isHfpVolumeLow, value); }

    public string HfpVolumeBadgeText { get => _hfpVolumeBadgeText; private set => SetField(ref _hfpVolumeBadgeText, value); }

    public bool IsCableVolumeLow { get => _isCableVolumeLow; private set => SetField(ref _isCableVolumeLow, value); }

    public string CableVolumeBadgeText { get => _cableVolumeBadgeText; private set => SetField(ref _cableVolumeBadgeText, value); }

    public bool IsRenderVolumeLow { get => _isRenderVolumeLow; private set => SetField(ref _isRenderVolumeLow, value); }

    public string RenderVolumeBadgeText { get => _renderVolumeBadgeText; private set => SetField(ref _renderVolumeBadgeText, value); }

    public bool LockMicAndCableVolume100
    {
        get => _settings.LockMicAndCableVolume100;
        set
        {
            if (_settings.LockMicAndCableVolume100 == value) return;
            _settings.LockMicAndCableVolume100 = value;
            SaveSettings();
            OnPropertyChanged();
            if (value && _host.IsRunning)
            {
                PollVolumeGuardAsync();
            }
        }
    }

    public void ResetHfpVolume()
    {
        var id = _lowCaptureId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (EndpointVolumeGuard.SetEndpointVolume100(id))
        {
            _logger.Info("User reset active mic capture volume to 100%.");
            IsHfpVolumeLow = false;
            HfpVolumeBadgeText = string.Empty;
        }
    }

    public void ResetCableVolume()
    {
        var id = _lowCableOutputId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (EndpointVolumeGuard.SetEndpointVolume100(id))
        {
            _logger.Info("User reset CABLE Output volume to 100%.");
            IsCableVolumeLow = false;
            CableVolumeBadgeText = string.Empty;
        }
    }

    public void ResetRenderVolume()
    {
        var id = _lowRenderId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (EndpointVolumeGuard.SetEndpointVolume100(id))
        {
            _logger.Info("User reset active output playback volume to 100%.");
            IsRenderVolumeLow = false;
            RenderVolumeBadgeText = string.Empty;
        }
    }

    public bool InboundCleanEnabled
    {
        get => _settings.InboundCleanEnabled;
        set
        {
            if (_settings.InboundCleanEnabled == value) return;
            _settings.InboundCleanEnabled = value;
            if (!_suppressAutoProfileOverride)
            {
                _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
                IsAutoProfileCallCleanActive = false;
            }
            ApplyLiveInboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(InboundOutputMeterLabel));
            OnPropertyChanged(nameof(IsInboundDenoiseVisuallyActive));
            OnPropertyChanged(nameof(IsInboundBoostVisuallyActive));
            OnPropertyChanged(nameof(IsSpeakerBoostPresetActive));
            OnPropertyChanged(nameof(IsCallCleanPresetActive));
            UpdateInboundStatusBar();
        }
    }

    public bool InboundDenoiseEnabled
    {
        get => _settings.InboundDenoiseEnabled;
        set
        {
            if (_settings.InboundDenoiseEnabled == value) return;
            _settings.InboundDenoiseEnabled = value;
            if (!_suppressAutoProfileOverride)
            {
                _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
                IsAutoProfileCallCleanActive = false;
            }
            ApplyLiveInboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(InboundOutputMeterLabel));
            OnPropertyChanged(nameof(IsInboundDenoiseVisuallyActive));
            OnPropertyChanged(nameof(IsSpeakerBoostPresetActive));
            OnPropertyChanged(nameof(IsCallCleanPresetActive));
        }
    }

    public double InboundDenoiseStrengthPercent
    {
        get => Math.Round(_settings.InboundDenoiseStrength * 100.0);
        set
        {
            var norm = (float)Math.Clamp(value / 100.0, 0.0, 1.0);
            if (MathF.Abs(_settings.InboundDenoiseStrength - norm) < 0.001f) return;
            _settings.InboundDenoiseStrength = norm;
            if (!_suppressAutoProfileOverride)
            {
                _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
                IsAutoProfileCallCleanActive = false;
            }
            ApplyLiveInboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(InboundDenoiseStrengthLabel));
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(InboundOutputMeterLabel));
            OnPropertyChanged(nameof(IsCallCleanPresetActive));
        }
    }

    public string InboundDenoiseStrengthLabel => $"{InboundDenoiseStrengthPercent:0}%";

    public bool InboundBoostEnabled
    {
        get => _settings.InboundBoostEnabled;
        set
        {
            if (_settings.InboundBoostEnabled == value) return;
            _settings.InboundBoostEnabled = value;
            if (!_suppressAutoProfileOverride)
            {
                _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
                IsAutoProfileCallCleanActive = false;
            }
            ApplyLiveInboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(InboundOutputMeterLabel));
            OnPropertyChanged(nameof(IsInboundBoostVisuallyActive));
            OnPropertyChanged(nameof(IsSpeakerBoostPresetActive));
            OnPropertyChanged(nameof(IsCallCleanPresetActive));
        }
    }

    public double InboundBoostLevelPercent
    {
        get => Math.Round(_settings.InboundBoostLevel * 100.0);
        set
        {
            var norm = (float)Math.Clamp(value / 100.0, 0.0, 1.0);
            if (MathF.Abs(_settings.InboundBoostLevel - norm) < 0.001f) return;
            _settings.InboundBoostLevel = norm;
            if (!_suppressAutoProfileOverride)
            {
                _autoProfile.NotifyManualOverride(_host.MicConsumers.LatestSnapshot.HasActiveVirtualMicConsumer);
                IsAutoProfileCallCleanActive = false;
            }
            ApplyLiveInboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(InboundBoostLevelLabel));
            OnPropertyChanged(nameof(InboundBoostReadoutBrush));
            OnPropertyChanged(nameof(InboundBoostModeTooltip));
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(InboundOutputMeterLabel));
            OnPropertyChanged(nameof(IsSpeakerBoostPresetActive));
            OnPropertyChanged(nameof(IsCallCleanPresetActive));
        }
    }

    public string InboundBoostLevelLabel => $"{InboundBoostLevelPercent:0}%";

    public Brush InboundBoostReadoutBrush => InboundBoostLevelPercent switch
    {
        > 85.0 => BrushErr,
        >= 70.0 => BrushWarn,
        _ => BrushActive,
    };

    public string InboundBoostModeTooltip => InboundBoostLevelPercent switch
    {
        > 85.0 => "OVERDRIVE — may clip/sound harsh (-0.1 dBFS maximizer).",
        >= 70.0 => "MAX — clean FxSound-style loudness ceiling (-0.3 dBFS).",
        <= 0.0 => "Unity bypass (0 dB boost).",
        _ => "Clean steady inbound call/media loudness.",
    };

    public bool UiAnimationsEnabled
    {
        get => _settings.UiAnimationsEnabled;
        set
        {
            if (_settings.UiAnimationsEnabled == value) return;
            _settings.UiAnimationsEnabled = value;
            UiMotion.AnimationsEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public double DenoiseStrengthPercent
    {
        get => Math.Round(_settings.DenoiseStrength * 100.0);
        set
        {
            var norm = (float)Math.Clamp(value / 100.0, 0.0, 1.0);
            if (MathF.Abs(_settings.DenoiseStrength - norm) < 0.001f) return;
            _settings.DenoiseStrength = norm;
            ApplyLiveOutboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DenoiseStrengthLabel));
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            OnPropertyChanged(nameof(IsStudioPresetActive));
            OnPropertyChanged(nameof(IsBtBoostPresetActive));
        }
    }

    public string DenoiseStrengthLabel => $"{DenoiseStrengthPercent:0}%";

    public double VoiceBoostPercent
    {
        get => Math.Round(_settings.VoiceBoost * 100.0);
        set
        {
            var norm = (float)Math.Clamp(value / 100.0, 0.0, 1.0);
            if (MathF.Abs(_settings.VoiceBoost - norm) < 0.001f) return;
            _settings.VoiceBoost = norm;
            ApplyLiveOutboundDsp();
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(VoiceBoostLabel));
            OnPropertyChanged(nameof(VoiceBoostReadoutBrush));
            OnPropertyChanged(nameof(VoiceBoostModeTooltip));
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(MicOutputMeterLabel));
            OnPropertyChanged(nameof(IsStudioPresetActive));
            OnPropertyChanged(nameof(IsBtBoostPresetActive));
        }
    }

    public string VoiceBoostLabel => $"{VoiceBoostPercent:0}%";

    public Brush VoiceBoostReadoutBrush => VoiceBoostPercent switch
    {
        > 85.0 => BrushErr,
        >= 70.0 => BrushWarn,
        _ => BrushActive,
    };

    public string VoiceBoostModeTooltip => VoiceBoostPercent switch
    {
        > 85.0 => "OVERDRIVE — may clip/sound harsh (-0.1 dBFS maximizer).",
        >= 70.0 => "MAX — clean FxSound-style loudness ceiling (-0.3 dBFS).",
        <= 0.0 => "Unity bypass (0 dB boost).",
        _ => "Clean steady call loudness (0% unity → 75% Max → 100% Overdrive).",
    };

    public bool IsLowCpuSelected
    {
        get => _settings.OutboundTier == PerformanceTier.LowCpu;
        set { if (value) _ = SetOutboundTierAsync(PerformanceTier.LowCpu); }
    }

    public bool IsBalancedSelected
    {
        get => _settings.OutboundTier == PerformanceTier.Balanced;
        set { if (value) _ = SetOutboundTierAsync(PerformanceTier.Balanced); }
    }

    public bool IsHighSelected
    {
        get => _settings.OutboundTier == PerformanceTier.High;
        set { if (value) _ = SetOutboundTierAsync(PerformanceTier.High); }
    }

    public InboundTierSelection InboundTierMode
    {
        get => _settings.InboundTierMode;
        set
        {
            if (_settings.InboundTierMode == value) return;
            _settings.InboundTierMode = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsInboundMatchMicSelected));
            OnPropertyChanged(nameof(IsInboundLowCpuSelected));
            OnPropertyChanged(nameof(IsInboundBalancedSelected));
            OnPropertyChanged(nameof(IsInboundHighSelected));
            OnPropertyChanged(nameof(IsInboundNarrowbandCapActive));
            OnPropertyChanged(nameof(InboundPerfNoteVisible));
            OnPropertyChanged(nameof(InboundPerfNoteText));
            _ = ApplyInboundTierAsync();
        }
    }

    public bool IsInboundMatchMicSelected
    {
        get => _settings.InboundTierMode == InboundTierSelection.MatchMic;
        set { if (value) InboundTierMode = InboundTierSelection.MatchMic; }
    }

    public bool IsInboundLowCpuSelected
    {
        get => _settings.InboundTierMode == InboundTierSelection.LowCpu;
        set { if (value) InboundTierMode = InboundTierSelection.LowCpu; }
    }

    public bool IsInboundBalancedSelected
    {
        get => _settings.InboundTierMode == InboundTierSelection.Balanced;
        set { if (value) InboundTierMode = InboundTierSelection.Balanced; }
    }

    public bool IsInboundHighSelected
    {
        get => _settings.InboundTierMode == InboundTierSelection.High;
        set { if (value) InboundTierMode = InboundTierSelection.High; }
    }

    public bool IsInboundNarrowbandCapActive =>
        _host.IsRunning
        && _settings.InboundTierMode == InboundTierSelection.MatchMic
        && _host.IsInboundNarrowband;

    public string InboundModeNote => "16 kHz output — Same as Mic capped to Light 16k";

    public bool InboundPerfNoteVisible => IsInboundNarrowbandCapActive || IsInboundHighSelected;

    public string InboundPerfNoteText => IsInboundNarrowbandCapActive ? InboundModeNote : HeavyModelWarningText;

    public bool IsForceAllOutput
    {
        get => _settings.OutputMode == OutputRoutingMode.ForceAllOutput;
        set
        {
            var mode = value ? OutputRoutingMode.ForceAllOutput : OutputRoutingMode.CallsOnly;
            SetOutputMode(mode);
        }
    }

    public bool AutoFollowDeviceChanges
    {
        get => _settings.AutoFollowDeviceChanges;
        set
        {
            if (_settings.AutoFollowDeviceChanges == value) return;
            _settings.AutoFollowDeviceChanges = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows == value) return;
            try
            {
                StartupRegistryService.SetEnabled(value);
                _settings.StartWithWindows = value;
                SaveSettings();
                _logger.Info($"StartWithWindows set to {value}");
                OnPropertyChanged();
            }
            catch (Exception ex)
            {
                _logger.Error("Failed updating HKCU Run key", ex);
                StatusSubtitle = $"Startup setting failed: {ex.Message}";
            }
        }
    }

    public bool ShowTipBanner => !_settings.TipBannerDismissed;

    public DeviceItem? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (!SetField(ref _selectedInputDevice, value) || _suppressDeviceSwitch || value is null)
            {
                return;
            }

            _settings.SelectedCaptureDevice = new DevicePreference(value.Id, value.FriendlyName, value.ContainerId);
            _settings.PreferLaptopMicWithBtOutput = false;
            SaveSettings();
            if (_host.IsRunning && SelectedOutputDevice is not null)
            {
                _ = SwitchDevicesSafeAsync(value.Id, SelectedOutputDevice.Id, preferLaptopBt: false);
            }
        }
    }

    public DeviceItem? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (!SetField(ref _selectedOutputDevice, value) || _suppressDeviceSwitch || value is null)
            {
                return;
            }

            _settings.SelectedRenderDevice = new DevicePreference(value.Id, value.FriendlyName, value.ContainerId);
            SaveSettings();
            if (_host.IsRunning && SelectedInputDevice is not null)
            {
                _ = SwitchDevicesSafeAsync(SelectedInputDevice.Id, value.Id, _settings.PreferLaptopMicWithBtOutput);
            }
        }
    }

    public void DismissTipBanner()
    {
        _settings.TipBannerDismissed = true;
        SaveSettings();
        OnPropertyChanged(nameof(ShowTipBanner));
    }

    public void RefreshDevicesAndCables()
    {
        try
        {
            var snapshots = DeviceCatalog.EnumerateActiveEndpoints();
            var check = DeviceCatalog.CheckVirtualCables(snapshots);
            if (check.Status != VirtualCableStatus.Ready)
            {
                HasCableWarning = true;
                CableWarningText = check.Message;
                if (!IsActive)
                {
                    StatusBadgeText = check.Status is VirtualCableStatus.HiFiCableSampleRateMismatch or VirtualCableStatus.HiFiCableBitDepthMismatch
                        ? "Sample-Rate Warning"
                        : "Missing Cable";
                    StatusBadgeBrush = BrushWarn;
                }
            }
            else
            {
                HasCableWarning = false;
                CableWarningText = string.Empty;
                if (!IsActive && StatusBadgeText is "Missing Cable" or "Sample-Rate Warning")
                {
                    StatusBadgeText = "Off";
                    StatusBadgeBrush = BrushOff;
                }
            }

            var physicalIn = snapshots
                .Where(s => s.Format.Flow == EndpointFlow.Capture && !s.IsVirtualCable)
                .Select(s => new DeviceItem(s.Format.Id, s.Format.FriendlyName, s.Format.ContainerId, s.Format.SampleRate, s.Format.Channels, s.IsBluetoothHandsFree, s.IsBluetoothStereo))
                .ToList();
            var physicalOut = snapshots
                .Where(s => s.Format.Flow == EndpointFlow.Render && !s.IsVirtualCable)
                .Select(s => new DeviceItem(s.Format.Id, s.Format.FriendlyName, s.Format.ContainerId, s.Format.SampleRate, s.Format.Channels, s.IsBluetoothHandsFree, s.IsBluetoothStereo))
                .ToList();

            _suppressDeviceSwitch = true;
            try
            {
                InputDevices.Clear();
                foreach (var item in physicalIn) InputDevices.Add(item);

                OutputDevices.Clear();
                foreach (var item in physicalOut) OutputDevices.Add(item);

                var formats = snapshots.Select(s => s.Format).ToList();
                var matchedIn = DeviceMatcher.MatchPhysicalEndpoint(formats, EndpointFlow.Capture, _settings.SelectedCaptureDevice);
                var matchedOut = DeviceMatcher.MatchPhysicalEndpoint(formats, EndpointFlow.Render, _settings.SelectedRenderDevice, preferBluetoothStereo: _settings.PreferLaptopMicWithBtOutput);

                _selectedInputDevice = matchedIn is not null ? InputDevices.FirstOrDefault(d => d.Id == matchedIn.Id) : InputDevices.FirstOrDefault();
                _selectedOutputDevice = matchedOut is not null ? OutputDevices.FirstOrDefault(d => d.Id == matchedOut.Id) : OutputDevices.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedInputDevice));
                OnPropertyChanged(nameof(SelectedOutputDevice));
                OnPropertyChanged(nameof(RouteSummaryText));
                OnPropertyChanged(nameof(RouteTooltipText));
            }
            finally
            {
                _suppressDeviceSwitch = false;
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Device/cable refresh failed", ex);
            StatusSubtitle = $"Device scan failed: {ex.Message}";
        }
    }

    public async Task ToggleMasterAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        OnPropertyChanged(nameof(PowerHeadline));
        DismissRuntimeError();
        try
        {
            if (_host.IsRunning)
            {
                await _host.StopAsync().ConfigureAwait(true);
                IsActive = false;
                IsCpuOverloaded = false;
                IsOutboundSleeping = false;
                SetMicHoldRaw(false);
                SetSpeakerHoldRaw(false);
                CloseMicTest();
                _autoProfile.Reset();
                IsAutoProfileCallCleanActive = false;
                DismissDowngradeNotice();
                StopBackgroundGuardTimer();
                ClearVolumeGuardBadges();
                ActiveSampleRateBadge = "—";
                MicConsumerText = "Press power to start";
                MicConsumerWarning = false;
                InboundStatusBarText = "Press power to start";
                OnPropertyChanged(nameof(IsHfpModeActive));
                OnPropertyChanged(nameof(OutboundPerfNoteVisible));
                OnPropertyChanged(nameof(OutboundPerfNoteText));
                OnPropertyChanged(nameof(IsInboundNarrowbandCapActive));
                OnPropertyChanged(nameof(InboundPerfNoteVisible));
                OnPropertyChanged(nameof(InboundPerfNoteText));
                OnPropertyChanged(nameof(MicCardStatusLabel));
                OnPropertyChanged(nameof(InboundCardStatusLabel));
                OnPropertyChanged(nameof(RouteSummaryText));
                OnPropertyChanged(nameof(RouteTooltipText));
                _logger.Info("Master turned OFF; OS defaults restored.");
            }
            else
            {
                RefreshDevicesAndCables();
                if (HasCableWarning)
                {
                    StatusSubtitle = "Fix the virtual-cable warning before turning ON.";
                    RuntimeErrorText = CableWarningText;
                    HasRuntimeError = true;
                    return;
                }

                if (SelectedInputDevice is null || SelectedOutputDevice is null)
                {
                    StatusSubtitle = "Select physical Input and Output devices first.";
                    RuntimeErrorText = StatusSubtitle;
                    HasRuntimeError = true;
                    return;
                }

                var inboundTier = AppSettings.ResolveInboundTier(_settings.OutboundTier, _settings.InboundTierMode);
                var effOut = _settings.GetEffectiveOutboundDsp();
                var effIn = _settings.GetEffectiveInboundDsp();
                await _host.StartAsync(new DualPipelineOptions(
                    PhysicalMicId: SelectedInputDevice.Id,
                    PhysicalOutputId: SelectedOutputDevice.Id,
                    OutboundTier: _settings.OutboundTier,
                    InboundTier: inboundTier,
                    OutputMode: _settings.OutputMode,
                    EnableAiDenoising: true,
                    EnableSystemRouting: true,
                    PreferLaptopMicWithBtOutput: _settings.PreferLaptopMicWithBtOutput,
                    AutoFollowDeviceChanges: _settings.AutoFollowDeviceChanges,
                    InitialOutboundDenoiseEnabled: effOut.DenoiseEnabled,
                    InitialOutboundVoiceBoostEnabled: effOut.VoiceBoostEnabled,
                    InitialOutboundDenoiseStrength: effOut.DenoiseStrength,
                    InitialOutboundBoostLevel: effOut.VoiceBoostLevel,
                    InitialInboundDenoiseEnabled: effIn.DenoiseEnabled,
                    InitialInboundVoiceBoostEnabled: effIn.VoiceBoostEnabled,
                    InitialInboundDenoiseStrength: effIn.DenoiseStrength,
                    InitialInboundBoostLevel: effIn.VoiceBoostLevel,
                    InboundMatchesMic: _settings.InboundTierMode == InboundTierSelection.MatchMic,
                    CallsOnlySleep: _settings.CallsOnlySleep)).ConfigureAwait(true);

                ApplyLiveDspSettings();
                IsActive = true;
                IsOutboundSleeping = _host.IsOutboundSleeping;
                RefreshConsumerBadge(_host.MicConsumers.LatestSnapshot);
                UpdateInboundStatusBar();
                StartBackgroundGuardTimer();
                UpdateActiveBadges();
                OnPropertyChanged(nameof(MicCardStatusLabel));
                OnPropertyChanged(nameof(InboundCardStatusLabel));
                OnPropertyChanged(nameof(RouteSummaryText));
                OnPropertyChanged(nameof(RouteTooltipText));
                _logger.Info($"Master turned ON (Out={_settings.OutboundTier}, In={inboundTier}, Mode={_settings.OutputMode}).");
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Master toggle failed", ex);
            IsActive = _host.IsRunning;
            StatusBadgeText = "Error";
            StatusBadgeBrush = BrushErr;
            StatusSubtitle = ex.Message;
            RuntimeErrorText = ex.Message;
            HasRuntimeError = true;
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(PowerHeadline));
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            SyncTrayState();
        }
    }

    public void SetOutputMode(OutputRoutingMode mode)
    {
        if (_settings.OutputMode == mode && _host.OutputMode == mode)
        {
            return;
        }

        _settings.OutputMode = mode;
        SaveSettings();
        var report = _host.SwitchOutputMode(mode);
        if (!report.Succeeded)
        {
            _logger.Warn($"SwitchOutputMode({mode}) errors: {string.Join("; ", report.Errors)}");
        }

        OnPropertyChanged(nameof(IsForceAllOutput));
        IsOutboundSleeping = _host.IsRunning && _host.IsOutboundSleeping;
        RefreshConsumerBadge(_host.MicConsumers.LatestSnapshot);
        SyncTrayState();
    }

    public async Task ActivateLaptopMicPlusBluetoothAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            _settings.PreferLaptopMicWithBtOutput = true;
            SaveSettings();
            if (_host.IsRunning)
            {
                await _host.SwitchToLaptopMicWithBluetoothOutputAsync().ConfigureAwait(true);
                RefreshDevicesAndCables();
                UpdateActiveBadges();
                _logger.Info("Switched live to Laptop Mic + Bluetooth Stereo A2DP.");
            }
            else
            {
                RefreshDevicesAndCables();
                StatusSubtitle = "Laptop Mic + Bluetooth Stereo selected (applies when turned ON).";
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Laptop Mic + BT switch failed", ex);
            StatusSubtitle = ex.Message;
        }
        finally
        {
            IsBusy = false;
            SyncTrayState();
        }
    }

    public void PollTelemetryTick()
    {
        var outM = _host.Outbound?.Metrics;
        var inM = _host.Inbound?.Metrics;

        MicRawMeter = DbToMeter(outM?.InputPeakDb ?? -120f);
        MicCleanMeter = DbToMeter(outM?.OutputPeakDb ?? -120f);
        InRawMeter = DbToMeter(inM?.InputPeakDb ?? -120f);
        InCleanMeter = DbToMeter(inM?.OutputPeakDb ?? -120f);

        MicRawDbText = FormatDb(outM?.InputPeakDb ?? -120f);
        MicCleanDbText = FormatDb(outM?.OutputPeakDb ?? -120f);
        InRawDbText = FormatDb(inM?.InputPeakDb ?? -120f);
        InCleanDbText = FormatDb(inM?.OutputPeakDb ?? -120f);

        var now = Stopwatch.GetTimestamp();
        var elapsedSec = Stopwatch.GetElapsedTime(_lastCpuTimestamp, now).TotalSeconds;
        if (elapsedSec >= 0.25)
        {
            _selfProcess.Refresh();
            var cpuNow = _selfProcess.TotalProcessorTime;
            _cachedCpuPct = ((cpuNow - _lastCpuTime).TotalSeconds / (elapsedSec * Environment.ProcessorCount)) * 100.0;
            _lastCpuTime = cpuNow;
            _lastCpuTimestamp = now;
        }

        var cpuPct = Math.Max(0.0, _cachedCpuPct);

        if (!_host.IsRunning)
        {
            IsCpuOverloaded = false;
            IsOutboundSleeping = false;
            InboundStatusBarText = "Press power to start";
            MicConsumerText = "Press power to start";
            MicConsumerWarning = false;
            ClearVolumeGuardBadges();
            CpuReadout = $"{Math.Max(0, cpuPct):F1}%";
            OutRtfReadout = "—";
            InRtfReadout = "—";
            LatencyReadout = "—";
            UnderrunsCount = 0;
            RenderOverflowsCount = 0;
            DiscontinuitiesCount = 0;
            TelemetryText = $"CPU: {Math.Max(0, cpuPct):F1}%   |   Out RTF: —   |   In RTF: —   |   Est. Pipeline Latency: —   |   Underruns: 0   |   OVF: 0";
            return;
        }

        IsOutboundSleeping = outM?.IsSleeping ?? false;
        UpdateInboundStatusBar();

        var overloaded = (outM?.IsCpuOverloaded ?? false) || (inM?.IsCpuOverloaded ?? false);
        if (overloaded != IsCpuOverloaded)
        {
            IsCpuOverloaded = overloaded;
            if (overloaded)
            {
                StatusBadgeText = "High CPU";
                StatusBadgeBrush = BrushWarn;
            }
            else if (_host.Status == EngineStatus.Active)
            {
                StatusBadgeText = "Active";
                StatusBadgeBrush = BrushActive;
            }

            SyncTrayState();
        }

        var outRtf = outM?.CurrentRtf ?? 0f;
        var inRtf = inM?.CurrentRtf ?? 0f;
        var outP90 = outM?.RtfP90 ?? 0f;
        var inP90 = inM?.RtfP90 ?? 0f;
        var outModelActive = outM is not null && !outM.IsSleeping && outM.IsDenoiserLoaded;
        var inModelActive = inM is not null && inM.IsDenoiserLoaded;
        var outDelayMs = outM is not null && outM.ActiveModelSampleRate > 0 && outModelActive
            ? 64.0 + (outM.AlgorithmicDelaySamples * 1000.0 / outM.ActiveModelSampleRate) + outM.LimiterLookaheadMs + (outRtf * 10.0)
            : outM is not null && outM.RenderSampleRate > 0
                ? 64.0
                : 0.0;
        var totalUnderruns = (outM?.RenderUnderruns ?? 0) + (inM?.RenderUnderruns ?? 0);
        var totalOverflows = (outM?.RenderOverflows ?? 0) + (inM?.RenderOverflows ?? 0);
        var totalDisc = (outM?.CaptureDiscontinuities ?? 0) + (inM?.CaptureDiscontinuities ?? 0);
        var totalSkipped = (outM?.IdleSkippedFrames ?? 0) + (inM?.IdleSkippedFrames ?? 0);
        var drift = outM?.DriftSkewPpm ?? 0f;

        CpuReadout = $"{Math.Max(0, cpuPct):F1}%";
        OutRtfReadout = !outModelActive ? "—" : outRtf > 0.001f ? $"{outRtf:F2}×" : "0.00×";
        InRtfReadout = !inModelActive ? "—" : inRtf > 0.001f ? $"{inRtf:F2}×" : "0.00×";
        LatencyReadout = outDelayMs > 0 ? $"{outDelayMs:F0} ms" : "—";
        UnderrunsCount = totalUnderruns;
        RenderOverflowsCount = totalOverflows;
        DiscontinuitiesCount = totalDisc;

        TelemetryText = $"CPU: {Math.Max(0, cpuPct):F1}% | Out p50/p90: {outRtf:F2}/{outP90:F2}× | In p50/p90: {inRtf:F2}/{inP90:F2}× | IdleSkipped: {totalSkipped} | Est. Lat: {outDelayMs:F0} ms | UR: {totalUnderruns} | OVF: {totalOverflows} | Drift: {drift:+0.0;-0.0;0.0} ppm";
    }

    private async Task SetOutboundTierAsync(PerformanceTier tier)
    {
        if (_settings.OutboundTier == tier)
        {
            return;
        }

        _settings.OutboundTier = tier;
        SaveSettings();
        OnPropertyChanged(nameof(IsLowCpuSelected));
        OnPropertyChanged(nameof(IsBalancedSelected));
        OnPropertyChanged(nameof(IsHighSelected));
        OnPropertyChanged(nameof(OutboundPerfNoteVisible));
        OnPropertyChanged(nameof(OutboundPerfNoteText));

        if (_host.IsRunning)
        {
            try
            {
                await _host.SetTierAsync(isOutbound: true, tier).ConfigureAwait(true);
                if (_settings.InboundTierMode == InboundTierSelection.MatchMic)
                {
                    await _host.SetTierAsync(isOutbound: false, tier, isMatchMic: true).ConfigureAwait(true);
                }

                ApplyLiveDspSettings();
                _logger.Info($"Switched Outbound tier live to {tier} (Inbound={_host.EffectiveInboundTier}).");
            }
            catch (Exception ex)
            {
                _logger.Error("Live tier swap failed", ex);
                StatusSubtitle = $"Mode switch failed: {ex.Message}";
            }
        }

        SyncTrayState();
    }

    private async Task ApplyInboundTierAsync()
    {
        if (!_host.IsRunning)
        {
            return;
        }

        var isMatchMic = _settings.InboundTierMode == InboundTierSelection.MatchMic;
        var target = AppSettings.ResolveInboundTier(_settings.OutboundTier, _settings.InboundTierMode);
        try
        {
            await _host.SetTierAsync(isOutbound: false, target, isMatchMic: isMatchMic).ConfigureAwait(true);
            ApplyLiveDspSettings();
            _logger.Info($"Switched Inbound tier live to {_host.EffectiveInboundTier} (requested={target}, matchMic={isMatchMic}).");
        }
        catch (Exception ex)
        {
            _logger.Error("Inbound tier swap failed", ex);
            StatusSubtitle = $"Inbound mode switch failed: {ex.Message}";
        }

        SyncTrayState();
    }

    private async Task SwitchDevicesSafeAsync(string micId, string outId, bool preferLaptopBt)
    {
        try
        {
            await _host.SetDevicesAsync(micId, outId, preferLaptopBt).ConfigureAwait(true);
            ApplyLiveDspSettings();
            UpdateActiveBadges();
        }
        catch (Exception ex)
        {
            _logger.Error("Device switch failed", ex);
            StatusSubtitle = ex.Message;
        }
    }

    private void ApplyLiveDspSettings()
    {
        ApplyLiveOutboundDsp();
        ApplyLiveInboundDsp();
    }

    private void ApplyLiveOutboundDsp()
    {
        if (_host.Outbound is null)
        {
            return;
        }

        var eff = _settings.GetEffectiveOutboundDsp();
        _host.Outbound.DspSettings.DenoiseEnabled = eff.DenoiseEnabled;
        _host.Outbound.DspSettings.DenoiseStrength = eff.DenoiseStrength;
        _host.Outbound.DspSettings.VoiceBoostEnabled = eff.VoiceBoostEnabled;
        _host.Outbound.DspSettings.VoiceBoost = eff.VoiceBoostLevel;
        _host.NotifyDspSettingsChanged(isOutbound: true);
    }

    private void ApplyLiveInboundDsp()
    {
        if (_host.Inbound is null)
        {
            return;
        }

        var eff = _settings.GetEffectiveInboundDsp();
        _host.Inbound.DspSettings.DenoiseEnabled = eff.DenoiseEnabled;
        _host.Inbound.DspSettings.DenoiseStrength = eff.DenoiseStrength;
        _host.Inbound.DspSettings.VoiceBoostEnabled = eff.VoiceBoostEnabled;
        _host.Inbound.DspSettings.VoiceBoost = eff.VoiceBoostLevel;
        ApplyLiveInboundEq();
        _host.NotifyDspSettingsChanged(isOutbound: false);
    }

    private void OnHostStatusChanged(object? sender, EngineStatus status)
    {
        _dispatchToUi(() =>
        {
            IsActive = status is EngineStatus.Active or EngineStatus.Recovering;
            StatusSubtitle = _host.LastStatusMessage;
            OnPropertyChanged(nameof(PowerHeadline));
            OnPropertyChanged(nameof(MicCardStatusLabel));
            OnPropertyChanged(nameof(InboundCardStatusLabel));
            OnPropertyChanged(nameof(RouteSummaryText));
            OnPropertyChanged(nameof(RouteTooltipText));
            switch (status)
            {
                case EngineStatus.Active:
                    StatusBadgeText = IsCpuOverloaded ? "High CPU" : "Active";
                    StatusBadgeBrush = IsCpuOverloaded ? BrushWarn : BrushActive;
                    DismissRuntimeError();
                    UpdateActiveBadges();
                    break;
                case EngineStatus.Recovering:
                    StatusBadgeText = "Recovering";
                    StatusBadgeBrush = BrushWarn;
                    break;
                case EngineStatus.Error:
                    StatusBadgeText = "Error";
                    StatusBadgeBrush = BrushErr;
                    RuntimeErrorText = _host.LastStatusMessage;
                    HasRuntimeError = true;
                    break;
                default:
                    StatusBadgeText = HasCableWarning ? "Warning" : "Off";
                    StatusBadgeBrush = HasCableWarning ? BrushWarn : BrushOff;
                    DismissDowngradeNotice();
                    break;
            }

            SyncTrayState();
        });
    }

    private void OnHostRecoveryMessage(object? sender, string message)
    {
        _logger.Info(message);
        _dispatchToUi(() => StatusSubtitle = message);
    }

    private void OnAutoDowngradeChanged(object? sender, AutoDowngradeEventArgs e)
    {
        _dispatchToUi(() =>
        {
            if (e.ToTier.HasValue)
            {
                var side = e.IsOutbound ? "Mic AI" : "Speaker AI";
                var label = FormatTierName(e.ToTier.Value);
                DowngradeNoticeText = $"Switched {side} to {label} (CPU overload) — saved setting unchanged";
                HasDowngradeNotice = true;
            }
            else if (!_host.OutboundDowngradedTier.HasValue && !_host.InboundDowngradedTier.HasValue)
            {
                DismissDowngradeNotice();
            }
        });
    }

    private static string FormatTierName(PerformanceTier tier) => tier switch
    {
        PerformanceTier.LowCpu => "Light 16k",
        PerformanceTier.Balanced => "Balanced 48k",
        PerformanceTier.High => "Ultra 48k",
        _ => tier.ToString(),
    };

    private void OnMicConsumersUpdated(object? sender, MicConsumerSnapshot snapshot) =>
        _dispatchToUi(() => RefreshConsumerBadge(snapshot));

    private void UpdateInboundStatusBar()
    {
        if (!_host.IsRunning)
        {
            InboundStatusBarText = "Press power to start";
            return;
        }

        if (!InboundCleanEnabled)
        {
            InboundStatusBarText = "Passthrough · Hi-Fi Cable";
            return;
        }

        if (IsAutoProfileCallCleanActive)
        {
            InboundStatusBarText = "Auto · Call Clean";
            return;
        }

        var inM = _host.Inbound?.Metrics;
        if (inM is null)
        {
            InboundStatusBarText = "Ready · Hi-Fi Cable";
            return;
        }

        if (inM.InputPeakDb > -65f)
        {
            InboundStatusBarText = "Active · Hi-Fi Cable";
        }
        else if (inM.FramesProcessed > 0)
        {
            InboundStatusBarText = "Idle — silent";
        }
        else
        {
            InboundStatusBarText = "Ready · Hi-Fi Cable";
        }
    }

    private void RefreshConsumerBadge(MicConsumerSnapshot snapshot)
    {
        var autoAction = _autoProfile.OnPollTick(
            _settings.AutoSwitchCallCleanOnCalls,
            _host.IsRunning,
            InboundCleanEnabled,
            snapshot.HasActiveVirtualMicConsumer);
        if (autoAction == AutoProfileAction.SwitchToCallClean)
        {
            _suppressAutoProfileOverride = true;
            try
            {
                if (!IsCallCleanPresetActive)
                {
                    ApplyCallCleanPresetInternal(isManual: false);
                }

                IsAutoProfileCallCleanActive = true;
            }
            finally
            {
                _suppressAutoProfileOverride = false;
            }
        }
        else if (autoAction == AutoProfileAction.RestoreToSpeakerBoost)
        {
            _suppressAutoProfileOverride = true;
            try
            {
                IsAutoProfileCallCleanActive = false;
                if (!IsSpeakerBoostPresetActive)
                {
                    ApplySpeakerBoostPresetInternal(isManual: false);
                }
            }
            finally
            {
                _suppressAutoProfileOverride = false;
            }
        }

        IsOutboundSleeping = _host.IsRunning && AppSettings.ShouldSleepOutbound(
            _settings.OutputMode, _settings.CallsOnlySleep, snapshot.HasActiveVirtualMicConsumer);

        if (!_host.IsRunning)
        {
            MicConsumerText = "Press power to start";
            MicConsumerWarning = false;
            return;
        }

        if (!OutboundCleanEnabled)
        {
            MicConsumerText = "Audio passed through";
            MicConsumerWarning = false;
            return;
        }

        if (snapshot.HasExternalBluetoothMicLock)
        {
            var holders = string.Join(", ", snapshot.Consumers.Where(c => c.IsBypassingVirtualMic).Select(c => c.DisplayName).Distinct());
            MicConsumerText = string.IsNullOrEmpty(holders)
                ? "Another app is holding BT mic open"
                : $"BT mic held by: {holders}";
            MicConsumerWarning = true;
            return;
        }

        var bypassing = snapshot.Consumers.Where(c => c.IsBypassingVirtualMic).Select(c => c.DisplayName).Distinct().ToList();
        if (bypassing.Count > 0)
        {
            MicConsumerText = $"Bypassing cable: {string.Join(", ", bypassing)}";
            MicConsumerWarning = true;
            return;
        }

        var active = snapshot.Consumers.Select(c => c.DisplayName).Distinct().ToList();
        MicConsumerText = active.Count > 0
            ? string.Join(", ", active)
            : IsOutboundSleeping
                ? "No active call app"
                : "Listening · no call app";
        MicConsumerWarning = false;
    }

    private void UpdateActiveBadges()
    {
        var cap = _host.ActiveCaptureEndpoint;
        var ren = _host.ActiveRenderEndpoint;
        OnPropertyChanged(nameof(IsHfpModeActive));
        OnPropertyChanged(nameof(OutboundPerfNoteVisible));
        OnPropertyChanged(nameof(OutboundPerfNoteText));
        OnPropertyChanged(nameof(IsInboundNarrowbandCapActive));
        OnPropertyChanged(nameof(InboundPerfNoteVisible));
        OnPropertyChanged(nameof(InboundPerfNoteText));
        if (cap is null || ren is null)
        {
            ActiveSampleRateBadge = "—";
            return;
        }

        if (DeviceClassification.IsBluetoothHandsFree(cap))
        {
            ActiveSampleRateBadge = $"BT HFP {cap.SampleRate / 1000.0:0.#} kHz";
        }
        else if (DeviceClassification.IsBluetoothStereo(ren.FriendlyName))
        {
            ActiveSampleRateBadge = $"Mic {cap.SampleRate / 1000.0:0.#}k / BT A2DP {ren.SampleRate / 1000.0:0.#}k";
        }
        else
        {
            ActiveSampleRateBadge = $"{cap.SampleRate / 1000.0:0.#} kHz / {ren.SampleRate / 1000.0:0.#} kHz";
        }
    }

    private void SyncTrayState()
    {
        var badge = IsActive
            ? (IsCpuOverloaded || _host.Status == EngineStatus.Recovering ? TrayBadgeState.Warning : TrayBadgeState.Active)
            : (HasCableWarning ? TrayBadgeState.Warning : TrayBadgeState.Off);

        var tooltip = IsActive
            ? $"VoiceClean — Active ({_host.EffectiveOutboundTier}/{_host.EffectiveInboundTier})"
            : "VoiceClean — Off";

        _tray.UpdateState(IsActive, _settings.OutputMode, badge, tooltip, MicCleanEnabled, OutboundVoiceBoostEnabled);
    }

    private void PollVolumeGuardAsync()
    {
        if (Interlocked.CompareExchange(ref _volumePollInFlight, 1, 0) != 0)
        {
            return;
        }

        var capId = _host.ActiveCaptureEndpoint?.Id;
        var renId = _host.ActiveRenderEndpoint?.Id;
        var lockEnabled = _settings.LockMicAndCableVolume100;

        _ = Task.Run(() =>
        {
            try
            {
                var snap = EndpointVolumeGuard.Poll(capId, renId);
                var capLow = snap.ActiveCaptureLow;
                var capPct = snap.ActiveCapturePercent;
                var cableLow = snap.VbCableOutputLow;
                var cablePct = snap.VbCableOutputPercent;
                var renLow = snap.ActiveRenderLow;
                var renPct = snap.ActiveRenderPercent;

                if (lockEnabled
                    && VolumeGuardSnapshot.ShouldAutoLock(VolumeGuardTarget.ActiveCapture)
                    && capLow
                    && !string.IsNullOrWhiteSpace(snap.ActiveCaptureId))
                {
                    if (EndpointVolumeGuard.SetEndpointVolume100(snap.ActiveCaptureId))
                    {
                        _logger.Info($"Volume lock restored {snap.ActiveCaptureName ?? "active mic"} from {capPct:0}% to 100%.");
                        capLow = false;
                        capPct = 100.0f;
                    }
                }

                if (lockEnabled
                    && VolumeGuardSnapshot.ShouldAutoLock(VolumeGuardTarget.VbCableOutput)
                    && cableLow
                    && !string.IsNullOrWhiteSpace(snap.VbCableOutputId))
                {
                    if (EndpointVolumeGuard.SetEndpointVolume100(snap.VbCableOutputId))
                    {
                        _logger.Info($"Volume lock restored CABLE Output from {cablePct:0}% to 100%.");
                        cableLow = false;
                        cablePct = 100.0f;
                    }
                }

                // Active Render (Speakers/Headphones) is intentionally NOT auto-locked so the user keeps
                // full control via headset/keyboard volume keys (passive < 95% warning chip remains available).

                _dispatchToUi(() =>
                {
                    if (!_host.IsRunning)
                    {
                        ClearVolumeGuardBadges();
                        return;
                    }

                    _lowCaptureId = snap.ActiveCaptureId;
                    _lowCableOutputId = snap.VbCableOutputId;
                    _lowRenderId = snap.ActiveRenderId;
                    IsHfpVolumeLow = capLow;
                    HfpVolumeBadgeText = capLow && capPct.HasValue ? $"Mic Vol {capPct.Value:0}% — Reset" : string.Empty;
                    IsCableVolumeLow = cableLow;
                    CableVolumeBadgeText = cableLow && cablePct.HasValue ? $"CABLE {cablePct.Value:0}% — Reset" : string.Empty;
                    IsRenderVolumeLow = renLow;
                    RenderVolumeBadgeText = renLow && renPct.HasValue ? $"Output {renPct.Value:0}% — Reset" : string.Empty;
                });
            }
            finally
            {
                Interlocked.Exchange(ref _volumePollInFlight, 0);
            }
        });
    }

    private void ClearVolumeGuardBadges()
    {
        _lowCaptureId = null;
        _lowCableOutputId = null;
        _lowRenderId = null;
        IsHfpVolumeLow = false;
        HfpVolumeBadgeText = string.Empty;
        IsCableVolumeLow = false;
        CableVolumeBadgeText = string.Empty;
        IsRenderVolumeLow = false;
        RenderVolumeBadgeText = string.Empty;
    }

    private void SaveSettings()
    {
        try
        {
            _settingsStore.SaveAtomic(_settings);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed saving settings.json", ex);
        }
    }

    private static double DbToMeter(float db) => Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);

    private static string FormatDb(float db) => db <= -90f ? "-∞ dB" : $"{db:0.0} dB";

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void StartBackgroundGuardTimer()
    {
        StopBackgroundGuardTimer();
        // Runs at 1 Hz independently of the UI DispatcherTimer so EndpointVolumeGuard and
        // tray overload state remain live while the window is hidden or minimized to tray.
        _backgroundGuardTimer = new Timer(_ => BackgroundGuardTick(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1));
    }

    private void StopBackgroundGuardTimer()
    {
        _backgroundGuardTimer?.Dispose();
        _backgroundGuardTimer = null;
    }

    private void BackgroundGuardTick()
    {
        if (!_host.IsRunning)
        {
            return;
        }

        PollVolumeGuardAsync();
        _host.EvaluateAutoDowngrade(1.0);

        var overloaded = (_host.Outbound?.Metrics.IsCpuOverloaded ?? false)
                         || (_host.Inbound?.Metrics.IsCpuOverloaded ?? false);
        if (overloaded != _isCpuOverloaded)
        {
            _dispatchToUi(() =>
            {
                if (overloaded == IsCpuOverloaded)
                {
                    return;
                }

                IsCpuOverloaded = overloaded;
                if (overloaded)
                {
                    StatusBadgeText = "High CPU";
                    StatusBadgeBrush = BrushWarn;
                }
                else if (_host.Status == EngineStatus.Active)
                {
                    StatusBadgeText = "Active";
                    StatusBadgeBrush = BrushActive;
                }

                SyncTrayState();
            });
        }
    }

    public void Cleanup()
    {
        StopBackgroundGuardTimer();
        SetMicHoldRaw(false);
        SetSpeakerHoldRaw(false);
        CloseMicTest();
        _micTestPlayer.PlaybackEnded -= OnMicTestPlaybackEnded;
        _ = _micTestPlayer.DisposeAsync();
        _host.StatusChanged -= OnHostStatusChanged;
        _host.RecoveryMessage -= OnHostRecoveryMessage;
        _host.AutoDowngradeChanged -= OnAutoDowngradeChanged;
        _host.MicConsumers.SnapshotUpdated -= OnMicConsumersUpdated;
        _selfProcess.Dispose();
    }
}
