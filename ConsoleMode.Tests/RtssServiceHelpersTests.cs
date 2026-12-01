using ConsoleMode.Services;
using ConsoleMode.Services.Interfaces;

namespace ConsoleMode.Tests;

public sealed class RtssServiceHelpersTests
{
    [Fact]
    public void BuildIcaclsGrantArguments_TargetsCurrentUserSidOnly_NotBuiltinUsers()
    {
        string? args = RtssService.BuildIcaclsGrantArguments(
            @"C:\Program Files (x86)\RivaTuner Statistics Server\Profiles",
            "S-1-5-21-1000-2000-3000-1001");

        Assert.Equal(
            "\"C:\\Program Files (x86)\\RivaTuner Statistics Server\\Profiles\" /grant *S-1-5-21-1000-2000-3000-1001:(OI)(CI)M /T",
            args);
        Assert.DoesNotContain("S-1-5-32-545", args);
    }

    [Theory]
    [InlineData(null, "S-1-5-21-1")]
    [InlineData("", "S-1-5-21-1")]
    [InlineData(@"C:\RTSS\Profiles", null)]
    [InlineData(@"C:\RTSS\Profiles", "   ")]
    public void BuildIcaclsGrantArguments_WhenSidOrPathMissing_ReturnsNull(string? dir, string? sid)
    {
        Assert.Null(RtssService.BuildIcaclsGrantArguments(dir, sid));
    }

    [Fact]
    public void ProbeDirectoryWritable_WritableTempDir_ReturnsTrueAndLeavesNoProbeFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeProbeTests_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);

            bool writable = RtssService.ProbeDirectoryWritable(tempDir);

            Assert.True(writable);
            Assert.Empty(Directory.GetFiles(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ProbeDirectoryWritable_MissingDirectory_ReturnsFalse()
    {
        string missingDir = Path.Combine(Path.GetTempPath(), $"ConsoleModeMissing_{Guid.NewGuid():N}");
        Assert.False(RtssService.ProbeDirectoryWritable(missingDir));
    }

    [Fact]
    public void RtssFramerateLimit_FromExactFps_FormatsAndRoundsCorrectly()
    {
        RtssFramerateLimit ntsc40 = RtssFramerateLimit.FromExactFps(120000.0 / 1001.0 / 3.0);
        Assert.Equal(new RtssFramerateLimit(3996, 100), ntsc40);
        Assert.Equal(40, ntsc40.RoundedFps);
        Assert.Equal("39.96 FPS", ntsc40.FormatDisplay());

        RtssFramerateLimit exact40 = RtssFramerateLimit.FromExactFps(40.0);
        Assert.Equal(new RtssFramerateLimit(40, 0), exact40);
        Assert.Equal("40 FPS", exact40.FormatDisplay());

        RtssFramerateLimit uncapped = RtssFramerateLimit.FromExactFps(0);
        Assert.False(uncapped.IsCapped);
        Assert.Equal("uncapped", uncapped.FormatDisplay());
    }
}
