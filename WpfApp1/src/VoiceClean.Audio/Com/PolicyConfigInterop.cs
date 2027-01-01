using System.Runtime.InteropServices;
using VoiceClean.Core.Routing;

namespace VoiceClean.Audio.Com;

/// <summary>
/// Undocumented Windows Core Audio COM interop for changing default audio endpoints.
/// Stable across Windows 10 (including Build 19045) and Windows 11.
/// </summary>
internal static class PolicyConfigInterop
{
    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private sealed class CPolicyConfigClient
    {
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        // Exact vtable prefix (10 methods) preceding SetDefaultEndpoint on Windows 10/11:
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out nint ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pEndpointFormat, nint mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, nint key, out nint pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, nint key, nint pv);

        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, AudioRole role);

        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
    }

    public static int SetDefaultEndpoint(string deviceId, AudioRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        object? raw = null;
        try
        {
            raw = new CPolicyConfigClient();
            var policyConfig = (IPolicyConfig)raw;
            return policyConfig.SetDefaultEndpoint(deviceId, role);
        }
        catch (COMException ex)
        {
            return ex.HResult;
        }
        finally
        {
            if (raw is not null && Marshal.IsComObject(raw))
            {
                Marshal.ReleaseComObject(raw);
            }
        }
    }
}
