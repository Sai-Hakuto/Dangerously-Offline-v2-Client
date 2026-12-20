using System.Globalization;
using System.Runtime.InteropServices;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>A finished game run as the UI sees it (no paths). <see cref="GameExitCode"/> is the game's own code ("0xC0000005"), when its log has one.</summary>
public sealed record CrashRunView(string Profile, DateTimeOffset At, bool Crashed, int? ExitCode, string? GameExitCode, int Dumps, IReadOnlyList<string> Reasons)
{
    public static CrashRunView Of(CrashRun run) => new(run.Profile, run.EndedAt, run.Crashed, run.BootstrapperExitCode,
        run.GameExitCode is { } code ? CrashRun.Hex(code) : null, run.NewDumps.Count, run.Reasons);
}

/// <summary>GET /api/crash-report: the files the zip would hold (ids only; the build takes ids, never paths), and where it goes.</summary>
public sealed record CrashReportPreview(string PlanId, string Folder, CrashRunView? Run, IReadOnlyList<CrashReportItem> Items,
    IReadOnlyList<CrashReportOmission> Omitted, long LimitBytes);

/// <summary>
/// The crash report (docs/release/CRASH-REPORT-SPEC.md): a run is watched from Play to the owner's exit, its verdict is kept for the
/// «Запуск» card, and «Собрать отчёт» writes one scrubbed zip. Nothing is uploaded.
/// </summary>
public sealed partial class LauncherHost
{
    private sealed class RunWatch(int run, LaunchProfile profile, DateTimeOffset started, IReadOnlyDictionary<string, CrashDump>? before)
    {
        /// <summary>The owner number this Play will get (<see cref="LauncherSession.Runs"/>): only that owner's exit is judged against it.</summary>
        public int Run { get; } = run;
        public LaunchProfile Profile { get; } = profile;
        public DateTimeOffset Started { get; } = started;
        public IReadOnlyDictionary<string, CrashDump>? Before { get; } = before;
        public string? RuntimeDirectory { get; set; }
    }

    private RunWatch? runWatch;
    private CrashRun? lastRun;
    private CrashReportPlan? reportPlan;
    private long reportGeneration;
    private readonly SemaphoreSlim reportGate = new(1, 1);

    /// <summary>The last finished run of this launcher session (tests read it).</summary>
    internal CrashRun? LastRun { get { lock (sync) return lastRun; } }

    /// <summary>Play: the dump snapshot before anything starts (never throws; an unreadable store gives an empty one).</summary>
    private void WatchRun(LaunchProfile profile)
    {
        var before = CrashDumps.Snapshot(options.SeedRoot);
        // Begin holds the operation gate and the previous owner is gone, so the next owner this session starts is Runs + 1. A new run
        // also retires the file list of an open report dialog (its plan names the previous run's files).
        lock (sync) { runWatch = new(session.Runs + 1, profile, clock.GetUtcNow(), before); reportPlan = null; reportGeneration++; }
    }

    /// <summary>A start that failed before any owner ran is no run: forget its watch. Once an owner ran, its own exit (FinishRun) closes the
    /// watch, whether it reached the game or not, so a game that crashes the moment it starts is still judged.</summary>
    private void ForgetFailedStart()
    {
        lock (sync) if (runWatch is { } watch && session.Runs < watch.Run) runWatch = null;
    }

    /// <summary>The bootstrapper names its run folder in the started line and in its final JSON line; the first accepted one wins.</summary>
    internal void NoteRunLine(string text)
    {
        RunWatch? watch; lock (sync) watch = runWatch;
        if (watch is null || watch.RuntimeDirectory is not null) return;
        if (GameRunLogs.Accept(GameRunLogs.RuntimeDirectoryFromLine(text), watch.Profile.BuildDirectory) is { } folder) watch.RuntimeDirectory = folder;
    }

