namespace VoiceClean.Core.State;

/// <summary>
/// Smoothed, zero-allocation rolling-window CPU overload detector with a startup/swap warmup
/// grace period (~2 s). Computes rolling median (p50) and p90 pure-compute RTF separately from
/// transient OS preemption spikes or rare transport hiccups:
/// - Lights "High CPU" ONLY when rolling p90 &gt;= 0.75x sustained for &gt;= 1.5 s,
///   OR when underruns climb persistently (&gt;= 6 new underruns inside 1.5 s).
/// - Clears with hysteresis once rolling p90 &lt;= 0.60x and underruns stay 0 for 1.5 s.
/// </summary>
public sealed class OverloadDetector
{
    private const int RingSize = 150; // ~1.5 s @ 10 ms hop, ~2.4 s @ 16 ms hop

    private readonly double _windowSeconds;
    private readonly double _warmupSeconds;
    private readonly double _rtfTrigger;
    private readonly double _rtfClear;
    private readonly long _underrunTrigger;

    private readonly float[] _rtfRing = new float[RingSize];
    private readonly float[] _sortScratch = new float[RingSize];
    private int _ringWrite;
    private int _ringCount;

    private double _warmupRemaining;
    private double _elapsedOverTrigger;
    private double _elapsedClear;
    private double _elapsedUnderrunWindow;
    private long _lastUnderruns;
    private long _underrunsInWindow;

    public OverloadDetector(
        double windowSeconds = 1.5,
        double rtfTrigger = 0.75,
        double rtfClear = 0.60,
        long underrunTrigger = 6,
        double warmupSeconds = 2.0)
    {
        _windowSeconds = Math.Max(0.5, windowSeconds);
        _warmupSeconds = Math.Max(0.0, warmupSeconds);
        _rtfTrigger = rtfTrigger;
        _rtfClear = rtfClear;
        _underrunTrigger = Math.Max(1, underrunTrigger);
        _warmupRemaining = _warmupSeconds;
    }

    public bool IsOverloaded { get; private set; }

    public bool IsInWarmup => _warmupRemaining > 0.0;

    public double LastWindowMedianRtf { get; private set; }

    public double LastWindowP90Rtf { get; private set; }

    public double LastWindowMeanRtf => LastWindowMedianRtf;

    public void Reset(long currentUnderrunTotal = 0)
    {
        Array.Clear(_rtfRing);
        _ringWrite = 0;
        _ringCount = 0;
        _warmupRemaining = _warmupSeconds;
        _elapsedOverTrigger = 0.0;
        _elapsedClear = 0.0;
        _elapsedUnderrunWindow = 0.0;
        _lastUnderruns = currentUnderrunTotal;
        _underrunsInWindow = 0;
        LastWindowMedianRtf = 0.0;
        LastWindowP90Rtf = 0.0;
        IsOverloaded = false;
    }

