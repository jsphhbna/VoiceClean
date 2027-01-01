using VoiceClean.Core.Routing;

namespace VoiceClean.Core.Abstractions;

public interface IPolicyConfigService
{
    string? GetDefaultEndpointId(EndpointFlow flow, AudioRole role);

    /// <summary>
    /// Sets the Windows default endpoint for the specified role. Returns raw COM HRESULT (0 = S_OK).
    /// </summary>
    int SetDefaultEndpoint(string deviceId, AudioRole role);
}
