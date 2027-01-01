namespace VoiceClean.Core.Routing;

public enum OutputRoutingMode
{
    /// <summary>
    /// Routes only eCommunications render to Hi-Fi Cable Input so music, YouTube, and games
    /// stay untouched on physical speakers/headphones.
    /// </summary>
    CallsOnly = 0,

    /// <summary>
    /// Routes eConsole, eMultimedia, and eCommunications render to Hi-Fi Cable Input to catch
    /// stubborn apps/browser calls that ignore eCommunications (degrades music/games).
    /// </summary>
    ForceAllOutput = 1,
}
