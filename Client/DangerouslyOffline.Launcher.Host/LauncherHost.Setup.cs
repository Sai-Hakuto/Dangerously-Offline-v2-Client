using System.Text.Json;
using DangerouslyOffline.Client;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>Writes the «EDO» desktop shortcut of the setup checklist. Only Program.cs wires the real one (<see cref="WindowsShortcutWriter"/>).</summary>
public interface IShortcutWriter
{
    /// <summary>Creates or replaces the shortcut <paramref name="name"/>.lnk on the desktop; returns its path.</summary>
    string Create(string name, string target, string arguments, string workingDirectory, string description);
}

/// <summary>A setup request refused in the current state (409 with <see cref="Code"/>): a step before it is not done, or the feature is
/// not in this version.</summary>
public sealed class SetupRefusedException(string code, string message, ConnectionChange? change = null) : InvalidOperationException(message)
{
    public string Code { get; } = code;
    /// <summary>For <c>knownChange</c>: the old and new address and fingerprint (spec 3.1), sent in the 409 body.</summary>
    public ConnectionChange? Change { get; } = change;
}

/// <summary>What the firewall holds for the network guard: the number of enabled rules in the «EDO netguard» group (EDO Setup's own criterion),
/// the programs an enabled outbound block rule of that group names, and whether the Windows Firewall applies rules at all now.</summary>
public sealed record NetguardRules(int Count, IReadOnlyCollection<string> Blocked, bool FirewallOn = true);

/// <summary>The read-only firewall look of the final check, or null when the rules could not be read. Only Program.cs wires the real one (<see cref="WindowsNetguardProbe"/>); tests pass a fake.</summary>
public interface INetguardProbe
{
    Task<NetguardRules?> ReadRulesAsync(CancellationToken cancellation);
}

/// <summary>One checklist row. <see cref="Status"/>: ok, bad, wait (not done yet), locked (an earlier step is not done), later (a later
/// version), info (done or set outside the launcher, e.g. by EDO Setup, and not re-checked by it; neither green nor red).</summary>
public sealed record SetupStepView(int Number, string Id, string Title, string Status, string Value, string Detail);
public sealed record SetupGameView(string? Folder, string? Executable, bool Ok, string Message)
{
    internal string BuildLabel { get; init; } = "";
}
/// <summary><see cref="Commander"/> is for the player's own screen only; it is never logged or written to the setup file.</summary>
public sealed record SetupSaveView(string Folder, bool DefaultFolder, bool Found, int JournalCount, DateTimeOffset? Newest, string? Commander, string Message,
    bool LocalTestPilot = false);
/// <summary><see cref="Profile"/>: the administrator's profile of step 3 (mode c). <see cref="KnownProfile"/>: a saved profile the player can
/// already play on this server with (that one, else the first saved profile with this host, port and pin, e.g. one carried over by an
/// EDO Setup upgrade), or null.</summary>
public sealed record SetupServerView(string Mode, string Host, int Port, string Address, string Pin, string? Name, string ConnectionString,
    string? Registration, ConnectionChange? Change, bool ChangeConfirmed, string? AdminEmail, string? Profile, string? KnownProfile);
public sealed record SetupCheckView(string Id, string Title, string Status, string Detail);
/// <summary>The setup checklist (GET /api/setup). <see cref="AutoOpen"/>: the window opens it by itself (first start or setup in progress).
/// <see cref="RegisterNext"/>: «Done» opens the registration on the chosen server; only with a server chosen and no server
/// profile saved yet, never when the player already has one (an EDO Setup upgrade carries them over).</summary>
public sealed record SetupView(int Step, bool Completed, bool AutoOpen, IReadOnlyList<SetupStepView> Steps, SetupGameView Game, SetupSaveView? Save,
    SetupServerView? Server, IReadOnlyList<SetupCheckView> Checks, bool Verified, bool ShortcutAvailable, string? ShortcutPath, string? Note,
    bool RegisterNext);
/// <summary>POST /api/connect/parse: what a pasted string fills in, and a known server whose pin or address it would change.</summary>
public sealed record ConnectParseView(string Host, int Port, string Address, string Pin, string? Name, ConnectionChange? Change);
/// <summary>The administrator check of mode (c), for the Tauri shell (it saves the password only when <see cref="Ok"/> and asked).</summary>
public sealed record SetupAdminReply(bool Ok, string? Code, string? Error, int? RetryAfter, string? ServerKey, ProfileView? Profile, SetupView? Setup);

/// <summary>
/// The setup checklist (RELEASE-ONBOARDING-SPEC.md 2.1, 4.6; phase P1): step 1 the game folder and client build (fail fast), step 2 the pilot
/// save (P0's S1), step 3 mode (c) an existing server, steps 4-5 done by EDO Setup (else placeholders), step 6 the final check and the desktop shortcut. The progress
/// lives in <c>&lt;profiles folder&gt;\setup\wizard.json</c> (inputs only, no secrets); statuses are recomputed from it.
/// </summary>
public sealed partial class LauncherHost
{
    public const string ShortcutName = "EDO";
    public const string LauncherExecutable = "edo-launcher.exe";
    public const int MaximumAdminPassword = 1024;
    private readonly SemaphoreSlim setupGate = new(1, 1);
    private SetupStore? setupStore;
    private SetupStateFile? setupState;
    private string? setupNote;
    private string? seedWarning; // EDO Setup seed values that differ from the player's choices (Open); joined into setupNote
    private (string Path, long Length, DateTime Written, string Hash)? gameHashCache;
    private string? serverRegistration; // the onboarding mode seen by the last server check of this run (display only)
    private List<SetupCheckView>? lastChecks;
    // When the final check passed in THIS process. Never persisted: after a restart the check must run again.
    private DateTimeOffset? verifiedAt;
    // The «EDO netguard» rules read by the last final check of this run (null = not read or unreadable). Display only.
    private (bool Read, NetguardRules? Rules)? netguardRules;
    // Bumped (under setupGate) whenever the game folder or the server changes or the checklist reopens: a firewall read that started
    // before a bump is dropped, so a count read for the old choice never comes back after the reset.
    private int netguardEpoch;
    public static readonly TimeSpan NetguardProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions CloneOptions = new(JsonSerializerDefaults.Web);

    private SetupStore Store => setupStore ??= new SetupStore(repository.Directory);

    private SetupStateFile LoadSetup()
    {
        if (setupState is not null) return setupState;
        setupState = Store.Load(out setupNote);
        if (setupNote is not null) Append(setupNote, "err");
        if (seedWarning is not null) setupNote = setupNote is null ? seedWarning : setupNote + " " + seedWarning;
        return setupState;
    }

