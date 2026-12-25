using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

/// <summary>Launcher-only state beside profiles.json. Never holds a password or a token.</summary>
public sealed class LauncherStateFile
{
    public int Schema { get; set; } = 1;
    public string? Selected { get; set; }
    /// <summary>SHA-256 of the profiles.json this launcher wrote last; a different file on disk was written by someone else (an old shortcut).</summary>
    public string? LastSavedSha256 { get; set; }
    /// <summary>Merged source files (full path → SHA-256): the same content is not merged twice, so a deleted profile stays deleted.</summary>
    public Dictionary<string, string> MigratedSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>SHA-256 of the canonical JSON of every profile merged from a source file, before any rename: a source that changed or
    /// was renamed never brings back a profile that was merged once (and maybe deleted or renamed since).</summary>
    public HashSet<string> MergedIdentities { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Identities of profiles deleted in the launcher, and the pre-edit identity of edited ones (oldest first, at most
    /// <see cref="ProfileRepository.MaximumTombstones"/>): no merge (an old shortcut's rewrite, a source file) brings them back.</summary>
    public List<string> DeletedIdentities { get; set; } = [];
    /// <summary>Per server account (<see cref="ServerKey"/>): the account id and the last known commander summary.</summary>
    public Dictionary<string, ServerRecord> Servers { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Per profile name: the personal terminal's on/off and appearance. Kept here, not in profiles.json, so older launchers
    /// (which reject unknown profile fields) can still read the profile list.</summary>
    public Dictionary<string, DangerouslyOffline.OnlineClient.TerminalSettings> Terminals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>EDO's interface language (the launcher UI, the personal terminal and the server's terminal texts): ru, en, lt or et; null = auto
    /// (the launcher in Russian, the terminal following the game's language, as before the setting existed). Global, not per profile: one
    /// window, one pilot, and profiles.json and the profile identities stay unchanged.</summary>
    public string? UiLanguage { get; set; }
    /// <summary>Per profile name: the official journals folder the player chose for the save gate (absent = the Windows Saved Games
    /// known folder). Kept here, not in profiles.json, for the same reason as <see cref="Terminals"/>.</summary>
    public Dictionary<string, string> PilotSaveFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ServerRecord
{
    public string? AccountId { get; set; }
    public CommanderSummary? Summary { get; set; }
}

public sealed record MergeReport(int Added, int Duplicates, int Renamed, int Overflow);
/// <summary>Profiles a merge could not add because of the 64-profile limit.</summary>
public sealed record MergeOverflow(IReadOnlyList<string> Names, string? Backup);
public sealed record OpenReport(IReadOnlyList<string> Notes, string? LoadError, int Added);

public static class ProfileMerge
{
    public const int MaximumProfiles = 64;

    /// <summary>
    /// Adds <paramref name="incoming"/> to <paramref name="current"/>: an exact duplicate (canonical JSON) is skipped, a different profile
    /// with a taken name is renamed "Name (2)", "Name (3)"..., and nothing is added beyond <see cref="MaximumProfiles"/>.
    /// </summary>
    public static List<LaunchProfile> Merge(IReadOnlyList<LaunchProfile> current, IEnumerable<LaunchProfile> incoming, out MergeReport report)
        => Merge(current, incoming, out report, out _);

    public static List<LaunchProfile> Merge(IReadOnlyList<LaunchProfile> current, IEnumerable<LaunchProfile> incoming, out MergeReport report,
        out IReadOnlyList<string> dropped) => Merge(current, incoming, out report, out dropped, out _);

    /// <param name="renamed">Every incoming profile added under a new name: (the name it came with, the name it got).</param>
    public static List<LaunchProfile> Merge(IReadOnlyList<LaunchProfile> current, IEnumerable<LaunchProfile> incoming, out MergeReport report,
        out IReadOnlyList<string> dropped, out IReadOnlyList<(string From, string To)> renamed)
    {
        var renames = new List<(string From, string To)>();
        var droppedNames = new List<string>();
        var list = current.ToList();
        var keys = list.Select(Canonical).ToHashSet(StringComparer.Ordinal);
        int added = 0, duplicates = 0, renamedCount = 0, overflow = 0;
        foreach (var profile in incoming)
        {
            if (keys.Contains(Canonical(profile))) { duplicates++; continue; }
            if (list.Count >= MaximumProfiles) { overflow++; droppedNames.Add(profile.Name); continue; }
            var next = profile;
            if (list.Any(p => SameName(p.Name, profile.Name))) { next = profile with { Name = UniqueName(list, profile.Name) }; renamedCount++; renames.Add((profile.Name, next.Name)); }
            keys.Add(Canonical(profile)); keys.Add(Canonical(next));
            list.Add(next); added++;
        }
        report = new(added, duplicates, renamedCount, overflow);
        dropped = droppedNames;
        renamed = renames;
        return list;
    }

    public static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string UniqueName(IEnumerable<LaunchProfile> taken, string name)
    {
        var names = taken.Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stem = name.Trim();
        if (!names.Contains(stem)) return stem;
        for (var i = 2; ; i++) { var candidate = stem + " (" + i + ")"; if (!names.Contains(candidate)) return candidate; }
    }

    /// <summary>Serialized profile with object members sorted, so equal profiles compare equal whatever their dictionary order.</summary>
    public static string Canonical(LaunchProfile profile) => Sort(JsonSerializer.SerializeToNode(profile, ProfileStore.Options))?.ToJsonString() ?? "null";

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sort(p.Value?.DeepClone())))),
        JsonArray a => new JsonArray(a.Select(v => Sort(v?.DeepClone())).ToArray()),
        _ => node?.DeepClone()
    };
}

