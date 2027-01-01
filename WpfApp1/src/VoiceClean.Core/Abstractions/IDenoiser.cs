using VoiceClean.Core.Routing;

namespace VoiceClean.Core.Abstractions;

/// <summary>
/// Streaming speech denoiser contract matching verified org.k2fsa.sherpa.onnx 2.0.4
/// OnlineSpeechDenoiser semantics.
/// </summary>
public interface IDenoiser : IDisposable
{
    string ModelName { get; }

    PerformanceTier? Tier { get; }

    int SampleRate { get; }

    int FrameShiftInSamples { get; }

    /// <summary>
    /// Total end-to-end sample lag between concatenated input fed to <see cref="Process"/>
    /// and concatenated output emitted (measured at load time via cross-correlation).
    /// </summary>
    int AlgorithmicDelaySamples { get; }

    /// <summary>
    /// Processes one chunk of mono float32 audio at <see cref="SampleRate"/>.
    /// Returns the number of denoised samples written into <paramref name="outputBuffer"/>.
    /// </summary>
    int Process(ReadOnlySpan<float> inputFrame, Span<float> outputBuffer);

    /// <summary>
    /// Flushes internal model buffers on stop or model swap (never during continuous live streaming).
    /// </summary>
    int Flush(Span<float> outputBuffer);

    void Reset();
}
