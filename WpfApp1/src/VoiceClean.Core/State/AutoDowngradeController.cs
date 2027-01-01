using VoiceClean.Core.Routing;

namespace VoiceClean.Core.State;

/// <summary>
/// Non-destructive overload auto-downgrade controller with hysteresis:
/// - Ignores short (~1 s) CPU spikes or transient hitches.
/// - Triggers ONLY after sustained p90 RTF &gt; 0.85x or persistent underruns (&gt;= 3 UR/s)
///   for &gt;= 4.5 s continuously.
/// - Steps runtime tier down one notch (High -&gt; Balanced -&gt; LowCpu) without mutating saved preferences,
///   then waits a cooldown period before evaluating another step down.
/// </summary>
public sealed class AutoDowngradeController
{
    private readonly double _sustainedSeconds;
    private readonly double _rtfP90Trigger;
    private readonly double _rtfClear;
    private readonly double _underrunsPerSecTrigger;
    private readonly double _cooldownSeconds;

    private double _overloadElapsed;
    private double _cooldownRemaining;
    private long _lastUnderruns;
    private bool _hasBaseline;

    public AutoDowngradeController(
        double sustainedSeconds = 4.5,
        double rtfP90Trigger = 0.85,
        double rtfClear = 0.70,
        double underrunsPerSecTrigger = 3.0,
        double cooldownSeconds = 5.0)
    {
        _sustainedSeconds = Math.Max(1.0, sustainedSeconds);
        _rtfP90Trigger = rtfP90Trigger;
        _rtfClear = rtfClear;
        _underrunsPerSecTrigger = Math.Max(0.5, underrunsPerSecTrigger);
        _cooldownSeconds = Math.Max(1.0, cooldownSeconds);
    }

    public double OverloadElapsedSeconds => _overloadElapsed;

    public double CooldownRemainingSeconds => _cooldownRemaining;

    public void Reset(long currentUnderruns = 0)
    {
        _overloadElapsed = 0.0;
        _cooldownRemaining = 0.0;
        _lastUnderruns = Math.Max(0, currentUnderruns);
        _hasBaseline = true;
    }

    public static PerformanceTier? StepDown(PerformanceTier current) => current switch
    {
        PerformanceTier.High => PerformanceTier.Balanced,
        PerformanceTier.Balanced => PerformanceTier.LowCpu,
        _ => null,
    };

    public bool Evaluate(
        double dtSeconds,
        double rtfP90,
        long totalUnderruns,
        bool isActiveAndDenoising,
        PerformanceTier currentEffectiveTier,
        out PerformanceTier? suggestedTier)
    {
        suggestedTier = null;
        if (dtSeconds <= 0.0)
        {
            return false;
        }

        if (!_hasBaseline || totalUnderruns < _lastUnderruns)
        {
            _lastUnderruns = Math.Max(0, totalUnderruns);
            _hasBaseline = true;
        }

        var newUnderruns = Math.Max(0L, totalUnderruns - _lastUnderruns);
        _lastUnderruns = Math.Max(0, totalUnderruns);

        if (!isActiveAndDenoising)
        {
            _overloadElapsed = 0.0;
            return false;
        }

        if (_cooldownRemaining > 0.0)
        {
            _cooldownRemaining = Math.Max(0.0, _cooldownRemaining - dtSeconds);
            _overloadElapsed = 0.0;
            return false;
        }

        var urPerSec = newUnderruns / dtSeconds;
        var isOverloadedNow = rtfP90 > _rtfP90Trigger || urPerSec >= _underrunsPerSecTrigger;

        if (isOverloadedNow)
        {
            _overloadElapsed += dtSeconds;
            if (_overloadElapsed >= _sustainedSeconds)
            {
                _overloadElapsed = 0.0;
                var next = StepDown(currentEffectiveTier);
                if (next.HasValue)
                {
                    _cooldownRemaining = _cooldownSeconds;
                    suggestedTier = next.Value;
                    return true;
                }
            }
        }
        else if (rtfP90 <= _rtfClear && newUnderruns == 0)
        {
            _overloadElapsed = 0.0;
        }

        return false;
    }
}