/// <summary>
/// profiles.json plus launcher-state.json in one profile directory: load with the external-overwrite guard and the one-time merge of
/// the old shortcut profile files, timestamped backups, corrupt-file handling, and the create/edit/duplicate/delete operations.
/// </summary>
public sealed class ProfileRepository
{
    public const string ProfilesFile = "profiles.json", StateFile = "launcher-state.json", MirrorFile = "profiles.last-saved.json",
        PreRemoteFile = "profiles.json.pre-remote", BackupFolder = "backups";
    /// <summary>Backups kept per reason; "corrupt" copies are never deleted automatically.</summary>
    public const int KeptBackups = 20;
    public const int MaximumTombstones = 512;
    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private List<LaunchProfile> profiles = [];

    public ProfileRepository(string directory, TimeProvider? clock = null)
    {
        Directory = Path.GetFullPath(directory); this.clock = clock ?? TimeProvider.System;
    }

    public string Directory { get; }
    public string ProfilesPath => Path.Combine(Directory, ProfilesFile);
    public string StatePath => Path.Combine(Directory, StateFile);
    public string BackupDirectory => Path.Combine(Directory, BackupFolder);
    public LauncherStateFile State { get; private set; } = new();
    /// <summary>Set when profiles.json could not be read; cleared by the next explicit save.</summary>
    public string? LoadError { get; private set; }
    /// <summary>Set when a merge dropped profiles at the 64-profile limit: their names and the backup that still holds them.</summary>
    public MergeOverflow? Overflow { get; private set; }
    public IReadOnlyList<LaunchProfile> Profiles { get { lock (sync) return profiles.Select(Hydrate).ToArray(); } }

    /// <summary>The profile with its launcher-state values filled in (<see cref="LaunchProfile.PilotSaveFolder"/>); a value carried by the
    /// caller is never trusted.</summary>
    private LaunchProfile Hydrate(LaunchProfile profile)
        => profile with { PilotSaveFolder = State.PilotSaveFolders.TryGetValue(profile.Name, out var folder) ? folder : null };

    /// <summary>Per-profile launcher state (terminal, journals folder) follows a rename; <paramref name="copy"/> keeps the old entry too.</summary>
    private void MoveProfileState(string from, string to, bool copy = false)
    {
        if (string.Equals(from, to, StringComparison.Ordinal)) return;
        var changed = false;
        if (State.Terminals.TryGetValue(from, out var terminal)) { if (!copy) State.Terminals.Remove(from); State.Terminals[to] = terminal; changed = true; }
        if (State.PilotSaveFolders.TryGetValue(from, out var folder)) { if (!copy) State.PilotSaveFolders.Remove(from); State.PilotSaveFolders[to] = folder; changed = true; }
        if (changed) SaveState();
    }

    /// <summary>A merged profile renamed "Name (2)" is the same profile edited elsewhere (an old shortcut, the WPF window): it gets a copy
    /// of the per-profile state (terminal, journals folder) of the name it came with; the profile that keeps the name keeps its own.</summary>
    private void CopyRenamedState(IReadOnlyList<(string From, string To)> renames)
    {
        foreach (var (from, to) in renames)
        {
            if (State.Terminals.TryGetValue(from, out var terminal)) State.Terminals[to] = terminal;
            if (State.PilotSaveFolders.TryGetValue(from, out var folder)) State.PilotSaveFolders[to] = folder;
        }
    }

