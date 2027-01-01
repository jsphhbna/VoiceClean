using VoiceClean.Core.Routing;
using VoiceClean.Core.State;
using Xunit;

namespace VoiceClean.Tests;

public sealed class RecoveryStateStoreTests
{
    [Fact]
    public void SaveAtomic_RoundTripsAndClearsCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"voiceclean_test_{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "recovery_state.json");
        try
        {
            var store = new RecoveryStateStore(path);
            Assert.False(store.Exists);
            Assert.Null(store.TryLoad());

            var state = new RecoveryState
            {
                IsActive = true,
                SessionStartedUtc = DateTimeOffset.UtcNow,
                OutputMode = OutputRoutingMode.CallsOnly,
                OriginalRender =
                {
                    [AudioRole.Console] = new SavedEndpointSnapshot("r-id", "Speakers (Realtek)", "cid-1"),
                },
                OriginalCapture =
                {
                    [AudioRole.Communications] = new SavedEndpointSnapshot("c-id", "Microphone (Realtek)", "cid-1"),
                },
            };

            store.SaveAtomic(state);
            Assert.True(store.Exists);
            // Ensure no leftover .tmp files
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp.*"));

            var loaded = store.TryLoad();
            Assert.NotNull(loaded);
            Assert.True(loaded!.IsActive);
            Assert.Equal("r-id", loaded.OriginalRender[AudioRole.Console].Id);
            Assert.Equal("c-id", loaded.OriginalCapture[AudioRole.Communications].Id);

            store.Clear();
            Assert.False(store.Exists);
            Assert.Null(store.TryLoad());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TryLoad_ReturnsNull_OnCorruptedJson()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"voiceclean_corrupt_{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "recovery_state.json");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(path, "{ invalid json :::");

            var store = new RecoveryStateStore(path);
            Assert.Null(store.TryLoad());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
