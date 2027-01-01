using System.Threading;

namespace VoiceClean.Core.State;

/// <summary>
/// Lock-free atomic telemetry written by audio worker/callbacks and polled by the UI timer.
/// </summary>
public sealed class PipelineMetrics
{
    private float _inputPeakDb = -120f;
    private float _outputPeakDb = -120f;
    private float _lastProcessingMs;
    private float _captureFillRatio;
    private float _renderFillRatio;
    private float _driftSkewPpm;
    private long _captureOverflows;
    private long _captureDiscontinuities;
    private long _renderUnderruns;
    private long _renderOverflows;
    private long _framesProcessed;
    private int _captureSampleRate;
    private int _renderSampleRate;
    private int _activeModelSampleRate;
    private int _algorithmicDelaySamples;
    private float _limiterLookaheadMs;
    private float _currentRtf;
    private float _rtfP90;
    private long _idleSkippedFrames;
    private int _isCpuOverloaded;
    private int _isSleeping;
    private int _isDenoiserLoaded;
    private int _isRunning;

    public float InputPeakDb
    {
        get => Volatile.Read(ref _inputPeakDb);
        set => Volatile.Write(ref _inputPeakDb, value);
    }

    public float OutputPeakDb
    {
        get => Volatile.Read(ref _outputPeakDb);
        set => Volatile.Write(ref _outputPeakDb, value);
    }

    public float LastProcessingMs
    {
        get => Volatile.Read(ref _lastProcessingMs);
        set => Volatile.Write(ref _lastProcessingMs, value);
    }

    public float CaptureFillRatio
    {
        get => Volatile.Read(ref _captureFillRatio);
        set => Volatile.Write(ref _captureFillRatio, value);
    }

    public float RenderFillRatio
    {
        get => Volatile.Read(ref _renderFillRatio);
        set => Volatile.Write(ref _renderFillRatio, value);
    }

    public float DriftSkewPpm
    {
        get => Volatile.Read(ref _driftSkewPpm);
        set => Volatile.Write(ref _driftSkewPpm, value);
    }

    public long CaptureOverflows => Interlocked.Read(ref _captureOverflows);

    public long CaptureDiscontinuities => Interlocked.Read(ref _captureDiscontinuities);

    public long RenderUnderruns => Interlocked.Read(ref _renderUnderruns);

    public long RenderOverflows => Interlocked.Read(ref _renderOverflows);

    public long FramesProcessed => Interlocked.Read(ref _framesProcessed);

    public int CaptureSampleRate
    {
        get => Volatile.Read(ref _captureSampleRate);
        set => Volatile.Write(ref _captureSampleRate, value);
    }

    public int RenderSampleRate
    {
        get => Volatile.Read(ref _renderSampleRate);
        set => Volatile.Write(ref _renderSampleRate, value);
    }

    public int ActiveModelSampleRate
    {
        get => Volatile.Read(ref _activeModelSampleRate);
        set => Volatile.Write(ref _activeModelSampleRate, value);
    }

    public int AlgorithmicDelaySamples
    {
        get => Volatile.Read(ref _algorithmicDelaySamples);
        set => Volatile.Write(ref _algorithmicDelaySamples, value);
    }

    public float LimiterLookaheadMs
    {
        get => Volatile.Read(ref _limiterLookaheadMs);
        set => Volatile.Write(ref _limiterLookaheadMs, value);
    }

    public float CurrentRtf
    {
        get => Volatile.Read(ref _currentRtf);
        set => Volatile.Write(ref _currentRtf, value);
    }

    public float RtfP90
    {
        get => Volatile.Read(ref _rtfP90);
        set => Volatile.Write(ref _rtfP90, value);
    }

    public long IdleSkippedFrames => Interlocked.Read(ref _idleSkippedFrames);

    public bool IsCpuOverloaded
    {
        get => Volatile.Read(ref _isCpuOverloaded) != 0;
        set => Volatile.Write(ref _isCpuOverloaded, value ? 1 : 0);
    }

    public bool IsSleeping
    {
        get => Volatile.Read(ref _isSleeping) != 0;
        set => Volatile.Write(ref _isSleeping, value ? 1 : 0);
    }

    public bool IsDenoiserLoaded
    {
        get => Volatile.Read(ref _isDenoiserLoaded) != 0;
        set => Volatile.Write(ref _isDenoiserLoaded, value ? 1 : 0);
    }

    public bool IsRunning
    {
        get => Volatile.Read(ref _isRunning) != 0;
        set => Volatile.Write(ref _isRunning, value ? 1 : 0);
    }

    public void IncrementCaptureOverflows() => Interlocked.Increment(ref _captureOverflows);

    public void IncrementCaptureDiscontinuities() => Interlocked.Increment(ref _captureDiscontinuities);

    public void IncrementRenderUnderruns() => Interlocked.Increment(ref _renderUnderruns);

    public void IncrementRenderOverflows() => Interlocked.Increment(ref _renderOverflows);

    public void AddFramesProcessed(long count) => Interlocked.Add(ref _framesProcessed, count);

    public void IncrementIdleSkippedFrames() => Interlocked.Increment(ref _idleSkippedFrames);

    public void Reset()
    {
        InputPeakDb = -120f;
        OutputPeakDb = -120f;
        LastProcessingMs = 0f;
        CaptureFillRatio = 0f;
        RenderFillRatio = 0f;
        DriftSkewPpm = 0f;
        CurrentRtf = 0f;
        RtfP90 = 0f;
        IsCpuOverloaded = false;
        IsSleeping = false;
        IsDenoiserLoaded = false;
        Interlocked.Exchange(ref _captureOverflows, 0);
        Interlocked.Exchange(ref _captureDiscontinuities, 0);
        Interlocked.Exchange(ref _renderUnderruns, 0);
        Interlocked.Exchange(ref _renderOverflows, 0);
        Interlocked.Exchange(ref _framesProcessed, 0);
        Interlocked.Exchange(ref _idleSkippedFrames, 0);
    }
}
