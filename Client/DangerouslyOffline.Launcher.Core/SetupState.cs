using System.Text.Json;
using System.Text.Json.Serialization;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

/// <summary>
/// The setup checklist's progress (RELEASE-ONBOARDING-SPEC.md 2.1, 4.6), persisted so a closed launcher resumes. Inputs only, never a
/// result that could go stale and never a secret: no password, no commander name. Statuses are recomputed from these inputs.
/// </summary>
public sealed class SetupStateFile
{
    public const string CurrentFormat = "edo-setup/1";
    public string Format { get; set; } = CurrentFormat;
    /// <summary>The step the player is on (1-5).</summary>
    public int Step { get; set; } = 1;
    /// <summary>Step 1: the folder (or EliteDangerous64.exe) the player chose.</summary>
    public string? GameFolder { get; set; }
    /// <summary>The journals folder EDO Setup found the original save in (<c>pilotSaveFolder</c>); null = the default Saved Games folder. It
    /// belongs to no step and nothing waits for it (<see cref="PilotSaves"/>). LauncherHost gives it to every profile without its own folder.</summary>
    public string? SaveFolder { get; set; }
    /// <summary>Step 2: the server choice.</summary>
    public SetupServerState? Server { get; set; }
    public string? ShortcutPath { get; set; }
    /// <summary>Informational: the EDO root folder chosen in EDO Setup (<see cref="SetupSeed"/>). It belongs to no step.</summary>
    public string? EdoRoot { get; set; }
    public bool Completed { get; set; }
    /// <summary>The player closed the checklist while profiles exist: it does not open by itself again («Настройка» reopens it).</summary>
    public bool Dismissed { get; set; }
}

public sealed class SetupServerState
{
    /// <summary>"existing" (mode (c)); "linux" and "windows" (modes (a)/(b)) come in a later phase.</summary>
    public string Mode { get; set; } = "existing";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Pin { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>The player confirmed a pin or address change of a server he already has a profile for (spec 3.1).</summary>
    public bool ChangeConfirmed { get; set; }
    /// <summary>The administrator e-mail checked against the server («Я администратор этого сервера»); the password is never stored here.</summary>
    public string? AdminEmail { get; set; }
    /// <summary>The server key (<see cref="ServerKey.For"/>) of the profile the administrator check created or updated: an identifier,
    /// not the profile's display name (which carries the commander name).</summary>
    public string? ProfileKey { get; set; }
    /// <summary>Non-secret random identity allocated once by a private local test install. The matching key is recorded only
    /// after a successful pinned login. A crash before that login retries with the same Windows credential.</summary>
    public string? LocalTestPilotId { get; set; }
    public string? LocalTestPilotKey { get; set; }
}

/// <summary>Reads and writes <c>&lt;launcher state folder&gt;\setup\wizard.json</c>. A missing file is a fresh start; an unreadable one is
/// kept as <c>wizard.json.bad</c> and also treated as a fresh start, so it never stops the launcher.</summary>
public sealed class SetupStore(string directory)
{
    public const string Folder = "setup", FileName = "wizard.json";
    public const long MaximumBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    public string Directory { get; } = Path.Combine(directory, Folder);
    public string FilePath => Path.Combine(Directory, FileName);
    public bool Exists => File.Exists(FilePath);

    /// <summary>The saved state, or a fresh one. <paramref name="note"/> is set when a broken file was set aside.</summary>
    public SetupStateFile Load(out string? note)
    {
        note = null;
        if (!File.Exists(FilePath)) return new();
        try
        {
            var info = new FileInfo(FilePath);
            if (info.Length is 0 or > MaximumBytes) throw new InvalidDataException("size");
            var state = JsonSerializer.Deserialize<SetupStateFile>(File.ReadAllBytes(FilePath), Options) ?? throw new InvalidDataException("empty");
            if (state.Format != SetupStateFile.CurrentFormat) throw new InvalidDataException("format");
            state.Step = Math.Clamp(state.Step, 1, 5);   // 6: a launcher that still had a step for the pilot save
            note = Revalidate(state);
            return state;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            note = UiText.Tr("Файл настройки {0} не прочитан, настройка начата заново (копия: {1}.bad).", "The setup file {0} could not be read; setup starts over (copy: {1}.bad).", FileName, FileName);
            return new();
        }
    }

