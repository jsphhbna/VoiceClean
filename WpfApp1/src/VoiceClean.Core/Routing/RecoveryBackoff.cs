namespace VoiceClean.Core.Routing;

/// <summary>
/// Bounded exponential backoff schedule for debounced Bluetooth/device invalidation recovery.
/// </summary>
public sealed class RecoveryBackoff
{
    private readonly int _initialMs;
    private readonly int _maxMs;
    private readonly int _maxAttempts;
    private readonly double _factor;

    public RecoveryBackoff(
        int initialMs = 300,
        int maxMs = 2400,
        int maxAttempts = 5,
        double factor = 2.0)
    {
        _initialMs = Math.Max(50, initialMs);
        _maxMs = Math.Max(_initialMs, maxMs);
        _maxAttempts = Math.Max(1, maxAttempts);
        _factor = Math.Max(1.0, factor);
    }

    public int MaxAttempts => _maxAttempts;

    public int AttemptCount { get; private set; }

    public bool TryGetNextDelay(out TimeSpan delay)
    {
        if (AttemptCount >= _maxAttempts)
        {
            delay = TimeSpan.Zero;
            return false;
        }

        var ms = _initialMs * Math.Pow(_factor, AttemptCount);
        AttemptCount++;
        delay = TimeSpan.FromMilliseconds(Math.Min(_maxMs, ms));
        return true;
    }

    public void Reset() => AttemptCount = 0;
}
