namespace VoiceClean.Core.Dsp;

/// <summary>
/// Universal clean-room FxSound / WebRTC-AGC2-inspired steady loudness engine across ALL mics and Inbound.
/// Branches strictly on physics (negotiated sample rate for noise-floor guard) and stream role (mic vs Inbound) —
/// zero device-name, vendor, or wired-vs-Bluetooth carve-outs.
///
/// Progressive VoiceBoost range (0.0 -> 1.0):
/// - 0%:      Pure unity (0 dB boost, no peak shaver, no overdrive).
/// - 50%:     Clean natural call volume (~-14.0 dBFS mics / -14.5 dBFS Inbound).
/// - 75%:     "FxSound Max" clean loud (~-9.8 dBFS mics / -10.2 dBFS Inbound, gentle soft-knee peak shaver
///            linear below -6 dBFS into -0.3 dBFS ceiling).
/// - 75-100%: "Full-Send Overdrive" (+0 -> +12 dB mics / +0 -> +8 dB Inbound post-leveler gated preamp drive
///            into a branchless soft-to-firm maximizer clamped safely at -0.1 dBFS).
/// </summary>
public sealed class AdaptiveGainCompressor
{
    public const float LevelerMaxUpDbPerSec = 6.0f;           // Responsive yet rock-steady upward slew
    public const float LevelerMaxDownDbPerSec = 10.0f;        // Smooth downward slew (zero syllable pumping)
    public const float LevelerDeadbandDb = 0.5f;              // Ignores sub-0.5 dB syllable ripple -> ~0.00 dB wobble
    public const float PauseDecayDbPerSec = 6.0f;             // Smooth release toward unity during long silence
    public const float ExpanderKneeDb = 6.0f;                 // Smooth transition across expander threshold
    public const float ExpanderRatio = 1.8f;                  // Gentle downward slope
    public const float MaxExpanderReductionDb = 6.0f;         // Whisper-gentle max floor tuck (-6 dB)

    public const float CleanPeakShaverStartLinear = 0.5011872f; // -6.0 dBFS (100% linear below this point)
    public const float CleanCeilingLinear = 0.9660509f;         // -0.3 dBFS (FxSound Max ceiling)
    public const float OverdriveCeilingLinear = 0.8912509f;     // -1.0 dBFS (Opus/WebRTC inter-sample safe Overdrive ceiling)

    private int _sampleRate = 48_000;
    private bool _isInbound;
    private float _noiseFloorSq;
    private float _speechActiveSq;
    private float _expanderThresholdDb;

    private float _slowSpeechRmsCoeff;
    private float _gateAttackCoeff;
    private float _gateReleaseCoeff;
    private float _expanderAttackCoeff;
    private float _expanderReleaseCoeff;
    private float _overdriveGateOpenCoeff;
    private float _overdriveGateCloseCoeff;

    private float _slowSpeechRmsSq;
    private float _gateRmsSq;
    private float _levelerGainDb;
    private int _vadHangSamples;
    private int _vadHangRemaining;
    private bool _levelerInitialized;
    private float _upStepDbPerSample;
    private float _downStepDbPerSample;
    private float _pauseDecayDbPerSample;

    private float _currentGain = 1.0f;
    private float _currentExpanderGain = 1.0f;
    private float _overdriveGate;

    public float LastAppliedGain => _currentGain * _currentExpanderGain;

    public float LastLevelerGainDb => _levelerGainDb;

    public bool IsInbound => _isInbound;

    public int SampleRate => _sampleRate;

