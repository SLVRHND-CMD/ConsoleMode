using ConsoleMode.Services;

namespace ConsoleMode.Tests;

public sealed class StartupServiceHelpersTests
{
    [Fact]
    public void BuildStartupCommand_QuotesPathAndAppendsTrayFlag()
    {
        string cmd = StartupService.BuildStartupCommand(@"C:\Program Files\ConsoleMode\ConsoleMode.exe");
        Assert.Equal("\"C:\\Program Files\\ConsoleMode\\ConsoleMode.exe\" --tray", cmd);
    }

    [Theory]
    [InlineData("\"C:\\Apps\\ConsoleMode\\ConsoleMode.exe\" --tray", @"c:\apps\consolemode\ConsoleMode.exe", true)]
    [InlineData("\"C:\\Apps\\ConsoleMode\\ConsoleMode.exe\"", @"C:\Apps\ConsoleMode\ConsoleMode.exe", true)]
    [InlineData(@"C:\Apps\ConsoleMode\ConsoleMode.exe --tray", @"C:\Apps\ConsoleMode\ConsoleMode.exe", true)]
    [InlineData("\"D:\\Other\\ConsoleMode.exe\" --tray", @"C:\Apps\ConsoleMode\ConsoleMode.exe", false)]
    [InlineData("", @"C:\Apps\ConsoleMode\ConsoleMode.exe", false)]
    [InlineData(null, @"C:\Apps\ConsoleMode\ConsoleMode.exe", false)]
    public void MatchesProcessPath_MatchesQuotedPathWithOrWithoutTrayArg_CaseInsensitive(
        string? registryValue,
        string currentPath,
        bool expected)
    {
        Assert.Equal(expected, StartupService.MatchesProcessPath(registryValue, currentPath));
    }

    [Fact]
    public void MatchesProcessPath_ReturnsFalseWhenMovedOrEmpty()
    {
        Assert.False(StartupService.MatchesProcessPath("\"C:\\Old\\ConsoleMode.exe\" --tray", @"C:\New\ConsoleMode.exe"));
        Assert.False(StartupService.MatchesProcessPath("\"C:\\Old\\ConsoleMode.exe\" --tray", null));
        Assert.False(StartupService.MatchesProcessPath("\"unterminated", @"C:\Old\ConsoleMode.exe"));
    }
}
