using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleMode.Models;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Services;

public sealed class ConfigStore : IConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();
    private readonly IAppLogger _logger;
    private readonly string _configPath;
    private readonly string _recoveryPath;

    public ConfigStore(IAppLogger? logger = null)
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ConsoleMode"),
            logger)
    {
    }

    public ConfigStore(string dataDirectory, IAppLogger? logger = null)
    {
        DataDirectory = dataDirectory;
        _logger = logger ?? NullAppLogger.Instance;
        _configPath = Path.Combine(DataDirectory, "config.json");
        _recoveryPath = Path.Combine(DataDirectory, "recovery.json");
    }

    public string DataDirectory { get; }

    public AppConfig LoadConfig()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_configPath))
            {
                return new AppConfig();
            }

            try
            {
                string json = File.ReadAllText(_configPath);
                return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            }
            catch (Exception ex)
            {
                _logger.Error("Config", $"Failed to load config from '{_configPath}'; falling back to defaults.", ex);
                return new AppConfig();
            }
        }
    }

    public void SaveConfig(AppConfig config)
    {
        lock (_ioLock)
        {
            WriteAtomicJson(_configPath, config);
        }
    }

    public RecoveryState? LoadRecoveryState()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_recoveryPath))
            {
                return null;
            }

            try
            {
                string json = File.ReadAllText(_recoveryPath);
                return JsonSerializer.Deserialize<RecoveryState>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                _logger.Error("Config", $"Failed to load recovery state from '{_recoveryPath}'.", ex);
                return null;
            }
        }
    }

    public void SaveRecoveryStateAtomic(RecoveryState state)
    {
        lock (_ioLock)
        {
            WriteAtomicJson(_recoveryPath, state);
        }
    }

    public void ClearRecoveryState()
    {
        lock (_ioLock)
        {
            if (File.Exists(_recoveryPath))
            {
                File.Delete(_recoveryPath);
            }
        }
    }

    private void WriteAtomicJson<T>(string targetPath, T value)
    {
        Directory.CreateDirectory(DataDirectory);
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        string json = JsonSerializer.Serialize(value, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