    public void Configure(int sampleRate, bool isInbound = false)
    {
        _sampleRate = Math.Max(1000, sampleRate);
        _isInbound = isInbound;

        // Physics-only noise floor guard: narrower-band <= 16 kHz mics sit slightly lower than wideband 48 kHz
        var noiseFloorLinear = _sampleRate <= 16_000 ? 0.0025119f : 0.0039811f;  // -52 dBFS / -48 dBFS
        var speechActiveLinear = _sampleRate <= 16_000 ? 0.0039811f : 0.0079433f; // -48 dBFS / -42 dBFS
        _noiseFloorSq = noiseFloorLinear * noiseFloorLinear;
        _speechActiveSq = speechActiveLinear * speechActiveLinear;
        _expanderThresholdDb = _sampleRate <= 16_000 ? -58.0f : -52.0f;

        _slowSpeechRmsCoeff = MathF.Exp(-1.0f / (0.800f * _sampleRate));   // 800 ms active-speech RMS
        _gateAttackCoeff = MathF.Exp(-1.0f / (0.005f * _sampleRate));      // 5 ms instant onset unlock
        _gateReleaseCoeff = MathF.Exp(-1.0f / (0.040f * _sampleRate));     // 40 ms release
        _expanderAttackCoeff = MathF.Exp(-1.0f / (0.005f * _sampleRate));  // 5 ms open
        _expanderReleaseCoeff = MathF.Exp(-1.0f / (0.120f * _sampleRate)); // 120 ms gentle close
        _overdriveGateOpenCoeff = MathF.Exp(-1.0f / (0.005f * _sampleRate));  // 5 ms engage on speech
        _overdriveGateCloseCoeff = MathF.Exp(-1.0f / (0.080f * _sampleRate)); // 80 ms drop on genuine pause
        _vadHangSamples = Math.Max(1, (int)Math.Round(0.250 * _sampleRate));  // 250 ms inter-syllable hold
        _upStepDbPerSample = LevelerMaxUpDbPerSec / _sampleRate;
        _downStepDbPerSample = LevelerMaxDownDbPerSec / _sampleRate;
        _pauseDecayDbPerSample = PauseDecayDbPerSec / _sampleRate;
    }

    public void Reset()
    {
        _slowSpeechRmsSq = 0f;
        _gateRmsSq = 0f;
        _levelerGainDb = 0f;
        _vadHangRemaining = 0;
        _levelerInitialized = false;
        _currentGain = 1.0f;
        _currentExpanderGain = 1.0f;
        _overdriveGate = 0f;
    }

    /// <summary>
    /// Computes progressive boost curve parameters for <paramref name="amount"/> in [0, 1].
    /// </summary>
    public static void ComputeBoostCurve(
        float amount,
        bool isInbound,
        out float targetRmsDb,
        out float maxLevelerDb,
        out float initialGainDb,
        out float overdriveDriveDb,
        out float overdriveBlend,
        out float maxExpanderCutDb,
        out float limiterCeilingDb)
    {
        var a = Math.Clamp(amount, 0.0f, 1.0f);
        if (a <= 0.001f)
        {
            targetRmsDb = -22.0f;
            maxLevelerDb = 0.0f;
            initialGainDb = 0.0f;
            overdriveDriveDb = 0.0f;
            overdriveBlend = 0.0f;
            maxExpanderCutDb = 0.0f;
            limiterCeilingDb = -0.3f;
            return;
        }

        if (a <= 0.50f)
        {
            var p = a / 0.50f;
            targetRmsDb = isInbound ? -22.0f + (p * 7.5f) : -22.0f + (p * 8.0f); // -> -14.5 / -14.0 dBFS
            maxLevelerDb = isInbound ? p * 8.0f : p * 12.0f;                     // -> +8 / +12 dB
            initialGainDb = isInbound ? p * 2.5f : p * 4.0f;                     // -> +2.5 / +4 dB
            overdriveDriveDb = 0.0f;
            overdriveBlend = 0.0f;
            maxExpanderCutDb = MaxExpanderReductionDb * MathF.Min(a / 0.75f, 1.0f);
            limiterCeilingDb = -0.3f;
            return;
        }

        if (a <= 0.75f)
        {
            var q = (a - 0.50f) / 0.25f;
            targetRmsDb = isInbound ? -14.5f + (q * 4.3f) : -14.0f + (q * 4.2f); // -> -10.2 / -9.8 dBFS (FxSound Max)
            maxLevelerDb = isInbound ? 8.0f + (q * 8.0f) : 12.0f + (q * 12.0f);  // -> +16 / +24 dB
            initialGainDb = isInbound ? 2.5f + (q * 1.5f) : 4.0f + (q * 2.0f);   // -> +4 / +6 dB (zero startup slam)
            overdriveDriveDb = 0.0f;
            overdriveBlend = 0.0f;
            maxExpanderCutDb = MaxExpanderReductionDb * (a / 0.75f);
            limiterCeilingDb = -0.3f;
            return;
        }

        // 75% -> 100%: Full-Send Overdrive (+0 -> +12 dB mics / +0 -> +8 dB Inbound post-leveler gated drive)
        var r = (a - 0.75f) / 0.25f;
        targetRmsDb = isInbound ? -10.2f : -9.8f;
        maxLevelerDb = isInbound ? 16.0f : 24.0f;
        initialGainDb = isInbound ? 4.0f : 6.0f;
        overdriveDriveDb = isInbound ? r * 8.0f : r * 12.0f;
        overdriveBlend = r;
        maxExpanderCutDb = MaxExpanderReductionDb;
        limiterCeilingDb = -1.0f;
    }

