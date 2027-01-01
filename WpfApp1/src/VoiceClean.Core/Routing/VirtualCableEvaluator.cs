namespace VoiceClean.Core.Routing;

public enum EndpointFlow
{
    Render,
    Capture,
}

public sealed record EndpointFormatInfo(
    string Id,
    string FriendlyName,
    EndpointFlow Flow,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    string? ContainerId,
    string? InterfaceId = null);

public enum VirtualCableStatus
{
    Ready,
    MissingVbCable,
    MissingHiFiCable,
    MissingBoth,
    HiFiCableSampleRateMismatch,
    HiFiCableBitDepthMismatch,
}

public sealed record VirtualCableCheckResult(
    VirtualCableStatus Status,
    EndpointFormatInfo? VbCableInput,
    EndpointFormatInfo? VbCableOutput,
    EndpointFormatInfo? HiFiCableInput,
    EndpointFormatInfo? HiFiCableOutput,
    string Message);

/// <summary>
/// Pure validator for VB-CABLE and Hi-Fi Cable presence and 48 kHz lock.
/// Kept in Core so it is unit-testable without physical or virtual drivers installed.
/// </summary>
public static class VirtualCableEvaluator
{
    public const int RequiredHiFiSampleRate = 48_000;

    public static VirtualCableCheckResult Evaluate(IReadOnlyList<EndpointFormatInfo> activeEndpoints)
    {
        var vbInput = activeEndpoints.FirstOrDefault(e =>
            e.Flow == EndpointFlow.Render && DeviceClassification.IsVbCableInput(e.FriendlyName) && e.Channels == 2)
            ?? activeEndpoints.FirstOrDefault(e =>
                e.Flow == EndpointFlow.Render && DeviceClassification.IsVbCableInput(e.FriendlyName));
        var vbOutput = activeEndpoints.FirstOrDefault(e =>
            e.Flow == EndpointFlow.Capture && DeviceClassification.IsVbCableOutput(e.FriendlyName));

        var hiFiInput = activeEndpoints.FirstOrDefault(e =>
            e.Flow == EndpointFlow.Render && DeviceClassification.IsHiFiCableEndpoint(e.FriendlyName));
        var hiFiOutput = activeEndpoints.FirstOrDefault(e =>
            e.Flow == EndpointFlow.Capture && DeviceClassification.IsHiFiCableEndpoint(e.FriendlyName));

        var hasVb = vbInput is not null && vbOutput is not null;
        var hasHiFi = hiFiInput is not null && hiFiOutput is not null;

        if (!hasVb && !hasHiFi)
        {
            return new VirtualCableCheckResult(
                VirtualCableStatus.MissingBoth,
                vbInput,
                vbOutput,
                hiFiInput,
                hiFiOutput,
                "Missing VB-CABLE and Hi-Fi Cable. Extract each zip fully, run the x64 installer as Administrator, then reboot Windows.");
        }

        if (!hasVb)
        {
            return new VirtualCableCheckResult(
                VirtualCableStatus.MissingVbCable,
                vbInput,
                vbOutput,
                hiFiInput,
                hiFiOutput,
                "Missing VB-CABLE (CABLE Input/Output). Extract VBCABLE_Driver_Pack46.zip, run VBCABLE_Setup_x64.exe as Administrator, and reboot.");
        }

        if (!hasHiFi)
        {
            return new VirtualCableCheckResult(
                VirtualCableStatus.MissingHiFiCable,
                vbInput,
                vbOutput,
                hiFiInput,
                hiFiOutput,
                "Missing Hi-Fi Cable (Render/Capture). Extract HiFiCableAsioBridgeSetup_v1007.zip, install as Administrator, reboot, and lock both sides to 48,000 Hz.");
        }

        var hfIn = hiFiInput!;
        var hfOut = hiFiOutput!;

        if (hfIn.SampleRate != RequiredHiFiSampleRate || hfOut.SampleRate != RequiredHiFiSampleRate)
        {
            return new VirtualCableCheckResult(
                VirtualCableStatus.HiFiCableSampleRateMismatch,
                vbInput,
                vbOutput,
                hfIn,
                hfOut,
                $"Hi-Fi Cable sample-rate mismatch (Input: {hfIn.SampleRate} Hz, Output: {hfOut.SampleRate} Hz). "
                + "Hi-Fi Cable has no internal SRC: open mmsys.cpl and set both Playback -> Hi-Fi Cable Input and Recording -> Hi-Fi Cable Output to 48,000 Hz.");
        }

        if (hfIn.BitsPerSample != hfOut.BitsPerSample)
        {
            return new VirtualCableCheckResult(
                VirtualCableStatus.HiFiCableBitDepthMismatch,
                vbInput,
                vbOutput,
                hfIn,
                hfOut,
                $"Hi-Fi Cable bit-depth mismatch (Input: {hfIn.BitsPerSample}-bit, Output: {hfOut.BitsPerSample}-bit). "
                + "Set both Hi-Fi Cable sides in mmsys.cpl to the same 48,000 Hz bit depth (e.g., 24-bit, 48000 Hz).");
        }

        return new VirtualCableCheckResult(
            VirtualCableStatus.Ready,
            vbInput,
            vbOutput,
            hfIn,
            hfOut,
            "VB-CABLE and Hi-Fi Cable detected and locked to 48,000 Hz.");
    }
}
