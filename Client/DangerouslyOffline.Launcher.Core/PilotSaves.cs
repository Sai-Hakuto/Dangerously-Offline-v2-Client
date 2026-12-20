using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DangerouslyOffline.Client;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

/// <summary>
/// What the save gate (RELEASE-ONBOARDING-SPEC.md 2.4, S1) found in a journals folder. <see cref="Commander"/> is for the player's own
/// screen only: it never goes into a check detail, a fact, an error or a log line (use <see cref="Describe"/> for those).
/// </summary>
public sealed record PilotSaveResult(string Folder, bool DefaultFolder, bool Found, int JournalCount, DateTimeOffset? Newest, string? Commander, string? Problem)
{
    public bool LocalTestPilot { get; init; }
    /// <summary>A name-free line for checks and logs: counts and the date of the newest journal only.</summary>
    public string Describe() => LocalTestPilot ? UiText.Tr("Тестовый пилот хранится на локальном сервере. Журналы игры не используются.",
        "The test pilot lives on the local server. Game journals are not used.") : Found
        ? UiText.Tr("Сохранение пилота найдено: журналов {0}, последний {1}", "Pilot save found: {0} journals, newest {1}", JournalCount, Date(Newest))
        : Problem ?? PilotSaves.NotFoundText();

    private static string Date(DateTimeOffset? at) => at is { } value ? value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "—";
}

/// <summary>
/// The save gate S1: a pilot save exists when the official journals folder holds at least one <c>Journal.*.log</c> with a
/// <c>Commander</c> or <c>LoadGame</c> event that names a commander. Read-only: files are opened for reading with full sharing
/// (the game keeps the current journal open for writing) and nothing is ever written into the folder.
/// </summary>
/// <remarks>
/// The spec names <see cref="JournalSnapshotReader"/>; that reader replays every journal in full and requires a <c>LoadGame</c>, so the gate
/// uses this light scan instead (same file selection, same read-only sharing), newest journal first, stopping at the first named commander.
/// Lines are read through a fixed buffer with per-file byte, line and line-length caps. The cache is in memory only (the spec's
/// <c>EDO\setup</c> folder does not exist before P4).
/// </remarks>
public static class PilotSaves
{
    /// <summary>Lines and bytes read per journal: the Commander and LoadGame events sit right after the file header.</summary>
    public const int MaximumLinesPerJournal = 400;
    public const int MaximumBytesPerJournal = 1024 * 1024;
    /// <summary>A longer line is skipped without being kept in memory.</summary>
    public const int MaximumLineLength = 64 * 1024;
    /// <summary>Journals considered, newest first (the cap applies after ordering); a real folder holds a few thousand at most.</summary>
    public const int MaximumJournals = 20000;
#if DEV_BUILD
    /// <summary>DEVELOPER OVERRIDE, developer builds only (-p:EdoDeveloperBuild=true, Client/Directory.Build.props), off by default: the
    /// sidecar's own environment variable EDO_DEV_SKIP_PILOT_SAVE=1 skips the gate for every profile. Not reachable through profiles.json
    /// or the sidecar API. A release build compiles neither the variable name nor the skip: the gate is always closed there.</summary>
    public const string DeveloperOverrideVariable = "EDO_DEV_SKIP_PILOT_SAVE";
    /// <summary>True when this assembly was compiled as a developer build.</summary>
    public static bool DeveloperBuild => true;
#else
    /// <summary>True when this assembly was compiled as a developer build.</summary>
    public static bool DeveloperBuild => false;
#endif

    private static readonly Guid SavedGamesFolder = new("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4"); // FOLDERID_SavedGames
    private static readonly UTF8Encoding Lenient = new(false, false);
    private static readonly object CacheSync = new();
    private static readonly Dictionary<string, (string Key, PilotSaveResult Result)> Cache = new(StringComparer.OrdinalIgnoreCase);

#if DEV_BUILD
    public static bool DeveloperOverride() => System.Environment.GetEnvironmentVariable(DeveloperOverrideVariable) == "1";
#else
    /// <summary>A release build has no developer override: the save gate always runs.</summary>
    public static bool DeveloperOverride() => false;
#endif

    public static string NotFoundText() => UiText.Tr(
        "Сохранение пилота не найдено. Установите официальную игру Elite Dangerous и создайте в ней персонажа. Если журналы игры лежат в другой папке, укажите её в карточке «Сохранение пилота» лаунчера.",
        "No pilot save found. Install the official Elite Dangerous game and create a character there. If the game's journals are in another folder, choose it in the launcher's «Pilot save» card.");

