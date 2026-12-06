using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ConsoleMode.Models;
using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;
using ConsoleMode.UI;
using Microsoft.Win32;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace ConsoleMode;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\ConsoleMode_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\ConsoleMode_ShowWindow_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _shutdownCts;
    private Task? _showWindowListenerTask;
    private bool _ownsMutex;
    private bool _isShuttingDown;

    private IAppLogger _logger = NullAppLogger.Instance;
    private IConfigStore? _configStore;
    private RtssService? _rtssService;
    private ProcessWatcher? _processWatcher;
    private SessionOrchestrator? _orchestrator;
    private TrayManager? _trayManager;
    private MainWindow? _mainWindow;
    private SessionState _lastObservedState = SessionState.Idle;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            if (!TrySignalExistingInstance())
            {
                MessageBox.Show(
                    "ConsoleMode Lite is already running in the system tray.",
                    "ConsoleMode Lite",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            Shutdown();
            return;
        }

        _logger = new AppLogger();
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0";
        _logger.Info("App", $"ConsoleMode Lite v{version} starting on {Environment.OSVersion}. Log file: '{_logger.CurrentLogFilePath}'.");

        RegisterGlobalExceptionHandlers();
        SystemEvents.SessionEnding += OnSystemSessionEnding;

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _shutdownCts = new CancellationTokenSource();
        _showWindowListenerTask = Task.Run(() => ListenForShowWindowSignal(_showWindowEvent, _shutdownCts.Token));

        _configStore = new ConfigStore(_logger);
        IDisplayService displayService = new DisplayService(_logger);
        _rtssService = new RtssService(_logger);
        IVrrProvider vrrProvider = new NoOpVrrProvider();
        IStartupService startupService = new StartupService(_logger);
        _processWatcher = new ProcessWatcher(_logger);

        _orchestrator = new SessionOrchestrator(
            displayService,
            _rtssService,
            _processWatcher,
            vrrProvider,
            _configStore,
            _logger);

        _orchestrator.RecoverIfNeeded();
        _orchestrator.SyncWatchedProcesses();
        _processWatcher.Start();

        LogEnvironmentSnapshot(displayService, _rtssService, _configStore);

        _trayManager = new TrayManager(
            onOpenRequested: () => SafeBeginInvoke(ShowMainWindow),
            onDeactivateRequested: () => SafeBeginInvoke(() => _orchestrator?.Deactivate()),
            onOpenLogsRequested: () => SafeBeginInvoke(OpenLogsFolder),
            onExitRequested: () => SafeBeginInvoke(ShutdownApplication));

        _lastObservedState = _orchestrator.State;
        _orchestrator.StateChanged += OnOrchestratorStateChanged;

        _mainWindow = new MainWindow(
            displayService,
            _rtssService,
            _processWatcher,
            _configStore,
            startupService,
            _orchestrator,
            _logger,
            OpenLogsFolder);

        AppConfig config = _configStore.LoadConfig();
        bool startInTrayArg = e.Args.Any(arg =>
            string.Equals(arg, StartupService.TrayArgument, StringComparison.OrdinalIgnoreCase));

        if (!startInTrayArg && !config.Global.StartMinimizedToTray)
        {
            _mainWindow.Show();
        }
        else
        {
            _logger.Info("App", "Started minimized in system tray.");
        }
    }

    private static bool TrySignalExistingInstance()
    {
        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
            return existingEvent.Set();
        }
        catch
        {
            return false;
        }
    }

    private void ListenForShowWindowSignal(EventWaitHandle showEvent, CancellationToken token)
    {
        WaitHandle[] handles = [showEvent, token.WaitHandle];
        while (!token.IsCancellationRequested)
        {
            int signaledIndex = WaitHandle.WaitAny(handles);
            if (signaledIndex == 0 && !token.IsCancellationRequested)
            {
                _logger.Info("App", "Second instance requested window focus.");
                SafeBeginInvoke(ShowMainWindow);
            }
            else
            {
                break;
            }
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger.Error("App", "Unhandled UI dispatcher exception.", e.Exception);
        TryEmergencyRestore("UI unhandled exception");
    }

    private void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger.Error("App", $"Unhandled AppDomain exception (terminating={e.IsTerminating}).", ex);
        }
        else
        {
            _logger.Error("App", $"Unhandled non-Exception AppDomain error (terminating={e.IsTerminating}).");
        }

        if (e.IsTerminating)
        {
            TryEmergencyRestore("AppDomain terminating exception");
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger.Error("App", "Unobserved background task exception.", e.Exception);
        e.SetObserved();
    }

    private void OnSystemSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _logger.Info("App", $"Windows session ending ({e.Reason}); restoring desktop state.");
        TryEmergencyRestore($"System session ending ({e.Reason})");
    }

    private void TryEmergencyRestore(string reason)
    {
        try
        {
            if (_orchestrator is not null && _orchestrator.State != SessionState.Idle)
            {
                _logger.Warn("App", $"Triggering emergency session restore due to: {reason}.");
                _orchestrator.Deactivate();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("App", $"Emergency restore failed ({reason}).", ex);
        }
    }

    private void OnOrchestratorStateChanged(object? sender, EventArgs e)
    {
        SafeBeginInvoke(() =>
        {
            if (_orchestrator is null || _trayManager is null)
            {
                return;
            }

            SessionState currentState = _orchestrator.State;
            string statusMessage = _orchestrator.LastStatusMessage;
            _trayManager.UpdateStatus(currentState, statusMessage);

            if (!_isShuttingDown &&
                currentState != _lastObservedState &&
                _configStore?.LoadConfig().Global.ShowTrayNotifications == true)
            {
                if (currentState != SessionState.Idle)
                {
                    bool isWarning = statusMessage.Contains("not running", StringComparison.OrdinalIgnoreCase);
                    _trayManager.ShowNotification("ConsoleMode Active", statusMessage, isWarning);
                }
                else if (_lastObservedState != SessionState.Idle)
                {
                    _trayManager.ShowNotification("ConsoleMode", "Restored desktop refresh rate and frame cap.");
                }
            }

            _lastObservedState = currentState;
        });
    }

    private void LogEnvironmentSnapshot(IDisplayService displayService, IRtssService rtssService, IConfigStore configStore)
    {
        try
        {
            DisplayCapabilities caps = displayService.GetPrimaryDisplayCapabilities();
            AppConfig config = configStore.LoadConfig();
            string rates = caps.SupportedRefreshRatesHz.Count > 0
                ? string.Join(", ", caps.SupportedRefreshRatesHz.Select(hz => $"{hz}Hz"))
                : "none";

            _logger.Info(
                "Env",
                $"Display '{caps.DeviceName}': {caps.Width}x{caps.Height} @ {caps.CurrentRefreshRateHz}Hz (Supported: {rates})");
            _logger.Info(
                "Env",
                $"RTSS: installed={rtssService.IsInstalled}, running={rtssService.IsRunning}, writable={rtssService.HasProfileWritePermission()}, dir='{rtssService.InstallDirectory ?? "none"}'");
            _logger.Info(
                "Env",
                $"Profiles loaded: {config.Profiles.Count} ({config.Profiles.Count(p => p.AutoApply && p.TargetFpsMode != TargetFpsMode.Off)} auto-watched).");
        }
        catch (Exception ex)
        {
            _logger.Error("Env", "Failed to capture startup environment snapshot.", ex);
        }
    }

    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(_logger.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _logger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Error("App", $"Failed to open logs folder '{_logger.LogDirectory}'.", ex);
            MessageBox.Show(
                $"Could not open log folder:\n{_logger.LogDirectory}\n\n{ex.Message}",
                "ConsoleMode",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void SafeBeginInvoke(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(action);
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void ShutdownApplication()
    {
        _isShuttingDown = true;
        _logger.Info("App", "Shutdown requested by user.");

        _processWatcher?.Stop();
        _orchestrator?.Deactivate();

        if (_mainWindow is not null)
        {
            _mainWindow.AllowCloseForShutdown();
            _mainWindow.Close();
        }

        _trayManager?.Dispose();
        _orchestrator?.Dispose();
        _rtssService?.Dispose();
        _processWatcher?.Dispose();

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;
        _processWatcher?.Stop();
        TryEmergencyRestore("Application exit");
        SystemEvents.SessionEnding -= OnSystemSessionEnding;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (_orchestrator is not null)
        {
            _orchestrator.StateChanged -= OnOrchestratorStateChanged;
        }

        _shutdownCts?.Cancel();
        try
        {
            _showWindowListenerTask?.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }

        _shutdownCts?.Dispose();
        _showWindowEvent?.Dispose();

        _trayManager?.Dispose();
        _orchestrator?.Dispose();
        _rtssService?.Dispose();
        _processWatcher?.Dispose();
        if (_ownsMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        _singleInstanceMutex?.Dispose();
        _logger.Info("App", "ConsoleMode exited.");
        base.OnExit(e);
    }
}