    /// <summary>Per-profile state of names no profile has any more is dropped, so a later profile of that name never inherits it.</summary>
    private void PruneProfileState()
    {
        var names = profiles.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in State.Terminals.Keys.Where(k => !names.Contains(k)).ToArray()) State.Terminals.Remove(name);
        foreach (var name in State.PilotSaveFolders.Keys.Where(k => !names.Contains(k)).ToArray()) State.PilotSaveFolders.Remove(name);
    }

    /// <summary>The journals folder saved for <paramref name="name"/> in a profiles folder's launcher-state.json, read without opening the
    /// repository (the WPF window, which keeps profiles.json itself). Null when none is saved or the file cannot be read.</summary>
    public static string? PeekPilotSaveFolder(string directory, string name)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(directory), StateFile);
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            var folders = JsonSerializer.Deserialize<LauncherStateFile>(File.ReadAllBytes(path), StateJson)?.PilotSaveFolders;
            return folders is null ? null : new Dictionary<string, string>(folders, StringComparer.OrdinalIgnoreCase).GetValueOrDefault(name.Trim());
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    /// <summary>Saves the journals folder of <paramref name="name"/> into a profiles folder's launcher-state.json without opening the repository
    /// (the WPF window). Every other member of the file is kept; an unreadable file is refused rather than replaced.</summary>
    public static void WritePilotSaveFolder(string directory, string name, string? folder)
    {
        var full = Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(full);
        var path = Path.Combine(full, StateFile);
        var state = new LauncherStateFile();
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("launcher-state.json is too large.");
            state = JsonSerializer.Deserialize<LauncherStateFile>(File.ReadAllBytes(path), StateJson) ?? throw new InvalidDataException("launcher-state.json is empty.");
        }
        var folders = new Dictionary<string, string>(state.PilotSaveFolders ?? [], StringComparer.OrdinalIgnoreCase);
        if (folder is null) folders.Remove(name.Trim()); else folders[name.Trim()] = folder;
        state.PilotSaveFolders = folders;
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(state, StateJson));
    }

    /// <summary>Remembers the journals folder for this profile (null = back to the default folder). The caller validates the path.</summary>
    public void SetPilotSaveFolder(string name, string? folder)
    {
        lock (sync)
        {
            var key = profiles[IndexOf(name)].Name;
            if (folder is null) State.PilotSaveFolders.Remove(key); else State.PilotSaveFolders[key] = folder;
            SaveState();
        }
    }

    /// <summary>Gives <paramref name="folder"/> to the profile only when it has no journals folder of its own, as one step under the
    /// repository lock: a folder the player sets at the same moment is never overwritten. False when the profile already has a folder or
    /// no longer exists (deleted meanwhile). The caller validates the path.</summary>
    public bool FillPilotSaveFolder(string name, string folder)
    {
        lock (sync)
        {
            var index = profiles.FindIndex(p => ProfileMerge.SameName(p.Name, name));
            if (index < 0) return false;
            var key = profiles[index].Name;
            if (State.PilotSaveFolders.TryGetValue(key, out var current) && !string.IsNullOrWhiteSpace(current)) return false;
            State.PilotSaveFolders[key] = folder;
            SaveState();
            return true;
        }
    }

    public OpenReport Open(IEnumerable<string>? mergeSources = null)
    {
        lock (sync)
        {
            var notes = new List<string>();
            unread = StatePath;
            System.IO.Directory.CreateDirectory(Directory);
            State = ReadState(notes);
            LoadError = null; Overflow = null;
            List<LaunchProfile>? onDisk = null; string? diskHash = null; var corrupt = false;
            if (File.Exists(ProfilesPath))
            {
                try { diskHash = Sha(ReadSettled(ProfilesPath)); onDisk = ProfileStore.Load(ProfilesPath).ToList(); }
                catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    corrupt = true;
                    string copy;
                    try { copy = ExistingBackup(ProfilesPath, "corrupt") ?? Backup(ProfilesPath, "corrupt"); }
                    catch (Exception backup) when (backup is IOException or UnauthorizedAccessException) { copy = UiText.Tr("не создана ({0})", "not created ({0})", backup.Message); }
                    LoadError = UiText.Tr("Файл профилей повреждён и не прочитан ({0}). Его копия: {1}. Показана последняя сохранённая версия; файл перезапишется только когда вы сохраните профиль.",
                        "The profiles file is damaged and was not read ({0}). Its copy: {1}. The last saved version is shown; the file is overwritten only when you save a profile.",
                        error.Message, copy);
                }
            }
            var changed = false;
            List<LaunchProfile> list;
            if (corrupt) list = ReadMirror(null) ?? TryLoad(ProfilesPath + ".previous") ?? [];
            else if (onDisk is null)
            {
                list = State.LastSavedSha256 is { } saved ? ReadMirror(saved) ?? [] : [];
                if (list.Count > 0) { changed = true; notes.Add(UiText.Tr("profiles.json не найден; восстановлена последняя сохранённая версия.", "profiles.json not found; the last saved version was restored.")); }
            }
            else if (State.LastSavedSha256 is { } last && last != diskHash && ReadMirror(last) is { } mirror)
            {
                // An old desktop shortcut (or another tool) replaced the file: keep the launcher's list and add what is new.
                var copy = Backup(ProfilesPath, "external");
                list = ProfileMerge.Merge(mirror, onDisk.Where(NotDeleted), out var external, out var droppedExternal, out var externalRenames);
                CopyRenamedState(externalRenames);
                NoteOverflow(droppedExternal, copy);
                changed = true;
                notes.Add(UiText.Tr("profiles.json был заменён снаружи; профили объединены (новых: {0}).", "profiles.json was replaced from outside; the profiles were merged (new: {0}).", external.Added));
            }
            else list = onDisk;

            var added = 0;
            foreach (var source in new[] { Path.Combine(Directory, PreRemoteFile) }.Concat(mergeSources ?? [])
                         .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(source)) continue;
                string hash;
                try { hash = Sha(File.ReadAllBytes(source)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { notes.Add(UiText.Tr("Не прочитан {0}: {1}", "Could not read {0}: {1}", source, error.Message)); continue; }
                if (State.MigratedSources.TryGetValue(source, out var known) && known == hash) continue;
                var incoming = TryLoad(source, notes);
                if (incoming is null) continue;
                var fresh = incoming.Where(p => !State.MergedIdentities.Contains(Identity(p)) && NotDeleted(p)).ToList();
                list = ProfileMerge.Merge(list, fresh, out var report, out var droppedSource, out var sourceRenames);
                CopyRenamedState(sourceRenames);
                NoteOverflow(droppedSource, source);
                report = report with { Duplicates = report.Duplicates + incoming.Count - fresh.Count };
                if (!corrupt) // with a corrupt file nothing is saved yet: merge again next time
                {
                    State.MigratedSources[source] = hash;
                    foreach (var profile in incoming) State.MergedIdentities.Add(Identity(profile));
                }
                added += report.Added;
                if (report.Added > 0) changed = true;
                notes.Add(UiText.Tr("Объединён {0}: новых {1}, уже были {2}", "Merged {0}: {1} new, {2} already present", Path.GetFileName(source), report.Added, report.Duplicates)
                    + (report.Renamed > 0 ? UiText.Tr(", переименовано {0}", ", {0} renamed", report.Renamed) : "")
                    + (report.Overflow > 0 ? UiText.Tr(", не поместилось {0}", ", {0} did not fit", report.Overflow) : "") + ".");
            }
            profiles = list;
            unread = null;
            if (!corrupt) PruneProfileState();
            MigrateServerKeys();
            if (changed && !corrupt)
            {
                if (File.Exists(ProfilesPath)) Backup(ProfilesPath, "pre-merge");
                SaveCore();
            }
            else
            {
                if (!corrupt && onDisk is not null && State.LastSavedSha256 != diskHash && (State.LastSavedSha256 is null || ReadMirror(State.LastSavedSha256) is null))
                {
                    State.LastSavedSha256 = diskHash; WriteAtomic(Path.Combine(Directory, MirrorFile), File.ReadAllBytes(ProfilesPath));
                }
                SaveState();
            }
            return new(notes, LoadError, added);
        }
    }

    public LaunchProfile Add(LaunchProfile profile)
    {
        lock (sync)
        {
            var next = Normalize(profile);
            if (profiles.Any(p => ProfileMerge.SameName(p.Name, next.Name))) throw new InvalidDataException(UiText.Tr("Профиль с таким именем уже есть.", "A profile with this name already exists."));
            if (profiles.Count >= ProfileMerge.MaximumProfiles) throw new InvalidDataException(UiText.Tr("Можно хранить не больше 64 профилей.", "You can keep at most 64 profiles."));
            State.DeletedIdentities.Remove(Identity(next)); // re-created on purpose
            Commit([.. profiles, next]);
            return next;
        }
    }

    public LaunchProfile Update(string name, LaunchProfile profile) => Update(name, profile, out _);

    /// <summary>Changes part of a profile: read, change and save under one lock, so an edit saved in between is not lost.</summary>
    public LaunchProfile Edit(string name, Func<LaunchProfile, LaunchProfile> change) { lock (sync) return Update(name, change(Get(name))); }

    private bool NotDeleted(LaunchProfile profile) => !State.DeletedIdentities.Contains(Identity(profile));

    /// <summary>Remembers <paramref name="gone"/> as deleted (bounded, oldest dropped first); <paramref name="kept"/> is un-deleted.</summary>
    private void Tombstone(LaunchProfile gone, LaunchProfile? kept)
    {
        var identity = Identity(gone);
        if (kept is not null && Identity(kept) == identity) return;
        State.DeletedIdentities.Remove(identity);
        State.DeletedIdentities.Add(identity);
        if (kept is not null) State.DeletedIdentities.Remove(Identity(kept));
        if (State.DeletedIdentities.Count > MaximumTombstones) State.DeletedIdentities.RemoveRange(0, State.DeletedIdentities.Count - MaximumTombstones);
    }

    /// <summary>An edit that changes the server key (a new certificate pin, say) takes the cached card and account id along.</summary>
    private void CarryServerRecord(LaunchProfile old, LaunchProfile next)
    {
        if (ServerKey.For(old) is { } from && ServerKey.For(next) is { } to && from != to && !State.Servers.ContainsKey(to)
            && ServerKey.Legacy(old) == ServerKey.Legacy(next) && State.Servers.TryGetValue(from, out var record))
            State.Servers[to] = new ServerRecord { AccountId = record.AccountId, Summary = record.Summary };
    }

    private void NoteOverflow(IReadOnlyList<string> dropped, string? backup)
    {
        if (dropped.Count == 0) return;
        Overflow = new([.. Overflow?.Names ?? [], .. dropped], backup ?? Overflow?.Backup);
    }

    /// <summary>Plain notice (<see cref="UiText"/> language) for <see cref="Overflow"/>, or null.</summary>
    public string? OverflowNotice => Overflow is { } o
        ? UiText.Tr("Не поместились (лимит 64 профиля): {0}.", "Did not fit (limit 64 profiles): {0}.", string.Join(", ", o.Names))
            + (o.Backup is null ? "" : UiText.Tr(" Они остались в {0}.", " They remain in {0}.", o.Backup))
        : null;

    /// <summary>Saves an edited profile; <paramref name="orphanedKeys"/> are the old server keys (and their legacy forms) no profile uses
    /// any more after the edit, so their saved password can be forgotten.</summary>
    public LaunchProfile Update(string name, LaunchProfile profile, out IReadOnlyList<string> orphanedKeys)
    {
        lock (sync)
        {
            var index = IndexOf(name);
            var next = Normalize(profile);
            if (profiles.Where((_, i) => i != index).Any(p => ProfileMerge.SameName(p.Name, next.Name))) throw new InvalidDataException(UiText.Tr("Профиль с таким именем уже есть.", "A profile with this name already exists."));
            var old = profiles[index];
            var list = profiles.ToList(); list[index] = next;
            if (State.Selected is { } selected && ProfileMerge.SameName(selected, name)) State.Selected = next.Name;
            Tombstone(old, next);
            CarryServerRecord(old, next);
            Commit(list, old);
            MoveProfileState(old.Name, next.Name);
            orphanedKeys = Orphaned(old);
            return Hydrate(next);
        }
    }

    /// <summary>
    /// Sets the game language of <paramref name="name"/> and of every other profile of the same pilot (<see cref="PilotKey"/>: the same
    /// account e-mail, on any server), so RU/EN is one setting of the pilot rather than a reason for a second profile. Only
    /// <c>gameLanguage</c> changes: names, server keys, saved passwords, cached cards and terminal settings stay. Returns the names changed.
    /// </summary>
    public IReadOnlyList<string> SetLanguage(string name, string language)
    {
        lock (sync)
        {
            var code = language ?? "";
            if (!DangerouslyOffline.Client.GameLanguage.IsValid(code)) throw new InvalidDataException(UiText.Tr("Неизвестный язык игры: {0}.", "Unknown game language: {0}.", code));
            var target = profiles[IndexOf(name)];
            var list = profiles.ToList();
            var changed = new List<string>();
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (!ReferenceEquals(p, target) && !PilotKey.Same(p, target)) continue;
                if (string.Equals(p.GameLanguage, code, StringComparison.Ordinal)) continue;
                var next = p with { GameLanguage = code };
                Tombstone(p, next);
                list[i] = next; changed.Add(next.Name);
            }
            if (changed.Count > 0) Commit(list);
            return changed;
        }
    }

    /// <summary>
    /// An upgrade in place (owner 2026-12-06: an update keeps all progress): EDO Setup carries the profiles folder from the previous
    /// launcher package into the new one, so its profiles still name the previous package's client folder
    /// (<c>&lt;Launcher&gt;\edo-launcher-&lt;old&gt;\client</c>), which Setup then moves to its backup. Every server profile whose build folder is the
    /// client folder of a sibling <c>edo-launcher-*</c> package (same parent folder as this package) is repointed to
    /// <paramref name="packageClient"/>, this package's own client folder. Only the build folder changes; any other build folder (a
    /// folder elsewhere) and a profile of the old type without a server are left alone. Nothing is written while profiles.json could not be read.
    /// Returns the names changed.
    /// </summary>
    public IReadOnlyList<string> AdoptPackageClient(string packageClient)
    {
        lock (sync)
        {
            if (LoadError is not null) return [];
            var own = FullOrNull(packageClient);
            var launcherRoot = own is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(own));
            if (own is null || string.IsNullOrEmpty(launcherRoot)) return [];
            var list = profiles.ToList();
            var changed = new List<string>();
            for (var i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p.RemoteSolo is null) continue;
                if (FullOrNull(p.BuildDirectory) is not { } build || string.Equals(build, own, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(Path.GetFileName(build), "client", StringComparison.OrdinalIgnoreCase)) continue;
                var package = Path.GetDirectoryName(build);
                if (string.IsNullOrEmpty(package) || !Path.GetFileName(package).StartsWith("edo-launcher-", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetDirectoryName(package), launcherRoot, StringComparison.OrdinalIgnoreCase)) continue;
                var next = p with { BuildDirectory = own };
                Tombstone(p, next);
                list[i] = next; changed.Add(next.Name);
            }
            if (changed.Count > 0) Commit(list);
            return changed;
        }

        static string? FullOrNull(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Replace('/', '\\'))); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        }
    }

    /// <summary>
    /// The profile created by a registration: replaces the profile of the same server address and e-mail, else appends (a taken name
    /// gets " (2)"), then selects it. Returns the saved profile.
    /// </summary>
    public LaunchProfile Upsert(LaunchProfile profile)
    {
        lock (sync)
        {
            var next = Normalize(profile);
            var index = profiles.FindIndex(p => p.RemoteSolo is { } r && next.RemoteSolo is { } n
                && string.Equals(r.Address, n.Address, StringComparison.OrdinalIgnoreCase) && string.Equals(r.Email, n.Email, StringComparison.OrdinalIgnoreCase));
            var others = profiles.Where((_, i) => i != index).ToList();
            next = next with { Name = ProfileMerge.UniqueName(others, next.Name) };
            var list = profiles.ToList();
            if (index >= 0) list[index] = next;
            else
            {
                if (list.Count >= ProfileMerge.MaximumProfiles) throw new InvalidDataException(UiText.Tr("Можно хранить не больше 64 профилей.", "You can keep at most 64 profiles."));
                list.Add(next);
            }
            State.Selected = next.Name;
            State.DeletedIdentities.Remove(Identity(next));
            var replacedName = index >= 0 ? profiles[index].Name : null;
            Commit(list, index >= 0 ? profiles[index] : null);
            if (replacedName is not null) MoveProfileState(replacedName, next.Name);
            return Hydrate(next);
        }
    }

    public LaunchProfile Duplicate(string name)
    {
        lock (sync)
        {
            var source = profiles[IndexOf(name)];
            if (profiles.Count >= ProfileMerge.MaximumProfiles) throw new InvalidDataException(UiText.Tr("Можно хранить не больше 64 профилей.", "You can keep at most 64 profiles."));
            var copy = source with { Name = ProfileMerge.UniqueName(profiles, source.Name.Trim() + UiText.Tr(" (копия)", " (copy)")) };
            Commit([.. profiles, copy]);
            MoveProfileState(source.Name, copy.Name, copy: true);
            return Hydrate(copy);
        }
    }

    /// <summary>The profile to fall back to: the first with a server, else the first of the old type (which can no longer be started).</summary>
    public static LaunchProfile? FirstUsable(IReadOnlyList<LaunchProfile> list) => list.FirstOrDefault(p => p.RemoteSolo is not null) ?? list.FirstOrDefault();

    public void Delete(string name) => Delete(name, out _);

    /// <summary>Deletes a profile; <paramref name="orphanedKeys"/> as in <see cref="Update(string, LaunchProfile, out IReadOnlyList{string})"/>.</summary>
    public void Delete(string name, out IReadOnlyList<string> orphanedKeys)
    {
        lock (sync)
        {
            var index = IndexOf(name); var removed = profiles[index];
            var list = profiles.ToList(); list.RemoveAt(index);
            Tombstone(removed, null);
            if (State.Selected is { } selected && ProfileMerge.SameName(selected, name)) State.Selected = FirstUsable(list)?.Name;
            Commit(list, removed);
            if (State.Terminals.Remove(removed.Name) | State.PilotSaveFolders.Remove(removed.Name)) SaveState();
            orphanedKeys = Orphaned(removed);
        }
    }

    /// <summary>Server keys of <paramref name="gone"/> that no remaining profile uses (current and legacy forms).</summary>
    private IReadOnlyList<string> Orphaned(LaunchProfile gone)
    {
        if (GeneratedPilot.Is(gone.RemoteSolo?.Email)) return [];   // its password exists nowhere else
        var used = profiles.SelectMany(p => new[] { ServerKey.For(p), ServerKey.Legacy(p) }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return new[] { ServerKey.For(gone), ServerKey.Legacy(gone) }.OfType<string>().Distinct().Where(key => !used.Contains(key)).ToArray();
    }

    /// <summary>Cached cards and account ids saved under a legacy key are copied to the current key (nothing is lost on upgrade).</summary>
    private void MigrateServerKeys()
    {
        foreach (var profile in profiles)
            if (ServerKey.For(profile) is { } key && ServerKey.Legacy(profile) is { } legacy && !State.Servers.ContainsKey(key)
                && State.Servers.TryGetValue(legacy, out var record))
                State.Servers[key] = new ServerRecord { AccountId = record.AccountId, Summary = record.Summary };
    }

    public static string Identity(LaunchProfile profile) => Sha(System.Text.Encoding.UTF8.GetBytes(ProfileMerge.Canonical(profile)));

    public void Select(string name)
    {
        lock (sync) { State.Selected = profiles[IndexOf(name)].Name; SaveState(); }
    }

    /// <summary>EDO's interface language: en, ru, or null/""/"auto" for auto (<see cref="LauncherStateFile.UiLanguage"/>). Only the offered languages
    /// (<see cref="DangerouslyOffline.OnlineClient.TerminalSettings.OfferedUiLanguages"/>) are accepted: lt, et and lv are refused like an unknown code.</summary>
    public void SetUiLanguage(string? code)
    {
        var value = code is null or "" or "auto" ? null
            : DangerouslyOffline.OnlineClient.TerminalSettings.IsOfferedUiLanguage(code) ? code : throw new InvalidDataException(UiText.Tr("Неизвестный язык интерфейса: {0}.", "Unknown interface language: {0}.", code));
        lock (sync) { State.UiLanguage = value; SaveState(); }
    }
    /// <summary>The stored interface language when it is an offered one, else null (auto): a stale lt, et or lv from an older launcher reads as auto
    /// (the file is not rewritten until the player chooses again).</summary>
    public string? UiLanguage { get { lock (sync) return DangerouslyOffline.OnlineClient.TerminalSettings.IsOfferedUiLanguage(State.UiLanguage) ? State.UiLanguage : null; } }

    public LaunchProfile Get(string name) { lock (sync) return Hydrate(profiles[IndexOf(name)]); }

    /// <summary>The profile's terminal settings (the defaults when none were saved: on, «Как в игре», 0.94, 1.15).</summary>
    public DangerouslyOffline.OnlineClient.TerminalSettings Terminal(string name)
    { lock (sync) return State.Terminals.TryGetValue(name, out var settings) ? settings : new(); }

    public void SetTerminal(string name, DangerouslyOffline.OnlineClient.TerminalSettings settings)
    {
        lock (sync) { State.Terminals[profiles[IndexOf(name)].Name] = settings.Clamped(); SaveState(); }
    }

    public ServerRecord? Server(string? serverKey) { lock (sync) return serverKey is not null && State.Servers.TryGetValue(serverKey, out var record) ? record : null; }

    /// <summary>Caches the last summary (and the account id) of one server account.</summary>
    public void Remember(string serverKey, CommanderSummary summary)
    {
        lock (sync)
        {
            if (!State.Servers.TryGetValue(serverKey, out var record)) State.Servers[serverKey] = record = new();
            record.Summary = summary;
            if (summary.AccountId is { } account) record.AccountId = account;
            SaveState();
        }
    }

    private int IndexOf(string name)
    {
        var index = profiles.FindIndex(p => ProfileMerge.SameName(p.Name, name));
        return index >= 0 ? index : throw new KeyNotFoundException(UiText.Tr("Профиль «{0}» не найден.", "Profile “{0}” not found.", name));
    }

    private static LaunchProfile Normalize(LaunchProfile profile)
    {
        var name = (profile.Name ?? "").Trim();
        if (name.Length is 0 or > 80) throw new InvalidDataException(UiText.Tr("Имя профиля обязательно (до 80 символов).", "A profile name is required (up to 80 characters)."));
        if (name.All(c => c == '.' || char.IsWhiteSpace(c)) || name.Any(char.IsControl))
            throw new InvalidDataException(UiText.Tr("Имя профиля не может состоять только из точек и не может содержать управляющие символы.", "A profile name cannot consist only of dots or contain control characters."));
        var next = profile with
        {
            Name = name,
            RemoteSolo = profile.RemoteSolo is { } r ? r with { Address = r.Address.Trim(), Email = r.Email.Trim(),
                CertificateSha256 = new string(r.CertificateSha256.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant() } : null
        };
        if (!ProfileStore.IsValid(next)) throw new InvalidDataException(UiText.Tr("В профиле есть недопустимое значение (режим инженеров, ранг или язык).", "The profile has an invalid value (engineer mode, rank or language)."));
        return next;
    }

    /// <summary>
    /// Saves <paramref name="list"/>. When profiles.json was replaced by someone else since this launcher wrote it (an old desktop
    /// shortcut), that file is backed up and its profiles are merged in first, so they are not overwritten. <paramref name="replaced"/>
    /// (the profile just edited or deleted) is not brought back by that merge.
    /// </summary>
    private void Commit(List<LaunchProfile> list, LaunchProfile? replaced = null)
    {
        if (LoadError is null && State.LastSavedSha256 is { } last && File.Exists(ProfilesPath))
        {
            byte[]? bytes = null;
            try { bytes = File.ReadAllBytes(ProfilesPath); } catch (IOException) { }
            if (bytes is null || Sha(bytes) != last)
            {
                // Changed (or unreadable) since this launcher wrote it: always keep a copy before overwriting, parseable or not.
                var copy = Backup(ProfilesPath, "external");
                if (TryLoad(ProfilesPath) is { } external)
                {
                    var skip = replaced is null ? null : ProfileMerge.Canonical(replaced);
                    list = ProfileMerge.Merge(list, external.Where(p => (skip is null || ProfileMerge.Canonical(p) != skip) && NotDeleted(p)), out _, out var dropped);
                    NoteOverflow(dropped, copy);
                }
            }
        }
        var previous = profiles; profiles = list;
        try { SaveCore(); }
        catch { profiles = previous; throw; }
    }

    private void SaveCore()
    {
        RequireStateRead();
        ProfileStore.Save(ProfilesPath, profiles);
        var bytes = File.ReadAllBytes(ProfilesPath);
        WriteAtomic(Path.Combine(Directory, MirrorFile), bytes);
        State.LastSavedSha256 = Sha(bytes);
        LoadError = null;
        SaveState();
    }

    public void SaveState()
    {
        lock (sync) { RequireStateRead(); WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(State, StateJson)); }
    }

    /// <summary>The file at which the last <see cref="Open"/> failed: what this launcher holds is empty, not the player's, and must not replace
    /// the files. Null once everything was read.</summary>
    private string? unread;

    /// <summary>Throws when nothing can be saved because the last <see cref="Open"/> failed. For a step that must not run without its save.</summary>
    public void RequireStateRead()
    {
        if (unread is { } file) throw new IOException(UiText.Tr("Настройки лаунчера не прочитаны при запуске, поэтому сейчас ничего не сохраняется. Закройте лаунчер и откройте снова. Если не поможет, проверьте файл {0}: у вас должно быть право на чтение, и его не должна держать другая программа.",
            "The launcher settings were not read at start, so nothing is saved now. Close the launcher and open it again. If that does not help, check the file {0}: it must not be read-protected or held by another program.", file));
    }

    /// <summary>Reads a file another program may hold for a moment (a virus scanner, a backup): retries for two seconds, then reports the
    /// original error. A held file is not a damaged one.</summary>
    private byte[] ReadSettled(string path)
    {
        if (unread is not null) unread = path;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
            try { return File.ReadAllBytes(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && waited.ElapsedMilliseconds < 2000) { Thread.Sleep(50); }
    }

    /// <summary>The stored interface language (<see cref="LauncherStateFile.UiLanguage"/>) read without opening the repository, so the texts
    /// <see cref="Open"/> writes (notes, load errors) are already in the chosen language. Null for auto, a missing, unreadable or damaged
    /// file, or a code that is not offered (lt, et, lv, unknown; the caller then uses English); never throws, never writes.</summary>
    public static string? PeekUiLanguage(string directory)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(directory), StateFile);
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            var code = JsonSerializer.Deserialize<LauncherStateFile>(File.ReadAllBytes(path), StateJson)?.UiLanguage;
            return DangerouslyOffline.OnlineClient.TerminalSettings.IsOfferedUiLanguage(code) ? code : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    private LauncherStateFile ReadState(List<string> notes)
    {
        if (!File.Exists(StatePath)) return new();
        try
        {
            if (new FileInfo(StatePath).Length > 4 * 1024 * 1024) throw new InvalidDataException("launcher-state.json is too large.");
            var state = JsonSerializer.Deserialize<LauncherStateFile>(ReadSettled(StatePath), StateJson) ?? new();
            state.MigratedSources = new(state.MigratedSources ?? [], StringComparer.OrdinalIgnoreCase);
            state.Servers = new(state.Servers ?? [], StringComparer.Ordinal);
            state.MergedIdentities = new(state.MergedIdentities ?? [], StringComparer.Ordinal);
            state.DeletedIdentities ??= [];
            state.PilotSaveFolders = new((state.PilotSaveFolders ?? []).Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.OrdinalIgnoreCase);
            state.Terminals = new((state.Terminals ?? []).Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value.Clamped()), StringComparer.OrdinalIgnoreCase);
            return state;
        }
        // Only a damaged file is started over. One that cannot be read (IOException, UnauthorizedAccessException) still holds the player's choices.
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            string copy;
            try { copy = Backup(StatePath, "state-corrupt"); }
            catch (Exception backup) when (backup is IOException or UnauthorizedAccessException) { copy = UiText.Tr("не создана ({0})", "not created ({0})", backup.Message); }
            notes.Add(UiText.Tr("Состояние лаунчера не прочитано и начато заново ({0}; копия: {1}).", "The launcher state could not be read and was started over ({0}; copy: {1}).", error.Message, copy));
            return new();
        }
    }

    private List<LaunchProfile>? ReadMirror(string? expectedHash)
    {
        var mirror = Path.Combine(Directory, MirrorFile);
        if (!File.Exists(mirror)) return null;
        if (expectedHash is not null && Sha(ReadSettled(mirror)) != expectedHash) return null;
        return TryLoad(mirror);
    }

    private static List<LaunchProfile>? TryLoad(string path, List<string>? notes = null)
    {
        try { return File.Exists(path) ? ProfileStore.Load(path).ToList() : null; }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        { notes?.Add(UiText.Tr("Пропущен {0}: {1}", "Skipped {0}: {1}", path, error.Message)); return null; }
    }

    /// <summary>
    /// Copies <paramref name="path"/> to backups/&lt;name&gt;-&lt;utc&gt;-&lt;reason&gt;.json and keeps the newest <see cref="KeptBackups"/> of
    /// that file and reason; copies of a corrupt file are never deleted automatically.
    /// </summary>
    public string Backup(string path, string reason)
    {
        System.IO.Directory.CreateDirectory(BackupDirectory);
        var stem = Path.GetFileNameWithoutExtension(path);
        var target = Path.Combine(BackupDirectory, stem + "-" + clock.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff") + "-" + reason + ".json");
        for (var i = 2; File.Exists(target); i++) target = Path.Combine(BackupDirectory, stem + "-" + clock.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff") + "-" + i + "-" + reason + ".json");
        File.Copy(path, target);
        if (!reason.Contains("corrupt", StringComparison.Ordinal))
            foreach (var old in new DirectoryInfo(BackupDirectory).EnumerateFiles(stem + "-*-" + reason + ".json")
                         .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(KeptBackups))
                try { old.Delete(); } catch (IOException) { }
        return target;
    }

    /// <summary>A backup with this reason and the same content made earlier (a still-corrupt file is not copied on every start).</summary>
    private string? ExistingBackup(string path, string reason)
    {
        if (!System.IO.Directory.Exists(BackupDirectory)) return null;
        string hash;
        try { hash = Sha(File.ReadAllBytes(path)); } catch (IOException) { return null; }
        return new DirectoryInfo(BackupDirectory).EnumerateFiles("*-" + reason + ".json")
            .FirstOrDefault(file => { try { return Sha(File.ReadAllBytes(file.FullName)) == hash; } catch (IOException) { return false; } })?.FullName;
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
