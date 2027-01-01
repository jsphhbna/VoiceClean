namespace VoiceClean.Core.Abstractions;

/// <summary>
/// Reserved v1 no-op seam for future speaker-mode Acoustic Echo Cancellation (e.g., WebRTC AEC3).
/// Always bypassed when output is headphones or Bluetooth.
/// </summary>
public interface IEchoCanceller : IDisposable
{
    bool IsEnabled { get; }

    void ProcessRenderReference(ReadOnlySpan<float> renderMono, int sampleRate);

    void ProcessCapture(Span<float> captureMono, int sampleRate);

    void Reset();
}
