using VoiceClean.Core.Routing;
using Xunit;

namespace VoiceClean.Tests;

public sealed class DeviceClassificationTests
{
    [Theory]
    [InlineData("CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("CABLE In 16ch (VB-Audio Virtual Cable)", true)]
    [InlineData("CABLE Output (VB-Audio Virtual Cable)", true)]
    [InlineData("Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)", true)]
    [InlineData("CABLE-A Input (VB-Audio Cable A)", true)]
    [InlineData("Speakers (Realtek High Definition Audio)", false)]
    [InlineData("Headphones (UGREEN HiTune Max5c Stereo)", false)]
    public void IsVirtualCable_ClassifiesExpectedEndpoints(string name, bool expected)
    {
        Assert.Equal(expected, DeviceClassification.IsVirtualCable(name));
    }

    [Fact]
    public void IsVbCableEndpoints_Exclude16chHiFiAndAbVariants()
    {
        Assert.True(DeviceClassification.IsVbCableInput("CABLE Input (VB-Audio Virtual Cable)"));
        Assert.True(DeviceClassification.IsVbCableOutput("CABLE Output (VB-Audio Virtual Cable)"));
        Assert.False(DeviceClassification.IsVbCableInput("CABLE In 16ch (VB-Audio Virtual Cable)"));
        Assert.False(DeviceClassification.IsVbCableInput("CABLE Input 16ch (VB-Audio Virtual Cable)"));
        Assert.False(DeviceClassification.IsVbCableInput("Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)"));
        Assert.False(DeviceClassification.IsVbCableInput("CABLE-A Input (VB-Audio Cable A)"));
        Assert.True(DeviceClassification.IsHiFiCableEndpoint("Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)"));
    }

    [Fact]
    public void BluetoothRoleHelpers_DistinguishStereoAndHandsFree()
    {
        Assert.True(DeviceClassification.IsBluetoothHandsFree("Headset (UGREEN HiTune Max5c Hands-Free AG Audio)"));
        Assert.True(DeviceClassification.IsBluetoothStereo("Headphones (UGREEN HiTune Max5c Stereo)"));
        Assert.False(DeviceClassification.IsBluetoothStereo("Headset (UGREEN HiTune Max5c Hands-Free AG Audio)"));
        Assert.False(DeviceClassification.IsBluetoothHandsFree("Headphones (Baseus Bowie E19 Stereo)"));
    }

    [Theory]
    [InlineData("Localized Headset Name", @"{2}.\\?\bthhfenum#bthhfpaudio#8&d90dc49&0&97#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\global", true)]
    [InlineData("Any Wireless Mic", @"{2}.\\?\BTHHFENUM#BTHHFPAUDIO#8&AE4039E&0&97#wave", true)]
    [InlineData("Microphone (Wired Headset Hands-Free)", @"{2}.\\?\usb#vid_3654&pid_4a55&mi_00#6&313db8#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\global", false)]
    [InlineData("Microphone (Built-in Audio)", @"{2}.\\?\hdaudio#func_01&ven_10ec&dev_0256#4&123#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\global", false)]
    [InlineData("Headphones (Bluetooth Stereo)", @"{2}.\\?\bthenum#{0000110b-0000-1000-8000-00805f9b34fb}#7&aa920ee#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\global", false)]
    [InlineData("CABLE Output (VB-Audio Virtual Cable)", @"{2}.\\?\root#media#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\global", false)]
    [InlineData("Headset (Fallback Hands-Free AG Audio)", null, true)]
    [InlineData("Microphone (Fallback Built-in)", null, false)]
    public void IsBluetoothHandsFree_UsesInterfaceIdGenerically_WithNameFallback(string name, string? interfaceId, bool expected)
    {
        Assert.Equal(expected, DeviceClassification.IsBluetoothHandsFree(name, interfaceId));
    }
}
