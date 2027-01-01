using System.Runtime.InteropServices;

namespace VoiceClean.Audio.Engine;

/// <summary>
/// Registers the calling real-time audio worker thread with Windows MMCSS (avrt.dll),
/// e.g. "Pro Audio". Captures Win32 error code on failure so callers can log instead of failing silently.
/// </summary>
public sealed partial class MmcssScope : IDisposable
{
    private nint _handle;
    private bool _disposed;

    public bool IsRegistered => _handle != nint.Zero;

    public int LastErrorCode { get; }

    public uint TaskIndex { get; }

    public MmcssScope(string taskName = "Pro Audio")
    {
        uint taskIndex = 0;
        _handle = AvSetMmThreadCharacteristicsW(taskName, ref taskIndex);
        TaskIndex = taskIndex;
        LastErrorCode = _handle == nint.Zero ? Marshal.GetLastPInvokeError() : 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_handle != nint.Zero)
        {
            _ = AvRevertMmThreadCharacteristics(_handle);
            _handle = nint.Zero;
        }
    }

    [LibraryImport("avrt.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(nint avrtHandle);
}
