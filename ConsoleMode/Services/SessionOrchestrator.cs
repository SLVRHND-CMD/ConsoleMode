using ConsoleMode.Models;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Services;

public enum SessionState
{
    Idle,
    ActiveAuto,
    ActiveManual
}

public sealed record SessionVerificationResult(
    bool RtssInstalled,
    bool RtssRunning,
    bool RtssWritable,
    int CurrentDisplayHz,
    int? ExpectedDisplayHz,
    bool DisplayHzMatchesTarget,
    int? ActiveRtssLimitReadback,
    int? ExpectedFpsLimit,
    bool RtssLimitMatchesTarget,
    int? LosslessScalingRtssLimit,
    string Summary);

public sealed class SessionOrchestrator : IDisposable
{
    private readonly IDisplayService _displayService;
    private readonly IRtssService _rtssService;
    private readonly IProcessWatcher _processWatcher;
    private readonly IVrrProvider _vrrProvider;
    private readonly IConfigStore _configStore;
    private readonly IAppLogger _logger;
    private readonly object _stateLock = new();

    private RecoveryState? _currentRecovery;
    private bool _disposed;

    public SessionOrchestrator(
        IDisplayService displayService,
        IRtssService rtssService,
        IProcessWatcher processWatcher,
        IVrrProvider vrrProvider,
        IConfigStore configStore,
        IAppLogger? logger = null)
    {
        _displayService = displayService;
        _rtssService = rtssService;
        _processWatcher = processWatcher;
        _vrrProvider = vrrProvider;
        _configStore = configStore;
        _logger = logger ?? NullAppLogger.Instance;

        _processWatcher.ProfileProcessStarted += OnProfileProcessStarted;
        _processWatcher.ProfileProcessExited += OnProfileProcessExited;
    }

    public event EventHandler? StateChanged;

    public SessionState State { get; private set; } = SessionState.Idle;
    public GameProfile? ActiveProfile { get; private set; }
    public int? ActiveTargetRefreshRateHz { get; private set; }
    public string LastStatusMessage { get; private set; } = "Ready";

    public void SyncWatchedProcesses()
    {
        AppConfig config = _configStore.LoadConfig();
        var watched = new HashSet<string>(
            config.Profiles
                .Where(p => p.AutoApply &&
                            p.TargetFpsMode != TargetFpsMode.Off &&
                            !_rtssService.IsProtectedExecutable(p.ExeName))
                .Select(p => p.ExeName),
            StringComparer.OrdinalIgnoreCase);

        lock (_stateLock)
        {
            if (State != SessionState.Idle &&
                ActiveProfile is not null &&
                !_rtssService.IsProtectedExecutable(ActiveProfile.ExeName))
            {
                watched.Add(ActiveProfile.ExeName);
            }
        }

        _processWatcher.UpdateWatchedExecutables(watched);
    }

