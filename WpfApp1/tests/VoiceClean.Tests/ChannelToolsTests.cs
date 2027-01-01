using VoiceClean.Core.Dsp;
using Xunit;

namespace VoiceClean.Tests;

public sealed class ChannelToolsTests
{
    [Fact]
    public void ExpandMonoToDualMonoStereo_DuplicatesIdentically()
    {
        float[] mono = [-0.5f, 0.0f, 0.25f, 1.5f];
        var stereo = new float[8];

        var written = ChannelTools.ExpandMonoToDualMonoStereo(mono, stereo);
        Assert.Equal(8, written);
        Assert.Equal([-0.5f, -0.5f, 0f, 0f, 0.25f, 0.25f, 1.0f, 1.0f], stereo);
    }

    [Theory]
    [InlineData(SampleFormatKind.IeeeFloat32, 1e-5f)]
    [InlineData(SampleFormatKind.Pcm16, 1e-3f)]
    [InlineData(SampleFormatKind.Pcm24, 1e-5f)]
    [InlineData(SampleFormatKind.Pcm32, 1e-5f)]
    public void WriteAndNormalize_RoundTripsAllSupportedFormats(SampleFormatKind format, float tolerance)
    {
        float[] src = [-0.75f, -0.25f, 0.0f, 0.25f, 0.75f];
        var bytes = new byte[src.Length * ChannelTools.GetBytesPerSample(format)];
        var mono = new float[src.Length];

        var bytesWritten = ChannelTools.WriteFloatsAsFormat(src, format, bytes);
        Assert.Equal(bytes.Length, bytesWritten);

        var frames = ChannelTools.NormalizeAndDownmixToMono(bytes, format, 1, false, mono, out var silentSecondary);
        Assert.Equal(src.Length, frames);
        Assert.False(silentSecondary);

        for (var i = 0; i < src.Length; i++)
        {
            Assert.InRange(mono[i], src[i] - tolerance, src[i] + tolerance);
        }
    }

    [Fact]
    public void NormalizeAndDownmixToMono_DetectsSilentSecondaryStereoChannelWithout6dBDrop()
    {
        // Signal on ch0 = 0.5, ch1 = 0.0 (digital silence)
        float[] interleaved = [0.5f, 0.0f, -0.5f, 0.0f, 0.5f, 0.0f];
        var bytes = new byte[interleaved.Length * 4];
        ChannelTools.WriteFloatsAsFormat(interleaved, SampleFormatKind.IeeeFloat32, bytes);

        var mono = new float[3];
        var frames = ChannelTools.NormalizeAndDownmixToMono(bytes, SampleFormatKind.IeeeFloat32, 2, false, mono, out var silentSecondary);

        Assert.Equal(3, frames);
        Assert.True(silentSecondary);
        Assert.Equal(0.5f, mono[0], 4);
        Assert.Equal(-0.5f, mono[1], 4);
        Assert.Equal(0.5f, mono[2], 4);
    }

    [Fact]
    public void WriteFloatsAsFormat_SanitizesNaNAndInfinity()
    {
        float[] src = [float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        var bytes = new byte[src.Length * 4];
        var mono = new float[src.Length];

        ChannelTools.WriteFloatsAsFormat(src, SampleFormatKind.IeeeFloat32, bytes);
        ChannelTools.NormalizeAndDownmixToMono(bytes, SampleFormatKind.IeeeFloat32, 1, false, mono, out _);

        Assert.Equal([0f, 0f, 0f], mono);
    }
}
