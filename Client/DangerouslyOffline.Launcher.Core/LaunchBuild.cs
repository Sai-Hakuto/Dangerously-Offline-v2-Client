using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.Client;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

public sealed record LaunchArtifact(string File, string Sha256);
public sealed record LaunchBuild(int Schema, string Revision, string GameSha256, LaunchArtifact Bootstrapper, LaunchArtifact Runtime,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LaunchArtifact? HotModule,
    IReadOnlyList<LaunchArtifact>? ManagedFiles = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LaunchArtifact? Launcher = null)
{
    public const string FileName = "launch-build.json";

    /// <summary>For a player whose profile names a folder without the client: what to pick, and that the file must not be searched for on the internet.</summary>
    public static string NoClientText => UiText.Tr(
        "В этой папке нет файлов игрового клиента. Выберите папку «client» внутри папки лаунчера. Она уже есть на этом компьютере, скачивать ничего не нужно.",
        "This folder does not hold the game client files. Choose the “client” folder inside the launcher folder. It is already on this PC, nothing has to be downloaded.");

    /// <summary>The folder is an absolute path and holds a client build (its manifest exists; the content is checked at the start).</summary>
    public static bool HoldsClient(string? directory)
        => !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) && !directory.StartsWith("\\\\", StringComparison.Ordinal) && File.Exists(Path.Combine(directory, FileName));

    public static LaunchBuild Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var length=new FileInfo(path).Length;
        if (length > 512 * 1024) throw new InvalidDataException("Build manifest exceeds its size limit.");
        var result = JsonSerializer.Deserialize<LaunchBuild>(File.ReadAllBytes(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow });
        if (result is null || string.IsNullOrWhiteSpace(result.Revision)
            || result.Bootstrapper is null || result.Runtime is null
            || !(result.Schema==1 && result.Mode is null && result.HotModule is not null && length<=64*1024
                || result.Schema==2 && result.Mode=="remote-solo" && result.HotModule is null && result.Launcher is not null)
            || result.ManagedFiles is not { Count: > 0 and <= 2048 }
            || result.Schema==1 && result.ManagedFiles.Count>512
            || string.IsNullOrWhiteSpace(result.Bootstrapper.File)
            || result.ManagedFiles.Any(file => string.IsNullOrWhiteSpace(file?.File))
            || !result.ManagedFiles.Any(file => file.File.Replace('\\','/').Equals(Path.ChangeExtension(result.Bootstrapper.File,".dll").Replace('\\','/'),StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unsupported launcher build manifest.");
        return result;
    }

    /// <summary>Setup and PLAY must require the same game image for a given client package.</summary>
    public string RequiredGameHash(string hostHash)
    {
        if (string.IsNullOrEmpty(GameSha256) || (GameSha256 != hostHash && !NativeClientBuild.IsRecognizedHash(GameSha256)))
            throw new InvalidDataException("Build targets a different game image.");
        return GameSha256;
    }

    public static string Resolve(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidDataException("Artifact paths must be relative to their build.");
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Artifact path leaves its build.");
        return full;
    }

    public static async Task VerifyHashAsync(string path, string expected, CancellationToken cancellation = default)
    {
        if (expected is null || expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Missing SHA-256 pin: " + Path.GetFileName(path));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 mismatch: " + Path.GetFileName(path));
    }
}

public sealed record LaunchCheck(IReadOnlyList<string> Errors, IReadOnlyList<string> Facts, LaunchBuild? Build)
{
    public bool Ready => Errors.Count == 0 && Build is not null;
    /// <summary>The verified bootstrapper advertises the personal terminal in remote solo (contract "terminal":1).</summary>
    public bool TerminalSupported { get; init; }
    /// <summary>The bootstrapper accepts a chosen terminal key (contract "terminal":2); an older one gets the default key.</summary>
    public bool TerminalHotkeySupported { get; init; }
    /// <summary>The bootstrapper accepts the accent and window settings (contract "terminal":3: palette presets, custom=, gameaccent=, fullscreen=, minimised=).</summary>
    public bool TerminalAccentSupported { get; init; }
    /// <summary>The bootstrapper accepts EDO's interface language (contract "terminal":4: language=ru|en|lt|et); an older one gets none (the terminal follows the game).</summary>
    public bool TerminalLanguageSupported { get; init; }
    /// <summary>The bootstrapper also accepts Latvian (contract "terminal":5: language=lv); a level-4 one gets no language when lv is chosen.</summary>
    public bool TerminalLatvianSupported { get; init; }
    public IReadOnlyList<LaunchCheckItem> Checks { get; init; } = LaunchCheckItem.Pending();
}

public enum LaunchCheckState { Pending, Checking, Passed, Failed, Skipped }
public sealed record LaunchCheckItem(string Id, string Title, LaunchCheckState Status, string Detail)
{
    public static LaunchCheckItem[] Pending() => new[]
    {
        ("identity", UiText.Tr("Профиль и аккаунт", "Profile and account")), (PilotSave, UiText.Tr("Сохранение пилота", "Pilot save")), ("policy", UiText.Tr("Режим инженеров", "Engineer mode")), ("paths", UiText.Tr("Локальные папки и файлы", "Local folders and files")),
        ("staging", UiText.Tr("Данные внутри рабочей папки", "Data inside the workspace")), ("game", UiText.Tr("Версия игры", "Game version")), ("artifacts", UiText.Tr("Хеши сборки", "Build hashes")),
        ("account", UiText.Tr("Аккаунт и сохранение", "Account and save")), ("hot", UiText.Tr("Модуль рабочей папки", "Workspace module")), ("data", UiText.Tr("Наборы данных", "Data sets")),
        ("pins", UiText.Tr("Закреплённые системы", "Pinned systems")), ("contract", UiText.Tr("Контракт загрузчика", "Bootstrapper contract"))
    }.Select(x => new LaunchCheckItem(x.Item1, x.Item2, LaunchCheckState.Pending, UiText.Tr("Не проверено", "Not checked"))).ToArray();

    /// <summary>The save gate S1 (RELEASE-ONBOARDING-SPEC.md 2.4): runs for every profile, local and remote.</summary>
    public const string PilotSave = "pilotSave";
    /// <summary>The checks a profile runs: a remote-solo profile skips the local workspace checks (its save and data live on the server).</summary>
    public static LaunchCheckItem[] Pending(bool remote) => Pending().Where(c => !remote || c.Id is "identity" or PilotSave or "paths" or "game" or "artifacts" or "contract").ToArray();
}

public sealed class LaunchVerifier
{
    private readonly string gameHash;
    private readonly Func<string> defaultJournals;
#if DEV_BUILD
    private readonly Func<bool> skipPilotSave;
#endif
    public LaunchVerifier() : this(NativeClientBuild.CurrentHash) { }
    /// <param name="defaultJournalsFolder">The journals folder of a profile without its own choice; tests pass a fixture so the real
    /// Saved Games folder is never read.</param>
    /// <param name="developerOverride">The developer override of a developer build (default: the sidecar's environment switch,
    /// <see cref="PilotSaves.DeveloperOverride"/>). A release build ignores it: the save gate is always closed there.</param>
    internal LaunchVerifier(string expectedGameHash, Func<string>? defaultJournalsFolder = null, Func<bool>? developerOverride = null)
    {
        gameHash = expectedGameHash; defaultJournals = defaultJournalsFolder ?? PilotSaves.DefaultFolder;
#if DEV_BUILD
        skipPilotSave = developerOverride ?? PilotSaves.DeveloperOverride;
#else
        _ = developerOverride;   // a release build has no override: the save gate always runs
#endif
    }

    /// <summary>The D5 text (RELEASE-ONBOARDING-SPEC.md 3.5.1): the configured game copy is missing or is not the supported build.</summary>
    public static string WrongGameCopyText(string? hash = null)
    {
        var build = NativeClientBuild.TryFromHash(hash) ?? NativeClientBuild.FromHash(NativeClientBuild.CurrentHash);
        return UiText.Tr("Игре нужна копия версии {0} ({1}); укажите папку с ней.", "The game needs a copy of version {0} ({1}); point to a folder with it.", build.Build, build.Semver);
    }

    public async Task<LaunchCheck> CheckAsync(LaunchProfile p, CancellationToken cancellation = default, IProgress<LaunchCheckItem>? progress = null)
    {
        var errors = new List<string>(); var facts = new List<string>(); LaunchBuild? build = null;
        var remote = p.RemoteSolo is not null;
        var checks = LaunchCheckItem.Pending(remote);
        var current = -1; var errorStart = 0;
        void FinishCurrent()
        {
            if (current < 0) return;
            var failed = errors.Count > errorStart;
            checks[current] = checks[current] with { Status = failed ? LaunchCheckState.Failed : LaunchCheckState.Passed,
                Detail = failed ? string.Join("; ", errors.Skip(errorStart)) : UiText.Tr("Проверено", "Checked") };
            progress?.Report(checks[current]); current = -1;
        }
        void Enter(string id)
        {
            FinishCurrent(); cancellation.ThrowIfCancellationRequested();
            current = Array.FindIndex(checks, x => x.Id == id); errorStart = errors.Count;
            checks[current] = checks[current] with { Status = LaunchCheckState.Checking, Detail = UiText.Tr("Проверка…", "Checking…") }; progress?.Report(checks[current]);
        }
        LaunchCheck Result()
        {
            FinishCurrent();
            if (errors.Count > 0)
                for (var i = 0; i < checks.Length; i++)
                    if (checks[i].Status == LaunchCheckState.Pending) checks[i] = checks[i] with { Status = LaunchCheckState.Skipped, Detail = UiText.Tr("Пропущено", "Skipped") };
            return new(errors.ToArray(), facts.ToArray(), build) { Checks = checks };
        }
        Enter("identity");
        if(!remote && !string.IsNullOrWhiteSpace(p.Workspace))
        {
            try { WorkspaceOwnership.RequireLocal(p.Workspace); }
            catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException)
            { errors.Add(e.Message);return Result(); }
        }
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 80) errors.Add("Profile name is required (maximum 80 characters).");
        if (p.RemoteSolo is {} server)
        {
            try { await using var connection = server.Connect(); }
            catch(Exception e) when(e is ArgumentException or InvalidDataException) { errors.Add(e.Message); }
        }
        else if (string.IsNullOrWhiteSpace(p.Account) || p.Account.Length > 128 || p.Account.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) errors.Add("An exact local account identifier is required.");
        if (errors.Count > 0) return Result();
        Enter(LaunchCheckItem.PilotSave);
#if DEV_BUILD
        if (skipPilotSave())
        {
            // Developer override (developer builds only, off by default; the sidecar's own environment, never a profile or API value):
            // reported as skipped, never as passed.
            checks[current] = checks[current] with { Status = LaunchCheckState.Skipped,
                Detail = UiText.Tr("Пропущено: включён режим разработчика ({0}=1)", "Skipped: developer override is on ({0}=1)", PilotSaves.DeveloperOverrideVariable) };
            progress?.Report(checks[current]); current = -1;
            facts.Add("Pilot save gate skipped by the developer override.");
        }
        else
#endif
        {
            var save = await PilotSaves.ScanAsync(p, defaultJournals, cancellation);
            if (!save.Found) errors.Add(save.Describe());
            else facts.Add(save.Describe());
        }
        if (errors.Count > 0) return Result();
        if (!remote)
        {
            Enter("policy");
            if (p.EngineerAccess is not ("open" or "simplified" or "missions" or "progression" or "faithful" or "easy")) errors.Add("Unknown engineer access mode.");
            if (p.EngineerRank is < 1 or > 5 || p.EngineerInviteQuantity is < 1 or > 100) errors.Add("Engineer rank must be 1–5 and invite quantity 1–100.");
            if (p.TechBrokerPriceCredits is < 1 or > LaunchProfile.MaximumTechBrokerPriceCredits) errors.Add("The technology broker test price must be 1–1,000,000,000 credits.");
            if (p.EngineerPricing is not ("coins" or "credits")) errors.Add("Unknown engineer pricing mode.");
            if (p.MercCoinsPerPirateMission is < 0 or > LaunchProfile.MaximumMercCoinsPerMission) errors.Add("Merc coins per pirate mission must be 0–1000.");
            if (errors.Count > 0) return Result();
        }
        Enter("paths");
        try
        {
            if(remote && (string.IsNullOrWhiteSpace(p.BuildDirectory) || Path.IsPathFullyQualified(p.BuildDirectory) && !p.BuildDirectory.StartsWith("\\\\", StringComparison.Ordinal)) && !LaunchBuild.HoldsClient(p.BuildDirectory))
                throw new FileNotFoundException(LaunchBuild.NoClientText + " (" + p.BuildDirectory + ")");
            CheckPath(p.BuildDirectory,true);
            build=LaunchBuild.Read(p.BuildDirectory);
            if(!remote && build.Mode=="remote-solo")
                throw new InvalidDataException(UiText.Tr("Эта сборка работает только с сервером. Выберите профиль с сервером.", "This build works only with a server. Choose a profile with a server."));
        }
        catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException or JsonException or UnauthorizedAccessException)
        { errors.Add(e.Message);return Result(); }
        foreach (var (name, path, directory) in new[]
        {
            ("Build",p.BuildDirectory,true),("Workspace",p.Workspace,true),("Game",p.GameExecutable,false),
            ("Economy pack",p.EconomyPack,true),("Reference prices",p.ReferencePrices,false),("Recipes",p.EngineeringRecipes,false),
            ("Pinned systems",p.PinnedStarsystems,true)
        }.Concat(string.IsNullOrEmpty(p.PowerplayPack)?[]:new[]{("Powerplay pack",p.PowerplayPack,true)})
         .Concat(string.IsNullOrEmpty(p.ModuleCatalogue)?[]:new[]{("Module catalogue",p.ModuleCatalogue,false)})
         .Concat(string.IsNullOrEmpty(p.PostGenerationOverrides)?[]:new[]{("Post-generation overrides",p.PostGenerationOverrides,true)})
         .Concat(string.IsNullOrEmpty(p.SystemPoiOverlay)?[]:new[]{("System POI overlay",p.SystemPoiOverlay,false)})
         .Concat(string.IsNullOrEmpty(p.ScenarioTemplates)?[]:new[]{("Scenario templates",p.ScenarioTemplates,false)})
         .Concat(string.IsNullOrEmpty(p.ConflictOverrides)?[]:new[]{("Conflict overrides",p.ConflictOverrides,false)})
         .Where(field => !remote || field.Item1 is "Build" or "Game"))
        {
            try { CheckPath(path, directory); }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            { errors.Add(name == "Game" ? WrongGameCopyText(build?.GameSha256) + " (" + name + ": " + e.Message + ")" : name + ": " + e.Message); }
        }
        if (errors.Count > 0) return Result();
        if (!remote)
        {
            Enter("staging");
            var workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Workspace)) + Path.DirectorySeparatorChar;
            foreach (var path in new[] { p.EconomyPack, p.ReferencePrices, p.EngineeringRecipes, p.PinnedStarsystems, p.PowerplayPack, p.ModuleCatalogue, p.PostGenerationOverrides, p.SystemPoiOverlay, p.ScenarioTemplates, p.ConflictOverrides }.Where(value => value.Length > 0))
                if (!Path.GetFullPath(path).StartsWith(workspaceRoot, StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFullPath(path).Equals(Path.TrimEndingDirectorySeparator(workspaceRoot), StringComparison.OrdinalIgnoreCase))
                    errors.Add("Data must be staged inside the selected workspace for AppContainer access: " + path);
            if (errors.Count > 0) return Result();
        }
        try
        {
            Enter("game");
            build ??= LaunchBuild.Read(p.BuildDirectory);
            var expectedGameHash = build.RequiredGameHash(gameHash);
            try { await LaunchBuild.VerifyHashAsync(p.GameExecutable, expectedGameHash, cancellation); }
            catch (InvalidDataException e) { throw new InvalidDataException(WrongGameCopyText(expectedGameHash) + " (" + e.Message + ")", e); }
            Enter("artifacts");
            var artifacts = remote ? new[] { build.Bootstrapper, build.Runtime } : new[] { build.Bootstrapper, build.Runtime, build.HotModule! };
            if(build.Launcher is {} launcher)artifacts=[..artifacts,launcher];
            foreach (var artifact in artifacts.Concat(build.ManagedFiles!))
            {
                var path = LaunchBuild.Resolve(p.BuildDirectory, artifact.File);
                CheckPath(path, false);
                await LaunchBuild.VerifyHashAsync(path, artifact.Sha256, cancellation);
            }
            facts.Add("Game and required client artifacts match their SHA-256 pins.");
            if (remote) return Result();
            Enter("account");
            using (var state = ReadJson(Path.Combine(p.Workspace, "state.json"), 64 * 1024 * 1024))
            {
                if (!state.RootElement.GetProperty("accounts").TryGetProperty(p.Account, out var account)) throw new InvalidDataException("The selected account is absent from the workspace.");
                if (account.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True
                    || !account.TryGetProperty("nativeSave", out var saved) || saved.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Select an enabled account with a native save; no import or restoration is performed by the launcher.");
            }
            Enter("hot");
            using (var active = ReadJson(Path.Combine(p.Workspace, "native-business", "active.json"), 64 * 1024))
            {
                var root = active.RootElement;
                if (root.GetProperty("gameSha256").GetString() != expectedGameHash || root.GetProperty("sha256").GetString() != build.HotModule!.Sha256)
                    throw new InvalidDataException("Workspace hot module differs from the selected build; stage it explicitly first.");
                var hot = LaunchBuild.Resolve(Path.Combine(p.Workspace, "native-business"), root.GetProperty("file").GetString()!);
                CheckPath(hot, false); await LaunchBuild.VerifyHashAsync(hot, build.HotModule.Sha256, cancellation);
            }
            facts.Add("Account and workspace hot module match the selected build.");
            Enter("data");
            using (var manifest = ReadJson(Path.Combine(p.EconomyPack, "manifest.json"), 4 * 1024 * 1024)) { }
            using (var reference = ReadJson(p.ReferencePrices, 32 * 1024 * 1024)) { }
            using (var recipes = ReadJson(p.EngineeringRecipes, 32 * 1024 * 1024)) { }
            if (p.ModuleCatalogue.Length > 0)
                using (var modules = ReadJson(p.ModuleCatalogue, 32 * 1024 * 1024))
                    if (!modules.RootElement.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != "edo-module-catalogue/1")
                        throw new InvalidDataException("Unsupported module catalogue: " + Path.GetFileName(p.ModuleCatalogue));
            if (p.PostGenerationOverrides.Length > 0)
                using (var overrides = ReadJson(Path.Combine(p.PostGenerationOverrides, "manifest.json"), 16 * 1024 * 1024))
                    if (!overrides.RootElement.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != "edo-postgen-overrides/1")
                        throw new InvalidDataException("Unsupported post-generation override pack: " + Path.GetFileName(Path.TrimEndingDirectorySeparator(p.PostGenerationOverrides)));
            Enter("pins");
            using (var pins = ReadJson(Path.Combine(p.PinnedStarsystems, "pinned-starsystems.json"), 64 * 1024))
            {
                var root = pins.RootElement;
                if (root.GetProperty("format").GetString() != "edo-pinned-starsystems/1") throw new InvalidDataException("Unsupported pinned-system manifest.");
                var systems = root.GetProperty("systems");
                if (systems.ValueKind != JsonValueKind.Array || systems.GetArrayLength() is < 1 or > 64) throw new InvalidDataException("At least one pinned system is required for this launcher profile.");
                foreach (var pin in systems.EnumerateArray())
                {
                    var path = LaunchBuild.Resolve(p.PinnedStarsystems, pin.GetProperty("file").GetString()!);
                    CheckPath(path, false); await LaunchBuild.VerifyHashAsync(path, pin.GetProperty("sha256").GetString()!, cancellation);
                }
            }
            facts.Add("Data inputs are readable; pinned-system document hashes match. Backend validation remains authoritative.");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        { errors.Add(e.Message); }
        return Result();
    }

    private static JsonDocument ReadJson(string path, long limit)
    {
        CheckPath(path, false);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 || stream.Length > limit) throw new InvalidDataException("Invalid JSON input size: " + Path.GetFileName(path));
        return JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 128 });
    }

    private static void CheckPath(string path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) throw new ArgumentException("Use an absolute local path.");
        if (directory ? !Directory.Exists(path) : !File.Exists(path)) throw new FileNotFoundException("Path does not exist: " + path);
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse paths are not supported: " + current);
    }
}
