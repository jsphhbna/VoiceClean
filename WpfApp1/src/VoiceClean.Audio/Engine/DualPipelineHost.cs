using System.Diagnostics;
using VoiceClean.Audio.Denoising;
using VoiceClean.Audio.Devices;
using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace VoiceClean.Audio.Engine;

public enum EngineStatus
{
    Off,
    Active,
    Recovering,
    Error,
}

public sealed record AutoDowngradeEventArgs(bool IsOutbound, PerformanceTier? FromTier, PerformanceTier? ToTier);

public sealed record DualPipelineOptions(
    string PhysicalMicId,
    string PhysicalOutputId,
    PerformanceTier OutboundTier = PerformanceTier.Balanced,
    PerformanceTier InboundTier = PerformanceTier.Balanced,
    OutputRoutingMode OutputMode = OutputRoutingMode.CallsOnly,
    bool EnableAiDenoising = true,
    bool EnableSystemRouting = true,
    bool PreferLaptopMicWithBtOutput = false,
    bool AutoFollowDeviceChanges = true,
    bool InitialOutboundDenoiseEnabled = true,
    bool InitialOutboundVoiceBoostEnabled = true,
    float InitialOutboundDenoiseStrength = 0.65f,
    float InitialOutboundBoostLevel = 0.45f,
    bool InitialInboundDenoiseEnabled = true,
    bool InitialInboundVoiceBoostEnabled = false,
    float InitialInboundDenoiseStrength = 1.0f,
    float InitialInboundBoostLevel = 0.0f,
    bool InboundMatchesMic = false,
    bool CallsOnlySleep = true);

/// <summary>
/// Coordinates both independent real-time pipelines (Outbound + Inbound) with:
/// - Independent OutboundTier / InboundTier settings (e.g., Balanced 48 kHz + Low CPU 16 kHz)
/// - Serialized SemaphoreSlim lifecycle + debounced MMDeviceNotificationClient recovery
/// - AUDCLNT_E_DEVICE_INVALIDATED catch/DisposeAsync/re-query/restart with bounded exponential backoff
/// - Windows 10 PKEY_Device_ContainerId Stereo <-> Hands-Free AG Audio pairing
/// - Instant BT HFP WasapiRecorder DisposeAsync() on Master OFF and "Laptop Mic + BT Output" mode
/// - External-app BT HFP lock & Active Mic Consumer monitoring (IAudioSessionManager2)
/// </summary>
public sealed class DualPipelineHost : IAsyncDisposable
{
    private readonly ModelManager _modelManager;
    private readonly Func<PerformanceTier, IDenoiser> _denoiserFactory;
    private readonly SystemRoutingController _routing;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _outboundDenoiserGate = new(1, 1);
    private readonly SemaphoreSlim _inboundDenoiserGate = new(1, 1);
    private readonly object _denoiserStateLock = new();
    private readonly RecoveryBackoff _recoveryBackoff = new(initialMs: 300, maxMs: 2400, maxAttempts: 5);
    private readonly MicConsumerMonitor _micConsumers = new();
    private readonly AutoDowngradeController _outboundDowngrader = new();
    private readonly AutoDowngradeController _inboundDowngrader = new();

    private NotificationMonitor? _notificationMonitor;
    private AudioPipeline? _outbound;
    private AudioPipeline? _inbound;
    private PerformanceTier? _outboundLoadedTier;
    private PerformanceTier? _inboundLoadedTier;
    private PerformanceTier? _outboundDowngradedTier;
    private PerformanceTier? _inboundDowngradedTier;
    private int _outboundSyncVersion;
    private int _inboundSyncVersion;
    private Task _outboundSyncTask = Task.CompletedTask;
    private Task _inboundSyncTask = Task.CompletedTask;
    private bool _hasActiveVirtualMicConsumer;

    private string? _hiFiInputRenderId;
    private string? _vbOutputCaptureId;
    private DevicePreference? _preferredCapture;
    private DevicePreference? _preferredRender;
    private bool _enableAiDenoising = true;
    private bool _enableSystemRouting = true;
    private bool _preferLaptopMicWithBtOutput;
    private bool _autoFollowDeviceChanges = true;
    private bool _initialOutboundDenoiseEnabled = true;
    private bool _initialOutboundVoiceBoostEnabled = true;
    private float _initialOutboundDenoiseStrength = 0.65f;
    private float _initialOutboundBoostLevel = 0.45f;
    private bool _initialInboundDenoiseEnabled = true;
    private bool _initialInboundVoiceBoostEnabled;
    private float _initialInboundDenoiseStrength = 1.0f;
    private float _initialInboundBoostLevel;
    private bool _inboundMatchesMic;
    private bool _callsOnlySleep = true;
    private readonly float[] _inboundEqGains = new float[GraphicEqualizer5Band.BandCount];
    private bool _isUserActive;
    private ProcessPriorityClass? _savedProcessPriority;
    private int _recoveryScheduled;
    private DateTimeOffset _suppressNotificationsUntilUtc = DateTimeOffset.MinValue;

    public DualPipelineHost(
        ModelManager? modelManager = null,
        SystemRoutingController? routing = null,
        Func<PerformanceTier, IDenoiser>? denoiserFactory = null)
    {
        _modelManager = modelManager ?? new ModelManager();
        _denoiserFactory = denoiserFactory ?? (tier => _modelManager.CreateDenoiser(tier));
        _routing = routing ?? new SystemRoutingController();
        _micConsumers.SnapshotUpdated += OnMicConsumersUpdatedInternal;
    }

    public AudioPipeline? Outbound => _outbound;

    public AudioPipeline? Inbound => _inbound;

    public SystemRoutingController Routing => _routing;

    public MicConsumerMonitor MicConsumers => _micConsumers;

    public EngineStatus Status { get; private set; } = EngineStatus.Off;

    public PerformanceTier OutboundTier { get; private set; } = PerformanceTier.Balanced;

