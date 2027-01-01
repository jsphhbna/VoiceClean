using NAudio.CoreAudioApi;
using VoiceClean.Audio.Com;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Devices;

public sealed record DeviceSnapshot(
    EndpointFormatInfo Format,
    bool IsVirtualCable,
    bool IsBluetoothHandsFree,
    bool IsBluetoothStereo,
    string EncodingName);

/// <summary>
/// Read-only Core Audio endpoint enumerator for Milestone 0 verification and later device routing.
/// </summary>
public static class DeviceCatalog
{
    public static IReadOnlyList<DeviceSnapshot> EnumerateActiveEndpoints()
    {
        var results = new List<DeviceSnapshot>();
        using var enumerator = new MMDeviceEnumerator();

        EnumerateFlow(enumerator, DataFlow.Render, EndpointFlow.Render, results);
        EnumerateFlow(enumerator, DataFlow.Capture, EndpointFlow.Capture, results);

        return results;
    }

    public static VirtualCableCheckResult CheckVirtualCables(IReadOnlyList<DeviceSnapshot> snapshots)
    {
        var formats = snapshots.Select(s => s.Format).ToList();
        return VirtualCableEvaluator.Evaluate(formats);
    }

    private static void EnumerateFlow(
        MMDeviceEnumerator enumerator,
        DataFlow dataFlow,
        EndpointFlow endpointFlow,
        List<DeviceSnapshot> results)
    {
        using var collection = enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active);
        foreach (var device in collection)
        {
            using (device)
            {
                var friendlyName = SafeRead(() => device.FriendlyName) ?? device.ID;
                var containerId = TryReadStringProperty(device, DevicePropertyKeys.DeviceContainerId);
                var interfaceId = TryReadStringProperty(device, DevicePropertyKeys.DeviceInterfaceId);
                var mixFormat = SafeRead(() =>
                {
                    using var audioClient = device.CreateAudioClient();
                    return audioClient.MixFormat;
                });

                var info = new EndpointFormatInfo(
                    Id: device.ID,
                    FriendlyName: friendlyName,
                    Flow: endpointFlow,
                    SampleRate: mixFormat?.SampleRate ?? 0,
                    Channels: mixFormat?.Channels ?? 0,
                    BitsPerSample: mixFormat?.BitsPerSample ?? 0,
                    ContainerId: containerId,
                    InterfaceId: interfaceId);

                results.Add(new DeviceSnapshot(
                    Format: info,
                    IsVirtualCable: DeviceClassification.IsVirtualCable(friendlyName),
                    IsBluetoothHandsFree: DeviceClassification.IsBluetoothHandsFree(friendlyName, interfaceId),
                    IsBluetoothStereo: DeviceClassification.IsBluetoothStereo(friendlyName),
                    EncodingName: mixFormat?.Encoding.ToString() ?? "Unknown"));
            }
        }
    }

    private static string? TryReadStringProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            var store = device.Properties;
            if (store is null)
            {
                return null;
            }

            if (store.Contains(key))
            {
                return store[key].Value?.ToString();
            }
        }
        catch
        {
            // Some endpoints deny or omit optional property keys during transitions.
        }

        return null;
    }

    private static T? SafeRead<T>(Func<T> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return default;
        }
    }
}
