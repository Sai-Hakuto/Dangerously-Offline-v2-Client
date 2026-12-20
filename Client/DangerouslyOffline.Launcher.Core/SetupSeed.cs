using System.Text.Json;
using System.Text.Json.Serialization;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

/// <summary>The outcome of <see cref="SetupSeed.Consume"/>: whether the seed changed the setup state, and player-facing log notes.
/// <see cref="Warnings"/>: seed values that differ from choices the player already made (the player's value is kept); the window shows them.
/// <see cref="Consumed"/>: a valid seed was handled this start (also when setup was already completed and the seed changed nothing), i.e. EDO
/// Setup ran since the last start; <see cref="PilotSaveFolder"/> is its normalized pilot save folder (null when it named none).</summary>
public sealed record SetupSeedResult(bool Applied, IReadOnlyList<string> Notes)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool Consumed { get; init; }
    public string? PilotSaveFolder { get; init; }
}

/// <summary>
/// The pre-seed contract of EDO-SETUP-SPEC.md 3.4: EDO-Setup.exe writes one versioned file, <c>&lt;launcher package folder&gt;\setup-seed.json</c>,
/// and the launcher consumes it once on start, filling only the empty fields of its own setup checklist state (wizard.json). Setup never writes
/// the launcher's private files. The seed holds no secret: paths, a server address and its certificate pin only.
/// <code>
/// { "format": "edo-launcher-seed/1", "edoRoot": "D:\\EDO", "gameRoot": "D:\\EDO\\Game", "pilotSaveFolder": null,
///   "server": { "connectionString": "edo://server/1?h=host:port&amp;p=&lt;64 hex&gt;" } | { "address": "host:port", "pin": "&lt;64 hex&gt;" } | null,
///   "createdUtc": "2026-11-24T10:00:00Z", "setupVersion": "0.1.0", "localTestPilot": false }
/// </code>
/// A consumed seed is renamed to <c>setup-seed.json.consumed</c>, a refused one to <c>setup-seed.json.bad</c> (each overwrites an older copy).
/// A crash between the state write and the rename re-applies the seed on the next start, which is harmless: only empty fields are filled.
/// </summary>
public static class SetupSeed
{
    public const string FileName = "setup-seed.json";
    public const string Format = "edo-launcher-seed/1";
    public const string ConsumedSuffix = ".consumed";
    public const string BadSuffix = ".bad";
    public const long MaximumBytes = 64 * 1024;
    public const int MaximumInfoLength = 64;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    private sealed class SeedFile
    {
        public string? Format { get; set; }
        public string? EdoRoot { get; set; }
        public string? GameRoot { get; set; }
        public string? PilotSaveFolder { get; set; }
        public SeedServer? Server { get; set; }
        public string? CreatedUtc { get; set; }
        public string? SetupVersion { get; set; }
        public bool LocalTestPilot { get; set; }
    }

    private sealed class SeedServer
    {
        public string? ConnectionString { get; set; }
        public string? Address { get; set; }
        public string? Pin { get; set; }
    }

    /// <summary>The checked seed values, already normalized.</summary>
    private sealed record Seed(string EdoRoot, string GameRoot, string? PilotSaveFolder, ConnectionInfo? Server, bool LocalTestPilot);

