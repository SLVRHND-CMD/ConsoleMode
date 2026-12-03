using System.IO;
using ConsoleMode.Models;
using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Tests;

public sealed class SessionOrchestratorTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Global")]
    [InlineData("global")]
    [InlineData("LosslessScaling.exe")]
    [InlineData(@"C:\Program Files\Lossless Scaling\LosslessScaling.exe")]
    [InlineData("ConsoleMode.exe")]
    [InlineData(@"D:\Apps\ConsoleMode.exe")]
    public void ProtectedExecutables_AreBlockedFromActivationAndRtssWrites(string exeName)
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = exeName,
            DisplayName = "Protected",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(rtss.IsProtectedExecutable(exeName));
        Assert.False(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Empty(rtss.AppliedCalls);
        Assert.Empty(display.SetRefreshRateCalls);
        Assert.Null(configStore.Recovery);
    }

    [Fact]
    public void Balanced40_FixedIntegerRefresh_CapsAt40AndSwitchesTo120Hz_ThenRestores144Hz()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        rtss.StoredLimits["eldenring.exe"] = 60;
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        bool ok = orchestrator.ActivateProfile(profile, isManual: true);

        Assert.True(ok);
        Assert.Equal(SessionState.ActiveManual, orchestrator.State);
        Assert.Equal(40, rtss.StoredLimits["eldenring.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);
        Assert.NotNull(configStore.Recovery);
        Assert.Equal(144, configStore.Recovery!.OriginalRefreshRateHz);
        Assert.Equal(60, configStore.Recovery.PreviousRtssFramerateLimit);

        Assert.True(orchestrator.Deactivate());
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(60, rtss.StoredLimits["eldenring.exe"]);
        Assert.Null(configStore.Recovery);
    }

    [Fact]
    public void Balanced40_Vrr_CapsAt40_WithoutSwitchingRefreshRate()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "cyberpunk2077.exe",
            DisplayName = "Cyberpunk 2077",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.Vrr
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(40, rtss.StoredLimits["cyberpunk2077.exe"]);
        Assert.Empty(display.SetRefreshRateCalls);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.False(configStore.Recovery!.RefreshRateWasChanged);
    }

    [Fact]
    public void Lsfg3xCompanion_Enforces120HzAnd40Fps_EvenUnderVrr()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "alanwake2.exe",
            DisplayName = "Alan Wake 2",
            TargetFpsMode = TargetFpsMode.Lsfg3xCompanion,
            SyncStrategy = SyncStrategy.Vrr
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(40, rtss.StoredLimits["alanwake2.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(120, orchestrator.ActiveTargetRefreshRateHz);
        Assert.DoesNotContain(rtss.AppliedCalls, call => rtss.IsProtectedExecutable(call.ExeName));
    }

    [Fact]
    public void Cinematic30_SwitchesTo60HzAndCapsAt30Fps_AndOffIsIgnored()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var offProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Game",
            TargetFpsMode = TargetFpsMode.Off
        };

        Assert.False(orchestrator.ActivateProfile(offProfile, isManual: true));
        Assert.Equal(SessionState.Idle, orchestrator.State);

        var cinematicProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Game",
            TargetFpsMode = TargetFpsMode.Cinematic30,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(cinematicProfile, isManual: true));
        Assert.Equal(30, rtss.StoredLimits["game.exe"]);
        Assert.Equal(60, display.Capabilities.CurrentRefreshRateHz);
    }

    [Fact]
    public void RecoverIfNeeded_RestoresDisplayAndRtssFromRecoveryState_AndClearsFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeTests_{Guid.NewGuid():N}");
        try
        {
            var realConfigStore = new ConfigStore(tempDir);
            realConfigStore.SaveRecoveryStateAtomic(new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                ActiveExeName = "starfield.exe",
                RefreshRateWasChanged = true,
                RtssProfileWasModified = true,
                PreviousRtssFramerateLimit = null
            });

            var display = new FakeDisplayService();
            display.SetRefreshRate(120);
            display.SetRefreshRateCalls.Clear();

            var rtss = new FakeRtssService();
            rtss.StoredLimits["starfield.exe"] = 40;

            var watcher = new FakeProcessWatcher();
            using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), realConfigStore);

            bool recovered = orchestrator.RecoverIfNeeded();

            Assert.True(recovered);
            Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
            Assert.Null(rtss.StoredLimits["starfield.exe"]);
            Assert.Null(realConfigStore.LoadRecoveryState());
            Assert.False(File.Exists(Path.Combine(tempDir, "recovery.json")));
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
    public void ProcessWatcherEvents_AutoApplyAndAutoRestore_AndRespect3SecondExitDebounce()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        configStore.Config.Profiles.Add(new GameProfile
        {
            ExeName = "helldivers2.exe",
            DisplayName = "Helldivers 2",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        });

        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        watcher.SimulateProcessStarted("helldivers2.exe");
        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);

        watcher.SimulateProcessExited("helldivers2.exe");
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);

        // Verify 3-second debounce in real ProcessWatcher implementation.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "helldivers2.exe" };
        using var realWatcher = new ProcessWatcher(
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            () => running,
            () => now);

        int startedCount = 0;
        int exitedCount = 0;
        realWatcher.ProfileProcessStarted += (_, _) => startedCount++;
        realWatcher.ProfileProcessExited += (_, _) => exitedCount++;
        realWatcher.UpdateWatchedExecutables(["helldivers2.exe"]);

        realWatcher.PollOnce();
        Assert.Equal(1, startedCount);
        Assert.Equal(0, exitedCount);

        running.Clear();
        now = now.AddSeconds(1);
        realWatcher.PollOnce();
        Assert.Equal(0, exitedCount);

        now = now.AddSeconds(2);
        realWatcher.PollOnce();
        Assert.Equal(0, exitedCount);

        now = now.AddSeconds(3);
        realWatcher.PollOnce();
        Assert.Equal(1, exitedCount);
    }

    [Fact]
    public void ReapplyIfActive_UpdatesRtssAndRefreshRate_PreservingOriginalRecovery_AndHandlesOff()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        rtss.StoredLimits["eldenring.exe"] = 75;
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        var logger = new InMemoryAppLogger();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore, logger);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(40, rtss.StoredLimits["eldenring.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);

        // Hot-reload to Cinematic 30: at 120Hz, zero-flicker optimization keeps 120Hz and caps to 30 FPS.
        profile.TargetFpsMode = TargetFpsMode.Cinematic30;
        Assert.True(orchestrator.ReapplyIfActive(profile));
        Assert.Equal(30, rtss.StoredLimits["eldenring.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(144, configStore.Recovery!.OriginalRefreshRateHz);
        Assert.Equal(75, configStore.Recovery.PreviousRtssFramerateLimit);

        // Hot-reload to VRR 40: restores original 144Hz desktop refresh rate while keeping 40 FPS cap.
        profile.TargetFpsMode = TargetFpsMode.Balanced40;
        profile.SyncStrategy = SyncStrategy.Vrr;
        Assert.True(orchestrator.ReapplyIfActive(profile));
        Assert.Equal(40, rtss.StoredLimits["eldenring.exe"]);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.False(configStore.Recovery.RefreshRateWasChanged);

        // Hot-reload to LSFG 3x: enforces 120Hz + 40 FPS.
        profile.TargetFpsMode = TargetFpsMode.Lsfg3xCompanion;
        Assert.True(orchestrator.ReapplyIfActive(profile));
        Assert.Equal(40, rtss.StoredLimits["eldenring.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);
        Assert.True(configStore.Recovery.RefreshRateWasChanged);

        // Hot-reload to Off: deactivates and restores original 144Hz + 75 FPS cap.
        profile.TargetFpsMode = TargetFpsMode.Off;
        Assert.True(orchestrator.ReapplyIfActive(profile));
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(75, rtss.StoredLimits["eldenring.exe"]);
    }

    [Fact]
    public void ManualActivation_IsWatchedAndAutoRestoresWhenGameExits()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "returnal.exe",
            DisplayName = "Returnal",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = false
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(SessionState.ActiveManual, orchestrator.State);
        Assert.Contains("returnal.exe", watcher.WatchedExecutables, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);

        watcher.SimulateProcessExited("returnal.exe");
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Null(rtss.StoredLimits["returnal.exe"]);
    }

    [Fact]
    public void VerifyCurrentState_DetectsHealthyState_DisplayDrift_RtssNotRunning_AndLosslessCap()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        var logger = new InMemoryAppLogger();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore, logger);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        SessionVerificationResult healthy = orchestrator.VerifyCurrentState();
        Assert.True(healthy.RtssRunning);
        Assert.True(healthy.DisplayHzMatchesTarget);
        Assert.True(healthy.RtssLimitMatchesTarget);
        Assert.Null(healthy.LosslessScalingRtssLimit);
        Assert.StartsWith("Verified:", healthy.Summary);

        // Simulate game overriding monitor refresh rate in exclusive fullscreen.
        display.SetRefreshRate(60);
        SessionVerificationResult drifted = orchestrator.VerifyCurrentState();
        Assert.False(drifted.DisplayHzMatchesTarget);
        Assert.Contains("Verification Warning:", drifted.Summary);

        // Simulate accidental LosslessScaling.exe cap.
        display.SetRefreshRate(120);
        rtss.StoredLimits["LosslessScaling.exe"] = 40;
        SessionVerificationResult lsCap = orchestrator.VerifyCurrentState();
        Assert.Equal(40, lsCap.LosslessScalingRtssLimit);
        Assert.Contains("LosslessScaling.exe", lsCap.Summary);

        // Simulate RTSS not running.
        rtss.StoredLimits.Remove("LosslessScaling.exe");
        rtss.IsRunning = false;
        SessionVerificationResult notRunning = orchestrator.VerifyCurrentState();
        Assert.False(notRunning.RtssRunning);
        Assert.Contains("not running", notRunning.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActivateProfile_WhenRtssNotRunning_AppendsWarningToStatusAndLogs()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService { IsRunning = false };
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        var logger = new InMemoryAppLogger();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore, logger);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Contains("RTSS not running", orchestrator.LastStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warn && e.Category == "Session");
    }

    [Fact]
    public void Deactivate_WhenDisplayRestoreFails_PreservesPartialRecoveryAndRetriesCleanly()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        rtss.StoredLimits["eldenring.exe"] = 60;
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(120, configStore.Recovery!.AppliedRefreshRateHz);

        display.FailSetRefreshRate = true;
        Assert.False(orchestrator.Deactivate());
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(60, rtss.StoredLimits["eldenring.exe"]);
        Assert.NotNull(configStore.Recovery);
        Assert.False(configStore.Recovery!.RtssProfileWasModified);
        Assert.True(configStore.Recovery.RefreshRateWasChanged);
        Assert.Equal(144, configStore.Recovery.OriginalRefreshRateHz);
        Assert.Contains("monitor refresh rate", orchestrator.LastStatusMessage, StringComparison.OrdinalIgnoreCase);

        display.FailSetRefreshRate = false;
        Assert.True(orchestrator.Deactivate());
        Assert.Null(configStore.Recovery);
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Single(rtss.RestoredCalls);
    }

    [Fact]
    public void RecoverIfNeeded_WhenRtssRestoreFails_PreservesPartialRecoveryAndRetriesCleanly()
    {
        var display = new FakeDisplayService();
        display.SetRefreshRate(120);
        display.SetRefreshRateCalls.Clear();

        var rtss = new FakeRtssService { FailRestore = true };
        rtss.StoredLimits["starfield.exe"] = 40;
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "starfield.exe",
                RefreshRateWasChanged = true,
                RtssProfileWasModified = true,
                PreviousRtssFramerateLimit = null
            }
        };

        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        orchestrator.RecoverIfNeeded();
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(40, rtss.StoredLimits["starfield.exe"]);
        Assert.NotNull(configStore.Recovery);
        Assert.False(configStore.Recovery!.RefreshRateWasChanged);
        Assert.True(configStore.Recovery.RtssProfileWasModified);
        Assert.Contains("Warning:", orchestrator.LastStatusMessage, StringComparison.OrdinalIgnoreCase);

        rtss.FailRestore = false;
        Assert.True(orchestrator.RecoverIfNeeded());
        Assert.Null(rtss.StoredLimits["starfield.exe"]);
        Assert.Null(configStore.Recovery);
    }

    [Fact]
    public void RecoverIfNeeded_WhenDisplayAlreadyRevertedAfterReboot_SkipsHzOverwriteAndRestoresRtss()
    {
        var display = new FakeDisplayService(); // Currently at 144Hz (simulating reboot or user change).
        var rtss = new FakeRtssService();
        rtss.StoredLimits["starfield.exe"] = 40;
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "starfield.exe",
                RefreshRateWasChanged = true,
                RtssProfileWasModified = true,
                PreviousRtssFramerateLimit = 60
            }
        };

        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        Assert.True(orchestrator.RecoverIfNeeded());
        Assert.Empty(display.SetRefreshRateCalls);
        Assert.Equal(60, rtss.StoredLimits["starfield.exe"]);
        Assert.Null(configStore.Recovery);
    }

    [Fact]
    public void ReapplyIfActive_WhenUpdateFails_DoesNotMutateActiveProfileSnapshot()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var uiProfile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(uiProfile, isManual: true));
        Assert.NotSame(uiProfile, orchestrator.ActiveProfile);

        // Simulate UI mutating its own instance and attempting an unsupported reapply.
        display.Capabilities = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 2560,
            Height = 1440,
            BitsPerPel = 32,
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60]
        };
        uiProfile.TargetFpsMode = TargetFpsMode.Lsfg3xCompanion;

        Assert.False(orchestrator.ReapplyIfActive(uiProfile));
        Assert.Equal(TargetFpsMode.Balanced40, orchestrator.ActiveProfile!.TargetFpsMode);
    }

    [Fact]
    public void ReapplyIfActive_WhenChangedToOff_RemovesExeFromWatchedProcesses()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = false
        };
        configStore.Config.Profiles.Add(profile);

        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);
        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Contains("eldenring.exe", watcher.WatchedExecutables, StringComparer.OrdinalIgnoreCase);

        profile.TargetFpsMode = TargetFpsMode.Off;
        Assert.True(orchestrator.ReapplyIfActive(profile));
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.DoesNotContain("eldenring.exe", watcher.WatchedExecutables, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ActivateProfile_WhenUnsupportedWhileAnotherSessionActive_KeepsExistingSessionIntact()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var validProfile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };
        Assert.True(orchestrator.ActivateProfile(validProfile, isManual: true));

        // 144Hz monitor without 120Hz cannot do Fixed 40 or LSFG 3x.
        display.Capabilities = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 2560,
            Height = 1440,
            BitsPerPel = 32,
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 144]
        };

        var unsupportedProfile = new GameProfile
        {
            ExeName = "cyberpunk2077.exe",
            DisplayName = "Cyberpunk 2077",
            TargetFpsMode = TargetFpsMode.Lsfg3xCompanion,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.False(orchestrator.ActivateProfile(unsupportedProfile, isManual: true));
        Assert.Equal(SessionState.ActiveManual, orchestrator.State);
        Assert.Equal("eldenring.exe", orchestrator.ActiveProfile!.ExeName);
        Assert.Equal(40, rtss.StoredLimits["eldenring.exe"]);
    }

    [Fact]
    public void VerifyCurrentState_WhenRtssNotWritable_ReportsNotWritableInsteadOfWritable()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService { HasWritePermission = false };
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        SessionVerificationResult result = orchestrator.VerifyCurrentState();

        Assert.False(result.RtssWritable);
        Assert.Contains("not writable", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("running & writable", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProcessWatcher_TracksMultipleGamesIndependently_AndPrunesUnwatchedExes()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gameA.exe" };
        using var watcher = new ProcessWatcher(
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            () => running,
            () => now);

        var started = new List<string>();
        var exited = new List<string>();
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["gameA.exe", "gameB.exe"]);
        watcher.PollOnce();
        Assert.Equal(["gameA.exe"], started);

        // gameB starts while gameA is still running (e.g., user manually activated gameB after deactivating gameA).
        running.Add("gameB.exe");
        now = now.AddSeconds(2);
        watcher.PollOnce();
        Assert.Equal(["gameA.exe", "gameB.exe"], started);

        // gameB closes while gameA keeps running.
        running.Remove("gameB.exe");
        now = now.AddSeconds(1);
        watcher.PollOnce();
        Assert.Empty(exited);

        now = now.AddSeconds(3);
        watcher.PollOnce();
        Assert.Equal(["gameB.exe"], exited);

        // Removing gameA from watched list prunes it cleanly; later removing it from running raises no exit.
        watcher.UpdateWatchedExecutables(["gameB.exe"]);
        running.Remove("gameA.exe");
        now = now.AddSeconds(5);
        watcher.PollOnce();
        Assert.Single(exited);
    }

    [Fact]
    public void Balanced40_On119HzDisplay_AppliesFractional3996Cap_AndVerifiesCleanly()
    {
        var display = new FakeDisplayService
        {
            Capabilities = new DisplayCapabilities
            {
                DeviceName = @"\\.\DISPLAY1",
                Width = 3840,
                Height = 2160,
                BitsPerPel = 32,
                CurrentRefreshRateHz = 119,
                ExactRefreshRateHz = 120000.0 / 1001.0,
                SupportedRefreshRatesHz = [59, 119]
            }
        };
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Single(rtss.AppliedLimitDetails);
        Assert.Equal(new RtssFramerateLimit(3996, 100), rtss.AppliedLimitDetails[0].Limit);

        SessionVerificationResult verify = orchestrator.VerifyCurrentState();
        Assert.True(verify.RtssLimitMatchesTarget);
        Assert.Contains("39.96 FPS", verify.Summary);
    }

    [Fact]
    public void Deactivate_RestoresExactPreviousFractionalRtssCapAndDenom()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var originalCap = new RtssFramerateLimit(5994, 100);
        rtss.SetInitialLimit("eldenring.exe", originalCap);

        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "eldenring.exe",
            DisplayName = "Elden Ring",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(5994, configStore.Recovery!.PreviousRtssFramerateLimit);
        Assert.Equal(100, configStore.Recovery.PreviousRtssFramerateLimitDenom);

        Assert.True(orchestrator.Deactivate());
        Assert.Single(rtss.RestoredLimitDetails);
        Assert.Equal(originalCap, rtss.RestoredLimitDetails[0].RestoredLimit);
        Assert.Equal(originalCap, rtss.GetCurrentFramerateLimit("eldenring.exe"));
    }

    [Fact]
    public void RecoverIfNeeded_RestoresExactPreviousFractionalRtssCapAndDenom()
    {
        var display = new FakeDisplayService();
        display.SetRefreshRate(120);
        display.SetRefreshRateCalls.Clear();

        var rtss = new FakeRtssService();
        rtss.SetInitialLimit("starfield.exe", new RtssFramerateLimit(40, 0));

        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "starfield.exe",
                RefreshRateWasChanged = true,
                RtssProfileWasModified = true,
                PreviousRtssFramerateLimit = 5994,
                PreviousRtssFramerateLimitDenom = 100
            }
        };

        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        Assert.True(orchestrator.RecoverIfNeeded());
        Assert.Single(rtss.RestoredLimitDetails);
        Assert.Equal(new RtssFramerateLimit(5994, 100), rtss.RestoredLimitDetails[0].RestoredLimit);
        Assert.Equal(new RtssFramerateLimit(5994, 100), rtss.GetCurrentFramerateLimit("starfield.exe"));
        Assert.Null(configStore.Recovery);
    }

    [Fact]
    public void Performance60_FixedIntegerRefresh_CapsAt60AndSwitchesTo120Hz_ThenRestores144Hz()
    {
        var display = new FakeDisplayService();
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "rdr2.exe",
            DisplayName = "RDR2",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(60, rtss.StoredLimits["rdr2.exe"]);
        Assert.Equal(120, display.Capabilities.CurrentRefreshRateHz);
        Assert.Equal(120, orchestrator.ActiveTargetRefreshRateHz);

        SessionVerificationResult verify = orchestrator.VerifyCurrentState();
        Assert.True(verify.RtssLimitMatchesTarget);
        Assert.True(verify.DisplayHzMatchesTarget);

        Assert.True(orchestrator.Deactivate());
        Assert.Equal(144, display.Capabilities.CurrentRefreshRateHz);
        Assert.Null(rtss.StoredLimits["rdr2.exe"]);
    }

    [Fact]
    public void Performance60_On59HzDisplay_AppliesFractional5994Cap_AndVerifiesCleanly()
    {
        var display = new FakeDisplayService
        {
            Capabilities = new DisplayCapabilities
            {
                DeviceName = @"\\.\DISPLAY1",
                Width = 1920,
                Height = 1080,
                BitsPerPel = 32,
                CurrentRefreshRateHz = 59,
                ExactRefreshRateHz = 60000.0 / 1001.0,
                SupportedRefreshRatesHz = [59]
            }
        };
        var rtss = new FakeRtssService();
        var watcher = new FakeProcessWatcher();
        var configStore = new FakeConfigStore();
        using var orchestrator = new SessionOrchestrator(display, rtss, watcher, new NoOpVrrProvider(), configStore);

        var profile = new GameProfile
        {
            ExeName = "rdr2.exe",
            DisplayName = "RDR2",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Single(rtss.AppliedLimitDetails);
        Assert.Equal(new RtssFramerateLimit(5994, 100), rtss.AppliedLimitDetails[0].Limit);

        SessionVerificationResult verify = orchestrator.VerifyCurrentState();
        Assert.True(verify.RtssLimitMatchesTarget);
        Assert.Contains("59.94 FPS", verify.Summary);
    }
}
