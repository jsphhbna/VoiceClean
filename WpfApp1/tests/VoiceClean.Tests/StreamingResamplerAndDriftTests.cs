using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using Xunit;

namespace VoiceClean.Tests;

public sealed class StreamingResamplerAndDriftTests
{
    [Theory]
    [InlineData(48_000, 16_000)]
    [InlineData(16_000, 48_000)]
    [InlineData(44_100, 48_000)]
    [InlineData(48_000, 44_100)]
    [InlineData(8_000, 48_000)]
    public void Resampler_PreservesSineLengthAndAmplitude_AcrossChunkBoundaries(int inRate, int outRate)
    {
        const double durationSec = 0.25;
        const double freqHz = 440.0;
        var inSamples = (int)(inRate * durationSec);
        var expectedOut = (int)(outRate * durationSec);

        var input = new float[inSamples];
        for (var i = 0; i < inSamples; i++)
        {
            input[i] = 0.5f * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / inRate));
        }

        var resampler = new StreamingResampler();
        var output = new List<float>();
        var scratch = new float[1024];

        var pos = 0;
        while (pos < input.Length)
        {
            var chunkLen = Math.Min(137, input.Length - pos); // irregular chunk size
            var produced = resampler.Process(input.AsSpan(pos, chunkLen), scratch, inRate, outRate, 0.0, out var consumed);
            pos += consumed;
            for (var i = 0; i < produced; i++)
            {
                Assert.True(float.IsFinite(scratch[i]));
                output.Add(scratch[i]);
            }

            if (consumed == 0 && produced == 0)
            {
                break;
            }
        }

        // Exact margin accounts for the 4-sample cubic startup window scaled by outRate/inRate
        var startupMargin = (int)Math.Ceiling(4.0 * ((double)outRate / inRate)) + 2;
        Assert.InRange(output.Count, expectedOut - startupMargin, expectedOut + 8);
        var maxAmp = output.Select(MathF.Abs).Max();
        Assert.InRange(maxAmp, 0.45f, 0.55f);
    }

    [Theory]
    [InlineData(100.0)]  // capture 100 ppm faster than render
    [InlineData(-100.0)] // capture 100 ppm slower than render
    public void DriftController_StabilizesRingFill_OverSimulated15Minutes(double skewPpm)
    {
        const int rate = 48_000;
        const int block = 480; // 10 ms tick
        const int totalTicks = 90_000; // 900 seconds = 15 minutes

        var ring = new SpscRingBuffer(4096);
        var drift = new DriftController(targetFill: 0.25);
        var resampler = new StreamingResampler();

        // Prefill to target
        ring.Write(new float[(int)(ring.Capacity * 0.25)]);

        var inBuf = new float[block];
        var outBuf = new float[block + 16];
        var renderDrainBuf = new float[block];
        var fractionalRenderAccum = 0.0;
        var overflows = 0;
        var underruns = 0;

        var renderRateFactor = 1.0 - (skewPpm / 1_000_000.0);

        for (var tick = 0; tick < totalTicks; tick++)
        {
            var skew = drift.Update(ring.FillRatio, 0.01);
            var outCount = resampler.Process(inBuf, outBuf, rate, rate, skew, out _);
            var written = ring.Write(outBuf.AsSpan(0, outCount));
            if (written < outCount) overflows++;

            fractionalRenderAccum += block * renderRateFactor;
            var drainCount = (int)fractionalRenderAccum;
            fractionalRenderAccum -= drainCount;

            while (drainCount > 0)
            {
                var step = Math.Min(drainCount, renderDrainBuf.Length);
                var read = ring.Read(renderDrainBuf.AsSpan(0, step));
                if (read < step) underruns++;
                drainCount -= step;
            }
        }

        Assert.Equal(0, overflows);
        Assert.Equal(0, underruns);
        Assert.InRange(ring.FillRatio, 0.08, 0.45);
    }

    [Fact]
    public void Resampler_SameRate48kZeroSkew_IsBitExactPassthrough()
    {
        var input = new float[480];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = MathF.Sin(i * 0.137f) * 0.42f;
        }

        var output = new float[480];
        var resampler = new StreamingResampler();
        var produced = resampler.Process(input, output, 48_000, 48_000, driftSkew: 0.0, out var consumed);

        Assert.Equal(input.Length, consumed);
        Assert.Equal(input.Length, produced);
        for (var i = 0; i < input.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(input[i]), BitConverter.SingleToInt32Bits(output[i]));
        }
    }

    [Fact]
    public void Resampler_Downsample48To16kChunkedWithSkew_HasNoExtrapolationSpikes()
    {
        const int inRate = 48_000;
        const int outRate = 16_000;
        const double freqHz = 4_000.0;
        const double skew = 0.0005; // +500 ppm
        const int chunkSize = 481;  // non-multiple of 3 triggers old t=2.962 bug

        var input = new float[chunkSize * 30];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = 0.5f * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / inRate));
        }

        var resampler = new StreamingResampler();
        var output = new List<float>();
        var scratch = new float[1024];

        for (var off = 0; off < input.Length; off += chunkSize)
        {
            var produced = resampler.Process(input.AsSpan(off, chunkSize), scratch, inRate, outRate, skew, out _);
            for (var i = 0; i < produced; i++)
            {
                output.Add(scratch[i]);
            }
        }

        // Verify smooth constant-envelope 4 kHz tone after filter startup (old bug had -3.9 dB = 0.3191 spikes!)
        var steady = output.Skip(80).ToArray();
        var maxAmp = steady.Max(MathF.Abs);
        Assert.InRange(maxAmp, 0.44f, 0.53f);

        // Compare chunked run against single-call run: must match within tiny float epsilon (zero boundary pops)
        var single = new StreamingResampler();
        var singleOut = new float[output.Count + 64];
        var singleProduced = single.Process(input, singleOut, inRate, outRate, skew, out _);
        var compareCount = Math.Min(output.Count, singleProduced);
        var maxDiff = 0f;
        for (var i = 0; i < compareCount; i++)
        {
            var d = MathF.Abs(output[i] - singleOut[i]);
            if (d > maxDiff) maxDiff = d;
        }

        Assert.True(maxDiff < 1e-4f, $"Chunk boundary glitch detected: max diff vs unchunked = {maxDiff:F6}");
    }

    [Fact]
    public void Resampler_Downsample48To16k_StronglyAttenuates10kHzAliasing()
    {
        const int inRate = 48_000;
        const int outRate = 16_000;
        var input = new float[inRate / 2];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = 0.5f * MathF.Sin((float)(2.0 * Math.PI * 10_000.0 * i / inRate));
        }

        var resampler = new StreamingResampler();
        var output = new List<float>();
        var scratch = new float[1024];
        for (var off = 0; off < input.Length; off += 480)
        {
            var len = Math.Min(480, input.Length - off);
            var n = resampler.Process(input.AsSpan(off, len), scratch, inRate, outRate, 0.0, out _);
            for (var i = 0; i < n; i++) output.Add(scratch[i]);
        }

        var inRms = 0.5 / Math.Sqrt(2.0);
        var steady = output.Skip(output.Count / 2).ToArray();
        var outRms = Math.Sqrt(steady.Sum(x => (double)x * x) / steady.Length);
        var attenuationDb = 20.0 * Math.Log10(Math.Max(outRms, 1e-9) / inRms);

        // Old resampler passed 10 kHz at +0.00 dB alias; 6th-order Butterworth cuts it < -20 dB
        Assert.True(attenuationDb < -20.0, $"Expected 10 kHz alias < -20 dB, got {attenuationDb:F2} dB");
    }

    [Fact]
    public void Resampler_Upsample16To48k_StronglyAttenuates9Point5kHzImaging()
    {
        const int inRate = 16_000;
        const int outRate = 48_000;
        const double fTest = 6_500.0;
        const double fImage = 9_500.0; // 16000 - 6500

        var input = new float[inRate / 2];
        for (var i = 0; i < input.Length; i++)
        {
            input[i] = 0.5f * MathF.Sin((float)(2.0 * Math.PI * fTest * i / inRate));
        }

        var resampler = new StreamingResampler();
        var output = new List<float>();
        var scratch = new float[2048];
        for (var off = 0; off < input.Length; off += 160)
        {
            var len = Math.Min(160, input.Length - off);
            var n = resampler.Process(input.AsSpan(off, len), scratch, inRate, outRate, 0.0, out _);
            for (var i = 0; i < n; i++) output.Add(scratch[i]);
        }

        var steady = output.Skip(output.Count / 2).ToArray();
        var fundAmp = ToneAmplitude(steady, outRate, fTest);
        var imgAmp = ToneAmplitude(steady, outRate, fImage);
        var imgRelDb = 20.0 * Math.Log10(Math.Max(imgAmp, 1e-9) / Math.Max(fundAmp, 1e-9));

        // Old Catmull-Rom produced -7.8 dB fake image at 9.5 kHz; anti-imaging LPF drives it < -22 dB
        Assert.True(imgRelDb < -22.0, $"Expected 9.5 kHz image < -22 dB vs fundamental, got {imgRelDb:F2} dB");
    }

    private static double ToneAmplitude(float[] samples, int sampleRate, double freqHz)
    {
        double cos = 0.0, sin = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            var angle = 2.0 * Math.PI * freqHz * i / sampleRate;
            cos += samples[i] * Math.Cos(angle);
            sin += samples[i] * Math.Sin(angle);
        }

        return (2.0 * Math.Sqrt((cos * cos) + (sin * sin))) / samples.Length;
    }
}
