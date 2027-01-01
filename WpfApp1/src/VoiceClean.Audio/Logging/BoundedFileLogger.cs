using System.Threading.Channels;

namespace VoiceClean.Audio.Logging;

/// <summary>
/// Bounded off-thread rolling file logger stored in %LocalAppData%\VoiceClean\logs\.
/// Drops oldest entries under flood and never throws into audio or UI callers.
/// </summary>
public sealed class BoundedFileLogger : IAsyncDisposable, IDisposable
{
    private readonly string _logPath;
    private readonly long _maxFileBytes;
    private readonly int _maxArchives;
    private readonly Channel<string> _channel;
    private readonly Task _writerTask;
    private int _disposed;

    public BoundedFileLogger(
        string? logDirectory = null,
        long maxFileBytes = 1024 * 1024,
        int maxArchives = 3,
        int queueCapacity = 512)
    {
        var dir = logDirectory ?? GetDefaultDirectory();
        Directory.CreateDirectory(dir);

        _logPath = Path.Combine(dir, "voiceclean.log");
        _maxFileBytes = Math.Max(4096, maxFileBytes);
        _maxArchives = Math.Max(1, maxArchives);

        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(16, queueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        _writerTask = Task.Run(WriteLoopAsync);
    }

    public string LogFilePath => _logPath;

    public static string GetDefaultDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VoiceClean", "logs");
    }

    public void Info(string message) => Enqueue("INFO", message);

    public void Warn(string message) => Enqueue("WARN", message);

    public void Error(string message, Exception? ex = null)
    {
        var detail = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Enqueue("ERROR", detail);
    }

    private void Enqueue(string level, string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        _channel.Writer.TryWrite(line);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var line in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    RotateIfNeeded();
                    await File.AppendAllTextAsync(_logPath, line + Environment.NewLine).ConfigureAwait(false);
                }
                catch
                {
                    // Logging must never crash the app
                }
            }
        }
        catch
        {
            // Ignore shutdown cancellations
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logPath);
        if (!info.Exists || info.Length < _maxFileBytes)
        {
            return;
        }

        for (var i = _maxArchives; i >= 1; i--)
        {
            var dst = $"{_logPath}.{i}";
            var src = i == 1 ? _logPath : $"{_logPath}.{i - 1}";
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _writerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort flush on exit
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Best-effort flush
        }
    }
}
