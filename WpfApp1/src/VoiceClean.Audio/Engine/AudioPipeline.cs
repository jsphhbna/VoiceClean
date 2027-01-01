using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceClean.Audio.Denoising;
using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Buffers;
using VoiceClean.Core.Dsp;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace VoiceClean.Audio.Engine;

public sealed record PipelineOptions(
    string Name,
    string CaptureDeviceId,
    string RenderDeviceId,
    bool RequirePhysicalCapture,
    bool RequirePhysicalRender,
    int BufferMilliseconds = 20,
    int RenderTargetPrefillMs = 56,
    bool AllowSameVirtualCableForLoopbackTest = false,
    bool EnableHpf = true,
    double HpfCutoffHz = VoiceClarityChain.DefaultHpfCutoffHz,
    bool IsInbound = false,
    Action<string>? DiagnosticLog = null,
    bool DisposeDenoiserOnStop = false);

public sealed class PipelineDspSettings
{
    private int _denoiseEnabled = 1;
    private int _voiceBoostEnabled = 1;
    private float _denoiseStrength = 0.65f; // Moderate default to prevent robotic double-processing
    private float _voiceBoost = 0.45f;
    private int _enableHpf = 1;
    private int _sleepNoCallApp;
    private int _holdRawBypass;
    private int _forceWakeForTest;
    private int _eqGeneration;
    private float _eqBand0Db;
    private float _eqBand1Db;
    private float _eqBand2Db;
    private float _eqBand3Db;
    private float _eqBand4Db;

    public bool DenoiseEnabled
    {
        get => Volatile.Read(ref _denoiseEnabled) != 0;
        set => Volatile.Write(ref _denoiseEnabled, value ? 1 : 0);
    }

    public bool VoiceBoostEnabled
    {
        get => Volatile.Read(ref _voiceBoostEnabled) != 0;
        set => Volatile.Write(ref _voiceBoostEnabled, value ? 1 : 0);
    }

    public float DenoiseStrength
    {
        get => Volatile.Read(ref _denoiseStrength);
        set => Volatile.Write(ref _denoiseStrength, Math.Clamp(value, 0.0f, 1.0f));
    }

    public float VoiceBoost
    {
        get => Volatile.Read(ref _voiceBoost);
        set => Volatile.Write(ref _voiceBoost, Math.Clamp(value, 0.0f, 1.0f));
    }

    public bool EnableHpf
    {
        get => Volatile.Read(ref _enableHpf) != 0;
        set => Volatile.Write(ref _enableHpf, value ? 1 : 0);
    }

    /// <summary>
    /// Outbound-only true Calls Only idle sleep: keeps WASAPI streams alive while skipping
    /// 100% of ONNX inference and boost DSP (~0% CPU) when no call app consumes CABLE Output.
    /// </summary>
    public bool SleepNoCallApp
    {
        get => Volatile.Read(ref _sleepNoCallApp) != 0;
        set => Volatile.Write(ref _sleepNoCallApp, value ? 1 : 0);
    }

    /// <summary>
    /// Momentary Hold-for-RAW A/B bypass (never persisted to AppSettings).
    /// </summary>
    public bool HoldRawBypass
    {
        get => Volatile.Read(ref _holdRawBypass) != 0;
        set => Volatile.Write(ref _holdRawBypass, value ? 1 : 0);
    }

    /// <summary>
    /// Temporarily wakes Outbound from warm Standby during the 5 s built-in Mic Test
    /// without altering CallsOnlySleep or unloading/reloading the warm ONNX session.
    /// </summary>
    public bool ForceWakeForTest
    {
        get => Volatile.Read(ref _forceWakeForTest) != 0;
        set => Volatile.Write(ref _forceWakeForTest, value ? 1 : 0);
    }

    public int EqGeneration => Volatile.Read(ref _eqGeneration);

    public void SetGraphicEqGains(float g0, float g1, float g2, float g3, float g4)
    {
        Volatile.Write(ref _eqBand0Db, GraphicEqualizer5Band.ClampGain(g0));
        Volatile.Write(ref _eqBand1Db, GraphicEqualizer5Band.ClampGain(g1));
        Volatile.Write(ref _eqBand2Db, GraphicEqualizer5Band.ClampGain(g2));
        Volatile.Write(ref _eqBand3Db, GraphicEqualizer5Band.ClampGain(g3));
        Volatile.Write(ref _eqBand4Db, GraphicEqualizer5Band.ClampGain(g4));
        Interlocked.Increment(ref _eqGeneration);
    }

    public void GetGraphicEqGains(out float g0, out float g1, out float g2, out float g3, out float g4)
    {
        g0 = Volatile.Read(ref _eqBand0Db);
        g1 = Volatile.Read(ref _eqBand1Db);
        g2 = Volatile.Read(ref _eqBand2Db);
        g3 = Volatile.Read(ref _eqBand3Db);
        g4 = Volatile.Read(ref _eqBand4Db);
    }
}

public sealed record PipelineInvalidatedEventArgs(string PipelineName, int HResult, Exception? Exception);

/// <summary>
/// Single independent real-time WASAPI audio pipeline:
/// Capture (explicit MMDevice.ID) -> Mono float32 SPSC ring -> Worker thread (AboveNormal + MMCSS)
/// -> Resample to model rate -> HPF -> FIFO (FrameShiftInSamples) -> IDenoiser (NumThreads=1)
/// -> Latency-aligned dry/wet blend + crossfade -> Adaptive Gain/Comp + Presence EQ + Limiter
/// -> Drift-compensated resample to render rate -> Dual-Mono (L=R) -> WasapiPlayer (explicit MMDevice.ID).
/// Zero allocations/locks/UI calls inside WASAPI callbacks.
/// </summary>
public sealed class AudioPipeline : IAsyncDisposable
{
    /// <summary>
    /// Enables exact-zero packet-drop concealment on all Outbound mic paths and narrowband
    /// (&lt;= 16 kHz) Inbound paths, skipping 48 kHz Inbound (music/games) to save 4 ms latency
    /// and prevent false-trigger buzz on crisp staccato silence cuts.
    /// </summary>
    public static bool ShouldEnablePacketDropConcealer(bool isInbound, int modelSampleRate) =>
        !isInbound || modelSampleRate <= 16_000;

