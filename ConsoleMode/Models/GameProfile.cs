namespace ConsoleMode.Models;

public enum TargetFpsMode
{
    Off,
    Balanced40,
    Lsfg3xCompanion,
    Cinematic30,
    Performance60
}

public enum SyncStrategy
{
    FixedIntegerRefresh,
    Vrr
}

public sealed class GameProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ExeName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public TargetFpsMode TargetFpsMode { get; set; } = TargetFpsMode.Balanced40;
    public SyncStrategy SyncStrategy { get; set; } = SyncStrategy.FixedIntegerRefresh;
    public bool AutoApply { get; set; } = true;

    public GameProfile Clone() => new()
    {
        Id = Id,
        ExeName = ExeName,
        DisplayName = DisplayName,
        TargetFpsMode = TargetFpsMode,
        SyncStrategy = SyncStrategy,
        AutoApply = AutoApply
    };
}