    public PerformanceTier EffectiveOutboundTier { get; private set; } = PerformanceTier.Balanced;

    public bool IsOutboundNarrowband => (ActiveCaptureEndpoint?.SampleRate ?? 0) is > 0 and <= 16_000;

    public bool IsInboundNarrowband => (ActiveRenderEndpoint?.SampleRate ?? 0) is > 0 and <= 16_000;

    public bool IsOutboundBluetoothHfpActive { get; private set; }

    public bool IsInboundBluetoothHfpActive { get; private set; }

    public PerformanceTier InboundTier { get; private set; } = PerformanceTier.Balanced;

    public PerformanceTier EffectiveInboundTier { get; private set; } = PerformanceTier.Balanced;

    public OutputRoutingMode OutputMode { get; private set; } = OutputRoutingMode.CallsOnly;

    public bool CallsOnlySleep => _callsOnlySleep;

    public bool IsOutboundSleeping => _outbound?.Metrics.IsSleeping ?? false;

    public bool IsOutboundDenoiserLoaded => _outbound?.Metrics.IsDenoiserLoaded ?? false;

    public bool IsInboundDenoiserLoaded => _inbound?.Metrics.IsDenoiserLoaded ?? false;

    public bool PreferLaptopMicWithBtOutput => _preferLaptopMicWithBtOutput;

    public EndpointFormatInfo? ActiveCaptureEndpoint { get; private set; }

    public EndpointFormatInfo? ActiveRenderEndpoint { get; private set; }

    public string LastStatusMessage { get; private set; } = "Off";

    public bool IsRunning => _isUserActive;

    public event EventHandler<EngineStatus>? StatusChanged;

    public event EventHandler<string>? RecoveryMessage;

    public event EventHandler<AutoDowngradeEventArgs>? AutoDowngradeChanged;

    public PerformanceTier? OutboundDowngradedTier => _outboundDowngradedTier;

    public PerformanceTier? InboundDowngradedTier => _inboundDowngradedTier;

