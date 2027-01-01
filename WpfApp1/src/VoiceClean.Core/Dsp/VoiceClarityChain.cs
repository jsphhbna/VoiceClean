namespace VoiceClean.Core.Dsp;

/// <summary>
/// Universal clean-room voice clarity &amp; loudness chain shared identically by ALL mics and Inbound.
/// Branches strictly on physics (actual negotiated sample rate for Nyquist-safe EQ bands and skipping
/// high-frequency tanh exciter at &lt;= 16 kHz) — zero device-name or wired-vs-Bluetooth flags.
///
/// Signal order:
///   [optional 78 Hz HPF] -&gt; Universal Tone EQ (200 Hz +0.6, 320 Hz -1.2, Nyquist-safe presence &amp; air)
///   -&gt; optional wideband tanh harmonic exciter (&gt; 16 kHz only, clean 0-75% range)
///   -&gt; Slow VAD-gated Leveler + Peak Shaver (75% FxSound Max) / Overdrive Maximizer (75-100%)
///   -&gt; 4 ms Look-Ahead Limiter (-0.3 dBFS clean / -0.1 dBFS overdrive).
/// </summary>
public sealed class VoiceClarityChain
{
    public const double DefaultHpfCutoffHz = 78.0;
    public const double WarmthFrequencyHz = 200.0;
    public const double WarmthQ = 0.75;
    public const double MaxWarmthGainDb = 0.6;
    public const double DeMudFrequencyHz = 320.0;
    public const double DeMudQ = 1.1;
    public const double MaxDeMudCutDb = -1.2;
    public const double PresenceQ = 0.85;
    public const double MaxPresenceGainDbWide = 1.8;
    public const double MaxPresenceGainDbNarrow = 0.8;
    public const double AirFrequency48kHz = 8_500.0;
    public const double AirSlope = 0.75;
    public const double MaxAirGainDb48k = 3.0;
    public const float CleanLimiterCeilingDb = -0.3f;
    public const float OverdriveLimiterCeilingDb = -1.0f;

    private readonly BiquadFilter _hpf = new();
    private readonly BiquadFilter _warmthEq = new();
    private readonly BiquadFilter _deMudEq = new();
    private readonly BiquadFilter _presenceEq = new();
    private readonly BiquadFilter _airEq = new();
    private readonly BiquadFilter _exciterHpf = new();
    private readonly BiquadFilter _hpfR = new();
    private readonly BiquadFilter _warmthEqR = new();
    private readonly BiquadFilter _deMudEqR = new();
    private readonly BiquadFilter _presenceEqR = new();
    private readonly BiquadFilter _airEqR = new();
    private readonly BiquadFilter _exciterHpfR = new();
    private readonly AdaptiveGainCompressor _compressor = new();
    private readonly GraphicEqualizer5Band _graphicEq = new();
    private readonly BrickwallLimiter _limiter = new(CleanLimiterCeilingDb, lookaheadMs: 4.0, holdMs: 12.0);

    private int _sampleRate = 48_000;
    private float _lastBoost = -1f;
    private bool _includeInternalHpf = true;
    private bool _isInbound;

    public float LimiterCeiling => _limiter.Ceiling;

    public int LookaheadSamples => _limiter.LookaheadSamples;

    public double LookaheadMs => _limiter.LookaheadMs;

    public bool IsInbound => _isInbound;

    public bool IsGraphicEqBypassed => _graphicEq.IsBypassed;

    public void SetGraphicEqGains(float g0, float g1, float g2, float g3, float g4)
    {
        _graphicEq.SetGains(g0, g1, g2, g3, g4);
        UpdateLimiterCeiling(_lastBoost < 0f ? 0f : _lastBoost);
    }

