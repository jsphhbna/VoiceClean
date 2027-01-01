using System.Buffers.Binary;

namespace VoiceClean.Core.Dsp;

public enum SampleFormatKind
{
    Unknown = 0,
    IeeeFloat32,
    Pcm16,
    Pcm24,
    Pcm32,
}

/// <summary>
/// Allocation-free sample normalization, mono downmix, dual-mono L=R expansion,
/// output encoding, and peak dB metering helpers.
/// </summary>
public static class ChannelTools
{
    private const float Pcm16Scale = 1.0f / 32768.0f;
    private const float Pcm24Scale = 1.0f / 8388608.0f;
    private const float Pcm32Scale = 1.0f / 2147483648.0f;

    public static int NormalizeAndDownmixToMono(
        ReadOnlySpan<byte> bytes,
        SampleFormatKind format,
        int channels,
        bool isSilentFlag,
        Span<float> monoDestination,
        out bool silentSecondaryChannelDetected)
    {
        silentSecondaryChannelDetected = false;
        if (channels <= 0 || format == SampleFormatKind.Unknown || monoDestination.IsEmpty)
        {
            return 0;
        }

        var bytesPerSample = GetBytesPerSample(format);
        var bytesPerFrame = bytesPerSample * channels;
        if (bytesPerFrame <= 0)
        {
            return 0;
        }

        var frames = Math.Min(bytes.Length / bytesPerFrame, monoDestination.Length);
        if (frames <= 0)
        {
            return 0;
        }

        if (isSilentFlag)
        {
            monoDestination[..frames].Clear();
            return frames;
        }

        var ch0HasSignal = false;
        var otherHasSignal = false;

        if (channels == 2)
        {
            // First scan quickly so mono-wired stereo USB mics (signal on ch0 only,
            // digital silence on ch1) do not lose 6 dB from blind (L+R)/2 averaging.
            for (var f = 0; f < frames; f++)
            {
                var frameOffset = f * bytesPerFrame;
                var l = ReadSample(bytes.Slice(frameOffset, bytesPerSample), format);
                var r = ReadSample(bytes.Slice(frameOffset + bytesPerSample, bytesPerSample), format);
                if (MathF.Abs(l) > 1e-5f) ch0HasSignal = true;
                if (MathF.Abs(r) > 1e-5f) otherHasSignal = true;
                monoDestination[f] = 0.5f * (l + r);
            }

            if (ch0HasSignal && !otherHasSignal)
            {
                silentSecondaryChannelDetected = true;
                for (var f = 0; f < frames; f++)
                {
                    monoDestination[f] = ReadSample(bytes.Slice(f * bytesPerFrame, bytesPerSample), format);
                }
            }
            else if (!ch0HasSignal && otherHasSignal)
            {
                silentSecondaryChannelDetected = true;
                for (var f = 0; f < frames; f++)
                {
                    monoDestination[f] = ReadSample(bytes.Slice((f * bytesPerFrame) + bytesPerSample, bytesPerSample), format);
                }
            }

            return frames;
        }

        var invChannels = 1.0f / channels;
        for (var f = 0; f < frames; f++)
        {
            var sum = 0.0f;
            var frameOffset = f * bytesPerFrame;
            for (var c = 0; c < channels; c++)
            {
                sum += ReadSample(bytes.Slice(frameOffset + (c * bytesPerSample), bytesPerSample), format);
            }

            monoDestination[f] = sum * invChannels;
        }

        return frames;
    }

    public static int ExpandMonoToDualMonoStereo(ReadOnlySpan<float> mono, Span<float> stereoInterleaved)
    {
        var frames = Math.Min(mono.Length, stereoInterleaved.Length / 2);
        for (var i = 0; i < frames; i++)
        {
            var sample = Math.Clamp(mono[i], -1.0f, 1.0f);
            stereoInterleaved[i * 2] = sample;
            stereoInterleaved[(i * 2) + 1] = sample;
        }

        return frames * 2;
    }

