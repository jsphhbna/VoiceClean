using NAudio.CoreAudioApi;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Devices;

public enum VolumeGuardTarget
{
    ActiveCapture,
    VbCableOutput,
    ActiveRender,
}

public sealed record VolumeGuardSnapshot(
    string? ActiveCaptureId,
    string? ActiveCaptureName,
    float? ActiveCapturePercent,
    string? VbCableOutputId,
    float? VbCableOutputPercent,
    string? ActiveRenderId,
    string? ActiveRenderName,
    float? ActiveRenderPercent)
{
    public const float LowThresholdPercent = 95.0f;

    /// <summary>
    /// Auto-lock applies ONLY to capture mic and virtual CABLE Output (targets dropped by browser
    /// WebRTC auto-gain). Physical Speakers/Headphones remain under the user's Windows volume keys.
    /// </summary>
    public static bool ShouldAutoLock(VolumeGuardTarget target) =>
        target is VolumeGuardTarget.ActiveCapture or VolumeGuardTarget.VbCableOutput;

    public bool ActiveCaptureLow => ActiveCapturePercent.HasValue && ActiveCapturePercent.Value < LowThresholdPercent;

    public bool VbCableOutputLow => VbCableOutputPercent.HasValue && VbCableOutputPercent.Value < LowThresholdPercent;

    public bool ActiveRenderLow => ActiveRenderPercent.HasValue && ActiveRenderPercent.Value < LowThresholdPercent;
}

/// <summary>
/// Universal Windows Core Audio volume guard covering whichever capture endpoint is active
/// (built-in, wired USB/3.5 mm, or Bluetooth), virtual CABLE Output, and the active render endpoint.
/// </summary>
public static class EndpointVolumeGuard
{
    public static VolumeGuardSnapshot Poll(string? activeCaptureId, string? activeRenderId)
    {
        string? capId = null;
        string? capName = null;
        float? capPct = null;
        string? cableId = null;
        float? cablePct = null;
        string? renId = null;
        string? renName = null;
        float? renPct = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            using (var captures = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                foreach (var device in captures)
                {
                    using (device)
                    {
                        if (!string.IsNullOrWhiteSpace(activeCaptureId)
                            && string.Equals(device.ID, activeCaptureId, StringComparison.OrdinalIgnoreCase))
                        {
                            capId = device.ID;
                            capName = device.FriendlyName;
                            capPct = ReadVolumePercent(device);
                        }
                        else if (cableId is null && DeviceClassification.IsVbCableOutput(device.FriendlyName))
                        {
                            cableId = device.ID;
                            cablePct = ReadVolumePercent(device);
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(activeRenderId))
            {
                using var renders = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (var device in renders)
                {
                    using (device)
                    {
                        if (string.Equals(device.ID, activeRenderId, StringComparison.OrdinalIgnoreCase))
                        {
                            renId = device.ID;
                            renName = device.FriendlyName;
                            renPct = ReadVolumePercent(device);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore transient enumeration errors during device hot-plugging.
        }

        return new VolumeGuardSnapshot(capId, capName, capPct, cableId, cablePct, renId, renName, renPct);
    }

    public static bool SetEndpointVolume100(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(deviceId);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static float? ReadVolumePercent(MMDevice device)
    {
        try
        {
            return Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100.0f, 0.0f, 100.0f);
        }
        catch
        {
            return null;
        }
    }
}
