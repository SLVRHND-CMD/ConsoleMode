namespace ConsoleMode.Services.Interfaces;

public interface IRtssService
{
    bool IsInstalled { get; }
    bool IsRunning { get; }
    string? InstallDirectory { get; }
    string? ProfilesDirectory { get; }

    bool HasProfileWritePermission();
    bool IsProtectedExecutable(string exeName);
    int? GetCurrentFramerateLimit(string exeName);
    bool TryLaunchRtss();
    bool ApplyFramerateLimit(string exeName, int fpsLimit, out int? previousLimit);
    bool RestoreFramerateLimit(string exeName, int? previousLimit);
    bool RequestProfileWritePermissionElevation();
}
