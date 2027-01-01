using NAudio.CoreAudioApi;
using VoiceClean.Core.Abstractions;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Com;

public sealed class PolicyConfigService : IPolicyConfigService
{
    public string? GetDefaultEndpointId(EndpointFlow flow, AudioRole role)
    {
        var dataFlow = flow == EndpointFlow.Render ? DataFlow.Render : DataFlow.Capture;
        var naudioRole = role switch
        {
            AudioRole.Console => Role.Console,
            AudioRole.Multimedia => Role.Multimedia,
            AudioRole.Communications => Role.Communications,
            _ => Role.Console,
        };

        using var enumerator = new MMDeviceEnumerator();
        if (enumerator.TryGetDefaultAudioEndpoint(dataFlow, naudioRole, out var device))
        {
            using (device)
            {
                return device.ID;
            }
        }

        return null;
    }

    public int SetDefaultEndpoint(string deviceId, AudioRole role) =>
        PolicyConfigInterop.SetDefaultEndpoint(deviceId, role);
}
