using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

// docs/release/CRASH-REPORT-SPEC.md: detect a crashed game run, then build one scrubbed zip in a user-visible folder. Nothing is uploaded.

/// <summary>One minidump as seen by a snapshot: its path, length and last write time (UTC).</summary>
public sealed record CrashDump(string Path, long Length, DateTime LastWriteUtc);

/// <summary>Path rules of the crash report: a source file is used only below its expected root and only without links on the way.</summary>
internal static class CrashPaths
{
    public static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool Within(string root, string path)
    {
        var r = Full(root); var p = Full(path);
        return p.Length > r.Length && p.StartsWith(r, StringComparison.OrdinalIgnoreCase) && p[r.Length] is '\\' or '/';
    }

    /// <summary>True when <paramref name="path"/> exists below <paramref name="root"/> and neither it, its folders up to the root nor the root is a link.</summary>
    public static bool SafeBelow(string root, string path)
    {
        try
        {
            if (!Within(root, path)) return false;
            var top = Full(root);
            for (var step = Full(path); ; step = Path.GetDirectoryName(step)!)
            {
                if (File.GetAttributes(step).HasFlag(FileAttributes.ReparsePoint)) return false;
                if (string.Equals(step, top, StringComparison.OrdinalIgnoreCase)) return true;
                if (step.Length <= top.Length) return false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}

/// <summary>The game's minidumps below the GameProfiles store (the per-profile LocalAppData\Temp and Temp, both are scanned).</summary>
public static class CrashDumps
{
    public const int MostProfiles = 256, MostDumps = 2000;
    public static readonly string[] Folders =
    [
        Path.Combine("LocalAppData", "Temp", "Frontier Developments", "EliteDangerous", "CrashDumps"),
        Path.Combine("Temp", "Frontier Developments", "EliteDangerous", "CrashDumps")
    ];
    private static readonly Regex ProfileKey = new("^[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Every <c>*.dmp</c> of every game profile now (path → dump). An unreadable store gives an empty snapshot.</summary>
    public static IReadOnlyDictionary<string, CrashDump> Snapshot(string gameProfilesRoot)
    {
        var found = new Dictionary<string, CrashDump>(StringComparer.OrdinalIgnoreCase);
        string root; string[] profiles;
        try
        {
            root = CrashPaths.Full(gameProfilesRoot);
            if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) return found;
            profiles = Directory.EnumerateDirectories(root).Where(d => ProfileKey.IsMatch(Path.GetFileName(d))).Order(StringComparer.OrdinalIgnoreCase).Take(MostProfiles).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return found; }
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var profile in profiles)
            foreach (var relative in Folders)
            {
                var folder = Path.Combine(profile, relative);
                if (!Directory.Exists(folder) || !CrashPaths.SafeBelow(root, folder)) continue;
                try
                {
                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.dmp", options))
                    {
                        if (found.Count >= MostDumps) return found;
                        found[file.FullName] = new(file.FullName, file.Length, file.LastWriteTimeUtc);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        return found;
    }

    /// <summary>The dumps written during the run: a path not in <paramref name="before"/>, or one whose length or write time changed. Newest first.
    /// Never decided by the clock. Without a start snapshot nothing counts as new.</summary>
    public static IReadOnlyList<CrashDump> New(IReadOnlyDictionary<string, CrashDump>? before, IReadOnlyDictionary<string, CrashDump> after)
        => before is null ? [] : after.Values
            .Where(d => !before.TryGetValue(d.Path, out var old) || old.Length != d.Length || old.LastWriteUtc != d.LastWriteUtc)
            .OrderByDescending(d => d.LastWriteUtc).ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The newest dumps of a snapshot (no run recorded: offered unticked).</summary>
    public static IReadOnlyList<CrashDump> Newest(IReadOnlyDictionary<string, CrashDump> snapshot, int count)
        => snapshot.Values.OrderByDescending(d => d.LastWriteUtc).ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase).Take(count).ToArray();
}

/// <summary>The bootstrapper's run folder (<c>offline-game-&lt;32 hex&gt;</c>) and what its logs say about the game's end.</summary>
public static class GameRunLogs
{
    public const string SolutionFile = "DangerouslyOffline.slnx";
    private static readonly Regex RuntimeName = new("^offline-game-[0-9a-f]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InLine = new(@"([A-Za-z]:[\\/][^\r\n""]*?offline-game-[0-9A-Fa-f]{32})", RegexOptions.CultureInvariant);
    private const long MostLogBytes = 64L * 1024 * 1024;

    /// <summary>The run folder named by a bootstrapper stdout line: the started line (<c>…PID=n…&lt;folder&gt;</c>) or the final JSON line (<c>"report"</c>).</summary>
    public static string? RuntimeDirectoryFromLine(string line)
    {
        if (string.IsNullOrEmpty(line) || line.Length > 4096) return null;
        var trimmed = line.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("report", out var report)
                    && report.ValueKind == JsonValueKind.String ? report.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
        if (!LauncherSession.IsStartedLine(line)) return null;
        var match = InLine.Match(line);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// The run folder, accepted only where the bootstrapper of this profile writes it (SafePaths.ArtifactsRoot): a <c>diagnostics</c> folder inside the
    /// profile's build folder, or the <c>artifacts</c> folder of the repository that holds the build folder. Anything else: null.
    /// </summary>
    public static string? Accept(string? candidate, string buildDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(buildDirectory) || !Path.IsPathFullyQualified(candidate)
                || !Path.IsPathFullyQualified(buildDirectory)) return null;
            var full = CrashPaths.Full(candidate);
            if (!RuntimeName.IsMatch(Path.GetFileName(full)) || Path.GetDirectoryName(full) is not { } parent) return null;
            var build = CrashPaths.Full(buildDirectory);
            var name = Path.GetFileName(parent);
            bool expected;
            if (name.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)) expected = CrashPaths.Within(build, parent);
            else if (name.Equals("artifacts", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(parent) is { } repository)
                expected = File.Exists(Path.Combine(repository, SolutionFile)) && (CrashPaths.Within(repository, build) || string.Equals(CrashPaths.Full(repository), build, StringComparison.OrdinalIgnoreCase));
            else expected = false;
            return expected && Directory.Exists(full) && CrashPaths.SafeBelow(parent, full) ? full : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The game process's own exit code (<c>process.exited</c> in <c>logs\bootstrapper.*.jsonl</c>), or null when the run has no such row
    /// (a Stop from the launcher ends the wait before it is written) or the logs cannot be read.</summary>
    public static uint? GameExitCode(string runtimeDirectory)
    {
        uint? code = null;
        try
        {
            var logs = Path.Combine(runtimeDirectory, "logs");
            if (!Directory.Exists(logs)) return null;
            long read = 0;
            foreach (var file in Directory.EnumerateFiles(logs, "bootstrapper.*.jsonl").Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!CrashPaths.SafeBelow(runtimeDirectory, file)) continue;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if ((read += stream.Length) > MostLogBytes) break;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains("\"process.exited\"", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var row = JsonDocument.Parse(line);
                        if (row.RootElement.TryGetProperty("event", out var name) && name.ValueEquals("process.exited")
                            && row.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object
                            && fields.TryGetProperty("exitCode", out var value) && value.ValueKind == JsonValueKind.String
                            && value.GetString() is { } text && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                            && uint.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                            code = parsed;
                    }
                    catch (JsonException) { }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return code;
    }

    /// <summary>The verified game build of the run (<c>launch.json</c> "build", NativeClientBuild), or null.</summary>
    public static string? GameBuild(string runtimeDirectory)
    {
        try
        {
            var receipt = Path.Combine(runtimeDirectory, "launch.json");
            if (!File.Exists(receipt) || new FileInfo(receipt).Length > 64 * 1024 || !CrashPaths.SafeBelow(runtimeDirectory, receipt)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(receipt));
            if (!document.RootElement.TryGetProperty("build", out var build)) return null;
            var text = build.ValueKind switch { JsonValueKind.String => build.GetString(), JsonValueKind.Number => build.GetRawText(), _ => null };
            return text is { Length: > 0 and <= 32 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? text : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }
}

/// <summary>The verdict (spec section 3): a new dump, a game exception code, or a non-zero bootstrapper exit after the game started.</summary>
public static class CrashVerdict
{
    public const string NewDump = "minidump", GameException = "game-exception", BootstrapperExit = "bootstrapper-exit";

    /// <summary>An exit code of the exception / NTSTATUS error range (0xC0000005, 0xC0000409, 0x80000003...). A plain non-zero code alone is not a crash.</summary>
    public static bool IsException(uint code) => code >= 0x80000000;

    public static IReadOnlyList<string> Reasons(bool gameStarted, int? bootstrapperExit, uint? gameExit, int newDumps)
    {
        var reasons = new List<string>();
        if (newDumps > 0) reasons.Add(NewDump);
        if (gameExit is { } code && IsException(code)) reasons.Add(GameException);
        if (gameStarted && bootstrapperExit is { } exit && exit != 0) reasons.Add(BootstrapperExit);
        return reasons;
    }
}

/// <summary>One finished game run of this launcher session (the game had started).</summary>
public sealed record CrashRun
{
    public required string Profile { get; init; }
    public bool Remote { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public bool GameStarted { get; init; } = true;
    public int? BootstrapperExitCode { get; init; }
    public uint? GameExitCode { get; init; }
    /// <summary>The player pressed Stop: a non-zero loader code then means its cleanup failed, not that the game crashed (a dump or a game
    /// exception code still counts).</summary>
    public bool StoppedByPlayer { get; init; }
    public string? GameBuild { get; init; }
    /// <summary>The accepted run folder, or null when the bootstrapper did not name one inside the expected roots.</summary>
    public string? RuntimeDirectory { get; init; }
    /// <summary>The dump snapshot taken at the start (null when it could not be taken: then no dump counts as new).</summary>
    public IReadOnlyDictionary<string, CrashDump>? DumpsBefore { get; init; }
    public IReadOnlyList<CrashDump> NewDumps { get; init; } = [];
    public IReadOnlyList<string> Reasons => CrashVerdict.Reasons(GameStarted, StoppedByPlayer ? null : BootstrapperExitCode, GameExitCode, NewDumps.Count);
    public bool Crashed => Reasons.Count > 0;
    public static string Hex(uint code) => "0x" + code.ToString("X8", CultureInfo.InvariantCulture);
}

public sealed record CrashReportLimits
{
    public int MostDumps { get; init; } = 2;
    public long LargestDump { get; init; } = 256L * 1024 * 1024;
    public long LogTail { get; init; } = 8L * 1024 * 1024;
    public long AllLogs { get; init; } = 48L * 1024 * 1024;
    public int MostLogFiles { get; init; } = 64;
    public long Total { get; init; } = 300L * 1024 * 1024;
}

/// <summary>One file the report would contain. <see cref="Id"/> is opaque: the UI excludes files by id, never by path.</summary>
public sealed record CrashReportItem(string Id, string Kind, string Name, long Bytes, bool Scrubbed, bool Included, string? Note);
/// <summary>A file left out, with a stable <see cref="Code"/> (report.json) and a text for the player.</summary>
public sealed record CrashReportOmission(string Name, string Code, string Text);

/// <summary>What <see cref="CrashReportBuilder.Plan"/> found: the candidate files with their sources (kept here, never handed to the UI).</summary>
public sealed class CrashReportPlan
{
    internal sealed record Source(CrashReportItem Item, string? Path, string? Root, IReadOnlyList<string>? Lines, DateTime? Written);
    internal List<Source> Sources { get; } = [];
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public CrashRun? Run { get; init; }
    public DateTimeOffset At { get; init; }
    public IReadOnlyList<CrashReportItem> Items => Sources.Select(s => s.Item).ToArray();
    public List<CrashReportOmission> Omitted { get; } = [];
    public CrashReportLimits Limits { get; init; } = new();
}

public sealed record CrashReportFile(string Name, string Kind, long Bytes, bool Scrubbed);
public sealed record CrashReportResult(string Path, string Folder, string FileName, long Bytes, IReadOnlyList<CrashReportFile> Files, IReadOnlyList<CrashReportOmission> Omitted);

/// <summary>The facts report.json carries besides the files (no paths, no profile name).</summary>
public sealed record CrashReportFacts(string LauncherLabel, string? LauncherRevision, string Os);

/// <summary>Plans and writes the crash report zip (spec sections 2, 3, 5, 6).</summary>
public static class CrashReportBuilder
{
    public const string Format = "edo-crash-report/1", Dump = "dump", Log = "log", LauncherLog = "launcher";
    private static readonly string[] LogExtensions = [".jsonl", ".log", ".txt", ".json"];

    public static string DumpNote() => UiText.Tr("Двоичный файл: не очищается и может содержать данные из памяти игры. Добавляйте его только при необходимости.",
        "Binary file: it cannot be scrubbed and may contain data from the game's memory. Include it only if needed.");

    /// <param name="dumps">The dumps to offer, newest first: new this run or the newest found without a run. Every dump is opt-in.</param>
    public static CrashReportPlan Plan(CrashRun? run, IReadOnlyList<CrashDump> dumps, string gameProfilesRoot, IReadOnlyList<string> launcherLog,
        DateTimeOffset at, CrashReportLimits? limits = null)
    {
        var plan = new CrashReportPlan { Run = run, At = at, Limits = limits ?? new() };
        var max = plan.Limits;
        plan.Sources.Add(new(new("launcher", LauncherLog, "launcher-log.txt", launcherLog.Sum(l => (long)Encoding.UTF8.GetByteCount(l) + 1), true, true, null),
            null, null, launcherLog, null));

        if (run?.RuntimeDirectory is { } runtime)
        {
            long total = 0; var number = 0;
            foreach (var (path, relative) in RunLogs(runtime))
            {
                var name = "run/" + EntryName(relative);
                long length;
                try { length = new FileInfo(path).Length; } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                var bytes = Math.Min(length, max.LogTail);
                if (number >= max.MostLogFiles || total + bytes > max.AllLogs)
                { plan.Omitted.Add(new(name, "log-limit", UiText.Tr("Превышен лимит журналов", "Log limit reached"))); continue; }
                number++; total += bytes;
                var note = length > max.LogTail ? UiText.Tr("Только последние {0} МБ", "Only the last {0} MB", max.LogTail / (1024 * 1024)) : null;
                plan.Sources.Add(new(new("log-" + number.ToString(CultureInfo.InvariantCulture), Log, name, bytes, true, true, note), path, runtime, null, null));
            }
        }
        else if (run is not null) plan.Omitted.Add(new("run/", "no-run-folder", UiText.Tr("Папка журналов этого запуска не найдена", "The log folder of this run was not found")));

        var offered = 0;
        foreach (var dump in dumps)
        {
            var name = "dumps/" + EntryName(Path.GetFileName(dump.Path));
            if (!CrashPaths.SafeBelow(gameProfilesRoot, dump.Path))
            { plan.Omitted.Add(new(name, "outside-root", UiText.Tr("Файл вне папки профилей игры", "The file is outside the game profiles folder"))); continue; }
            if (dump.Length > max.LargestDump)
            { plan.Omitted.Add(new(name, "too-large", UiText.Tr("Больше {0} МБ", "Larger than {0} MB", max.LargestDump / (1024 * 1024)))); continue; }
            if (offered >= max.MostDumps)
            { plan.Omitted.Add(new(name, "dump-limit", UiText.Tr("Берутся только {0} самых новых дампа", "Only the {0} newest dumps are taken", max.MostDumps))); continue; }
            offered++;
            var id = "dump-" + offered.ToString(CultureInfo.InvariantCulture);
            if (plan.Sources.Any(s => s.Item.Name == name)) name = "dumps/" + offered.ToString(CultureInfo.InvariantCulture) + "-" + EntryName(Path.GetFileName(dump.Path));
            var note = run is null ? UiText.Tr("От более раннего запуска. ", "From an earlier run. ") + DumpNote() : DumpNote();
            plan.Sources.Add(new(new(id, Dump, name, dump.Length, false, false, note), dump.Path, gameProfilesRoot, null, dump.LastWriteUtc));
        }
        return plan;
    }

    /// <summary>The run folder's text files: launch.json and the logs tree (3 levels), links skipped, in name order.</summary>
    private static IEnumerable<(string Path, string Relative)> RunLogs(string runtime)
    {
        var found = new List<(string, string)>();
        try
        {
            var receipt = Path.Combine(runtime, "launch.json");
            if (File.Exists(receipt) && CrashPaths.SafeBelow(runtime, receipt)) found.Add((receipt, "launch.json"));
            var logs = Path.Combine(runtime, "logs");
            if (Directory.Exists(logs) && CrashPaths.SafeBelow(runtime, logs))
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var file in Directory.EnumerateFiles(logs, "*", options).Order(StringComparer.OrdinalIgnoreCase))
                    if (LogExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()) && CrashPaths.SafeBelow(runtime, file))
                        found.Add((file, Path.GetRelativePath(runtime, file)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return found;
    }

    /// <summary>A zip entry name from a relative path: '/' separators, only [A-Za-z0-9._-] per part, no empty or dot parts, at most 160 characters.</summary>
    public static string EntryName(string relative)
    {
        var parts = relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => new string(part.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray()).Trim('.'))
            .Where(part => part.Length > 0).ToArray();
        var name = parts.Length == 0 ? "file" : string.Join('/', parts);
        return name.Length <= 160 ? name : name[^160..].TrimStart('/');
    }

    /// <summary>
    /// Writes the zip into <paramref name="folder"/>: <c>edo-crash-&lt;UTC yyyyMMdd-HHmmss&gt;.zip</c> (a taken name gets -2, -3...). Written as a
    /// hidden .partial file and moved into place only when complete; any failure removes it. <paramref name="included"/> are the item ids the player
    /// left ticked (<see cref="CrashReportItem.Included"/> is only the dialog's default).
    /// </summary>
    public static CrashReportResult Build(CrashReportPlan plan, string folder, IReadOnlyCollection<string> included, CrashScrubber scrubber, CrashReportFacts facts)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) throw new InvalidDataException(UiText.Tr("Папка отчётов не задана.", "The report folder is not set."));
        var target = CrashPaths.Full(folder);
        try { Directory.CreateDirectory(target); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        { throw new InvalidDataException(UiText.Tr("Не удалось создать папку отчётов {0}: {1}", "Could not create the report folder {0}: {1}", target, error.Message), error); }

        // Local preview names are useful to the player but free-form names can themselves be personal.
        // Preserve the known diagnostic names and give everything else an opaque name in the zip, including its manifest.
        static string SharedName(string name, string id)
        {
            if (name is "launcher-log.txt" or "run/launch.json" or "run/" or "run/logs/online-bridge/bridge.log" ||
                Regex.IsMatch(name, @"^run/logs/(?:bootstrapper|runtime|online-bridge|game|launcher)\.[0-9]{4}\.jsonl$") ||
                Regex.IsMatch(name, @"^dumps/(?:[0-9]+-)?[0-9]{8}_[0-9]{6}_MiniDump\.dmp$")) return name;
            return (name.StartsWith("dumps/", StringComparison.Ordinal) ? "dumps/" : "run/logs/") + id + Path.GetExtension(name);
        }
        var chosen = new List<CrashReportPlan.Source>();
        var byPlayer = new List<string>();
        foreach (var source in plan.Sources)
        {
            var name = SharedName(source.Item.Name, source.Item.Id);
            if (included.Contains(source.Item.Id)) chosen.Add(source with { Item = source.Item with { Name = name } });
            else byPlayer.Add(name);
        }
        var omitted = plan.Omitted.Select((item, i) => item with { Name = SharedName(item.Name, "omitted-" + i.ToString(CultureInfo.InvariantCulture)) }).ToList();
        // The whole-report cap: dumps go first, oldest first.
        while (chosen.Sum(s => s.Item.Bytes) > plan.Limits.Total && chosen.LastOrDefault(s => s.Item.Kind == Dump) is { } drop)
        {
            chosen.Remove(drop);
            omitted.Add(new(drop.Item.Name, "total-limit", UiText.Tr("Отчёт превысил бы {0} МБ", "The report would exceed {0} MB", plan.Limits.Total / (1024 * 1024))));
        }

        var partial = Path.Combine(target, ".edo-crash-" + Guid.NewGuid().ToString("N") + ".partial");
        var files = new List<CrashReportFile>();
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try { File.SetAttributes(partial, File.GetAttributes(partial) | FileAttributes.Hidden); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);
                foreach (var source in chosen)
                {
                    var written = source.Item.Kind == Dump ? AddDump(zip, source, plan.Limits) : AddText(zip, source, scrubber, plan.Limits);
                    if (written is null) omitted.Add(new(source.Item.Name, "unreadable", UiText.Tr("Файл не читается или вышел за пределы папки", "The file cannot be read or left its folder")));
                    else files.Add(new(source.Item.Name, source.Item.Kind, written.Value, source.Item.Kind != Dump));
                }
                var report = zip.CreateEntry("report.json", CompressionLevel.Optimal);
                using (var output = report.Open()) WriteReport(output, plan, facts, files, omitted, byPlayer);
            }
            var stamp = plan.At.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            for (var attempt = 1; ; attempt++)
            {
                var name = "edo-crash-" + stamp + (attempt == 1 ? "" : "-" + attempt.ToString(CultureInfo.InvariantCulture)) + ".zip";
                var path = Path.Combine(target, name);
                if (File.Exists(path) || Directory.Exists(path))
                {
                    if (attempt >= 99) throw new IOException(UiText.Tr("Слишком много отчётов с одним временем.", "Too many reports with the same time."));
                    continue;
                }
                try { File.Move(partial, path, overwrite: false); }
                catch (IOException) when (File.Exists(path) && attempt < 99) { continue; }
                try { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return new(path, target, name, new FileInfo(path).Length, files, omitted);
            }
        }
        catch (Exception error)
        {
            // Whatever failed (also an unexpected exception from the zip writer or a scrub rule), the half-written file never stays behind.
            try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            if (error is InvalidDataException) throw;
            if (error is IOException or UnauthorizedAccessException or NotSupportedException)
                throw new InvalidDataException(UiText.Tr("Отчёт не записан в {0}: {1}", "The report was not written to {0}: {1}", target, error.Message), error);
            throw;
        }
    }

    private static long? AddDump(ZipArchive zip, CrashReportPlan.Source source, CrashReportLimits limits)
    {
        if (source.Path is null || source.Root is null || !CrashPaths.SafeBelow(source.Root, source.Path)) return null;
        FileStream input;
        try { input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        using (input)
        {
            if (input.Length > limits.LargestDump || input.Length != source.Item.Bytes || File.GetLastWriteTimeUtc(input.SafeFileHandle) != source.Written) return null;
            var entry = zip.CreateEntry(source.Item.Name, CompressionLevel.Fastest);
            if (source.Written is { } written) entry.LastWriteTime = new DateTimeOffset(written, TimeSpan.Zero);
            using var output = entry.Open();
            var buffer = new byte[1 << 20]; long copied = 0; int read;
            while (copied < source.Item.Bytes && (read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, source.Item.Bytes - copied))) > 0)
            { output.Write(buffer, 0, read); copied += read; }
            return copied;
        }
    }

    private static long? AddText(ZipArchive zip, CrashReportPlan.Source source, CrashScrubber scrubber, CrashReportLimits limits)
    {
        IEnumerable<string> lines;
        if (source.Lines is { } given) lines = given;
        else
        {
            if (source.Path is null || source.Root is null || !CrashPaths.SafeBelow(source.Root, source.Path)) return null;
            try { lines = ReadTail(source.Path, limits.LogTail); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        // A PEM block can span many lines, so omit its entire source rather than just its header.
        if (lines.Any(CrashScrubber.HasPrivateMaterial)) return null;
        var text = new StringBuilder();
        if (source.Path is {} file && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var safe = scrubber.ScrubDocument(string.Join('\n', lines));
            if (safe is null) return null;
            text.Append(safe).Append('\n');
        }
        else foreach (var line in lines) text.Append(scrubber.ScrubLine(line)).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        var entry = zip.CreateEntry(source.Item.Name, CompressionLevel.Optimal);
        using (var output = entry.Open()) output.Write(bytes);
        return bytes.Length;
    }

    /// <summary>The last <paramref name="tail"/> bytes of a text file as lines (a cut first line is dropped). Opened for shared reading.</summary>
    internal static IReadOnlyList<string> ReadTail(string path, long tail)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - tail);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[Math.Min(tail, stream.Length - start)];
        stream.ReadExactly(buffer);
        var text = Encoding.UTF8.GetString(buffer);
        if (start > 0) text = text.IndexOf('\n') is var cut and >= 0 ? text[(cut + 1)..] : "";
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n') is var lines && lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    private static void WriteReport(Stream output, CrashReportPlan plan, CrashReportFacts facts, IReadOnlyList<CrashReportFile> files,
        IReadOnlyList<CrashReportOmission> omitted, IReadOnlyList<string> byPlayer)
    {
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        json.WriteStartObject();
        json.WriteString("format", Format);
        json.WriteString("createdUtc", plan.At.ToUniversalTime());
        json.WriteStartObject("launcher");
        json.WriteString("label", facts.LauncherLabel);
        if (facts.LauncherRevision is { } revision) json.WriteString("revision", revision); else json.WriteNull("revision");
        json.WriteEndObject();
        json.WriteString("os", facts.Os);
        if (plan.Run is { } run)
        {
            json.WriteStartObject("run");
            json.WriteBoolean("remote", run.Remote);
            json.WriteString("startedUtc", run.StartedAt.ToUniversalTime());
            json.WriteString("endedUtc", run.EndedAt.ToUniversalTime());
            json.WriteBoolean("gameStarted", run.GameStarted);
            if (run.BootstrapperExitCode is { } exit) json.WriteNumber("bootstrapperExitCode", exit); else json.WriteNull("bootstrapperExitCode");
            json.WriteBoolean("stoppedByPlayer", run.StoppedByPlayer);
            if (run.GameExitCode is { } code) json.WriteString("gameExitCode", CrashRun.Hex(code)); else json.WriteNull("gameExitCode");
            if (run.GameBuild is { } build) json.WriteString("gameBuild", build); else json.WriteNull("gameBuild");
            json.WriteBoolean("runFolderFound", run.RuntimeDirectory is not null);
            json.WriteBoolean("crashed", run.Crashed);
            json.WriteStartArray("reasons");
            foreach (var reason in run.Reasons) json.WriteStringValue(reason);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        else json.WriteNull("run");
        json.WriteStartArray("files");
        foreach (var file in files)
        {
            json.WriteStartObject();
            json.WriteString("name", file.Name); json.WriteString("kind", file.Kind); json.WriteNumber("bytes", file.Bytes); json.WriteBoolean("scrubbed", file.Scrubbed);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartArray("omitted");
        foreach (var item in omitted) { json.WriteStartObject(); json.WriteString("name", item.Name); json.WriteString("reason", item.Code); json.WriteEndObject(); }
        json.WriteEndArray();
        json.WriteStartArray("excludedByPlayer");
        foreach (var name in byPlayer) json.WriteStringValue(name);
        json.WriteEndArray();
        json.WriteStartArray("notes");
        json.WriteStringValue("Text files were scrubbed of personal data before packing (docs/release/CRASH-REPORT-SPEC.md section 4).");
        json.WriteStringValue("Minidumps are binary and were not scrubbed; each requires explicit selection.");
        json.WriteEndArray();
        json.WriteEndObject();
    }
}
