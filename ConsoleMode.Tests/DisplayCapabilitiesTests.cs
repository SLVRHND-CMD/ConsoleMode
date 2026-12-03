using ConsoleMode.Models;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Tests;

public sealed class DisplayCapabilitiesTests
{
    [Fact]
    public void Monitor60Hz_OnlySupportsCinematic30_AndBlocks40AndLsfg3x()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [50, 60]
        };

        Assert.False(caps.Has120HzMode);
        Assert.False(caps.Supports40Fps);
        Assert.False(caps.SupportsLsfg3x);
        Assert.True(caps.Supports30Fps);

        Assert.False(caps.IsModeSupported(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
        Assert.False(caps.IsModeSupported(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.FixedIntegerRefresh));
        Assert.True(caps.IsModeSupported(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(60, caps.GetBestRefreshRateHz(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh));
    }

    [Fact]
    public void Monitor144HzWith120Hz_Supports40AndLsfg3x_AndPicks120HzForFixed40()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 100, 120, 144]
        };

        Assert.True(caps.Has120HzMode);
        Assert.True(caps.Supports40FpsFixed);
        Assert.True(caps.SupportsLsfg3x);
        Assert.Equal(120, caps.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
        Assert.Null(caps.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.Vrr));
    }

    [Fact]
    public void Lsfg3xCompanion_AlwaysPrioritizes120Hz_EvenWhenVrrSelected()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 240,
            SupportedRefreshRatesHz = [60, 120, 144, 240]
        };

        int? fixedHz = caps.GetBestRefreshRateHz(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.FixedIntegerRefresh);
        int? vrrHz = caps.GetBestRefreshRateHz(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.Vrr);

        Assert.Equal(120, fixedHz);
        Assert.Equal(120, vrrHz);
        Assert.Equal(40, DisplayCapabilities.GetTargetFps(TargetFpsMode.Lsfg3xCompanion));
    }

    [Fact]
    public void Monitor240HzWithout120Hz_Supports40AndLsfg3xAt240_AndOffReturnsZeroAndNull()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 240,
            SupportedRefreshRatesHz = [60, 240]
        };

        Assert.True(caps.Supports40FpsFixed);
        Assert.True(caps.SupportsLsfg3x);
        Assert.Equal(240, caps.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(240, caps.GetBestRefreshRateHz(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.Vrr));
        Assert.Null(caps.GetBestRefreshRateHz(TargetFpsMode.Off, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(0, DisplayCapabilities.GetTargetFps(TargetFpsMode.Off));
    }

    [Fact]
    public void Monitor144HzWithout120Hz_SupportsVrr40_ButBlocksFixed40AndLsfg3x()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 144]
        };

        Assert.False(caps.Supports40FpsFixed);
        Assert.True(caps.Supports40FpsVrr);
        Assert.True(caps.Supports40Fps);
        Assert.False(caps.SupportsLsfg3x);
        Assert.Null(caps.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
        Assert.Null(caps.GetBestRefreshRateHz(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.Vrr));
    }

    [Fact]
    public void FractionalTvRefreshRates_59And119And239Hz_Support30And40AndLsfg3x()
    {
        var tvCaps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 119,
            SupportedRefreshRatesHz = [59, 119]
        };

        Assert.True(tvCaps.Has120HzMode);
        Assert.True(tvCaps.Supports40FpsFixed);
        Assert.True(tvCaps.SupportsLsfg3x);
        Assert.True(tvCaps.Supports30Fps);
        Assert.Equal(119, tvCaps.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(119, tvCaps.GetBestRefreshRateHz(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.Vrr));
        Assert.Equal(119, tvCaps.GetBestRefreshRateHz(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh));

        var tv59Only = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 59,
            SupportedRefreshRatesHz = [59]
        };
        Assert.False(tv59Only.Supports40Fps);
        Assert.True(tv59Only.Supports30Fps);
        Assert.Equal(59, tv59Only.GetBestRefreshRateHz(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh));

        var tv239 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 239,
            SupportedRefreshRatesHz = [59, 239]
        };
        Assert.True(tv239.Has120HzMode);
        Assert.True(tv239.Supports40FpsFixed);
        Assert.Equal(239, tv239.GetBestRefreshRateHz(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh));
    }

    [Fact]
    public void Cinematic30_Keeps120HzWhenAlreadyAt120Hz_AvoidsScreenFlicker()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };

        Assert.Equal(120, caps.GetBestRefreshRateHz(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh));
    }

    [Fact]
    public void GetTargetFramerateLimit_At120HzAnd60Hz_ReturnsIntegerCaps()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };

        Assert.Equal(new RtssFramerateLimit(40, 0), caps.GetTargetFramerateLimit(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh, 120));
        Assert.Equal(new RtssFramerateLimit(30, 0), caps.GetTargetFramerateLimit(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh, 60));
    }

    [Fact]
    public void GetTargetFramerateLimit_At119HzAnd59Hz_ReturnsFractionalCaps()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 119,
            SupportedRefreshRatesHz = [59, 119]
        };

        Assert.Equal(new RtssFramerateLimit(3996, 100), caps.GetTargetFramerateLimit(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh, 119));
        Assert.Equal(new RtssFramerateLimit(3996, 100), caps.GetTargetFramerateLimit(TargetFpsMode.Lsfg3xCompanion, SyncStrategy.FixedIntegerRefresh, 119));
        Assert.Equal(new RtssFramerateLimit(2997, 100), caps.GetTargetFramerateLimit(TargetFpsMode.Cinematic30, SyncStrategy.FixedIntegerRefresh, 59));
    }

    [Fact]
    public void GetTargetFramerateLimit_WithExactRational11988HzNominal120_ReturnsFractional3996Cap()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            ExactRefreshRateHz = 120000.0 / 1001.0,
            SupportedRefreshRatesHz = [60, 120],
            ExactRefreshRatesByNominalHz = new Dictionary<int, double>
            {
                [120] = 120000.0 / 1001.0
            }
        };

        RtssFramerateLimit limit = caps.GetTargetFramerateLimit(TargetFpsMode.Balanced40, SyncStrategy.FixedIntegerRefresh, 120);
        Assert.Equal(new RtssFramerateLimit(3996, 100), limit);
    }

    [Fact]
    public void GetTargetFramerateLimit_UnderVrr_ReturnsIntegerCap()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 119,
            SupportedRefreshRatesHz = [59, 119, 144]
        };

        RtssFramerateLimit limit = caps.GetTargetFramerateLimit(TargetFpsMode.Balanced40, SyncStrategy.Vrr, null);
        Assert.Equal(new RtssFramerateLimit(40, 0), limit);
    }

    [Fact]
    public void Performance60_Prefers120HzWhenSwitchingFrom165Or144Hz_AndKeepsCurrentWhenAlready60Multiple()
    {
        var caps165 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 165,
            SupportedRefreshRatesHz = [60, 120, 144, 165]
        };

        Assert.True(caps165.Supports60Fps);
        Assert.True(caps165.IsModeSupported(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(60, DisplayCapabilities.GetTargetFps(TargetFpsMode.Performance60));
        Assert.Equal(120, caps165.GetBestRefreshRateHz(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));

        var capsAlready60 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60, 120, 165]
        };

        Assert.Equal(60, capsAlready60.GetBestRefreshRateHz(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
    }

    [Fact]
    public void Performance60_On60HzAnd59HzDisplays_Selects60Or59HzAndFractional5994Cap()
    {
        var caps60 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [50, 60]
        };

        Assert.True(caps60.IsModeSupported(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(60, caps60.GetBestRefreshRateHz(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(new RtssFramerateLimit(60, 0), caps60.GetTargetFramerateLimit(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh, 60));

        var caps59 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 59,
            SupportedRefreshRatesHz = [59]
        };

        Assert.True(caps59.IsModeSupported(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(59, caps59.GetBestRefreshRateHz(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh));
        Assert.Equal(new RtssFramerateLimit(5994, 100), caps59.GetTargetFramerateLimit(TargetFpsMode.Performance60, SyncStrategy.FixedIntegerRefresh, 59));
    }

    [Fact]
    public void Performance60_UnderVrr_ReturnsNullHzAndInteger60Cap()
    {
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 144]
        };

        Assert.True(caps.IsModeSupported(TargetFpsMode.Performance60, SyncStrategy.Vrr));
        Assert.Null(caps.GetBestRefreshRateHz(TargetFpsMode.Performance60, SyncStrategy.Vrr));
        Assert.Equal(new RtssFramerateLimit(60, 0), caps.GetTargetFramerateLimit(TargetFpsMode.Performance60, SyncStrategy.Vrr, null));
    }
}
