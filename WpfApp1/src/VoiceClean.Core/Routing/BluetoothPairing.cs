namespace VoiceClean.Core.Routing;

public sealed record BluetoothHeadsetPair(
    string ContainerId,
    EndpointFormatInfo? StereoRender,
    EndpointFormatInfo? HandsFreeRender,
    EndpointFormatInfo? HandsFreeCapture);

public sealed record ResolvedEndpointSelection(
    EndpointFormatInfo Capture,
    EndpointFormatInfo Render,
    bool UsedHandsFreePairing,
    bool UsedLaptopMicWithBtOutput,
    string Note);

/// <summary>
/// Pure Windows 10 dual Bluetooth endpoint pairing and resolution logic.
/// Always matches active endpoints strictly via PKEY_Device_ContainerId so stale
/// duplicate PnP entries never cause mis-pairing.
/// </summary>
public static class BluetoothPairing
{
    public const string GenericSystemContainerId = "00000000-0000-0000-ffff-ffffffffffff";

    public static bool IsUsableContainerId(string? containerId) =>
        !string.IsNullOrWhiteSpace(containerId)
        && !string.Equals(containerId, GenericSystemContainerId, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<BluetoothHeadsetPair> FindActivePairs(IReadOnlyList<EndpointFormatInfo> activeEndpoints)
    {
        var physical = activeEndpoints
            .Where(e => !DeviceClassification.IsVirtualCable(e.FriendlyName) && IsUsableContainerId(e.ContainerId))
            .ToList();

        var pairs = new List<BluetoothHeadsetPair>();
        foreach (var group in physical.GroupBy(e => e.ContainerId!, StringComparer.OrdinalIgnoreCase))
        {
            var stereo = group.FirstOrDefault(e => e.Flow == EndpointFlow.Render && DeviceClassification.IsBluetoothStereo(e.FriendlyName));
            var hfpRender = group.FirstOrDefault(e => e.Flow == EndpointFlow.Render && DeviceClassification.IsBluetoothHandsFree(e));
            var hfpCapture = group.FirstOrDefault(e => e.Flow == EndpointFlow.Capture && DeviceClassification.IsBluetoothHandsFree(e));

            if (stereo is not null || hfpRender is not null || hfpCapture is not null)
            {
                pairs.Add(new BluetoothHeadsetPair(group.Key, stereo, hfpRender, hfpCapture));
            }
        }

        return pairs;
    }

    public static BluetoothHeadsetPair? FindPairForContainer(IReadOnlyList<EndpointFormatInfo> activeEndpoints, string? containerId)
    {
        if (!IsUsableContainerId(containerId))
        {
            return null;
        }

        return FindActivePairs(activeEndpoints)
            .FirstOrDefault(p => string.Equals(p.ContainerId, containerId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the physical (Capture, Render) pair enforcing Windows 10 A2DP/HFP rules:
    /// - In Laptop Mic + BT Output mode: selects non-BT mic + BT Stereo render.
    /// - When a BT HFP mic is active: pairs with its matching Hands-Free render (same ContainerId).
    /// - When a non-BT mic is active and render is BT HFP: upgrades render back to BT Stereo A2DP.
    /// </summary>
    public static ResolvedEndpointSelection ResolveSelection(
        IReadOnlyList<EndpointFormatInfo> activeEndpoints,
        EndpointFormatInfo? preferredCapture,
        EndpointFormatInfo? preferredRender,
        bool preferLaptopMicWithBtOutput)
    {
        var physicalCapture = activeEndpoints
            .Where(e => e.Flow == EndpointFlow.Capture && !DeviceClassification.IsVirtualCable(e.FriendlyName))
            .ToList();
        var physicalRender = activeEndpoints
            .Where(e => e.Flow == EndpointFlow.Render && !DeviceClassification.IsVirtualCable(e.FriendlyName))
            .ToList();

        if (physicalCapture.Count == 0)
        {
            throw new InvalidOperationException("No active physical microphone endpoints found.");
        }

        if (physicalRender.Count == 0)
        {
            throw new InvalidOperationException("No active physical playback endpoints found.");
        }

        var pairs = FindActivePairs(activeEndpoints);

        if (preferLaptopMicWithBtOutput)
        {
            var nonBtMic = physicalCapture.FirstOrDefault(e => !DeviceClassification.IsBluetoothHandsFree(e));
            var btStereo = (preferredRender is not null && DeviceClassification.IsBluetoothStereo(preferredRender.FriendlyName))
                ? preferredRender
                : (preferredRender is not null
                    ? FindPairForContainer(activeEndpoints, preferredRender.ContainerId)?.StereoRender
                    : null)
                    ?? pairs.Select(p => p.StereoRender).FirstOrDefault(s => s is not null);

            if (nonBtMic is not null && btStereo is not null)
            {
                return new ResolvedEndpointSelection(
                    Capture: nonBtMic,
                    Render: btStereo,
                    UsedHandsFreePairing: false,
                    UsedLaptopMicWithBtOutput: true,
                    Note: $"Laptop Mic ('{nonBtMic.FriendlyName}') + Bluetooth Stereo ('{btStereo.FriendlyName}').");
            }
        }

        var capture = (preferredCapture is not null && !DeviceClassification.IsVirtualCable(preferredCapture.FriendlyName))
            ? preferredCapture
            : physicalCapture[0];

        var render = (preferredRender is not null && !DeviceClassification.IsVirtualCable(preferredRender.FriendlyName))
            ? preferredRender
            : physicalRender[0];

        // Windows 10 rule 1: BT HFP mic open -> pair output with matching Hands-Free render endpoint
        if (DeviceClassification.IsBluetoothHandsFree(capture))
        {
            var pair = FindPairForContainer(activeEndpoints, capture.ContainerId);
            if (pair?.HandsFreeRender is not null)
            {
                return new ResolvedEndpointSelection(
                    Capture: capture,
                    Render: pair.HandsFreeRender,
                    UsedHandsFreePairing: true,
                    UsedLaptopMicWithBtOutput: false,
                    Note: $"Paired BT Hands-Free mic with matching Hands-Free render (ContainerId {pair.ContainerId}).");
            }
        }

        // Windows 10 rule 2: Non-BT mic active + BT Hands-Free render selected -> upgrade back to Stereo A2DP
        if (!DeviceClassification.IsBluetoothHandsFree(capture)
            && DeviceClassification.IsBluetoothHandsFree(render))
        {
            var pair = FindPairForContainer(activeEndpoints, render.ContainerId);
            if (pair?.StereoRender is not null)
            {
                return new ResolvedEndpointSelection(
                    Capture: capture,
                    Render: pair.StereoRender,
                    UsedHandsFreePairing: false,
                    UsedLaptopMicWithBtOutput: false,
                    Note: $"Non-BT mic active; upgraded BT output back to Stereo A2DP ('{pair.StereoRender.FriendlyName}').");
            }
        }

        return new ResolvedEndpointSelection(
            Capture: capture,
            Render: render,
            UsedHandsFreePairing: false,
            UsedLaptopMicWithBtOutput: false,
            Note: "Direct physical endpoint pairing.");
    }
}
