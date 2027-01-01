using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Core.Dsp;

namespace VoiceClean.Audio.Engine;

/// <summary>
/// Lightweight in-memory playback service for the built-in 5-second Mic Test.
/// Supports live Raw &lt;-&gt; Cleaned toggling without disk writes or leaving handles open.
/// </summary>
public sealed class MicTestPlaybackService : IAsyncDisposable
{
    private readonly object _sync = new();
    private WasapiPlayer? _player;
    private MMDevice? _device;
    private TestBufferWaveProvider? _provider;
    private int _isPlaying;

    public bool IsPlaying => Volatile.Read(ref _isPlaying) != 0;

    public event EventHandler? PlaybackEnded;

    public async Task PlayAsync(
        string renderDeviceId,
        float[] rawSamples,
        int rawSampleRate,
        float[] cleanedSamples,
        int cleanedSampleRate,
        bool startWithCleaned,
        CancellationToken cancellationToken = default)
    {
        await StopAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (rawSamples.Length == 0 && cleanedSamples.Length == 0)
        {
            return;
        }

        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(renderDeviceId);
        try
        {
            var player = await new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(30)
                .BuildAsync()
                .ConfigureAwait(false);

            var mix = player.DeviceMixFormat;
            var format = WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);
            if (!player.IsFormatSupported(format))
            {
                format = mix;
            }

            var provider = new TestBufferWaveProvider(
                format,
                rawSamples,
                rawSampleRate,
                cleanedSamples,
                cleanedSampleRate,
                startWithCleaned,
                onFinished: () =>
                {
                    Volatile.Write(ref _isPlaying, 0);
                    PlaybackEnded?.Invoke(this, EventArgs.Empty);
                });

            player.Init(provider);
            lock (_sync)
            {
                _device = device;
                _player = player;
                _provider = provider;
                Volatile.Write(ref _isPlaying, 1);
            }

            player.Play();
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public void SetUseCleaned(bool useCleaned)
    {
        lock (_sync)
        {
            _provider?.SetUseCleaned(useCleaned);
        }
    }

    public async Task StopAsync()
    {
        WasapiPlayer? player;
        MMDevice? device;
        lock (_sync)
        {
            player = _player;
            device = _device;
            _player = null;
            _device = null;
            _provider = null;
            Volatile.Write(ref _isPlaying, 0);
        }

        if (player is not null)
        {
            try { player.Stop(); } catch { /* ignore */ }
            try { await player.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        device?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private sealed class TestBufferWaveProvider : IWaveProvider
    {
        private readonly WaveFormat _format;
        private readonly SampleFormatKind _kind;
        private readonly int _channels;
        private readonly int _frameBytes;
        private readonly float[] _raw;
        private readonly float[] _cleaned;
        private readonly int _rawRate;
        private readonly int _cleanRate;
        private readonly double _durationSec;
        private readonly Action _onFinished;
        private readonly float[] _interleavedScratch;
        private double _posSec;
        private int _useCleaned;
        private int _finishedRaised;

        public TestBufferWaveProvider(
            WaveFormat format,
            float[] raw,
            int rawRate,
            float[] cleaned,
            int cleanRate,
            bool startWithCleaned,
            Action onFinished)
        {
            _format = format;
            _kind = WaveFormatHelper.GetSampleFormatKind(format);
            _channels = Math.Max(1, format.Channels);
            _frameBytes = Math.Max(1, ChannelTools.GetBytesPerSample(_kind) * _channels);
            _raw = raw;
            _cleaned = cleaned;
            _rawRate = Math.Max(1000, rawRate);
            _cleanRate = Math.Max(1000, cleanRate);
            _useCleaned = startWithCleaned ? 1 : 0;
            _onFinished = onFinished;

            var rawDur = raw.Length > 0 ? (double)raw.Length / _rawRate : 0.0;
            var cleanDur = cleaned.Length > 0 ? (double)cleaned.Length / _cleanRate : 0.0;
            _durationSec = Math.Max(rawDur, cleanDur);
            _interleavedScratch = new float[8192 * _channels];
        }

        public WaveFormat WaveFormat => _format;

        public void SetUseCleaned(bool useCleaned) =>
            Volatile.Write(ref _useCleaned, useCleaned ? 1 : 0);

        public int Read(Span<byte> buffer)
        {
            var count = buffer.Length;
            buffer.Clear();

            if (_kind == SampleFormatKind.Unknown || _durationSec <= 0.0 || _posSec >= _durationSec)
            {
                if (Interlocked.Exchange(ref _finishedRaised, 1) == 0)
                {
                    _ = Task.Run(_onFinished);
                }

                return count;
            }

            var totalFrames = Math.Min(count / _frameBytes, _interleavedScratch.Length / _channels);
            var useClean = Volatile.Read(ref _useCleaned) != 0;
            var src = useClean && _cleaned.Length > 0 ? _cleaned : _raw;
            var srcRate = useClean && _cleaned.Length > 0 ? _cleanRate : _rawRate;
            var dt = 1.0 / _format.SampleRate;
            var pos = _posSec;

            for (var f = 0; f < totalFrames; f++)
            {
                var sample = 0f;
                if (pos < _durationSec && src.Length > 0)
                {
                    var idxF = pos * srcRate;
                    var i0 = (int)idxF;
                    if (i0 >= 0 && i0 < src.Length)
                    {
                        var i1 = Math.Min(i0 + 1, src.Length - 1);
                        var frac = (float)(idxF - i0);
                        sample = src[i0] + ((src[i1] - src[i0]) * frac);
                    }
                }

                var baseIdx = f * _channels;
                for (var c = 0; c < _channels; c++)
                {
                    _interleavedScratch[baseIdx + c] = Math.Clamp(sample, -1.0f, 1.0f);
                }

                pos += dt;
            }

            _posSec = pos;
            _ = ChannelTools.WriteFloatsAsFormat(_interleavedScratch.AsSpan(0, totalFrames * _channels), _kind, buffer);

            if (_posSec >= _durationSec && Interlocked.Exchange(ref _finishedRaised, 1) == 0)
            {
                _ = Task.Run(_onFinished);
            }

            return count;
        }

        public int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));
    }
}
