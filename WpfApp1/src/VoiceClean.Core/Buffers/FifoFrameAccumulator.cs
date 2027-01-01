namespace VoiceClean.Core.Buffers;

/// <summary>
/// Pre-allocated FIFO accumulator that slices arbitrary WASAPI/resampler chunk lengths
/// into exact fixed-size frames required by streaming AI denoisers (e.g., 256 for GTCRN
/// at 16 kHz, 480 for DPDFNet at 48 kHz).
/// </summary>
public sealed class FifoFrameAccumulator
{
    private readonly float[] _buffer;
    private int _count;
    private int _frameSize;

    public FifoFrameAccumulator(int maxCapacity, int initialFrameSize)
    {
        if (maxCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        }

        _buffer = new float[maxCapacity];
        SetFrameSize(initialFrameSize);
    }

    public int FrameSize => _frameSize;

    public int BufferedCount => _count;

    public int FreeSpace => _buffer.Length - _count;

    public void SetFrameSize(int frameSize)
    {
        if (frameSize <= 0 || frameSize > _buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSize));
        }

        _frameSize = frameSize;
    }

    /// <summary>
    /// Appends samples into the FIFO. Returns the number of samples accepted.
    /// </summary>
    public int Push(ReadOnlySpan<float> input)
    {
        var toCopy = Math.Min(input.Length, _buffer.Length - _count);
        if (toCopy <= 0)
        {
            return 0;
        }

        input[..toCopy].CopyTo(_buffer.AsSpan(_count, toCopy));
        _count += toCopy;
        return toCopy;
    }

    /// <summary>
    /// Pops one exact <see cref="FrameSize"/> frame if available.
    /// </summary>
    public bool TryPopFrame(Span<float> destination)
    {
        if (destination.Length < _frameSize || _count < _frameSize)
        {
            return false;
        }

        _buffer.AsSpan(0, _frameSize).CopyTo(destination[.._frameSize]);
        _count -= _frameSize;
        if (_count > 0)
        {
            _buffer.AsSpan(_frameSize, _count).CopyTo(_buffer.AsSpan(0, _count));
        }

        return true;
    }

    /// <summary>
    /// Zero-pads remaining buffered samples to emit a final frame on stop or model swap.
    /// Never call during continuous live streaming.
    /// </summary>
    public bool TryFlushPadded(Span<float> destination)
    {
        if (_count == 0 || destination.Length < _frameSize)
        {
            return false;
        }

        destination[.._frameSize].Clear();
        _buffer.AsSpan(0, _count).CopyTo(destination[.._count]);
        _count = 0;
        return true;
    }

    public void Clear() => _count = 0;
}
