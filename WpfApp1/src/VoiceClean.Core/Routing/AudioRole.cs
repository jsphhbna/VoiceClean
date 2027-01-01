namespace VoiceClean.Core.Routing;

/// <summary>
/// Matches Windows Core Audio ERole values used by IPolicyConfig::SetDefaultEndpoint.
/// </summary>
public enum AudioRole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}
