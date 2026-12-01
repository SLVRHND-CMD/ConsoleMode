using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Tests;

public sealed class AppLoggerTests
{
    [Fact]
    public void AppLogger_WritesFormattedLines_MaintainsRingBuffer_AndPrunesOldLogs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeLoggerTests_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string staleLog = Path.Combine(tempDir, $"consolemode-{DateOnly.FromDateTime(DateTime.Now).AddDays(-10):yyyy-MM-dd}.log");
            string recentLog = Path.Combine(tempDir, $"consolemode-{DateOnly.FromDateTime(DateTime.Now).AddDays(-2):yyyy-MM-dd}.log");
            File.WriteAllText(staleLog, "old log");
            File.WriteAllText(recentLog, "recent log");

            var logger = new AppLogger(tempDir, retentionDays: 7, maxRecentEntries: 10);
            Assert.False(File.Exists(staleLog));
            Assert.True(File.Exists(recentLog));

            var observed = new List<LogEntry>();
            logger.EntryLogged += (_, entry) => observed.Add(entry);

            for (int i = 0; i < 15; i++)
            {
                logger.Info("Test", $"Message {i}");
            }

            logger.Warn("Test", "Warning message");
            logger.Error("Test", "Failure", new InvalidOperationException("boom"));

            IReadOnlyList<LogEntry> recent = logger.GetRecentEntries();
            Assert.Equal(10, recent.Count);
            Assert.Equal(17, observed.Count);
            Assert.Equal(LogLevel.Error, recent[^1].Level);
            Assert.Contains("InvalidOperationException: boom", recent[^1].Message);

            string fileContent = File.ReadAllText(logger.CurrentLogFilePath);
            Assert.Contains("[INFO] [Test] Message 0", fileContent);
            Assert.Contains("[WARN] [Test] Warning message", fileContent);
            Assert.Contains("[ERROR] [Test] Failure | InvalidOperationException: boom", fileContent);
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