    public void ProcessInPlace(Span<float> samples, float boostAmount)
    {
        var amount = Math.Clamp(boostAmount, 0.0f, 1.0f);
        if (amount <= 0.001f)
        {
            return;
        }

        ComputeBoostCurve(
            amount,
            _isInbound,
            out var targetRmsDb,
            out var maxLevelerDb,
            out var initialGainDb,
            out var overdriveDriveDb,
            out var overdriveBlend,
            out var maxExpanderCutDb,
            out _);

        var applyPeakShaver = amount > 0.50f;
        var shaverBlend = amount <= 0.75f ? (amount - 0.50f) / 0.25f : 1.0f;

        for (var i = 0; i < samples.Length; i++)
        {
            var x = samples[i];
            if (!float.IsFinite(x))
            {
                samples[i] = 0f;
                continue;
            }

            var gain = ComputeSampleGain(x * x, targetRmsDb, maxLevelerDb, initialGainDb, maxExpanderCutDb, out var inSpeech);
            var y = x * gain;

            if (overdriveBlend > 0.001f)
            {
                // Gate overdrive drive to active speech so silence pauses never amplify noise floor hiss
                var gateTarget = inSpeech ? 1.0f : 0.0f;
                var gateSmooth = gateTarget > _overdriveGate ? _overdriveGateOpenCoeff : _overdriveGateCloseCoeff;
                _overdriveGate = (gateSmooth * _overdriveGate) + ((1.0f - gateSmooth) * gateTarget);

                var driveLinear = MathF.Pow(10.0f, (overdriveDriveDb * _overdriveGate) / 20.0f);
                var driven = y * driveLinear;

                // Smooth soft-to-firm maximizer clamped strictly inside [-0.1 dBFS, +0.1 dBFS]
                var soft = OverdriveCeilingLinear * MathF.Tanh(driven / OverdriveCeilingLinear);
                y = (y * (1.0f - _overdriveGate)) + (soft * _overdriveGate);
                y = Math.Clamp(y, -OverdriveCeilingLinear, OverdriveCeilingLinear);
            }
            else if (applyPeakShaver)
            {
                var shaped = ApplyCleanPeakShaver(y);
                y = (y * (1.0f - shaverBlend)) + (shaped * shaverBlend);
            }

            samples[i] = float.IsFinite(y) ? y : 0f;
        }
    }