    public static int ExpandMonoToChannels(ReadOnlySpan<float> mono, int channels, Span<float> interleavedOut)
    {
        if (channels <= 0)
        {
            return 0;
        }

        if (channels == 1)
        {
            var count = Math.Min(mono.Length, interleavedOut.Length);
            for (var i = 0; i < count; i++)
            {
                interleavedOut[i] = Math.Clamp(mono[i], -1.0f, 1.0f);
            }

            return count;
        }

        if (channels == 2)
        {
            return ExpandMonoToDualMonoStereo(mono, interleavedOut);
        }

        var frames = Math.Min(mono.Length, interleavedOut.Length / channels);
        for (var i = 0; i < frames; i++)
        {
            var sample = Math.Clamp(mono[i], -1.0f, 1.0f);
            var baseIdx = i * channels;
            for (var c = 0; c < channels; c++)
            {
                interleavedOut[baseIdx + c] = sample;
            }
        }

        return frames * channels;
    }

    /// <summary>
    /// Normalizes capture bytes directly into interleaved stereo (L, R, L, R...) without
    /// collapsing L/R to mono. Supports 2-channel stereo natively and duplicates 1-channel mono
    /// into L=R safely.
    /// </summary>
    public static int NormalizeToInterleavedStereo(
        ReadOnlySpan<byte> bytes,
        SampleFormatKind format,
        int channels,
        bool isSilentFlag,
        Span<float> stereoDestination)
    {
        if (channels <= 0 || format == SampleFormatKind.Unknown || stereoDestination.Length < 2)
        {
            return 0;
        }

        var bytesPerSample = GetBytesPerSample(format);
        var bytesPerFrame = bytesPerSample * channels;
        if (bytesPerFrame <= 0)
        {
            return 0;
        }

        var frames = Math.Min(bytes.Length / bytesPerFrame, stereoDestination.Length / 2);
        if (frames <= 0)
        {
            return 0;
        }

        if (isSilentFlag)
        {
            stereoDestination[..(frames * 2)].Clear();
            return frames;
        }

        if (channels == 1)
        {
            for (var f = 0; f < frames; f++)
            {
                var s = ReadSample(bytes.Slice(f * bytesPerFrame, bytesPerSample), format);
                var di = f * 2;
                stereoDestination[di] = s;
                stereoDestination[di + 1] = s;
            }

            return frames;
        }

        for (var f = 0; f < frames; f++)
        {
            var frameOffset = f * bytesPerFrame;
            var di = f * 2;
            stereoDestination[di] = ReadSample(bytes.Slice(frameOffset, bytesPerSample), format);
            stereoDestination[di + 1] = ReadSample(bytes.Slice(frameOffset + bytesPerSample, bytesPerSample), format);
        }

        return frames;
    }

    public static int DeinterleaveStereo(ReadOnlySpan<float> stereoInterleaved, Span<float> left, Span<float> right)
    {
        var frames = Math.Min(stereoInterleaved.Length / 2, Math.Min(left.Length, right.Length));
        for (var i = 0; i < frames; i++)
        {
            var si = i * 2;
            left[i] = stereoInterleaved[si];
            right[i] = stereoInterleaved[si + 1];
        }

        return frames;
    }

    public static int InterleaveStereo(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> stereoInterleaved)
    {
        var frames = Math.Min(Math.Min(left.Length, right.Length), stereoInterleaved.Length / 2);
        for (var i = 0; i < frames; i++)
        {
            var di = i * 2;
            stereoInterleaved[di] = left[i];
            stereoInterleaved[di + 1] = right[i];
        }

        return frames * 2;
    }

    /// <summary>
    /// Downmixes planar L/R buffers to mono with the same silent-secondary-channel guard
    /// used by <see cref="NormalizeAndDownmixToMono"/> so mono-wired sources keep full gain.
    /// </summary>
    public static int DownmixStereoToMono(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> monoDestination)
    {
        var frames = Math.Min(Math.Min(left.Length, right.Length), monoDestination.Length);
        if (frames <= 0)
        {
            return 0;
        }

        var lHas = false;
        var rHas = false;
        for (var i = 0; i < frames; i++)
        {
            var l = left[i];
            var r = right[i];
            if (MathF.Abs(l) > 1e-5f) lHas = true;
            if (MathF.Abs(r) > 1e-5f) rHas = true;
            monoDestination[i] = 0.5f * (l + r);
        }

        if (lHas && !rHas)
        {
            left[..frames].CopyTo(monoDestination[..frames]);
        }
        else if (!lHas && rHas)
        {
            right[..frames].CopyTo(monoDestination[..frames]);
        }

        return frames;
    }

