namespace VoiceClean.Core.Dsp;

/// <summary>
/// True look-ahead limiter (FxSound Dynamic Boost style) with zero heap allocations per sample:
/// - Delays audio by a short look-ahead window (~4 ms; 192 samples at 48 kHz).
/// - Tracks the sliding-window minimum required gain via a monotonic deque (O(1) amortized).
/// - Smoothly ramps gain reduction across the entire look-ahead window, holds for 12 ms to
///   prevent 120-160 Hz bass modulation/fuzz, then releases smoothly over 140 ms.
/// - Enforces a strict -1.5 dBFS ceiling for WASAPI/Discord/Opus inter-sample peak safety.
/// - Supports linked stereo L/R processing so stereo imaging stays exact.
/// </summary>
public sealed class BrickwallLimiter
{
    private const double DefaultLookaheadMs = 4.0;
    private const double DefaultHoldMs = 12.0;
    private const double DefaultReleaseMs = 140.0;

    private float[] _delayLeft = [];
    private float[] _delayRight = [];
    private int _delayIndex;

    // Monotonic deque holding upcoming minimum required gains inside [n - L, n]
    private float[] _dequeValues = [];
    private long[] _dequeIndices = [];
    private int _dequeHead;
    private int _dequeTail;
    private long _sampleIndex;

    // Running-sum buffer for exact L-sample boxcar attack ramp
    private float[] _rampBuffer = [];
    private int _rampIndex;
    private double _rampSum;

    private int _lookaheadSamples = 192;
    private int _holdSamples = 576;
    private int _holdRemaining;
    private float _releaseCoeff;
    private float _envelopeGain = 1.0f;

    public BrickwallLimiter(float ceilingDb = -1.5f, double lookaheadMs = DefaultLookaheadMs, double holdMs = DefaultHoldMs)
    {
        Ceiling = DbToLinear(ceilingDb);
        LookaheadMs = Math.Clamp(lookaheadMs, 1.0, 10.0);
        HoldMs = Math.Clamp(holdMs, 0.0, 50.0);
        Configure(48_000);
    }

    public float Ceiling { get; private set; }

    public void SetCeilingDb(float ceilingDb) => Ceiling = DbToLinear(ceilingDb);

    private static float DbToLinear(float ceilingDb) =>
        MathF.Pow(10.0f, Math.Clamp(ceilingDb, -6.0f, -0.1f) / 20.0f);

    public double LookaheadMs { get; }

    public double HoldMs { get; }

    public int LookaheadSamples => _lookaheadSamples;

    public int HoldSamples => _holdSamples;

    public void Configure(int sampleRate)
    {
        var safeRate = Math.Max(1000, sampleRate);
        _lookaheadSamples = Math.Max(1, (int)Math.Round(safeRate * (LookaheadMs / 1000.0)));
        _holdSamples = Math.Max(0, (int)Math.Round(safeRate * (HoldMs / 1000.0)));
        _releaseCoeff = MathF.Exp(-1.0f / ((float)(DefaultReleaseMs / 1000.0) * safeRate));

        var cap = _lookaheadSamples + 2;
        if (_delayLeft.Length != _lookaheadSamples)
        {
            _delayLeft = new float[_lookaheadSamples];
            _delayRight = new float[_lookaheadSamples];
            _rampBuffer = new float[_lookaheadSamples];
            _dequeValues = new float[cap];
            _dequeIndices = new long[cap];
        }

        Reset();
    }

    public void Reset()
    {
        Array.Clear(_delayLeft);
        Array.Clear(_delayRight);
        _delayIndex = 0;

        _dequeHead = 0;
        _dequeTail = 0;
        _sampleIndex = 0;

        Array.Fill(_rampBuffer, 1.0f);
        _rampIndex = 0;
        _rampSum = _lookaheadSamples;
        _holdRemaining = 0;
        _envelopeGain = 1.0f;
    }