    public async Task StartAsync(DualPipelineOptions options, CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopInternalAsync(restoreDefaults: true).ConfigureAwait(false);

            var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
            var formats = endpoints.Select(e => e.Format).ToList();

            var prefCap = formats.FirstOrDefault(e => string.Equals(e.Id, options.PhysicalMicId, StringComparison.OrdinalIgnoreCase));
            var prefRen = formats.FirstOrDefault(e => string.Equals(e.Id, options.PhysicalOutputId, StringComparison.OrdinalIgnoreCase));

            _preferredCapture = prefCap is not null
                ? new DevicePreference(prefCap.Id, prefCap.FriendlyName, prefCap.ContainerId)
                : new DevicePreference(options.PhysicalMicId, null, null);
            _preferredRender = prefRen is not null
                ? new DevicePreference(prefRen.Id, prefRen.FriendlyName, prefRen.ContainerId)
                : new DevicePreference(options.PhysicalOutputId, null, null);

            OutboundTier = options.OutboundTier;
            InboundTier = options.InboundTier;
            OutputMode = options.OutputMode;
            _enableAiDenoising = options.EnableAiDenoising;
            _enableSystemRouting = options.EnableSystemRouting;
            _preferLaptopMicWithBtOutput = options.PreferLaptopMicWithBtOutput;
            _autoFollowDeviceChanges = options.AutoFollowDeviceChanges;
            _initialOutboundDenoiseEnabled = options.InitialOutboundDenoiseEnabled;
            _initialOutboundVoiceBoostEnabled = options.InitialOutboundVoiceBoostEnabled;
            _initialOutboundDenoiseStrength = options.InitialOutboundDenoiseStrength;
            _initialOutboundBoostLevel = options.InitialOutboundBoostLevel;
            _initialInboundDenoiseEnabled = options.InitialInboundDenoiseEnabled;
            _initialInboundVoiceBoostEnabled = options.InitialInboundVoiceBoostEnabled;
            _initialInboundDenoiseStrength = options.InitialInboundDenoiseStrength;
            _initialInboundBoostLevel = options.InitialInboundBoostLevel;
            _inboundMatchesMic = options.InboundMatchesMic;
            _callsOnlySleep = options.CallsOnlySleep;
            _outboundDowngradedTier = null;
            _inboundDowngradedTier = null;
            _outboundDowngrader.Reset();
            _inboundDowngrader.Reset();
            _recoveryBackoff.Reset();

            await StartPipelinesWithPairingLockedAsync(endpoints, cancellationToken).ConfigureAwait(false);

            lock (_denoiserStateLock)
            {
                _isUserActive = true;
            }

            ElevateProcessPriority();
            EnsureNotificationMonitor();
            _micConsumers.UpdateTargets(_vbOutputCaptureId, ActiveCaptureEndpoint?.Id, checkAllBtHfpMics: true);
            _micConsumers.Start(MicConsumerMonitor.DefaultActivePollInterval);
            SetStatus(EngineStatus.Active, ActiveStatusSummary());
        }
        catch (Exception ex)
        {
            await StopInternalAsync(restoreDefaults: true).ConfigureAwait(false);
            SetStatus(EngineStatus.Error, ex.Message);
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public Task StartPassthroughAsync(
        string physicalMicId,
        string physicalOutputId,
        CancellationToken cancellationToken = default) =>
        StartAsync(new DualPipelineOptions(
            PhysicalMicId: physicalMicId,
            PhysicalOutputId: physicalOutputId,
            EnableAiDenoising: false,
            EnableSystemRouting: false), cancellationToken);

    /// <summary>
    /// One-click "Laptop Mic + Bluetooth Output" quick mode.
    /// Immediately stops & DisposeAsync()s any active BT HFP WasapiRecorder so Windows restores
    /// Stereo A2DP playback right away.
    /// </summary>
    public async Task SwitchToLaptopMicWithBluetoothOutputAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _preferLaptopMicWithBtOutput = true;
            if (!_isUserActive)
            {
                return;
            }

            SetStatus(EngineStatus.Recovering, "Releasing BT HFP mic -> switching to Laptop Mic + BT Stereo...");
            await TeardownPipelinesOnlyAsync().ConfigureAwait(false);
            await Task.Delay(350, cancellationToken).ConfigureAwait(false); // let Win10 settle A2DP endpoint

            var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
            await StartPipelinesWithPairingLockedAsync(endpoints, cancellationToken).ConfigureAwait(false);
            _micConsumers.UpdateTargets(_vbOutputCaptureId, ActiveCaptureEndpoint?.Id, checkAllBtHfpMics: true);
            SetStatus(EngineStatus.Active, ActiveStatusSummary());
        }
        catch (Exception ex)
        {
            await RestoreDefaultsSafelyOnErrorAsync("Laptop Mic + BT switch failed").ConfigureAwait(false);
            SetStatus(EngineStatus.Error, $"Quick mode switch failed — Windows defaults restored: {ex.Message}");
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Manually selects physical mic & output devices (disabling quick mode override if BT mic chosen)
    /// and re-applies Windows 10 Stereo/Hands-Free ContainerId pairing cleanly.
    /// </summary>
    public async Task SetDevicesAsync(
        string physicalMicId,
        string physicalOutputId,
        bool preferLaptopMicWithBtOutput = false,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
            var formats = endpoints.Select(e => e.Format).ToList();
            var cap = formats.FirstOrDefault(e => string.Equals(e.Id, physicalMicId, StringComparison.OrdinalIgnoreCase));
            var ren = formats.FirstOrDefault(e => string.Equals(e.Id, physicalOutputId, StringComparison.OrdinalIgnoreCase));

            _preferredCapture = cap is not null
                ? new DevicePreference(cap.Id, cap.FriendlyName, cap.ContainerId)
                : new DevicePreference(physicalMicId, null, null);
            _preferredRender = ren is not null
                ? new DevicePreference(ren.Id, ren.FriendlyName, ren.ContainerId)
                : new DevicePreference(physicalOutputId, null, null);
            _preferLaptopMicWithBtOutput = preferLaptopMicWithBtOutput;

            if (!_isUserActive)
            {
                return;
            }

            SetStatus(EngineStatus.Recovering, "Switching audio devices...");
            await TeardownPipelinesOnlyAsync().ConfigureAwait(false);
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            await StartPipelinesWithPairingLockedAsync(DeviceCatalog.EnumerateActiveEndpoints(), cancellationToken).ConfigureAwait(false);
            _micConsumers.UpdateTargets(_vbOutputCaptureId, ActiveCaptureEndpoint?.Id, checkAllBtHfpMics: true);
            SetStatus(EngineStatus.Active, ActiveStatusSummary());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Independently swaps the Outbound or Inbound model live (e.g., Balanced 48 kHz outbound + Low CPU 16 kHz inbound).
    /// Respects lazy-loading: does NOT allocate an ONNX session when that side is bypassed, at 0%, or sleeping.
    /// </summary>
    public async Task SetTierAsync(bool isOutbound, PerformanceTier newTier, bool? isMatchMic = null)
    {
        int version;
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_denoiserStateLock)
            {
                if (isOutbound)
                {
                    OutboundTier = newTier;
                    _outboundDowngradedTier = null;
                    _outboundDowngrader.Reset(_outbound?.Metrics.RenderUnderruns ?? 0);
                    EffectiveOutboundTier = IsOutboundNarrowband ? PerformanceTier.LowCpu : newTier;
                }
                else
                {
                    InboundTier = newTier;
                    _inboundDowngradedTier = null;
                    _inboundDowngrader.Reset(_inbound?.Metrics.RenderUnderruns ?? 0);
                    if (isMatchMic.HasValue)
                    {
                        _inboundMatchesMic = isMatchMic.Value;
                    }

                    EffectiveInboundTier = (_inboundMatchesMic && IsInboundNarrowband)
                        ? PerformanceTier.LowCpu
                        : newTier;
                }

                version = BumpSyncVersionLocked(isOutbound);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        AutoDowngradeChanged?.Invoke(this, new AutoDowngradeEventArgs(isOutbound, null, null));
        await SyncDenoiserInternalAsync(isOutbound, version).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores the saved user tier after a non-destructive CPU overload auto-downgrade.
    /// </summary>
    public async Task RestoreDowngradedTierAsync(bool isOutbound)
    {
        int version;
        lock (_denoiserStateLock)
        {
            if (isOutbound)
            {
                _outboundDowngradedTier = null;
                _outboundDowngrader.Reset(_outbound?.Metrics.RenderUnderruns ?? 0);
            }
            else
            {
                _inboundDowngradedTier = null;
                _inboundDowngrader.Reset(_inbound?.Metrics.RenderUnderruns ?? 0);
            }

            version = BumpSyncVersionLocked(isOutbound);
        }

        AutoDowngradeChanged?.Invoke(this, new AutoDowngradeEventArgs(isOutbound, null, null));
        await SyncDenoiserInternalAsync(isOutbound, version).ConfigureAwait(false);
    }

    /// <summary>
    /// Evaluates sustained CPU overload with hysteresis (called at ~1 Hz off the audio threads).
    /// Steps runtime tier down one notch (High -&gt; Balanced -&gt; LowCpu) WITHOUT overwriting saved user tier.
    /// </summary>
    public void EvaluateAutoDowngrade(double dtSeconds)
    {
        TryEvaluateSide(isOutbound: true, dtSeconds);
        TryEvaluateSide(isOutbound: false, dtSeconds);
    }

    private void TryEvaluateSide(bool isOutbound, double dtSeconds)
    {
        PerformanceTier? fromTier = null;
        PerformanceTier? nextTier = null;
        lock (_denoiserStateLock)
        {
            var pipeline = isOutbound ? _outbound : _inbound;
            var isDenoising = _isUserActive
                              && pipeline is not null
                              && pipeline.Metrics.IsDenoiserLoaded
                              && !(isOutbound && pipeline.Metrics.IsSleeping);
            var rtfP90 = pipeline?.Metrics.RtfP90 ?? 0f;
            var underruns = pipeline?.Metrics.RenderUnderruns ?? 0L;
            var currentEff = ComputeEffectiveTierLocked(isOutbound);
            var controller = isOutbound ? _outboundDowngrader : _inboundDowngrader;

            if (controller.Evaluate(dtSeconds, rtfP90, underruns, isDenoising, currentEff, out var suggested)
                && suggested.HasValue)
            {
                fromTier = currentEff;
                nextTier = suggested.Value;
                if (isOutbound)
                {
                    _outboundDowngradedTier = nextTier;
                    EffectiveOutboundTier = nextTier.Value;
                }
                else
                {
                    _inboundDowngradedTier = nextTier;
                    EffectiveInboundTier = nextTier.Value;
                }
            }
        }

        if (nextTier.HasValue)
        {
            var side = isOutbound ? "Mic AI" : "Speaker AI";
            RecoveryMessage?.Invoke(this, $"CPU overload sustained — stepped {side} from {fromTier} to {nextTier} (saved preference unchanged).");
            AutoDowngradeChanged?.Invoke(this, new AutoDowngradeEventArgs(isOutbound, fromTier, nextTier));
            RequestDenoiserSync(isOutbound);
        }
    }

    public RoutingOperationReport SwitchOutputMode(OutputRoutingMode newMode)
    {
        OutputMode = newMode;
        RoutingOperationReport report;
        if (!_routing.IsRoutingActive || string.IsNullOrWhiteSpace(_hiFiInputRenderId))
        {
            report = new RoutingOperationReport(true, [], []);
        }
        else
        {
            _suppressNotificationsUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(700);
            report = _routing.SwitchOutputMode(_hiFiInputRenderId, newMode);
        }

        RecomputeOutboundSleepAndSync();
        return report;
    }

    public void SetCallsOnlySleep(bool enabled)
    {
        _callsOnlySleep = enabled;
        RecomputeOutboundSleepAndSync();
    }

    public void SetInboundGraphicEq(float g0, float g1, float g2, float g3, float g4)
    {
        lock (_denoiserStateLock)
        {
            _inboundEqGains[0] = GraphicEqualizer5Band.ClampGain(g0);
            _inboundEqGains[1] = GraphicEqualizer5Band.ClampGain(g1);
            _inboundEqGains[2] = GraphicEqualizer5Band.ClampGain(g2);
            _inboundEqGains[3] = GraphicEqualizer5Band.ClampGain(g3);
            _inboundEqGains[4] = GraphicEqualizer5Band.ClampGain(g4);
            _inbound?.DspSettings.SetGraphicEqGains(
                _inboundEqGains[0],
                _inboundEqGains[1],
                _inboundEqGains[2],
                _inboundEqGains[3],
                _inboundEqGains[4]);
        }
    }

    /// <summary>
    /// Updates Outbound sleep state from a <see cref="MicConsumerSnapshot"/> (live poll or test hook)
    /// and lazy-loads or disposes the Outbound ONNX session off-thread accordingly.
    /// </summary>
    public void ApplyConsumerSnapshot(MicConsumerSnapshot snapshot)
    {
        lock (_denoiserStateLock)
        {
            _hasActiveVirtualMicConsumer = snapshot.HasActiveVirtualMicConsumer;
        }

        RecomputeOutboundSleepAndSync();
    }

    /// <summary>
    /// Call after modifying live DSP toggles/sliders so unused sherpa-onnx sessions are
    /// immediately disposed off-thread or lazy-loaded asynchronously when re-enabled.
    /// </summary>
    public void NotifyDspSettingsChanged(bool isOutbound)
    {
        AudioPipeline? pipeline;
        lock (_denoiserStateLock)
        {
            pipeline = isOutbound ? _outbound : _inbound;
            if (pipeline is not null)
            {
                if (isOutbound)
                {
                    _initialOutboundDenoiseEnabled = pipeline.DspSettings.DenoiseEnabled;
                    _initialOutboundDenoiseStrength = pipeline.DspSettings.DenoiseStrength;
                    _initialOutboundVoiceBoostEnabled = pipeline.DspSettings.VoiceBoostEnabled;
                    _initialOutboundBoostLevel = pipeline.DspSettings.VoiceBoost;
                }
                else
                {
                    _initialInboundDenoiseEnabled = pipeline.DspSettings.DenoiseEnabled;
                    _initialInboundDenoiseStrength = pipeline.DspSettings.DenoiseStrength;
                    _initialInboundVoiceBoostEnabled = pipeline.DspSettings.VoiceBoostEnabled;
                    _initialInboundBoostLevel = pipeline.DspSettings.VoiceBoost;
                }
            }
        }

        RequestDenoiserSync(isOutbound);
    }

    public Task SyncDenoiserNowAsync(bool isOutbound)
    {
        int version;
        lock (_denoiserStateLock)
        {
            version = BumpSyncVersionLocked(isOutbound);
        }

        return SyncDenoiserInternalAsync(isOutbound, version);
    }

    private void RecomputeOutboundSleepAndSync()
    {
        bool shouldSleep;
        AudioPipeline? outbound;
        lock (_denoiserStateLock)
        {
            shouldSleep = AppSettings.ShouldSleepOutbound(OutputMode, _callsOnlySleep, _hasActiveVirtualMicConsumer);
            outbound = _outbound;
            if (outbound is not null)
            {
                outbound.DspSettings.SleepNoCallApp = shouldSleep;
                outbound.Metrics.IsSleeping = shouldSleep;
                if (shouldSleep)
                {
                    outbound.Metrics.CurrentRtf = 0f;
                    outbound.Metrics.RtfP90 = 0f;
                    outbound.Metrics.IsCpuOverloaded = false;
                }
            }
        }

        if (outbound is not null)
        {
            RequestDenoiserSync(isOutbound: true);
        }
    }

    private void RequestDenoiserSync(bool isOutbound)
    {
        int version;
        lock (_denoiserStateLock)
        {
            if (!_isUserActive)
            {
                return;
            }

            version = BumpSyncVersionLocked(isOutbound);
            var task = Task.Run(() => SyncDenoiserInternalAsync(isOutbound, version));
            if (isOutbound)
            {
                _outboundSyncTask = task;
            }
            else
            {
                _inboundSyncTask = task;
            }
        }
    }

    private int BumpSyncVersionLocked(bool isOutbound) =>
        isOutbound ? ++_outboundSyncVersion : ++_inboundSyncVersion;

    private bool ComputeShouldLoadLocked(bool isOutbound)
    {
        if (!_isUserActive || !_enableAiDenoising)
        {
            return false;
        }

        var pipeline = isOutbound ? _outbound : _inbound;
        if (pipeline is null)
        {
            return false;
        }

        // P1-5: Keep the active Outbound T=1 ONNX model warm in RAM during Calls Only Standby
        // (0.00% idle spin, 0 ms reload latency on wake). Still unloads on Power OFF, Your Microphone OFF,
        // Noise Removal OFF / 0%, and whenever Speaker Noise Removal is OFF.
        return pipeline.DspSettings.DenoiseEnabled && pipeline.DspSettings.DenoiseStrength > 0.001f;
    }

    private PerformanceTier ComputeEffectiveTierLocked(bool isOutbound)
    {
        var baseTier = isOutbound
            ? (IsOutboundNarrowband ? PerformanceTier.LowCpu : OutboundTier)
            : ((_inboundMatchesMic && IsInboundNarrowband) ? PerformanceTier.LowCpu : InboundTier);
        var overrideTier = isOutbound ? _outboundDowngradedTier : _inboundDowngradedTier;
        return overrideTier.HasValue && TierRank(overrideTier.Value) < TierRank(baseTier)
            ? overrideTier.Value
            : baseTier;
    }

    private static int TierRank(PerformanceTier tier) => tier switch
    {
        PerformanceTier.LowCpu => 0,
        PerformanceTier.Balanced => 1,
        PerformanceTier.High => 2,
        _ => 1,
    };

    private async Task SyncDenoiserInternalAsync(bool isOutbound, int expectedVersion)
    {
        var gate = isOutbound ? _outboundDenoiserGate : _inboundDenoiserGate;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            AudioPipeline? pipeline;
            bool shouldLoad;
            PerformanceTier targetTier;
            PerformanceTier? loadedTier;
            lock (_denoiserStateLock)
            {
                var currentVersion = isOutbound ? _outboundSyncVersion : _inboundSyncVersion;
                if (expectedVersion != currentVersion)
                {
                    return;
                }

                pipeline = isOutbound ? _outbound : _inbound;
                if (!_isUserActive || pipeline is null)
                {
                    return;
                }

                shouldLoad = ComputeShouldLoadLocked(isOutbound);
                targetTier = ComputeEffectiveTierLocked(isOutbound);
                loadedTier = isOutbound ? _outboundLoadedTier : _inboundLoadedTier;
            }

            if (!shouldLoad)
            {
                if (loadedTier is null && !pipeline.Metrics.IsDenoiserLoaded)
                {
                    return;
                }

                await pipeline.TrySwapDenoiserAsync(null, disposePrevious: true).ConfigureAwait(false);
                lock (_denoiserStateLock)
                {
                    var currentVersion = isOutbound ? _outboundSyncVersion : _inboundSyncVersion;
                    var currentPipeline = isOutbound ? _outbound : _inbound;
                    if (expectedVersion == currentVersion && ReferenceEquals(pipeline, currentPipeline))
                    {
                        if (isOutbound) _outboundLoadedTier = null;
                        else _inboundLoadedTier = null;
                    }
                }

                return;
            }

            if (loadedTier == targetTier && pipeline.Metrics.IsDenoiserLoaded)
            {
                return;
            }

            IDenoiser next;
            try
            {
                next = _denoiserFactory(targetTier);
            }
            catch (Exception ex)
            {
                RecoveryMessage?.Invoke(this, $"Failed to load {targetTier} denoiser: {ex.Message}");
                return;
            }

            // Re-check before swapping in case user toggled OFF / slept / stopped during the load window.
            bool stillValid;
            lock (_denoiserStateLock)
            {
                var currentVersion = isOutbound ? _outboundSyncVersion : _inboundSyncVersion;
                var currentPipeline = isOutbound ? _outbound : _inbound;
                stillValid = expectedVersion == currentVersion
                             && ReferenceEquals(pipeline, currentPipeline)
                             && ComputeShouldLoadLocked(isOutbound)
                             && ComputeEffectiveTierLocked(isOutbound) == targetTier;
            }

            if (!stillValid)
            {
                next.Dispose();
                return;
            }

            var accepted = await pipeline.TrySwapDenoiserAsync(next, disposePrevious: true).ConfigureAwait(false);
            if (!accepted)
            {
                next.Dispose();
                return;
            }

            lock (_denoiserStateLock)
            {
                var currentVersion = isOutbound ? _outboundSyncVersion : _inboundSyncVersion;
                var currentPipeline = isOutbound ? _outbound : _inbound;
                if (expectedVersion == currentVersion && ReferenceEquals(pipeline, currentPipeline))
                {
                    if (isOutbound)
                    {
                        _outboundLoadedTier = targetTier;
                        EffectiveOutboundTier = targetTier;
                    }
                    else
                    {
                        _inboundLoadedTier = targetTier;
                        EffectiveInboundTier = targetTier;
                    }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void OnMicConsumersUpdatedInternal(object? sender, MicConsumerSnapshot snapshot) =>
        ApplyConsumerSnapshot(snapshot);

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync(restoreDefaults: true).ConfigureAwait(false);
            SetStatus(EngineStatus.Off, "Off");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _micConsumers.SnapshotUpdated -= OnMicConsumersUpdatedInternal;
        await StopAsync().ConfigureAwait(false);
        try { await _outboundSyncTask.ConfigureAwait(false); } catch { /* ignore */ }
        try { await _inboundSyncTask.ConfigureAwait(false); } catch { /* ignore */ }
        _micConsumers.Dispose();
        _notificationMonitor?.Dispose();
        _outboundDenoiserGate.Dispose();
        _inboundDenoiserGate.Dispose();
        _lifecycleGate.Dispose();
    }

    private async Task StartPipelinesWithPairingLockedAsync(
        IReadOnlyList<DeviceSnapshot> endpoints,
        CancellationToken cancellationToken)
    {
        var cableCheck = DeviceCatalog.CheckVirtualCables(endpoints);
        if (cableCheck.Status != VirtualCableStatus.Ready)
        {
            throw new InvalidOperationException(cableCheck.Message);
        }

        var formats = endpoints.Select(e => e.Format).ToList();
        var prefCap = DeviceMatcher.MatchPhysicalEndpoint(
            formats, EndpointFlow.Capture, _preferredCapture);
        var prefRen = DeviceMatcher.MatchPhysicalEndpoint(
            formats, EndpointFlow.Render, _preferredRender,
            preferBluetoothStereo: _preferLaptopMicWithBtOutput);

        var resolved = BluetoothPairing.ResolveSelection(
            formats, prefCap, prefRen, _preferLaptopMicWithBtOutput);

        ActiveCaptureEndpoint = resolved.Capture;
        ActiveRenderEndpoint = resolved.Render;
        _vbOutputCaptureId = cableCheck.VbCableOutput!.Id;
        _hiFiInputRenderId = cableCheck.HiFiCableInput!.Id;

        // Physics-only tier caps (never waste 48 kHz inference on/into <= 16 kHz endpoints; zero device-name rules).
        var outboundIsHfp = DeviceClassification.IsBluetoothHandsFree(resolved.Capture);
        var inboundIsHfp = DeviceClassification.IsBluetoothHandsFree(resolved.Render);
        var effectiveOutboundTier = resolved.Capture.SampleRate is > 0 and <= 16_000
            ? PerformanceTier.LowCpu
            : OutboundTier;
        var effectiveInboundTier = (_inboundMatchesMic && resolved.Render.SampleRate is > 0 and <= 16_000)
            ? PerformanceTier.LowCpu
            : InboundTier;

        IsOutboundBluetoothHfpActive = outboundIsHfp;
        IsInboundBluetoothHfpActive = inboundIsHfp;
        EffectiveOutboundTier = effectiveOutboundTier;
        EffectiveInboundTier = effectiveInboundTier;

        var hasConsumer = false;
        if (OutputMode == OutputRoutingMode.CallsOnly && _callsOnlySleep)
        {
            hasConsumer = _micConsumers
                .ScanOnce(_vbOutputCaptureId, resolved.Capture.Id, checkAllBtHfpMics: false)
                .HasActiveVirtualMicConsumer;
        }

        var initialSleep = AppSettings.ShouldSleepOutbound(OutputMode, _callsOnlySleep, hasConsumer);
        // P1-5: Load Outbound T=1 model warm even if starting in Standby (0.00% idle spin, instant wake).
        var wantOutboundModel = _enableAiDenoising
                                && _initialOutboundDenoiseEnabled
                                && _initialOutboundDenoiseStrength > 0.001f;
        var wantInboundModel = _enableAiDenoising
                               && _initialInboundDenoiseEnabled
                               && _initialInboundDenoiseStrength > 0.001f;

        IDenoiser? initialOutDenoiser = wantOutboundModel ? _denoiserFactory(effectiveOutboundTier) : null;
        IDenoiser? initialInDenoiser = wantInboundModel ? _denoiserFactory(effectiveInboundTier) : null;

        try
        {
            _outbound = new AudioPipeline(new PipelineOptions(
                Name: "Outbound",
                CaptureDeviceId: resolved.Capture.Id,
                RenderDeviceId: cableCheck.VbCableInput!.Id,
                RequirePhysicalCapture: true,
                RequirePhysicalRender: false,
                EnableHpf: true,
                HpfCutoffHz: VoiceClarityChain.DefaultHpfCutoffHz,
                IsInbound: false,
                DiagnosticLog: msg => RecoveryMessage?.Invoke(this, msg),
                DisposeDenoiserOnStop: true),
                initialOutDenoiser);
            initialOutDenoiser = null;

            _inbound = new AudioPipeline(new PipelineOptions(
                Name: "Inbound",
                CaptureDeviceId: cableCheck.HiFiCableOutput!.Id,
                RenderDeviceId: resolved.Render.Id,
                RequirePhysicalCapture: false,
                RequirePhysicalRender: true,
                EnableHpf: true,
                HpfCutoffHz: 60.0,
                IsInbound: true,
                DiagnosticLog: msg => RecoveryMessage?.Invoke(this, msg),
                DisposeDenoiserOnStop: true),
                initialInDenoiser);
            initialInDenoiser = null;
        }
        catch
        {
            initialOutDenoiser?.Dispose();
            initialInDenoiser?.Dispose();
            throw;
        }

        lock (_denoiserStateLock)
        {
            _hasActiveVirtualMicConsumer = hasConsumer;
            _outboundLoadedTier = wantOutboundModel ? effectiveOutboundTier : null;
            _inboundLoadedTier = wantInboundModel ? effectiveInboundTier : null;
        }

        _outbound.DspSettings.SleepNoCallApp = initialSleep;
        _outbound.Metrics.IsSleeping = initialSleep;
        _outbound.DspSettings.DenoiseEnabled = _initialOutboundDenoiseEnabled;
        _outbound.DspSettings.DenoiseStrength = _initialOutboundDenoiseStrength;
        _outbound.DspSettings.VoiceBoostEnabled = _initialOutboundVoiceBoostEnabled;
        _outbound.DspSettings.VoiceBoost = _initialOutboundBoostLevel;

        _inbound.DspSettings.DenoiseEnabled = _initialInboundDenoiseEnabled;
        _inbound.DspSettings.DenoiseStrength = _initialInboundDenoiseStrength;
        _inbound.DspSettings.VoiceBoostEnabled = _initialInboundVoiceBoostEnabled;
        _inbound.DspSettings.VoiceBoost = _initialInboundBoostLevel;
        lock (_denoiserStateLock)
        {
            _inbound.DspSettings.SetGraphicEqGains(
                _inboundEqGains[0],
                _inboundEqGains[1],
                _inboundEqGains[2],
                _inboundEqGains[3],
                _inboundEqGains[4]);
        }

        _outbound.Invalidated += OnPipelineInvalidated;
        _inbound.Invalidated += OnPipelineInvalidated;

        // Start BOTH pipelines BEFORE switching OS defaults so calling apps never route into dead cables
        await _outbound.StartAsync(cancellationToken).ConfigureAwait(false);
        await _inbound.StartAsync(cancellationToken).ConfigureAwait(false);

        if (_enableSystemRouting)
        {
            _suppressNotificationsUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(700);
            var report = _routing.ApplyRouting(_vbOutputCaptureId, _hiFiInputRenderId, OutputMode);
            if (!report.Succeeded)
            {
                throw new InvalidOperationException(
                    $"System-wide audio routing failed: {string.Join("; ", report.Errors)}");
            }
        }

        RecoveryMessage?.Invoke(this, resolved.Note);
    }

    private void EnsureNotificationMonitor()
    {
        if (_notificationMonitor is not null)
        {
            return;
        }

        _notificationMonitor = new NotificationMonitor(debounceMs: 300);
        _notificationMonitor.TopologyChanged += OnTopologyChanged;
    }

    private void OnTopologyChanged(object? sender, TopologyChangedEventArgs e)
    {
        if (!_isUserActive || !_autoFollowDeviceChanges)
        {
            return;
        }

        if (DateTimeOffset.UtcNow < _suppressNotificationsUntilUtc)
        {
            return;
        }

        // Only recover on topology changes that affect our active endpoints (avoid reacting to unrelated default changes)
        if (e.Reason.StartsWith("DefaultDeviceChanged:", StringComparison.Ordinal))
        {
            return;
        }

        ScheduleRecovery($"Topology:{e.Reason}", skipIfEndpointsUnchanged: true);
    }

    private void OnPipelineInvalidated(object? sender, PipelineInvalidatedEventArgs e)
    {
        if (!_isUserActive)
        {
            return;
        }

        var label = e.HResult == AudioPipeline.AudclntEDeviceInvalidated
            ? $"AUDCLNT_E_DEVICE_INVALIDATED on {e.PipelineName}"
            : $"{e.PipelineName} invalidated (0x{e.HResult:X8})";
        ScheduleRecovery(label, skipIfEndpointsUnchanged: false);
    }

    /// <summary>
    /// Quiesces active WASAPI pipelines cleanly before Windows suspends/hibernates, keeping
    /// recovery_state.json intact so a crash/power-loss during sleep still restores on next launch.
    /// </summary>
    public void HandlePowerSuspend()
    {
        if (!_isUserActive)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_isUserActive)
                {
                    return;
                }

                SetStatus(EngineStatus.Recovering, "System suspending — pausing audio streams...");
                RecoveryMessage?.Invoke(this, "System suspending; quiescing WASAPI streams.");
                await TeardownPipelinesOnlyAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecoveryMessage?.Invoke(this, $"Suspend quiesce warning: {ex.Message}");
            }
            finally
            {
                _lifecycleGate.Release();
            }
        });
    }

    /// <summary>
    /// Re-enumerates and restarts audio pipelines after Windows resumes from sleep/hibernate,
    /// allowing Bluetooth/USB/Realtek drivers time to settle before re-opening streams.
    /// </summary>
    public void HandlePowerResume(TimeSpan? settleDelay = null)
    {
        if (!_isUserActive)
        {
            return;
        }

        var delay = settleDelay ?? TimeSpan.FromMilliseconds(1800);
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }

                if (_isUserActive)
                {
                    _recoveryBackoff.Reset();
                    ScheduleRecovery("PowerResume", skipIfEndpointsUnchanged: false);
                }
            }
            catch (Exception ex)
            {
                RecoveryMessage?.Invoke(this, $"Power resume scheduling warning: {ex.Message}");
            }
        });
    }

    private void ScheduleRecovery(string reason, bool skipIfEndpointsUnchanged)
    {
        if (Interlocked.CompareExchange(ref _recoveryScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_isUserActive)
                    {
                        return;
                    }

                    if (skipIfEndpointsUnchanged && ActiveCaptureEndpoint is not null && ActiveRenderEndpoint is not null)
                    {
                        var currentFormats = DeviceCatalog.EnumerateActiveEndpoints().Select(x => x.Format).ToList();
                        var pCap = DeviceMatcher.MatchPhysicalEndpoint(currentFormats, EndpointFlow.Capture, _preferredCapture);
                        var pRen = DeviceMatcher.MatchPhysicalEndpoint(
                            currentFormats, EndpointFlow.Render, _preferredRender,
                            preferBluetoothStereo: _preferLaptopMicWithBtOutput);
                        if (pCap is not null && pRen is not null)
                        {
                            var res = BluetoothPairing.ResolveSelection(currentFormats, pCap, pRen, _preferLaptopMicWithBtOutput);
                            if (string.Equals(res.Capture.Id, ActiveCaptureEndpoint.Id, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(res.Render.Id, ActiveRenderEndpoint.Id, StringComparison.OrdinalIgnoreCase)
                                && res.Capture.SampleRate == ActiveCaptureEndpoint.SampleRate
                                && res.Render.SampleRate == ActiveRenderEndpoint.SampleRate)
                            {
                                return; // Unrelated topology event; keep streams uninterrupted
                            }
                        }
                    }

                    SetStatus(EngineStatus.Recovering, $"Recovering ({reason})...");
                    RecoveryMessage?.Invoke(this, $"Recovering: {reason}");

                    // Tear down immediately with non-blocking DisposeAsync so HFP/stale handles clear
                    await TeardownPipelinesOnlyAsync().ConfigureAwait(false);

                    while (_isUserActive && _recoveryBackoff.TryGetNextDelay(out var delay))
                    {
                        await Task.Delay(delay).ConfigureAwait(false);
                        if (!_isUserActive)
                        {
                            return;
                        }

                        try
                        {
                            var endpoints = DeviceCatalog.EnumerateActiveEndpoints();
                            await StartPipelinesWithPairingLockedAsync(endpoints, CancellationToken.None).ConfigureAwait(false);
                            _recoveryBackoff.Reset();
                            _micConsumers.UpdateTargets(_vbOutputCaptureId, ActiveCaptureEndpoint?.Id, checkAllBtHfpMics: true);
                            SetStatus(EngineStatus.Active, ActiveStatusSummary());
                            return;
                        }
                        catch (Exception ex)
                        {
                            RecoveryMessage?.Invoke(this, $"Recovery attempt {_recoveryBackoff.AttemptCount}/{_recoveryBackoff.MaxAttempts} failed: {ex.Message}");
                            await TeardownPipelinesOnlyAsync().ConfigureAwait(false);
                        }
                    }

                    if (_isUserActive)
                    {
                        await RestoreDefaultsSafelyOnErrorAsync($"Recovery exhausted ({reason})").ConfigureAwait(false);
                        SetStatus(EngineStatus.Error, "Audio recovery failed after retries — Windows defaults restored. Toggle ON to retry.");
                    }
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _recoveryScheduled, 0);
            }
        });
    }

    private async Task RestoreDefaultsSafelyOnErrorAsync(string context)
    {
        try
        {
            await StopInternalAsync(restoreDefaults: true).ConfigureAwait(false);
            RecoveryMessage?.Invoke(this, $"{context}: Windows default audio devices restored.");
        }
        catch (Exception restoreEx)
        {
            RecoveryMessage?.Invoke(this, $"{context}: RestoreDefaults error: {restoreEx.Message}");
        }
    }

    private async Task StopInternalAsync(bool restoreDefaults)
    {
        lock (_denoiserStateLock)
        {
            _isUserActive = false;
            BumpSyncVersionLocked(isOutbound: true);
            BumpSyncVersionLocked(isOutbound: false);
        }

        RestoreProcessPriority();
        _micConsumers.Stop();

        // Restore Windows defaults FIRST so calling apps leave virtual cables before pipelines stop draining
        if (restoreDefaults && _routing.IsRoutingActive)
        {
            _suppressNotificationsUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(700);
            try
            {
                _ = _routing.RestoreDefaults();
            }
            catch
            {
                // recovery_state.json stays on disk if restore fails
            }
        }

        await TeardownPipelinesOnlyAsync().ConfigureAwait(false);
        ActiveCaptureEndpoint = null;
        ActiveRenderEndpoint = null;
        IsOutboundBluetoothHfpActive = false;
        IsInboundBluetoothHfpActive = false;
        _outboundDowngradedTier = null;
        _inboundDowngradedTier = null;
        _outboundDowngrader.Reset();
        _inboundDowngrader.Reset();
        _vbOutputCaptureId = null;
        _hiFiInputRenderId = null;
    }

    private async Task TeardownPipelinesOnlyAsync()
    {
        AudioPipeline? outbound;
        AudioPipeline? inbound;
        lock (_denoiserStateLock)
        {
            BumpSyncVersionLocked(isOutbound: true);
            BumpSyncVersionLocked(isOutbound: false);
            outbound = _outbound;
            inbound = _inbound;
            _outbound = null;
            _inbound = null;
            _outboundLoadedTier = null;
            _inboundLoadedTier = null;
        }

        if (outbound is not null)
        {
            outbound.Invalidated -= OnPipelineInvalidated;
            await outbound.DisposeAsync().ConfigureAwait(false);
        }

        if (inbound is not null)
        {
            inbound.Invalidated -= OnPipelineInvalidated;
            await inbound.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void ElevateProcessPriority()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            _savedProcessPriority ??= proc.PriorityClass;
            if (proc.PriorityClass != ProcessPriorityClass.AboveNormal)
            {
                proc.PriorityClass = ProcessPriorityClass.AboveNormal;
            }
        }
        catch (Exception ex)
        {
            RecoveryMessage?.Invoke(this, $"Process priority elevation skipped: {ex.Message}");
        }
    }

    private void RestoreProcessPriority()
    {
        if (!_savedProcessPriority.HasValue)
        {
            return;
        }

        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = _savedProcessPriority.Value;
        }
        catch
        {
            // Best-effort restore on exit
        }
        finally
        {
            _savedProcessPriority = null;
        }
    }

    private void SetStatus(EngineStatus status, string message)
    {
        Status = status;
        LastStatusMessage = message;
        StatusChanged?.Invoke(this, status);
    }

    private string ActiveStatusSummary() =>
        $"Active — In: {ActiveCaptureEndpoint?.FriendlyName ?? "?"} ({ActiveCaptureEndpoint?.SampleRate ?? 0} Hz) | "
        + $"Out: {ActiveRenderEndpoint?.FriendlyName ?? "?"} ({ActiveRenderEndpoint?.SampleRate ?? 0} Hz)";
}
