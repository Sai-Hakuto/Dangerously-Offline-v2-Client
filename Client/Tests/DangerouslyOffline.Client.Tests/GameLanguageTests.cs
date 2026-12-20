using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests;

public sealed class GameLanguageTests
{
    private const string Exe = @"E:\Elite Dangerous\Products\elite-dangerous-odyssey-64\EliteDangerous64.exe";
    private static readonly string Zeros = new('0', 64);

    [Fact]
    public void DefaultCommandLineIsTheHistoricalLine()
    {
        var historical = '"' + Exe + "\" \"ServerToken " + Zeros + " " + Zeros + " \" /novr";
        Assert.Equal(historical, GameLanguage.CommandLine(Exe, null));
        Assert.Equal(historical, GameLanguage.CommandLine(Exe, ""));
    }

    [Fact]
    public void RussianUsesTheOfficialLauncherSwitchBeforeNovr()
    {
        Assert.Equal('"' + Exe + "\" \"ServerToken " + Zeros + " " + Zeros + " \" /language Russian\\\\RU /novr", GameLanguage.CommandLine(Exe, "ru"));
        // Two literal backslashes, byte-for-byte the official satellite resource (52 75 73 73 69 61 6e 5c 5c 52 55).
        Assert.Equal(@"/language English\\UK", GameLanguage.Switch("en"));
        Assert.Equal(2, GameLanguage.Values["ru"].Count(c => c == '\\'));
    }

    [Theory]
    [InlineData("RU")]
    [InlineData("Russian")]
    [InlineData("ru /vr")]
    [InlineData("ru\" x")]
    public void UnknownLanguagesAreRejected(string code)
    {
        Assert.False(GameLanguage.IsValid(code));
        Assert.Throws<ArgumentException>(() => GameLanguage.CommandLine(Exe, code));
    }
}
