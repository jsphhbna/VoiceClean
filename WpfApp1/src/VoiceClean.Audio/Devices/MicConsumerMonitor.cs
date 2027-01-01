using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VoiceClean.Audio.Com;
using VoiceClean.Core.Routing;
using VoiceClean.Core.State;

namespace VoiceClean.Audio.Devices;

/// <summary>
/// Off-audio-thread poller for active WASAPI capture sessions (IAudioSessionManager2).
/// Detects which apps consume CABLE Output (virtual mic) and flags apps bypassing it by
/// capturing physical or Bluetooth HFP mics directly (including external HFP locks after OFF).
/// Explicitly guards NAudio 3.x InvalidOperationException (Sessions) and ObjectDisposedException.
/// </summary>
public sealed class MicConsumerMonitor : IDisposable
{
    private readonly int _ownProcessId = Environment.ProcessId;
    private readonly object _enumSync = new();
    private MMDeviceEnumerator? _enumerator;
    private Timer? _pollTimer;
    private int _isPolling;
    private bool _disposed;

    private string? _virtualMicId;
    private string? _physicalMicId;
    private bool _checkAllBtHfpMics;

    public event EventHandler<MicConsumerSnapshot>? SnapshotUpdated;

    public MicConsumerSnapshot LatestSnapshot { get; private set; } = MicConsumerSnapshot.Empty;

    public static readonly TimeSpan DefaultActivePollInterval = TimeSpan.FromMilliseconds(300);

    public void Start(TimeSpan? interval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var period = interval ?? DefaultActivePollInterval;
        _pollTimer?.Dispose();
        _pollTimer = new Timer(_ => PollNowSafe(), null, TimeSpan.Zero, period);
    }

    public void UpdateTargets(string? virtualMicCaptureId, string? activePhysicalMicCaptureId, bool checkAllBtHfpMics = true)
    {
        Volatile.Write(ref _virtualMicId, virtualMicCaptureId);
        Volatile.Write(ref _physicalMicId, activePhysicalMicCaptureId);
        _checkAllBtHfpMics = checkAllBtHfpMics;
    }

    public void Stop()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
    }

    /// <summary>
    /// Performs a single synchronous scan on the calling non-audio thread and returns the snapshot.
    /// </summary>
    public MicConsumerSnapshot ScanOnce(
        string? virtualMicCaptureId,
        string? physicalMicCaptureId,
        bool checkAllBtHfpMics = true)
    {
        var entries = new List<MicConsumerEntry>();
        var seen = new HashSet<(uint Pid, bool Bypassing)>();
        var hasExternalBtLock = false;

        lock (_enumSync)
        {
            if (_disposed)
            {
                return LatestSnapshot;
            }

            try
            {
                var enumerator = _enumerator ??= new MMDeviceEnumerator();

                if (!string.IsNullOrWhiteSpace(virtualMicCaptureId))
                {
                    ScanDeviceById(enumerator, virtualMicCaptureId, isBypassingVirtualMic: false, isBtHfp: false, entries, seen, ref hasExternalBtLock);
                }

                var scannedPhysicalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(physicalMicCaptureId))
                {
                    scannedPhysicalIds.Add(physicalMicCaptureId);
                    var isBt = false;
                    try
                    {
                        using var dev = enumerator.GetDevice(physicalMicCaptureId);
                        isBt = DeviceClassification.IsBluetoothHandsFree(dev.FriendlyName, TryReadInterfaceId(dev));
                    }
                    catch
                    {
                        // Device may have disappeared mid-scan
                    }

                    ScanDeviceById(enumerator, physicalMicCaptureId, isBypassingVirtualMic: true, isBtHfp: isBt, entries, seen, ref hasExternalBtLock);
                }

                if (checkAllBtHfpMics)
                {
                    using var captures = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                    foreach (var dev in captures)
                    {
                        using (dev)
                        {
                            if (!scannedPhysicalIds.Contains(dev.ID)
                                && DeviceClassification.IsBluetoothHandsFree(dev.FriendlyName, TryReadInterfaceId(dev)))
                            {
                                ScanDevice(dev, isBypassingVirtualMic: true, isBtHfp: true, entries, seen, ref hasExternalBtLock);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                // Recreate cached enumerator cleanly on COM teardown/transition errors
                ResetEnumeratorLocked();
                return LatestSnapshot;
            }
        }

        var snapshot = new MicConsumerSnapshot(entries, hasExternalBtLock);
        LatestSnapshot = snapshot;
        return snapshot;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        lock (_enumSync)
        {
            ResetEnumeratorLocked();
        }
    }

    private void ResetEnumeratorLocked()
    {
        try
        {
            _enumerator?.Dispose();
        }
        catch
        {
            // Best-effort COM release
        }
        finally
        {
            _enumerator = null;
        }
    }

    private static string? TryReadInterfaceId(MMDevice device)
    {
        try
        {
            var store = device.Properties;
            if (store is not null && store.Contains(DevicePropertyKeys.DeviceInterfaceId))
            {
                return store[DevicePropertyKeys.DeviceInterfaceId].Value?.ToString();
            }
        }
        catch
        {
            // Endpoint may omit optional property keys during transitions
        }

        return null;
    }

    private void PollNowSafe()
    {
        if (_disposed || Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var snap = ScanOnce(
                Volatile.Read(ref _virtualMicId),
                Volatile.Read(ref _physicalMicId),
                _checkAllBtHfpMics);
            SnapshotUpdated?.Invoke(this, snap);
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private void ScanDeviceById(
        MMDeviceEnumerator enumerator,
        string deviceId,
        bool isBypassingVirtualMic,
        bool isBtHfp,
        List<MicConsumerEntry> entries,
        HashSet<(uint Pid, bool Bypassing)> seen,
        ref bool hasExternalBtLock)
    {
        try
        {
            using var device = enumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
            {
                return;
            }

            ScanDevice(device, isBypassingVirtualMic, isBtHfp, entries, seen, ref hasExternalBtLock);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException or ArgumentException)
        {
            // Endpoint disappeared or became invalid during BT transition
        }
    }

    private void ScanDevice(
        MMDevice device,
        bool isBypassingVirtualMic,
        bool isBtHfp,
        List<MicConsumerEntry> entries,
        HashSet<(uint Pid, bool Bypassing)> seen,
        ref bool hasExternalBtLock)
    {
        try
        {
            using var sessionManager = device.AudioSessionManager;
            // NAudio 3.x throws InvalidOperationException instead of returning null when unavailable;
            // SessionCollection implements IDisposable without a finalizer, so dispose on every scan.
            using var sessions = sessionManager.Sessions;
            if (sessions is null)
            {
                return;
            }

            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                if (session.State != AudioSessionState.AudioSessionStateActive)
                {
                    continue;
                }

                if (session.IsSystemSoundsSession)
                {
                    continue;
                }

                var pid = session.GetProcessID;
                if (pid == 0 || pid == 4 || pid == (uint)_ownProcessId)
                {
                    continue;
                }

                if (isBtHfp)
                {
                    hasExternalBtLock = true;
                }

                if (!seen.Add((pid, isBypassingVirtualMic)))
                {
                    continue;
                }

                var procName = TryResolveProcessName(pid);
                var display = MicConsumerDisplayFormatter.FormatFriendlyName(procName);
                entries.Add(new MicConsumerEntry(pid, procName, display, isBypassingVirtualMic));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException)
        {
            // Expected transiently in NAudio 3.x during device teardown or BT A2DP/HFP switches
        }
    }

    private static string TryResolveProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return $"PID {pid}";
        }
    }
}
