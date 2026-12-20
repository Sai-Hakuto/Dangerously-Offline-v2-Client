using System.Diagnostics;
using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests.Contracts;

/// <summary>docs/contracts/client/LocalPaths.md. Every path lives under the test output folder.</summary>
public sealed class LocalPathsContractTests
{
    private static string Message(string key) { using var scope = AppText.UseLanguage("en-US"); return AppText.Get(key); }
    private static ArgumentException Refused(Action action) { using var scope = AppText.UseLanguage("en-US"); return Assert.Throws<ArgumentException>(action); }

    [Fact]
    public void DirectoryReturnsTheNormalizedAbsolutePathWithoutCreatingIt()
    {
        using var fixture = new ScratchFolder();
        Assert.Equal(fixture.Root, LocalPaths.Directory(fixture.Root));
        Assert.Equal(fixture.Root, LocalPaths.Directory(Path.Combine(fixture.Root, "a", "..", ".")));
        Assert.Equal(fixture.Root, LocalPaths.Directory(fixture.Root.Replace('\\', '/')));
        var missing = Path.Combine(fixture.Root, "missing", "deeper");
        Assert.Equal(missing, LocalPaths.Directory(missing));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "missing")));
        // A trailing separator is kept as Path.GetFullPath leaves it.
        Assert.Equal(fixture.Root + Path.DirectorySeparatorChar, LocalPaths.Directory(fixture.Root + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void RelativePathsResolveAgainstTheCurrentDirectory()
        => Assert.Equal(Path.GetFullPath("relative-contract-folder"), LocalPaths.Directory("relative-contract-folder"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    [InlineData(@"\\server\share")]
    [InlineData("//server/share")]
    [InlineData(@"\\?\C:\folder")]
    [InlineData(@"\\.\pipe\folder")]
    [InlineData("//./pipe/folder")]
    [InlineData("C:\\folder\0name")]
    public void BlankNetworkDeviceAndNulPathsUseTheSelectLocalDirectoryMessage(string path)
    {
        var error = Refused(() => LocalPaths.Directory(path));
        Assert.Equal(Message("LocalPaths.Text034"), error.Message); Assert.Null(error.ParamName);
    }

    [Fact]
    public void NullIsRefusedLikeABlankPath()
        => Assert.Equal(Message("LocalPaths.Text034"), Refused(() => LocalPaths.Directory(null!)).Message);

    [Fact]
    public void AlternateStreamColonAndMissingDriveUseTheUnsupportedDriveMessage()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ScratchFolder();
        Assert.Equal(Message("LocalPaths.Text035"), Refused(() => LocalPaths.Directory(Path.Combine(fixture.Root, "folder:stream"))).Message);
        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var free = Enumerable.Range('D', 23).Select(value => (char)value).FirstOrDefault(letter => !used.Contains(letter));
        if (free != default) Assert.Equal(Message("LocalPaths.Text035"), Refused(() => LocalPaths.Directory(free + @":\contract")).Message);
    }

    [Fact]
    public void FilePathReturnsTheAbsoluteFileAndValidatesItsFolder()
    {
        using var fixture = new ScratchFolder();
        var file = Path.Combine(fixture.Root, "data.json");
        Assert.Equal(file, LocalPaths.FilePath(file));
        Assert.False(File.Exists(file));
        File.WriteAllText(file, "{}");
        Assert.Equal(file, LocalPaths.FilePath(Path.Combine(fixture.Root, "x", "..", "data.json")));
        Assert.Equal(Message("LocalPaths.Text034"), Refused(() => LocalPaths.FilePath(@"\\server\share\file.json")).Message);
    }

    [Fact]
    public void JunctionsAnywhereOnThePathAreRefused()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new ScratchFolder();
        var target = Path.Combine(fixture.Root, "target"); Directory.CreateDirectory(Path.Combine(target, "inner"));
        File.WriteAllText(Path.Combine(target, "inner", "file.txt"), "x");
        var link = Path.Combine(fixture.Root, "link");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            process.StandardOutput.ReadToEnd(); process.WaitForExit();
            if (process.ExitCode != 0 || !Directory.Exists(link)) return; // junctions unavailable on this file system
        }
        try
        {
            Assert.Equal(Message("LocalPaths.Text036"), Refused(() => LocalPaths.Directory(link)).Message);
            Assert.Equal(Message("LocalPaths.Text036"), Refused(() => LocalPaths.Directory(Path.Combine(link, "inner"))).Message);
            Assert.Equal(Message("LocalPaths.Text036"), Refused(() => LocalPaths.Directory(Path.Combine(link, "not-there"))).Message);
            Assert.Equal(Message("LocalPaths.Text036"), Refused(() => LocalPaths.FilePath(Path.Combine(link, "inner", "file.txt"))).Message);
            Assert.Equal(Path.Combine(target, "inner"), LocalPaths.Directory(Path.Combine(target, "inner")));
        }
        finally { Directory.Delete(link); }
    }
}