    public static int ExpandStereoToChannels(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        int channels,
        Span<float> interleavedOut)
    {
        if (channels <= 0)
        {
            return 0;
        }

        if (channels == 1)
        {
            var count = Math.Min(Math.Min(left.Length, right.Length), interleavedOut.Length);
            for (var i = 0; i < count; i++)
            {
                interleavedOut[i] = Math.Clamp(0.5f * (left[i] + right[i]), -1.0f, 1.0f);
            }

            return count;
        }

        var frames = Math.Min(Math.Min(left.Length, right.Length), interleavedOut.Length / channels);
        if (channels == 2)
        {
            for (var i = 0; i < frames; i++)
            {
                var di = i * 2;
                interleavedOut[di] = Math.Clamp(left[i], -1.0f, 1.0f);
                interleavedOut[di + 1] = Math.Clamp(right[i], -1.0f, 1.0f);
            }

            return frames * 2;
        }

        for (var i = 0; i < frames; i++)
        {
            var l = Math.Clamp(left[i], -1.0f, 1.0f);
            var r = Math.Clamp(right[i], -1.0f, 1.0f);
            var baseIdx = i * channels;
            interleavedOut[baseIdx] = l;
            interleavedOut[baseIdx + 1] = r;
            for (var c = 2; c < channels; c++)
            {
                interleavedOut[baseIdx + c] = 0.0f;
            }
        }

        return frames * channels;
    }

    public static int WriteFloatsAsFormat(ReadOnlySpan<float> samples, SampleFormatKind format, Span<byte> destination)
    {
        var bytesPerSample = GetBytesPerSample(format);
        if (bytesPerSample == 0)
        {
            return 0;
        }

        var count = Math.Min(samples.Length, destination.Length / bytesPerSample);
        for (var i = 0; i < count; i++)
        {
            var s = samples[i];
            if (!float.IsFinite(s))
            {
                s = 0f;
            }

            s = Math.Clamp(s, -1.0f, 1.0f);
            var slice = destination.Slice(i * bytesPerSample, bytesPerSample);
            switch (format)
            {
                case SampleFormatKind.IeeeFloat32:
                    BinaryPrimitives.WriteSingleLittleEndian(slice, s);
                    break;
                case SampleFormatKind.Pcm16:
                    var v16 = (short)Math.Clamp((int)MathF.Round(s * 32767.0f), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(slice, v16);
                    break;
                case SampleFormatKind.Pcm24:
                    var v24 = Math.Clamp((int)MathF.Round(s * 8388607.0f), -8388608, 8388607);
                    slice[0] = (byte)(v24 & 0xFF);
                    slice[1] = (byte)((v24 >> 8) & 0xFF);
                    slice[2] = (byte)((v24 >> 16) & 0xFF);
                    break;
                case SampleFormatKind.Pcm32:
                    var v32 = (int)Math.Clamp(Math.Round(s * 2147483647.0), int.MinValue, int.MaxValue);
                    BinaryPrimitives.WriteInt32LittleEndian(slice, v32);
                    break;
            }
        }

        return count * bytesPerSample;
    }

    public static float ComputePeakDb(ReadOnlySpan<float> samples)
    {
        var peak = 0.0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var abs = MathF.Abs(samples[i]);
            if (float.IsFinite(abs) && abs > peak)
            {
                peak = abs;
            }
        }

        return peak <= 1e-6f ? -120.0f : 20.0f * MathF.Log10(peak);
    }

    public static int GetBytesPerSample(SampleFormatKind format) => format switch
    {
        SampleFormatKind.Pcm16 => 2,
        SampleFormatKind.Pcm24 => 3,
        SampleFormatKind.IeeeFloat32 => 4,
        SampleFormatKind.Pcm32 => 4,
        _ => 0,
    };

    private static float ReadSample(ReadOnlySpan<byte> slice, SampleFormatKind format) => format switch
    {
        SampleFormatKind.IeeeFloat32 => SanitizeFloat(BinaryPrimitives.ReadSingleLittleEndian(slice)),
        SampleFormatKind.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(slice) * Pcm16Scale,
        SampleFormatKind.Pcm24 => ReadInt24(slice) * Pcm24Scale,
        SampleFormatKind.Pcm32 => BinaryPrimitives.ReadInt32LittleEndian(slice) * Pcm32Scale,
        _ => 0f,
    };

    private static int ReadInt24(ReadOnlySpan<byte> slice)
    {
        var value = slice[0] | (slice[1] << 8) | (slice[2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    private static float SanitizeFloat(float value) => float.IsFinite(value) ? value : 0f;
}
