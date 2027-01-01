using System.Threading;

namespace VoiceClean.Core.Buffers;

/// <summary>
/// Pre-allocated lock-free single-producer, single-consumer ring buffer for float32 audio.
/// Zero heap allocations after construction; uses monotonically increasing indices with
/// power-of-two masking to avoid wraparound ambiguity.
/// </summary>
public sealed class SpscRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private long _writeIndex;
    private long _readIndex;

    public SpscRingBuffer(int minimumCapacity)
    {
        if (minimumCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumCapacity));
        }

        var capacity = 1;
        while (capacity < minimumCapacity)
        {
            capacity <<= 1;
        }

        _buffer = new float[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _buffer.Length;

    public int AvailableToRead
    {
        get
        {
            var write = Volatile.Read(ref _writeIndex);
            var read = Volatile.Read(ref _readIndex);
            var diff = write - read;
            if (diff < 0)
            {
                return 0;
            }

            return diff > _buffer.Length ? _buffer.Length : (int)diff;
        }
    }

    public int AvailableToWrite => _buffer.Length - AvailableToRead;

    public double FillRatio => (double)AvailableToRead / _buffer.Length;

    /// <summary>
    /// Writes as many samples as fit without overwriting unread data.
    /// Returns the number of samples actually written (less than source.Length on overflow).
    /// </summary>
    public int Write(ReadOnlySpan<float> source)
    {
        var write = Volatile.Read(ref _writeIndex);
        var read = Volatile.Read(ref _readIndex);
        var free = _buffer.Length - (int)(write - read);
        if (free <= 0)
        {
            return 0;
        }

        var toWrite = Math.Min(source.Length, free);
        var start = (int)(write & _mask);
        var firstPart = Math.Min(toWrite, _buffer.Length - start);

        source[..firstPart].CopyTo(_buffer.AsSpan(start, firstPart));
        var remaining = toWrite - firstPart;
        if (remaining > 0)
        {
            source.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0, remaining));
        }

        Volatile.Write(ref _writeIndex, write + toWrite);
        return toWrite;
    }

    /// <summary>
    /// Reads up to destination.Length samples. Returns actual count read.
    /// </summary>
    public int Read(Span<float> destination)
    {
        var write = Volatile.Read(ref _writeIndex);
        var read = Volatile.Read(ref _readIndex);
        var available = (int)(write - read);
        if (available <= 0)
        {
            return 0;
        }

        var toRead = Math.Min(destination.Length, available);
        var start = (int)(read & _mask);
        var firstPart = Math.Min(toRead, _buffer.Length - start);

        _buffer.AsSpan(start, firstPart).CopyTo(destination[..firstPart]);
        var remaining = toRead - firstPart;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstPart, remaining));
        }

        Volatile.Write(ref _readIndex, read + toRead);
        return toRead;
    }

    /// <summary>
    /// Drops up to count unread samples (consumer side only; used for watermark recovery).
    /// </summary>
    public int Discard(int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        var write = Volatile.Read(ref _writeIndex);
        var read = Volatile.Read(ref _readIndex);
        var available = (int)(write - read);
        var toSkip = Math.Min(count, Math.Max(0, available));
        Volatile.Write(ref _readIndex, read + toSkip);
        return toSkip;
    }

    /// <summary>
    /// Resets indices while producer and consumer are stopped/quiesced.
    /// </summary>
    public void Clear()
    {
        Volatile.Write(ref _readIndex, 0);
        Volatile.Write(ref _writeIndex, 0);
        Array.Clear(_buffer);
    }
}
