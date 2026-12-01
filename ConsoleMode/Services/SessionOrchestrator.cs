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
    private RtssFramerateLimit? _activeTargetLimit;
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
        bool anyRestoreFailed = false;

        lock (_stateLock)
        {
            RecoveryState? recovery = _configStore.LoadRecoveryState();
            if (recovery is null)
            {
                return false;
            }

            _logger.Warn(
                "Recovery",
                $"Found stale recovery state for '{recovery.ActiveExeName}' saved at {recovery.SavedAtUtc:O} (origHz={recovery.OriginalRefreshRateHz}, appliedHz={recovery.AppliedRefreshRateHz?.ToString() ?? "none"}, rtssModified={recovery.RtssProfileWasModified}, hzChanged={recovery.RefreshRateWasChanged}).");

            if (recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
            {
                DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
                if (recovery.AppliedRefreshRateHz.HasValue &&
                    caps.CurrentRefreshRateHz != recovery.AppliedRefreshRateHz.Value)
                {
                    _logger.Info(
                        "Recovery",
                        $"Skipped display restore: current display is {caps.CurrentRefreshRateHz}Hz (expected applied {recovery.AppliedRefreshRateHz.Value}Hz); likely already reverted.");
                    recovery.RefreshRateWasChanged = false;
                    recovery.AppliedRefreshRateHz = null;
                }
                else
                {
                    bool hzOk = _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
                    if (hzOk)
                    {
                        recovery.RefreshRateWasChanged = false;
                        recovery.AppliedRefreshRateHz = null;
                        recovered = true;
                    }
                    else
                    {
                        anyRestoreFailed = true;
                        _logger.Error("Recovery", $"Failed to restore display refresh rate to {recovery.OriginalRefreshRateHz}Hz.");
                    }
                }
            }

            if (recovery.RtssProfileWasModified &&
                !string.IsNullOrWhiteSpace(recovery.ActiveExeName) &&
                !_rtssService.IsProtectedExecutable(recovery.ActiveExeName))
            {
                RtssFramerateLimit? previousLimit = recovery.PreviousRtssFramerateLimit is > 0
                    ? new RtssFramerateLimit(
                        recovery.PreviousRtssFramerateLimit.Value,
                        recovery.PreviousRtssFramerateLimitDenom ?? 0)
                    : null;

                bool rtssOk = _rtssService.RestoreFramerateLimit(recovery.ActiveExeName, previousLimit);
                if (rtssOk)
                {
                    recovery.RtssProfileWasModified = false;
                    recovered = true;
                }
                else
                {
                    anyRestoreFailed = true;
                    _logger.Error("Recovery", $"Failed to restore RTSS frame cap for '{recovery.ActiveExeName}'.");
                }
            }

            State = SessionState.Idle;
            ActiveProfile = null;
            ActiveTargetRefreshRateHz = null;
            _activeTargetLimit = null;

            if (!anyRestoreFailed)
            {
                _configStore.ClearRecoveryState();
                _currentRecovery = null;
                LastStatusMessage = recovered
                    ? "Recovered display and frame cap after unexpected exit."
                    : "Ready";
            }
            else
            {
                _configStore.SaveRecoveryStateAtomic(recovery);
                _currentRecovery = recovery;
                LastStatusMessage = "Warning: Could not fully restore previous display/RTSS state. Recovery snapshot kept for retry.";
                _logger.Warn("Recovery", LastStatusMessage);
            }
        }

        if (recovered && !anyRestoreFailed)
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
        bool needWatcherSync = false;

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

            DisplayCapabilities preCaps = _displayService.GetPrimaryDisplayCapabilities();
            if (!preCaps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
            {
                LastStatusMessage = $"Monitor ({preCaps.MaxRefreshRateHz}Hz max) does not support {profile.TargetFpsMode}.";
                _logger.Warn("Session", $"Activation blocked for '{profile.ExeName}': {LastStatusMessage}");
                return false;
            }

            if (State != SessionState.Idle)
            {
                (bool fullyRestored, bool changed) = DeactivateInternal();
                if (changed)
                {
                    shouldRaise = true;
                    needWatcherSync = true;
                }

                if (!fullyRestored)
                {
                    _logger.Warn("Session", $"Aborted activation of '{profile.ExeName}' because previous session restore did not complete.");
                    goto Done;
                }
            }

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
            {
                LastStatusMessage = $"Monitor ({caps.MaxRefreshRateHz}Hz max) does not support {profile.TargetFpsMode}.";
                _logger.Warn("Session", $"Activation blocked for '{profile.ExeName}': {LastStatusMessage}");
                goto Done;
            }

            int? targetHz = caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);
            RtssFramerateLimit targetLimit = caps.GetTargetFramerateLimit(profile.TargetFpsMode, profile.SyncStrategy, targetHz);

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

            bool rtssApplied = _rtssService.ApplyFramerateLimit(profile.ExeName, targetLimit, out RtssFramerateLimit? previousLimit);
            if (!rtssApplied)
            {
                _configStore.ClearRecoveryState();
                LastStatusMessage = "Could not apply RTSS frame limit. Check RTSS installation and permissions.";
                _logger.Error("Session", $"Activation failed for '{profile.ExeName}': RTSS ApplyFramerateLimit returned false.");
                shouldRaise = true;
                goto Done;
            }

            recovery.RtssProfileWasModified = true;
            recovery.PreviousRtssFramerateLimit = previousLimit?.IsCapped == true ? previousLimit.Limit : null;
            recovery.PreviousRtssFramerateLimitDenom = previousLimit?.IsCapped == true && previousLimit.Denominator > 1
                ? previousLimit.Denominator
                : null;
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
                recovery.AppliedRefreshRateHz = targetHz.Value;
                _configStore.SaveRecoveryStateAtomic(recovery);
            }

            if (profile.SyncStrategy == SyncStrategy.Vrr && _vrrProvider.IsSupported)
            {
                _vrrProvider.TrySetVrrEnabled(true);
            }

            GameProfile profileSnapshot = profile.Clone();
            bool rtssRunning = _rtssService.IsRunning;
            _currentRecovery = recovery;
            State = isManual ? SessionState.ActiveManual : SessionState.ActiveAuto;
            ActiveProfile = profileSnapshot;
            ActiveTargetRefreshRateHz = targetHz;
            _activeTargetLimit = targetLimit;
            string fpsLabel = targetLimit.FormatDisplay();
            string statusBase = targetHz.HasValue
                ? $"Active: {profileSnapshot.DisplayName} ({fpsLabel} @ {targetHz.Value}Hz)"
                : $"Active: {profileSnapshot.DisplayName} ({fpsLabel} / VRR)";
            LastStatusMessage = rtssRunning
                ? statusBase
                : $"{statusBase} (RTSS not running!)";

            _logger.Info(
                "Session",
                $"Activated {(isManual ? "Manual" : "Auto")} session for '{profileSnapshot.DisplayName}' ({profileSnapshot.ExeName}): mode={profileSnapshot.TargetFpsMode}, sync={profileSnapshot.SyncStrategy}, targetFps={fpsLabel} ({targetLimit.Limit}/{targetLimit.Denominator}), targetHz={targetHz?.ToString() ?? "VRR"}, origHz={recovery.OriginalRefreshRateHz}, rtssRunning={rtssRunning}.");

            if (!rtssRunning)
            {
                _logger.Warn("Session", $"Session for '{profileSnapshot.ExeName}' is active while RTSS.exe is not running.");
            }

            activated = true;
            shouldRaise = true;
        }

    Done:
        if (activated || needWatcherSync)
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
        bool needWatcherSync = false;

        lock (_stateLock)
        {
            if (State == SessionState.Idle || ActiveProfile is null || ActiveProfile.Id != updatedProfile.Id)
            {
                return false;
            }

            if (updatedProfile.TargetFpsMode == TargetFpsMode.Off)
            {
                _logger.Info("Session", $"Active profile '{updatedProfile.ExeName}' changed to Off; deactivating session.");
                (bool fullyRestored, bool changed) = DeactivateInternal();
                result = fullyRestored;
                shouldRaise = changed;
                needWatcherSync = changed;
                goto Done;
            }

            if (_rtssService.IsProtectedExecutable(updatedProfile.ExeName))
            {
                LastStatusMessage = $"Blocked protected process '{updatedProfile.ExeName}'.";
                _logger.Warn("Session", LastStatusMessage);
                shouldRaise = true;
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

            int? targetHz = caps.GetBestRefreshRateHz(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy);
            RtssFramerateLimit targetLimit = caps.GetTargetFramerateLimit(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy, targetHz);

            if (!_rtssService.ApplyFramerateLimit(updatedProfile.ExeName, targetLimit, out _))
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
                    _currentRecovery.AppliedRefreshRateHz = _currentRecovery.RefreshRateWasChanged ? targetHz.Value : null;
                    _configStore.SaveRecoveryStateAtomic(_currentRecovery);
                }
            }
            else if (_currentRecovery is not null && _currentRecovery.RefreshRateWasChanged && originalHz > 0)
            {
                // Switched active session from fixed Hz to VRR; restore desktop Hz cleanly.
                if (_displayService.SetRefreshRate(originalHz))
                {
                    _currentRecovery.RefreshRateWasChanged = false;
                    _currentRecovery.AppliedRefreshRateHz = null;
                    _configStore.SaveRecoveryStateAtomic(_currentRecovery);
                }
            }

            if (updatedProfile.SyncStrategy == SyncStrategy.Vrr && _vrrProvider.IsSupported)
            {
                _vrrProvider.TrySetVrrEnabled(true);
            }

            GameProfile profileSnapshot = updatedProfile.Clone();
            ActiveProfile = profileSnapshot;
            ActiveTargetRefreshRateHz = targetHz;
            _activeTargetLimit = targetLimit;
            bool rtssRunning = _rtssService.IsRunning;
            string fpsLabel = targetLimit.FormatDisplay();
            string statusBase = targetHz.HasValue
                ? $"Active: {profileSnapshot.DisplayName} ({fpsLabel} @ {targetHz.Value}Hz)"
                : $"Active: {profileSnapshot.DisplayName} ({fpsLabel} / VRR)";
            LastStatusMessage = rtssRunning
                ? statusBase
                : $"{statusBase} (RTSS not running!)";

            _logger.Info(
                "Session",
                $"Hot-reloaded active session for '{profileSnapshot.ExeName}': mode={profileSnapshot.TargetFpsMode}, sync={profileSnapshot.SyncStrategy}, targetFps={fpsLabel} ({targetLimit.Limit}/{targetLimit.Denominator}), targetHz={targetHz?.ToString() ?? "VRR"}.");

            result = true;
            shouldRaise = true;
        }

    Done:
        if (needWatcherSync)
        {
            SyncWatchedProcesses();
        }

        if (shouldRaise)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    public bool Deactivate()
    {
        bool fullyRestored;
        bool changed;
        lock (_stateLock)
        {
            (fullyRestored, changed) = DeactivateInternal();
        }

        if (changed)
        {
            SyncWatchedProcesses();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return fullyRestored;
    }

    public SessionVerificationResult VerifyCurrentState()
    {
        DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
        bool rtssInstalled = _rtssService.IsInstalled;
        bool rtssRunning = _rtssService.IsRunning;
        bool rtssWritable = _rtssService.HasProfileWritePermission();
        RtssFramerateLimit? lossLessLimit = rtssInstalled ? _rtssService.GetCurrentFramerateLimit("LosslessScaling.exe") : null;

        SessionState state;
        GameProfile? activeProfile;
        int? expectedHz;
        RtssFramerateLimit? activeTargetLimit;
        lock (_stateLock)
        {
            state = State;
            activeProfile = ActiveProfile;
            expectedHz = ActiveTargetRefreshRateHz;
            activeTargetLimit = _activeTargetLimit;
        }

        RtssFramerateLimit? expectedLimit = activeProfile is not null
            ? activeTargetLimit ?? new RtssFramerateLimit(DisplayCapabilities.GetTargetFps(activeProfile.TargetFpsMode))
            : null;
        RtssFramerateLimit? activeLimit = activeProfile is not null && rtssInstalled
            ? _rtssService.GetCurrentFramerateLimit(activeProfile.ExeName)
            : null;

        bool hzMatches = state == SessionState.Idle ||
                         !expectedHz.HasValue ||
                         caps.CurrentRefreshRateHz == expectedHz.Value;

        bool rtssMatches = state == SessionState.Idle ||
                           expectedLimit is null ||
                           !expectedLimit.IsCapped ||
                           (activeLimit is not null &&
                            activeLimit.IsCapped &&
                            Math.Abs(activeLimit.EffectiveFps - expectedLimit.EffectiveFps) <= 0.05);

        int? lossLessRounded = lossLessLimit?.IsCapped == true ? lossLessLimit.RoundedFps : null;
        int? activeRounded = activeLimit?.IsCapped == true ? activeLimit.RoundedFps : null;
        int? expectedRounded = expectedLimit?.IsCapped == true ? expectedLimit.RoundedFps : null;

        string summary;
        if (!rtssInstalled)
        {
            summary = $"RTSS not installed | Display: {caps.CurrentRefreshRateHz}Hz";
        }
        else if (!rtssRunning)
        {
            summary = $"RTSS.exe is not running | Display: {caps.CurrentRefreshRateHz}Hz";
        }
        else if (lossLessLimit?.IsCapped == true)
        {
            summary = $"Warning: LosslessScaling.exe has an RTSS cap ({lossLessLimit.FormatDisplay()}) — frame generation may stutter";
            _logger.Warn("Verify", summary);
        }
        else if (!rtssWritable)
        {
            summary = $"RTSS Profiles folder is not writable | Display: {caps.CurrentRefreshRateHz}Hz";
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
                issues.Add($"RTSS limit readback is {activeLimit?.FormatDisplay() ?? "uncapped"} (expected {expectedLimit?.FormatDisplay() ?? "uncapped"})");
            }

            if (issues.Count > 0)
            {
                summary = "Verification Warning: " + string.Join("; ", issues);
                _logger.Warn("Verify", $"{activeProfile.ExeName}: {summary}");
            }
            else
            {
                string hzLabel = expectedHz.HasValue ? $"{caps.CurrentRefreshRateHz}Hz" : $"{caps.CurrentRefreshRateHz}Hz (VRR)";
                summary = $"Verified: {activeProfile.ExeName} capped at {activeLimit?.FormatDisplay() ?? "uncapped"} @ {hzLabel} | LosslessScaling uncapped";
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
            ActiveRtssLimitReadback: activeRounded,
            ExpectedFpsLimit: expectedRounded,
            RtssLimitMatchesTarget: rtssMatches,
            LosslessScalingRtssLimit: lossLessRounded,
            Summary: summary);
    }

    private (bool FullyRestored, bool Changed) DeactivateInternal()
    {
        RecoveryState? recovery = _currentRecovery ?? _configStore.LoadRecoveryState();
        if (State == SessionState.Idle && recovery is null)
        {
            return (false, false);
        }

        AppConfig config = _configStore.LoadConfig();
        string? prevExe = ActiveProfile?.ExeName ?? recovery?.ActiveExeName;
        bool rtssFailed = false;
        bool hzFailed = false;

        if (recovery is not null)
        {
            if (recovery.RtssProfileWasModified &&
                !string.IsNullOrWhiteSpace(recovery.ActiveExeName) &&
                !_rtssService.IsProtectedExecutable(recovery.ActiveExeName))
            {
                RtssFramerateLimit? previousLimit = recovery.PreviousRtssFramerateLimit is > 0
                    ? new RtssFramerateLimit(
                        recovery.PreviousRtssFramerateLimit.Value,
                        recovery.PreviousRtssFramerateLimitDenom ?? 0)
                    : null;

                if (_rtssService.RestoreFramerateLimit(recovery.ActiveExeName, previousLimit))
                {
                    recovery.RtssProfileWasModified = false;
                }
                else
                {
                    rtssFailed = true;
                    _logger.Error("Session", $"Failed to restore RTSS frame cap for '{recovery.ActiveExeName}' during deactivation.");
                }
            }

            if (recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
            {
                if (config.Global.RestoreRefreshRateOnExit)
                {
                    if (_displayService.SetRefreshRate(recovery.OriginalRefreshRateHz))
                    {
                        recovery.RefreshRateWasChanged = false;
                        recovery.AppliedRefreshRateHz = null;
                    }
                    else
                    {
                        hzFailed = true;
                        _logger.Error("Session", $"Failed to restore display refresh rate to {recovery.OriginalRefreshRateHz}Hz during deactivation.");
                    }
                }
                else
                {
                    recovery.RefreshRateWasChanged = false;
                    recovery.AppliedRefreshRateHz = null;
                }
            }
        }

        State = SessionState.Idle;
        ActiveProfile = null;
        ActiveTargetRefreshRateHz = null;
        _activeTargetLimit = null;

        if (rtssFailed || hzFailed)
        {
            _configStore.SaveRecoveryStateAtomic(recovery!);
            _currentRecovery = recovery;

            var failedParts = new List<string>();
            if (rtssFailed)
            {
                failedParts.Add("RTSS frame cap");
            }

            if (hzFailed)
            {
                failedParts.Add("monitor refresh rate");
            }

            LastStatusMessage = $"Warning: Could not restore {string.Join(" and ", failedParts)}. Recovery snapshot kept for retry.";
            _logger.Warn("Session", $"Partial deactivation for '{prevExe ?? "unknown"}': {LastStatusMessage}");
            return (false, true);
        }

        _configStore.ClearRecoveryState();
        _currentRecovery = null;
        LastStatusMessage = "Ready";
        _logger.Info("Session", $"Deactivated session for '{prevExe ?? "unknown"}'; restored desktop state.");
        return (true, true);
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
