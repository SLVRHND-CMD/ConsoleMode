namespace ConsoleMode.Models;

public sealed class GlobalSettings
{
    public bool StartWithWindows { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool RestoreRefreshRateOnExit { get; set; } = true;
    public bool ShowTrayNotifications { get; set; } = true;
    public SyncStrategy DefaultSyncStrategy { get; set; } = SyncStrategy.FixedIntegerRefresh;
    public int QuickActivateDelaySeconds { get; set; } = 5;
}

public sealed class AppConfig
{
    public GlobalSettings Global { get; set; } = new();
    public List<GameProfile> Profiles { get; set; } = [];
}
