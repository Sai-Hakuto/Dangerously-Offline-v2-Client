using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;
using Xunit;

namespace DangerouslyOffline.Client.Tests.Contracts;

/// <summary>docs/contracts/client/GameInstallationInspector.md. Works on a synthetic folder only.</summary>
public sealed class GameInstallationInspectorContractTests
{
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Product(ScratchFolder fixture, string name = "product")
    { var path = Path.Combine(fixture.Root, "Products", name); Directory.CreateDirectory(path); return path; }
    private static byte[] Pe(ushort machine, ushort magic, int offset = 64, int tail = 0)
    {
        var bytes = new byte[offset + 26 + tail]; bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(60), offset);
        bytes[offset] = (byte)'P'; bytes[offset + 1] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 4), machine);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 24), magic);
        return bytes;
    }
    private static async Task<ProductInspection> One(ScratchFolder fixture) => Assert.Single((await new GameInstallationInspector().InspectAsync(fixture.Root)).Products);

    [Fact]
    public async Task MissingFolderAndNetworkPathAreRefused()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        var missing = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => new GameInstallationInspector().InspectAsync(Path.Combine(fixture.Root, "absent")));
        Assert.Equal(AppText.Get("GameInstallationInspector.Text017"), missing.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => new GameInstallationInspector().InspectAsync(@"\\server\share\game"));
    }

    [Fact]
    public async Task FolderWithoutProductsYieldsAnEmptyReportWithOneWarning()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        File.WriteAllText(Path.Combine(fixture.Root, "Products"), "a file, not a folder");
        var before = DateTimeOffset.UtcNow;
        var report = await new GameInstallationInspector().InspectAsync(Path.Combine(fixture.Root, "."));
        Assert.Equal("elite-installation-evidence", report.Kind); Assert.Equal(fixture.Root, report.Directory);
        Assert.InRange(report.InspectedAt, before, DateTimeOffset.UtcNow); Assert.Equal(TimeSpan.Zero, report.InspectedAt.Offset);
        Assert.False(report.LauncherPresent); Assert.Empty(report.Products);
        Assert.Equal(AppText.Get("GameInstallationInspector.Text018"), Assert.Single(report.Warnings));
    }

    [Fact]
    public async Task ProductsAreListedByFolderNameIgnoringCaseAndABareFolderOnlyWarns()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder();
        foreach (var name in new[] { "b-two", "A-one", "c-three" }) Product(fixture, name);
        File.WriteAllText(Path.Combine(fixture.Root, "Products", "loose-file.txt"), "ignored");
        var report = await new GameInstallationInspector().InspectAsync(fixture.Root);
        Assert.Empty(report.Warnings);
        Assert.Equal(["A-one", "b-two", "c-three"], report.Products.Select(product => product.Directory));
        Assert.All(report.Products, product =>
        {
            Assert.Null(product.Name); Assert.Null(product.Version); Assert.Null(product.Executable);
            Assert.Null(product.ExecutableEvidence); Assert.Null(product.Pe); Assert.Null(product.VersionInfoEvidence); Assert.Null(product.AppConfigEvidence);
            Assert.Empty(product.Dictionaries); Assert.Empty(product.AppConfigSections); Assert.Empty(product.ServiceHosts);
            Assert.Equal(AppText.Get("GameInstallationInspector.Text020"), Assert.Single(product.Warnings));
        });
    }

    [Fact]
    public async Task FullReportGoldenJson()
    {
        using var fixture = new ScratchFolder();
        var product = Product(fixture, "synthetic-product"); Directory.CreateDirectory(Path.Combine(product, "bin"));
        File.WriteAllText(Path.Combine(fixture.Root, "EDLaunch.exe"), "");
        var version = """{"name":"Elite: Synthetic","Version":"1.2.3.4","executable":"bin/Game64.exe","Name":"WRONG","version":"WRONG","Executable":"WRONG.exe"}"""u8.ToArray();
        var executable = Pe(0x8664, 0x20b, tail: 100);
        var config = """
            <AppConfig Home="https://root.example.invalid/" xmlns:x="urn:x">
              <Network Server="https://Api.Example.invalid:8443/path?x=1" Fallback="http://b.example.invalid/" Ftp="ftp://files.example.invalid/"
                       Relative="just/path" ApiKey="https://key-host.invalid/" authToken="https://token-host.invalid/" UserPassword="https://pw-host.invalid/">
                <Inner Url="https://a.example.invalid/x" Dup="HTTPS://API.EXAMPLE.INVALID/" />text https://text-host.invalid/
              </Network>
              <Display />
              <Network Other="1" />
              <x:Extra />
            </AppConfig>
            """u8.ToArray();
        File.WriteAllBytes(Path.Combine(product, "VersionInfo.txt"), version);
        File.WriteAllBytes(Path.Combine(product, "bin", "Game64.exe"), executable);
        File.WriteAllBytes(Path.Combine(product, "AppConfig.xml"), config);
        File.WriteAllBytes(Path.Combine(product, "OodleDictionary2.bin"), "abc"u8.ToArray());
        File.WriteAllBytes(Path.Combine(product, "OodleDictionary10.bin"), []);
        File.WriteAllBytes(Path.Combine(product, "NotOodleDictionary.bin"), [1]);
        File.WriteAllBytes(Path.Combine(product, "bin", "OodleDictionaryNested.bin"), [1]);

        var node = JsonSerializer.SerializeToNode(await new GameInstallationInspector().InspectAsync(fixture.Root), ClientJson.Options)!.AsObject();
        Assert.Equal(fixture.Root, node["directory"]!.GetValue<string>());
        node["directory"] = "ROOT"; node["inspectedAt"] = "TIME";
        var expected = "{\"kind\":\"elite-installation-evidence\",\"inspectedAt\":\"TIME\",\"directory\":\"ROOT\",\"launcherPresent\":true,\"products\":[{"
            + "\"directory\":\"synthetic-product\",\"name\":\"Elite: Synthetic\",\"version\":\"1.2.3.4\",\"executable\":\"bin/Game64.exe\","
            + $"\"executableEvidence\":{{\"name\":\"Game64.exe\",\"length\":190,\"sha256\":\"{Sha(executable)}\"}},"
            + "\"pe\":{\"machine\":\"AMD64\",\"format\":\"PE32\\u002B\",\"valid\":true},"
            + "\"dictionaries\":[{\"name\":\"OodleDictionary10.bin\",\"length\":0,\"sha256\":\"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\"},"
            + "{\"name\":\"OodleDictionary2.bin\",\"length\":3,\"sha256\":\"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad\"}],"
            + "\"appConfigSections\":[\"Network\",\"Display\",\"Extra\"],"
            + "\"serviceHosts\":[\"a.example.invalid\",\"api.example.invalid\",\"b.example.invalid\",\"root.example.invalid\"],"
            + "\"warnings\":[],"
            + $"\"versionInfoEvidence\":{{\"name\":\"VersionInfo.txt\",\"length\":{version.Length},\"sha256\":\"{Sha(version)}\"}},"
            + $"\"appConfigEvidence\":{{\"name\":\"AppConfig.xml\",\"length\":{config.Length},\"sha256\":\"{Sha(config)}\"}}"
            + "}],\"warnings\":[]}";
        Assert.Equal(expected, node.ToJsonString());
    }

    [Fact]
    public async Task VersionInfoProblemsAreWarningsAndEvidenceIsStillRecorded()
    {
        using var language = AppText.UseLanguage("en-US");
        using var fixture = new ScratchFolder(); var product = Product(fixture);
        var versionPath = Path.Combine(product, "VersionInfo.txt");

        File.WriteAllText(versionPath, "{ not json");
        File.WriteAllText(Path.Combine(product, "AppConfig.xml"), "<open>");
        var broken = await One(fixture);
        Assert.Equal([AppText.Get("GameInstallationInspector.Text019"), AppText.Get("GameInstallationInspector.Text023")], broken.Warnings);
        Assert.Equal("VersionInfo.txt", broken.VersionInfoEvidence!.Name); Assert.Equal("AppConfig.xml", broken.AppConfigEvidence!.Name);
        Assert.Null(broken.Name); Assert.Null(broken.Executable); Assert.Empty(broken.AppConfigSections); Assert.Empty(broken.ServiceHosts);
        File.Delete(Path.Combine(product, "AppConfig.xml"));

        File.WriteAllText(versionPath, """{"name":7,"Version":null,"executable":"Missing.exe"}""");
        var missing = await One(fixture);
        Assert.Null(missing.Name); Assert.Null(missing.Version); Assert.Equal("Missing.exe", missing.Executable);
        Assert.Null(missing.ExecutableEvidence); Assert.Null(missing.Pe);
        Assert.Equal(AppText.Get("GameInstallationInspector.Text022"), Assert.Single(missing.Warnings));

        File.WriteAllText(versionPath, """{"name":"N","executable":"   "}""");
        var blank = await One(fixture);
        Assert.Equal("N", blank.Name); Assert.Equal("   ", blank.Executable); Assert.Empty(blank.Warnings);

        File.WriteAllText(Path.Combine(fixture.Root, "outside.exe"), "x");
        File.WriteAllText(versionPath, JsonSerializer.Serialize(new { executable = Path.Combine(fixture.Root, "outside.exe") }));
        var escaped = await One(fixture);
        Assert.Null(escaped.Executable); Assert.Null(escaped.ExecutableEvidence);
        Assert.Equal(AppText.Get("GameInstallationInspector.Text021"), Assert.Single(escaped.Warnings));

        // Observed behaviour: a VersionInfo.txt whose root is not an object is not reported as a warning.
        File.WriteAllText(versionPath, "[1,2]");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new GameInstallationInspector().InspectAsync(fixture.Root));
    }

    public static TheoryData<byte[], string, string, bool> Images()
    {
        byte[] Changed(byte[] bytes, Action<byte[]> change) { change(bytes); return bytes; }
        return new()
        {
            { Pe(0x8664, 0x20b), "AMD64", "PE32+", true },
            { Pe(0x014c, 0x10b), "I386", "PE32", true },
            { Pe(0xaa64, 0x20b, offset: 200), "ARM64", "PE32+", true },
            { Pe(0x00AB, 0x107), "0x00ab", "unknown", true },
            { Changed(Pe(0x8664, 0x20b), bytes => bytes[1] = (byte)'X'), "unknown", "unknown", false },
            { Changed(Pe(0x8664, 0x20b), bytes => bytes[67] = 1), "unknown", "unknown", false },
            { Changed(Pe(0x8664, 0x20b), bytes => bytes[60] = 63), "unknown", "unknown", false },
            { Changed(Pe(0x8664, 0x20b), bytes => bytes[60] = 65), "unknown", "unknown", false },
            { Changed(Pe(0x8664, 0x20b), bytes => bytes[63] = 0x80), "unknown", "unknown", false },
            { "MZ"u8.ToArray(), "unknown", "unknown", false },
            { Pe(0x8664, 0x20b)[..63], "unknown", "unknown", false },
            { Array.Empty<byte>(), "unknown", "unknown", false },
        };
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task ExecutableHeaderIsClassifiedFromItsFirstBytes(byte[] image, string machine, string format, bool valid)
    {
        using var fixture = new ScratchFolder(); var product = Product(fixture);
        File.WriteAllText(Path.Combine(product, "VersionInfo.txt"), """{"executable":"Game.exe"}""");
        File.WriteAllBytes(Path.Combine(product, "Game.exe"), image);
        var result = await One(fixture);
        Assert.Equal(new PeEvidence(machine, format, valid), result.Pe);
        Assert.Equal(new FileEvidence("Game.exe", image.Length, Sha(image)), result.ExecutableEvidence);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void RecordShapesAndDefaults()
    {
        var product = new ProductInspection("d", null, null, null, null, null, [], [], [], []);
        Assert.Null(product.VersionInfoEvidence); Assert.Null(product.AppConfigEvidence);
        var (name, length, sha) = new FileEvidence("n", 1, "h"); Assert.Equal(("n", 1L, "h"), (name, length, sha));
        var (machine, format, valid) = new PeEvidence("m", "f", true); Assert.Equal(("m", "f", true), (machine, format, valid));
        var (kind, at, directory, launcher, products, warnings) = new InstallationInspection("k", DateTimeOffset.UnixEpoch, "d", true, [product], ["w"]);
        Assert.Equal(("k", DateTimeOffset.UnixEpoch, "d", true), (kind, at, directory, launcher));
        Assert.Same(product, Assert.Single(products)); Assert.Equal("w", Assert.Single(warnings));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public async Task AnExecutableDeclaredAboveTheProductFolderIsNotOpenedAndTheWarningUsesTheLanguageInEffect(string language)
    {
        using var scope = AppText.UseLanguage(language);
        using var fixture = new ScratchFolder(); var product = Product(fixture);
        // A real, well-formed image two folders up: it must not be hashed or classified.
        File.WriteAllBytes(Path.Combine(fixture.Root, "Elsewhere.exe"), Pe(0x8664, 0x20b));
        File.WriteAllText(Path.Combine(product, "VersionInfo.txt"), """{"name":"N","Version":"9.8","executable":"../../Elsewhere.exe"}""");
        var result = await One(fixture);
        Assert.Equal("N", result.Name); Assert.Equal("9.8", result.Version);
        Assert.Null(result.Executable); Assert.Null(result.ExecutableEvidence); Assert.Null(result.Pe);
        Assert.Equal(AppText.Catalog(language)["GameInstallationInspector.Text021"], Assert.Single(result.Warnings));
    }
}