    public void Configure(
        int sampleRate,
        float boostAmount = 0.50f,
        bool includeInternalHpf = true,
        bool isInbound = false)
    {
        _sampleRate = Math.Max(1000, sampleRate);
        _includeInternalHpf = includeInternalHpf;
        _isInbound = isInbound;
        _hpf.ConfigureHighPass(_sampleRate, DefaultHpfCutoffHz, q: 0.7071067811865476);
        _hpfR.ConfigureHighPass(_sampleRate, DefaultHpfCutoffHz, q: 0.7071067811865476);
        _exciterHpf.ConfigureHighPass(_sampleRate, 2_500.0, q: 0.7071067811865476);
        _exciterHpfR.ConfigureHighPass(_sampleRate, 2_500.0, q: 0.7071067811865476);
        _compressor.Configure(_sampleRate, _isInbound);
        _graphicEq.Configure(_sampleRate);
        _lastBoost = -1f;
        UpdateToneEq(boostAmount);
        UpdateLimiterCeiling(boostAmount);
        _limiter.Configure(_sampleRate);
    }

    public void Reset()
    {
        _hpf.Reset();
        _warmthEq.Reset();
        _deMudEq.Reset();
        _presenceEq.Reset();
        _airEq.Reset();
        _exciterHpf.Reset();
        _hpfR.Reset();
        _warmthEqR.Reset();
        _deMudEqR.Reset();
        _presenceEqR.Reset();
        _airEqR.Reset();
        _exciterHpfR.Reset();
        _compressor.Reset();
        _graphicEq.Reset();
        _limiter.Reset();
    }

    public void ProcessInPlace(Span<float> samples, float boostAmount)
    {
        var amount = Math.Clamp(boostAmount, 0.0f, 1.0f);
        if (MathF.Abs(amount - _lastBoost) > 0.005f)
        {
            UpdateToneEq(amount);
            UpdateLimiterCeiling(amount);
        }

        if (_includeInternalHpf)
        {
            _hpf.ProcessInPlace(samples);
        }

        if (amount > 0.001f)
        {
            // Tone EQ first into overdrive/leveler? Leveler first keeps EQ balance consistent across quiet/loud
            // speakers, while keeping EQ strictly below the final look-ahead limiter protects peaks!
            _compressor.ProcessInPlace(samples, amount);
            _warmthEq.ProcessInPlace(samples);
            _deMudEq.ProcessInPlace(samples);
            _presenceEq.ProcessInPlace(samples);
            _airEq.ProcessInPlace(samples);

            // Subtle wideband harmonic exciter (> 16 kHz only — skipped on narrowband <= 16 kHz to avoid sizzle)
            if (_sampleRate > 16_000)
            {
                var eqScale = MathF.Min(amount / 0.75f, 1.0f);
                var exciterAmount = 0.035f * eqScale;
                for (var i = 0; i < samples.Length; i++)
                {
                    var x = samples[i];
                    var hi = _exciterHpf.ProcessSample(x);
                    samples[i] = x + (exciterAmount * MathF.Tanh(hi * 1.8f));
                }
            }
        }

        // 5-band graphic EQ placed strictly BEFORE BrickwallLimiter so positive boosts stay <= -1.0 dBFS
        if (_isInbound && !_graphicEq.IsBypassed)
        {
            _graphicEq.ProcessInPlace(samples);
        }

        // Safety look-ahead limiter is always active
        _limiter.ProcessInPlace(samples);
    }

    /// <summary>
    /// Processes interleaved stereo L/R audio in-place with independent per-channel filter states
    /// and linked stereo leveler/limiter detectors so L/R imaging stays completely exact.
    /// </summary>
    public void ProcessInterleavedStereoInPlace(Span<float> stereoInterleaved, float boostAmount)
    {
        var frames = stereoInterleaved.Length / 2;
        if (frames <= 0)
        {
            return;
        }

        var stereo = stereoInterleaved[..(frames * 2)];
        var amount = Math.Clamp(boostAmount, 0.0f, 1.0f);
        if (MathF.Abs(amount - _lastBoost) > 0.005f)
        {
            UpdateToneEq(amount);
            UpdateLimiterCeiling(amount);
        }

        if (_includeInternalHpf)
        {
            for (var i = 0; i < frames; i++)
            {
                var li = i * 2;
                stereo[li] = _hpf.ProcessSample(stereo[li]);
                stereo[li + 1] = _hpfR.ProcessSample(stereo[li + 1]);
            }
        }

        if (amount > 0.001f)
        {
            _compressor.ProcessInterleavedStereoInPlace(stereo, amount);

            var runExciter = _sampleRate > 16_000;
            var eqScale = MathF.Min(amount / 0.75f, 1.0f);
            var exciterAmount = 0.035f * eqScale;

            for (var i = 0; i < frames; i++)
            {
                var li = i * 2;
                var l = _airEq.ProcessSample(_presenceEq.ProcessSample(_deMudEq.ProcessSample(_warmthEq.ProcessSample(stereo[li]))));
                var r = _airEqR.ProcessSample(_presenceEqR.ProcessSample(_deMudEqR.ProcessSample(_warmthEqR.ProcessSample(stereo[li + 1]))));

                if (runExciter)
                {
                    var hiL = _exciterHpf.ProcessSample(l);
                    var hiR = _exciterHpfR.ProcessSample(r);
                    l += exciterAmount * MathF.Tanh(hiL * 1.8f);
                    r += exciterAmount * MathF.Tanh(hiR * 1.8f);
                }

                stereo[li] = l;
                stereo[li + 1] = r;
            }
        }

        // 5-band stereo graphic EQ strictly BEFORE BrickwallLimiter (zero crosstalk, <= -1.0 dBFS ceiling)
        if (_isInbound && !_graphicEq.IsBypassed)
        {
            _graphicEq.ProcessInterleavedStereoInPlace(stereo);
        }

        _limiter.ProcessInterleavedStereoInPlace(stereo);
    }

