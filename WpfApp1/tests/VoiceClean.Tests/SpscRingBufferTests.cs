using VoiceClean.Core.Buffers;
using Xunit;

namespace VoiceClean.Tests;

public sealed class SpscRingBufferTests
{
    [Fact]
    public void WriteAndRead_WrapsAroundWithoutDataLoss()
    {
        var ring = new SpscRingBuffer(16);
        var chunk = new float[10];
        var readBuf = new float[10];

        var next = 0;
        for (var round = 0; round < 20; round++)
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                chunk[i] = next + i;
            }

            Assert.Equal(chunk.Length, ring.Write(chunk));
            Assert.Equal(readBuf.Length, ring.Read(readBuf));

            for (var i = 0; i < readBuf.Length; i++)
            {
                Assert.Equal(next + i, readBuf[i]);
            }

            next += chunk.Length;
        }
    }

    [Fact]
    public void Write_ReportsPartialWrite_WhenFull()
    {
        var ring = new SpscRingBuffer(8);
        var input = new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        var written = ring.Write(input);
        Assert.Equal(8, written);
        Assert.Equal(8, ring.AvailableToRead);
        Assert.Equal(0, ring.AvailableToWrite);
    }

    [Fact]
    public void Discard_SkipsOldestSamples()
    {
        var ring = new SpscRingBuffer(16);
        ring.Write([10, 20, 30, 40, 50]);
        Assert.Equal(3, ring.Discard(3));

        var dst = new float[2];
        Assert.Equal(2, ring.Read(dst));
        Assert.Equal([40f, 50f], dst);
    }

    [Fact]
    public async Task ConcurrentProducerConsumer_TransfersAllSamplesInOrder()
    {
        const int totalSamples = 200_000;
        var ring = new SpscRingBuffer(1024);

        var producer = Task.Run(() =>
        {
            var buf = new float[64];
            var sent = 0;
            while (sent < totalSamples)
            {
                var n = Math.Min(buf.Length, totalSamples - sent);
                for (var i = 0; i < n; i++)
                {
                    buf[i] = sent + i;
                }

                var w = ring.Write(buf.AsSpan(0, n));
                sent += w;
                if (w == 0) Thread.Yield();
            }
        });

        var consumer = Task.Run(() =>
        {
            var buf = new float[73]; // coprime chunk size to stress wraparound
            var received = 0;
            while (received < totalSamples)
            {
                var r = ring.Read(buf);
                for (var i = 0; i < r; i++)
                {
                    Assert.Equal(received + i, buf[i]);
                }

                received += r;
                if (r == 0) Thread.Yield();
            }
        });

        await Task.WhenAll(producer, consumer);
        Assert.Equal(0, ring.AvailableToRead);
    }
}
