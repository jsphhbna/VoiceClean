using NAudio.CoreAudioApi;

namespace VoiceClean.Audio.Devices;

public sealed record TopologyChangedEventArgs(string Reason, DateTimeOffset TimestampUtc);

/// <summary>
/// Wraps NAudio 3.4.0's MMDeviceEnumerator.CreateNotificationClient(false) with a
/// 250-500 ms debounce timer so Windows Bluetooth A2DP/HFP event bursts collapse into a
/// single recovery signal.
/// </summary>
public sealed class NotificationMonitor : IDisposable
{
    private readonly int _debounceMs;
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient _client;
    private readonly Timer _debounceTimer;
    private readonly object _sync = new();

    private string _pendingReason = string.Empty;
    private bool _disposed;

    public NotificationMonitor(int debounceMs = 300)
    {
        _debounceMs = Math.Clamp(debounceMs, 250, 500);
        _enumerator = new MMDeviceEnumerator();
        _client = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
        _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

        _client.DeviceAdded += OnDeviceAdded;
        _client.DeviceRemoved += OnDeviceRemoved;
        _client.DeviceStateChanged += OnDeviceStateChanged;
        _client.DefaultDeviceChanged += OnDefaultDeviceChanged;
    }

    public event EventHandler<TopologyChangedEventArgs>? TopologyChanged;

    private void OnDeviceAdded(object? sender, DeviceNotificationEventArgs e) =>
        Schedule($"DeviceAdded:{e.DeviceId}");

    private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs e) =>
        Schedule($"DeviceRemoved:{e.DeviceId}");

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e) =>
        Schedule($"DeviceStateChanged:{e.DeviceId}:{e.NewState}");

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e) =>
        Schedule($"DefaultDeviceChanged:{e.Flow}:{e.Role}:{e.DeviceId}");

    private void Schedule(string reason)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _pendingReason = reason;
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        string reason;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            reason = _pendingReason;
        }

        TopologyChanged?.Invoke(this, new TopologyChangedEventArgs(reason, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _debounceTimer.Dispose();
        }

        _client.DeviceAdded -= OnDeviceAdded;
        _client.DeviceRemoved -= OnDeviceRemoved;
        _client.DeviceStateChanged -= OnDeviceStateChanged;
        _client.DefaultDeviceChanged -= OnDefaultDeviceChanged;

        _client.Dispose();
        _enumerator.Dispose();
    }
}
