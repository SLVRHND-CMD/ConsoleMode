using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ConsoleMode.Services.Interfaces;
using Microsoft.Win32;

namespace ConsoleMode.Services;

public sealed class RtssService : IRtssService
{
    private const string FramerateLimitProperty = "FramerateLimit";
    private const string FramerateLimitDenomProperty = "FramerateLimitDenom";
    private const string DefaultRtssPath = @"C:\Program Files (x86)\RivaTuner Statistics Server";
    private const string RtssHooksDllName = "RTSSHooks64.dll";
    private static readonly TimeSpan PermissionCacheTtl = TimeSpan.FromSeconds(3);

    private static readonly HashSet<string> ProtectedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        string.Empty,
        "Global",
        "LosslessScaling.exe",
        "LosslessScaling",
        "ConsoleMode.exe",
        "ConsoleMode"
    };

    private readonly IAppLogger _logger;
    private readonly object _hookLock = new();
    private readonly object _installLock = new();
    private readonly object _permissionCacheLock = new();

    private string? _installDirectory;
    private bool _loggedNotDetected;
    private string? _cachedPermissionDir;
    private bool _cachedPermissionResult;
    private DateTimeOffset _cachedPermissionAtUtc;
    private bool _disposed;

    private nint _hooksModuleHandle;
    private LoadProfileDelegate? _loadProfile;
    private SaveProfileDelegate? _saveProfile;
    private GetProfilePropertyDelegate? _getProfileProperty;
    private SetProfilePropertyDelegate? _setProfileProperty;
    private UpdateProfilesDelegate? _updateProfiles;

    public RtssService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _installDirectory = ResolveInstallDirectory();
    }

    public string? InstallDirectory
    {
        get
        {
            lock (_installLock)
            {
                if (string.IsNullOrWhiteSpace(_installDirectory) ||
                    !File.Exists(Path.Combine(_installDirectory, RtssHooksDllName)))
                {
                    _installDirectory = ResolveInstallDirectory();
                }

                return _installDirectory;
            }
        }
    }

    public string? ProfilesDirectory
    {
        get
        {
            string? installDir = InstallDirectory;
            return string.IsNullOrWhiteSpace(installDir)
                ? null
                : Path.Combine(installDir, "Profiles");
        }
    }

    public bool IsInstalled
    {
        get
        {
            string? installDir = InstallDirectory;
            return !string.IsNullOrWhiteSpace(installDir) &&
                   File.Exists(Path.Combine(installDir, RtssHooksDllName));
        }
    }

    public bool IsRunning
    {
        get
        {
            Process[] processes = Process.GetProcessesByName("RTSS");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }
    }

    public static bool CheckProtectedExecutable(string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return true;
        }

        string trimmed = exeName.Trim();
        string fileName = Path.GetFileName(trimmed);
        return ProtectedExecutables.Contains(trimmed) || ProtectedExecutables.Contains(fileName);
    }

    public bool IsProtectedExecutable(string exeName) => CheckProtectedExecutable(exeName);

    public bool TryLaunchRtss()
    {
        if (!IsInstalled || string.IsNullOrWhiteSpace(InstallDirectory))
        {
            _logger.Warn("RTSS", "Cannot launch RTSS because installation directory was not found.");
            return false;
        }

        if (IsRunning)
        {
            return true;
        }

        string rtssExePath = Path.Combine(InstallDirectory, "RTSS.exe");
        if (!File.Exists(rtssExePath))
        {
            _logger.Warn("RTSS", $"RTSS executable not found at '{rtssExePath}'.");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = rtssExePath,
                WorkingDirectory = InstallDirectory,
                UseShellExecute = true
            });
            _logger.Info("RTSS", $"Launched RTSS from '{rtssExePath}'.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("RTSS", $"Failed to launch RTSS from '{rtssExePath}'.", ex);
            return false;
        }
    }

    public bool HasProfileWritePermission()
    {
        string? profilesDir = ProfilesDirectory;
        if (string.IsNullOrWhiteSpace(profilesDir) || !Directory.Exists(profilesDir))
        {
            return false;
        }

        lock (_permissionCacheLock)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (string.Equals(_cachedPermissionDir, profilesDir, StringComparison.OrdinalIgnoreCase) &&
                now - _cachedPermissionAtUtc < PermissionCacheTtl)
            {
                return _cachedPermissionResult;
            }

            bool writable = ProbeDirectoryWritable(profilesDir);
            _cachedPermissionDir = profilesDir;
            _cachedPermissionResult = writable;
            _cachedPermissionAtUtc = now;
            return writable;
        }
    }

    internal static bool ProbeDirectoryWritable(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        string probePath = Path.Combine(directoryPath, $".consolemode_write_probe_{Guid.NewGuid():N}.tmp");
        try
        {
            using var fs = new FileStream(
                probePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probePath))
                {
                    File.Delete(probePath);
                }
            }
            catch
            {
                // Best-effort cleanup if DeleteOnClose did not remove the probe file.
            }
        }
    }

    internal static string? BuildIcaclsGrantArguments(string? profilesDir, string? userSid)
    {
        if (string.IsNullOrWhiteSpace(profilesDir) || string.IsNullOrWhiteSpace(userSid))
        {
            return null;
        }

        return $"\"{profilesDir}\" /grant *{userSid.Trim()}:(OI)(CI)M /T";
    }

    private void InvalidateWritePermissionCache()
    {
        lock (_permissionCacheLock)
        {
            _cachedPermissionDir = null;
            _cachedPermissionResult = false;
            _cachedPermissionAtUtc = default;
        }
    }

    public RtssFramerateLimit? GetCurrentFramerateLimit(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return null;
        }

        string normalizedExe = Path.GetFileName(exeName.Trim());
        if (string.IsNullOrWhiteSpace(normalizedExe))
        {
            return null;
        }

        lock (_hookLock)
        {
            if (_disposed || !EnsureHooksLoaded())
            {
                return null;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (int cap, int denom) = ReadFramerateLimitAndDenom();
                return cap > 0
                    ? new RtssFramerateLimit(cap, denom > 1 ? denom : 0)
                    : null;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Failed to read FramerateLimit for '{normalizedExe}'.", ex);
                return null;
            }
        }
    }

    public bool ApplyFramerateLimit(string exeName, RtssFramerateLimit targetLimit, out RtssFramerateLimit? previousLimit)
    {
        previousLimit = null;

        if (targetLimit is null || IsProtectedExecutable(exeName) || targetLimit.Limit < 0 || targetLimit.Denominator < 0)
        {
            _logger.Warn("RTSS", $"Blocked ApplyFramerateLimit for '{exeName}' (limit={targetLimit?.Limit}, denom={targetLimit?.Denominator}).");
            return false;
        }

        string normalizedExe = Path.GetFileName(exeName.Trim());
        if (IsProtectedExecutable(normalizedExe))
        {
            _logger.Warn("RTSS", $"Blocked ApplyFramerateLimit for normalized '{normalizedExe}'.");
            return false;
        }

        if (!HasProfileWritePermission())
        {
            _logger.Warn("RTSS", $"Cannot apply FramerateLimit to '{normalizedExe}': Profiles folder is not writable.");
            return false;
        }

        int desiredDenom = targetLimit.Denominator > 1 ? targetLimit.Denominator : 0;

        lock (_hookLock)
        {
            if (_disposed || !EnsureHooksLoaded())
            {
                return false;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (int existingCap, int existingDenom) = ReadFramerateLimitAndDenom();
                if (existingCap > 0)
                {
                    previousLimit = new RtssFramerateLimit(existingCap, existingDenom > 1 ? existingDenom : 0);
                }

                if (desiredDenom > 1)
                {
                    if (!SetIntProperty(FramerateLimitDenomProperty, desiredDenom))
                    {
                        _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitDenomProperty}', {desiredDenom}) returned FALSE for '{normalizedExe}'.");
                        return false;
                    }
                }
                else if (existingDenom > 1)
                {
                    _logger.Warn("RTSS", $"Profile '{normalizedExe}' had FramerateLimitDenom={existingDenom}; resetting to 0 for integer cap.");
                    SetIntProperty(FramerateLimitDenomProperty, 0);
                }

                if (!SetIntProperty(FramerateLimitProperty, targetLimit.Limit))
                {
                    _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitProperty}', {targetLimit.Limit}) returned FALSE for '{normalizedExe}'.");
                    return false;
                }

                _saveProfile!(normalizedExe);
                _updateProfiles!();

                _loadProfile!(normalizedExe);
                (int verifiedCap, int verifiedDenom) = ReadFramerateLimitAndDenom();
                bool denomMatches = desiredDenom <= 1
                    ? verifiedDenom <= 1
                    : verifiedDenom == desiredDenom;

                if (verifiedCap != targetLimit.Limit || !denomMatches)
                {
                    _logger.Error(
                        "RTSS",
                        $"RTSS readback mismatch for '{normalizedExe}': expected limit={targetLimit.Limit}, denom={desiredDenom}, but read back limit={verifiedCap}, denom={verifiedDenom}.");
                    return false;
                }

                bool rtssRunning = IsRunning;
                _logger.Info(
                    "RTSS",
                    $"Applied cap to '{normalizedExe}': target={targetLimit.Limit} (denom={desiredDenom}), previous={previousLimit?.FormatDisplay() ?? "none"}, readback={verifiedCap} (denom={verifiedDenom}), rtssRunning={rtssRunning}.");

                if (!rtssRunning)
                {
                    _logger.Warn("RTSS", "RTSS.exe is not currently running — profile was saved, but frame limiting will not take effect until RTSS is started.");
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Exception applying FramerateLimit={targetLimit.Limit} (denom={desiredDenom}) for '{normalizedExe}'.", ex);
                return false;
            }
        }
    }

    public bool RestoreFramerateLimit(string exeName, RtssFramerateLimit? previousLimit)
    {
        if (IsProtectedExecutable(exeName))
        {
            _logger.Warn("RTSS", $"Blocked RestoreFramerateLimit for '{exeName}'.");
            return false;
        }

        string normalizedExe = Path.GetFileName(exeName.Trim());
        if (IsProtectedExecutable(normalizedExe))
        {
            _logger.Warn("RTSS", $"Blocked RestoreFramerateLimit for normalized '{normalizedExe}'.");
            return false;
        }

        if (!HasProfileWritePermission())
        {
            _logger.Warn("RTSS", $"Cannot restore FramerateLimit for '{normalizedExe}': Profiles folder is not writable.");
            return false;
        }

        int restoredCap = previousLimit?.IsCapped == true ? previousLimit.Limit : 0;
        int restoredDenom = previousLimit?.IsCapped == true && previousLimit.Denominator > 1
            ? previousLimit.Denominator
            : 0;

        lock (_hookLock)
        {
            if (_disposed || !EnsureHooksLoaded())
            {
                return false;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (_, int existingDenom) = ReadFramerateLimitAndDenom();

                if (restoredDenom > 1)
                {
                    if (!SetIntProperty(FramerateLimitDenomProperty, restoredDenom))
                    {
                        _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitDenomProperty}', {restoredDenom}) returned FALSE during restore for '{normalizedExe}'.");
                        return false;
                    }
                }
                else if (existingDenom > 1)
                {
                    SetIntProperty(FramerateLimitDenomProperty, 0);
                }

                if (!SetIntProperty(FramerateLimitProperty, restoredCap))
                {
                    _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitProperty}', {restoredCap}) returned FALSE during restore for '{normalizedExe}'.");
                    return false;
                }

                _saveProfile!(normalizedExe);
                _updateProfiles!();

                _loadProfile!(normalizedExe);
                (int verifiedCap, int verifiedDenom) = ReadFramerateLimitAndDenom();
                bool denomMatches = restoredDenom <= 1
                    ? verifiedDenom <= 1
                    : verifiedDenom == restoredDenom;

                if (verifiedCap != restoredCap || !denomMatches)
                {
                    _logger.Error(
                        "RTSS",
                        $"RTSS restore readback mismatch for '{normalizedExe}': expected limit={restoredCap}, denom={restoredDenom}, but read back limit={verifiedCap}, denom={verifiedDenom}.");
                    return false;
                }

                _logger.Info("RTSS", $"Restored '{normalizedExe}' FramerateLimit to {restoredCap} (denom={restoredDenom}, uncapped=0).");
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Exception restoring FramerateLimit={restoredCap} (denom={restoredDenom}) for '{normalizedExe}'.", ex);
                return false;
            }
        }
    }

    public bool RequestProfileWritePermissionElevation()
    {
        string? profilesDir = ProfilesDirectory;
        if (string.IsNullOrWhiteSpace(profilesDir) || !Directory.Exists(profilesDir))
        {
            _logger.Warn("RTSS", "Cannot elevate permissions because RTSS Profiles directory does not exist.");
            return false;
        }

        string? userSid = WindowsIdentity.GetCurrent().User?.Value;
        string? arguments = BuildIcaclsGrantArguments(profilesDir, userSid);
        if (arguments is null)
        {
            _logger.Warn("RTSS", "Cannot determine current user SID for RTSS Profiles ACL grant.");
            return false;
        }

        try
        {
            _logger.Info("RTSS", $"Requesting UAC elevation via icacls for '{profilesDir}' (SID={userSid}).");
            var startInfo = new ProcessStartInfo
            {
                FileName = "icacls.exe",
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                _logger.Warn("RTSS", "icacls process did not start.");
                return false;
            }

            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                _logger.Warn("RTSS", "icacls elevation timed out.");
                return false;
            }

            InvalidateWritePermissionCache();
            bool granted = process.ExitCode == 0 && HasProfileWritePermission();
            _logger.Info("RTSS", $"icacls finished with exitCode={process.ExitCode}, writable={granted}.");
            return granted;
        }
        catch (Exception ex)
        {
            _logger.Error("RTSS", "UAC permission elevation for RTSS Profiles folder failed or was cancelled.", ex);
            return false;
        }
    }

    public void Dispose()
    {
        lock (_hookLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_hooksModuleHandle != 0)
            {
                NativeLibrary.Free(_hooksModuleHandle);
                _hooksModuleHandle = 0;
            }

            _loadProfile = null;
            _saveProfile = null;
            _getProfileProperty = null;
            _setProfileProperty = null;
            _updateProfiles = null;
        }
    }

    private (int Cap, int Denom) ReadFramerateLimitAndDenom()
    {
        int cap = 0;
        byte[] capBytes = new byte[sizeof(int)];
        if (_getProfileProperty!(FramerateLimitProperty, capBytes, (uint)capBytes.Length) != 0)
        {
            cap = BitConverter.ToInt32(capBytes, 0);
        }

        int denom = 0;
        byte[] denomBytes = new byte[sizeof(int)];
        if (_getProfileProperty!(FramerateLimitDenomProperty, denomBytes, (uint)denomBytes.Length) != 0)
        {
            denom = BitConverter.ToInt32(denomBytes, 0);
        }

        return (cap, denom);
    }

    private bool SetIntProperty(string propertyName, int value)
    {
        byte[] bytes = BitConverter.GetBytes(value);
        uint result = _setProfileProperty!(propertyName, bytes, (uint)bytes.Length);
        return result != 0;
    }

    private bool EnsureHooksLoaded()
    {
        if (_hooksModuleHandle != 0 &&
            _loadProfile is not null &&
            _saveProfile is not null &&
            _getProfileProperty is not null &&
            _setProfileProperty is not null &&
            _updateProfiles is not null)
        {
            return true;
        }

        if (IsInstalled)
        {
            string? installDir = _installDirectory;
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                string dllPath = Path.Combine(installDir, RtssHooksDllName);
                if (!NativeLibrary.TryLoad(dllPath, out _hooksModuleHandle))
                {
                    _logger.Error("RTSS", $"NativeLibrary.TryLoad failed for '{dllPath}'.");
                    return false;
                }

                if (!TryBindExport("LoadProfile", out _loadProfile) ||
                    !TryBindExport("SaveProfile", out _saveProfile) ||
                    !TryBindExport("GetProfileProperty", out _getProfileProperty) ||
                    !TryBindExport("SetProfileProperty", out _setProfileProperty) ||
                    !TryBindExport("UpdateProfiles", out _updateProfiles))
                {
                    _logger.Error("RTSS", $"Failed to bind one or more required exports from '{dllPath}'.");
                    NativeLibrary.Free(_hooksModuleHandle);
                    _hooksModuleHandle = 0;
                    return false;
                }

                _logger.Info("RTSS", $"Loaded '{dllPath}' exports successfully.");
                return true;
            }
        }

        _logger.Warn("RTSS", "Cannot load RTSSHooks64.dll because RTSS is not installed.");
        return false;
    }

    private bool TryBindExport<TDelegate>(string exportName, out TDelegate? boundDelegate) where TDelegate : Delegate
    {
        boundDelegate = null;
        if (!NativeLibrary.TryGetExport(_hooksModuleHandle, exportName, out nint address))
        {
            _logger.Error("RTSS", $"Export '{exportName}' not found in {RtssHooksDllName}.");
            return false;
        }

        boundDelegate = Marshal.GetDelegateForFunctionPointer<TDelegate>(address);
        return true;
    }

    private string? ResolveInstallDirectory()
    {
        string[] registryKeys =
        [
            @"SOFTWARE\WOW6432Node\Unwinder\RTSS",
            @"SOFTWARE\Unwinder\RTSS"
        ];

        foreach (string keyPath in registryKeys)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key is null)
                {
                    continue;
                }

                string? path = key.GetValue("InstallPath") as string ?? key.GetValue("InstallDir") as string;
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    _loggedNotDetected = false;
                    _logger.Info("RTSS", $"Resolved RTSS install directory from HKLM\\{keyPath}: '{path}'.");
                    return path;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Error reading RTSS registry key HKLM\\{keyPath}.", ex);
            }
        }

        if (Directory.Exists(DefaultRtssPath))
        {
            _loggedNotDetected = false;
            _logger.Info("RTSS", $"Resolved RTSS install directory from default path: '{DefaultRtssPath}'.");
            return DefaultRtssPath;
        }

        if (!_loggedNotDetected)
        {
            _loggedNotDetected = true;
            _logger.Warn("RTSS", "RTSS installation directory not detected.");
        }

        return null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void LoadProfileDelegate(string profileName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void SaveProfileDelegate(string profileName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate uint GetProfilePropertyDelegate(string propertyName, byte[] value, uint size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate uint SetProfilePropertyDelegate(string propertyName, byte[] value, uint size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UpdateProfilesDelegate();
}
