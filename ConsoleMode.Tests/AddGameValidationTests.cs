using ConsoleMode.Services;
using ConsoleMode.UI;

namespace ConsoleMode.Tests;

public sealed class AddGameValidationTests
{
    [Fact]
    public void ValidateExeInput_AcceptsValidExeAndNormalizesFullPath()
    {
        (bool isValid, string? normalized, string? error) = AddGameDialog.ValidateExeInput(
            @"D:\Games\EldenRing\Game\eldenring.exe",
            RtssService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.True(isValid);
        Assert.Equal("eldenring.exe", normalized);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData("   .exe  ")]
    [InlineData("game.txt")]
    [InlineData("eldenring")]
    [InlineData("bad|name.exe")]
    public void ValidateExeInput_RejectsBareDotExeAndNonExeAndInvalidChars(string input)
    {
        (bool isValid, string? normalized, string? error) = AddGameDialog.ValidateExeInput(
            input,
            RtssService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(isValid);
        Assert.Null(normalized);
        Assert.Contains(".exe", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("LosslessScaling.exe")]
    [InlineData(@"C:\Tools\ConsoleMode.exe")]
    public void ValidateExeInput_RejectsProtectedExecutables(string input)
    {
        (bool isValid, string? normalized, string? error) = AddGameDialog.ValidateExeInput(
            input,
            RtssService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(isValid);
        Assert.Null(normalized);
        Assert.Contains("protected", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateExeInput_EmptyInputRespectsShowEmptyErrorFlag()
    {
        (bool validSilent, _, string? errorSilent) = AddGameDialog.ValidateExeInput(
            "   ",
            RtssService.CheckProtectedExecutable,
            showEmptyError: false);

        Assert.False(validSilent);
        Assert.Null(errorSilent);

        (bool validShown, _, string? errorShown) = AddGameDialog.ValidateExeInput(
            "   ",
            RtssService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(validShown);
        Assert.False(string.IsNullOrWhiteSpace(errorShown));
    }
}
