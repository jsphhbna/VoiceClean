using VoiceClean.Audio.Com;
using VoiceClean.Audio.Devices;
using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace VoiceClean.Audio.Engine;

public sealed record RoutingOperationReport(
    bool Succeeded,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors);

/// <summary>
/// Manages system-wide default endpoint switching with atomic disk-backed recovery_state.json
/// and DEVICE_STATE_ACTIVE smart restore. Serializes all OS policy writes on an internal gate.
/// </summary>
public sealed class SystemRoutingController
{
    private static readonly AudioRole[] AllRoles =
    [
        AudioRole.Console,
        AudioRole.Multimedia,
        AudioRole.Communications,
    ];

    private static readonly AudioRole[] NonCommsRenderRoles =
    [
        AudioRole.Console,
        AudioRole.Multimedia,
    ];

    private readonly IPolicyConfigService _policyConfig;
    private readonly RecoveryStateStore _recoveryStore;
    private readonly Func<IReadOnlyList<DeviceSnapshot>> _endpointEnumerator;
    private readonly object _sync = new();

    private RecoveryState? _activeSession;

    public SystemRoutingController(
        IPolicyConfigService? policyConfig = null,
        RecoveryStateStore? recoveryStore = null,
        Func<IReadOnlyList<DeviceSnapshot>>? endpointEnumerator = null)
    {
        _policyConfig = policyConfig ?? new PolicyConfigService();
        _recoveryStore = recoveryStore ?? new RecoveryStateStore();
        _endpointEnumerator = endpointEnumerator ?? DeviceCatalog.EnumerateActiveEndpoints;
    }

    public bool IsRoutingActive
    {
        get
        {
            lock (_sync)
            {
                return _activeSession?.IsActive == true;
            }
        }
    }

    public RecoveryStateStore RecoveryStore => _recoveryStore;

    /// <summary>
    /// Checks recovery_state.json on startup for an un-restored dirty session left by a prior
    /// crash, End Task, or power loss, and smart-restores defaults safely.
    /// </summary>
    public RoutingOperationReport? RecoverDirtySessionIfNeeded()
    {
        lock (_sync)
        {
            var saved = _recoveryStore.TryLoad();
            if (saved is null || !saved.IsActive)
            {
                return null;
            }

            var report = ApplySmartRestoreLocked(saved, renderRoles: AllRoles, captureRoles: AllRoles);
            _activeSession = null;
            _recoveryStore.Clear();
            return report;
        }
    }

    /// <summary>
    /// Snapshots original defaults atomically to recovery_state.json BEFORE switching Windows
    /// defaults: all 3 Capture roles -> CABLE Output; Render -> Hi-Fi Cable Input (eCommunications
    /// only in CallsOnly mode, or all 3 roles in ForceAllOutput mode).
    /// </summary>
    public RoutingOperationReport ApplyRouting(
        string vbCableOutputCaptureId,
        string hiFiCableInputRenderId,
        OutputRoutingMode outputMode)
    {
        lock (_sync)
        {
            var endpoints = _endpointEnumerator();
            var formats = endpoints.Select(e => e.Format).ToList();
            var errors = new List<string>();
            var warnings = new List<string>();

            if (_activeSession is null || !_activeSession.IsActive)
            {
                var snapshot = CaptureCurrentDefaults(formats);
                snapshot.IsActive = true;
                snapshot.SessionStartedUtc = DateTimeOffset.UtcNow;
                snapshot.OutputMode = outputMode;

                // CRITICAL: Persist atomically to disk BEFORE mutating Windows defaults!
                _recoveryStore.SaveAtomic(snapshot);
                _activeSession = snapshot;
            }
            else
            {
                _activeSession.OutputMode = outputMode;
                _recoveryStore.SaveAtomic(_activeSession);
            }

            // Capture: assign Virtual Mic to ALL 3 roles so Chrome/Edge/Discord/Zoom all receive cleaned mic
            foreach (var role in AllRoles)
            {
                var hr = _policyConfig.SetDefaultEndpoint(vbCableOutputCaptureId, role);
                if (hr != 0)
                {
                    errors.Add($"SetDefaultEndpoint(Capture/{role} -> CABLE Output) failed: HRESULT 0x{hr:X8}");
                }
            }

            // Render: eCommunications only in CallsOnly; all 3 roles in ForceAllOutput
            var hrComms = _policyConfig.SetDefaultEndpoint(hiFiCableInputRenderId, AudioRole.Communications);
            if (hrComms != 0)
            {
                errors.Add($"SetDefaultEndpoint(Render/Communications -> Hi-Fi Cable Input) failed: HRESULT 0x{hrComms:X8}");
            }

            if (outputMode == OutputRoutingMode.ForceAllOutput)
            {
                foreach (var role in NonCommsRenderRoles)
                {
                    var hr = _policyConfig.SetDefaultEndpoint(hiFiCableInputRenderId, role);
                    if (hr != 0)
                    {
                        errors.Add($"SetDefaultEndpoint(Render/{role} -> Hi-Fi Cable Input) failed: HRESULT 0x{hr:X8}");
                    }
                }
            }

            return new RoutingOperationReport(errors.Count == 0, warnings, errors);
        }
    }