    /// <summary>The owner exited. Only the watched owner's exit counts, and only when its game had started (a refused start is no crash).
    /// An exit that a Play right after it already replaced the watch for is left unjudged: never a false banner.</summary>
    private void FinishRun(OwnerExit exit)
    {
        RunWatch? watch;
        lock (sync)
        {
            if (runWatch is not { } current || current.Run != exit.Run) return;
            watch = current; runWatch = null; reportPlan = null; reportGeneration++;
        }
        if (!exit.GameStarted) return;
        var code = exit.Code;
        var after = CrashDumps.Snapshot(options.SeedRoot);
        var run = new CrashRun
        {
            Profile = watch.Profile.Name, Remote = watch.Profile.RemoteSolo is not null, StartedAt = watch.Started, EndedAt = clock.GetUtcNow(),
            GameStarted = true, BootstrapperExitCode = code, StoppedByPlayer = exit.StopRequested, RuntimeDirectory = watch.RuntimeDirectory,
            GameExitCode = watch.RuntimeDirectory is { } folder ? GameRunLogs.GameExitCode(folder) : null,
            GameBuild = watch.RuntimeDirectory is { } receipt ? GameRunLogs.GameBuild(receipt) : null,
            DumpsBefore = watch.Before, NewDumps = CrashDumps.New(watch.Before, after)
        };
        lock (sync) { lastRun = run; reportPlan = null; reportGeneration++; }
        if (run.Crashed)
            Append(UiText.Tr("Игра аварийно закрылась ({0}). «Собрать отчёт» — в карточке «Запуск» или в журнале.",
                "The game closed unexpectedly ({0}). “Collect report” is in the “Launch” card or in the log.", Describe(run)), "err");
        else if (run.GameExitCode is { } other && other != 0)
            Append(UiText.Tr("Игра завершилась с кодом {0}", "The game exited with code {0}", CrashRun.Hex(other)), "info");
    }

    /// <summary>The reasons in player words, e.g. "код игры 0xC0000005, новый дамп".</summary>
    private static string Describe(CrashRun run) => string.Join(", ", run.Reasons.Select(reason => reason switch
    {
        CrashVerdict.GameException => UiText.Tr("код игры {0}", "game code {0}", CrashRun.Hex(run.GameExitCode ?? 0)),
        CrashVerdict.NewDump => UiText.Tr("новый дамп", "new dump"),
        CrashVerdict.BootstrapperExit => UiText.Tr("код загрузчика {0}", "bootstrapper code {0}", run.BootstrapperExitCode ?? 0),
        _ => reason
    }));

    /// <summary>Under <see cref="sync"/>: the banner of a crashed last run, hidden while a check, a start or a game runs.</summary>
    private CrashRunView? CrashNoticeLocked() => lastRun is { Crashed: true } run && runWatch is null && !Busy ? CrashRunView.Of(run) : null;

