namespace ConsoleMode.Services.Interfaces;

public sealed record RtssFramerateLimit(int Limit, int Denominator = 0)
{
    public bool IsCapped => Limit > 0;

    public double EffectiveFps => !IsCapped
        ? 0
        : (Denominator > 1 ? Limit / (double)Denominator : Limit);

    public int RoundedFps => (int)Math.Round(EffectiveFps);

    public static RtssFramerateLimit FromExactFps(double fps, int denominator = 100)
    {
        if (fps <= 0)
        {
            return new RtssFramerateLimit(0, 0);
        }

        double rounded = Math.Round(fps);
        if (Math.Abs(fps - rounded) < 0.005)
        {
            return new RtssFramerateLimit((int)rounded, 0);
        }

        int safeDenom = Math.Max(10, denominator);
        int numerator = (int)Math.Round(fps * safeDenom);
        return new RtssFramerateLimit(numerator, safeDenom);
    }

    public string FormatDisplay() => !IsCapped
        ? "uncapped"
        : (Denominator > 1 ? $"{EffectiveFps:0.##} FPS" : $"{Limit} FPS");
}

public interface IRtssService : IDisposable
{
    bool IsInstalled { get; }
    bool IsRunning { get; }
    string? InstallDirectory { get; }
    string? ProfilesDirectory { get; }

    bool HasProfileWritePermission();
    bool IsProtectedExecutable(string exeName);
    RtssFramerateLimit? GetCurrentFramerateLimit(string exeName);
    bool TryLaunchRtss();
    bool ApplyFramerateLimit(string exeName, RtssFramerateLimit targetLimit, out RtssFramerateLimit? previousLimit);
    bool RestoreFramerateLimit(string exeName, RtssFramerateLimit? previousLimit);
    bool RequestProfileWritePermissionElevation();
}
