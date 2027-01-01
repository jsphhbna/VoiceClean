namespace VoiceClean.Core.Routing;

public sealed record DevicePreference(string? DeviceId, string? FriendlyName, string? ContainerId);

/// <summary>
/// Resolves a saved device preference against live active physical endpoints with
/// graceful fallback when BT headsets re-pair or USB devices move ports.
/// </summary>
public static class DeviceMatcher
{
    public static EndpointFormatInfo? MatchPhysicalEndpoint(
        IReadOnlyList<EndpointFormatInfo> activeEndpoints,
        EndpointFlow flow,
        DevicePreference? preference,
        bool preferBluetoothHandsFree = false,
        bool preferBluetoothStereo = false)
    {
        var candidates = activeEndpoints
            .Where(e => e.Flow == flow && !DeviceClassification.IsVirtualCable(e.FriendlyName))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        if (preference is not null)
        {
            if (!string.IsNullOrWhiteSpace(preference.DeviceId))
            {
                var byId = candidates.FirstOrDefault(e =>
                    string.Equals(e.Id, preference.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (byId is not null)
                {
                    return byId;
                }
            }

            if (BluetoothPairing.IsUsableContainerId(preference.ContainerId))
            {
                var sameContainer = candidates.Where(e =>
                    string.Equals(e.ContainerId, preference.ContainerId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (sameContainer.Count > 0)
                {
                    if (preferBluetoothHandsFree)
                    {
                        var hfp = sameContainer.FirstOrDefault(e => DeviceClassification.IsBluetoothHandsFree(e));
                        if (hfp is not null) return hfp;
                    }

                    if (preferBluetoothStereo)
                    {
                        var stereo = sameContainer.FirstOrDefault(e => DeviceClassification.IsBluetoothStereo(e.FriendlyName));
                        if (stereo is not null) return stereo;
                    }

                    return sameContainer[0];
                }
            }

            if (!string.IsNullOrWhiteSpace(preference.FriendlyName))
            {
                var byName = candidates.FirstOrDefault(e =>
                    string.Equals(e.FriendlyName, preference.FriendlyName, StringComparison.OrdinalIgnoreCase));
                if (byName is not null)
                {
                    return byName;
                }
            }
        }

        return candidates[0];
    }
}
