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
}