    public bool RecoverIfNeeded()
    {
        bool recovered = false;

        lock (_stateLock)
        {
            RecoveryState? recovery = _configStore.LoadRecoveryState();
            if (recovery is null)
            {
                return false;
            }

            _logger.Warn(
                "Recovery",
                $"Found stale recovery state for '{recovery.ActiveExeName}' saved at {recovery.SavedAtUtc:O} (origHz={recovery.OriginalRefreshRateHz}, rtssModified={recovery.RtssProfileWasModified}, hzChanged={recovery.RefreshRateWasChanged}).");

            if (recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
            {
                _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
                recovered = true;
            }

            if (recovery.RtssProfileWasModified &&
                !string.IsNullOrWhiteSpace(recovery.ActiveExeName) &&
                !_rtssService.IsProtectedExecutable(recovery.ActiveExeName))
            {
                _rtssService.RestoreFramerateLimit(recovery.ActiveExeName, recovery.PreviousRtssFramerateLimit);
                recovered = true;
            }

            _configStore.ClearRecoveryState();
            _currentRecovery = null;
            State = SessionState.Idle;
            ActiveProfile = null;
            ActiveTargetRefreshRateHz = null;
            LastStatusMessage = recovered
                ? "Recovered display and frame cap after unexpected exit."
                : "Ready";
        }

        if (recovered)
        {
            _logger.Info("Recovery", "Crash recovery completed cleanly.");
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
        return recovered;
    }

    public bool ActivateProfile(GameProfile profile, bool isManual)
    {
        ArgumentNullException.ThrowIfNull(profile);

        bool shouldRaise = false;
        bool activated = false;

        lock (_stateLock)
        {
            if (profile.TargetFpsMode == TargetFpsMode.Off)
            {
                LastStatusMessage = "Profile target mode is Off.";
                _logger.Info("Session", $"Skipped activation for '{profile.ExeName}': TargetFpsMode is Off.");
                return false;
            }

            if (_rtssService.IsProtectedExecutable(profile.ExeName))
            {
                LastStatusMessage = $"Blocked protected process '{profile.ExeName}'.";
                _logger.Warn("Session", LastStatusMessage);
                return false;
            }

            if (State != SessionState.Idle)
            {
                DeactivateInternal();
            }

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
            {
                LastStatusMessage = $"Monitor ({caps.MaxRefreshRateHz}Hz max) does not support {profile.TargetFpsMode}.";
                _logger.Warn("Session", $"Activation blocked for '{profile.ExeName}': {LastStatusMessage}");
                return false;
            }

            int targetFps = DisplayCapabilities.GetTargetFps(profile.TargetFpsMode);
            int? targetHz = caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);

            var recovery = new RecoveryState
            {
                OriginalRefreshRateHz = caps.CurrentRefreshRateHz,
                ActiveExeName = profile.ExeName,
                RefreshRateWasChanged = false,
                RtssProfileWasModified = false,
                SavedAtUtc = DateTime.UtcNow
            };

            // Persist recovery snapshot before mutating RTSS or display mode.
            _configStore.SaveRecoveryStateAtomic(recovery);

            bool rtssApplied = _rtssService.ApplyFramerateLimit(profile.ExeName, targetFps, out int? previousLimit);
            if (!rtssApplied)
            {
                _configStore.ClearRecoveryState();
                LastStatusMessage = "Could not apply RTSS frame limit. Check RTSS installation and permissions.";
                _logger.Error("Session", $"Activation failed for '{profile.ExeName}': RTSS ApplyFramerateLimit returned false.");
                shouldRaise = true;
                goto Done;
            }

            recovery.RtssProfileWasModified = true;
            recovery.PreviousRtssFramerateLimit = previousLimit;
            _configStore.SaveRecoveryStateAtomic(recovery);

            if (targetHz.HasValue && targetHz.Value != caps.CurrentRefreshRateHz)
            {
                bool hzChanged = _displayService.SetRefreshRate(targetHz.Value);
                if (!hzChanged)
                {
                    _rtssService.RestoreFramerateLimit(profile.ExeName, previousLimit);
                    _configStore.ClearRecoveryState();
                    LastStatusMessage = $"Failed to switch monitor to {targetHz.Value}Hz.";
                    _logger.Error("Session", $"Activation failed for '{profile.ExeName}': {LastStatusMessage}");
                    shouldRaise = true;
                    goto Done;
                }

                recovery.RefreshRateWasChanged = true;
                _configStore.SaveRecoveryStateAtomic(recovery);
            }

            if (profile.SyncStrategy == SyncStrategy.Vrr && _vrrProvider.IsSupported)
            {
                _vrrProvider.TrySetVrrEnabled(true);
            }

            bool rtssRunning = _rtssService.IsRunning;
            _currentRecovery = recovery;
            State = isManual ? SessionState.ActiveManual : SessionState.ActiveAuto;
            ActiveProfile = profile;
            ActiveTargetRefreshRateHz = targetHz;
            string statusBase = targetHz.HasValue
                ? $"Active: {profile.DisplayName} ({targetFps} FPS @ {targetHz.Value}Hz)"
                : $"Active: {profile.DisplayName} ({targetFps} FPS / VRR)";
            LastStatusMessage = rtssRunning
                ? statusBase
                : $"{statusBase} (RTSS not running!)";

            _logger.Info(
                "Session",
                $"Activated {(isManual ? "Manual" : "Auto")} session for '{profile.DisplayName}' ({profile.ExeName}): mode={profile.TargetFpsMode}, sync={profile.SyncStrategy}, targetFps={targetFps}, targetHz={targetHz?.ToString() ?? "VRR"}, origHz={recovery.OriginalRefreshRateHz}, rtssRunning={rtssRunning}.");

            if (!rtssRunning)
            {
                _logger.Warn("Session", $"Session for '{profile.ExeName}' is active while RTSS.exe is not running.");
            }

            activated = true;
            shouldRaise = true;
        }

    Done:
        if (activated)
        {
            SyncWatchedProcesses();
        }

        if (shouldRaise)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return activated;
    }

    public bool ReapplyIfActive(GameProfile updatedProfile)
    {
        ArgumentNullException.ThrowIfNull(updatedProfile);

        bool shouldRaise = false;
        bool result = false;

        lock (_stateLock)
        {
            if (State == SessionState.Idle || ActiveProfile is null || ActiveProfile.Id != updatedProfile.Id)
            {
                return false;
            }

            if (updatedProfile.TargetFpsMode == TargetFpsMode.Off)
            {
                _logger.Info("Session", $"Active profile '{updatedProfile.ExeName}' changed to Off; deactivating session.");
                result = DeactivateInternal();
                shouldRaise = result;
                goto Done;
            }

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy))
            {
                LastStatusMessage = $"Monitor ({caps.MaxRefreshRateHz}Hz max) does not support {updatedProfile.TargetFpsMode}.";
                _logger.Warn("Session", $"Hot-reload skipped for '{updatedProfile.ExeName}': {LastStatusMessage}");
                shouldRaise = true;
                goto Done;
            }

            int targetFps = DisplayCapabilities.GetTargetFps(updatedProfile.TargetFpsMode);
            int? targetHz = caps.GetBestRefreshRateHz(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy);

            if (!_rtssService.ApplyFramerateLimit(updatedProfile.ExeName, targetFps, out _))
            {
                LastStatusMessage = "Could not update RTSS frame limit for active session.";
                _logger.Error("Session", $"Hot-reload failed for '{updatedProfile.ExeName}': RTSS ApplyFramerateLimit returned false.");
                shouldRaise = true;
                goto Done;
            }

            int originalHz = _currentRecovery?.OriginalRefreshRateHz > 0
                ? _currentRecovery.OriginalRefreshRateHz
                : caps.CurrentRefreshRateHz;

            if (targetHz.HasValue)
            {
                if (targetHz.Value != caps.CurrentRefreshRateHz)
                {
                    if (!_displayService.SetRefreshRate(targetHz.Value))
                    {
                        LastStatusMessage = $"Failed to switch monitor to {targetHz.Value}Hz.";
                        _logger.Error("Session", $"Hot-reload failed for '{updatedProfile.ExeName}': {LastStatusMessage}");
                        shouldRaise = true;
                        goto Done;
                    }
                }

                if (_currentRecovery is not null)
                {
                    _currentRecovery.RefreshRateWasChanged = targetHz.Value != originalHz;
                    _configStore.SaveRecoveryStateAtomic(_currentRecovery);
                }
            }
            else if (_currentRecovery is not null && _currentRecovery.RefreshRateWasChanged && originalHz > 0)
            {
                // Switched active session from fixed Hz to VRR; restore desktop Hz cleanly.
                if (_displayService.SetRefreshRate(originalHz))
                {
                    _currentRecovery.RefreshRateWasChanged = false;
                    _configStore.SaveRecoveryStateAtomic(_currentRecovery);
                }
            }

            if (updatedProfile.SyncStrategy == SyncStrategy.Vrr && _vrrProvider.IsSupported)
            {
                _vrrProvider.TrySetVrrEnabled(true);
            }

            ActiveProfile = updatedProfile;
            ActiveTargetRefreshRateHz = targetHz;
            bool rtssRunning = _rtssService.IsRunning;
            string statusBase = targetHz.HasValue
                ? $"Active: {updatedProfile.DisplayName} ({targetFps} FPS @ {targetHz.Value}Hz)"
                : $"Active: {updatedProfile.DisplayName} ({targetFps} FPS / VRR)";
            LastStatusMessage = rtssRunning
                ? statusBase
                : $"{statusBase} (RTSS not running!)";

            _logger.Info(
                "Session",
                $"Hot-reloaded active session for '{updatedProfile.ExeName}': mode={updatedProfile.TargetFpsMode}, sync={updatedProfile.SyncStrategy}, targetFps={targetFps}, targetHz={targetHz?.ToString() ?? "VRR"}.");

            result = true;
            shouldRaise = true;
        }