    public void ProcessInPlace(Span<float> samples)
    {
        var ceiling = Ceiling;
        for (var i = 0; i < samples.Length; i++)
        {
            var x = float.IsFinite(samples[i]) ? samples[i] : 0f;
            var gain = ComputeLookaheadGain(MathF.Abs(x), ceiling);

            var delayed = _delayLeft[_delayIndex];
            _delayLeft[_delayIndex] = x;
            _delayIndex++;
            if (_delayIndex >= _lookaheadSamples)
            {
                _delayIndex = 0;
            }

            samples[i] = Math.Clamp(delayed * gain, -ceiling, ceiling);
        }
    }

    /// <summary>
    /// Processes interleaved stereo L/R audio in-place using a linked max(|L|, |R|) detector.
    /// </summary>
    public void ProcessInterleavedStereoInPlace(Span<float> stereoInterleaved)
    {
        var ceiling = Ceiling;
        var frames = stereoInterleaved.Length / 2;
        for (var i = 0; i < frames; i++)
        {
            var li = i * 2;
            var l = float.IsFinite(stereoInterleaved[li]) ? stereoInterleaved[li] : 0f;
            var r = float.IsFinite(stereoInterleaved[li + 1]) ? stereoInterleaved[li + 1] : 0f;
            var gain = ComputeLookaheadGain(MathF.Max(MathF.Abs(l), MathF.Abs(r)), ceiling);

            var dl = _delayLeft[_delayIndex];
            var dr = _delayRight[_delayIndex];
            _delayLeft[_delayIndex] = l;
            _delayRight[_delayIndex] = r;
            _delayIndex++;
            if (_delayIndex >= _lookaheadSamples)
            {
                _delayIndex = 0;
            }

            stereoInterleaved[li] = Math.Clamp(dl * gain, -ceiling, ceiling);
            stereoInterleaved[li + 1] = Math.Clamp(dr * gain, -ceiling, ceiling);
        }
    }

    private float ComputeLookaheadGain(float incomingPeak, float ceiling)
    {
        var rawGain = incomingPeak > ceiling ? ceiling / incomingPeak : 1.0f;
        var idx = _sampleIndex++;
        var cap = _dequeValues.Length;

        while (_dequeTail != _dequeHead)
        {
            var backIdx = (_dequeTail - 1 + cap) % cap;
            if (_dequeValues[backIdx] >= rawGain)
            {
                _dequeTail = backIdx;
            }
            else
            {
                break;
            }
        }

        _dequeValues[_dequeTail] = rawGain;
        _dequeIndices[_dequeTail] = idx;
        _dequeTail = (_dequeTail + 1) % cap;

        var expireBefore = idx - _lookaheadSamples;
        while (_dequeHead != _dequeTail && _dequeIndices[_dequeHead] < expireBefore)
        {
            _dequeHead = (_dequeHead + 1) % cap;
        }

        var windowMinGain = _dequeValues[_dequeHead];

        // Attack immediately on deeper dips and reset 12 ms hold timer to prevent bass modulation
        if (windowMinGain < _envelopeGain)
        {
            _envelopeGain = windowMinGain;
            _holdRemaining = _holdSamples;
        }
        else if (_holdRemaining > 0)
        {
            _holdRemaining--;
        }
        else
        {
            _envelopeGain = (_releaseCoeff * _envelopeGain) + ((1.0f - _releaseCoeff) * windowMinGain);
        }

        // Exact L-sample moving-average attack ramp over the look-ahead window
        _rampSum -= _rampBuffer[_rampIndex];
        _rampBuffer[_rampIndex] = _envelopeGain;
        _rampSum += _envelopeGain;
        _rampIndex++;
        if (_rampIndex >= _lookaheadSamples)
        {
            _rampIndex = 0;
        }

        return MathF.Min((float)(_rampSum / _lookaheadSamples), 1.0f);
    }
}