    /// <summary>Writes the draft and only then makes it the current state: a failed write leaves the previous state in memory and on disk.</summary>
    private void SaveSetup(SetupStateFile state)
    {
        try { Store.Save(state); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            throw new SetupRefusedException("saveFailed", UiText.Tr("Прогресс настройки не сохранён: {0}. Проверьте, что папка лаунчера {1} доступна для записи и диск не заполнен.",
                "Setup progress was not saved: {0}. Check that the launcher folder {1} is writable and the disk is not full.", error.Message, PilotSaves.Display(repository.Directory)));
        }
        setupState = state;
    }

    private static SetupStateFile Clone(SetupStateFile state)
        => JsonSerializer.Deserialize<SetupStateFile>(JsonSerializer.SerializeToUtf8Bytes(state, CloneOptions), CloneOptions)!;

    /// <summary>Runs one setup operation on a copy of the state; the copy becomes current only through <see cref="SaveSetup"/>.</summary>
    private async Task<T> Setup<T>(Func<SetupStateFile, Task<T>> work, CancellationToken cancellation)
    {
        await setupGate.WaitAsync(cancellation);
        try { return await work(Clone(LoadSetup())); }
        finally { setupGate.Release(); }
    }

    /// <summary>A server the player already knows (a saved profile, or the server chosen earlier in this checklist) whose pin or address
    /// differs from <paramref name="info"/>.</summary>
    private ConnectionChange? KnownChangeOf(ConnectionInfo info, SetupStateFile? state)
    {
        IEnumerable<LaunchProfile> known = repository.Profiles;
        if (state?.Server is { } chosen)
            known = known.Append(new LaunchProfile { Name = UiText.Tr("сервер, выбранный в настройке", "the server chosen in setup"),
                RemoteSolo = new RemoteSoloProfile(new ConnectionInfo(chosen.Host, chosen.Port, chosen.Pin, null).Address, chosen.Pin, "") });
        return ConnectionString.KnownChange(info, known);
    }

