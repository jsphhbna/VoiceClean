namespace VoiceClean.Core.Dsp;

/// <summary>
/// Equal-power crossfader (5-15 ms) preventing clicks/pops when toggling bypass
/// switches or swapping AI denoiser models live. Supports full 0.0 -> 1.0 range so
/// 100% Denoise delivers pure wet output with zero phase-shifted dry bleed.
/// </summary>
public sealed class Crossfader
{
    private int _fadeSamples = 480;
    private int _remaining;
    private bool _targetWet = true;

    public void Configure(int sampleRate, double fadeMs = 10.0)
    {
        _fadeSamples = Math.Max(1, (int)Math.Round(sampleRate * (Math.Clamp(fadeMs, 2.0, 50.0) / 1000.0)));
    }

    public void SnapTo(bool wet)
    {
        _targetWet = wet;
        _remaining = 0;
    }

    public void TriggerFadeIn()
    {
        _targetWet = true;
        _remaining = _fadeSamples;
    }

    public void BlendInPlace(ReadOnlySpan<float> dry, Span<float> wet, float staticWetMix)
    {
        var count = Math.Min(dry.Length, wet.Length);
        var mix = Math.Clamp(staticWetMix, 0.0f, 1.0f);

        for (var i = 0; i < count; i++)
        {
            var transition = 1.0f;
            if (_remaining > 0)
            {
                var progress = 1.0f - ((float)_remaining / _fadeSamples);
                transition = _targetWet ? progress : (1.0f - progress);
                _remaining--;
            }

            var effectiveWet = Math.Clamp(mix * transition, 0.0f, 1.0f);
            wet[i] = (dry[i] * (1.0f - effectiveWet)) + (wet[i] * effectiveWet);
        }
    }
}

/// <summary>
/// Allocation-free output transition smoother for live mode switches (Noise Removal ON/OFF,
/// Stereo &lt;-&gt; Mono, Volume Boost ON/OFF, Sleep/Wake, Preset jumps, and capture-ring discard slips).
/// Bridges from the last emitted sample(s) using a raised-cosine curve so sample-to-sample steps stay bounded.
/// </summary>
public sealed class ModeTransitionFader
{
    private enum Mode
    {
        None = 0,
        Bridge = 1,
        Dip = 2,
    }

    private int _sampleRate = 48_000;
    private int _totalSamples;
    private int _halfSamples;
    private int _elapsed;
    private Mode _mode;
    private float _startL;
    private float _startR;
    private float _lastL;
    private float _lastR;

    public bool IsActive => _mode != Mode.None;

    public void Configure(int sampleRate)
    {
        _sampleRate = Math.Max(1000, sampleRate);
    }

    public void Reset()
    {
        _mode = Mode.None;
        _elapsed = 0;
        _totalSamples = 0;
        _halfSamples = 0;
        _startL = 0f;
        _startR = 0f;
        _lastL = 0f;
        _lastR = 0f;
    }

    /// <summary>
    /// Smoothly bridges from the previous emitted sample to the incoming stream over <paramref name="fadeMs"/>
    /// using a raised cosine (zero step at t=0, exact passthrough at end).
    /// </summary>
    public void TriggerBridge(double fadeMs = 12.0)
    {
        var samples = Math.Max(2, (int)Math.Round(_sampleRate * (Math.Clamp(fadeMs, 1.0, 50.0) / 1000.0)));
        _startL = _lastL;
        _startR = _lastR;
        _totalSamples = samples;
        _halfSamples = samples / 2;
        _elapsed = 0;
        _mode = Mode.Bridge;
    }

    /// <summary>
    /// Smoothly dips previous emitted output to zero over <paramref name="halfFadeMs"/>, then fades
    /// the post-cut stream back in over <paramref name="halfFadeMs"/> (ideal for capture-ring slip discards).
    /// </summary>
    public void TriggerDip(double halfFadeMs = 3.0)
    {
        var half = Math.Max(1, (int)Math.Round(_sampleRate * (Math.Clamp(halfFadeMs, 1.0, 20.0) / 1000.0)));
        _startL = _lastL;
        _startR = _lastR;
        _halfSamples = half;
        _totalSamples = half * 2;
        _elapsed = 0;
        _mode = Mode.Dip;
    }

    public void ApplyInterleavedInPlace(Span<float> interleaved, int channels)
    {
        if (channels <= 0 || interleaved.IsEmpty)
        {
            return;
        }

        var frames = interleaved.Length / channels;
        if (frames <= 0)
        {
            return;
        }

        if (_mode == Mode.None)
        {
            var lastBase = (frames - 1) * channels;
            _lastL = interleaved[lastBase];
            _lastR = channels >= 2 ? interleaved[lastBase + 1] : _lastL;
            return;
        }

        for (var i = 0; i < frames; i++)
        {
            var baseIdx = i * channels;
            var inL = interleaved[baseIdx];
            var inR = channels >= 2 ? interleaved[baseIdx + 1] : inL;

            if (_mode == Mode.None)
            {
                _lastL = inL;
                _lastR = inR;
                continue;
            }

            float outL;
            float outR;
            if (_mode == Mode.Bridge)
            {
                var progress = (float)_elapsed / _totalSamples;
                var w = 0.5f - (0.5f * MathF.Cos(MathF.PI * progress));
                outL = (_startL * (1.0f - w)) + (inL * w);
                outR = (_startR * (1.0f - w)) + (inR * w);
            }
            else
            {
                if (_elapsed < _halfSamples)
                {
                    var progress = (float)_elapsed / _halfSamples;
                    var gainOut = 0.5f + (0.5f * MathF.Cos(MathF.PI * progress));
                    outL = _startL * gainOut;
                    outR = _startR * gainOut;
                }
                else
                {
                    var progress = (float)(_elapsed - _halfSamples) / _halfSamples;
                    var gainIn = 0.5f - (0.5f * MathF.Cos(MathF.PI * progress));
                    outL = inL * gainIn;
                    outR = inR * gainIn;
                }
            }

            interleaved[baseIdx] = outL;
            if (channels >= 2)
            {
                interleaved[baseIdx + 1] = outR;
                for (var c = 2; c < channels; c++)
                {
                    interleaved[baseIdx + c] = 0.5f * (outL + outR);
                }
            }

            _lastL = outL;
            _lastR = outR;
            _elapsed++;
            if (_elapsed >= _totalSamples)
            {
                _mode = Mode.None;
            }
        }
    }
}
