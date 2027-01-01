using VoiceClean.Core.Buffers;
using Xunit;

namespace VoiceClean.Tests;

public sealed class FifoFrameAccumulatorTests
{
    [Theory]
    [InlineData(256)] // GTCRN @ 16 kHz (16 ms)
    [InlineData(480)] // DPDFNet @ 48 kHz (10 ms)
    public void ArbitraryChunks_EmitExactFixedFramesInOrder(int frameSize)
    {
        var fifo = new FifoFrameAccumulator(4096, frameSize);
        int[] chunkSizes = [17, 128, 333, 1, 512, 64, 255, 480];
        var emitted = new List<float>();
        var frame = new float[frameSize];

        var nextSample = 0;
        foreach (var size in chunkSizes)
        {
            var chunk = new float[size];
            for (var i = 0; i < size; i++)
            {
                chunk[i] = nextSample++;
            }

            Assert.Equal(size, fifo.Push(chunk));
            while (fifo.TryPopFrame(frame))
            {
                emitted.AddRange(frame);
            }
        }

        Assert.Equal(nextSample - (nextSample % frameSize), emitted.Count);
        for (var i = 0; i < emitted.Count; i++)
        {
            Assert.Equal(i, emitted[i]);
        }

        // Remainder flushes cleanly with zero padding only on explicit flush
        var remainder = nextSample % frameSize;
        if (remainder > 0)
        {
            Assert.True(fifo.TryFlushPadded(frame));
            for (var i = 0; i < remainder; i++)
            {
                Assert.Equal(emitted.Count + i, frame[i]);
            }

            for (var i = remainder; i < frameSize; i++)
            {
                Assert.Equal(0f, frame[i]);
            }
        }
    }
}
