namespace VoiceClean.Core.Buffers;

/// <summary>
/// Pre-allocated circular float32 delay line used to time-align the dry (unprocessed)
/// signal with the active streaming denoiser's measured algorithmic delay before blending
/// dry/wet, preventing comb-filtering and pre-echo.
/// </summary>
public sealed class DelayLine
{
    private readonly float[] _buffer;
    private int _writePos;
    private int _delaySamples;

    public DelayLine(int maxDelaySamples, int initialDelaySamples = 0)
    {
        if (maxDelaySamples < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelaySamples));
        }

        _buffer = new float[Math.Max(1, maxDelaySamples + 1)];
        SetDelay(initialDelaySamples);
    }

    public int DelaySamples => _delaySamples;

    public int MaxDelaySamples => _buffer.Length - 1;

    public void SetDelay(int delaySamples)
    {
        _delaySamples = Math.Clamp(delaySamples, 0, MaxDelaySamples);
    }

    /// <summary>
    /// Writes one input sample and returns the sample delayed by <see cref="DelaySamples"/>.
    /// </summary>
    public float PushAndRead(float sample)
    {
        if (_delaySamples == 0)
        {
            return sample;
        }

        _buffer[_writePos] = sample;
        var readPos = _writePos - _delaySamples;
        if (readPos < 0)
        {
            readPos += _buffer.Length;
        }

        var delayed = _buffer[readPos];
        _writePos++;
        if (_writePos >= _buffer.Length)
        {
            _writePos = 0;
        }

        return delayed;
    }

    /// <summary>
    /// Processes a contiguous block in-place or into <paramref name="delayedOut"/>.
    /// </summary>
    public void ProcessBlock(ReadOnlySpan<float> input, Span<float> delayedOut)
    {
        var count = Math.Min(input.Length, delayedOut.Length);
        if (_delaySamples == 0)
        {
            input[..count].CopyTo(delayedOut[..count]);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            delayedOut[i] = PushAndRead(input[i]);
        }
    }

    public void Reset()
    {
        Array.Clear(_buffer);
        _writePos = 0;
    }
}