    /// <summary>A hand-edited or damaged file can hold valid JSON with bad values: every input is checked again with the rules of its step,
    /// and a bad one resets that step (and the steps after it). Returns a note when something was reset.</summary>
    internal static string? Revalidate(SetupStateFile state)
    {
        var reset = new List<string>();
        if (state.GameFolder is { } game)
        {
            try { state.GameFolder = GameFolders.NormalizeChosen(game); }
            catch (ArgumentException) { state.GameFolder = null; state.Step = 1; reset.Add("1"); }
        }
        if (state.SaveFolder is { } save)
        {
            try { state.SaveFolder = PilotSaves.NormalizeChosenFolder(save); }
            catch (ArgumentException) { state.SaveFolder = null; }
        }
        if (state.Server is { } server)
        {
            var ok = server.Mode == "existing";
            if (ok)
            {
                try
                {
                    var info = ConnectionString.Parse(ConnectionString.Format(new ConnectionInfo(server.Host ?? "", server.Port, server.Pin ?? "", server.Name)));
                    ok = info.Host == server.Host && info.Pin == server.Pin;
                }
                catch (ArgumentException) { ok = false; }
            }
            if (ok && server.AdminEmail is { } mail && (mail.Length > RemoteRegistration.MaximumEmailLength || !mail.Contains('@') || mail.Any(char.IsWhiteSpace) || mail.Any(char.IsControl)))
                ok = false;
            if (ok && server.ProfileKey is { } key && (key.Length != 32 || !key.All(char.IsAsciiHexDigit))) ok = false;
            if (!ok) { state.Server = null; state.Step = Math.Min(state.Step, 2); reset.Add("2"); }
        }
        if (state.ShortcutPath is { } shortcut && (shortcut.Length > 1024 || !Path.IsPathFullyQualified(shortcut))) state.ShortcutPath = null;
        if (state.EdoRoot is { } edoRoot)
        {
            try { state.EdoRoot = SetupSeed.NormalizeEdoRoot(edoRoot); }
            catch (ArgumentException) { state.EdoRoot = null; }
        }
        return reset.Count == 0 ? null : UiText.Tr("В файле настройки неверные данные шагов {0}; эти шаги начаты заново.", "The setup file has bad values for steps {0}; those steps start over.", string.Join(", ", reset));
    }

    /// <summary>Atomic write: a temporary file in the same folder, then a replace.</summary>
    public void Save(SetupStateFile state)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var temporary = Path.Combine(Directory, FileName + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state, Options));
            File.Move(temporary, FilePath, true);
        }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } }
    }
}

/// <summary>Step 1: where the game executable of a chosen folder is. A fixed list of places, never a recursive search.</summary>
public static class GameFolders
{
    public const string Executable = "EliteDangerous64.exe";
    /// <summary>Relative places checked in order: the folder itself, then the Odyssey product folder of a store install.</summary>
    public static readonly string[] Places = [Executable, Path.Combine("Products", "elite-dangerous-odyssey-64", Executable)];

    /// <summary>A typed folder or exe path: absolute, local (no UNC, no device path), no control characters. Throws <see cref="ArgumentException"/>.</summary>
    public static string NormalizeChosen(string? folder)
    {
        var text = folder?.Trim().Trim('"') ?? "";
        if (text.Length is 0 or > 1024 || !Path.IsPathFullyQualified(text) || text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal)
            || text.Any(char.IsControl))
            throw new ArgumentException(UiText.Tr("Укажите полный локальный путь к папке игры.", "Enter the full local path of the game folder."));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
    }

    /// <summary>The executable of a normalized folder (or the exe itself), or null when none of <see cref="Places"/> has it.
    /// Throws <see cref="IOException"/> for a path through a reparse point (junction or symbolic link).</summary>
    public static string? Find(string chosen)
    {
        string? found = null;
        if (chosen.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            found = File.Exists(chosen) && Path.GetFileName(chosen).Equals(Executable, StringComparison.OrdinalIgnoreCase) ? chosen : null;
        else if (System.IO.Directory.Exists(chosen))
            found = Places.Select(place => Path.Combine(chosen, place)).FirstOrDefault(File.Exists);
        if (found is null) return null;
        for (var current = Path.GetFullPath(found); current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(UiText.Tr("Путь через ссылку или точку соединения не поддерживается: {0}", "A path through a link or junction is not supported: {0}", current));
        return found;
    }
}
