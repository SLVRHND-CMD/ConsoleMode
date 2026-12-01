using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using ConsoleMode.Models;
using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using MessageBox = System.Windows.MessageBox;

namespace ConsoleMode.UI;

public partial class MainWindow : Window
{
    private const int MaxUiLogLines = 200;

    private readonly IDisplayService _displayService;
    private readonly IRtssService _rtssService;
    private readonly IProcessWatcher _processWatcher;
    private readonly IConfigStore _configStore;
    private readonly IStartupService _startupService;
    private readonly SessionOrchestrator _orchestrator;
    private readonly IAppLogger _logger;
    private readonly Action _onOpenLogsRequested;
    private readonly ObservableCollection<ProfileListItem> _profileItems = [];
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _postActivationVerifyTimer;
    private readonly Queue<string> _uiLogLines = new();

    private AppConfig _config;
    private DisplayCapabilities _displayCapabilities;
    private bool _isLoadingUi;
    private bool _allowClose;
    private int _countdownSecondsRemaining;
    private GameProfile? _countdownProfile;

    public MainWindow(
        IDisplayService displayService,
        IRtssService rtssService,
        IProcessWatcher processWatcher,
        IConfigStore configStore,
        IStartupService startupService,
        SessionOrchestrator orchestrator,
        IAppLogger logger,
        Action onOpenLogsRequested)
    {
        _displayService = displayService;
        _rtssService = rtssService;
        _processWatcher = processWatcher;
        _configStore = configStore;
        _startupService = startupService;
        _orchestrator = orchestrator;
        _logger = logger;
        _onOpenLogsRequested = onOpenLogsRequested;

        _config = _configStore.LoadConfig();
        _displayCapabilities = _displayService.GetPrimaryDisplayCapabilities();

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _countdownTimer.Tick += CountdownTimer_Tick;

        _postActivationVerifyTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _postActivationVerifyTimer.Tick += PostActivationVerifyTimer_Tick;

        InitializeComponent();

        ProfilesListBox.ItemsSource = _profileItems;
        _orchestrator.StateChanged += Orchestrator_StateChanged;
        _logger.EntryLogged += Logger_EntryLogged;

        LoadInitialLogEntries();
        RefreshSidebarAndEnvironment();
        LoadProfilesIntoList();
        RefreshSessionBanner();
        RefreshVerificationStatus();
    }

    public void AllowCloseForShutdown()
    {
        _allowClose = true;
    }

    private void LoadInitialLogEntries()
    {
        _uiLogLines.Clear();
        foreach (LogEntry entry in _logger.GetRecentEntries().TakeLast(MaxUiLogLines))
        {
            _uiLogLines.Enqueue(entry.FormattedLine);
        }

        ActivityLogTextBox.Text = string.Join(Environment.NewLine, _uiLogLines);
        if (ActivityLogTextBox.Visibility == Visibility.Visible)
        {
            ActivityLogTextBox.ScrollToEnd();
        }
    }

    private void Logger_EntryLogged(object? sender, LogEntry entry)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            _uiLogLines.Enqueue(entry.FormattedLine);
            while (_uiLogLines.Count > MaxUiLogLines)
            {
                _uiLogLines.Dequeue();
            }

