namespace VoiceClean.Core.Dsp;

/// <summary>
/// HFP-only packet-drop concealer for sudden exact-zero runs (|x| &lt; 1e-6f, &gt;= 4 ms)
/// immediately following active speech (RMS &gt; -45 dBFS):
/// - Uses a 4 ms detection delay buffer so even sample #0 of a drop is concealed without missing a beat.
/// - Repeats a short (~8 ms) pre-drop pitch/waveform snippet with gentle decay for up to 12 ms
///   (with 2 ms crossfades on entry and recovery).
/// - Smoothly fades genuine silence past 12 ms to exact 0.0f by 15 ms so pauses stay dead silent.
/// - Zero heap allocations after Configure().
/// </summary>
public sealed class PacketDropConcealer
{
    public const float ZeroEpsilon = 1e-6f;
    public const float ActiveSpeechRmsThreshold = 0.005623413f; // -45 dBFS RMS

    private float[] _detectDelay = [];
    private float[] _history = [];
    private float[] _snippet = [];
    private int _sampleRate = 16_000;
    private int _detectLen = 64;
    private int _holdLen = 192;
    private int _silenceLen = 240;
    private int _fadeLen = 32;
    private int _snippetCap = 128;
    private int _delayIdx;
    private int _histIdx;
    private int _histCount;
    private int _snippetLen;
    private int _snippetReadIdx;
    private int _zeroRunLen;
    private int _concealAge;
    private int _resumeFadeRemaining;
    private float _activeRmsSq;
    private float _rmsCoeff;
    private float _lastOut;
    private float _resumeStartOut;
    private bool _concealing;
    private bool _hasLastNonZeroBurst;

    public int DetectionDelaySamples => _detectLen;

    public void Configure(int sampleRate)
    {
        _sampleRate = Math.Max(1000, sampleRate);
        _detectLen = Math.Max(8, (int)Math.Round(_sampleRate * 0.004));    // 4 ms min zero run / detection window
        _holdLen = Math.Max(_detectLen + 1, (int)Math.Round(_sampleRate * 0.012)); // 12 ms max hold/decay
        _silenceLen = Math.Max(_holdLen + 1, (int)Math.Round(_sampleRate * 0.015)); // 15 ms -> exact zero
        _fadeLen = Math.Max(4, (int)Math.Round(_sampleRate * 0.002));      // 2 ms fades
        _snippetCap = Math.Max(16, (int)Math.Round(_sampleRate * 0.008));  // 8 ms repeat snippet
        _rmsCoeff = MathF.Exp(-1.0f / (0.015f * _sampleRate));             // 15 ms pre-drop RMS tracker

        if (_detectDelay.Length != _detectLen)
        {
            _detectDelay = new float[_detectLen];
        }

        var histCap = Math.Max(64, (int)Math.Round(_sampleRate * 0.020));
        if (_history.Length != histCap)
        {
            _history = new float[histCap];
        }

        if (_snippet.Length != _snippetCap)
        {
            _snippet = new float[_snippetCap];
        }

        Reset();
    }

    public void Reset()
    {
        Array.Clear(_detectDelay);
        Array.Clear(_history);
        Array.Clear(_snippet);
        _delayIdx = 0;
        _histIdx = 0;
        _histCount = 0;
        _snippetLen = 0;
        _snippetReadIdx = 0;
        _zeroRunLen = 0;
        _concealAge = 0;
        _resumeFadeRemaining = 0;
        _activeRmsSq = 0f;
        _lastOut = 0f;
        _resumeStartOut = 0f;
        _concealing = false;
        _hasLastNonZeroBurst = false;
    }

