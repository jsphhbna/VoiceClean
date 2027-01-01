using NAudio.Wave;
using VoiceClean.Core.Dsp;

namespace VoiceClean.Audio.Engine;

public static class WaveFormatHelper
{
    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    public static SampleFormatKind GetSampleFormatKind(WaveFormat format)
    {
        if (format is WaveFormatExtensible ext)
        {
            if (ext.SubFormat == KsDataFormatSubtypeIeeeFloat && ext.BitsPerSample == 32)
            {
                return SampleFormatKind.IeeeFloat32;
            }

            if (ext.SubFormat == KsDataFormatSubtypePcm)
            {
                return BitsToPcmKind(ext.BitsPerSample);
            }
        }

        return format.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat when format.BitsPerSample == 32 => SampleFormatKind.IeeeFloat32,
            WaveFormatEncoding.Pcm => BitsToPcmKind(format.BitsPerSample),
            _ => SampleFormatKind.Unknown,
        };
    }

    private static SampleFormatKind BitsToPcmKind(int bitsPerSample) => bitsPerSample switch
    {
        16 => SampleFormatKind.Pcm16,
        24 => SampleFormatKind.Pcm24,
        32 => SampleFormatKind.Pcm32,
        _ => SampleFormatKind.Unknown,
    };
}