    /// <summary>
    /// Processes interleaved stereo L/R audio in-place using a linked max(L^2, R^2) detector
    /// so stereo imaging stays exact.
    /// </summary>
    public void ProcessInterleavedStereoInPlace(Span<float> stereoInterleaved, float boostAmount)
    {
        var amount = Math.Clamp(boostAmount, 0.0f, 1.0f);
        if (amount <= 0.001f)
        {
            return;
        }

        ComputeBoostCurve(
            amount,
            _isInbound,
            out var targetRmsDb,
            out var maxLevelerDb,
            out var initialGainDb,
            out var overdriveDriveDb,
            out var overdriveBlend,
            out var maxExpanderCutDb,
            out _);

        var applyPeakShaver = amount > 0.50f;
        var shaverBlend = amount <= 0.75f ? (amount - 0.50f) / 0.25f : 1.0f;

        var frames = stereoInterleaved.Length / 2;
        for (var i = 0; i < frames; i++)
        {
            var li = i * 2;
            var l = float.IsFinite(stereoInterleaved[li]) ? stereoInterleaved[li] : 0f;
            var r = float.IsFinite(stereoInterleaved[li + 1]) ? stereoInterleaved[li + 1] : 0f;
            var linkedSq = MathF.Max(l * l, r * r);
            var gain = ComputeSampleGain(linkedSq, targetRmsDb, maxLevelerDb, initialGainDb, maxExpanderCutDb, out var inSpeech);

            var yl = l * gain;
            var yr = r * gain;

            if (overdriveBlend > 0.001f)
            {
                var gateTarget = inSpeech ? 1.0f : 0.0f;
                var gateSmooth = gateTarget > _overdriveGate ? _overdriveGateOpenCoeff : _overdriveGateCloseCoeff;
                _overdriveGate = (gateSmooth * _overdriveGate) + ((1.0f - gateSmooth) * gateTarget);

                var driveLinear = MathF.Pow(10.0f, (overdriveDriveDb * _overdriveGate) / 20.0f);
                var peak = MathF.Max(MathF.Abs(yl), MathF.Abs(yr)) * driveLinear;
                if (peak > 1e-7f)
                {
                    var limitedPeak = OverdriveCeilingLinear * MathF.Tanh(peak / OverdriveCeilingLinear);
                    var scale = driveLinear * (limitedPeak / peak);
                    var effScale = (1.0f * (1.0f - _overdriveGate)) + (scale * _overdriveGate);
                    yl *= effScale;
                    yr *= effScale;
                }

                var maxAbs = MathF.Max(MathF.Abs(yl), MathF.Abs(yr));
                if (maxAbs > OverdriveCeilingLinear)
                {
                    var clampScale = OverdriveCeilingLinear / maxAbs;
                    yl *= clampScale;
                    yr *= clampScale;
                }
            }
            else if (applyPeakShaver)
            {
                var peak = MathF.Max(MathF.Abs(yl), MathF.Abs(yr));
                if (peak > CleanPeakShaverStartLinear)
                {
                    var shapedPeak = ApplyCleanPeakShaver(peak);
                    var scale = shapedPeak / peak;
                    var effScale = (1.0f * (1.0f - shaverBlend)) + (scale * shaverBlend);
                    yl *= effScale;
                    yr *= effScale;
                }
            }

            stereoInterleaved[li] = float.IsFinite(yl) ? yl : 0f;
            stereoInterleaved[li + 1] = float.IsFinite(yr) ? yr : 0f;
        }
    }

    /// <summary>
    /// Gentle FxSound-style peak shaver: 100% linear below -6.0 dBFS (zero distortion on clean -12 dBFS sine),
    /// C1-smoothly curving peaks above -6.0 dBFS up to -0.3 dBFS ceiling.
    /// </summary>
    public static float ApplyCleanPeakShaver(float x)
    {
        var ax = MathF.Abs(x);
        if (ax <= CleanPeakShaverStartLinear)
        {
            return x;
        }

        const float headroom = CleanCeilingLinear - CleanPeakShaverStartLinear;
        var excess = (ax - CleanPeakShaverStartLinear) / headroom;
        var shaped = CleanPeakShaverStartLinear + (headroom * MathF.Tanh(excess));
        return MathF.CopySign(MathF.Min(shaped, CleanCeilingLinear), x);
    }

