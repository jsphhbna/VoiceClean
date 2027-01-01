namespace VoiceClean.Core.Dsp;

/// <summary>
/// Click-free render underrun handler: applies a smooth 3 ms linear fade-out when the
/// ring buffer runs short and a smooth 3 ms linear fade-in once data resumes, replacing
/// harsh step pops with soft dips.
/// </summary>
public sealed class UnderrunFader
{
    private int _fadeFrames = 144;
    private float _gain = 1.0f;
    private bool _inUnderrun;

    public UnderrunFader(int sampleRate = 48_000, double fadeMs = 3.0)
    {
        Configure(sampleRate, fadeMs);
    }

    public int FadeFrames => _fadeFrames;

    public float CurrentGain => _gain;

    public bool InUnderrun => _inUnderrun;

    public void Configure(int sampleRate, double fadeMs = 3.0)
    {
        var safeRate = Math.Max(1000, sampleRate);
        _fadeFrames = Math.Max(1, (int)Math.Round(safeRate * (Math.Clamp(fadeMs, 0.5, 20.0) / 1000.0)));
        Reset();
    }

    public void Reset()
    {
        _gain = 1.0f;
        _inUnderrun = false;
    }

    /// <summary>
    /// Shapes an interleaved buffer after reading <paramref name="validFloats"/> from the ring buffer.
    /// Any trailing samples beyond <paramref name="validFloats"/> are cleared to silence.
    /// </summary>
    public void ApplyInterleaved(Span<float> buffer, int validFloats, int channels)
    {
        if (channels <= 0 || buffer.IsEmpty)
        {
            return;
        }

        var totalFrames = buffer.Length / channels;
        var validFrames = Math.Clamp(validFloats / channels, 0, totalFrames);
        var step = 1.0f / _fadeFrames;

        if (validFrames < totalFrames)
        {
            // Fade out cleanly over the last up to 3 ms of valid audio before padding silence
            var fadeStart = Math.Max(0, validFrames - _fadeFrames);
            for (var f = 0; f < validFrames; f++)
            {
                if (f >= fadeStart)
                {
                    _gain = Math.Max(0.0f, _gain - step);
                }
                else if (_gain < 1.0f)
                {
                    _gain = Math.Min(1.0f, _gain + step);
                }

                ScaleFrame(buffer, f, channels, _gain);
            }

            if (validFrames < totalFrames)
            {
                buffer[(validFrames * channels)..].Clear();
                _gain = 0.0f;
                _inUnderrun = true;
            }

            return;
        }

        // Full buffer available: smoothly fade back in over 3 ms if recovering from underrun
        if (_inUnderrun || _gain < 1.0f)
        {
            for (var f = 0; f < totalFrames; f++)
            {
                _gain = Math.Min(1.0f, _gain + step);
                ScaleFrame(buffer, f, channels, _gain);
                if (_gain >= 1.0f)
                {
                    _inUnderrun = false;
                    break;
                }
            }

            if (_gain >= 1.0f)
            {
                _inUnderrun = false;
            }
        }
    }

    private static void ScaleFrame(Span<float> buffer, int frameIndex, int channels, float gain)
    {
        var baseIdx = frameIndex * channels;
        for (var c = 0; c < channels; c++)
        {
            buffer[baseIdx + c] *= gain;
        }
    }
}
