using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceClean.Core.Routing;

namespace VoiceClean.Core.State;

public sealed record SavedEndpointSnapshot(
    string Id,
    string FriendlyName,
    string? ContainerId);

public sealed class RecoveryState
{
    public int SchemaVersion { get; set; } = 1;

    public bool IsActive { get; set; }

    public DateTimeOffset SessionStartedUtc { get; set; }

    public OutputRoutingMode OutputMode { get; set; } = OutputRoutingMode.CallsOnly;

    public Dictionary<AudioRole, SavedEndpointSnapshot> OriginalRender { get; set; } = [];

    public Dictionary<AudioRole, SavedEndpointSnapshot> OriginalCapture { get; set; } = [];
}

/// <summary>
/// Atomically persists recovery_state.json (strictly separate from user settings.json)
/// via write-flush to a temp file followed by atomic rename, protecting against force-kill
/// or sudden power loss.
/// </summary>
public sealed class RecoveryStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;

    public RecoveryStateStore(string? filePath = null)
    {
        _filePath = filePath ?? GetDefaultPath();
    }

    public string FilePath => _filePath;

    public static string GetDefaultPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VoiceClean", "recovery_state.json");
    }

    public bool Exists => File.Exists(_filePath);

    public RecoveryState? TryLoad()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<RecoveryState>(json, JsonOptions);
        }
        catch
        {
            // Corrupted recovery file must never crash startup
            return null;
        }
    }

    public void SaveAtomic(RecoveryState state)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(state, JsonOptions);
        var tempPath = $"{_filePath}.tmp.{Guid.NewGuid():N}";

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    public void Clear()
    {
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            File.Delete(_filePath);
        }
        catch
        {
            // Fallback: mark inactive if file delete is temporarily blocked
            SaveAtomic(new RecoveryState { IsActive = false });
        }
    }
}
