namespace ConsoleMode.Models;

public sealed class RecoveryState
{
    public int OriginalRefreshRateHz { get; set; }
    public int? AppliedRefreshRateHz { get; set; }
    public string ActiveExeName { get; set; } = string.Empty;
    public bool RefreshRateWasChanged { get; set; }
    public bool RtssProfileWasModified { get; set; }
    public int? PreviousRtssFramerateLimit { get; set; }
    public int? PreviousRtssFramerateLimitDenom { get; set; }
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
}