    public bool RecordHop(double hopDurationSeconds, double processingSeconds, long currentUnderrunTotal)
    {
        if (hopDurationSeconds <= 0.0)
        {
            return IsOverloaded;
        }

        // Track baseline underruns continuously so cold-start spin-ups never spill past warmup
        var newUnderruns = Math.Max(0, currentUnderrunTotal - _lastUnderruns);
        _lastUnderruns = currentUnderrunTotal;

        if (_warmupRemaining > 0.0)
        {
            _warmupRemaining = Math.Max(0.0, _warmupRemaining - hopDurationSeconds);
            return false;
        }

        var hopRtf = (float)Math.Clamp(processingSeconds / hopDurationSeconds, 0.0, 20.0);
        _rtfRing[_ringWrite] = hopRtf;
        _ringWrite++;
        if (_ringWrite >= RingSize)
        {
            _ringWrite = 0;
        }

        if (_ringCount < RingSize)
        {
            _ringCount++;
        }

        _underrunsInWindow += newUnderruns;
        _elapsedUnderrunWindow += hopDurationSeconds;

        // Recompute median & p90 cheaply on the pre-allocated scratch span (zero heap alloc)
        var slice = _sortScratch.AsSpan(0, _ringCount);
        _rtfRing.AsSpan(0, _ringCount).CopyTo(slice);
        slice.Sort();

        var median = slice[_ringCount / 2];
        var p90Idx = Math.Min(_ringCount - 1, (int)(_ringCount * 0.90));
        var p90 = slice[p90Idx];
        LastWindowMedianRtf = median;
        LastWindowP90Rtf = p90;

        var sustainedUrClimbing = false;
        if (_elapsedUnderrunWindow >= _windowSeconds)
        {
            sustainedUrClimbing = _underrunsInWindow >= _underrunTrigger;
            if (!IsOverloaded && sustainedUrClimbing)
            {
                IsOverloaded = true;
                _elapsedClear = 0.0;
            }

            if (IsOverloaded && _underrunsInWindow > 0)
            {
                _elapsedClear = 0.0;
            }

            _elapsedUnderrunWindow = 0.0;
            _underrunsInWindow = 0;
        }

        if (p90 >= _rtfTrigger)
        {
            _elapsedOverTrigger += hopDurationSeconds;
            _elapsedClear = 0.0;
            if (!IsOverloaded && _elapsedOverTrigger >= _windowSeconds)
            {
                IsOverloaded = true;
            }
        }
        else if (p90 <= _rtfClear && _underrunsInWindow == 0 && !sustainedUrClimbing)
        {
            _elapsedOverTrigger = 0.0;
            _elapsedClear += hopDurationSeconds;
            if (IsOverloaded && _elapsedClear >= _windowSeconds)
            {
                IsOverloaded = false;
            }
        }
        else
        {
            _elapsedOverTrigger = 0.0;
        }

        return IsOverloaded;
    }

    /// <summary>
    /// Feeds an idle (zero-inference) frame into the rolling window so median/p90 RTF decay
    /// cleanly to 0.00x and any prior "High CPU" flag clears promptly during sustained silence.
    /// </summary>
    public bool RecordIdle(double hopDurationSeconds, long currentUnderrunTotal = -1)
    {
        if (hopDurationSeconds <= 0.0)
        {
            return IsOverloaded;
        }

        if (currentUnderrunTotal >= 0)
        {
            _lastUnderruns = currentUnderrunTotal;
        }

        if (_warmupRemaining > 0.0)
        {
            _warmupRemaining = Math.Max(0.0, _warmupRemaining - hopDurationSeconds);
            return false;
        }

        _rtfRing[_ringWrite] = 0.0f;
        _ringWrite++;
        if (_ringWrite >= RingSize)
        {
            _ringWrite = 0;
        }

        if (_ringCount < RingSize)
        {
            _ringCount++;
        }

        var slice = _sortScratch.AsSpan(0, _ringCount);
        _rtfRing.AsSpan(0, _ringCount).CopyTo(slice);
        slice.Sort();

        var median = slice[_ringCount / 2];
        var p90Idx = Math.Min(_ringCount - 1, (int)(_ringCount * 0.90));
        var p90 = slice[p90Idx];
        LastWindowMedianRtf = median;
        LastWindowP90Rtf = p90;

        _elapsedUnderrunWindow += hopDurationSeconds;
        if (_elapsedUnderrunWindow >= _windowSeconds)
        {
            _elapsedUnderrunWindow = 0.0;
            _underrunsInWindow = 0;
        }

        if (p90 <= _rtfClear && _underrunsInWindow == 0)
        {
            _elapsedOverTrigger = 0.0;
            _elapsedClear += hopDurationSeconds;
            if (IsOverloaded && _elapsedClear >= _windowSeconds)
            {
                IsOverloaded = false;
            }
        }
        else
        {
            _elapsedOverTrigger = 0.0;
        }

        return IsOverloaded;
    }
}
