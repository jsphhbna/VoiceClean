namespace VoiceClean.Core.State;

public enum AutoProfileAction
{
    None = 0,
    SwitchToCallClean = 1,
    RestoreToSpeakerBoost = 2,
}

/// <summary>
/// Debounced Smart Auto-Profile controller riding on the 300 ms MicConsumerMonitor poll:
/// - Active call enters Call Clean after 5 consecutive active ticks (1.5 s).
/// - All call apps released returns to Speaker Boost after 10 consecutive idle ticks (3.0 s).
/// - Manual override during an active call pauses auto-switching until that call ends.
/// </summary>
public sealed class AutoProfileController
{
    public const int DefaultEnterTicks = 5;  // 5 x 300 ms = 1.5 s
    public const int DefaultExitTicks = 10;  // 10 x 300 ms = 3.0 s

    private readonly int _enterTicks;
    private readonly int _exitTicks;

    private int _activeStreak;
    private int _idleStreak;
    private bool _inAutoCallClean;
    private bool _manualOverrideDuringCall;

    public AutoProfileController(int enterTicks = DefaultEnterTicks, int exitTicks = DefaultExitTicks)
    {
        _enterTicks = Math.Max(1, enterTicks);
        _exitTicks = Math.Max(1, exitTicks);
    }

    public bool IsAutoCallCleanActive => _inAutoCallClean;

    public bool IsManualOverridePaused => _manualOverrideDuringCall;

    public void Reset()
    {
        _activeStreak = 0;
        _idleStreak = 0;
        _inAutoCallClean = false;
        _manualOverrideDuringCall = false;
    }

    /// <summary>
    /// Call whenever the user manually switches Audio Preset or edits Speaker Noise Removal / toggles.
    /// If a call is currently active (or auto-profile had switched), pauses auto-switching until the call ends.
    /// </summary>
    public void NotifyManualOverride(bool callCurrentlyActive)
    {
        if (callCurrentlyActive || _inAutoCallClean || _activeStreak > 0)
        {
            _manualOverrideDuringCall = true;
            _inAutoCallClean = false;
        }
    }

    public AutoProfileAction OnPollTick(bool featureEnabled, bool isSystemActive, bool isInboundMasterOn, bool hasActiveCall)
    {
        if (!featureEnabled || !isSystemActive || !isInboundMasterOn)
        {
            _activeStreak = 0;
            _idleStreak = 0;
            _inAutoCallClean = false;
            _manualOverrideDuringCall = false;
            return AutoProfileAction.None;
        }

        if (hasActiveCall)
        {
            _idleStreak = 0;
            _activeStreak++;

            if (!_inAutoCallClean && !_manualOverrideDuringCall && _activeStreak >= _enterTicks)
            {
                _inAutoCallClean = true;
                return AutoProfileAction.SwitchToCallClean;
            }

            return AutoProfileAction.None;
        }

        _activeStreak = 0;
        _idleStreak++;

        if (_idleStreak >= _exitTicks)
        {
            var wasAuto = _inAutoCallClean;
            _inAutoCallClean = false;
            _manualOverrideDuringCall = false;
            if (wasAuto)
            {
                return AutoProfileAction.RestoreToSpeakerBoost;
            }
        }

        return AutoProfileAction.None;
    }
}