            ActivityLogTextBox.Text = string.Join(Environment.NewLine, _uiLogLines);
            if (ActivityLogTextBox.Visibility == Visibility.Visible)
            {
                ActivityLogTextBox.ScrollToEnd();
            }
        });
    }

    private void RefreshSidebarAndEnvironment()
    {
        _displayCapabilities = _displayService.GetPrimaryDisplayCapabilities();
        MonitorSummaryText.Text =
            $"Display: {_displayCapabilities.Width}x{_displayCapabilities.Height} • {_displayCapabilities.CurrentRefreshRateHz}Hz";

        if (_displayCapabilities.Has120HzMode)
        {
            MonitorCapabilityText.Text =
                $"120Hz+ Ready (Max {_displayCapabilities.MaxRefreshRateHz}Hz) — 40 FPS & LSFG 3x unlocked.";
        }
        else if (_displayCapabilities.Supports40FpsVrr)
        {
            MonitorCapabilityText.Text =
                $"Max {_displayCapabilities.MaxRefreshRateHz}Hz (VRR) — 40 FPS unlocked under VRR; 120Hz needed for Fixed 40 / LSFG 3x.";
        }
        else
        {
            MonitorCapabilityText.Text =
                $"Max {_displayCapabilities.MaxRefreshRateHz}Hz detected — Cinematic 30 FPS available (120Hz+ required for 40 FPS).";
        }

        bool isInstalled = _rtssService.IsInstalled;
        bool isRunning = isInstalled && _rtssService.IsRunning;
        bool hasWritePerm = isInstalled && _rtssService.HasProfileWritePermission();

        if (!isInstalled)
        {
            RtssStatusDot.Fill = (Brush)FindResource("DangerBrush");
            RtssStatusTitle.Text = "RTSS: Not Detected";
            RtssStatusDetail.Text = "Install RivaTuner Statistics Server (RTSS) to enable frame pacing.";
            LaunchRtssButton.Visibility = Visibility.Collapsed;
            FixRtssPermissionsButton.Visibility = Visibility.Collapsed;
        }
        else if (!isRunning && !hasWritePerm)
        {
            RtssStatusDot.Fill = (Brush)FindResource("WarningBrush");
            RtssStatusTitle.Text = "RTSS: Setup Needed";
            RtssStatusDetail.Text = "RTSS is not running and its Profiles folder needs write access.";
            LaunchRtssButton.Visibility = Visibility.Visible;
            FixRtssPermissionsButton.Visibility = Visibility.Visible;
        }
        else if (!isRunning)
        {
            RtssStatusDot.Fill = (Brush)FindResource("WarningBrush");
            RtssStatusTitle.Text = "RTSS: Not Running";
            RtssStatusDetail.Text = "Launch RivaTuner Statistics Server so frame limits take effect in-game.";
            LaunchRtssButton.Visibility = Visibility.Visible;
            FixRtssPermissionsButton.Visibility = Visibility.Collapsed;
        }
        else if (!hasWritePerm)
        {
            RtssStatusDot.Fill = (Brush)FindResource("WarningBrush");
            RtssStatusTitle.Text = "RTSS: Permission Needed";
            RtssStatusDetail.Text = "Grant write permission to the RTSS Profiles folder once so ConsoleMode can save per-game frame caps.";
            LaunchRtssButton.Visibility = Visibility.Collapsed;
            FixRtssPermissionsButton.Visibility = Visibility.Visible;
        }
        else
        {
            RtssStatusDot.Fill = (Brush)FindResource("SuccessBrush");
            RtssStatusTitle.Text = "RTSS: Ready";
            RtssStatusDetail.Text = "RTSS is running and Profiles folder is ready.";
            LaunchRtssButton.Visibility = Visibility.Collapsed;
            FixRtssPermissionsButton.Visibility = Visibility.Collapsed;
        }
    }

    private void LoadProfilesIntoList(string? selectId = null)
    {
        _profileItems.Clear();
        foreach (GameProfile profile in _config.Profiles)
        {
            _profileItems.Add(new ProfileListItem(profile));
        }

        if (_profileItems.Count == 0)
        {
            ShowSelectedProfile(null);
            return;
        }

        ProfileListItem? target = selectId is not null
            ? _profileItems.FirstOrDefault(item => item.Profile.Id == selectId)
            : _profileItems[0];

        ProfilesListBox.SelectedItem = target ?? _profileItems[0];
    }

    private void ProfilesListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        CancelCountdown();
        ProfileListItem? selected = ProfilesListBox.SelectedItem as ProfileListItem;
        ShowSelectedProfile(selected?.Profile);
    }

    private void ShowSelectedProfile(GameProfile? profile)
    {
        RemoveGameButton.IsEnabled = profile is not null;

        if (profile is null)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            ProfileSettingsScroll.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        ProfileSettingsScroll.Visibility = Visibility.Visible;

        _isLoadingUi = true;
        try
        {
            SelectedGameTitle.Text = profile.DisplayName;
            SelectedGameExeText.Text = profile.ExeName;

            UpdateModeAvailability(profile.SyncStrategy);

            ModeBalanced40Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Balanced40;
            ModeLsfg3xRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Lsfg3xCompanion;
            ModeCinematic30Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Cinematic30;
            ModeOffRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Off;

            SyncFixedRadio.IsChecked = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh;
            SyncVrrRadio.IsChecked = profile.SyncStrategy == SyncStrategy.Vrr;

            LsfgHintCard.Visibility = profile.TargetFpsMode == TargetFpsMode.Lsfg3xCompanion
                ? Visibility.Visible
                : Visibility.Collapsed;

            AutoApplyCheckBox.IsChecked = profile.AutoApply;
            RestoreOnExitCheckBox.IsChecked = _config.Global.RestoreRefreshRateOnExit;
            StartWithWindowsCheckBox.IsChecked = _startupService.IsStartWithWindowsEnabled();
            StartMinimizedCheckBox.IsChecked = _config.Global.StartMinimizedToTray;
            TrayNotificationsCheckBox.IsChecked = _config.Global.ShowTrayNotifications;
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdateQuickActivateButtonState();
    }

    private void UpdateModeAvailability(SyncStrategy syncStrategy)
    {
        ModeBalanced40Radio.IsEnabled = _displayCapabilities.IsModeSupported(TargetFpsMode.Balanced40, syncStrategy);
        ModeLsfg3xRadio.IsEnabled = _displayCapabilities.IsModeSupported(TargetFpsMode.Lsfg3xCompanion, syncStrategy);
        ModeCinematic30Radio.IsEnabled = _displayCapabilities.IsModeSupported(TargetFpsMode.Cinematic30, syncStrategy);
    }

    private void AddGameButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddGameDialog(_processWatcher, _rtssService)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        bool duplicate = _config.Profiles.Any(p =>
            string.Equals(p.ExeName, dialog.SelectedExeName, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            MessageBox.Show(
                this,
                $"A profile for '{dialog.SelectedExeName}' already exists.",
                "ConsoleMode",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        SyncStrategy defaultSync = _config.Global.DefaultSyncStrategy;
        TargetFpsMode defaultMode = _displayCapabilities.IsModeSupported(TargetFpsMode.Balanced40, defaultSync)
            ? TargetFpsMode.Balanced40
            : TargetFpsMode.Cinematic30;

        var newProfile = new GameProfile
        {
            ExeName = dialog.SelectedExeName,
            DisplayName = dialog.SelectedDisplayName,
            TargetFpsMode = defaultMode,
            SyncStrategy = defaultSync,
            AutoApply = true
        };

        _config.Profiles.Add(newProfile);
        _logger.Info("UI", $"Added game profile '{newProfile.DisplayName}' ({newProfile.ExeName}) with mode={defaultMode}.");
        SaveConfigAndSyncWatcher();
        LoadProfilesIntoList(newProfile.Id);
    }

    private void RemoveGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilesListBox.SelectedItem is not ProfileListItem selected)
        {
            return;
        }

        CancelCountdown();
        if (_orchestrator.ActiveProfile?.Id == selected.Profile.Id)
        {
            _orchestrator.Deactivate();
        }

        _logger.Info("UI", $"Removed game profile '{selected.DisplayName}' ({selected.ExeName}).");
        _config.Profiles.Remove(selected.Profile);
        SaveConfigAndSyncWatcher();
        LoadProfilesIntoList();
    }

    private void TargetModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || ProfilesListBox.SelectedItem is not ProfileListItem selected)
        {
            return;
        }

        TargetFpsMode newMode = TargetFpsMode.Off;
        if (ModeBalanced40Radio.IsChecked == true)
        {
            newMode = TargetFpsMode.Balanced40;
        }
        else if (ModeLsfg3xRadio.IsChecked == true)
        {
            newMode = TargetFpsMode.Lsfg3xCompanion;
        }
        else if (ModeCinematic30Radio.IsChecked == true)
        {
            newMode = TargetFpsMode.Cinematic30;
        }

        selected.Profile.TargetFpsMode = newMode;
        selected.NotifyLabelChanged();

        LsfgHintCard.Visibility = newMode == TargetFpsMode.Lsfg3xCompanion
            ? Visibility.Visible
            : Visibility.Collapsed;

        SaveConfigAndSyncWatcher();
        _orchestrator.ReapplyIfActive(selected.Profile);
        UpdateQuickActivateButtonState();
    }

    private void SyncStrategyRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || ProfilesListBox.SelectedItem is not ProfileListItem selected)
        {
            return;
        }

        SyncStrategy newStrategy = SyncVrrRadio.IsChecked == true
            ? SyncStrategy.Vrr
            : SyncStrategy.FixedIntegerRefresh;

        selected.Profile.SyncStrategy = newStrategy;
        UpdateModeAvailability(newStrategy);
        SaveConfigAndSyncWatcher();
        _orchestrator.ReapplyIfActive(selected.Profile);
    }

    private void ProfileAutomationCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || ProfilesListBox.SelectedItem is not ProfileListItem selected)
        {
            return;
        }

        selected.Profile.AutoApply = AutoApplyCheckBox.IsChecked == true;
        SaveConfigAndSyncWatcher();
    }

    private void StartWithWindowsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi)
        {
            return;
        }

        bool desired = StartWithWindowsCheckBox.IsChecked == true;
        if (!_startupService.SetStartWithWindows(desired))
        {
            _isLoadingUi = true;
            try
            {
                StartWithWindowsCheckBox.IsChecked = _startupService.IsStartWithWindowsEnabled();
            }
            finally
            {
                _isLoadingUi = false;
            }

            MessageBox.Show(
                this,
                "Could not update the Windows startup registry entry.",
                "ConsoleMode",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _config.Global.StartWithWindows = desired;
        SaveConfigAndSyncWatcher();
    }

    private void GlobalSettingsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi)
        {
            return;
        }

        _config.Global.RestoreRefreshRateOnExit = RestoreOnExitCheckBox.IsChecked == true;
        _config.Global.StartMinimizedToTray = StartMinimizedCheckBox.IsChecked == true;
        _config.Global.ShowTrayNotifications = TrayNotificationsCheckBox.IsChecked == true;
        SaveConfigAndSyncWatcher();
    }

    private void QuickActivateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_orchestrator.State != SessionState.Idle)
        {
            CancelCountdown();
            _orchestrator.Deactivate();
            return;
        }

        if (_countdownTimer.IsEnabled)
        {
            CancelCountdown();
            return;
        }

        if (ProfilesListBox.SelectedItem is not ProfileListItem selected)
        {
            return;
        }

        if (selected.Profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SessionStatusMessageText.Text = "Select a 40 FPS, LSFG 3x, or 30 FPS mode before activating.";
            return;
        }

        int delay = Math.Max(1, _config.Global.QuickActivateDelaySeconds);
        _countdownProfile = selected.Profile;
        _countdownSecondsRemaining = delay;
        QuickActivateButton.Content = $"Cancel ({_countdownSecondsRemaining}s)";
        SessionStatusMessageText.Text = $"Activating {selected.Profile.DisplayName} in {_countdownSecondsRemaining}s — switch to your game window...";
        _countdownTimer.Start();
    }

    private void CountdownTimer_Tick(object? sender, EventArgs e)
    {
        _countdownSecondsRemaining--;
        if (_countdownSecondsRemaining > 0)
        {
            QuickActivateButton.Content = $"Cancel ({_countdownSecondsRemaining}s)";
            SessionStatusMessageText.Text = $"Activating {_countdownProfile?.DisplayName} in {_countdownSecondsRemaining}s — switch to your game window...";
            return;
        }

        _countdownTimer.Stop();
        GameProfile? profileToActivate = _countdownProfile;
        _countdownProfile = null;

        if (profileToActivate is not null)
        {
            bool ok = _orchestrator.ActivateProfile(profileToActivate, isManual: true);
            if (!ok)
            {
                RefreshSessionBanner();
            }
        }

        UpdateQuickActivateButtonState();
    }

    private void CancelCountdown()
    {
        if (_countdownTimer.IsEnabled)
        {
            _countdownTimer.Stop();
        }

        _countdownProfile = null;
        _countdownSecondsRemaining = 0;
        UpdateQuickActivateButtonState();
        RefreshSessionBanner();
    }

    private void DeactivateBannerButton_Click(object sender, RoutedEventArgs e)
    {
        CancelCountdown();
        _orchestrator.Deactivate();
    }

    private void LaunchRtssButton_Click(object sender, RoutedEventArgs e)
    {
        bool launched = _rtssService.TryLaunchRtss();
        if (!launched)
        {
            MessageBox.Show(
                this,
                "Could not start RivaTuner Statistics Server (RTSS). Please launch it manually.",
                "ConsoleMode",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        RefreshSidebarAndEnvironment();
        RefreshVerificationStatus();
    }

    private void FixRtssPermissionsButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBoxResult confirm = MessageBox.Show(
            this,
            "ConsoleMode will ask Windows (UAC) for administrator permission to grant Users modify access to the RTSS Profiles folder.\n\nProceed?",
            "Grant RTSS Profile Permissions",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        bool granted = _rtssService.RequestProfileWritePermissionElevation();
        RefreshSidebarAndEnvironment();
        RefreshVerificationStatus();

        if (!granted)
        {
            MessageBox.Show(
                this,
                "Could not confirm write permissions on the RTSS Profiles folder.",
                "ConsoleMode",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void VerifyButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshSidebarAndEnvironment();
        RefreshVerificationStatus();
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e)
    {
        _onOpenLogsRequested();
    }

    private void ToggleLogDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        bool expanding = ActivityLogTextBox.Visibility != Visibility.Visible;
        ActivityLogTextBox.Visibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        ToggleLogDrawerButton.Content = expanding ? "Hide Log" : "Show Log";
        if (expanding)
        {
            ActivityLogTextBox.ScrollToEnd();
        }
    }

    private void PostActivationVerifyTimer_Tick(object? sender, EventArgs e)
    {
        _postActivationVerifyTimer.Stop();
        if (_orchestrator.State != SessionState.Idle)
        {
            RefreshSidebarAndEnvironment();
            RefreshVerificationStatus();
        }
    }

    private void Orchestrator_StateChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            RefreshSidebarAndEnvironment();
            RefreshSessionBanner();
            UpdateQuickActivateButtonState();
            RefreshVerificationStatus();

            _postActivationVerifyTimer.Stop();
            if (_orchestrator.State != SessionState.Idle)
            {
                _postActivationVerifyTimer.Start();
            }
        });
    }

    private void RefreshVerificationStatus()
    {
        SessionVerificationResult verification = _orchestrator.VerifyCurrentState();
        VerifySummaryText.Text = verification.Summary;

        bool hasIssue = !verification.RtssInstalled ||
                        !verification.RtssRunning ||
                        !verification.RtssWritable ||
                        verification.LosslessScalingRtssLimit is > 0 ||
                        !verification.DisplayHzMatchesTarget ||
                        !verification.RtssLimitMatchesTarget;

        if (hasIssue)
        {
            VerifyStatusDot.Fill = (Brush)FindResource("WarningBrush");
        }
        else if (_orchestrator.State != SessionState.Idle)
        {
            VerifyStatusDot.Fill = (Brush)FindResource("SuccessBrush");
        }
        else
        {
            VerifyStatusDot.Fill = (Brush)FindResource("AccentBrush");
        }
    }

    private void RefreshSessionBanner()
    {
        SessionState state = _orchestrator.State;
        SessionStatusMessageText.Text = _orchestrator.LastStatusMessage;

        switch (state)
        {
            case SessionState.ActiveAuto:
                SessionStateTitle.Text = "Active (Auto)";
                SessionStateDot.Fill = (Brush)FindResource("SuccessBrush");
                DeactivateBannerButton.Visibility = Visibility.Visible;
                break;

            case SessionState.ActiveManual:
                SessionStateTitle.Text = "Active (Manual)";
                SessionStateDot.Fill = (Brush)FindResource("AccentBrush");
                DeactivateBannerButton.Visibility = Visibility.Visible;
                break;

            default:
                SessionStateTitle.Text = "Idle";
                SessionStateDot.Fill = (Brush)FindResource("TextMutedBrush");
                DeactivateBannerButton.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void UpdateQuickActivateButtonState()
    {
        if (_countdownTimer.IsEnabled)
        {
            QuickActivateButton.Style = (Style)FindResource("DangerButtonStyle");
            return;
        }

        if (_orchestrator.State != SessionState.Idle)
        {
            QuickActivateButton.Content = "Deactivate Session";
            QuickActivateButton.Style = (Style)FindResource("DangerButtonStyle");
            QuickActivateButton.IsEnabled = true;
            return;
        }

        QuickActivateButton.Content = "Quick Activate";
        QuickActivateButton.Style = (Style)FindResource("PrimaryButtonStyle");
        QuickActivateButton.IsEnabled = ProfilesListBox.SelectedItem is ProfileListItem item &&
                                          item.Profile.TargetFpsMode != TargetFpsMode.Off;
    }

    private void SaveConfigAndSyncWatcher()
    {
        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _countdownTimer.Stop();
        _postActivationVerifyTimer.Stop();
        _orchestrator.StateChanged -= Orchestrator_StateChanged;
        _logger.EntryLogged -= Logger_EntryLogged;
    }

    private sealed class ProfileListItem(GameProfile profile) : INotifyPropertyChanged
    {
        public GameProfile Profile { get; } = profile;
        public string DisplayName => Profile.DisplayName;
        public string ExeName => Profile.ExeName;

        public string ModeLabel => Profile.TargetFpsMode switch
        {
            TargetFpsMode.Balanced40 => "40 FPS",
            TargetFpsMode.Lsfg3xCompanion => "LSFG 3x",
            TargetFpsMode.Cinematic30 => "30 FPS",
            _ => "Off"
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyLabelChanged() =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ModeLabel)));
    }
}
