namespace VoiceClean.Core.State;

public sealed record MicConsumerEntry(
    uint ProcessId,
    string ProcessName,
    string DisplayName,
    bool IsBypassingVirtualMic);

public sealed record MicConsumerSnapshot(
    IReadOnlyList<MicConsumerEntry> Consumers,
    bool HasExternalBluetoothMicLock)
{
    public static MicConsumerSnapshot Empty { get; } = new([], false);

    public bool HasActiveVirtualMicConsumer => Consumers.Any(c => !c.IsBypassingVirtualMic);
}

public static class MicConsumerDisplayFormatter
{
    public static string FormatFriendlyName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return "Unknown app";
        }

        return processName.ToLowerInvariant() switch
        {
            "chrome" => "Chrome (web call)",
            "msedge" => "Edge (web call)",
            "firefox" => "Firefox (web call)",
            "discord" => "Discord",
            "zoom" => "Zoom",
            "teams" or "ms-teams" => "Microsoft Teams",
            "whatsapp" or "whatsapp.root" => "WhatsApp",
            "telegram" => "Telegram",
            "messenger" => "Messenger",
            "obs64" or "obs32" => "OBS",
            _ => processName,
        };
    }
}