    private float ComputeSampleGain(
        float power,
        float targetRmsDb,
        float maxLevelerDb,
        float initialGainDb,
        float maxExpanderCutDb,
        out bool inActiveSpeech)
    {
        var gateCoeff = power > _gateRmsSq ? _gateAttackCoeff : _gateReleaseCoeff;
        _gateRmsSq = (gateCoeff * _gateRmsSq) + ((1.0f - gateCoeff) * power);

        var isAboveNoiseFloor = _gateRmsSq > _noiseFloorSq;
        var isSpeechDetected = _gateRmsSq > _speechActiveSq;

        if (isSpeechDetected)
        {
            _vadHangRemaining = _vadHangSamples;
            if (!_levelerInitialized)
            {
                _levelerInitialized = true;
                _levelerGainDb = Math.Clamp(initialGainDb, 0.0f, maxLevelerDb);
                _slowSpeechRmsSq = _gateRmsSq;
            }
        }
        else if (_vadHangRemaining > 0)
        {
            _vadHangRemaining--;
        }

        inActiveSpeech = _levelerInitialized && _vadHangRemaining > 0;

        if (isSpeechDetected || (_vadHangRemaining > 0 && isAboveNoiseFloor))
        {
            _slowSpeechRmsSq = (_slowSpeechRmsCoeff * _slowSpeechRmsSq) + ((1.0f - _slowSpeechRmsCoeff) * power);
        }

        if (inActiveSpeech && _slowSpeechRmsSq > _noiseFloorSq)
        {
            var speechRmsDb = 10.0f * MathF.Log10(MathF.Max(_slowSpeechRmsSq, 1e-12f));
            var desiredBoostDb = Math.Clamp(targetRmsDb - speechRmsDb, 0.0f, maxLevelerDb);

            if (desiredBoostDb > _levelerGainDb + LevelerDeadbandDb)
            {
                _levelerGainDb = MathF.Min(desiredBoostDb, _levelerGainDb + _upStepDbPerSample);
            }
            else if (desiredBoostDb < _levelerGainDb - LevelerDeadbandDb)
            {
                _levelerGainDb = MathF.Max(desiredBoostDb, _levelerGainDb - _downStepDbPerSample);
            }
        }
        else if (_vadHangRemaining == 0)
        {
            _levelerGainDb = MathF.Max(0.0f, _levelerGainDb - _pauseDecayDbPerSample);
            if (_levelerGainDb <= 0.001f && !isAboveNoiseFloor)
            {
                _levelerInitialized = false;
            }
        }

        _currentGain = MathF.Pow(10.0f, _levelerGainDb / 20.0f);

        // Whisper-gentle downward expander keeps dead pauses quiet regardless of device type
        var gateRms = MathF.Sqrt(MathF.Max(_gateRmsSq, 1e-12f));
        var gateDb = 20.0f * MathF.Log10(gateRms);
        const float expHalfKnee = ExpanderKneeDb * 0.5f;
        var expanderGainDb = 0.0f;
        if (maxExpanderCutDb > 0.01f && gateDb < _expanderThresholdDb + expHalfKnee)
        {
            var expSlope = 1.0f - (1.0f / ExpanderRatio);
            if (gateDb <= _expanderThresholdDb - expHalfKnee)
            {
                expanderGainDb = -expSlope * (_expanderThresholdDb - gateDb);
            }
            else
            {
                var delta = (_expanderThresholdDb + expHalfKnee) - gateDb;
                expanderGainDb = -expSlope * ((delta * delta) / (2.0f * ExpanderKneeDb));
            }

            expanderGainDb = Math.Clamp(expanderGainDb, -maxExpanderCutDb, 0.0f);
        }

        var targetExpanderGain = MathF.Pow(10.0f, expanderGainDb / 20.0f);
        var expSmooth = targetExpanderGain > _currentExpanderGain ? _expanderAttackCoeff : _expanderReleaseCoeff;
        _currentExpanderGain = (expSmooth * _currentExpanderGain) + ((1.0f - expSmooth) * targetExpanderGain);

        return _currentGain * _currentExpanderGain;
    }
}