    Done:
        if (shouldRaise)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    public bool Deactivate()
    {
        bool deactivated;
        lock (_stateLock)
        {
            deactivated = DeactivateInternal();
        }

        if (deactivated)
        {
            SyncWatchedProcesses();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return deactivated;
    }

    public SessionVerificationResult VerifyCurrentState()
    {
        DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
        bool rtssInstalled = _rtssService.IsInstalled;
        bool rtssRunning = _rtssService.IsRunning;
        bool rtssWritable = _rtssService.HasProfileWritePermission();
        int? lossLessLimit = rtssInstalled ? _rtssService.GetCurrentFramerateLimit("LosslessScaling.exe") : null;

        SessionState state;
        GameProfile? activeProfile;
        int? expectedHz;
        lock (_stateLock)
        {
            state = State;
            activeProfile = ActiveProfile;
            expectedHz = ActiveTargetRefreshRateHz;
        }

        int? expectedFps = activeProfile is not null
            ? DisplayCapabilities.GetTargetFps(activeProfile.TargetFpsMode)
            : null;
        int? activeLimit = activeProfile is not null && rtssInstalled
            ? _rtssService.GetCurrentFramerateLimit(activeProfile.ExeName)
            : null;

        bool hzMatches = state == SessionState.Idle ||
                         !expectedHz.HasValue ||
                         caps.CurrentRefreshRateHz == expectedHz.Value;

        bool rtssMatches = state == SessionState.Idle ||
                           !expectedFps.HasValue ||
                           activeLimit == expectedFps.Value;

        string summary;
        if (!rtssInstalled)
        {
            summary = $"RTSS not installed | Display: {caps.CurrentRefreshRateHz}Hz";
        }
        else if (!rtssRunning)
        {
            summary = $"RTSS.exe is not running | Display: {caps.CurrentRefreshRateHz}Hz";
        }
        else if (lossLessLimit is > 0)
        {
            summary = $"Warning: LosslessScaling.exe has an RTSS cap ({lossLessLimit} FPS) — frame generation may stutter";
            _logger.Warn("Verify", summary);
        }
        else if (state == SessionState.Idle || activeProfile is null)
        {
            summary = $"Verified Idle | RTSS running & writable | Display: {caps.CurrentRefreshRateHz}Hz (Max {caps.MaxRefreshRateHz}Hz)";
        }
        else
        {
            var issues = new List<string>();
            if (!hzMatches)
            {
                issues.Add($"Display is {caps.CurrentRefreshRateHz}Hz (expected {expectedHz}Hz — game may have overridden refresh rate)");
            }

            if (!rtssMatches)
            {
                issues.Add($"RTSS limit readback is {activeLimit?.ToString() ?? "uncapped"} (expected {expectedFps})");
            }

            if (issues.Count > 0)
            {
                summary = "Verification Warning: " + string.Join("; ", issues);
                _logger.Warn("Verify", $"{activeProfile.ExeName}: {summary}");
            }
            else
            {
                string hzLabel = expectedHz.HasValue ? $"{caps.CurrentRefreshRateHz}Hz" : $"{caps.CurrentRefreshRateHz}Hz (VRR)";
                summary = $"Verified: {activeProfile.ExeName} capped at {activeLimit} FPS @ {hzLabel} | LosslessScaling uncapped";
                _logger.Info("Verify", summary);
            }
        }

        return new SessionVerificationResult(
            RtssInstalled: rtssInstalled,
            RtssRunning: rtssRunning,
            RtssWritable: rtssWritable,
            CurrentDisplayHz: caps.CurrentRefreshRateHz,
            ExpectedDisplayHz: expectedHz,
            DisplayHzMatchesTarget: hzMatches,
            ActiveRtssLimitReadback: activeLimit,
            ExpectedFpsLimit: expectedFps,
            RtssLimitMatchesTarget: rtssMatches,
            LosslessScalingRtssLimit: lossLessLimit,
            Summary: summary);
    }

    private bool DeactivateInternal()
    {
        RecoveryState? recovery = _currentRecovery ?? _configStore.LoadRecoveryState();
        if (State == SessionState.Idle && recovery is null)
        {
            return false;
        }

        AppConfig config = _configStore.LoadConfig();
        string? prevExe = ActiveProfile?.ExeName ?? recovery?.ActiveExeName;

        if (recovery is not null)
        {
            if (recovery.RtssProfileWasModified &&
                !string.IsNullOrWhiteSpace(recovery.ActiveExeName) &&
                !_rtssService.IsProtectedExecutable(recovery.ActiveExeName))
            {
                _rtssService.RestoreFramerateLimit(recovery.ActiveExeName, recovery.PreviousRtssFramerateLimit);
            }

            if (recovery.RefreshRateWasChanged &&
                recovery.OriginalRefreshRateHz > 0 &&
                config.Global.RestoreRefreshRateOnExit)
            {
                _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
            }
        }

        _configStore.ClearRecoveryState();
        _currentRecovery = null;
        State = SessionState.Idle;
        ActiveProfile = null;
        ActiveTargetRefreshRateHz = null;
        LastStatusMessage = "Ready";
        _logger.Info("Session", $"Deactivated session for '{prevExe ?? "unknown"}'; restored desktop state.");
        return true;
    }

    private void OnProfileProcessStarted(object? sender, string exeName)
    {
        GameProfile? matchingProfile;
        lock (_stateLock)
        {
            if (State != SessionState.Idle)
            {
                _logger.Info("Session", $"Ignored auto-start for '{exeName}' because session state is {State}.");
                return;
            }

            AppConfig config = _configStore.LoadConfig();
            matchingProfile = config.Profiles.FirstOrDefault(p =>
                p.AutoApply &&
                p.TargetFpsMode != TargetFpsMode.Off &&
                string.Equals(p.ExeName, exeName, StringComparison.OrdinalIgnoreCase));
        }

        if (matchingProfile is not null)
        {
            ActivateProfile(matchingProfile, isManual: false);
        }
    }

    private void OnProfileProcessExited(object? sender, string exeName)
    {
        bool shouldDeactivate;
        lock (_stateLock)
        {
            shouldDeactivate = State != SessionState.Idle &&
                               ActiveProfile is not null &&
                               string.Equals(ActiveProfile.ExeName, exeName, StringComparison.OrdinalIgnoreCase);
        }

        if (shouldDeactivate)
        {
            _logger.Info("Session", $"Active game '{exeName}' exited; deactivating session.");
            Deactivate();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _processWatcher.ProfileProcessStarted -= OnProfileProcessStarted;
        _processWatcher.ProfileProcessExited -= OnProfileProcessExited;
    }
}
