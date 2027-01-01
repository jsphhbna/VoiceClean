namespace VoiceClean.Core.Dsp;

/// <summary>
/// Allocation-free Transposed Direct Form II biquad filter (HPF / LPF / peaking EQ / high-shelf).
/// </summary>
public sealed class BiquadFilter
{
    private double _b0 = 1.0;
    private double _b1;
    private double _b2;
    private double _a1;
    private double _a2;
    private double _z1;
    private double _z2;

    public void ConfigureLowPass(int sampleRate, double cutoffHz, double q = 0.7071067811865476)
    {
        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(cutoffHz, 10.0, safeRate * 0.45);
        var omega = 2.0 * Math.PI * freq / safeRate;
        var sinW = Math.Sin(omega);
        var cosW = Math.Cos(omega);
        var alpha = sinW / (2.0 * Math.Max(0.1, q));

        var b0 = (1.0 - cosW) * 0.5;
        var b1 = 1.0 - cosW;
        var b2 = (1.0 - cosW) * 0.5;
        var a0 = 1.0 + alpha;
        var a1 = -2.0 * cosW;
        var a2 = 1.0 - alpha;

        SetNormalized(b0, b1, b2, a0, a1, a2);
    }

    public void ConfigureHighPass(int sampleRate, double cutoffHz, double q = 0.7071067811865476)
    {
        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(cutoffHz, 10.0, safeRate * 0.45);
        var omega = 2.0 * Math.PI * freq / safeRate;
        var sinW = Math.Sin(omega);
        var cosW = Math.Cos(omega);
        var alpha = sinW / (2.0 * Math.Max(0.1, q));

        var b0 = (1.0 + cosW) * 0.5;
        var b1 = -(1.0 + cosW);
        var b2 = (1.0 + cosW) * 0.5;
        var a0 = 1.0 + alpha;
        var a1 = -2.0 * cosW;
        var a2 = 1.0 - alpha;

        SetNormalized(b0, b1, b2, a0, a1, a2);
    }

    public void ConfigurePeakingEq(int sampleRate, double centerHz, double q, double gainDb)
    {
        if (Math.Abs(gainDb) < 0.01)
        {
            SetBypass();
            return;
        }

        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(centerHz, 40.0, safeRate * 0.43);
        var a = Math.Pow(10.0, gainDb / 40.0);
        var omega = 2.0 * Math.PI * freq / safeRate;
        var sinW = Math.Sin(omega);
        var cosW = Math.Cos(omega);
        var alpha = sinW / (2.0 * Math.Max(0.1, q));

        var b0 = 1.0 + (alpha * a);
        var b1 = -2.0 * cosW;
        var b2 = 1.0 - (alpha * a);
        var a0 = 1.0 + (alpha / a);
        var a1 = -2.0 * cosW;
        var a2 = 1.0 - (alpha / a);

        SetNormalized(b0, b1, b2, a0, a1, a2);
    }

    public void ConfigureLowShelf(int sampleRate, double cutoffHz, double gainDb, double slope = 0.85)
    {
        if (Math.Abs(gainDb) < 0.01)
        {
            SetBypass();
            return;
        }

        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(cutoffHz, 30.0, safeRate * 0.40);
        var a = Math.Pow(10.0, gainDb / 40.0);
        var omega = 2.0 * Math.PI * freq / safeRate;
        var sinW = Math.Sin(omega);
        var cosW = Math.Cos(omega);
        var safeSlope = Math.Clamp(slope, 0.2, 1.5);
        var alpha = (sinW * 0.5) * Math.Sqrt(((a + (1.0 / a)) * ((1.0 / safeSlope) - 1.0)) + 2.0);
        var twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        var b0 = a * ((a + 1.0) - ((a - 1.0) * cosW) + twoSqrtAAlpha);
        var b1 = 2.0 * a * ((a - 1.0) - ((a + 1.0) * cosW));
        var b2 = a * ((a + 1.0) - ((a - 1.0) * cosW) - twoSqrtAAlpha);
        var a0 = (a + 1.0) + ((a - 1.0) * cosW) + twoSqrtAAlpha;
        var a1 = -2.0 * ((a - 1.0) + ((a + 1.0) * cosW));
        var a2 = (a + 1.0) + ((a - 1.0) * cosW) - twoSqrtAAlpha;

        SetNormalized(b0, b1, b2, a0, a1, a2);
    }

    public void ConfigureHighShelf(int sampleRate, double cutoffHz, double gainDb, double slope = 0.75)
    {
        if (Math.Abs(gainDb) < 0.01)
        {
            SetBypass();
            return;
        }

        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(cutoffHz, 100.0, safeRate * 0.44);
        var a = Math.Pow(10.0, gainDb / 40.0);
        var omega = 2.0 * Math.PI * freq / safeRate;
        var sinW = Math.Sin(omega);
        var cosW = Math.Cos(omega);
        var safeSlope = Math.Clamp(slope, 0.2, 1.5);
        var alpha = (sinW * 0.5) * Math.Sqrt(((a + (1.0 / a)) * ((1.0 / safeSlope) - 1.0)) + 2.0);
        var twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;

        var b0 = a * ((a + 1.0) + ((a - 1.0) * cosW) + twoSqrtAAlpha);
        var b1 = -2.0 * a * ((a - 1.0) + ((a + 1.0) * cosW));
        var b2 = a * ((a + 1.0) + ((a - 1.0) * cosW) - twoSqrtAAlpha);
        var a0 = (a + 1.0) - ((a - 1.0) * cosW) + twoSqrtAAlpha;
        var a1 = 2.0 * ((a - 1.0) - ((a + 1.0) * cosW));
        var a2 = (a + 1.0) - ((a - 1.0) * cosW) - twoSqrtAAlpha;

        SetNormalized(b0, b1, b2, a0, a1, a2);
    }

    public void SetBypass()
    {
        _b0 = 1.0;
        _b1 = 0.0;
        _b2 = 0.0;
        _a1 = 0.0;
        _a2 = 0.0;
    }

    public void Reset()
    {
        _z1 = 0.0;
        _z2 = 0.0;
    }

    public float ProcessSample(float input)
    {
        if (!float.IsFinite(input))
        {
            return 0f;
        }

        var x = (double)input;
        var y = (_b0 * x) + _z1;
        _z1 = (_b1 * x) - (_a1 * y) + _z2;
        _z2 = (_b2 * x) - (_a2 * y);

        var result = (float)y;
        return float.IsFinite(result) ? result : 0f;
    }

    public void ProcessInPlace(Span<float> samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = ProcessSample(samples[i]);
        }
    }

    private void SetNormalized(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        var invA0 = 1.0 / a0;
        _b0 = b0 * invA0;
        _b1 = b1 * invA0;
        _b2 = b2 * invA0;
        _a1 = a1 * invA0;
        _a2 = a2 * invA0;
    }
}