    /// <summary>
    /// Switches live between CallsOnly and ForceAllOutput while active. Returning to CallsOnly
    /// smart-restores eConsole and eMultimedia render immediately so music/YouTube bypass denoising.
    /// </summary>
    public RoutingOperationReport SwitchOutputMode(string hiFiCableInputRenderId, OutputRoutingMode newMode)
    {
        lock (_sync)
        {
            if (_activeSession is null || !_activeSession.IsActive)
            {
                return new RoutingOperationReport(true, [], []);
            }

            var errors = new List<string>();
            var warnings = new List<string>();

            if (newMode == OutputRoutingMode.ForceAllOutput)
            {
                foreach (var role in AllRoles)
                {
                    var hr = _policyConfig.SetDefaultEndpoint(hiFiCableInputRenderId, role);
                    if (hr != 0)
                    {
                        errors.Add($"SetDefaultEndpoint(Render/{role} -> Hi-Fi Cable Input) failed: HRESULT 0x{hr:X8}");
                    }
                }
            }
            else
            {
                var hrComms = _policyConfig.SetDefaultEndpoint(hiFiCableInputRenderId, AudioRole.Communications);
                if (hrComms != 0)
                {
                    errors.Add($"SetDefaultEndpoint(Render/Communications -> Hi-Fi Cable Input) failed: HRESULT 0x{hrComms:X8}");
                }

                var restore = ApplySmartRestoreLocked(_activeSession, renderRoles: NonCommsRenderRoles, captureRoles: []);
                warnings.AddRange(restore.Warnings);
                errors.AddRange(restore.Errors);
            }

            _activeSession.OutputMode = newMode;
            _recoveryStore.SaveAtomic(_activeSession);

            return new RoutingOperationReport(errors.Count == 0, warnings, errors);
        }
    }

    public RoutingOperationReport RestoreDefaults()
    {
        lock (_sync)
        {
            var state = _activeSession ?? _recoveryStore.TryLoad();
            if (state is null)
            {
                _activeSession = null;
                _recoveryStore.Clear();
                return new RoutingOperationReport(true, [], []);
            }

            var report = ApplySmartRestoreLocked(state, renderRoles: AllRoles, captureRoles: AllRoles);
            _activeSession = null;
            _recoveryStore.Clear();
            return report;
        }
    }

    private RecoveryState CaptureCurrentDefaults(IReadOnlyList<EndpointFormatInfo> formats)
    {
        var state = new RecoveryState();
        foreach (var role in AllRoles)
        {
            var renderId = _policyConfig.GetDefaultEndpointId(EndpointFlow.Render, role);
            if (!string.IsNullOrWhiteSpace(renderId))
            {
                var match = formats.FirstOrDefault(e => e.Flow == EndpointFlow.Render && string.Equals(e.Id, renderId, StringComparison.OrdinalIgnoreCase));
                state.OriginalRender[role] = new SavedEndpointSnapshot(
                    renderId,
                    match?.FriendlyName ?? string.Empty,
                    match?.ContainerId);
            }

            var captureId = _policyConfig.GetDefaultEndpointId(EndpointFlow.Capture, role);
            if (!string.IsNullOrWhiteSpace(captureId))
            {
                var match = formats.FirstOrDefault(e => e.Flow == EndpointFlow.Capture && string.Equals(e.Id, captureId, StringComparison.OrdinalIgnoreCase));
                state.OriginalCapture[role] = new SavedEndpointSnapshot(
                    captureId,
                    match?.FriendlyName ?? string.Empty,
                    match?.ContainerId);
            }
        }

        return state;
    }

    private RoutingOperationReport ApplySmartRestoreLocked(
        RecoveryState state,
        IReadOnlyList<AudioRole> renderRoles,
        IReadOnlyList<AudioRole> captureRoles)
    {
        var formats = _endpointEnumerator().Select(e => e.Format).ToList();
        var currentDefaults = new Dictionary<(EndpointFlow Flow, AudioRole Role), string?>();

        foreach (var role in renderRoles)
        {
            currentDefaults[(EndpointFlow.Render, role)] = _policyConfig.GetDefaultEndpointId(EndpointFlow.Render, role);
        }

        foreach (var role in captureRoles)
        {
            currentDefaults[(EndpointFlow.Capture, role)] = _policyConfig.GetDefaultEndpointId(EndpointFlow.Capture, role);
        }

        var plan = SmartRestorePlanner.BuildPlan(state, formats, currentDefaults, renderRoles, captureRoles);
        var errors = new List<string>();

        foreach (var action in plan.Actions)
        {
            // Skip redundant SetDefaultEndpoint calls when Windows already holds the chosen device
            if (currentDefaults.TryGetValue((action.Flow, action.Role), out var existingId)
                && string.Equals(existingId, action.TargetDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hr = _policyConfig.SetDefaultEndpoint(action.TargetDeviceId, action.Role);
            if (hr != 0)
            {
                errors.Add($"Restore({action.Flow}/{action.Role} -> '{action.TargetFriendlyName}') failed: HRESULT 0x{hr:X8}");
            }
        }

        return new RoutingOperationReport(errors.Count == 0, plan.Warnings, errors);
    }
}
