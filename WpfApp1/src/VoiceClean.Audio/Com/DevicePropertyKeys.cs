using NAudio.CoreAudioApi;

namespace VoiceClean.Audio.Com;

/// <summary>
/// Core Audio property keys not included in NAudio.Wasapi 3.4.0's built-in PropertyKeys class.
/// </summary>
public static class DevicePropertyKeys
{
    /// <summary>
    /// PKEY_Device_ContainerId ({8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C}, PID 2).
    /// Used on Windows 10 to pair Stereo and Hands-Free AG Audio endpoints belonging to the same Bluetooth headset.
    /// </summary>
    public static readonly PropertyKey DeviceContainerId =
        new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    /// <summary>
    /// MMDevice endpoint interface ID ({233164C8-1B2C-4C7D-BC68-B671687A2567}, PID 1),
    /// e.g. "{2}.\\?\bthhfenum#bthhfpaudio#..." for Bluetooth HFP, "usb#..." for wired USB,
    /// "hdaudio#..." for built-in audio, "bthenum#{0000110b-..." for A2DP, "root#media#..." for virtual cables.
    /// </summary>
    public static readonly PropertyKey DeviceInterfaceId =
        new(new Guid("233164c8-1b2c-4c7d-bc68-b671687a2567"), 1);
}
