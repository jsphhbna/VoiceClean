using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Denoising;

/// <summary>
/// Zero-delay identity denoiser used for bypass mode and passthrough testing.
/// </summary>
public sealed class PassthroughDenoiser : IDenoiser
{
    public PassthroughDenoiser(int sampleRate = 48_000, int frameShiftInSamples = 480)
    {
        SampleRate = Math.Max(1000, sampleRate);
        FrameShiftInSamples = Math.Max(1, frameShiftInSamples);
    }

    public string ModelName => "Passthrough";

    public PerformanceTier? Tier => null;

    public int SampleRate { get; }

    public int FrameShiftInSamples { get; }

    public int AlgorithmicDelaySamples => 0;

    public int Process(ReadOnlySpan<float> inputFrame, Span<float> outputBuffer)
    {
        var count = Math.Min(inputFrame.Length, outputBuffer.Length);
        inputFrame[..count].CopyTo(outputBuffer[..count]);
        return count;
    }

    public int Flush(Span<float> outputBuffer) => 0;

    public void Reset()
    {
    }

    public void Dispose()
    {
    }
}
