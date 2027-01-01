namespace VoiceClean.Core.Dsp;

public enum EqPreset
{
    Flat = 0,
    Music = 1,
    GamingFootsteps = 2,
    BassBoost = 3,
    VoicePodcast = 4,
    Movies = 5,
    Custom = 6,
}

/// <summary>
/// Zero-allocation 5-band stereo graphic equalizer reusing <see cref="BiquadFilter"/>
/// with strictly independent L and R filter states (plus 1-ch mono fallback).
/// Fixed musical bands: 60 Hz (low shelf), 230 Hz, 910 Hz, 3.6 kHz (peaking), 14 kHz (high shelf).
/// </summary>
public sealed class GraphicEqualizer5Band
{
    public const float MinGainDb = -12.0f;
    public const float MaxGainDb = 12.0f;
    public const int BandCount = 5;

    public static readonly double[] BandFrequenciesHz = [60.0, 230.0, 910.0, 3_600.0, 14_000.0];
    public static readonly string[] BandLabels = ["60 Hz", "230 Hz", "910 Hz", "3.6 kHz", "14 kHz"];

    private readonly BiquadFilter[] _left = CreateBandArray();
    private readonly BiquadFilter[] _right = CreateBandArray();
    private readonly float[] _gainsDb = new float[BandCount];

    private int _sampleRate = 48_000;
    private bool _isBypassed = true;
    private float _maxPositiveGainDb;

    public bool IsBypassed => _isBypassed;

    public float MaxPositiveGainDb => _maxPositiveGainDb;

    public int SampleRate => _sampleRate;

    public static float[] GetPresetGains(EqPreset preset) => preset switch
    {
        EqPreset.Music => [3.0f, 1.0f, -1.0f, 1.5f, 3.0f],
        EqPreset.GamingFootsteps => [-2.0f, -1.0f, 1.0f, 4.0f, 2.0f],
        EqPreset.BassBoost => [6.0f, 3.5f, 0.0f, 0.0f, 0.0f],
        EqPreset.VoicePodcast => [-2.5f, -1.0f, 2.0f, 3.5f, 1.0f],
        EqPreset.Movies => [4.0f, 1.0f, -0.5f, 2.5f, 2.0f],
        _ => [0.0f, 0.0f, 0.0f, 0.0f, 0.0f],
    };

    public static EqPreset MatchPreset(ReadOnlySpan<float> gainsDb)
    {
        if (gainsDb.Length < BandCount)
        {
            return EqPreset.Flat;
        }

        ReadOnlySpan<EqPreset> presets =
        [
            EqPreset.Flat,
            EqPreset.Music,
            EqPreset.GamingFootsteps,
            EqPreset.BassBoost,
            EqPreset.VoicePodcast,
            EqPreset.Movies,
        ];

        foreach (var preset in presets)
        {
            var expected = GetPresetGains(preset);
            var matched = true;
            for (var i = 0; i < BandCount; i++)
            {
                if (MathF.Abs(ClampGain(gainsDb[i]) - expected[i]) > 0.15f)
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return preset;
            }
        }

        return EqPreset.Custom;
    }

    public static float ClampGain(float gainDb) =>
        float.IsFinite(gainDb) ? Math.Clamp(gainDb, MinGainDb, MaxGainDb) : 0.0f;

    public void Configure(int sampleRate)
    {
        _sampleRate = Math.Max(1000, sampleRate);
        RecomputeCoefficients();
    }

    public void SetGains(float g0, float g1, float g2, float g3, float g4)
    {
        var c0 = ClampGain(g0);
        var c1 = ClampGain(g1);
        var c2 = ClampGain(g2);
        var c3 = ClampGain(g3);
        var c4 = ClampGain(g4);

        if (MathF.Abs(_gainsDb[0] - c0) < 0.005f
            && MathF.Abs(_gainsDb[1] - c1) < 0.005f
            && MathF.Abs(_gainsDb[2] - c2) < 0.005f
            && MathF.Abs(_gainsDb[3] - c3) < 0.005f
            && MathF.Abs(_gainsDb[4] - c4) < 0.005f)
        {
            return;
        }

        _gainsDb[0] = c0;
        _gainsDb[1] = c1;
        _gainsDb[2] = c2;
        _gainsDb[3] = c3;
        _gainsDb[4] = c4;
        RecomputeCoefficients();
    }