    private string ReportsFolder()
    {
        string? folder = null;
        try { folder = options.CrashReportsFolder?.Invoke(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { }
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            throw new InvalidDataException(UiText.Tr("Отчёты о сбоях недоступны: нет папки «Документы».", "Crash reports are unavailable: there is no Documents folder."));
        return Path.GetFullPath(folder);
    }

    private static HostBusyException ReportBusy() => new(UiText.Tr("Сначала закройте игру: отчёт собирается после её завершения.",
        "Close the game first: the report is built after it has ended."));

    /// <summary>The file list for the dialog. Dumps are scanned again here: a dump finished after the owner's exit is still found.</summary>
    public async Task<CrashReportPreview> CrashReportPreviewAsync(CancellationToken cancellation)
    {
        var folder = ReportsFolder();
        CrashRun? run;
        long generation;
        lock (sync) { if (Busy || runWatch is not null) throw ReportBusy(); run = lastRun; generation = ++reportGeneration; }
        var snapshot = await Task.Run(() => CrashDumps.Snapshot(options.SeedRoot), cancellation);
        IReadOnlyList<CrashDump> dumps = run is null ? CrashDumps.Newest(snapshot, 2) : CrashDumps.New(run.DumpsBefore, snapshot);
        var changed = false;
        if (run is not null && !dumps.SequenceEqual(run.NewDumps))
        {
            run = run with { NewDumps = dumps };
            changed = true;
        }
        var plan = CrashReportBuilder.Plan(run, dumps, options.SeedRoot, LogText(), clock.GetUtcNow());
        lock (sync)
        {
            if (Busy || runWatch is not null) throw ReportBusy();
            if (generation != reportGeneration)
                throw new HostBusyException(UiText.Tr("Список файлов изменился. Откройте отчёт заново.", "The file list has changed. Open the report again."));
            if (changed) lastRun = run;
            reportPlan = plan;
        }
        if (changed) PublishState();
        return new(plan.Id, folder, run is null ? null : CrashRunView.Of(run), plan.Items, plan.Omitted, plan.Limits.Total);
    }

    /// <summary>Writes the zip with exactly the ticked files of the last preview. One build at a time; never while a game of this launcher runs.</summary>
    public async Task<CrashReportResult> BuildCrashReportAsync(string planId, IReadOnlyCollection<string> included, CancellationToken cancellation)
    {
        var folder = ReportsFolder();
        if (!await reportGate.WaitAsync(0, cancellation)) throw new HostBusyException(UiText.Tr("Отчёт уже собирается.", "A report is already being built."));
        try
        {
            CrashReportPlan plan;
            lock (sync)
            {
                if (Busy || runWatch is not null) throw ReportBusy();
                plan = reportPlan is { } last && last.Id == planId ? last
                    : throw new HostBusyException(UiText.Tr("Список файлов изменился. Откройте отчёт заново.", "The file list has changed. Open the report again."));
            }
            var scrubber = new CrashScrubber(await ScrubValuesAsync(plan.Run, cancellation));
            var facts = new CrashReportFacts(package.Label, package.Revision, RuntimeInformation.OSDescription.Trim() + " " + RuntimeInformation.OSArchitecture);
            var result = await Task.Run(() => CrashReportBuilder.Build(plan, folder, included, scrubber, facts), cancellation);
            Append(UiText.Tr("Отчёт о сбое сохранён: {0} ({1} МБ). Он не отправляется автоматически.", "Crash report saved: {0} ({1} MB). It is not sent anywhere automatically.",
                result.FileName, (result.Bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture)), "info");
            return result;
        }
        finally { reportGate.Release(); }
    }

    /// <summary>The journal as plain lines (UTC time, kind, text); the password of a start was already masked when each line was added.</summary>
    private IReadOnlyList<string> LogText()
    {
        lock (sync) return log.Select(line => line.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + " [" + line.Kind + "] " + line.Text).ToArray();
    }

    /// <summary>Everything personal the launcher knows, from every profile (a log may name another profile's server or commander).</summary>
    private async Task<CrashScrubValues> ScrubValuesAsync(CrashRun? run, CancellationToken cancellation)
    {
        var commanders = new List<string>(); var ships = new List<string>(); var emails = new List<string>(); var accounts = new List<string>();
        var hosts = new List<string>(); var pins = new List<string>(); var keys = new HashSet<string>(StringComparer.Ordinal);
        LaunchProfile[] profiles; lock (sync) profiles = repository.Profiles.ToArray();
        foreach (var profile in profiles)
        {
            commanders.Add(profile.Name);
            if (profile.Account.Length > 0) accounts.Add(profile.Account);
            if (profile.Environment.TryGetValue("EDO_SYSTEM_KEYS", out var keysFile)) keys.UnionWith(CrashScrubValues.ReadSystemKeys(keysFile));
            if (profile.RemoteSolo is not { } remote) continue;
            emails.Add(remote.Email); hosts.Add(remote.Address); pins.Add(remote.CertificateSha256);
            if (repository.Server(ServerKey.For(profile)) is not { } record) continue;
            if (record.AccountId is { } account) accounts.Add(account);
            if (record.Summary is { } summary)
            {
                commanders.Add(summary.Commander);
                if (summary.Ship?.Name is { } ship) ships.Add(ship);
                if (summary.Ship?.Ident is { } ident) ships.Add(ident);
            }
        }
        // The pilot save's commander (the official journals) of the run's profile; read-only, and only the name is kept.
        if (run is not null)
        {
            try
            {
                var save = await PilotSaves.ScanAsync(LaunchProfileFor(run.Profile), options.DefaultJournalsFolder, cancellation);
                if (save.Commander is { } name) commanders.Add(name);
            }
            catch (Exception error) when (error is KeyNotFoundException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }
        return CrashScrubValues.ForThisComputer() with
        {
            Commanders = commanders, Ships = ships, Emails = emails, AccountIds = accounts, Hosts = hosts, CertificatePins = pins, SystemKeys = keys
        };
    }
}
