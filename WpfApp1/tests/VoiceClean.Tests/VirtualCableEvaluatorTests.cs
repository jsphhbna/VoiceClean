using VoiceClean.Core.Routing;
using Xunit;

namespace VoiceClean.Tests;

public sealed class VirtualCableEvaluatorTests
{
    private static EndpointFormatInfo Endpoint(string name, EndpointFlow flow, int rate = 48_000, int bits = 24) =>
        new($"id-{name}", name, flow, rate, 2, bits, null);

    [Fact]
    public void Evaluate_ReturnsMissingBoth_WhenNoVirtualCablesInstalled()
    {
        var result = VirtualCableEvaluator.Evaluate([
            Endpoint("Speakers (Realtek High Definition Audio)", EndpointFlow.Render),
            Endpoint("Microphone (Realtek High Definition Audio)", EndpointFlow.Capture),
        ]);

        Assert.Equal(VirtualCableStatus.MissingBoth, result.Status);
    }

    [Fact]
    public void Evaluate_ReturnsMissingHiFi_WhenOnlyVbCableInstalled()
    {
        var result = VirtualCableEvaluator.Evaluate([
            Endpoint("CABLE Input (VB-Audio Virtual Cable)", EndpointFlow.Render),
            Endpoint("CABLE Output (VB-Audio Virtual Cable)", EndpointFlow.Capture),
        ]);

        Assert.Equal(VirtualCableStatus.MissingHiFiCable, result.Status);
    }

    [Fact]
    public void Evaluate_ReturnsSampleRateMismatch_WhenEitherHiFiSideNot48kHz()
    {
        var result = VirtualCableEvaluator.Evaluate([
            Endpoint("CABLE Input (VB-Audio Virtual Cable)", EndpointFlow.Render),
            Endpoint("CABLE Output (VB-Audio Virtual Cable)", EndpointFlow.Capture),
            Endpoint("Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render, rate: 48_000),
            Endpoint("Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)", EndpointFlow.Capture, rate: 44_100),
        ]);

        Assert.Equal(VirtualCableStatus.HiFiCableSampleRateMismatch, result.Status);
    }

    [Fact]
    public void Evaluate_ReturnsBitDepthMismatch_WhenHiFiBitDepthsDiffer()
    {
        var result = VirtualCableEvaluator.Evaluate([
            Endpoint("CABLE Input (VB-Audio Virtual Cable)", EndpointFlow.Render),
            Endpoint("CABLE Output (VB-Audio Virtual Cable)", EndpointFlow.Capture),
            Endpoint("Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render, rate: 48_000, bits: 24),
            Endpoint("Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)", EndpointFlow.Capture, rate: 48_000, bits: 16),
        ]);

        Assert.Equal(VirtualCableStatus.HiFiCableBitDepthMismatch, result.Status);
    }

    [Fact]
    public void Evaluate_ReturnsReady_WhenBothCablesPresentAndHiFiLockedTo48kHz()
    {
        var result = VirtualCableEvaluator.Evaluate([
            Endpoint("CABLE In 16ch (VB-Audio Virtual Cable)", EndpointFlow.Render, rate: 48_000, bits: 32),
            Endpoint("CABLE Input (VB-Audio Virtual Cable)", EndpointFlow.Render, rate: 48_000, bits: 32),
            Endpoint("CABLE Output (VB-Audio Virtual Cable)", EndpointFlow.Capture, rate: 48_000, bits: 32),
            Endpoint("Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", EndpointFlow.Render, rate: 48_000, bits: 32),
            Endpoint("Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)", EndpointFlow.Capture, rate: 48_000, bits: 32),
        ]);

        Assert.Equal(VirtualCableStatus.Ready, result.Status);
        Assert.Equal("CABLE Input (VB-Audio Virtual Cable)", result.VbCableInput?.FriendlyName);
    }
}
