using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Models;

public sealed class DisplayCapabilities
{
    public string DeviceName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public int BitsPerPel { get; init; }
    public int CurrentRefreshRateHz { get; init; }
    public double? ExactRefreshRateHz { get; init; }
    public IReadOnlyList<int> SupportedRefreshRatesHz { get; init; } = [];
    public IReadOnlyDictionary<int, double> ExactRefreshRatesByNominalHz { get; init; } = new Dictionary<int, double>();

    public int MaxRefreshRateHz => SupportedRefreshRatesHz.Count > 0
        ? SupportedRefreshRatesHz.Max()
        : CurrentRefreshRateHz;

    public bool Has120HzMode => SupportedRefreshRatesHz.Any(Is120Multiple);
    public bool Supports40FpsFixed => SupportedRefreshRatesHz.Any(Is40Multiple);
    public bool Supports40FpsVrr => MaxRefreshRateHz >= 119;
    public bool Supports40Fps => Supports40FpsFixed || Supports40FpsVrr;
    public bool SupportsLsfg3x => Has120HzMode;
    public bool Supports30Fps => SupportedRefreshRatesHz.Any(Is30Multiple) || MaxRefreshRateHz >= 59;
    public bool Supports60Fps => SupportedRefreshRatesHz.Any(Is60Multiple) || MaxRefreshRateHz >= 59;

    public static bool Is120Multiple(int hz) => (hz >= 120 && hz % 120 == 0) || hz == 119 || hz == 239;
    public static bool Is40Multiple(int hz) => (hz >= 120 && hz % 40 == 0) || hz == 119 || hz == 239;
    public static bool Is30Multiple(int hz) => (hz >= 60 && hz % 30 == 0) || hz == 59 || hz == 119 || hz == 239;
    public static bool Is60Multiple(int hz) => (hz >= 60 && hz % 60 == 0) || hz == 59 || hz == 119 || hz == 179 || hz == 239;

    public static int GetTargetFps(TargetFpsMode mode) => mode switch
    {
        TargetFpsMode.Performance60 => 60,
        TargetFpsMode.Balanced40 => 40,
        TargetFpsMode.Lsfg3xCompanion => 40,
        TargetFpsMode.Cinematic30 => 30,
        _ => 0
    };

    public bool IsModeSupported(TargetFpsMode mode, SyncStrategy syncStrategy) => mode switch
    {
        TargetFpsMode.Off => true,
        TargetFpsMode.Lsfg3xCompanion => SupportsLsfg3x,
        TargetFpsMode.Balanced40 => syncStrategy == SyncStrategy.Vrr ? Supports40FpsVrr : Supports40FpsFixed,
        TargetFpsMode.Performance60 => syncStrategy == SyncStrategy.Vrr
            ? MaxRefreshRateHz >= 59
            : SupportedRefreshRatesHz.Any(Is60Multiple),
        TargetFpsMode.Cinematic30 => syncStrategy == SyncStrategy.Vrr
            ? MaxRefreshRateHz >= 59
            : SupportedRefreshRatesHz.Any(Is30Multiple),
        _ => false
    };

