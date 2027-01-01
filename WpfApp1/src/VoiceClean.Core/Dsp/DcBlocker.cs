namespace VoiceClean.Core.Dsp;

/// <summary>
/// Lightweight first-order DC blocker placed immediately before the high-pass filter
/// and ONNX denoiser so DC offset never biases neural inference or wastes headroom.
/// </summary>
public sealed class DcBlocker
{
    private double _r = 0.998;
    private double _prevInput;
    private double _prevOutput;

    public void Configure(int sampleRate, double cutoffHz = 15.0)
    {
        var safeRate = Math.Max(1000, sampleRate);
        var freq = Math.Clamp(cutoffHz, 2.0, 40.0);
        _r = Math.Exp(-2.0 * Math.PI * freq / safeRate);
        Reset();
    }

    public void Reset()
    {
        _prevInput = 0.0;
        _prevOutput = 0.0;
    }

    public float ProcessSample(float input)
    {
        if (!float.IsFinite(input))
        {
            return 0f;
        }

        var x = (double)input;
        var y = x - _prevInput + (_r * _prevOutput);
        _prevInput = x;
        _prevOutput = y;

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
}