    /// <summary>A path for logs and checks: the user profile folder collapsed to %USERPROFILE%.</summary>
    public static string Display(string path)
    {
        var home = Path.TrimEndingDirectorySeparator(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile));
        return home.Length > 0 && path.StartsWith(home, StringComparison.OrdinalIgnoreCase)
            && (path.Length == home.Length || path[home.Length] is '\\' or '/') ? "%USERPROFILE%" + path[home.Length..] : path;
    }

    /// <summary>The official journals folder: the Windows "Saved Games" known folder (it may be moved or redirected) + Frontier Developments\Elite Dangerous.</summary>
    public static string DefaultFolder()
    {
        string? savedGames = null;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (SHGetKnownFolderPath(SavedGamesFolder, 0, IntPtr.Zero, out var pointer) == 0)
                    try { savedGames = Marshal.PtrToStringUni(pointer); } finally { Marshal.FreeCoTaskMem(pointer); }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or COMException) { savedGames = null; }
        }
        if (string.IsNullOrWhiteSpace(savedGames))
            savedGames = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Saved Games");
        return Path.Combine(savedGames, "Frontier Developments", "Elite Dangerous");
    }

    /// <summary>A folder the player typed: absolute and local (no UNC, no device paths). Throws <see cref="ArgumentException"/> otherwise.
    /// The known-folder result is not put through this rule (a redirected Saved Games folder is accepted as it is).</summary>
    public static string NormalizeChosenFolder(string folder)
    {
        var text = folder?.Trim().Trim('"') ?? "";
        if (text.Length is 0 or > 1024 || !Path.IsPathFullyQualified(text) || text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal)
            || text.Any(char.IsControl))
            throw new ArgumentException(UiText.Tr("Укажите полный локальный путь к папке журналов.", "Enter the full local path of the journals folder."));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
    }

    /// <summary>Scans the profile's chosen folder (typed input, local only), else <paramref name="defaultFolder"/> (else the known folder, as it is).</summary>
    public static Task<PilotSaveResult> ScanAsync(LaunchProfile profile, Func<string>? defaultFolder = null, CancellationToken cancellation = default)
        => profile.LocalTestPilotKey is { } key && key == ServerKey.For(profile)
            && profile.RemoteSolo is { } remote && ConnectionString.TryFromProfile(remote) is { Host: "127.0.0.1" }
            ? Task.FromResult(new PilotSaveResult("", false, true, 0, null, null, null) { LocalTestPilot = true })
            : string.IsNullOrWhiteSpace(profile.PilotSaveFolder)
            ? ScanAsync((defaultFolder ?? DefaultFolder)(), true, cancellation)
            : ScanAsync(profile.PilotSaveFolder, false, cancellation);

    /// <param name="isDefault">True for the known-folder result: taken as it is (folder redirection may point to a network share).
    /// False for a folder the player typed: it must pass <see cref="NormalizeChosenFolder"/>.</param>
    public static async Task<PilotSaveResult> ScanAsync(string folder, bool isDefault, CancellationToken cancellation = default)
    {
        string full;
        try
        {
            full = isDefault
                ? !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))
                    : throw new ArgumentException(UiText.Tr("Папка «Сохранённые игры» Windows не найдена.", "The Windows Saved Games folder was not found."))
                : NormalizeChosenFolder(folder);
        }
        catch (ArgumentException error) { return new(folder ?? "", isDefault, false, 0, null, null, error.Message + " " + NotFoundText()); }
        FileInfo[] ordered;
        try
        {
            if (!Directory.Exists(full))
                return new(full, isDefault, false, 0, null, null, UiText.Tr("Папка журналов не найдена: {0}. ", "Journals folder not found: {0}. ", Display(full)) + NotFoundText());
            // Every journal is listed and ordered first; the count cap applies to the ordered list (newest kept).
            ordered = new DirectoryInfo(full).EnumerateFiles("Journal.*.log", SearchOption.TopDirectoryOnly)
                .Where(file => !file.Name.Equals("Journal.log", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc).ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaximumJournals).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new(full, isDefault, false, 0, null, null, UiText.Tr("Папка журналов недоступна: {0}", "The journals folder cannot be read: {0}", Display(full))); }

        DateTimeOffset? newest = ordered.Length > 0 ? new DateTimeOffset(ordered[0].LastWriteTimeUtc, TimeSpan.Zero) : null;
        var key = string.Join("|", ordered.Length, ordered.Length > 0 ? ordered[0].Name : "", ordered.Length > 0 ? ordered[0].LastWriteTimeUtc.Ticks : 0,
            ordered.Length > 0 ? ordered[0].Length : 0, ordered.Length > 0 ? ordered[^1].LastWriteTimeUtc.Ticks : 0);
        lock (CacheSync)
            if (Cache.TryGetValue(full, out var cached) && cached.Key == key) return cached.Result with { DefaultFolder = isDefault };

        string? commander = null;
        foreach (var journal in ordered)
        {
            if(cancellation.IsCancellationRequested)throw new OperationCanceledException(cancellation);
            commander = await FindCommanderAsync(journal.FullName, cancellation).ConfigureAwait(false);
            if (commander is not null) break;
        }
        var result = commander is not null
            ? new PilotSaveResult(full, isDefault, true, ordered.Length, newest, commander, null)
            : new PilotSaveResult(full, isDefault, false, ordered.Length, newest, null,
                (ordered.Length == 0
                    ? UiText.Tr("В папке нет журналов игры. ", "The folder has no game journals. ")
                    : UiText.Tr("Журналов {0}, но ни в одном нет входа командира. ", "{0} journals, but none shows a commander login. ", ordered.Length)) + NotFoundText());
        lock (CacheSync) { if (Cache.Count > 64) Cache.Clear(); Cache[full] = (key, result); }
        return result;
    }

    /// <summary>The commander named by the first Commander/LoadGame event of one journal, or null. Reads through a fixed buffer: at most
    /// <see cref="MaximumBytesPerJournal"/> bytes and <see cref="MaximumLinesPerJournal"/> lines; a line longer than
    /// <see cref="MaximumLineLength"/> is dropped as it streams. Unreadable or locked files and undecodable lines are skipped.</summary>
    internal static async Task<string?> FindCommanderAsync(string path, CancellationToken cancellation)
    {
        try
        {
            // Same sharing as the journal reader (GameInstallationInspector.OpenRead): never blocks the game writing or removing the file.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[16 * 1024];
            var line = new byte[MaximumLineLength];
            int length = 0, lines = 0; long total = 0; var overflow = false; var ended = false;
            while (total < MaximumBytesPerJournal)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaximumBytesPerJournal - total)), cancellation).ConfigureAwait(false);
                if (read == 0) { ended = true; break; }
                total += read;
                for (var i = 0; i < read; i++)
                {
                    var value = buffer[i];
                    if (value == (byte)'\n')
                    {
                        if (!overflow && CommanderOf(line, length) is { } name) return name;
                        length = 0; overflow = false;
                        if (++lines >= MaximumLinesPerJournal) return null;
                    }
                    else if (!overflow)
                    {
                        if (length == line.Length) { overflow = true; length = 0; }
                        else line[length++] = value;
                    }
                }
            }
            // The last line of a file counts only when the file really ended there (not when the byte cap cut it).
            if (ended && !overflow && length > 0) return CommanderOf(line, length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string? CommanderOf(byte[] line, int length)
    {
        if (length == 0) return null;
        var text = Lenient.GetString(line, 0, length).TrimEnd('\r');
        return text.Length > 0 && text[0] == '﻿' ? CommanderOf(text[1..]) : CommanderOf(text);
    }

    /// <summary>The commander name of a journal line with <c>"event":"Commander"</c> (member Name) or <c>"event":"LoadGame"</c> (member Commander).</summary>
    internal static string? CommanderOf(string line)
    {
        if (!line.Contains("\"Commander\"", StringComparison.Ordinal) && !line.Contains("\"LoadGame\"", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("event", out var kind) || kind.ValueKind != JsonValueKind.String) return null;
            if (!root.TryGetProperty("timestamp", out var stamp) || stamp.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)) return null;
            var member = kind.GetString() switch { "Commander" => "Name", "LoadGame" => "Commander", _ => null };
            if (member is null || !root.TryGetProperty(member, out var name) || name.ValueKind != JsonValueKind.String) return null;
            var text = name.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Tests only: forget cached scans.</summary>
    internal static void ClearCache() { lock (CacheSync) Cache.Clear(); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid folderId, uint flags, IntPtr token, out IntPtr path);
}
