namespace VoiceClean.Core.Routing;

/// <summary>
/// Pure classification helpers for separating real physical endpoints from
/// virtual audio cables and identifying Windows 10 Bluetooth HFP/A2DP roles.
/// </summary>
public static class DeviceClassification
{
    private static readonly string[] VirtualCableTokens =
    [
        "vb-audio",
        "cable input",
        "cable in 16ch",
        "cable output",
        "cable-a",
        "cable-b",
        "hi-fi cable",
        "hifi cable",
        "voicemeeter",
        "virtual cable",
    ];

    public static bool IsVirtualCable(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return false;
        }

        foreach (var token in VirtualCableTokens)
        {
            if (friendlyName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsVbCableInput(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("16ch", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("Hi-Fi", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("HiFi", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("CABLE-A", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("CABLE-B", StringComparison.OrdinalIgnoreCase);

    public static bool IsVbCableOutput(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && friendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("16ch", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("Hi-Fi", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("HiFi", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("CABLE-A", StringComparison.OrdinalIgnoreCase)
        && !friendlyName.Contains("CABLE-B", StringComparison.OrdinalIgnoreCase);

    public static bool IsHiFiCableEndpoint(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && (friendlyName.Contains("Hi-Fi Cable", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("HiFi Cable", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Brand- and locale-agnostic Bluetooth HFP detection using the Windows MMDevice interface ID
    /// ({233164c8-1b2c-4c7d-bc68-b671687a2567},1). When present, checks strictly for "bthhfenum#"
    /// so usb#, hdaudio#, bthenum# (A2DP), and root#media# endpoints always return false.
    /// Falls back to "Hands-Free" friendly-name matching only when interfaceId is unavailable.
    /// </summary>
    public static bool IsBluetoothHandsFree(string? friendlyName, string? interfaceId)
    {
        if (!string.IsNullOrWhiteSpace(interfaceId))
        {
            return interfaceId.Contains("bthhfenum#", StringComparison.OrdinalIgnoreCase);
        }

        return IsBluetoothHandsFree(friendlyName);
    }

    public static bool IsBluetoothHandsFree(EndpointFormatInfo? endpoint) =>
        endpoint is not null && IsBluetoothHandsFree(endpoint.FriendlyName, endpoint.InterfaceId);

    public static bool IsBluetoothHandsFree(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && friendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase);

    public static bool IsBluetoothStereo(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && friendlyName.Contains("Stereo", StringComparison.OrdinalIgnoreCase)
        && friendlyName.Contains("Headphones", StringComparison.OrdinalIgnoreCase);
}
