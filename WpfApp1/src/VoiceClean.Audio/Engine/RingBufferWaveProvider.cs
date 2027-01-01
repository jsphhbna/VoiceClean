using NAudio.Wave;
using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.State;

namespace VoiceClean.Audio.Engine;

/// <summary>
/// Zero-allocation NAudio 3.4.0 <see cref="IWaveProvider"/> backed by an interleaved
/// float32 <see cref="SpscRingBuffer"/>. Applies click-free 3 ms fade-out on underrun
/// and 3 ms fade-in on recovery via <see cref="UnderrunFader"/>.
/// </summary>
public sealed class RingBufferWaveProvider : IWaveProvider
{
    private readonly SpscRingBuffer _renderRing;
    private readonly WaveFormat _waveFormat;
    private readonly SampleFormatKind _formatKind;
    private readonly int _bytesPerSample;
    private readonly PipelineMetrics _metrics;
    private readonly UnderrunFader _underrunFader;
    private readonly float[] _scratch;

    public RingBufferWaveProvider(
        SpscRingBuffer renderRing,
        WaveFormat waveFormat,
        PipelineMetrics metrics,
        int maxScratchFloats = 16_384)
    {
        _renderRing = renderRing;
        _waveFormat = waveFormat;
        _formatKind = WaveFormatHelper.GetSampleFormatKind(waveFormat);
        _bytesPerSample = ChannelTools.GetBytesPerSample(_formatKind);
        _metrics = metrics;
        _underrunFader = new UnderrunFader(waveFormat.SampleRate, fadeMs: 3.0);

        if (_formatKind == SampleFormatKind.Unknown || _bytesPerSample == 0)
        {
            throw new NotSupportedException(
                $"Unsupported WASAPI render format: {waveFormat.Encoding}, {waveFormat.BitsPerSample}-bit, {waveFormat.Channels}ch, {waveFormat.SampleRate} Hz.");
        }

        _scratch = new float[maxScratchFloats];
    }

    public WaveFormat WaveFormat => _waveFormat;

    public int Read(Span<byte> buffer)
    {
        var channels = _waveFormat.Channels;
        var bytesPerFrame = _bytesPerSample * channels;
        if (bytesPerFrame <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        var totalBytesWritten = 0;
        var remaining = buffer;

        while (remaining.Length >= bytesPerFrame)
        {
            var requestedFrames = Math.Min(remaining.Length / bytesPerFrame, _scratch.Length / channels);
            var requestedFloats = requestedFrames * channels;
            var scratchSlice = _scratch.AsSpan(0, requestedFloats);

            var readFloats = _renderRing.Read(scratchSlice);
            // Keep frame alignment if a partial interleaved frame ever appeared
            readFloats -= readFloats % channels;

            if (readFloats < requestedFloats)
            {
                _metrics.IncrementRenderUnderruns();
            }

            // Smooth 3 ms fade-out on underrun and 3 ms fade-in on recovery (zero click/pop)
            _underrunFader.ApplyInterleaved(scratchSlice, readFloats, channels);

            var written = ChannelTools.WriteFloatsAsFormat(scratchSlice, _formatKind, remaining);
            remaining = remaining[written..];
            totalBytesWritten += written;
        }

        if (!remaining.IsEmpty)
        {
            remaining.Clear();
            totalBytesWritten += remaining.Length;
        }

        return totalBytesWritten;
    }
}