    public int? GetBestRefreshRateHz(TargetFpsMode mode, SyncStrategy syncStrategy)
    {
        switch (mode)
        {
            case TargetFpsMode.Off:
                return null;

            case TargetFpsMode.Lsfg3xCompanion:
                // LSFG 3x requires a 120Hz base (40 FPS x 3 = 120 FPS) even when VRR is selected.
                if (SupportedRefreshRatesHz.Contains(120))
                {
                    return 120;
                }

                if (SupportedRefreshRatesHz.Contains(119))
                {
                    return 119;
                }

                var lsfgMatch = SupportedRefreshRatesHz
                    .Where(Is120Multiple)
                    .OrderBy(hz => hz)
                    .FirstOrDefault();

                return lsfgMatch > 0 ? lsfgMatch : null;

            case TargetFpsMode.Balanced40:
                if (syncStrategy == SyncStrategy.Vrr)
                {
                    return null;
                }

                if (SupportedRefreshRatesHz.Contains(120))
                {
                    return 120;
                }

                if (SupportedRefreshRatesHz.Contains(119))
                {
                    return 119;
                }

                var balancedMatch = SupportedRefreshRatesHz
                    .Where(Is40Multiple)
                    .OrderBy(hz => hz)
                    .FirstOrDefault();

                return balancedMatch > 0 ? balancedMatch : null;

            case TargetFpsMode.Cinematic30:
                if (syncStrategy == SyncStrategy.Vrr)
                {
                    return null;
                }

                // Keep the current refresh rate if it is already an even 30 FPS multiple (e.g. 120Hz/119Hz/60Hz)
                // to avoid unnecessary HDMI/HDR blackout flicker.
                if (Is30Multiple(CurrentRefreshRateHz) &&
                    (SupportedRefreshRatesHz.Count == 0 || SupportedRefreshRatesHz.Contains(CurrentRefreshRateHz)))
                {
                    return CurrentRefreshRateHz;
                }

                if (SupportedRefreshRatesHz.Contains(60))
                {
                    return 60;
                }

                if (SupportedRefreshRatesHz.Contains(59))
                {
                    return 59;
                }

                var cinematicMatch = SupportedRefreshRatesHz
                    .Where(Is30Multiple)
                    .OrderBy(hz => hz)
                    .FirstOrDefault();

                return cinematicMatch > 0 ? cinematicMatch : null;

            case TargetFpsMode.Performance60:
                if (syncStrategy == SyncStrategy.Vrr)
                {
                    return null;
                }

                // Keep the current refresh rate if it is already an even 60 FPS multiple (e.g. 120Hz/60Hz)
                // to avoid unnecessary mode-switch flicker.
                if (Is60Multiple(CurrentRefreshRateHz) &&
                    (SupportedRefreshRatesHz.Count == 0 || SupportedRefreshRatesHz.Contains(CurrentRefreshRateHz)))
                {
                    return CurrentRefreshRateHz;
                }

                if (SupportedRefreshRatesHz.Contains(120))
                {
                    return 120;
                }

                if (SupportedRefreshRatesHz.Contains(119))
                {
                    return 119;
                }

                if (SupportedRefreshRatesHz.Contains(60))
                {
                    return 60;
                }

                if (SupportedRefreshRatesHz.Contains(59))
                {
                    return 59;
                }

                var perfMatch = SupportedRefreshRatesHz
                    .Where(Is60Multiple)
                    .OrderBy(hz => hz)
                    .FirstOrDefault();

                return perfMatch > 0 ? perfMatch : null;

            default:
                return null;
        }
    }

    public RtssFramerateLimit GetTargetFramerateLimit(
        TargetFpsMode mode,
        SyncStrategy syncStrategy,
        int? targetRefreshRateHz)
    {
        int baseFps = GetTargetFps(mode);
        if (baseFps <= 0)
        {
            return new RtssFramerateLimit(0, 0);
        }

        if (!targetRefreshRateHz.HasValue)
        {
            return new RtssFramerateLimit(baseFps, 0);
        }

        double? exactHz = null;
        if (ExactRefreshRatesByNominalHz.TryGetValue(targetRefreshRateHz.Value, out double mappedHz) && mappedHz > 0)
        {
            exactHz = mappedHz;
        }
        else if (targetRefreshRateHz.Value == CurrentRefreshRateHz && ExactRefreshRateHz is > 0)
        {
            exactHz = ExactRefreshRateHz.Value;
        }
        else if (targetRefreshRateHz.Value is 59 or 119 or 239)
        {
            exactHz = (targetRefreshRateHz.Value + 1) * 1000.0 / 1001.0;
        }

        if (exactHz.HasValue)
        {
            int divisor = Math.Max(1, (int)Math.Round(exactHz.Value / baseFps));
            double exactFps = exactHz.Value / divisor;
            if (Math.Abs(exactFps - baseFps) <= 0.5)
            {
                return RtssFramerateLimit.FromExactFps(exactFps, denominator: 100);
            }
        }

        return new RtssFramerateLimit(baseFps, 0);
    }
}