    /// <summary>The build folder a new profile gets when no template has one: the package's client folder, else the package folder
    /// itself (the WPF window's layout), whichever holds launch-build.json; else empty.</summary>
    private string DefaultBuildDirectory()
    {
        foreach (var directory in new[] { package.ClientDirectory, options.PackageDirectory })
            if (!string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, LaunchBuild.FileName))) return directory;
        return "";
    }

    /// <summary>The build folder of a new profile: this launcher's own client, else (a development launcher without one) the folder of
    /// <paramref name="preferred"/> or of the first profile that has one. The old type without a server ran another kind of build: never its folder.</summary>
    private string NewBuildDirectory(LaunchProfile? preferred)
    {
        if (DefaultBuildDirectory() is { Length: > 0 } own) return own;
        return new[] { preferred }.Concat(repository.Profiles)
            .FirstOrDefault(p => p?.RemoteSolo is not null && !string.IsNullOrWhiteSpace(p.BuildDirectory))?.BuildDirectory ?? "";
    }

    /// <summary>What the dialog «New profile» fills in by itself: the build folder (<see cref="NewBuildDirectory"/>) and the game file of the
    /// selected or first server profile, else the setup checklist's verified one, else any profile's; "" = the player has to choose.</summary>
    public async Task<(string BuildDirectory, string GameExecutable)> ProfileDefaultsAsync(CancellationToken cancellation)
    {
        var known = repository.Profiles;
        var chosen = known.FirstOrDefault(p => p.RemoteSolo is not null && repository.State.Selected is { } selected && ProfileMerge.SameName(p.Name, selected));
        static string? GameOf(LaunchProfile? profile) => string.IsNullOrWhiteSpace(profile?.GameExecutable) ? null : profile.GameExecutable;
        var game = GameOf(chosen) ?? known.Where(p => p.RemoteSolo is not null).Select(GameOf).FirstOrDefault(file => file is not null)
            ?? (await SetupDefaultsAsync(cancellation)).GameExecutable ?? known.Select(GameOf).FirstOrDefault(file => file is not null);
        return (NewBuildDirectory(chosen), game ?? "");
    }

    /// <summary>The template of a new profile: the build folder of <see cref="NewBuildDirectory"/>, and the template's game file, else the setup
    /// checklist's verified one (step 1).</summary>
    private LaunchProfile TemplateFor(LaunchProfile? template, string? gameExecutable)
    {
        var baseline = template ?? new LaunchProfile { GameLanguage = "en" };
        return baseline with
        {
            BuildDirectory = NewBuildDirectory(baseline),
            // The old type's game file was typed by hand and never checked: the checklist's verified one goes first.
            GameExecutable = string.IsNullOrWhiteSpace(baseline.GameExecutable) || baseline.RemoteSolo is null && !string.IsNullOrWhiteSpace(gameExecutable)
                ? gameExecutable ?? "" : baseline.GameExecutable
        };
    }

    /// <summary>Step 1's game file when it is the supported build (for a new profile's template), else null.</summary>
    internal async Task<string?> SetupGameExecutableAsync(CancellationToken cancellation) => (await SetupDefaultsAsync(cancellation)).GameExecutable;

    /// <summary>What a new profile takes from the setup checklist, read under one gate: step 1's verified game file (else null) and the
    /// pilot save folder of step 2 (also filled from EDO Setup's <c>pilotSaveFolder</c>; null = the Windows Saved Games folder).</summary>
    internal async Task<(string? GameExecutable, string? SaveFolder)> SetupDefaultsAsync(CancellationToken cancellation)
    {
        await setupGate.WaitAsync(cancellation);
        try
        {
            var state = LoadSetup();
            var game = await GameOf(state, false, cancellation);
            return (game.Ok ? game.Executable : null, state.SaveFolder);
        }
        finally { setupGate.Release(); }
    }

    /// <summary>
    /// The pilot save folder of the setup checklist (step 2, or EDO Setup's <c>pilotSaveFolder</c> through the seed) becomes the «Pilot save»
    /// folder (<see cref="LaunchProfile.PilotSaveFolder"/>) of the profiles that have none: the save gate and the launch read only the
    /// profile's own folder, so without this a folder chosen in EDO Setup never reached the game start. A folder the player set for a
    /// profile is never replaced (checked and written in one step under the repository lock). Only a folder that holds a pilot save (the
    /// check of step 2) is shared: a folder without one leaves the profiles on the default folder, with a log note. <paramref name="onlyName"/>
    /// limits it to one (new) profile; <paramref name="found"/>: the caller already scanned the folder. Returns the names filled; a failed
    /// write or a profile deleted meanwhile is logged and never stops the caller (the player can still choose the folder in the «Pilot save» card).
    /// </summary>
    private IReadOnlyList<string> ShareSaveFolder(string? folder, string? onlyName = null, bool? found = null)
    {
        if (string.IsNullOrWhiteSpace(folder)) return [];
        var filled = new List<string>();
        try
        {
            var candidates = repository.Profiles.Where(p => (onlyName is null || ProfileMerge.SameName(p.Name, onlyName)) && string.IsNullOrWhiteSpace(p.PilotSaveFolder)).ToArray();
            if (candidates.Length == 0) return [];
            if (!(found ?? HoldsPilotSave(folder)))
            {
                Append(UiText.Tr("Папка журналов {0} из настройки не дана профилям: в ней нет сохранения пилота. Профили читают папку по умолчанию; папку можно выбрать в карточке «Сохранение пилота».",
                    "The journals folder {0} from setup was not given to the profiles: it holds no pilot save. The profiles read the default folder; choose a folder in the «Pilot save» card.",
                    PilotSaves.Display(folder)), "info");
                return [];
            }
            foreach (var profile in candidates)
                if (repository.FillPilotSaveFolder(profile.Name, folder)) filled.Add(profile.Name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException or ArgumentException)
        {
            Append(UiText.Tr("Папка журналов (сохранение пилота) из настройки не записана в профили: {0}", "The journals folder (pilot save) from setup was not written to the profiles: {0}", error.Message), "err");
        }
        if (filled.Count > 0)
            Append(UiText.Tr("Папка журналов (сохранение пилота) {0} из настройки указана для: {1}", "Journals folder (pilot save) {0} from setup set for: {1}", PilotSaves.Display(folder),
                string.Join(", ", filled.Select(n => UiText.Tr("«{0}»", "“{0}”", n)))), "info");
        return filled;
    }

    /// <summary>Step 2's check for a chosen folder: it holds a journal with a commander login. Synchronous for the sync callers (Open,
    /// Create): the scan never captures a context (ConfigureAwait(false)) and is cached by the newest journal.</summary>
    private static bool HoldsPilotSave(string folder) => PilotSaves.ScanAsync(folder, false).GetAwaiter().GetResult().Found;

    /// <summary>The seed's question (<see cref="SetupSeed.Consume"/>): does this journals folder hold a pilot save; null = the default folder.</summary>
    private bool HasPilotSave(string? folder) => folder is null
        ? PilotSaves.ScanAsync((options.DefaultJournalsFolder ?? PilotSaves.DefaultFolder)(), true).GetAwaiter().GetResult().Found
        : HoldsPilotSave(folder);

    // ---------------------------------------------------------------- reads

    public Task<SetupView> SetupViewAsync(CancellationToken cancellation) => Setup(state => ViewOf(state, cancellation), cancellation);

    private async Task<SetupView> ViewOf(SetupStateFile state, CancellationToken cancellation)
    {
        var game = await GameOf(state, false, cancellation);
        SetupSaveView? save = game.Ok ? await SaveOf(state, cancellation) : null;
        var server = ServerOf(state);
        var ready = game.Ok && save?.Found == true && server is not null;
        var verified = verifiedAt is not null && ready;
        var install = InstallOf(state, game);
        var steps = new List<SetupStepView>
        {
            new(1, "game", UiText.Tr("Игра", "Game"), game.Ok ? "ok" : state.GameFolder is null ? "wait" : "bad", game.Ok ? game.BuildLabel : state.GameFolder is null ? "—" : "✗", game.Message),
            new(2, "save", UiText.Tr("Сохранение", "Save"), save is null ? "locked" : save.Found ? "ok" : "bad",
                save is null ? "—" : save.Found ? save.JournalCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : "✗", save?.Message ?? StepFirst(1)),
            new(3, "server", UiText.Tr("Сервер", "Server"), save?.Found != true ? "locked" : server is null ? "wait" : "ok", server?.Host ?? "—",
                save?.Found != true ? StepFirst(2) : server is null ? UiText.Tr("Выберите сервер.", "Choose a server.") : server.Address),
            DownloadStep(install),
            CopyStep(install),
            new(6, "verify", UiText.Tr("Проверка и ярлык", "Check & shortcut"), ready ? verified ? "ok" : "wait" : "locked", verified ? "OK" : "—",
                !game.Ok ? StepFirst(1) : save?.Found != true ? StepFirst(2) : server is null ? StepFirst(3)
                : verified ? UiText.Tr("Проверка пройдена.", "The check passed.") : UiText.Tr("Запустите проверку.", "Run the check."))
        };
        // Never resume past a step that is not green any more (a moved game folder, emptied journals): fail fast on resume too.
        var current = Math.Min(state.Step, !game.Ok ? 1 : save?.Found != true ? 2 : server is null ? 3 : 6);
        var autoOpen = !state.Completed && !state.Dismissed && (repository.Profiles.Count == 0 || Store.Exists);
        return new(current, state.Completed, autoOpen, steps, game, save, server, lastChecks?.ToArray() ?? PendingChecks(install), verified,
            options.Shortcuts is not null && File.Exists(LauncherPath()), state.ShortcutPath is { } made && File.Exists(made) ? made : null, setupNote,
            server is not null && server.KnownProfile is null && repository.Profiles.All(p => p.RemoteSolo is null));   // a profile of the old type is no pilot
    }

    private static string StepFirst(int step) => UiText.Tr("Сначала завершите шаг {0}.", "Finish step {0} first.", step);

    private static string Later() => UiText.Tr("в следующей версии", "in the next version");

    private SetupCheckView[] PendingChecks(SetupInstall install) =>
    [
        new("game", UiText.Tr("G2 · версия игры", "G2 · game build"), "wait", UiText.Tr("Не проверено", "Not checked")),
        new("save", UiText.Tr("S1 · сохранение пилота", "S1 · pilot save"), "wait", UiText.Tr("Не проверено", "Not checked")),
        new("server", UiText.Tr("Сервер", "Server"), "wait", UiText.Tr("Не проверено", "Not checked")),
        .. LaterChecks(install)
    ];

    // ---------------------------------------------------------------- what EDO Setup did (steps 4-5, the later checks)

    /// <summary>The game copy record EDO Setup keeps in <c>&lt;EDO root&gt;\Setup</c> (tools/edo-setup/edo_setup/game_copy.py MANIFEST, format
    /// <c>edo-setup-game-copy/N</c>; <c>parts</c> lists the half-written files of a copy in progress).</summary>
    public const string GameCopyRecord = "game-copy.json";
    public const string GameCopyFormatPrefix = "edo-setup-game-copy/";

    /// <summary>What EDO Setup did on this PC, from its own folders and records, never from the seed alone. <see cref="Root"/>: the EDO root
    /// from the seed (null = a launcher-only setup: steps 4-5 stay «later»). <see cref="Launcher"/>: this launcher package runs from
    /// <c>&lt;root&gt;\Launcher</c>. <see cref="Copy"/>: complete (a finished copy record and step 1's verified game inside <c>&lt;root&gt;\Game</c>),
    /// interrupted (the record still lists half-written files), or none.</summary>
    internal sealed record SetupInstall(string? Root, bool Launcher, string Copy)
    {
        /// <summary>Step 1's verified game file: the program the network guard must block. Null while step 1 is not green.</summary>
        public string? Game { get; init; }
        public bool FromSetup => Root is not null && Launcher;
    }

    private SetupInstall InstallOf(SetupStateFile state, SetupGameView game)
    {
        if (state.EdoRoot is not { } root) return new(null, false, "none");
        var launcher = Inside(options.PackageDirectory, Path.Combine(root, "Launcher"));
        var record = CopyRecordOf(Path.Combine(root, "Setup", GameCopyRecord));
        var copy = record switch
        {
            false => "interrupted",
            true when game.Ok && state.GameFolder is { } folder && Inside(folder, Path.Combine(root, "Game")) => "complete",
            _ => "none"
        };
        return new(root, launcher, copy) { Game = game.Ok ? game.Executable : null };
    }

    /// <summary>True: a finished copy record; false: a record of a copy that did not finish (half-written files listed); null: no record, or
    /// one that cannot be read or is not EDO Setup's.</summary>
    private static bool? CopyRecordOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > 4 * 1024 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String
                || format.GetString() is not { } text || !text.StartsWith(GameCopyFormatPrefix, StringComparison.Ordinal)) return null;
            if (!root.TryGetProperty("parts", out var parts)) return true;
            return parts.ValueKind == JsonValueKind.Array ? parts.GetArrayLength() == 0 : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The folder is <c>&lt;EDO root&gt;\Game</c> and EDO Setup's own record says it made that copy: never the player's game install.</summary>
    private static bool IsSetupCopy(string gameFolder)
        => Path.GetFileName(gameFolder).Equals("Game", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(gameFolder) is { } root
            && CopyRecordOf(Path.Combine(root, "Setup", GameCopyRecord)) is not null;

    /// <summary>The path is <paramref name="folder"/> or inside it (full paths, case-insensitive: Windows).</summary>
    private static bool Inside(string path, string folder)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            return full.Equals(parent, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static SetupStepView DownloadStep(SetupInstall install) => install.FromSetup
        ? new(4, "download", UiText.Tr("Загрузка", "Download"), "ok", "EDO Setup",
            UiText.Tr("Сделано в EDO Setup: лаунчер и файлы клиента установлены в {0}.", "Done by EDO Setup: the launcher and the client files were installed to {0}.",
                Path.Combine(install.Root!, "Launcher")))
        : new(4, "download", UiText.Tr("Загрузка", "Download"), "later", "—", Later());

    private static SetupStepView CopyStep(SetupInstall install) => install.Copy switch
    {
        "complete" => new(5, "copy", UiText.Tr("Копирование игры", "Game copy"), "ok", "EDO Setup",
            UiText.Tr("Сделано в EDO Setup: игра скопирована в {0}; лаунчер проверил файл игры (шаг 1).", "Done by EDO Setup: the game was copied to {0}; the launcher checked the game file (step 1).",
                Path.Combine(install.Root!, "Game"))),
        "interrupted" => new(5, "copy", UiText.Tr("Копирование игры", "Game copy"), "bad", "✗",
            UiText.Tr("Копирование игры в EDO Setup не завершено. Запустите EDO Setup ещё раз: он продолжит с места остановки.",
                "The game copy in EDO Setup did not finish. Run EDO Setup again: it resumes where it stopped.")),
        _ => new(5, "copy", UiText.Tr("Копирование игры", "Game copy"), "later", "—", Later())
    };

    /// <summary>The checks of spec 2.1 step 6 beyond G2, S1 and the server. Without EDO Setup they need the game copy (P3) and the network
    /// guard (P2): shown as «later», never green. After EDO Setup they say what Setup did ("info": not re-checked by the launcher); the
    /// network guard shows the last final check's reading: green only when an active outbound block rule names step 1's game file.</summary>
    private SetupCheckView[] LaterChecks(SetupInstall install)
    {
        var baseline = install.Copy == "complete"
            ? new SetupCheckView("baseline", UiText.Tr("Полная сверка копии игры", "Full check of the game copy"), "info",
                // game-copy.json proves only that EDO Setup's copy finished (no half-written files listed), not a file-by-file comparison.
                UiText.Tr("По записи EDO Setup (game-copy.json) копирование завершено и недописанных файлов нет. Лаунчер копию по файлам не сверяет и повторно проверяет только файл игры (G2).",
                    "EDO Setup's record (game-copy.json) says the copy finished with no half-written files. The launcher does not compare the copy file by file; it re-checks only the game file (G2)."))
            : new SetupCheckView("baseline", UiText.Tr("Полная сверка копии игры", "Full check of the game copy"), "later",
                UiText.Tr("в следующей версии (после копирования игры)", "in the next version (after the game copy)"));
        var client = install.FromSetup
            ? new SetupCheckView("client", UiText.Tr("Файлы клиента", "Client files"), "info",
                UiText.Tr("Установлены EDO Setup; лаунчер их повторно не сверяет.", "Installed by EDO Setup; the launcher does not re-check them."))
            : new SetupCheckView("client", UiText.Tr("Файлы клиента", "Client files"), "later", Later());
        return [baseline, client, NetguardCheck(install)];
    }

    private SetupCheckView NetguardCheck(SetupInstall install)
    {
        var title = UiText.Tr("N1 · сетевой барьер", "N1 · network guard");
        if (!install.FromSetup)
            return new("netguard", title, "later", UiText.Tr("в следующей версии: правила брандмауэра пока не проверяются", "in the next version: firewall rules are not checked yet"));
        return netguardRules switch
        {
            null => new("netguard", title, options.Netguard is null ? "info" : "wait", options.Netguard is null
                ? UiText.Tr("Ставится в EDO Setup; эта сборка лаунчера правила брандмауэра не читает.", "Set up by EDO Setup; this launcher build does not read the firewall rules.")
                : UiText.Tr("Не проверено", "Not checked")),
            { Rules: null } => new("netguard", title, "info",
                UiText.Tr("Ставится в EDO Setup; лаунчер не смог прочитать правила брандмауэра.", "Set up by EDO Setup; the launcher could not read the firewall rules.")),
            { Rules.Count: 0 } => new("netguard", title, "info",
                UiText.Tr("Правил группы «EDO netguard» нет: защита не ставилась (в EDO Setup её можно пропустить) или удалена. Чтобы поставить, запустите EDO Setup ещё раз.",
                    "There are no «EDO netguard» rules: the protection was skipped in EDO Setup (it is optional) or removed. To set it up, run EDO Setup again.")),
            { Rules.FirewallOn: false } => new("netguard", title, "info",
                UiText.Tr("Правила «EDO netguard» есть, но брандмауэр Windows выключен для текущей сети, поэтому они не действуют. Включите его в «Безопасность Windows».",
                    "The «EDO netguard» rules exist, but Windows Firewall is off for the current network, so they do nothing. Turn it on in Windows Security.")),
            { Rules: { } rules } when install.Game is { } game && !rules.Blocked.Any(program => SameFile(program, game)) => new("netguard", title, "info",
                UiText.Tr("Правила «EDO netguard» есть, но не для этого файла игры: {0}. Чтобы закрыть ему доступ в сеть, запустите EDO Setup ещё раз.",
                    "The «EDO netguard» rules exist, but not for this game file: {0}. To block its network access, run EDO Setup again.", game)),
            { Rules: not null } when install.Game is null => new("netguard", title, "wait", UiText.Tr("Не проверено", "Not checked")),
            { Rules.Count: var count } => new("netguard", title, "ok",
                UiText.Tr("Игра закрыта правилами «EDO netguard» (правил в группе: {0}). Полная проверка — Verify-EdoFirewall.ps1.",
                    "The game is blocked by the «EDO netguard» rules (rules in the group: {0}). The full check is Verify-EdoFirewall.ps1.", count))
        };
    }

    /// <summary>The program path of a firewall rule names this file (Windows: any case, either slash, environment variables).</summary>
    private static bool SameFile(string program, string file)
    {
        try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(program)).Equals(Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Forgets the firewall count of the last final check (call under setupGate).</summary>
    private void ResetNetguard() { netguardRules = null; netguardEpoch++; }

    /// <summary>Reads the «EDO netguard» rules for the final check (read-only, bounded by <see cref="NetguardProbeTimeout"/>); any failure is
    /// «could not read» (null), never a pass. Called with no gate held.</summary>
    private static async Task<NetguardRules?> ReadNetguardAsync(INetguardProbe probe, CancellationToken cancellation)
    {
        NetguardRules? rules;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(NetguardProbeTimeout);
            rules = await probe.ReadRulesAsync(limit.Token).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { rules = null; }
        catch (Exception error) when (error is not OperationCanceledException) { rules = null; }
        return rules is { Count: >= 0 } ? rules : null;
    }

    private async Task<SetupGameView> GameOf(SetupStateFile state, bool force, CancellationToken cancellation)
    {
        if (state.GameFolder is not { } folder)
            return new(null, null, false, UiText.Tr("Укажите папку игры.", "Choose the game folder."));
        string? executable;
        try { executable = GameFolders.Find(GameFolders.NormalizeChosen(folder)); }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return new(folder, null, false, error.Message); }
        try
        {
            // Resolve the same package that a newly created profile gets. Existing profiles retain their own build paths.
            var directory = DefaultBuildDirectory();
            var expected = directory.Length == 0 ? options.GameHash : LaunchBuild.Read(directory).RequiredGameHash(options.GameHash);
            if (executable is null)
                return new(folder, null, false, UiText.Tr("В папке нет {0}. ", "The folder has no {0}. ", GameFolders.Executable) + LaunchVerifier.WrongGameCopyText(expected));
            // Cache the image hash only. A package upgrade may change the pin while the game file is unchanged.
            var info = new FileInfo(executable);
            string actual;
            if (!force && gameHashCache is { } cached && cached.Path.Equals(executable, StringComparison.OrdinalIgnoreCase) && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc)
                actual = cached.Hash;
            else
            {
                using var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                actual = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellation));
                gameHashCache = (executable, info.Length, info.LastWriteTimeUtc, actual);
            }
            var recognized = NativeClientBuild.TryFromHash(actual);
            var ok = actual.Equals(expected, StringComparison.OrdinalIgnoreCase) || (directory.Length == 0 && recognized is not null);
            var build = recognized ?? NativeClientBuild.FromHash(NativeClientBuild.CurrentHash);
            return new(folder, executable, ok, ok ? "Game " + build.Semver + " (" + build.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : LaunchVerifier.WrongGameCopyText(expected))
                { BuildLabel = build.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or InvalidDataException or JsonException)
        { return new(folder, executable, false, error.Message); }
    }

    private async Task<SetupSaveView> SaveOf(SetupStateFile state, CancellationToken cancellation)
    {
        var result = localTestPilotKey is { } key && key == state.Server?.LocalTestPilotKey && ProfileOf(key) is { } pilot
            ? await PilotSaves.ScanAsync(LaunchProfileFor(pilot.Name), options.DefaultJournalsFolder, cancellation)
            : state.SaveFolder is { } chosen
            ? await PilotSaves.ScanAsync(chosen, false, cancellation)
            : await PilotSaves.ScanAsync((options.DefaultJournalsFolder ?? PilotSaves.DefaultFolder)(), true, cancellation);
        return new(result.Folder, result.DefaultFolder, result.Found, result.JournalCount, result.Newest, result.Commander, result.Describe(), result.LocalTestPilot);
    }

    private SetupServerView? ServerOf(SetupStateFile state)
    {
        if (state.Server is not { } server) return null;
        var info = new ConnectionInfo(server.Host, server.Port, server.Pin, server.Name);
        var admin = ProfileOf(server.ProfileKey);
        return new(server.Mode, server.Host, server.Port, info.Address, server.Pin, server.Name, ConnectionString.Format(info), serverRegistration,
            ConnectionString.KnownChange(info, repository.Profiles), server.ChangeConfirmed, server.AdminEmail, admin?.Name,
            (admin ?? CarriedProfileOn(server))?.Name);
    }

    /// <summary>The selected profile when it is one of this server's, else the first of them (what «Done» selects without an administrator profile).</summary>
    private LaunchProfile? CarriedProfileOn(SetupServerState server)
    {
        var onServer = ProfilesOn(server).ToArray();
        return onServer.FirstOrDefault(p => repository.State.Selected is { } selected && ProfileMerge.SameName(p.Name, selected)) ?? onServer.FirstOrDefault();
    }

    private LaunchProfile? ProfileOf(string? key)
        => key is null ? null : repository.Profiles.FirstOrDefault(p => string.Equals(ServerKey.For(p), key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The saved profiles of exactly this server (same host, port and pin), in list order.</summary>
    private IEnumerable<LaunchProfile> ProfilesOn(SetupServerState server) => repository.Profiles.Where(p => p.RemoteSolo is { } remote
        && ConnectionString.TryFromProfile(remote) is { } known && string.Equals(known.Host, server.Host, StringComparison.OrdinalIgnoreCase)
        && known.Port == server.Port && string.Equals(known.Pin, server.Pin, StringComparison.OrdinalIgnoreCase));

    private string LauncherPath() => Path.Combine(options.PackageDirectory, LauncherExecutable);

    // ---------------------------------------------------------------- steps

    /// <summary>POST /api/connect/parse: a pasted connection string (or address + pin) → the fields, and a known-server change.</summary>
    public ConnectParseView ParseConnection(string? text, string? address, string? pin)
    {
        var info = text is not null ? ConnectionString.Parse(text) : ConnectionString.FromManual(address, pin);
        return new(info.Host, info.Port, info.Address, info.Pin, info.Name, KnownChangeOf(info, setupState));
    }

    /// <summary>Step 1: the game folder (or exe). Changing it resets the later checks.</summary>
    public Task<SetupView> SetupGameAsync(string? folder, CancellationToken cancellation) => Setup(async state =>
    {
        var chosen = GameFolders.NormalizeChosen(folder);
        if (!string.Equals(state.GameFolder, chosen, StringComparison.OrdinalIgnoreCase)) state.GameFolder = chosen;
        verifiedAt = null; lastChecks = null; ResetNetguard();
        state.Step = 1;
        var game = await GameOf(state, true, cancellation);
        if (game.Ok) state.Step = 2;
        SaveSetup(state);
        Append(UiText.Tr("Настройка, шаг 1: {0}", "Setup, step 1: {0}", game.Message), game.Ok ? "info" : "err");
        return await ViewOf(state, cancellation);
    }, cancellation);

    /// <summary>Step 2: the journals folder (null = the default). Refused until step 1 is green (fail fast).</summary>
    public Task<SetupView> SetupSaveAsync(string? folder, CancellationToken cancellation) => Setup(async state =>
    {
        await RequireGame(state, cancellation);
        var chosen = string.IsNullOrWhiteSpace(folder) ? null : PilotSaves.NormalizeChosenFolder(folder);
        if (!string.Equals(state.SaveFolder, chosen, StringComparison.OrdinalIgnoreCase)) state.SaveFolder = chosen;
        verifiedAt = null; lastChecks = null;
        var save = await SaveOf(state, cancellation);
        state.Step = save.Found ? 3 : 2;
        SaveSetup(state);
        // A folder chosen here and found to hold a pilot save also becomes the «Pilot save» folder of the profiles that have none (never
        // replaces the player's own). A folder without a save is not shared: a typo must not stick to the profiles.
        if (save.Found && !save.LocalTestPilot) ShareSaveFolder(state.SaveFolder, found: true);
        Append(UiText.Tr("Настройка, шаг 2: {0}", "Setup, step 2: {0}", save.Message), save.Found ? "info" : "err");
        return await ViewOf(state, cancellation);
    }, cancellation);

    /// <summary>Step 3, mode (c): an existing server from a connection string or address + pin. The server is checked over the pinned
    /// connection (onboarding) before anything is kept; a known server's changed pin or address needs <paramref name="confirmChange"/>.</summary>
    public Task<SetupView> SetupServerAsync(string mode, string? text, string? address, string? pin, bool confirmChange, CancellationToken cancellation) => Setup(async state =>
    {
        if (mode is "linux" or "windows")
            throw new SetupRefusedException("later", UiText.Tr("Установка своего сервера появится в следующей версии. Сейчас можно подключиться к существующему серверу.",
                "Installing your own server comes in the next version. For now, connect to an existing server."));
        if (mode != "existing") throw new ArgumentException(UiText.Tr("Неизвестный вариант сервера.", "Unknown server option."));
        await RequireSave(state, cancellation);
        var info = text is not null ? ConnectionString.Parse(text) : ConnectionString.FromManual(address, pin);
        var change = KnownChangeOf(info, state);
        if (change is not null && !confirmChange)
            throw new SetupRefusedException("knownChange", change.Kind == "pin"
                ? UiText.Tr("У сервера {0} теперь другой отпечаток сертификата. Подтвердите, только если сервер переустановлен.", "Server {0} now has another certificate fingerprint. Confirm only if the server was reinstalled.", info.Host)
                : UiText.Tr("Сервер с этим отпечатком теперь по другому адресу. Подтвердите, только если сервер переехал.", "The server with this fingerprint is now at another address. Confirm only if the server moved."), change);
        var registration = await (options.ServerOptions ?? RemoteRegistration.GetOptionsAsync)(info.Address, info.Pin, cancellation);
        var same = state.Server is { } old && old.Host == info.Host && old.Port == info.Port && old.Pin == info.Pin;
        state.Server = new SetupServerState
        {
            Mode = "existing", Host = info.Host, Port = info.Port, Pin = info.Pin, Name = info.Name, ChangeConfirmed = change is not null,
            AdminEmail = same ? state.Server!.AdminEmail : null, ProfileKey = same ? state.Server!.ProfileKey : null,
            LocalTestPilotId = same ? state.Server!.LocalTestPilotId : null,
            LocalTestPilotKey = same ? state.Server!.LocalTestPilotKey : null
        };
        serverRegistration = registration.Mode;
        verifiedAt = null; lastChecks = null; ResetNetguard();
        state.Step = 3;
        SaveSetup(state);
        Append(UiText.Tr("Настройка, шаг 3: сервер {0} отвечает (регистрация: {1})", "Setup, step 3: server {0} answers (registration: {1})", info.Host + ":" + info.Port, registration.Mode), "info");
        return await ViewOf(state, cancellation);
    }, cancellation);

    /// <summary>«Я администратор этого сервера» (mode (c)): the e-mail and password are checked against the server (summary over the pinned
    /// connection); an administrator gets a profile through the registration profile code. Called by the Tauri shell only (it holds the
    /// password); a refusal is a normal reply with a code.</summary>
    public async Task<SetupAdminReply> SetupAdminAsync(string email, char[] password, CancellationToken cancellation)
    {
        await setupGate.WaitAsync(cancellation);
        try
        {
            var state = Clone(LoadSetup());
            await RequireSave(state, cancellation);
            if (state.Server is not { } server) throw new SetupRefusedException("blocked", StepFirst(3));
            var info = new ConnectionInfo(server.Host, server.Port, server.Pin, server.Name);
            if (ConnectionString.KnownChange(info, repository.Profiles) is not null && !server.ChangeConfirmed)
                throw new SetupRefusedException("knownChange", UiText.Tr("Сначала подтвердите новый адрес или отпечаток сервера.", "Confirm the server's new address or fingerprint first."));
            var mail = (email ?? "").Trim();
            if (mail.Length is 0 or > RemoteRegistration.MaximumEmailLength || !mail.Contains('@') || mail.Any(char.IsWhiteSpace))
                return new(false, "invalidInput", UiText.Tr("Введите почту вида pilot@example.org.", "Enter an e-mail like pilot@example.org."), null, null, null, null);
            if (password.Length == 0) return new(false, "invalidInput", UiText.Tr("Нужен пароль.", "A password is required."), null, null, null, null);
            if (password.Length > MaximumAdminPassword) return new(false, "invalidInput", UiText.Tr("Пароль длиннее {0} символов.", "The password is longer than {0} characters.", MaximumAdminPassword), null, null, null, null);
            lock (sync) { if (Busy) throw Locked(); }
            // IRemoteServer takes a string (as the start and summary paths do); it lives only for this call.
            var result = await this.server.SummaryAsync(new RemoteSoloProfile(info.Address, info.Pin, mail), new string(password), cancellation);
            switch (result.Status)
            {
                case SummaryStatus.Unauthorized: return new(false, "unauthorized", result.Message ?? UiText.Tr("Неверная почта или пароль.", "Wrong e-mail or password."), null, null, null, null);
                case SummaryStatus.Throttled: return new(false, "rateLimited", result.Message ?? UiText.Tr("Слишком много попыток входа.", "Too many sign-in attempts."), result.RetryAfterSeconds, null, null, null);
                case SummaryStatus.Unreachable: return new(false, "unreachable", result.Message ?? UiText.Tr("Сервер недоступен.", "The server is unreachable."), null, null, null, null);
                case SummaryStatus.Unsupported: return new(false, "unsupported", UiText.Tr("Сервер не умеет проверять администратора из лаунчера. Пропустите этот шаг.", "The server cannot check an administrator from the launcher. Skip this step."), null, null, null, null);
            }
            if (result.Summary is not { } summary) return new(false, "badResponse", UiText.Tr("Сервер не прислал данные командира.", "The server sent no commander data."), null, null, null, null);
            if (!summary.Administrator)
                return new(false, "notAdministrator", UiText.Tr("Эта учётная запись не администратор сервера. Снимите отметку «Я администратор» — пилота можно создать после настройки.",
                    "This account is not a server administrator. Untick «I am the administrator»: you can create a pilot after setup."), null, null, null, null);
            // A profile the player already has for this server and e-mail is kept as it is (terminal, journals folder, language): only
            // a confirmed pin change is written into it. Otherwise a new profile through the registration profile code.
            var existing = repository.Profiles.FirstOrDefault(p => p.RemoteSolo is { } r && string.Equals(r.Address, info.Address, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Email, mail, StringComparison.OrdinalIgnoreCase));
            LaunchProfile saved;
            if (existing is not null)
                saved = string.Equals(existing.RemoteSolo!.CertificateSha256, info.Pin, StringComparison.OrdinalIgnoreCase) ? existing
                    : repository.Update(existing.Name, existing with { RemoteSolo = existing.RemoteSolo with { CertificateSha256 = info.Pin } });
            else
            {
                var template = repository.Profiles.FirstOrDefault(p => p.RemoteSolo is not null) ?? repository.Profiles.FirstOrDefault();
                var game = await GameOf(state, false, cancellation);
                var registered = new RegistrationResult(summary.AccountId ?? "", mail, summary.Commander, "", "", "");
                var (list, index) = RemoteRegistration.AddProfile([], TemplateFor(template, game.Ok ? game.Executable : null), info.Address, info.Pin, registered, DefaultBuildDirectory());
                saved = repository.Upsert(list[index]);
                ShareSaveFolder(state.SaveFolder, saved.Name);
            }
            var key = ServerKey.For(saved);
            if (key is not null) { repository.Remember(key, summary); lock (sync) freshSummaries.Add(key); }
            server.AdminEmail = mail; server.ProfileKey = key; verifiedAt = null; lastChecks = null;
            SaveSetup(state);
            Changed(UiText.Tr("Настройка, шаг 3: администратор сервера {0} подтверждён, профиль сервера готов (без пароля)", "Setup, step 3: administrator of server {0} confirmed, the server profile is ready (no password)", info.Host));
            return new(true, null, null, null, key, View(saved), await ViewOf(state, cancellation));
        }
        finally { setupGate.Release(); }
    }

    /// <summary>Step 6: the final check. G2 (hashed again), S1, and the server's health and onboarding over the pin. Without EDO Setup the
    /// copy baseline, client files and the network guard N1 are shown as «в следующей версии» and never pass; after EDO Setup they say what
    /// Setup did, and N1 shows the «EDO netguard» rules read now (<see cref="INetguardProbe"/>). None of them decides the result.</summary>
    public async Task<SetupView> SetupVerifyAsync(CancellationToken cancellation)
    {
        // The firewall read (COM, up to NetguardProbeTimeout) runs with no gate held, so GET /api/setup and the other steps are never blocked
        // by it. Whether it is needed depends only on the EDO folder and the package folder (SetupInstall.FromSetup), not on the game; the
        // result is kept only if no game or server change (netguardEpoch) came in between.
        bool fromSetup; int epoch;
        await setupGate.WaitAsync(cancellation);
        try { fromSetup = InstallOf(LoadSetup(), new SetupGameView(null, null, false, "")).FromSetup; epoch = netguardEpoch; }
        finally { setupGate.Release(); }
        (bool Read, NetguardRules? Rules)? rules = fromSetup && options.Netguard is { } probe ? (true, await ReadNetguardAsync(probe, cancellation)) : null;
        return await Setup(state => VerifyLocked(state, rules, epoch, cancellation), cancellation);
    }

    private async Task<SetupView> VerifyLocked(SetupStateFile state, (bool Read, NetguardRules? Rules)? rules, int epoch, CancellationToken cancellation)
    {
        var checks = new List<SetupCheckView>();
        var game = await GameOf(state, true, cancellation);
        checks.Add(new("game", UiText.Tr("G2 · версия игры", "G2 · game build"), game.Ok ? "ok" : "bad", game.Message));
        var save = game.Ok ? await SaveOf(state, cancellation) : null;
        checks.Add(new("save", UiText.Tr("S1 · сохранение пилота", "S1 · pilot save"), save is null ? "wait" : save.Found ? "ok" : "bad", save?.Message ?? StepFirst(1)));
        var serverOk = false;
        if (state.Server is not { } server) checks.Add(new("server", UiText.Tr("Сервер", "Server"), "wait", StepFirst(3)));
        else
        {
            var info = new ConnectionInfo(server.Host, server.Port, server.Pin, server.Name);
            var health = await this.server.HealthAsync(new RemoteSoloProfile(info.Address, info.Pin, server.AdminEmail ?? ""), cancellation);
            string detail;
            if (!health.Online) detail = health.Error ?? UiText.Tr("Сервер не отвечает.", "The server does not answer.");
            else
            {
                try
                {
                    var registration = await (options.ServerOptions ?? RemoteRegistration.GetOptionsAsync)(info.Address, info.Pin, cancellation);
                    serverRegistration = registration.Mode; serverOk = true;
                    detail = UiText.Tr("health и onboarding отвечают, отпечаток {0}…{1}", "health and onboarding answer, fingerprint {0}…{1}", info.Pin[..4], info.Pin[^4..]);
                }
                catch (RegistrationException error) { detail = error.Message; }
            }
            checks.Add(new("server", UiText.Tr("Сервер", "Server"), serverOk ? "ok" : "bad", detail));
        }
        var install = InstallOf(state, game);
        netguardRules = install.FromSetup && epoch == netguardEpoch ? rules : null;
        checks.AddRange(LaterChecks(install));
        var ok = game.Ok && save?.Found == true && serverOk;
        verifiedAt = ok ? clock.GetUtcNow() : null;
        state.Step = 6;
        lastChecks = checks;
        SaveSetup(state);
        Append(ok ? install.FromSetup ? UiText.Tr("Настройка, шаг 6: проверка пройдена", "Setup, step 6: the check passed")
                : UiText.Tr("Настройка, шаг 6: проверка пройдена (сетевой барьер N1 и копия игры — в следующей версии)", "Setup, step 6: the check passed (network guard N1 and the game copy come in the next version)")
            : UiText.Tr("Настройка, шаг 6: проверка не пройдена", "Setup, step 6: the check failed"), ok ? "info" : "err");
        return await ViewOf(state, cancellation);
    }

    /// <summary>Step 6: the «EDO» desktop shortcut to this launcher package (<c>edo-launcher.exe --profiles-dir "…"</c>). Refused before the
    /// check passes, and when this sidecar has no shortcut writer (tests, a development run).</summary>
    public Task<SetupView> SetupShortcutAsync(CancellationToken cancellation) => Setup(async state =>
    {
        var view = await ViewOf(state, cancellation);
        if (!view.Verified) throw new SetupRefusedException("blocked", UiText.Tr("Сначала пройдите проверку.", "Pass the check first."));
        if (options.Shortcuts is not { } writer)
            throw new SetupRefusedException("unavailable", UiText.Tr("Ярлык в этой сборке не создаётся.", "This build does not create shortcuts."));
        var target = LauncherPath();
        if (!File.Exists(target))
            throw new SetupRefusedException("unavailable", UiText.Tr("Ярлык создаётся только из пакета лаунчера: рядом со службой нет {0}.", "A shortcut is made only from the launcher package: there is no {0} next to the service.", LauncherExecutable));
        // No trailing separator: a "\" before the closing quote would escape it in Windows argument parsing.
        string path;
        try
        {
            path = writer.Create(ShortcutName, target, "--profiles-dir \"" + Path.TrimEndingDirectorySeparator(repository.Directory) + "\"", options.PackageDirectory,
                UiText.Tr("Лаунчер EDO", "EDO launcher"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            throw new SetupRefusedException("shortcutFailed", UiText.Tr("Ярлык не создан: {0} Снимите отметку «Создать ярлык», чтобы завершить настройку без него.",
                "The shortcut was not created: {0} Untick «Create the shortcut» to finish setup without it.", error.Message));
        }
        state.ShortcutPath = path;
        SaveSetup(state);
        Append(UiText.Tr("Настройка: ярлык «{0}» создан на рабочем столе", "Setup: shortcut “{0}” created on the desktop", ShortcutName), "info");
        return await ViewOf(state, cancellation);
    }, cancellation);

    /// <summary>Done: the checklist closes and the administrator's profile (if any) is selected. Refused before the check passes.</summary>
    public Task<SetupView> SetupFinishAsync(CancellationToken cancellation) => Setup(async state =>
    {
        var view = await ViewOf(state, cancellation);
        if (!view.Verified) throw new SetupRefusedException("blocked", UiText.Tr("Сначала пройдите проверку.", "Pass the check first."));
        state.Completed = true; state.Dismissed = false;
        SaveSetup(state);
        if (ProfileOf(state.Server?.ProfileKey) is { } profile) repository.Select(profile.Name);
        else if (state.Server is { } server && CarriedProfileOn(server) is { } carried)
            repository.Select(carried.Name);   // a profile carried over for this server (EDO Setup upgrade); the player's own pick of it is kept
        Changed(UiText.Tr("Настройка завершена", "Setup finished"));
        return await ViewOf(state, cancellation);
    }, cancellation);

    /// <summary>«Настройка» reopens the checklist (inputs kept, the check runs again); <paramref name="step"/> moves within the open steps;
    /// close hides it without finishing (it then opens only from «Настройка»).</summary>
    public Task<SetupView> SetupNavigateAsync(string action, int? step, CancellationToken cancellation) => Setup(async state =>
    {
        switch (action)
        {
            case "reopen": state.Completed = false; state.Dismissed = false; verifiedAt = null; lastChecks = null; ResetNetguard(); state.Step = 1; break;
            // With no profile yet, closing only hides it for this run: the next start opens it again and resumes.
            case "close": state.Dismissed = repository.Profiles.Count > 0; break;
            case "step":
                var view = await ViewOf(state, cancellation);
                var target = Math.Clamp(step ?? 1, 1, 6);
                var row = view.Steps[target - 1];
                if (row.Status is "locked")
                    throw new SetupRefusedException("blocked", row.Detail);
                state.Step = target;
                break;
            default: throw new ArgumentException(UiText.Tr("Неизвестное действие настройки.", "Unknown setup action."));
        }
        SaveSetup(state);
        return await ViewOf(state, cancellation);
    }, cancellation);

    private async Task RequireGame(SetupStateFile state, CancellationToken cancellation)
    {
        var game = await GameOf(state, false, cancellation);
        if (!game.Ok) throw new SetupRefusedException("blocked", UiText.Tr("Сначала шаг 1: {0}", "Step 1 first: {0}", game.Message));
    }

    private async Task RequireSave(SetupStateFile state, CancellationToken cancellation)
    {
        await RequireGame(state, cancellation);
        var save = await SaveOf(state, cancellation);
        if (!save.Found) throw new SetupRefusedException("blocked", UiText.Tr("Сначала шаг 2: {0}", "Step 2 first: {0}", save.Message));
    }
}