    public void SetGains(ReadOnlySpan<float> gainsDb)
    {
        if (gainsDb.Length < BandCount)
        {
            return;
        }

        SetGains(gainsDb[0], gainsDb[1], gainsDb[2], gainsDb[3], gainsDb[4]);
    }

    public void Reset()
    {
        for (var i = 0; i < BandCount; i++)
        {
            _left[i].Reset();
            _right[i].Reset();
        }
    }

    public float GetGainDb(int bandIndex) =>
        (uint)bandIndex < BandCount ? _gainsDb[bandIndex] : 0.0f;

    public void ProcessInPlace(Span<float> monoSamples)
    {
        if (_isBypassed || monoSamples.IsEmpty)
        {
            return;
        }

        for (var i = 0; i < monoSamples.Length; i++)
        {
            var s = monoSamples[i];
            for (var b = 0; b < BandCount; b++)
            {
                s = _left[b].ProcessSample(s);
            }

            monoSamples[i] = float.IsFinite(s) ? s : 0f;
        }
    }

    /// <summary>
    /// Processes interleaved stereo L/R samples in-place with strictly isolated L and R filter banks.
    /// Zero crosstalk and zero heap allocations.
    /// </summary>
    public void ProcessInterleavedStereoInPlace(Span<float> stereoInterleaved)
    {
        if (_isBypassed || stereoInterleaved.Length < 2)
        {
            return;
        }

        var frames = stereoInterleaved.Length / 2;
        for (var i = 0; i < frames; i++)
        {
            var li = i * 2;
            var l = stereoInterleaved[li];
            var r = stereoInterleaved[li + 1];

            for (var b = 0; b < BandCount; b++)
            {
                l = _left[b].ProcessSample(l);
                r = _right[b].ProcessSample(r);
            }

            stereoInterleaved[li] = float.IsFinite(l) ? l : 0f;
            stereoInterleaved[li + 1] = float.IsFinite(r) ? r : 0f;
        }
    }

    private void RecomputeCoefficients()
    {
        var anyActive = false;
        var maxPos = 0.0f;

        for (var i = 0; i < BandCount; i++)
        {
            var gain = _gainsDb[i];
            var freq = BandFrequenciesHz[i];

            // Physics-only Nyquist guard: bypass bands near/above Nyquist safely
            if (MathF.Abs(gain) < 0.01f || _sampleRate <= freq * 2.2)
            {
                _left[i].SetBypass();
                _right[i].SetBypass();
                continue;
            }

            anyActive = true;
            if (gain > maxPos)
            {
                maxPos = gain;
            }

            if (i == 0)
            {
                _left[i].ConfigureLowShelf(_sampleRate, freq, gain, slope: 0.85);
                _right[i].ConfigureLowShelf(_sampleRate, freq, gain, slope: 0.85);
            }
            else if (i == BandCount - 1)
            {
                _left[i].ConfigureHighShelf(_sampleRate, freq, gain, slope: 0.75);
                _right[i].ConfigureHighShelf(_sampleRate, freq, gain, slope: 0.75);
            }
            else
            {
                _left[i].ConfigurePeakingEq(_sampleRate, freq, q: 1.0, gainDb: gain);
                _right[i].ConfigurePeakingEq(_sampleRate, freq, q: 1.0, gainDb: gain);
            }
        }

        _isBypassed = !anyActive;
        _maxPositiveGainDb = maxPos;
    }

    private static BiquadFilter[] CreateBandArray()
    {
        var arr = new BiquadFilter[BandCount];
        for (var i = 0; i < BandCount; i++)
        {
            arr[i] = new BiquadFilter();
        }

        return arr;
    }
}
