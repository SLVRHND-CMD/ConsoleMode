using System.Runtime.InteropServices;
using ConsoleMode.Models;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Services;

public sealed class DisplayService : IDisplayService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DM_BITSPERPEL = 0x00040000;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_TEST = 0x00000002;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;

    private readonly IAppLogger _logger;

    public DisplayService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public DisplayCapabilities GetPrimaryDisplayCapabilities()
    {
        string deviceName = GetPrimaryDisplayDeviceName();

        DEVMODEW currentMode = CreateDevMode();
        if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref currentMode))
        {
            _logger.Warn("Display", $"EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS) failed for '{deviceName}' (win32={Marshal.GetLastWin32Error()}).");
            return new DisplayCapabilities
            {
                DeviceName = deviceName,
                SupportedRefreshRatesHz = []
            };
        }

        int width = (int)currentMode.dmPelsWidth;
        int height = (int)currentMode.dmPelsHeight;
        int bpp = (int)currentMode.dmBitsPerPel;
        int currentHz = (int)currentMode.dmDisplayFrequency;

        var supportedRates = new SortedSet<int>();
        if (currentHz > 0)
        {
            supportedRates.Add(currentHz);
        }

        int modeIndex = 0;
        DEVMODEW enumeratedMode = CreateDevMode();
        while (EnumDisplaySettingsW(null, modeIndex, ref enumeratedMode))
        {
            if (enumeratedMode.dmPelsWidth == currentMode.dmPelsWidth &&
                enumeratedMode.dmPelsHeight == currentMode.dmPelsHeight &&
                enumeratedMode.dmBitsPerPel == currentMode.dmBitsPerPel &&
                enumeratedMode.dmDisplayFrequency > 0)
            {
                supportedRates.Add((int)enumeratedMode.dmDisplayFrequency);
            }

            modeIndex++;
            enumeratedMode = CreateDevMode();
        }

        return new DisplayCapabilities
        {
            DeviceName = deviceName,
            Width = width,
            Height = height,
            BitsPerPel = bpp,
            CurrentRefreshRateHz = currentHz,
            SupportedRefreshRatesHz = supportedRates.ToList()
        };
    }

    public bool SetRefreshRate(int refreshRateHz)
    {
        if (refreshRateHz <= 0)
        {
            _logger.Warn("Display", $"Rejected invalid refresh rate request: {refreshRateHz}Hz.");
            return false;
        }

        DEVMODEW mode = CreateDevMode();
        if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref mode))
        {
            _logger.Error("Display", $"EnumDisplaySettingsW failed before switching to {refreshRateHz}Hz (win32={Marshal.GetLastWin32Error()}).");
            return false;
        }

        int previousHz = (int)mode.dmDisplayFrequency;
        if (previousHz == refreshRateHz)
        {
            _logger.Info("Display", $"Display already at {refreshRateHz}Hz; no mode change needed.");
            return true;
        }

        mode.dmFields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
        mode.dmDisplayFrequency = (uint)refreshRateHz;

        int testResult = ChangeDisplaySettingsExW(null, ref mode, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (testResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Warn("Display", $"CDS_TEST failed for {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(testResult)}.");
            return false;
        }

        int applyResult = ChangeDisplaySettingsExW(null, ref mode, IntPtr.Zero, 0, IntPtr.Zero);
        if (applyResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Error("Display", $"ChangeDisplaySettingsExW apply failed for {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(applyResult)}.");
            return false;
        }

        DEVMODEW verifiedMode = CreateDevMode();
        if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref verifiedMode))
        {
            int verifiedHz = (int)verifiedMode.dmDisplayFrequency;
            if (verifiedHz != refreshRateHz)
            {
                _logger.Warn("Display", $"Requested {refreshRateHz}Hz, Win32 returned SUCCESS, but live display reports {verifiedHz}Hz.");
            }
            else
            {
                _logger.Info("Display", $"Switched display refresh rate from {previousHz}Hz to {verifiedHz}Hz.");
            }
        }
        else
        {
            _logger.Info("Display", $"Switched display refresh rate from {previousHz}Hz to {refreshRateHz}Hz.");
        }

        return true;
    }

    private static string DescribeDispChangeResult(int code) => code switch
    {
        0 => "DISP_CHANGE_SUCCESSFUL (0)",
        1 => "DISP_CHANGE_RESTART (1)",
        -1 => "DISP_CHANGE_FAILED (-1)",
        -2 => "DISP_CHANGE_BADMODE (-2)",
        -3 => "DISP_CHANGE_NOTUPDATED (-3)",
        -4 => "DISP_CHANGE_BADFLAGS (-4)",
        -5 => "DISP_CHANGE_BADPARAM (-5)",
        -6 => "DISP_CHANGE_BADDUALVIEW (-6)",
        _ => $"DISP_CHANGE_UNKNOWN ({code})"
    };

    private static string GetPrimaryDisplayDeviceName()
    {
        uint deviceIndex = 0;
        var displayDevice = new DISPLAY_DEVICEW
        {
            cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>()
        };

        while (EnumDisplayDevicesW(null, deviceIndex, ref displayDevice, 0))
        {
            if ((displayDevice.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 &&
                (displayDevice.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
            {
                return displayDevice.DeviceName;
            }

            deviceIndex++;
            displayDevice = new DISPLAY_DEVICEW
            {
                cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>()
            };
        }

        return @"\\.\DISPLAY1";
    }

    private static DEVMODEW CreateDevMode() => new()
    {
        dmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(
        string? lpszDeviceName,
        int iModeNum,
        ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName,
        ref DEVMODEW lpDevMode,
        IntPtr hwnd,
        uint dwflags,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DISPLAY_DEVICEW lpDisplayDevice,
        uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public uint cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public uint StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;

        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;

        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;

        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;

        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }
}
