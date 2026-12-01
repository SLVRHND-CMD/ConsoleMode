using ConsoleMode.Models;
using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Tests;

internal sealed class InMemoryAppLogger : IAppLogger
{
    public string LogDirectory => @"C:\FakeLogs";
    public string CurrentLogFilePath => @"C:\FakeLogs\consolemode.log";
    public List<LogEntry> Entries { get; } = [];

    public event EventHandler<LogEntry>? EntryLogged;

    public IReadOnlyList<LogEntry> GetRecentEntries() => Entries.ToArray();

    public void Log(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTimeOffset.UtcNow, level, category, message);
        Entries.Add(entry);
        EntryLogged?.Invoke(this, entry);
    }
}

internal sealed class FakeDisplayService : IDisplayService
{
    public DisplayCapabilities Capabilities { get; set; } = new()
    {
        DeviceName = @"\\.\DISPLAY1",
        Width = 2560,
        Height = 1440,
        BitsPerPel = 32,
        CurrentRefreshRateHz = 144,
        SupportedRefreshRatesHz = [60, 120, 144]
    };

    public List<int> SetRefreshRateCalls { get; } = [];
    public bool FailSetRefreshRate { get; set; }

    public DisplayCapabilities GetPrimaryDisplayCapabilities() => Capabilities;

    public bool SetRefreshRate(int refreshRateHz)
    {
        if (FailSetRefreshRate)
        {
            return false;
        }

        SetRefreshRateCalls.Add(refreshRateHz);
        Capabilities = new DisplayCapabilities
        {
            DeviceName = Capabilities.DeviceName,
            Width = Capabilities.Width,
            Height = Capabilities.Height,
            BitsPerPel = Capabilities.BitsPerPel,
            CurrentRefreshRateHz = refreshRateHz,
            SupportedRefreshRatesHz = Capabilities.SupportedRefreshRatesHz
        };
        return true;
    }
}

internal sealed class FakeRtssService : IRtssService
{
    public bool IsInstalled { get; set; } = true;
    public bool IsRunning { get; set; } = true;
    public string? InstallDirectory { get; set; } = @"C:\RTSS";
    public string? ProfilesDirectory { get; set; } = @"C:\RTSS\Profiles";
    public bool HasWritePermission { get; set; } = true;
    public bool FailApply { get; set; }
    public bool FailRestore { get; set; }
    public bool LaunchResult { get; set; } = true;

    public Dictionary<string, int?> StoredLimits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RtssFramerateLimit?> StoredLimitDetails { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string ExeName, int Limit)> AppliedCalls { get; } = [];
    public List<(string ExeName, RtssFramerateLimit Limit)> AppliedLimitDetails { get; } = [];
    public List<(string ExeName, int? RestoredLimit)> RestoredCalls { get; } = [];
    public List<(string ExeName, RtssFramerateLimit? RestoredLimit)> RestoredLimitDetails { get; } = [];

    public bool HasProfileWritePermission() => HasWritePermission;

    public bool IsProtectedExecutable(string exeName) => RtssService.CheckProtectedExecutable(exeName);

    public void SetInitialLimit(string exeName, RtssFramerateLimit limit)
    {
        string normalized = Path.GetFileName(exeName.Trim());
        StoredLimits[normalized] = limit.IsCapped ? limit.RoundedFps : null;
        StoredLimitDetails[normalized] = limit;
    }

    public RtssFramerateLimit? GetCurrentFramerateLimit(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return null;
        }

        string normalized = Path.GetFileName(exeName.Trim());
        if (!StoredLimits.TryGetValue(normalized, out int? intLimit) || intLimit is not > 0)
        {
            return null;
        }

        if (StoredLimitDetails.TryGetValue(normalized, out RtssFramerateLimit? detail) && detail is { IsCapped: true })
        {
            return detail;
        }

        return new RtssFramerateLimit(intLimit.Value, 0);
    }

    public bool TryLaunchRtss()
    {
        if (!IsInstalled || !LaunchResult)
        {
            return false;
        }

        IsRunning = true;
        return true;
    }

    public bool ApplyFramerateLimit(string exeName, RtssFramerateLimit targetLimit, out RtssFramerateLimit? previousLimit)
    {
        previousLimit = null;
        if (IsProtectedExecutable(exeName) || FailApply)
        {
            return false;
        }

        previousLimit = GetCurrentFramerateLimit(exeName);
        StoredLimits[exeName] = targetLimit.IsCapped ? targetLimit.RoundedFps : null;
        StoredLimitDetails[exeName] = targetLimit;
        AppliedCalls.Add((exeName, targetLimit.RoundedFps));
        AppliedLimitDetails.Add((exeName, targetLimit));
        return true;
    }

    public bool RestoreFramerateLimit(string exeName, RtssFramerateLimit? previousLimit)
    {
        if (IsProtectedExecutable(exeName) || FailRestore)
        {
            return false;
        }

        StoredLimits[exeName] = previousLimit?.IsCapped == true ? previousLimit.RoundedFps : null;
        StoredLimitDetails[exeName] = previousLimit;
        RestoredCalls.Add((exeName, previousLimit?.IsCapped == true ? previousLimit.RoundedFps : null));
        RestoredLimitDetails.Add((exeName, previousLimit));
        return true;
    }

    public bool RequestProfileWritePermissionElevation() => false;

    public void Dispose()
    {
    }
}

internal sealed class FakeProcessWatcher : IProcessWatcher
{
    public event EventHandler<string>? ProfileProcessStarted;
    public event EventHandler<string>? ProfileProcessExited;

    public IReadOnlyList<string> WatchedExecutables { get; private set; } = [];
    public bool IsRunning { get; private set; }

    public void UpdateWatchedExecutables(IEnumerable<string> exeNames)
    {
        WatchedExecutables = exeNames.ToList();
    }

    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;

    public IReadOnlyList<RunningAppInfo> GetRunningWindowedApps() => [];

    public void SimulateProcessStarted(string exeName) =>
        ProfileProcessStarted?.Invoke(this, exeName);

    public void SimulateProcessExited(string exeName) =>
        ProfileProcessExited?.Invoke(this, exeName);

    public void Dispose() => Stop();
}

internal sealed class FakeConfigStore : IConfigStore
{
    public string DataDirectory { get; set; } = @"C:\FakeConfig";
    public AppConfig Config { get; set; } = new();
    public RecoveryState? Recovery { get; set; }
    public int SaveRecoveryCount { get; private set; }
    public int ClearRecoveryCount { get; private set; }

    public AppConfig LoadConfig() => Config;

    public void SaveConfig(AppConfig config) => Config = config;

    public RecoveryState? LoadRecoveryState() => Recovery;

    public void SaveRecoveryStateAtomic(RecoveryState state)
    {
        SaveRecoveryCount++;
        Recovery = new RecoveryState
        {
            OriginalRefreshRateHz = state.OriginalRefreshRateHz,
            AppliedRefreshRateHz = state.AppliedRefreshRateHz,
            ActiveExeName = state.ActiveExeName,
            RefreshRateWasChanged = state.RefreshRateWasChanged,
            RtssProfileWasModified = state.RtssProfileWasModified,
            PreviousRtssFramerateLimit = state.PreviousRtssFramerateLimit,
            PreviousRtssFramerateLimitDenom = state.PreviousRtssFramerateLimitDenom,
            SavedAtUtc = state.SavedAtUtc
        };
    }

    public void ClearRecoveryState()
    {
        ClearRecoveryCount++;
        Recovery = null;
    }
}
