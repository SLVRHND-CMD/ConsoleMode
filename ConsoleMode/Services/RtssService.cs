using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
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
    private nint _hooksModuleHandle;
    private LoadProfileDelegate? _loadProfile;
    private SaveProfileDelegate? _saveProfile;
    private GetProfilePropertyDelegate? _getProfileProperty;
    private SetProfilePropertyDelegate? _setProfileProperty;
    private UpdateProfilesDelegate? _updateProfiles;

    public RtssService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        InstallDirectory = ResolveInstallDirectory();
    }

    public string? InstallDirectory { get; }

    public string? ProfilesDirectory =>
        string.IsNullOrWhiteSpace(InstallDirectory)
            ? null
            : Path.Combine(InstallDirectory, "Profiles");

    public bool IsInstalled =>
        !string.IsNullOrWhiteSpace(InstallDirectory) &&
        File.Exists(Path.Combine(InstallDirectory, RtssHooksDllName));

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

        try
        {
            var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            var directoryInfo = new DirectoryInfo(profilesDir);
            DirectorySecurity security = directoryInfo.GetAccessControl();
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));

            bool allowWrite = false;
            bool denyWrite = false;
            FileSystemRights requiredRights = FileSystemRights.WriteData | FileSystemRights.CreateFiles;

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.IdentityReference is not SecurityIdentifier sid)
                {
                    continue;
                }

                bool matchesUser = (identity.User is not null && sid.Equals(identity.User)) ||
                                   (identity.Groups?.Contains(sid) ?? false) ||
                                   principal.IsInRole(sid);

                if (!matchesUser)
                {
                    continue;
                }

                bool touchesRequired = (rule.FileSystemRights & requiredRights) != 0 ||
                                       (rule.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify ||
                                       (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;

                if (!touchesRequired)
                {
                    continue;
                }

                if (rule.AccessControlType == AccessControlType.Deny)
                {
                    denyWrite = true;
                }
                else if (rule.AccessControlType == AccessControlType.Allow)
                {
                    allowWrite = true;
                }
            }

            return allowWrite && !denyWrite;
        }
        catch (Exception ex)
        {
            _logger.Error("RTSS", $"Failed to evaluate ACL permissions on '{profilesDir}'.", ex);
            return false;
        }
    }

    public int? GetCurrentFramerateLimit(string exeName)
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
            if (!EnsureHooksLoaded())
            {
                return null;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (int cap, int denom) = ReadFramerateLimitAndDenom();
                if (cap <= 0)
                {
                    return null;
                }

                return denom > 1
                    ? (int)Math.Round(cap / (double)denom)
                    : cap;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Failed to read FramerateLimit for '{normalizedExe}'.", ex);
                return null;
            }
        }
    }

    public bool ApplyFramerateLimit(string exeName, int fpsLimit, out int? previousLimit)
    {
        previousLimit = null;

        if (IsProtectedExecutable(exeName) || fpsLimit < 0)
        {
            _logger.Warn("RTSS", $"Blocked ApplyFramerateLimit for '{exeName}' (limit={fpsLimit}).");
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

        lock (_hookLock)
        {
            if (!EnsureHooksLoaded())
            {
                return false;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (int existingCap, int existingDenom) = ReadFramerateLimitAndDenom();
                if (existingCap > 0)
                {
                    previousLimit = existingDenom > 1
                        ? (int)Math.Round(existingCap / (double)existingDenom)
                        : existingCap;
                }

                if (existingDenom > 1)
                {
                    _logger.Warn("RTSS", $"Profile '{normalizedExe}' had FramerateLimitDenom={existingDenom}; resetting to 0 to prevent fractional scaling.");
                    SetIntProperty(FramerateLimitDenomProperty, 0);
                }

                bool setOk = SetIntProperty(FramerateLimitProperty, fpsLimit);
                if (!setOk)
                {
                    _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitProperty}', {fpsLimit}) returned FALSE for '{normalizedExe}'.");
                    return false;
                }

                _saveProfile!(normalizedExe);
                _updateProfiles!();

                _loadProfile!(normalizedExe);
                (int verifiedCap, int verifiedDenom) = ReadFramerateLimitAndDenom();
                bool rtssRunning = IsRunning;
                _logger.Info(
                    "RTSS",
                    $"Applied cap to '{normalizedExe}': target={fpsLimit}, previous={previousLimit?.ToString() ?? "none"}, readback={verifiedCap} (denom={verifiedDenom}), rtssRunning={rtssRunning}.");

                if (!rtssRunning)
                {
                    _logger.Warn("RTSS", "RTSS.exe is not currently running — profile was saved, but frame limiting will not take effect until RTSS is started.");
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Exception applying FramerateLimit={fpsLimit} for '{normalizedExe}'.", ex);
                return false;
            }
        }
    }

    public bool RestoreFramerateLimit(string exeName, int? previousLimit)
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

        int restoredValue = previousLimit is > 0 ? previousLimit.Value : 0;

        lock (_hookLock)
        {
            if (!EnsureHooksLoaded())
            {
                return false;
            }

            try
            {
                _loadProfile!(normalizedExe);
                (_, int existingDenom) = ReadFramerateLimitAndDenom();
                if (existingDenom > 1)
                {
                    SetIntProperty(FramerateLimitDenomProperty, 0);
                }

                bool setOk = SetIntProperty(FramerateLimitProperty, restoredValue);
                if (!setOk)
                {
                    _logger.Error("RTSS", $"SetProfileProperty('{FramerateLimitProperty}', {restoredValue}) returned FALSE during restore for '{normalizedExe}'.");
                    return false;
                }

                _saveProfile!(normalizedExe);
                _updateProfiles!();
                _logger.Info("RTSS", $"Restored '{normalizedExe}' FramerateLimit to {restoredValue} (uncapped=0).");
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("RTSS", $"Exception restoring FramerateLimit={restoredValue} for '{normalizedExe}'.", ex);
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

        try
        {
            _logger.Info("RTSS", $"Requesting UAC elevation via icacls for '{profilesDir}'.");
            var startInfo = new ProcessStartInfo
            {
                FileName = "icacls.exe",
                Arguments = $"\"{profilesDir}\" /grant *S-1-5-32-545:(OI)(CI)M /T",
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

            process.WaitForExit();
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

        if (!IsInstalled || string.IsNullOrWhiteSpace(InstallDirectory))
        {
            _logger.Warn("RTSS", "Cannot load RTSSHooks64.dll because RTSS is not installed.");
            return false;
        }

        string dllPath = Path.Combine(InstallDirectory, RtssHooksDllName);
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
            _logger.Info("RTSS", $"Resolved RTSS install directory from default path: '{DefaultRtssPath}'.");
            return DefaultRtssPath;
        }

        _logger.Warn("RTSS", "RTSS installation directory not detected.");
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
