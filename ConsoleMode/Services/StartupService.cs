using ConsoleMode.Services.Interfaces;
using Microsoft.Win32;

namespace ConsoleMode.Services;

public sealed class StartupService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "ConsoleMode";

    private readonly IAppLogger _logger;

    public StartupService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public bool IsStartWithWindowsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            string? value = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            _logger.Error("Startup", "Failed to read Windows startup registry entry.", ex);
            return false;
        }
    }

    public bool SetStartWithWindows(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                _logger.Warn("Startup", $"Registry key HKCU\\{RunKeyPath} could not be opened for writing.");
                return false;
            }

            if (enabled)
            {
                string? processPath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(processPath))
                {
                    _logger.Warn("Startup", "Environment.ProcessPath is unavailable; cannot register startup entry.");
                    return false;
                }

                string command = $"\"{processPath}\"";
                key.SetValue(AppValueName, command, RegistryValueKind.String);
                _logger.Info("Startup", $"Enabled Start with Windows: {command}");
                return true;
            }

            if (key.GetValue(AppValueName) is not null)
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                _logger.Info("Startup", "Disabled Start with Windows.");
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Startup", $"Failed to {(enabled ? "enable" : "disable")} Start with Windows.", ex);
            return false;
        }
    }
}