    private void UpdateLimiterCeiling(float boostAmount)
    {
        var enforceSafeMinusOne = boostAmount > 0.75f || (_isInbound && _graphicEq.MaxPositiveGainDb > 0.01f);
        _limiter.SetCeilingDb(enforceSafeMinusOne ? OverdriveLimiterCeilingDb : CleanLimiterCeilingDb);
    }

    private void UpdateToneEq(float boostAmount)
    {
        _lastBoost = Math.Clamp(boostAmount, 0.0f, 1.0f);
        if (_lastBoost <= 0.001f)
        {
            _warmthEq.SetBypass();
            _deMudEq.SetBypass();
            _presenceEq.SetBypass();
            _airEq.SetBypass();
            _warmthEqR.SetBypass();
            _deMudEqR.SetBypass();
            _presenceEqR.SetBypass();
            _airEqR.SetBypass();
            return;
        }

        // Scale tone EQ 0% -> 75% (hold balanced studio voicing during 75% -> 100% Overdrive drive)
        var eqScale = MathF.Min(_lastBoost / 0.75f, 1.0f);

        _warmthEq.ConfigurePeakingEq(_sampleRate, WarmthFrequencyHz, q: WarmthQ, gainDb: eqScale * MaxWarmthGainDb);
        _deMudEq.ConfigurePeakingEq(_sampleRate, DeMudFrequencyHz, q: DeMudQ, gainDb: eqScale * MaxDeMudCutDb);
        _warmthEqR.ConfigurePeakingEq(_sampleRate, WarmthFrequencyHz, q: WarmthQ, gainDb: eqScale * MaxWarmthGainDb);
        _deMudEqR.ConfigurePeakingEq(_sampleRate, DeMudFrequencyHz, q: DeMudQ, gainDb: eqScale * MaxDeMudCutDb);

        // Physics-only Nyquist-safe presence & air bands (zero device-type branching)
        var presenceHz = _sampleRate <= 8_000
            ? 2_200.0
            : _sampleRate <= 16_000
                ? 2_800.0
                : 3_200.0;
        var maxPresenceDb = _sampleRate <= 16_000 ? MaxPresenceGainDbNarrow : MaxPresenceGainDbWide;
        _presenceEq.ConfigurePeakingEq(_sampleRate, presenceHz, q: PresenceQ, gainDb: eqScale * maxPresenceDb);
        _presenceEqR.ConfigurePeakingEq(_sampleRate, presenceHz, q: PresenceQ, gainDb: eqScale * maxPresenceDb);

        if (_sampleRate <= 16_000)
        {
            _airEq.SetBypass();
            _airEqR.SetBypass();
        }
        else
        {
            _airEq.ConfigureHighShelf(_sampleRate, AirFrequency48kHz, gainDb: eqScale * MaxAirGainDb48k, slope: AirSlope);
            _airEqR.ConfigureHighShelf(_sampleRate, AirFrequency48kHz, gainDb: eqScale * MaxAirGainDb48k, slope: AirSlope);
        }
    }
}