    /// <summary>The EDO root folder rule: absolute, local (no UNC, no device path), no control characters. Throws <see cref="ArgumentException"/>.</summary>
    public static string NormalizeEdoRoot(string? folder)
    {
        var text = folder?.Trim().Trim('"') ?? "";
        if (text.Length is 0 or > 1024 || !Path.IsPathFullyQualified(text) || text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal)
            || text.Any(char.IsControl))
            throw new ArgumentException(UiText.Tr("Укажите полный локальный путь к папке EDO.", "Enter the full local path of the EDO folder."));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
    }

    /// <summary>Reads, checks and applies the seed in <paramref name="packageDirectory"/>, then renames it. Never throws for IO or content errors.
    /// <paramref name="hasPilotSave"/>: whether a journals folder (null = the default Saved Games folder) holds a pilot save; the host passes
    /// the same scan as the checklist's step 2. Without it (tests of the file contract) a folder is taken to hold none.</summary>
    public static SetupSeedResult Consume(string packageDirectory, SetupStore store, Func<string?, bool>? hasPilotSave = null)
    {
        var hasSave = hasPilotSave ?? (_ => false);
        var notes = new List<string>();
        string path;
        try { path = Path.Combine(packageDirectory, FileName); }
        catch (ArgumentException) { return new(false, notes); }
        if (!File.Exists(path)) return new(false, notes);

        Seed seed;
        try
        {
            seed = Read(path);
            if (seed.LocalTestPilot && !ValidLocalTestSeed(seed, packageDirectory, store))
                throw new InvalidDataException(UiText.Tr("Тестовому пилоту нужны локальный сервер и отдельная папка профилей лаунчера.",
                    "A test pilot requires a loopback server and the launcher's separate profiles folder."));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // Not readable now (locked, no access): left in place, tried again on the next start.
            notes.Add(UiText.Tr("Файл настройки от EDO Setup ({0}) не прочитан: {1}", "The setup file from EDO Setup ({0}) was not read: {1}", FileName, error.Message));
            return new(false, notes);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            var reason = error switch
            {
                JsonException => UiText.Tr("неверный JSON или неизвестное поле", "invalid JSON or an unknown field"),
                NotSupportedException => UiText.Tr("неверный JSON", "invalid JSON"),
                _ => error.Message,
            };
            var moved = Rename(path, BadSuffix, out var renameError);
            notes.Add(UiText.Tr("Файл настройки от EDO Setup ({0}) не прочитан: {1}.{2}", "The setup file from EDO Setup ({0}) was not read: {1}.{2}", FileName, reason,
                moved ? UiText.Tr(" Копия: {0}{1}.", " Copy: {0}{1}.", FileName, BadSuffix) : " " + renameError));
            return new(false, notes);
        }

        var state = store.Load(out var loadNote);
        if (loadNote is not null) notes.Add(loadNote);
        var filled = new List<string>();
        var warnings = new List<string>();
        if (state.Completed)
        {
            // The game and the server of a completed setup are the player's (a re-run of EDO Setup does not change them). Two facts of
            // EDO Setup itself are still taken: its EDO folder (steps 4-5 and the later checks read it) and its pilot save folder when the
            // checklist's has no save (an in-place upgrade after a manual setup, or a re-run that found the journals): the checklist's
            // folder is what the profiles get, so new and existing profiles agree.
            var changed = MergeEdoRoot(state, seed, packageDirectory, filled, notes, warnings);
            if (seed.PilotSaveFolder is { } seedSave && !SameFolder(state.SaveFolder, seedSave) && !hasSave(state.SaveFolder) && hasSave(seedSave))
            {
                state.SaveFolder = seedSave;
                filled.Add(UiText.Tr("папка журналов (сохранение пилота) {0}", "journals folder (pilot save) {0}", seedSave));
                changed = true;
            }
            // A seed folder without a save is no choice worth a warning (the profiles would not get it either).
            else if (seed.PilotSaveFolder is { } other && !SameFolder(state.SaveFolder, other) && hasSave(other))
                warnings.Add(UiText.Tr("EDO Setup указал папку журналов {0}, но в лаунчере уже выбрана {1}; оставлена ваша. Проверьте шаг «Сохранение».",
                    "EDO Setup named the journals folder {0}, but the launcher already has {1}; yours was kept. Check the “Save” step.", other,
                    state.SaveFolder ?? UiText.Tr("папка по умолчанию", "the default folder")));
            if (changed)
            {
                try { store.Save(state); }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException)
                {
                    notes.Add(UiText.Tr("Данные от EDO Setup не сохранены: {0}", "The EDO Setup data was not saved: {0}", error.Message));
                    return new(false, notes);
                }
            }
            notes.Add(filled.Count == 0
                ? UiText.Tr("Настройка уже завершена; файл от EDO Setup ничего не изменил.", "Setup already completed; the EDO Setup seed changed nothing.")
                : UiText.Tr("Настройка уже завершена; из EDO Setup взяты: {0}.", "Setup already completed; taken from EDO Setup: {0}.", string.Join("; ", filled)));
            if (!Rename(path, ConsumedSuffix, out var completedError)) notes.Add(completedError);
            return new(changed, notes) { Warnings = warnings, Consumed = true, PilotSaveFolder = seed.PilotSaveFolder };
        }

        if (state.GameFolder is null)
        {
            state.GameFolder = seed.GameRoot;
            filled.Add(UiText.Tr("папка игры {0}", "game folder {0}", seed.GameRoot));
        }
        else if (!SameGame(state.GameFolder, seed.GameRoot))
            warnings.Add(UiText.Tr("EDO Setup указал папку игры {0}, но в лаунчере уже выбрана {1}; оставлена ваша. Проверьте шаг «Игра».",
                "EDO Setup named the game folder {0}, but the launcher already has {1}; yours was kept. Check the “Game” step.", seed.GameRoot, state.GameFolder));
        if (state.SaveFolder is null && seed.PilotSaveFolder is { } save)
        {
            state.SaveFolder = save;
            // The journals folder IS the pilot save folder (the save gate reads Journal.*.log there); LauncherHost gives it to the profiles.
            filled.Add(UiText.Tr("папка журналов (сохранение пилота) {0}", "journals folder (pilot save) {0}", save));
        }
        if (seed.Server is { } server)
        {
            if (state.Server is null)
            {
                state.Server = new SetupServerState
                {
                    Mode = "existing", Host = server.Host, Port = server.Port, Pin = server.Pin, Name = server.Name,
                    LocalTestPilotId = seed.LocalTestPilot ? Guid.NewGuid().ToString("N") : null
                };
                filled.Add(UiText.Tr("сервер {0}:{1} (отпечаток {2}…)", "server {0}:{1} (fingerprint {2}…)", server.Host, server.Port, server.Pin[..8]));
            }
            else if (!string.Equals(state.Server.Host, server.Host, StringComparison.OrdinalIgnoreCase) || state.Server.Port != server.Port || state.Server.Pin != server.Pin)
                warnings.Add(UiText.Tr("EDO Setup указал сервер {0}:{1} (отпечаток {2}…), но в лаунчере уже выбран {3}:{4} (отпечаток {5}…); оставлен ваш. Проверьте шаг «Сервер».",
                    "EDO Setup named the server {0}:{1} (fingerprint {2}…), but the launcher already has {3}:{4} (fingerprint {5}…); yours was kept. Check the “Server” step.",
                    server.Host, server.Port, server.Pin[..8], state.Server.Host, state.Server.Port, state.Server.Pin[..Math.Min(8, state.Server.Pin.Length)]));
        }
        MergeEdoRoot(state, seed, packageDirectory, filled, notes, warnings);

        try { store.Save(state); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // The seed stays in place, so the next start tries again.
            notes.Add(UiText.Tr("Данные от EDO Setup не сохранены: {0}", "The EDO Setup data was not saved: {0}", error.Message));
            return new(false, notes);
        }
        notes.Add(filled.Count == 0
            ? UiText.Tr("Файл от EDO Setup прочитан; все поля настройки уже заполнены.", "The EDO Setup seed was read; all setup fields were already filled.")
            : UiText.Tr("Из EDO Setup взяты: {0}.", "Taken from EDO Setup: {0}.", string.Join("; ", filled)));
        if (!Rename(path, ConsumedSuffix, out var consumedError)) notes.Add(consumedError);
        return new(true, notes) { Warnings = warnings, Consumed = true, PilotSaveFolder = seed.PilotSaveFolder };
    }

    private static bool ValidLocalTestSeed(Seed seed, string packageDirectory, SetupStore store)
        => seed.Server?.Host == "127.0.0.1" && seed.PilotSaveFolder is null
            && Inside(packageDirectory, Path.Combine(seed.EdoRoot, "Launcher"))
            && SameFolder(store.Directory, Path.Combine(packageDirectory, "profiles", SetupStore.Folder));

    /// <summary>Recheck the installer's opt-in and exact endpoint on every startup. A copied profile or a changed
    /// wizard alone must never start a registration or change the ordinary journal requirement.</summary>
    public static bool MatchesLocalTestInstall(string packageDirectory, SetupStore store, SetupStateFile state)
    {
        if (state.Server is not { Host: "127.0.0.1", LocalTestPilotId: { } id } server || !Guid.TryParseExact(id, "N", out _)) return false;
        var marker = Path.Combine(packageDirectory, FileName + ConsumedSuffix);
        if (!File.Exists(marker) || File.Exists(Path.Combine(packageDirectory, FileName))) return false;
        var seed = Read(marker);
        return seed.LocalTestPilot && ValidLocalTestSeed(seed, packageDirectory, store) && SameFolder(state.EdoRoot, seed.EdoRoot)
            && SameGame(state.GameFolder ?? "", seed.GameRoot) && seed.Server!.Port == server.Port && seed.Server.Pin == server.Pin;
    }

    /// <summary>The seed's EDO folder: fills an empty one; when it differs from the stored one (EDO reinstalled into another folder), the seed's
    /// is taken only if this launcher package runs from <c>&lt;seed root&gt;\Launcher</c> (that Setup placed it), else the stored one is kept with
    /// a warning. Returns whether the state changed.</summary>
    private static bool MergeEdoRoot(SetupStateFile state, Seed seed, string packageDirectory, List<string> filled, List<string> notes, List<string> warnings)
    {
        if (state.EdoRoot is null)
        {
            state.EdoRoot = seed.EdoRoot;
            filled.Add(UiText.Tr("папка EDO {0}", "EDO folder {0}", seed.EdoRoot));
            return true;
        }
        if (SameFolder(state.EdoRoot, seed.EdoRoot)) return false;
        if (Inside(packageDirectory, Path.Combine(seed.EdoRoot, "Launcher")))
        {
            notes.Add(UiText.Tr("EDO Setup установил EDO в {0} (прежде {1}); лаунчер запущен оттуда, папка EDO обновлена.",
                "EDO Setup installed EDO to {0} (before: {1}); the launcher runs from there, so the EDO folder was updated.", seed.EdoRoot, state.EdoRoot));
            state.EdoRoot = seed.EdoRoot;
            return true;
        }
        warnings.Add(UiText.Tr("EDO Setup указал папку EDO {0}, но в лаунчере уже записана {1}, и лаунчер запущен не из {0}; оставлена прежняя.",
            "EDO Setup named the EDO folder {0}, but the launcher already has {1} and does not run from {0}; the stored one was kept.", seed.EdoRoot, state.EdoRoot));
        return false;
    }

    private static string? Full(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>The same folder (full paths, case-insensitive: Windows); two empty values are the same.</summary>
    private static bool SameFolder(string? a, string? b)
    {
        var (left, right) = (Full(a), Full(b));
        return left is null || right is null ? left is null && right is null : string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The path is <paramref name="folder"/> or inside it (full paths, case-insensitive). The same rule as the host's.</summary>
    private static bool Inside(string path, string folder)
    {
        var (full, parent) = (Full(path), Full(folder));
        return full is not null && parent is not null && (full.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static Seed Read(string path)
    {
        var length = new FileInfo(path).Length;
        if (length is 0 or > MaximumBytes)
            throw new InvalidDataException(UiText.Tr("размер файла должен быть от 1 байта до {0} КиБ", "the file size must be from 1 byte to {0} KiB", MaximumBytes / 1024));
        var bytes = File.ReadAllBytes(path);
        if (bytes.LongLength is 0 or > MaximumBytes)
            throw new InvalidDataException(UiText.Tr("размер файла должен быть от 1 байта до {0} КиБ", "the file size must be from 1 byte to {0} KiB", MaximumBytes / 1024));
        var file = JsonSerializer.Deserialize<SeedFile>(bytes, Options) ?? throw new InvalidDataException(UiText.Tr("файл пуст", "the file is empty"));
        if (file.Format != Format)
            throw new InvalidDataException(UiText.Tr("неизвестный формат (нужен {0})", "unknown format (expected {0})", Format));
        if (file.CreatedUtc is { Length: > MaximumInfoLength } || file.SetupVersion is { Length: > MaximumInfoLength })
            throw new InvalidDataException(UiText.Tr("поле createdUtc или setupVersion длиннее {0} символов", "createdUtc or setupVersion is longer than {0} characters", MaximumInfoLength));
        if (file.EdoRoot is null || file.GameRoot is null)
            throw new InvalidDataException(UiText.Tr("нет поля edoRoot или gameRoot", "edoRoot or gameRoot is missing"));
        var edoRoot = NormalizeEdoRoot(file.EdoRoot);
        var gameRoot = GameFolders.NormalizeChosen(file.GameRoot);
        var save = file.PilotSaveFolder is null ? null : PilotSaves.NormalizeChosenFolder(file.PilotSaveFolder);
        ConnectionInfo? server = null;
        if (file.Server is { } s)
        {
            var byString = s.ConnectionString is not null;
            var byManual = s.Address is not null || s.Pin is not null;
            if (byString == byManual)
                throw new InvalidDataException(UiText.Tr("в поле server нужно либо connectionString, либо address и pin", "server needs either connectionString or address and pin"));
            server = byString ? ConnectionString.Parse(s.ConnectionString)
                : s.Address is null || s.Pin is null
                    ? throw new InvalidDataException(UiText.Tr("в поле server нужны и address, и pin", "server needs both address and pin"))
                    : ConnectionString.FromManual(s.Address, s.Pin);
        }
        return new(edoRoot, gameRoot, save, server, file.LocalTestPilot);
    }

    /// <summary>The player's game choice (a folder, or an EliteDangerous64.exe path) is the seed's game folder: the same folder, or one of
    /// the <see cref="GameFolders.Places"/> inside it. Full paths, case-insensitive (Windows).</summary>
    private static bool SameGame(string chosen, string seedFolder)
    {
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            var current = Full(chosen);
            var folder = Full(seedFolder);
            return string.Equals(current, folder, StringComparison.OrdinalIgnoreCase)
                || GameFolders.Places.Any(place => string.Equals(current, Full(Path.Combine(folder, place)), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Renames the seed to <c>setup-seed.json + suffix</c>, replacing an older copy. On failure returns false and a note.</summary>
    private static bool Rename(string path, string suffix, out string error)
    {
        error = "";
        try { File.Move(path, path + suffix, true); return true; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            error = UiText.Tr("Файл {0} не переименован в {0}{1}: {2}", "The file {0} was not renamed to {0}{1}: {2}", FileName, suffix, failure.Message);
            return false;
        }
    }
}