    public void ProcessInPlace(Span<float> samples)
    {
        if (_detectDelay.Length == 0)
        {
            Configure(_sampleRate);
        }

        var activeThreshSq = ActiveSpeechRmsThreshold * ActiveSpeechRmsThreshold;

        for (var i = 0; i < samples.Length; i++)
        {
            var incoming = float.IsFinite(samples[i]) ? samples[i] : 0f;
            var oldest = _detectDelay[_delayIdx];
            _detectDelay[_delayIdx] = incoming;
            _delayIdx++;
            if (_delayIdx >= _detectLen)
            {
                _delayIdx = 0;
            }

            if (MathF.Abs(incoming) < ZeroEpsilon)
            {
                _zeroRunLen++;
                if (_zeroRunLen == _detectLen)
                {
                    if (_hasLastNonZeroBurst && _activeRmsSq > activeThreshSq && _histCount > 0)
                    {
                        SnapshotSnippet();
                        _concealing = true;
                        _concealAge = 0;
                        _resumeFadeRemaining = 0;
                    }
                    else
                    {
                        _concealing = false;
                    }
                }
            }
            else
            {
                _activeRmsSq = (_rmsCoeff * _activeRmsSq) + ((1.0f - _rmsCoeff) * (incoming * incoming));
                _hasLastNonZeroBurst = true;
                _zeroRunLen = 0;

                _history[_histIdx] = incoming;
                _histIdx++;
                if (_histIdx >= _history.Length)
                {
                    _histIdx = 0;
                }

                if (_histCount < _history.Length)
                {
                    _histCount++;
                }
            }

            float output;
            var oldestIsZero = MathF.Abs(oldest) < ZeroEpsilon;
            if (_concealing && oldestIsZero)
            {
                output = NextConcealedSample();
                _concealAge++;
            }
            else
            {
                if (_concealing && !oldestIsZero && _zeroRunLen < _detectLen)
                {
                    // Speech returned after a concealed hole — smoothly fade over 2 ms
                    if (_concealAge > 0 && _concealAge < _silenceLen)
                    {
                        _resumeStartOut = _lastOut;
                        _resumeFadeRemaining = _fadeLen;
                    }

                    _concealing = false;
                }

                if (_resumeFadeRemaining > 0)
                {
                    var progress = (float)(_fadeLen - _resumeFadeRemaining) / _fadeLen;
                    output = (_resumeStartOut * (1.0f - progress)) + (oldest * progress);
                    _resumeFadeRemaining--;
                }
                else
                {
                    output = oldest;
                }
            }

            _lastOut = output;
            samples[i] = output;
        }
    }

    private void SnapshotSnippet()
    {
        var take = Math.Min(_histCount, _snippetCap);
        _snippetLen = take;
        _snippetReadIdx = 0;
        var start = (_histIdx - take + _history.Length) % _history.Length;
        for (var i = 0; i < take; i++)
        {
            _snippet[i] = _history[(start + i) % _history.Length];
        }
    }

    private float NextConcealedSample()
    {
        if (_concealAge >= _silenceLen || _snippetLen <= 0)
        {
            return 0f;
        }

        // Play short waveform snippet backward/forward (ping-pong) to avoid wraparound step clicks
        var period = _snippetLen > 1 ? (_snippetLen * 2) - 2 : 1;
        var pos = _snippetReadIdx % period;
        var idx = pos < _snippetLen ? pos : period - pos;
        var raw = _snippet[idx];
        _snippetReadIdx++;

        // Smooth decay across 0..12 ms (1.0 -> 0.55), then linear fade to exact 0 across 12..15 ms
        float env;
        if (_concealAge < _holdLen)
        {
            var holdFrac = (float)_concealAge / _holdLen;
            env = 1.0f - (0.45f * holdFrac);
        }
        else
        {
            var tailLen = Math.Max(1, _silenceLen - _holdLen);
            var tailFrac = (float)(_concealAge - _holdLen) / tailLen;
            env = 0.55f * Math.Max(0.0f, 1.0f - tailFrac);
        }

        // 2 ms entry crossfade from last pre-drop output into the decaying snippet
        var concealed = raw * env;
        if (_concealAge < _fadeLen)
        {
            var enter = (float)_concealAge / _fadeLen;
            return (_lastOut * (1.0f - enter)) + (concealed * enter);
        }

        return concealed;
    }
}