    public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);

    private readonly PipelineOptions _options;
    private readonly PipelineMetrics _metrics = new();
    private readonly PipelineDspSettings _dspSettings = new();
    private readonly AutoResetEvent _dataSignal = new(false);

    private MMDevice? _captureDevice;
    private MMDevice? _renderDevice;
    private WasapiRecorder? _recorder;
    private WasapiPlayer? _player;
    private SpscRingBuffer? _captureRing;
    private SpscRingBuffer? _renderRing;
    private RingBufferWaveProvider? _renderProvider;

    private IDenoiser? _initialDenoiser;
    private bool _ownsCurrentDenoiser;
    private SwapRequest? _pendingSwap;
    private MicTestBuffer? _micTestBuffer;

    private SampleFormatKind _captureFormatKind;
    private int _captureChannels;
    private int _captureSampleRate;
    private int _renderChannels;
    private int _renderSampleRate;
    private bool _useStereoCapture;
    private double _renderTargetFillRatio = 0.25;

    // Pre-allocated callback scratch (single WASAPI callback thread)
    private float[] _captureCallbackMono = [];
    private float[] _captureCallbackStereo = [];

    // Worker lifecycle
    private Task? _workerTask;
    private volatile bool _stopRequested;
    private int _invalidatedRaised;
    private bool _disposed;

    public AudioPipeline(PipelineOptions options, IDenoiser? initialDenoiser = null)
    {
        _options = options;
        _dspSettings.EnableHpf = options.EnableHpf;
        _initialDenoiser = initialDenoiser;
    }

    public string Name => _options.Name;

    public PipelineMetrics Metrics => _metrics;

    public PipelineDspSettings DspSettings => _dspSettings;

    public void AttachMicTestBuffer(MicTestBuffer? buffer) =>
        Volatile.Write(ref _micTestBuffer, buffer);

    public event EventHandler<PipelineInvalidatedEventArgs>? Invalidated;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (_metrics.IsRunning)
        {
            return;
        }

        _stopRequested = false;
        Interlocked.Exchange(ref _invalidatedRaised, 0);
        _metrics.Reset();
        _metrics.IsSleeping = _dspSettings.SleepNoCallApp;
        _metrics.IsDenoiserLoaded = _initialDenoiser is not null and not PassthroughDenoiser;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _captureDevice = enumerator.GetDevice(_options.CaptureDeviceId);
            _renderDevice = enumerator.GetDevice(_options.RenderDeviceId);

            ValidateEndpointSafety(_captureDevice, _renderDevice);

            // Universal game- and call-safe resilient buffering across ALL mics & Inbound
            // (zero wired-vs-Bluetooth carve-outs; ~130 ms window / 56 ms target prefill / 64 ms startup floor).
            var bufferMs = Math.Max(_options.BufferMilliseconds, 20);
            const int renderWindowMs = 130;
            var targetPrefillMs = Math.Max(_options.RenderTargetPrefillMs, 56);
            var startupPrefillFloorMs = Math.Max(targetPrefillMs, 64);

            _recorder = await new WasapiRecorderBuilder()
                .WithDevice(_captureDevice)
                .WithSharedMode()
                .WithEventSync()
                .WithBufferLength(bufferMs)
                .WithMmcssThreadPriority("Pro Audio")
                .BuildAsync()
                .ConfigureAwait(false);

            var captureMix = _recorder.WaveFormat;
            _captureFormatKind = WaveFormatHelper.GetSampleFormatKind(captureMix);
            if (_captureFormatKind == SampleFormatKind.Unknown)
            {
                throw new NotSupportedException(
                    $"Unsupported capture format on '{_captureDevice.FriendlyName}': {captureMix.Encoding}, {captureMix.BitsPerSample}-bit.");
            }

            _captureChannels = captureMix.Channels;
            _captureSampleRate = captureMix.SampleRate;
            _captureCallbackMono = new float[Math.Max(4096, _captureSampleRate / 5)];

            _player = await new WasapiPlayerBuilder()
                .WithDevice(_renderDevice)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(bufferMs)
                .WithMmcssThreadPriority("Pro Audio")
                .BuildAsync()
                .ConfigureAwait(false);

            var renderMix = _player.DeviceMixFormat;
            var preferredFloat = WaveFormat.CreateIeeeFloatWaveFormat(renderMix.SampleRate, renderMix.Channels);
            var renderFormat = _player.IsFormatSupported(preferredFloat) ? preferredFloat : renderMix;
            _renderChannels = renderFormat.Channels;
            _renderSampleRate = renderFormat.SampleRate;

            // Preserve full independent L/R stereo on 2-ch Inbound (Speakers & Calls) when Speaker Boost /
            // Noise Removal OFF is active; single mono ONNX pass still runs when Call Clean is ON.
            _useStereoCapture = _options.IsInbound && _captureChannels == 2 && _renderChannels == 2;
            if (_useStereoCapture)
            {
                _captureCallbackStereo = new float[Math.Max(8192, (_captureSampleRate / 5) * 2)];
            }

            // Universal power-of-two ring sizing: ~220 ms capture / ~170.7 ms render @ 48 kHz stereo
            // (ample headroom for games, browser WebRTC, USB, built-in, and wireless transport bursts).
            var captureCapSamples = Math.Max(
                _useStereoCapture ? 8192 : 4096,
                ((_captureSampleRate * 220) / 1000) * (_useStereoCapture ? 2 : 1));
            var targetRenderFrames = Math.Max(1024, (_renderSampleRate * renderWindowMs) / 1000);
            _captureRing = new SpscRingBuffer(captureCapSamples);
            _renderRing = new SpscRingBuffer(targetRenderFrames * _renderChannels);

            var targetPrefillFrames = Math.Clamp((_renderSampleRate * targetPrefillMs) / 1000, 128, targetRenderFrames / 2);
            _renderTargetFillRatio = Math.Clamp((double)(targetPrefillFrames * _renderChannels) / _renderRing.Capacity, 0.10, 0.55);

            // Seed initial silent prefill covering WasapiPlayer's initial ~22 ms engine fill pull
            // (DriftController smoothly settles the ring down to targetPrefillMs).
            var startupPrefillFrames = Math.Min(
                (_renderRing.Capacity / _renderChannels) / 2,
                Math.Max(targetPrefillFrames, (_renderSampleRate * startupPrefillFloorMs) / 1000));
            var prefillFloats = new float[startupPrefillFrames * _renderChannels];
            _renderRing.Write(prefillFloats);

            _metrics.CaptureSampleRate = _captureSampleRate;
            _metrics.RenderSampleRate = _renderSampleRate;

            _renderProvider = new RingBufferWaveProvider(_renderRing, renderFormat, _metrics);
            _player.Init(_renderProvider);

            _recorder.DataAvailable += OnCaptureDataAvailable;
            _recorder.RecordingStopped += OnCaptureStopped;
            _player.PlaybackStopped += OnPlaybackStopped;

            _metrics.IsRunning = true;
            _workerTask = Task.Factory.StartNew(
                RunWorkerLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            _recorder.StartRecording();
            _player.Play();
        }
        catch
        {
            await StopAndReleaseAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Safely swaps the active <see cref="IDenoiser"/> off the WASAPI callback thread,
    /// resetting FIFO / delay / resampler state with a 10 ms crossfade fade-in and disposing
    /// the previous denoiser off the worker thread.
    /// </summary>
    public async Task SwapDenoiserAsync(IDenoiser? newDenoiser, bool disposePrevious = true)
    {
        var accepted = await TrySwapDenoiserAsync(newDenoiser, disposePrevious).ConfigureAwait(false);
        if (!accepted && _options.DisposeDenoiserOnStop && newDenoiser is not null)
        {
            newDenoiser.Dispose();
        }
    }

    /// <summary>
    /// Attempts to swap in <paramref name="newDenoiser"/> (or a zero-cost passthrough when null).
    /// Returns <c>true</c> if the pipeline accepted ownership (disposing the previous denoiser if requested),
    /// or <c>false</c> if the request was superseded or the pipeline is stopping/disposed (caller must dispose <paramref name="newDenoiser"/>).
    /// </summary>
    public async Task<bool> TrySwapDenoiserAsync(IDenoiser? newDenoiser, bool disposePrevious = true)
    {
        if (_disposed)
        {
            return false;
        }

        if (!_metrics.IsRunning || _workerTask is null)
        {
            var old = Interlocked.Exchange(ref _initialDenoiser, newDenoiser);
            _metrics.IsDenoiserLoaded = newDenoiser is not null and not PassthroughDenoiser;
            if (disposePrevious && old is not null && !ReferenceEquals(old, newDenoiser))
            {
                old.Dispose();
            }

            return true;
        }

        var candidate = newDenoiser ?? new PassthroughDenoiser(_captureSampleRate, Math.Max(1, _captureSampleRate / 100));
        var request = new SwapRequest(candidate);
        var overwritten = Interlocked.Exchange(ref _pendingSwap, request);
        overwritten?.Completed.TrySetResult((null, false));
        _dataSignal.Set();

        var (previous, accepted) = await request.Completed.Task.ConfigureAwait(false);
        if (!accepted)
        {
            if (newDenoiser is null)
            {
                candidate.Dispose();
            }

            return false;
        }

        if (disposePrevious && previous is not null && !ReferenceEquals(previous, candidate))
        {
            previous.Dispose();
        }

        return true;
    }

    public async Task StopAsync()
    {
        if (!_metrics.IsRunning && _recorder is null && _player is null)
        {
            return;
        }

        await StopAndReleaseAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAndReleaseAsync().ConfigureAwait(false);
        _dataSignal.Dispose();
    }

    private void ValidateEndpointSafety(MMDevice capture, MMDevice render)
    {
        if (_options.AllowSameVirtualCableForLoopbackTest)
        {
            return;
        }

        var capName = capture.FriendlyName;
        var renName = render.FriendlyName;

        if (_options.RequirePhysicalCapture && DeviceClassification.IsVirtualCable(capName))
        {
            throw new InvalidOperationException(
                $"Loop guard blocked virtual capture endpoint '{capName}' on pipeline '{_options.Name}'.");
        }

        if (_options.RequirePhysicalRender && DeviceClassification.IsVirtualCable(renName))
        {
            throw new InvalidOperationException(
                $"Loop guard blocked virtual render endpoint '{renName}' on pipeline '{_options.Name}'.");
        }

        if (string.Equals(capture.ID, render.ID, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Loop guard blocked identical capture and render endpoint '{capName}'.");
        }
    }

    private void OnCaptureDataAvailable(
        ReadOnlySpan<byte> buffer,
        AudioClientBufferFlags flags,
        long devicePosition,
        long qpcPosition)
    {
        var ring = _captureRing;
        if (ring is null || _stopRequested || buffer.IsEmpty)
        {
            return;
        }

        if (flags.HasFlag(AudioClientBufferFlags.DataDiscontinuity))
        {
            _metrics.IncrementCaptureDiscontinuities();
        }

        var isSilent = flags.HasFlag(AudioClientBufferFlags.Silent);
        if (_useStereoCapture)
        {
            var stereoFrames = ChannelTools.NormalizeToInterleavedStereo(
                buffer,
                _captureFormatKind,
                _captureChannels,
                isSilent,
                _captureCallbackStereo);

            if (stereoFrames <= 0)
            {
                return;
            }

            var stereo = _captureCallbackStereo.AsSpan(0, stereoFrames * 2);
            _metrics.InputPeakDb = ChannelTools.ComputePeakDb(stereo);

            // Keep writes strictly frame-aligned so L/R can never swap on overflow.
            var freeFrames = ring.AvailableToWrite / 2;
            var toWriteFrames = Math.Min(stereoFrames, freeFrames);
            if (toWriteFrames > 0)
            {
                _ = ring.Write(stereo.Slice(0, toWriteFrames * 2));
            }

            if (toWriteFrames < stereoFrames)
            {
                _metrics.IncrementCaptureOverflows();
            }

            _dataSignal.Set();
            return;
        }

        var frames = ChannelTools.NormalizeAndDownmixToMono(
            buffer,
            _captureFormatKind,
            _captureChannels,
            isSilent,
            _captureCallbackMono,
            out _);

        if (frames <= 0)
        {
            return;
        }

        var mono = _captureCallbackMono.AsSpan(0, frames);
        _metrics.InputPeakDb = ChannelTools.ComputePeakDb(mono);
        Volatile.Read(ref _micTestBuffer)?.WriteRaw(mono);

        var written = ring.Write(mono);
        if (written < frames)
        {
            _metrics.IncrementCaptureOverflows();
        }

        _dataSignal.Set();
    }

    private void RunWorkerLoop()
    {
        var currentThread = Thread.CurrentThread;
        var previousPriority = currentThread.Priority;
        currentThread.Priority = ThreadPriority.AboveNormal;

        using var mmcss = new MmcssScope("Pro Audio");
        if (!mmcss.IsRegistered)
        {
            _options.DiagnosticLog?.Invoke(
                $"[{_options.Name}] MMCSS 'Pro Audio' registration failed (Win32 error {mmcss.LastErrorCode}); running at AboveNormal.");
        }

        var captureRing = _captureRing!;
        var renderRing = _renderRing!;
        var inputResampler = new StreamingResampler();
        var inputResamplerR = new StreamingResampler();
        var outputResampler = new StreamingResampler();
        var outputResamplerR = new StreamingResampler();
        var drift = new DriftController(targetFill: _renderTargetFillRatio);
        var dcBlocker = new DcBlocker();
        var dcBlockerR = new DcBlocker();
        var hpf = new BiquadFilter();
        var hpfR = new BiquadFilter();
        var clarityChain = new VoiceClarityChain();
        var crossfader = new Crossfader();
        var modeFader = new ModeTransitionFader();
        modeFader.Configure(_renderSampleRate);
        var overloadDetector = new OverloadDetector();
        var packetConcealer = new PacketDropConcealer();
        var silenceIdleGate = new SilenceIdleGate(silenceHoldSeconds: 0.280);
        var dryDelay = new DelayLine(maxDelaySamples: 12_000, initialDelaySamples: 0);
        var dryAlignedRing = new SpscRingBuffer(16_384);
        var fifo = new FifoFrameAccumulator(maxCapacity: 16_384, initialFrameSize: Math.Max(1, _captureSampleRate / 100));

        var activeDenoiser = Interlocked.Exchange(ref _initialDenoiser, null);
        if (activeDenoiser is null)
        {
            activeDenoiser = new PassthroughDenoiser(_captureSampleRate, Math.Max(1, _captureSampleRate / 100));
            _ownsCurrentDenoiser = true;
        }
        else
        {
            _ownsCurrentDenoiser = _options.DisposeDenoiserOnStop || activeDenoiser is PassthroughDenoiser;
        }

        var isPassthrough = activeDenoiser is PassthroughDenoiser;
        _metrics.IsDenoiserLoaded = !isPassthrough;
        var modelRate = activeDenoiser.SampleRate;
        var frameSize = activeDenoiser.FrameShiftInSamples;
        var wasDenoiseActive = _dspSettings.DenoiseEnabled && _dspSettings.DenoiseStrength > 0.001f;
        var wasBoostActive = _dspSettings.VoiceBoostEnabled && _dspSettings.VoiceBoost > 0.001f;
        var lastBoostLevel = wasBoostActive ? _dspSettings.VoiceBoost : 0.0f;
        var wasSleeping = _dspSettings.SleepNoCallApp && !_dspSettings.ForceWakeForTest;
        var wasHoldRaw = _dspSettings.HoldRawBypass;
        var lastEqGen = _dspSettings.EqGeneration;
        _dspSettings.GetGraphicEqGains(out var lastEq0, out var lastEq1, out var lastEq2, out var lastEq3, out var lastEq4);
        var wasStereoBypass = _useStereoCapture && (wasSleeping || wasHoldRaw || isPassthrough || !wasDenoiseActive);
        var activeToneRate = wasStereoBypass ? _captureSampleRate : modelRate;
        _metrics.IsSleeping = wasSleeping;
        var awaitingFirstWetFrame = false;

        ConfigureForModel(
            activeDenoiser,
            activeToneRate,
            dcBlocker,
            dcBlockerR,
            hpf,
            hpfR,
            fifo,
            dryDelay,
            dryAlignedRing,
            clarityChain,
            crossfader,
            overloadDetector,
            packetConcealer,
            silenceIdleGate);

        // Pre-allocated worker scratch arrays sized for up to 6x resampling (e.g., 8 kHz <-> 48 kHz)
        var maxInputChunk = Math.Max(1024, _captureSampleRate / 20);
        var maxModelChunk = Math.Max(4096, (maxInputChunk * 6) + 512);
        var maxFrame = 4096;
        var maxRenderChunk = Math.Max(4096, (maxFrame * 6) + 512);

        var inputScratch = new float[_useStereoCapture ? maxInputChunk * 2 : maxInputChunk];
        var inLeftScratch = _useStereoCapture ? new float[maxInputChunk] : [];
        var inRightScratch = _useStereoCapture ? new float[maxInputChunk] : [];
        var modelInScratch = new float[maxModelChunk];
        var modelInRightScratch = _useStereoCapture ? new float[maxModelChunk] : [];
        var stereoWorkScratch = _useStereoCapture ? new float[maxModelChunk * 2] : [];
        var frameScratch = new float[maxFrame];
        var dryDelayedScratch = new float[maxFrame];
        var dryAlignedScratch = new float[maxFrame * 4];
        var wetScratch = new float[maxFrame * 4];
        var resampledMono = new float[maxRenderChunk];
        var resampledRight = _useStereoCapture ? new float[maxRenderChunk] : [];
        var interleavedOut = new float[maxRenderChunk * _renderChannels];

        var sw = Stopwatch.StartNew();
        var lastTimestamp = sw.Elapsed.TotalSeconds;
        var highCaptureThreshold = (int)(captureRing.Capacity * 0.85);
        var targetCaptureReset = (int)(captureRing.Capacity * 0.25);

        try
        {
            while (!_stopRequested)
            {
                // Service pending live model swap safely off the WASAPI callbacks
                var swap = Interlocked.Exchange(ref _pendingSwap, null);
                if (swap is not null)
                {
                    var oldDenoiser = activeDenoiser;
                    activeDenoiser = swap.NewDenoiser;
                    isPassthrough = activeDenoiser is PassthroughDenoiser;
                    _metrics.IsDenoiserLoaded = !isPassthrough;
                    modelRate = activeDenoiser.SampleRate;
                    frameSize = activeDenoiser.FrameShiftInSamples;

                    wasDenoiseActive = _dspSettings.DenoiseEnabled && _dspSettings.DenoiseStrength > 0.001f;
                    wasBoostActive = _dspSettings.VoiceBoostEnabled && _dspSettings.VoiceBoost > 0.001f;
                    lastBoostLevel = wasBoostActive ? _dspSettings.VoiceBoost : 0.0f;
                    wasSleeping = _dspSettings.SleepNoCallApp && !_dspSettings.ForceWakeForTest;
                    wasHoldRaw = _dspSettings.HoldRawBypass;
                    wasStereoBypass = _useStereoCapture && (wasSleeping || wasHoldRaw || isPassthrough || !wasDenoiseActive);
                    activeToneRate = wasStereoBypass ? _captureSampleRate : modelRate;

                    inputResampler.Reset();
                    inputResamplerR.Reset();
                    outputResampler.Reset();
                    outputResamplerR.Reset();
                    ConfigureForModel(
                        activeDenoiser,
                        activeToneRate,
                        dcBlocker,
                        dcBlockerR,
                        hpf,
                        hpfR,
                        fifo,
                        dryDelay,
                        dryAlignedRing,
                        clarityChain,
                        crossfader,
                        overloadDetector,
                        packetConcealer,
                        silenceIdleGate);
                    crossfader.TriggerFadeIn();
                    modeFader.TriggerBridge(14.0);
                    _metrics.IsSleeping = wasSleeping;
                    if (wasSleeping || isPassthrough || !wasDenoiseActive)
                    {
                        _metrics.CurrentRtf = 0f;
                        _metrics.RtfP90 = 0f;
                        _metrics.IsCpuOverloaded = false;
                    }

                    awaitingFirstWetFrame = false;

                    _ownsCurrentDenoiser = _options.DisposeDenoiserOnStop || isPassthrough;
                    swap.Completed.TrySetResult((oldDenoiser, true));
                }

                if (captureRing.AvailableToRead == 0)
                {
                    _dataSignal.WaitOne(5);
                    if (_stopRequested)
                    {
                        break;
                    }
                }

                // Safety-net slip if an OS stall caused capture backlog to balloon (with 3 ms fade-out/in dip)
                var available = captureRing.AvailableToRead;
                if (available > highCaptureThreshold)
                {
                    var discardCount = available - targetCaptureReset;
                    if (_useStereoCapture)
                    {
                        discardCount &= ~1;
                    }

                    if (discardCount > 0)
                    {
                        captureRing.Discard(discardCount);
                        modeFader.TriggerDip(3.0);
                    }

                    available = captureRing.AvailableToRead;
                }

                while (available > 0 && !_stopRequested && Volatile.Read(ref _pendingSwap) is null)
                {
                    var t0 = sw.Elapsed.TotalSeconds;
                    var dt = Math.Clamp(t0 - lastTimestamp, 0.0, 0.1);
                    lastTimestamp = t0;

                    var toRead = Math.Min(available, inputScratch.Length);
                    if (_useStereoCapture)
                    {
                        toRead &= ~1;
                        if (toRead <= 0)
                        {
                            break;
                        }
                    }

                    var read = captureRing.Read(inputScratch.AsSpan(0, toRead));
                    if (read <= 0)
                    {
                        break;
                    }

                    var sleeping = _dspSettings.SleepNoCallApp && !_dspSettings.ForceWakeForTest;
                    var holdRaw = _dspSettings.HoldRawBypass;
                    var denoiseStrength = _dspSettings.DenoiseStrength;
                    var denoiseActive = _dspSettings.DenoiseEnabled && denoiseStrength > 0.001f;
                    var boostActive = _dspSettings.VoiceBoostEnabled && _dspSettings.VoiceBoost > 0.001f;
                    var effectiveBoost = boostActive ? _dspSettings.VoiceBoost : 0.0f;

                    var eqGen = _dspSettings.EqGeneration;
                    if (eqGen != lastEqGen)
                    {
                        lastEqGen = eqGen;
                        _dspSettings.GetGraphicEqGains(out var g0, out var g1, out var g2, out var g3, out var g4);
                        var maxEqDelta = MathF.Max(
                            MathF.Max(MathF.Abs(g0 - lastEq0), MathF.Abs(g1 - lastEq1)),
                            MathF.Max(MathF.Max(MathF.Abs(g2 - lastEq2), MathF.Abs(g3 - lastEq3)), MathF.Abs(g4 - lastEq4)));
                        clarityChain.SetGraphicEqGains(g0, g1, g2, g3, g4);
                        lastEq0 = g0;
                        lastEq1 = g1;
                        lastEq2 = g2;
                        lastEq3 = g3;
                        lastEq4 = g4;
                        if (maxEqDelta >= 1.0f && !holdRaw && !sleeping)
                        {
                            modeFader.TriggerBridge(12.0);
                        }
                    }

                    if (holdRaw != wasHoldRaw)
                    {
                        wasHoldRaw = holdRaw;
                        modeFader.TriggerBridge(12.0);
                        if (holdRaw)
                        {
                            _metrics.CurrentRtf = 0f;
                            _metrics.RtfP90 = 0f;
                            _metrics.IsCpuOverloaded = false;
                        }
                    }

                    // Single-reset sleep transition (P1-4): reset tone/filter states ONCE when entering sleep,
                    // never twice on wake. Bridge output smoothly across sleep <-> wake.
                    if (sleeping != wasSleeping)
                    {
                        wasSleeping = sleeping;
                        _metrics.IsSleeping = sleeping;
                        fifo.Clear();
                        silenceIdleGate.Reset();
                        dryDelay.Reset();
                        dryAlignedRing.Clear();
                        overloadDetector.Reset(_metrics.RenderUnderruns);
                        _metrics.CurrentRtf = 0f;
                        _metrics.RtfP90 = 0f;
                        _metrics.IsCpuOverloaded = false;
                        modeFader.TriggerBridge(12.0);
                        if (sleeping)
                        {
                            dcBlocker.Reset();
                            dcBlockerR.Reset();
                            hpf.Reset();
                            hpfR.Reset();
                            clarityChain.Reset();
                            awaitingFirstWetFrame = false;
                        }
                        else if (!isPassthrough && denoiseActive)
                        {
                            activeDenoiser.Reset();
                            awaitingFirstWetFrame = true;
                        }
                        else
                        {
                            awaitingFirstWetFrame = false;
                        }

                        wasDenoiseActive = denoiseActive;
                    }

                    if (!sleeping && !holdRaw)
                    {
                        if (denoiseActive != wasDenoiseActive)
                        {
                            wasDenoiseActive = denoiseActive;
                            fifo.Clear();
                            silenceIdleGate.Reset();
                            modeFader.TriggerBridge(12.0);
                            if (denoiseActive && !isPassthrough)
                            {
                                activeDenoiser.Reset();
                                dryDelay.Reset();
                                dryAlignedRing.Clear();
                                awaitingFirstWetFrame = true;
                            }
                            else
                            {
                                awaitingFirstWetFrame = false;
                                _metrics.CurrentRtf = 0f;
                                _metrics.RtfP90 = 0f;
                                overloadDetector.Reset(_metrics.RenderUnderruns);
                                _metrics.IsCpuOverloaded = false;
                            }
                        }

                        if (boostActive != wasBoostActive || MathF.Abs(effectiveBoost - lastBoostLevel) > 0.15f)
                        {
                            modeFader.TriggerBridge(12.0);
                        }

                        wasBoostActive = boostActive;
                        lastBoostLevel = effectiveBoost;
                    }

                    var useStereoNow = _useStereoCapture && (sleeping || holdRaw || isPassthrough || !denoiseActive);
                    if (useStereoNow != wasStereoBypass)
                    {
                        wasStereoBypass = useStereoNow;
                        inputResampler.Reset();
                        inputResamplerR.Reset();
                        outputResampler.Reset();
                        outputResamplerR.Reset();
                        modeFader.TriggerBridge(12.0);
                    }

                    var desiredToneRate = useStereoNow ? _captureSampleRate : modelRate;
                    if (desiredToneRate != activeToneRate)
                    {
                        activeToneRate = desiredToneRate;
                        dcBlocker.Configure(activeToneRate, cutoffHz: 15.0);
                        dcBlockerR.Configure(activeToneRate, cutoffHz: 15.0);
                        hpf.ConfigureHighPass(activeToneRate, _options.HpfCutoffHz);
                        hpf.Reset();
                        hpfR.ConfigureHighPass(activeToneRate, _options.HpfCutoffHz);
                        hpfR.Reset();
                        clarityChain.Configure(activeToneRate, effectiveBoost, includeInternalHpf: false, isInbound: _options.IsInbound);
                        clarityChain.SetGraphicEqGains(lastEq0, lastEq1, lastEq2, lastEq3, lastEq4);
                        outputResampler.Reset();
                        outputResamplerR.Reset();
                        modeFader.TriggerBridge(12.0);
                    }

                    if (useStereoNow)
                    {
                        // P0-1: Full independent L/R stereo preservation on 2-ch Inbound (Speaker Boost / Noise Removal OFF / Hold RAW)
                        var stereoFrames = ChannelTools.DeinterleaveStereo(inputScratch.AsSpan(0, read), inLeftScratch, inRightScratch);
                        if (stereoFrames > 0)
                        {
                            var inL = inLeftScratch.AsSpan(0, stereoFrames);
                            var inR = inRightScratch.AsSpan(0, stereoFrames);
                            var lCount = inputResampler.Process(inL, modelInScratch, _captureSampleRate, _captureSampleRate, driftSkew: 0.0, out _);
                            var rCount = inputResamplerR.Process(inR, modelInRightScratch, _captureSampleRate, _captureSampleRate, driftSkew: 0.0, out _);
                            var count = Math.Min(lCount, rCount);

                            if (count > 0)
                            {
                                var leftSpan = modelInScratch.AsSpan(0, count);
                                var rightSpan = modelInRightScratch.AsSpan(0, count);
                                if (sleeping || holdRaw)
                                {
                                    if (sleeping)
                                    {
                                        _metrics.IncrementIdleSkippedFrames();
                                    }

                                    _metrics.CurrentRtf = 0f;
                                    _metrics.RtfP90 = 0f;
                                    _metrics.IsCpuOverloaded = false;
                                }
                                else
                                {
                                    _metrics.CurrentRtf = 0f;
                                    _metrics.RtfP90 = 0f;
                                    _metrics.IsCpuOverloaded = false;

                                    if (_dspSettings.EnableHpf)
                                    {
                                        dcBlocker.ProcessInPlace(leftSpan);
                                        dcBlockerR.ProcessInPlace(rightSpan);
                                        hpf.ProcessInPlace(leftSpan);
                                        hpfR.ProcessInPlace(rightSpan);
                                    }

                                    var interLen = ChannelTools.InterleaveStereo(leftSpan, rightSpan, stereoWorkScratch);
                                    clarityChain.ProcessInterleavedStereoInPlace(stereoWorkScratch.AsSpan(0, interLen), effectiveBoost);
                                    _ = ChannelTools.DeinterleaveStereo(stereoWorkScratch.AsSpan(0, interLen), leftSpan, rightSpan);
                                }

                                var skew = drift.Update(renderRing.FillRatio, dt);
                                EmitStereoToRender(
                                    leftSpan,
                                    rightSpan,
                                    _captureSampleRate,
                                    skew,
                                    outputResampler,
                                    outputResamplerR,
                                    resampledMono,
                                    resampledRight,
                                    interleavedOut,
                                    modeFader,
                                    renderRing);
                            }
                        }

                        var t1Stereo = sw.Elapsed.TotalSeconds;
                        _metrics.LastProcessingMs = (float)((t1Stereo - t0) * 1000.0);
                        _metrics.CaptureFillRatio = (float)captureRing.FillRatio;
                        _metrics.RenderFillRatio = (float)renderRing.FillRatio;
                        _metrics.DriftSkewPpm = (float)(drift.CurrentSkew * 1_000_000.0);
                        available = captureRing.AvailableToRead;
                        continue;
                    }

                    // Mono pipeline path (Outbound mic OR Inbound Call Clean single mono ONNX pass)
                    ReadOnlySpan<float> inSpan;
                    if (_useStereoCapture)
                    {
                        var stereoFrames = ChannelTools.DeinterleaveStereo(inputScratch.AsSpan(0, read), inLeftScratch, inRightScratch);
                        var monoFrames = ChannelTools.DownmixStereoToMono(
                            inLeftScratch.AsSpan(0, stereoFrames),
                            inRightScratch.AsSpan(0, stereoFrames),
                            inputScratch.AsSpan(0, stereoFrames));
                        inSpan = inputScratch.AsSpan(0, monoFrames);
                    }
                    else
                    {
                        inSpan = inputScratch.AsSpan(0, read);
                    }

                    var modelInCount = inputResampler.Process(
                        inSpan,
                        modelInScratch,
                        _captureSampleRate,
                        modelRate,
                        driftSkew: 0.0,
                        out _);

                    if (modelInCount > 0)
                    {
                        var modelIn = modelInScratch.AsSpan(0, modelInCount);
                        if (sleeping || holdRaw)
                        {
                            // Standby or Hold-for-RAW bypass: skip 100% of ONNX inference & DSP
                            // while keeping WASAPI streams, warm model, and RAW input meter alive.
                            if (sleeping)
                            {
                                _metrics.IncrementIdleSkippedFrames();
                            }

                            _metrics.CurrentRtf = 0f;
                            _metrics.RtfP90 = 0f;
                            _metrics.IsCpuOverloaded = false;

                            var sleepSkew = drift.Update(renderRing.FillRatio, dt);
                            EmitToRender(modelIn, modelRate, sleepSkew, outputResampler, resampledMono, interleavedOut, modeFader, renderRing);
                        }
                        else
                        {
                            // Skip PacketDropConcealer on 48 kHz Inbound (music/games) to avoid +4 ms latency
                            // and false buzz on crisp silence cuts; keep active on Outbound mics & <=16 kHz Inbound.
                            if (ShouldEnablePacketDropConcealer(_options.IsInbound, modelRate))
                            {
                                packetConcealer.ProcessInPlace(modelIn);
                            }

                            // True zero-inference dry bypass when AI Denoise is OFF OR DenoiseStrength == 0% OR session unloaded
                            if (isPassthrough || !denoiseActive)
                            {
                                _metrics.CurrentRtf = 0f;
                                _metrics.RtfP90 = 0f;
                                _metrics.IsCpuOverloaded = false;

                                if (_dspSettings.EnableHpf)
                                {
                                    dcBlocker.ProcessInPlace(modelIn);
                                    hpf.ProcessInPlace(modelIn);
                                }

                                clarityChain.ProcessInPlace(modelIn, effectiveBoost);

                                var skew = drift.Update(renderRing.FillRatio, dt);
                                EmitToRender(modelIn, modelRate, skew, outputResampler, resampledMono, interleavedOut, modeFader, renderRing);
                            }
                            else
                            {
                                // Feed unmodified broadband audio to ONNX denoiser (matching training data)
                                fifo.Push(modelIn);
                                var frameBuf = frameScratch.AsSpan(0, Math.Min(frameSize, frameScratch.Length));
                                var hopDurationSec = (double)frameBuf.Length / modelRate;

                                while (fifo.TryPopFrame(frameBuf) && !_stopRequested)
                                {
                                    // Always feed delayed dry signal sample-for-sample so withheld initial
                                    // frames and silence idle-skip transitions stay lag-aligned to the exact sample.
                                    dryDelay.ProcessBlock(frameBuf, dryDelayedScratch.AsSpan(0, frameBuf.Length));
                                    _ = dryAlignedRing.Write(dryDelayedScratch.AsSpan(0, frameBuf.Length));

                                    if (!silenceIdleGate.ShouldRunInference(frameBuf, hopDurationSec, out var wokeFromLongIdle))
                                    {
                                        // Silence idle-skip: 0% ONNX CPU while < -65 dBFS sustained >= 280 ms.
                                        // Drain aligned delayed dry silence cleanly so ring buffer & drift stay exact.
                                        _metrics.IncrementIdleSkippedFrames();
                                        var idleRead = dryAlignedRing.Read(dryAlignedScratch.AsSpan(0, frameBuf.Length));
                                        if (idleRead > 0)
                                        {
                                            var idleSpan = dryAlignedScratch.AsSpan(0, idleRead);
                                            if (_dspSettings.EnableHpf)
                                            {
                                                dcBlocker.ProcessInPlace(idleSpan);
                                                hpf.ProcessInPlace(idleSpan);
                                            }

                                            clarityChain.ProcessInPlace(idleSpan, effectiveBoost);
                                            var idleSkew = drift.Update(renderRing.FillRatio, hopDurationSec);
                                            EmitToRender(idleSpan, modelRate, idleSkew, outputResampler, resampledMono, interleavedOut, modeFader, renderRing);
                                        }

                                        // Feed idle tick so rolling median/p90 RTF decay to 0.00x and High CPU clears promptly.
                                        var idleOverloaded = overloadDetector.RecordIdle(hopDurationSec, _metrics.RenderUnderruns);
                                        _metrics.CurrentRtf = (float)overloadDetector.LastWindowMedianRtf;
                                        _metrics.RtfP90 = (float)overloadDetector.LastWindowP90Rtf;
                                        _metrics.IsCpuOverloaded = idleOverloaded;
                                        continue;
                                    }

                                    if (wokeFromLongIdle)
                                    {
                                        activeDenoiser.Reset();
                                        awaitingFirstWetFrame = true;
                                    }

                                    var hopT0 = sw.Elapsed.TotalSeconds;
                                    var wetCount = activeDenoiser.Process(frameBuf, wetScratch);
                                    var hopProcSec = sw.Elapsed.TotalSeconds - hopT0;

                                    // Pure per-hop compute time / frame duration -> smoothed median & p90
                                    var overloaded = overloadDetector.RecordHop(hopDurationSec, hopProcSec, _metrics.RenderUnderruns);
                                    _metrics.CurrentRtf = (float)overloadDetector.LastWindowMedianRtf;
                                    _metrics.RtfP90 = (float)overloadDetector.LastWindowP90Rtf;
                                    _metrics.IsCpuOverloaded = overloaded;

                                    if (wetCount <= 0)
                                    {
                                        if (awaitingFirstWetFrame)
                                        {
                                            var warmupDry = dryAlignedScratch.AsSpan(0, frameBuf.Length);
                                            frameBuf.CopyTo(warmupDry);
                                            if (_dspSettings.EnableHpf)
                                            {
                                                dcBlocker.ProcessInPlace(warmupDry);
                                                hpf.ProcessInPlace(warmupDry);
                                            }

                                            clarityChain.ProcessInPlace(warmupDry, effectiveBoost);
                                            var warmupSkew = drift.Update(renderRing.FillRatio, hopDurationSec);
                                            EmitToRender(warmupDry, modelRate, warmupSkew, outputResampler, resampledMono, interleavedOut, modeFader, renderRing);
                                        }

                                        continue;
                                    }

                                    if (awaitingFirstWetFrame)
                                    {
                                        awaitingFirstWetFrame = false;
                                        crossfader.TriggerFadeIn();
                                    }

                                    var wetSpan = wetScratch.AsSpan(0, wetCount);
                                    var dryRead = dryAlignedRing.Read(dryAlignedScratch.AsSpan(0, wetCount));
                                    if (dryRead < wetCount)
                                    {
                                        dryAlignedScratch.AsSpan(dryRead, wetCount - dryRead).Clear();
                                    }

                                    crossfader.BlendInPlace(
                                        dryAlignedScratch.AsSpan(0, wetCount),
                                        wetSpan,
                                        denoiseStrength);

                                    if (_dspSettings.EnableHpf)
                                    {
                                        dcBlocker.ProcessInPlace(wetSpan);
                                        hpf.ProcessInPlace(wetSpan);
                                    }

                                    clarityChain.ProcessInPlace(wetSpan, effectiveBoost);

                                    var skew = drift.Update(renderRing.FillRatio, hopDurationSec);
                                    EmitToRender(wetSpan, modelRate, skew, outputResampler, resampledMono, interleavedOut, modeFader, renderRing);
                                }
                            }
                        }
                    }

                    var t1 = sw.Elapsed.TotalSeconds;
                    _metrics.LastProcessingMs = (float)((t1 - t0) * 1000.0);
                    _metrics.CaptureFillRatio = (float)captureRing.FillRatio;
                    _metrics.RenderFillRatio = (float)renderRing.FillRatio;
                    _metrics.DriftSkewPpm = (float)(drift.CurrentSkew * 1_000_000.0);

                    available = captureRing.AvailableToRead;
                }
            }
        }
        catch (Exception ex)
        {
            RaiseInvalidated(ex);
        }
        finally
        {
            _metrics.IsDenoiserLoaded = false;
            if (_ownsCurrentDenoiser || activeDenoiser is PassthroughDenoiser)
            {
                activeDenoiser.Dispose();
            }
            else
            {
                Interlocked.Exchange(ref _initialDenoiser, activeDenoiser);
            }

            currentThread.Priority = previousPriority;
        }
    }

    private void ConfigureForModel(
        IDenoiser denoiser,
        int toneSampleRate,
        DcBlocker dcBlocker,
        DcBlocker dcBlockerR,
        BiquadFilter hpf,
        BiquadFilter hpfR,
        FifoFrameAccumulator fifo,
        DelayLine dryDelay,
        SpscRingBuffer dryAlignedRing,
        VoiceClarityChain clarityChain,
        Crossfader crossfader,
        OverloadDetector overloadDetector,
        PacketDropConcealer packetConcealer,
        SilenceIdleGate silenceIdleGate)
    {
        var modelRate = denoiser.SampleRate;
        var frameSize = Math.Clamp(denoiser.FrameShiftInSamples, 1, 4096);

        packetConcealer.Configure(modelRate);
        silenceIdleGate.Reset();
        dcBlocker.Configure(toneSampleRate, cutoffHz: 15.0);
        dcBlockerR.Configure(toneSampleRate, cutoffHz: 15.0);
        hpf.ConfigureHighPass(toneSampleRate, _options.HpfCutoffHz);
        hpf.Reset();
        hpfR.ConfigureHighPass(toneSampleRate, _options.HpfCutoffHz);
        hpfR.Reset();
        fifo.Clear();
        fifo.SetFrameSize(frameSize);
        dryDelay.Reset();
        dryDelay.SetDelay(denoiser.AlgorithmicDelaySamples);
        dryAlignedRing.Clear();
        // AudioPipeline runs the 78 Hz Butterworth HPF once after the denoiser; disable the internal
        // HPF inside VoiceClarityChain to prevent double-filtering (24 dB/oct).
        clarityChain.Configure(
            toneSampleRate,
            _dspSettings.VoiceBoostEnabled ? _dspSettings.VoiceBoost : 0.0f,
            includeInternalHpf: false,
            isInbound: _options.IsInbound);
        _dspSettings.GetGraphicEqGains(out var eq0, out var eq1, out var eq2, out var eq3, out var eq4);
        clarityChain.SetGraphicEqGains(eq0, eq1, eq2, eq3, eq4);
        clarityChain.Reset();
        crossfader.Configure(modelRate, 10.0);
        crossfader.SnapTo(true);
        overloadDetector.Reset(_metrics.RenderUnderruns);

        _metrics.ActiveModelSampleRate = modelRate;
        _metrics.AlgorithmicDelaySamples = denoiser.AlgorithmicDelaySamples;
        _metrics.LimiterLookaheadMs = (float)clarityChain.LookaheadMs;
    }

    private void EmitToRender(
        ReadOnlySpan<float> monoAtModelRate,
        int modelRate,
        double skew,
        StreamingResampler outputResampler,
        float[] resampledMono,
        float[] interleavedOut,
        ModeTransitionFader modeFader,
        SpscRingBuffer renderRing)
    {
        var resampledCount = outputResampler.Process(
            monoAtModelRate,
            resampledMono,
            modelRate,
            _renderSampleRate,
            skew,
            out _);

        if (resampledCount <= 0)
        {
            return;
        }

        var outMono = resampledMono.AsSpan(0, resampledCount);
        Volatile.Read(ref _micTestBuffer)?.WriteCleaned(outMono);
        var interleavedCount = ChannelTools.ExpandMonoToChannels(
            outMono,
            _renderChannels,
            interleavedOut);

        var outSpan = interleavedOut.AsSpan(0, interleavedCount);
        modeFader.ApplyInterleavedInPlace(outSpan, _renderChannels);
        _metrics.OutputPeakDb = ChannelTools.ComputePeakDb(outSpan);

        var written = renderRing.Write(outSpan);
        if (written < interleavedCount)
        {
            _metrics.IncrementRenderOverflows();
        }

        _metrics.AddFramesProcessed(resampledCount);
    }

    private void EmitStereoToRender(
        ReadOnlySpan<float> leftAtRate,
        ReadOnlySpan<float> rightAtRate,
        int inputRate,
        double skew,
        StreamingResampler outputResamplerL,
        StreamingResampler outputResamplerR,
        float[] resampledLeft,
        float[] resampledRight,
        float[] interleavedOut,
        ModeTransitionFader modeFader,
        SpscRingBuffer renderRing)
    {
        var lCount = outputResamplerL.Process(leftAtRate, resampledLeft, inputRate, _renderSampleRate, skew, out _);
        var rCount = outputResamplerR.Process(rightAtRate, resampledRight, inputRate, _renderSampleRate, skew, out _);
        var frames = Math.Min(lCount, rCount);
        if (frames <= 0)
        {
            return;
        }

        var interleavedCount = ChannelTools.ExpandStereoToChannels(
            resampledLeft.AsSpan(0, frames),
            resampledRight.AsSpan(0, frames),
            _renderChannels,
            interleavedOut);

        var outSpan = interleavedOut.AsSpan(0, interleavedCount);
        modeFader.ApplyInterleavedInPlace(outSpan, _renderChannels);
        _metrics.OutputPeakDb = ChannelTools.ComputePeakDb(outSpan);

        var written = renderRing.Write(outSpan);
        if (written < interleavedCount)
        {
            _metrics.IncrementRenderOverflows();
        }

        _metrics.AddFramesProcessed(frames);
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (!_stopRequested && e.Exception is not null)
        {
            RaiseInvalidated(e.Exception);
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (!_stopRequested && e.Exception is not null)
        {
            RaiseInvalidated(e.Exception);
        }
    }

    private void RaiseInvalidated(Exception ex)
    {
        if (Interlocked.Exchange(ref _invalidatedRaised, 1) != 0)
        {
            return;
        }

        var hr = ex is COMException com ? com.HResult : Marshal.GetHRForException(ex);
        Invalidated?.Invoke(this, new PipelineInvalidatedEventArgs(_options.Name, hr, ex));
    }

    private async Task StopAndReleaseAsync()
    {
        _stopRequested = true;
        _metrics.IsRunning = false;
        _dataSignal.Set();

        var pending = Interlocked.Exchange(ref _pendingSwap, null);
        pending?.Completed.TrySetResult((null, false));

        if (_recorder is not null)
        {
            _recorder.DataAvailable -= OnCaptureDataAvailable;
            _recorder.RecordingStopped -= OnCaptureStopped;
            try { _recorder.StopRecording(); } catch { /* ignore teardown races */ }
        }

        if (_player is not null)
        {
            _player.PlaybackStopped -= OnPlaybackStopped;
            try { _player.Stop(); } catch { /* ignore teardown races */ }
        }

        if (_workerTask is not null)
        {
            try
            {
                await _workerTask.ConfigureAwait(false);
            }
            catch
            {
                // Reported via Invalidated handler if triggered during active run.
            }

            _workerTask = null;
        }

        if (_options.DisposeDenoiserOnStop)
        {
            var leftover = Interlocked.Exchange(ref _initialDenoiser, null);
            leftover?.Dispose();
        }

        _metrics.IsDenoiserLoaded = false;
        _metrics.IsSleeping = false;

        if (_recorder is not null)
        {
            try { await _recorder.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            _recorder = null;
        }

        if (_player is not null)
        {
            try { await _player.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            _player = null;
        }

        _captureDevice?.Dispose();
        _captureDevice = null;
        _renderDevice?.Dispose();
        _renderDevice = null;
        _renderProvider = null;
        _captureRing = null;
        _renderRing = null;
    }

    private sealed class SwapRequest(IDenoiser newDenoiser)
    {
        public IDenoiser NewDenoiser { get; } = newDenoiser;

        public TaskCompletionSource<(IDenoiser? Previous, bool Accepted)> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
