using ConsoleMode.Models;
using ConsoleMode.Services;

namespace ConsoleMode.Tests;

public sealed class ConfigStoreTests
{
    [Fact]
    public void LoadConfig_WhenCorruptJson_BacksUpFileAndReturnsDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeConfigTests_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string configPath = Path.Combine(tempDir, "config.json");
            File.WriteAllText(configPath, "{ invalid json !!!");

            var logger = new InMemoryAppLogger();
            var store = new ConfigStore(tempDir, logger);

            AppConfig loaded = store.LoadConfig();

            Assert.Empty(loaded.Profiles);
            Assert.True(loaded.Global.RestoreRefreshRateOnExit);
            Assert.False(File.Exists(configPath));
            string[] backups = Directory.GetFiles(tempDir, "config.corrupt-*.json");
            Assert.Single(backups);
            Assert.Equal("{ invalid json !!!", File.ReadAllText(backups[0]));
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
    public void LoadRecoveryState_WhenCorruptJson_BacksUpFileAndReturnsNull()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeConfigTests_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string recoveryPath = Path.Combine(tempDir, "recovery.json");
            File.WriteAllText(recoveryPath, "not-valid-json");

            var logger = new InMemoryAppLogger();
            var store = new ConfigStore(tempDir, logger);

            RecoveryState? loaded = store.LoadRecoveryState();

            Assert.Null(loaded);
            Assert.False(File.Exists(recoveryPath));
            string[] backups = Directory.GetFiles(tempDir, "recovery.corrupt-*.json");
            Assert.Single(backups);
            Assert.Equal("not-valid-json", File.ReadAllText(backups[0]));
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
