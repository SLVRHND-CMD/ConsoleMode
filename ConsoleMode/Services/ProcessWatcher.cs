using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Services;

public sealed class ProcessWatcher : IProcessWatcher
{
    private static readonly HashSet<string> ExcludedWindowExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConsoleMode.exe",
        "LosslessScaling.exe",
        "explorer.exe",
        "ApplicationFrameHost.exe",
        "TextInputHost.exe",
        "SystemSettings.exe",
        "ShellExperienceHost.exe",
        "SearchHost.exe",
        "StartMenuExperienceHost.exe"
    };

    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _exitDebounce;
    private readonly Func<IReadOnlyCollection<string>> _runningProcessNamesProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly IAppLogger _logger;
    private readonly object _sync = new();

    private HashSet<string> _watchedExes = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeDetectedExe;
    private DateTimeOffset? _missingSinceUtc;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private bool _disposed;

    public ProcessWatcher(IAppLogger? logger = null)
        : this(
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            GetRunningProcessExeNames,
            () => DateTimeOffset.UtcNow,
            logger)
    {
    }

    public ProcessWatcher(
        TimeSpan pollInterval,
        TimeSpan exitDebounce,
        Func<IReadOnlyCollection<string>> runningProcessNamesProvider,
        Func<DateTimeOffset> clock,
        IAppLogger? logger = null)
    {
        _pollInterval = pollInterval;
        _exitDebounce = exitDebounce;
        _runningProcessNamesProvider = runningProcessNamesProvider;
        _clock = clock;
        _logger = logger ?? NullAppLogger.Instance;
    }

    public event EventHandler<string>? ProfileProcessStarted;
    public event EventHandler<string>? ProfileProcessExited;

    public void UpdateWatchedExecutables(IEnumerable<string> exeNames)
    {
        HashSet<string> updated;
        lock (_sync)
        {
            _watchedExes = exeNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => Path.GetFileName(name.Trim()))
                .Where(name => !RtssService.CheckProtectedExecutable(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            updated = new HashSet<string>(_watchedExes, StringComparer.OrdinalIgnoreCase);
        }

        _logger.Info(
            "Watcher",
            updated.Count == 0
                ? "Updated watched executables: (none)."
                : $"Updated watched executables ({updated.Count}): {string.Join(", ", updated.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (_pollTask is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(token), token);
        }

        _logger.Info("Watcher", $"ProcessWatcher started (poll={_pollInterval.TotalSeconds:0.#}s, exitDebounce={_exitDebounce.TotalSeconds:0.#}s).");
    }

    public void Stop()
    {
        Task? taskToWait;
        lock (_sync)
        {
            if (_cts is null)
            {
                return;
            }

            _cts.Cancel();
            taskToWait = _pollTask;
            _cts = null;
            _pollTask = null;
        }

        try
        {
            taskToWait?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore task cancellation exceptions during shutdown.
        }

        _logger.Info("Watcher", "ProcessWatcher stopped.");
    }

    public void PollOnce()
    {
        HashSet<string> watchedSnapshot;
        lock (_sync)
        {
            watchedSnapshot = new HashSet<string>(_watchedExes, StringComparer.OrdinalIgnoreCase);
        }

        IReadOnlyCollection<string> runningProcesses;
        try
        {
            runningProcesses = _runningProcessNamesProvider();
        }
        catch (Exception ex)
        {
            _logger.Error("Watcher", "Failed to enumerate running processes during poll.", ex);
            return;
        }

        var runningSet = runningProcesses as HashSet<string>
            ?? new HashSet<string>(runningProcesses, StringComparer.OrdinalIgnoreCase);

        string? startedExe = null;
        string? exitedExe = null;
        string? missingStartedExe = null;
        string? recoveredBeforeDebounceExe = null;
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            if (_activeDetectedExe is not null)
            {
                if (runningSet.Contains(_activeDetectedExe))
                {
                    if (_missingSinceUtc is not null)
                    {
                        recoveredBeforeDebounceExe = _activeDetectedExe;
                    }

                    _missingSinceUtc = null;
                }
                else
                {
                    if (_missingSinceUtc is null)
                    {
                        _missingSinceUtc = now;
                        missingStartedExe = _activeDetectedExe;
                    }

                    if (now - _missingSinceUtc.Value >= _exitDebounce)
                    {
                        exitedExe = _activeDetectedExe;
                        _activeDetectedExe = null;
                        _missingSinceUtc = null;
                    }
                }
            }

            if (_activeDetectedExe is null)
            {
                string? matchedExe = watchedSnapshot.FirstOrDefault(runningSet.Contains);
                if (matchedExe is not null)
                {
                    _activeDetectedExe = matchedExe;
                    _missingSinceUtc = null;
                    startedExe = matchedExe;
                }
            }
        }

        if (recoveredBeforeDebounceExe is not null)
        {
            _logger.Info("Watcher", $"Process '{recoveredBeforeDebounceExe}' reappeared before exit debounce elapsed.");
        }

        if (missingStartedExe is not null && exitedExe is null)
        {
            _logger.Info("Watcher", $"Process '{missingStartedExe}' is no longer running; starting {_exitDebounce.TotalSeconds:0.#}s exit debounce.");
        }

        if (exitedExe is not null)
        {
            _logger.Info("Watcher", $"Confirmed exit for '{exitedExe}'.");
            ProfileProcessExited?.Invoke(this, exitedExe);
        }

        if (startedExe is not null)
        {
            _logger.Info("Watcher", $"Detected launch of watched executable '{startedExe}'.");
            ProfileProcessStarted?.Invoke(this, startedExe);
        }
    }

    public IReadOnlyList<RunningAppInfo> GetRunningWindowedApps()
    {
        var results = new List<RunningAppInfo>();
        var seenExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            int titleLength = GetWindowTextLengthW(hwnd);
            if (titleLength <= 0)
            {
                return true;
            }

            var titleBuilder = new StringBuilder(titleLength + 1);
            if (GetWindowTextW(hwnd, titleBuilder, titleBuilder.Capacity) <= 0)
            {
                return true;
            }

            string title = titleBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
            {
                return true;
            }

            try
            {
                using Process proc = Process.GetProcessById((int)pid);
                string exeName = proc.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? proc.ProcessName
                    : $"{proc.ProcessName}.exe";

                if (ExcludedWindowExes.Contains(exeName) || RtssService.CheckProtectedExecutable(exeName))
                {
                    return true;
                }

                if (seenExes.Add(exeName))
                {
                    results.Add(new RunningAppInfo(exeName, title, (int)pid));
                }
            }
            catch
            {
                // Process exited or access denied (elevated/system process).
            }

            return true;
        }, IntPtr.Zero);

        return results.OrderBy(app => app.WindowTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            PollOnce();
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                PollOnce();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation on Stop().
        }
    }

    private static IReadOnlyCollection<string> GetRunningProcessExeNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                {
                    names.Add($"{proc.ProcessName}.exe");
                }
            }
            catch
            {
                // Ignore transient errors.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return names;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);
}
