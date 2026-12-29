using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>A build the feed offers (the verified feed in player words). <see cref="Kind"/>: update (a newer public build), test (a build of the
/// opt-in test channel) or return (the public build again, from a test build).</summary>
public sealed record UpdateOffer(string Label, string Commit, DateTimeOffset ReleaseUtc, DateTimeOffset PublishedUtc, string? NotesRu, string? NotesEn,
    long Size, bool LauncherSupported, string Kind);

/// <summary>
/// The update channel for the window (GET /api/update). Phase: disabled (no feeds or keys baked in), idle (not checked yet), checking,
/// upToDate, available, downloading, verifying, extracting, ready (the bundle is extracted), failed (the download or extract failed; the
/// offer stays), starting (EDO Setup is being started), started (EDO Setup was started; it may be started again while none runs). <see cref="Error"/> is set only by a manual check or a download the player asked for.
/// </summary>
public sealed record UpdateView(string Phase, bool Configured, string? Channel, DateTimeOffset? CurrentReleaseUtc, UpdateOffer? Offer,
    long Received, long Total, string? Error, DateTimeOffset? LastCheckUtc, bool CanInstall, string? InstallNote)
{
    /// <summary>The player ticked the test channel (docs/release/TEST-CHANNEL-SPEC.md).</summary>
    public bool TestChannel { get; init; }
    /// <summary>The running package is later than the public build of the last successful check.</summary>
    public bool OnTestBuild { get; init; }
    /// <summary>The public build of the last successful check; null before one.</summary>
    public string? PublicLabel { get; init; }
    /// <summary>What the last check found out about test builds or the way back, for the Settings section.</summary>
    public string? TestNote { get; init; }
}

public sealed record UpdateInstallReply(bool Started, string Message);

/// <summary>
/// The update channel, phase U1 (docs/release/UPDATE-CHANNEL-SPEC.md): check the signed feed, download the package with resume, verify
/// size and SHA-256, extract the bundle and start its EDO-Setup.exe. Network and process start are injected: with a null handler no
/// request is ever made, with a null starter no process is ever started (test hosts get neither; only Program.cs wires the real ones).
/// </summary>
public sealed class UpdateService
{
    public const string StateFile = "update-check.json", StateFormat = "edo-update-check/1", SetupExe = "EDO-Setup.exe", BundleFolder = "bundle";
    /// <summary>The test channel tick, beside the profiles: EDO Setup carries that folder into every new package.</summary>
    public const string ChannelFile = "update-channel.json", ChannelFormat = "edo-update-channel/1", KeptFolder = "test-channel";
    public static readonly TimeSpan AutoInterval = TimeSpan.FromHours(6), ManualInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(20), StallTimeout = TimeSpan.FromSeconds(60);
    public const long MaxExtractBytes = 64L * 1024 * 1024 * 1024, Reserve = 1L * 1024 * 1024 * 1024;
    public const int MaxEntries = 200_000;

    private readonly UpdateConfig? config;
    private readonly string launcherDirectory;
    private readonly string profilesDirectory;
    private readonly HttpMessageHandler? http;
    private readonly Func<ProcessStartInfo, bool>? starter;
    private readonly Func<bool> setupRunning;
    private readonly TimeProvider clock;
    private readonly Action<string, string> log;
    private readonly object sync = new();
    private readonly SemaphoreSlim checking = new(1, 1);
    /// <summary>One writer of <see cref="StagingRoot"/> at a time: the start cleanup never deletes a folder a download is writing.</summary>
    private readonly SemaphoreSlim staging = new(1, 1);
    private string phase;
    private UpdateFeed? offer;
    private Uri? servedBy;
    private byte[]? offerFeed, offerSignature;
    private long received, total;
    private string? error, bundleTop;
    private DateTimeOffset? lastCheck;
    // The persisted timestamp is for the UI. A fresh launcher must see updates published since the previous run.
    private DateTimeOffset? lastCheckThisRun;
    private bool testChannel;
    /// <summary>This player has used the tick at least once (its file exists). Everybody else never sees the mark or the way back, whatever the
    /// public address serves: a withdrawn release, an old copy on GitHub, or a Web Setup newer than the feed.</summary>
    private bool joined;
    private string? testNote;
    /// <summary>The public build of the last successful check: later than it means a test build runs.</summary>
    private (string Label, string Commit, DateTimeOffset ReleaseUtc)? current;
    private CancellationTokenSource downloadCancel = new();

    /// <summary>One verified feed of a check with the exact signed bytes and the base that served it (null = GitHub).</summary>
    private sealed record Candidate(UpdateFeed Feed, byte[] Bytes, byte[] Signature, Uri? Base);

    /// <summary>Tests replace the free-space probe (the build PC's C: is nearly full).</summary>
    internal Func<string, long> FreeSpace { get; set; } = folder => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
    /// <summary>The background download of the current offer (tests await it).</summary>
    internal Task? Work { get; private set; }

    public UpdateService(UpdateConfig? config, string profilesDirectory, string packageDirectory, HttpMessageHandler? http,
        Func<ProcessStartInfo, bool>? starter, Func<bool>? setupRunning, TimeProvider? clock, Action<string, string>? log)
    {
        this.config = config; this.profilesDirectory = profilesDirectory; this.http = http; this.starter = starter;
        this.setupRunning = setupRunning ?? (() => false); this.clock = clock ?? TimeProvider.System; this.log = log ?? ((_, _) => { });
        launcherDirectory = packageDirectory;
        EdoRoot = RootOf(launcherDirectory);
        phase = Enabled ? "idle" : "disabled";
        if (Enabled) { joined = File.Exists(Path.Combine(profilesDirectory, ChannelFile)); testChannel = ReadChannel(); LoadState(); }
    }

    public bool Enabled => config is { Enabled: true };

    /// <summary>The EDO folder when the launcher runs from an EDO Setup layout (<c>&lt;root&gt;\Launcher\edo-launcher-*</c> with a
    /// <c>&lt;root&gt;\Setup</c> folder); null otherwise (check and notify only).</summary>
    public string? EdoRoot { get; }

    /// <summary><c>&lt;root&gt;\Setup\updates</c>: never Launcher (EDO Setup retires package folders there), never Setup\download or staging
    /// (EDO Setup deletes them), never the profiles folder (EDO Setup moves it into the new package while Setup would run from it).</summary>
    public string? StagingRoot => EdoRoot is null ? null : Path.Combine(EdoRoot, "Setup", "updates");

    public static string? RootOf(string packageDirectory)
    {
        try
        {
            var package = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageDirectory)));
            if (!package.Name.StartsWith("edo-launcher-", StringComparison.OrdinalIgnoreCase) || package.Parent is not { } launcher
                || !string.Equals(launcher.Name, "Launcher", StringComparison.OrdinalIgnoreCase) || launcher.Parent is not { } root) return null;
            return Directory.Exists(Path.Combine(root.FullName, "Setup")) ? root.FullName : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    // ---------------------------------------------------------------- view

    public UpdateView View()
    {
        lock (sync)
        {
            var o = offer is null || config is null ? null
                : new UpdateOffer(offer.Label, offer.Commit, offer.ReleaseUtc, offer.PublishedUtc, offer.Notes.Ru, offer.Notes.En,
                    offer.Package?.Size ?? 0, offer.LauncherSupported(config),
                    offer.Audience switch { UpdateAudience.Test => "test", UpdateAudience.Return => "return", _ => "update" });
            string? note = null;
            if (offer is not null && config is not null)
            {
                if (!offer.LauncherSupported(config) || offer.Package is null) note = RepairNote();
                else if (StagingRoot is null) note = UiText.Tr("Лаунчер запущен не из папки EDO Setup: установите новую версию через EDO-Setup вручную.",
                    "The launcher does not run from an EDO Setup folder: install the new version with EDO-Setup by hand.");
                else if (http is null || starter is null) note = UiText.Tr("Установка обновлений недоступна в этом запуске.", "Installing updates is not available in this run.");
            }
            return new(phase, Enabled, config?.Channel, config?.ReleaseUtc, o, received, total, error, lastCheck, o is not null && note is null, note)
            {
                TestChannel = testChannel, TestNote = testNote, PublicLabel = current?.Label,
                OnTestBuild = joined && config is not null && current is { } known && known.ReleaseUtc < config.ReleaseUtc && known.Commit != config.Commit
            };
        }
    }

    // ---------------------------------------------------------------- test channel (docs/release/TEST-CHANNEL-SPEC.md)

    /// <summary>The player's tick. It only changes what is offered: an offer of the other side goes at once (its download stops, the part stays for a
    /// resume) and a check follows. Nothing is installed or removed here.</summary>
    public async Task<UpdateView> SetTestChannelAsync(bool on, CancellationToken cancellation)
    {
        if (!Enabled) throw new HostBusyException(UiText.Tr("Обновления отключены в этой сборке.", "Updates are off in this build."));
        lock (sync)
        {
            if (testChannel != on)
            {
                WriteJson(Path.Combine(profilesDirectory, ChannelFile), new JsonObject { ["format"] = ChannelFormat, ["test"] = on });
                testChannel = on; joined = true; testNote = null;
                // After a cancelled Setup its build must not stay installable from the other side; a running Setup is left alone.
                if (offer is { Audience: not UpdateAudience.Public } && phase != "starting" && !(phase == "started" && SetupRunningSafe()))
                    DropOffer();
                SaveState();
            }
        }
        return await CheckAsync(true, true, cancellation);
    }

    private void DropOffer()
    {
        downloadCancel.Cancel();
        offer = null; servedBy = null; offerFeed = offerSignature = null; bundleTop = null; error = null; received = total = 0;
        if (phase != "checking") phase = "idle";
    }

    /// <summary>The tick changed while a Setup ran, so its offer was left alone; once that Setup is gone (cancelled) the offer goes too. Under <see cref="sync"/>.</summary>
    private bool DropCancelledOtherSide()
    {
        if (phase != "started" || offer?.Audience != (testChannel ? UpdateAudience.Return : UpdateAudience.Test) || SetupRunningSafe()) return false;
        DropOffer(); SaveState();
        return true;
    }

    private bool ReadChannel()
    {
        try
        {
            var file = Path.Combine(profilesDirectory, ChannelFile);
            return File.Exists(file) && new FileInfo(file).Length <= 4096 && JsonNode.Parse(File.ReadAllBytes(file)) is JsonObject node
                && node["format"]?.GetValue<string>() == ChannelFormat && node["test"]?.GetValue<bool>() == true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException) { return false; }
    }

    /// <summary>One signed pair of the test folder, from the configured sites only (owner 2026-12-27: never GitHub).</summary>
    private async Task<(Candidate? Found, string? Problem)> ReadTestPairAsync(HttpClient client, UpdateAudience audience, CancellationToken cancellation)
    {
        var problems = new List<string>();
        Candidate? best = null;
        foreach (var feedBase in config!.Feeds)
        {
            var folder = config.TestFolderOf(feedBase);
            if (audience == UpdateAudience.Return) folder = new Uri(folder, "return/");
            try
            {
                var bytes = await ReadBoundedAsync(client, new Uri(folder, UpdateFeed.FeedFile), UpdateFeed.MaximumFeedBytes, cancellation);
                var signature = await ReadBoundedAsync(client, new Uri(folder, UpdateFeed.SignatureFile), UpdateFeed.MaxSignatureBytes, cancellation);
                var feed = UpdateFeed.Verify(bytes, signature, config, audience);
                if (best is null || feed.ReleaseUtc > best.Feed.ReleaseUtc) best = new(feed, bytes, signature, feedBase);
            }
            catch (NotPublishedException) { }
            catch (Exception e) when (e is UpdateRejectedException or HttpRequestException or IOException or OperationCanceledException && !cancellation.IsCancellationRequested)
            { problems.Add(feedBase.Host + ": " + e.Message); }
        }
        return (best, best is null && problems.Count > 0 ? string.Join("; ", problems) : null);
    }

    /// <summary>Failed: the folder could not be read, so nothing is known about an offer made from it earlier.</summary>
    private async Task<(Candidate? Offer, string? Note, bool Failed)> FindTestBuildAsync(HttpClient client, CancellationToken cancellation)
    {
        var (found, problem) = await ReadTestPairAsync(client, UpdateAudience.Test, cancellation);
        if (problem is not null) return (null, UiText.Tr("Не удалось проверить тестовую версию: {0}", "Could not check for a test version: {0}", problem), true);
        if (found?.Feed is { } feed)
        {
            if (feed.Commit == config!.Commit) return (null, UiText.Tr("У вас последняя тестовая версия.", "You have the latest test version."), false);
            if (feed.IsNewerThan(config))
                return feed.Delta is not null ? (found, null, false)
                    : (null, UiText.Tr("Тестовая версия {0} ставится только на последнюю обычную версию. Сначала установите обычное обновление.",
                        "The test version {0} installs only on the latest ordinary version. Install the ordinary update first.", feed.Label), false);
        }
        return (null, UiText.Tr("Сейчас тестовой версии нет.", "There is no test version now."), false);
    }

    private async Task<(Candidate? Offer, string? Note, bool Failed)> FindReturnAsync(HttpClient client, UpdateFeed now, CancellationToken cancellation)
    {
        var (found, problem) = await ReadTestPairAsync(client, UpdateAudience.Return, cancellation);
        if (problem is not null) return (null, UiText.Tr("Не удалось проверить возврат на обычную версию: {0}", "Could not check the return to the ordinary version: {0}", problem), true);
        return found is not null && found.Feed.IsReturnTo(now, config!) ? (found, null, false)
            : (null, UiText.Tr("Возврат на обычную версию {0} пока недоступен. Играть можно дальше, попробуйте позже.",
                "The return to the ordinary version {0} is not available yet. You can go on playing; try again later.", now.Label), false);
    }

    // ---------------------------------------------------------------- check

    /// <summary>Check on startup, throttle reconnects for 6 h and manual checks for 10 s. Automatic failures are silent.</summary>
    public Task<UpdateView> CheckAsync(bool manual, CancellationToken cancellation) => CheckAsync(manual, false, cancellation);

    /// <param name="now">The tick changed: no throttle, and a check that already runs is waited for (it read the old tick).</param>
    private async Task<UpdateView> CheckAsync(bool manual, bool now, CancellationToken cancellation)
    {
        if (!Enabled || config is null) return View();
        var time = clock.GetUtcNow();
        lock (sync)
        {
            DropCancelledOtherSide();
            if (Installing) return View();
            if (!now && (manual ? lastCheck : lastCheckThisRun) is { } last && time - last < (manual ? ManualInterval : AutoInterval) && time >= last) return View();
        }
        if (http is null)
        {
            if (manual) lock (sync) error = UiText.Tr("Проверка обновлений недоступна в этом запуске.", "Checking for updates is not available in this run.");
            return View();
        }
        if (!await checking.WaitAsync(now ? Timeout.Infinite : 0, cancellation)) return View();
        string previous; bool test;
        lock (sync)
        {
            if (Installing) { checking.Release(); return View(); }
            previous = phase; phase = "checking"; test = testChannel; if (manual) error = null;
        }
        try
        {
            var found = new List<Candidate>();
            var problems = new List<string>();
            var rejected = false;
            using var client = new HttpClient(http, false) { Timeout = Timeout.InfiniteTimeSpan };
            foreach (var feedBase in config.Feeds)
            {
                var folder = config.FolderOf(feedBase);
                try
                {
                    var bytes = await ReadBoundedAsync(client, new Uri(folder, UpdateFeed.FeedFile), UpdateFeed.MaximumFeedBytes, cancellation);
                    var signature = await ReadBoundedAsync(client, new Uri(folder, UpdateFeed.SignatureFile), UpdateFeed.MaxSignatureBytes, cancellation);
                    found.Add(new(UpdateFeed.Verify(bytes, signature, config), bytes, signature, feedBase));
                }
                catch (NotPublishedException) { }
                catch (UpdateRejectedException e) { rejected = true; problems.Add(feedBase.Host + ": " + e.Message); }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !cancellation.IsCancellationRequested)
                { problems.Add(feedBase.Host + ": " + e.Message); }
            }
            // Use GitHub only when the configured sites are unavailable or unpublished. A rejected feed is a hard failure.
            if (config.Channel == "alpha" && found.Count == 0 && !rejected)
            {
                try
                {
                    var label = await LatestGitHubLabelAsync(client, cancellation);
                    var bytes = await ReadBoundedAsync(client, UpdateFeed.GitHubReleaseUrl(label, UpdateFeed.FeedFile), UpdateFeed.MaximumFeedBytes, cancellation, releaseAsset: true);
                    var signature = await ReadBoundedAsync(client, UpdateFeed.GitHubReleaseUrl(label, UpdateFeed.SignatureFile), UpdateFeed.MaxSignatureBytes, cancellation, releaseAsset: true);
                    var feed = UpdateFeed.Verify(bytes, signature, config);
                    if (feed.Label != label || label != "alpha-" + feed.Commit[..8])
                        throw new UpdateRejectedException("label", UiText.Tr("Обновление не соответствует тегу GitHub.", "The update does not match the GitHub tag."));
                    found.Add(new(feed, bytes, signature, null)); // GitHub is never a base for relative package URLs.
                }
                catch (NotPublishedException) { }
                catch (UpdateRejectedException e) { problems.Add(UpdateFeed.GitHubHost + ": " + e.Message); }
                // Transport errors can include a signed CDN query. Keep only the status or a fixed diagnostic.
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !cancellation.IsCancellationRequested)
                {
                    problems.Add(UpdateFeed.GitHubHost + ": " + GitHubNetworkProblem(e));
                }
            }
            var latest = found.OrderByDescending(f => f.Feed.ReleaseUtc).FirstOrDefault();
            // The running build was already the public one: an older feed now is a withdrawal or an old copy, never a reason to go back.
            bool stale, away;
            lock (sync) { stale = latest is not null && latest.Feed.IsOlderThan(config) && current?.Commit == config.Commit; away = joined; }
            // Ticked: the test build, when it is later than the public one. Not ticked but on a test build: the way back to the public build.
            var (extra, note, failed) = test ? await FindTestBuildAsync(client, cancellation)
                : away && !stale && latest is not null && latest.Feed.IsOlderThan(config) ? await FindReturnAsync(client, latest.Feed, cancellation) : (null, null, false);
            lock (sync)
            {
                lastCheckThisRun = lastCheck = time;
                if (test != testChannel) { extra = null; note = null; failed = false; }   // the tick changed meanwhile; its own check follows
                testNote = note;
                if (latest is not null && !stale) current = (latest.Feed.Label, latest.Feed.Commit, latest.Feed.ReleaseUtc);
                var best = latest is not null && latest.Feed.IsNewerThan(config) && !(extra?.Feed.ReleaseUtc > latest.Feed.ReleaseUtc) ? latest : extra;
                if (best is not null)
                {
                    var same = offer?.Commit == best.Feed.Commit && offer.Audience == best.Feed.Audience && offer.Package?.Sha256 == best.Feed.Package?.Sha256
                        && offer.Delta == best.Feed.Delta;
                    offer = best.Feed; servedBy = best.Base; offerFeed = best.Bytes; offerSignature = best.Signature;
                    if (!same) { received = 0; total = 0; bundleTop = null; error = null; }
                    bundleTop ??= ReadyBundle(best.Feed);
                    phase = bundleTop is not null ? "ready" : same && previous == "failed" ? "failed" : "available";
                    if (!same) log(best.Feed.Audience switch
                    {
                        UpdateAudience.Test => UiText.Tr("Доступна тестовая версия EDO: {0}", "An EDO test version is available: {0}", best.Feed.Label),
                        UpdateAudience.Return => UiText.Tr("Можно вернуться на обычную версию EDO: {0}", "You can return to the ordinary EDO version: {0}", best.Feed.Label),
                        _ => UiText.Tr("Доступна новая версия EDO: {0}", "A new EDO version is available: {0}", best.Feed.Label)
                    }, "info");
                }
                // The test folder failed for a moment: its offer, perhaps already downloaded, stays (a way back only to the build that is public now).
                else if (failed && offer is { } kept && (kept.Audience == UpdateAudience.Test || latest is not null && kept.IsReturnTo(latest.Feed, config)))
                {
                    phase = bundleTop is not null ? "ready" : previous == "failed" ? "failed" : "available";
                    if (manual && found.Count == 0 && problems.Count > 0) error = UiText.Tr("Не удалось проверить обновления: {0}", "Could not check for updates: {0}", string.Join("; ", problems));
                }
                else if (found.Count > 0 || problems.Count == 0)
                {
                    // Nothing newer. HTTP 404 on every feed = the channel publishes no update (ALPHA-UPDATE-HOST.md): "up to date", silent even when manual.
                    offer = null; servedBy = null; offerFeed = offerSignature = null; bundleTop = null; phase = "upToDate"; error = null;
                }
                else
                {
                    phase = offer is not null ? (bundleTop is not null ? "ready" : "available") : "idle";
                    if (manual) error = UiText.Tr("Не удалось проверить обновления: {0}", "Could not check for updates: {0}", string.Join("; ", problems));
                }
                SaveState();
            }
            if (manual && found.Count == 0 && problems.Count > 0) log(UiText.Tr("Проверка обновлений не удалась: {0}", "Update check failed: {0}", string.Join("; ", problems)), "err");
            return View();
        }
        finally
        {
            // Any unexpected exception (or a cancellation) leaves the phase as it was before the check, never stuck at "checking".
            lock (sync) if (phase == "checking") phase = previous;
            checking.Release();
        }
    }

    /// <summary>A download or an installation works on the current offer: no check may replace it. Read under <see cref="sync"/>.</summary>
    private bool Installing => phase is "downloading" or "verifying" or "extracting" or "starting" or "started";

    private static bool IsRedirect(HttpResponseMessage response) => (int)response.StatusCode is 301 or 302 or 303 or 307 or 308;

    private static string GitHubNetworkProblem(Exception e) => e is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}"
        : e is OperationCanceledException ? UiText.Tr("время ожидания истекло", "request timed out") : UiText.Tr("ошибка сети", "network error");

    private static async Task<string> LatestGitHubLabelAsync(HttpClient client, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(FeedTimeout);
        using var response = await client.GetAsync(UpdateFeed.GitHubLatestFeed, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new NotPublishedException();
        if (!IsRedirect(response) || UpdateFeed.GitHubFeedLabel(response.Headers.Location) is not { } label)
            throw new UpdateRejectedException("url", UiText.Tr("Не удалось подтвердить адрес релиза GitHub.", "Could not verify the GitHub release URL."));
        return label;
    }

    /// <summary>GET with a hard size cap and a 200 only. Only a pinned release asset may redirect once to its repository's CDN.</summary>
    private static async Task<byte[]> ReadBoundedAsync(HttpClient client, Uri uri, int cap, CancellationToken cancellation, bool releaseAsset = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(FeedTimeout);
        using var first = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Uri? cdn = null;
        if (IsRedirect(first))
        {
            if (!releaseAsset || first.Headers.Location is not { } location || !UpdateFeed.IsGitHubCdnRedirect(location))
                throw new UpdateRejectedException("url", UiText.Tr("перенаправление отклонено", "redirect refused"));
            cdn = location;
        }
        using var redirected = cdn is null ? null : await client.GetAsync(cdn, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var response = redirected ?? first;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (uri.AbsolutePath.EndsWith("/" + UpdateFeed.FeedFile, StringComparison.Ordinal)) throw new NotPublishedException();
            throw new UpdateRejectedException("signature", UiText.Tr("Подпись обновления отсутствует.", "The update signature is missing."));
        }
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException(UiText.Tr("сервер ответил {0}", "the server replied {0}", (int)response.StatusCode), null, response.StatusCode);
        if (response.Content.Headers.ContentLength > cap) throw new UpdateRejectedException("size", UiText.Tr("Файл обновления слишком большой.", "The update file is too large."));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[cap + 1]; var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
            if (read == 0) break;
            length += read;
        }
        if (length > cap) throw new UpdateRejectedException("size", UiText.Tr("Файл обновления слишком большой.", "The update file is too large."));
        return buffer[..length];
    }

    // ---------------------------------------------------------------- download, verify, extract

    /// <summary>Starts (or resumes) the background download of the current offer; returns at once. Refused when there is nothing to install.</summary>
    public UpdateView StartDownload()
    {
        lock (sync)
        {
            if (offer is null || config is null) throw new HostBusyException(UiText.Tr("Нет обновления для загрузки.", "There is no update to download."));
            if (phase is "downloading" or "verifying" or "extracting" or "ready" or "starting" or "started") return View();
            // A check in flight would overwrite the download's phase when it ends: the window asks again after the check.
            if (phase == "checking" || Work is { IsCompleted: false }) throw new HostBusyException(UiText.Tr("Идёт проверка обновлений, попробуйте через несколько секунд.", "An update check is running; try again in a few seconds."));
            var view = View();
            if (!view.CanInstall || http is null || StagingRoot is null) throw new HostBusyException(view.InstallNote ?? UiText.Tr("Установка недоступна.", "Installing is not available."));
            if (offer.Package is null) throw new HostBusyException(RepairNote());
            phase = "downloading"; error = null; received = 0; total = offer.Package.Size;
            var feed = offer; var bytes = offerFeed!; var signature = offerSignature!; var from = servedBy;
            downloadCancel = new();
            var cancel = downloadCancel.Token;
            Work = Task.Run(() => PrepareAsync(feed, bytes, signature, from, cancel));
            return View();
        }
    }

    private async Task PrepareAsync(UpdateFeed feed, byte[] feedBytes, byte[] signature, Uri? from, CancellationToken cancel)
    {
        await staging.WaitAsync();
        try
        {
            var folder = StagingFolder(feed);
            CheckStagingPath(folder);
            Directory.CreateDirectory(folder);
            CheckStagingPath(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, UpdateFeed.FeedFile), feedBytes);
            await File.WriteAllBytesAsync(Path.Combine(folder, UpdateFeed.SignatureFile), signature);
            string top;
            if (!feed.Legacy)
                top = await RebuildAsync(feed, folder, from, cancel);
            else
            {
                // Only explicit legacy verification tools may process a v1 archive.
                if (config?.MinFeedVersion != 1 || feed.Package is null) throw new InvalidDataException(RepairNote());
                var zip = await DownloadAsync(feed, folder, from, cancel);
                SetPhase(feed, "verifying", cancel);
                if (!HashMatches(zip, feed.Package)) { File.Delete(zip); throw new IOException(UiText.Tr("Скачанный пакет изменился на диске (SHA-256 не совпадает).", "The downloaded package changed on disk (SHA-256 mismatch).")); }
                SetPhase(feed, "extracting", cancel);
                top = Extract(zip, folder, feed);
            }
            // Rebuilding may need the current release's layout or Setup files, including after a retry.
            RemoveOtherStaging(folder);
            lock (sync)
            {
                if (cancel.IsCancellationRequested || offer?.Commit != feed.Commit) return;
                bundleTop = top; phase = "ready"; received = total;
            }
            log(UiText.Tr("Обновление {0} скачано и проверено", "Update {0} downloaded and verified", feed.Label), "info");
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or InvalidDataException or UpdateRejectedException
            or OperationCanceledException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException or OverflowException)
        {
            // A failed test or return download leaves the working build in place: nothing to repair.
            var failure = feed.Legacy || feed.Audience != UpdateAudience.Public ? e.Message : e.Message + " " + RepairNote();
            lock (sync)
            {
                if (cancel.IsCancellationRequested) return;   // the player left the channel of this offer
                if (offer?.Commit == feed.Commit) { phase = "failed"; error = failure; }
            }
            log(UiText.Tr("Обновление {0} не загружено: {1}", "Update {0} was not downloaded: {1}", feed.Label, failure), "err");
        }
        finally { staging.Release(); }
    }

    private static string RepairNote() => UiText.Tr(
        "Скачайте актуальные Web Setup и Data с dangerously-offline.online. В Web Setup выберите ZIP с данными и существующую папку EDO.",
        "Download the current Web Setup and Data ZIP from dangerously-offline.online. In Web Setup, select the ZIP and your existing EDO folder.");

    /// <summary>Only the delta for this exact installation can produce a ready bundle.</summary>
    private async Task<string> RebuildAsync(UpdateFeed feed, string folder, Uri? from, CancellationToken cancel)
    {
        if (feed.Delta is not { } delta || feed.Package is not { } transfer || delta.FromCommit != config?.Commit)
            throw new InvalidDataException("Missing delta for this version.");
        var rebuilt = Path.Combine(folder, "rebuilt.zip");
        var temporary = rebuilt + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var result = new UpdatePackage("rebuilt.zip", delta.ResultSize, delta.ResultSha256, []);
            if (!HashMatches(rebuilt, result))
            {
                // The rebuilt archive and its extracted bundle must fit at the same time.
                if (FreeSpace(folder) < transfer.Size + 2 * result.Size + Reserve)
                    throw new IOException(UiText.Tr("Не хватает места на диске для сборки обновления.", "Not enough disk space to rebuild the update."));
                var recipe = await DownloadAsync(feed, folder, from, cancel);
                SetPhase(feed, "verifying", cancel);
                if (!HashMatches(recipe, transfer)) throw new InvalidDataException("Delta digest mismatch.");
                InstalledDelta.Rebuild(recipe, temporary, launcherDirectory, EdoRoot!, delta, feed.Commit);
                if (!HashMatches(temporary, result)) throw new InvalidDataException("Rebuilt archive digest mismatch.");
                File.Move(temporary, rebuilt, true);
            }
            SetPhase(feed, "extracting", cancel);
            return Extract(rebuilt, folder, feed);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { log(UiText.Tr("Временный файл обновления не удалён.", "Could not remove the temporary update file."), "warn"); }
        }
    }

    /// <summary>A cancelled download never touches the phase again: the same offer may already be back after another tick.</summary>
    private void SetPhase(UpdateFeed feed, string value, CancellationToken cancel)
    {
        lock (sync)
        {
            cancel.ThrowIfCancellationRequested();
            if (offer?.Commit == feed.Commit) phase = value;
        }
    }

    private string StagingFolder(UpdateFeed feed) => Path.Combine(StagingRoot!, config!.Channel + "-" + feed.Commit[..12]);

    /// <summary>Downloads to <c>&lt;file&gt;.part</c> (resumed with Range), then renames it after the size and SHA-256 match.</summary>
    private async Task<string> DownloadAsync(UpdateFeed feed, string folder, Uri? from, CancellationToken cancel)
    {
        var package = feed.Package ?? throw new InvalidDataException(RepairNote());
        var final = Path.Combine(folder, package.File);
        if (File.Exists(final) && new FileInfo(final).Length == package.Size && HashMatches(final, package)) return final;
        var part = final + ".part";
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        var need = package.Size - Math.Min(have, package.Size) + package.Size + Reserve;
        if (FreeSpace(folder) < need)
            throw new IOException(UiText.Tr("Не хватает места на диске для обновления: нужно {0:N1} ГБ.", "Not enough disk space for the update: {0:N1} GB needed.", need / 1073741824.0));
        using var client = new HttpClient(http!, false) { Timeout = Timeout.InfiniteTimeSpan };
        var problems = new List<string>();
        foreach (var url in feed.PackageUrls(config!, from))
        {
            try
            {
                await FetchAsync(client, url, part, feed, cancel);
                if (!HashMatches(part, package))
                {
                    File.Delete(part);
                    problems.Add(url.Host + ": " + UiText.Tr("SHA-256 пакета не совпадает", "the package SHA-256 does not match"));
                    continue;
                }
                File.Move(part, final, true);
                return final;
            }
            // Per source: a failure tries the next url (the message names only the host: a signed CDN query is never logged). A full
            // disk stops the whole operation.
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !IsDiskFull(e) && !cancel.IsCancellationRequested)
            { problems.Add(url.Host + ": " + (feed.IsGitHubPackageUrl(url) ? GitHubNetworkProblem(e) : e.Message)); }
        }
        throw new IOException(UiText.Tr("Пакет не скачан ни с одного адреса: {0}", "The package could not be downloaded from any address: {0}", string.Join("; ", problems)));
    }

    private static bool IsDiskFull(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 0x70 or 0x27;

    /// <summary>One source: GET (with Range when a .part exists). Append only for a 206 whose Content-Range starts at the requested offset;
    /// a 200 restarts from zero; anything else fails this source. A GitHub release url may follow exactly one redirect, to the release CDN
    /// of its own repository (<see cref="UpdateFeed.IsGitHubPackageRedirect"/>); every other redirect is refused. The CDN url is used for
    /// this request only: never stored, never logged. No credentials exist to forward (no cookies, no auth header, a fresh request).</summary>
    private async Task FetchAsync(HttpClient client, Uri url, string part, UpdateFeed feed, CancellationToken cancel)
    {
        var package = feed.Package ?? throw new InvalidDataException(RepairNote());
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > package.Size) { File.Delete(part); have = 0; }
        lock (sync) received = have;
        if (have == package.Size) return;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(StallTimeout);
        var target = url;
        HttpResponseMessage response;
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            if (!IsRedirect(response)) break;
            var location = response.Headers.Location;
            response.Dispose();
            if (redirects > 0 || location is null || !feed.IsGitHubPackageRedirect(url, location))
                throw new HttpRequestException(UiText.Tr("перенаправление отклонено", "redirect refused"));
            target = location;
        }
        using (response)
        {
            FileMode mode;
            if (have > 0 && response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange is { From: { } from } && from == have) mode = FileMode.Append;
            else if (response.StatusCode == HttpStatusCode.OK) { mode = FileMode.Create; have = 0; lock (sync) received = 0; }
            else throw new HttpRequestException(UiText.Tr("сервер ответил {0}", "the server replied {0}", (int)response.StatusCode), null, response.StatusCode);
            await using var input = await response.Content.ReadAsStreamAsync(stall.Token);
            await using (var output = new FileStream(part, mode, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[1 << 16];
                while (true)
                {
                    stall.CancelAfter(StallTimeout);
                    var read = await input.ReadAsync(buffer, stall.Token);
                    if (read == 0) break;
                    if (have + read > package.Size)
                    {
                        await output.DisposeAsync();
                        File.Delete(part);
                        throw new IOException(UiText.Tr("сервер прислал больше байт, чем указано", "the server sent more bytes than declared"));
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                    have += read;
                    lock (sync) received = have;
                }
            }
            // The response ended cleanly with the wrong length: a bad source, so its partial is discarded before the next one. A broken
            // connection (an exception above) keeps the .part instead: the next attempt resumes it with Range.
            if (have != package.Size)
            {
                File.Delete(part);
                throw new IOException(UiText.Tr("неверная длина пакета ({0} из {1} байт)", "wrong package length ({0} of {1} bytes)", have, package.Size));
            }
        }
    }

    /// <summary>The check found no update.json on a feed (HTTP 404): the channel publishes nothing.</summary>
    private sealed class NotPublishedException : Exception;
    internal static bool HashMatches(string file, UpdatePackage package)
    {
        if (!File.Exists(file) || new FileInfo(file).Length != package.Size) return false;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), package.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extracts into <c>bundle.tmp-*</c> with a zip-slip check and caps, checks the bundle shape and its release manifest, then
    /// renames it to <c>bundle\</c>. Returns the bundle's top folder (the one with EDO-Setup.exe).</summary>
    internal string Extract(string zip, string folder, UpdateFeed feed)
    {
        var target = Path.Combine(folder, BundleFolder);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        foreach (var old in Directory.GetDirectories(folder, BundleFolder + ".tmp-*")) TryDelete(old);
        var temporary = Path.Combine(folder, BundleFolder + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        var rootPrefix = Path.GetFullPath(temporary) + Path.DirectorySeparatorChar;
        try
        {
            using (var archive = ZipFile.OpenRead(zip))
            {
                if (archive.Entries.Count > MaxEntries) throw new InvalidDataException(UiText.Tr("В пакете слишком много файлов.", "The package holds too many files."));
                long sum = 0;
                foreach (var entry in archive.Entries)
                {
                    sum += entry.Length;
                    if (sum > MaxExtractBytes) throw new InvalidDataException(UiText.Tr("Пакет распаковывается в слишком большой объём.", "The package unpacks to too much data."));
                    var path = Path.GetFullPath(Path.Combine(temporary, entry.FullName));
                    if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || entry.FullName.Contains(':'))
                        throw new InvalidDataException(UiText.Tr("Пакет содержит путь за пределами папки: {0}", "The package holds a path outside its folder: {0}", entry.FullName));
                }
                Directory.CreateDirectory(temporary);
                foreach (var entry in archive.Entries)
                {
                    var path = Path.GetFullPath(Path.Combine(temporary, entry.FullName));
                    if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, false);
                }
            }
            var tops = Directory.GetDirectories(temporary);
            if (tops.Length != 1 || Directory.GetFiles(temporary).Length != 0) throw new InvalidDataException(UiText.Tr("Пакет должен содержать одну папку EDO.", "The package must hold one EDO folder."));
            var top = tops[0];
            if (!File.Exists(Path.Combine(top, SetupExe)) || !File.Exists(Path.Combine(top, "payload", "payload.json")))
                throw new InvalidDataException(UiText.Tr("В пакете нет EDO-Setup.exe или payload\\payload.json.", "The package has no EDO-Setup.exe or payload\\payload.json."));
            CheckReleaseManifest(Path.Combine(top, "release-manifest.json"), feed);
            Directory.Move(temporary, target);
            return Path.Combine(target, Path.GetFileName(top));
        }
        catch { TryDelete(temporary); throw; }
    }

    /// <summary>The bundle's own release-manifest.json must name the feed's channel (flavor) and commit.</summary>
    private void CheckReleaseManifest(string file, UpdateFeed feed)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > 256L * 1024 * 1024) throw new InvalidDataException(UiText.Tr("В пакете нет release-manifest.json.", "The package has no release-manifest.json."));
        using var stream = File.OpenRead(file);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var flavor = root.TryGetProperty("flavor", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var commit = root.TryGetProperty("commit", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (flavor != config!.Channel || !string.Equals(commit, feed.Commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Tr("Пакет не соответствует обновлению (сборка {0}, коммит {1}).", "The package does not match the update (build {0}, commit {1}).", flavor ?? "?", commit ?? "?"));
    }

    /// <summary>The bundle folder of a finished extract for this feed, or null.</summary>
    private string? ReadyBundle(UpdateFeed feed)
    {
        if (StagingRoot is null) return null;
        // A directory name alone cannot prove which recipe was used. Verify the rebuilt ZIP before reuse.
        if (!feed.Legacy) return null;
        try
        {
            var target = Path.Combine(StagingFolder(feed), BundleFolder);
            if (!Directory.Exists(target)) return null;
            CheckStagingPath(target);
            var tops = Directory.GetDirectories(target);
            return tops.Length == 1 && File.Exists(Path.Combine(tops[0], SetupExe)) ? tops[0] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---------------------------------------------------------------- run EDO Setup

    /// <summary>Starts the extracted bundle's EDO-Setup.exe (normal ShellExecute; it upgrades in place). The caller (LauncherHost) has
    /// already refused a busy session or a running game. The phase goes to "starting" under the lock first, so a second click cannot
    /// start a second Setup. After "started" the player may start it again (the launcher did not close, Setup was cancelled), but only
    /// while no EDO-Setup.exe runs. The download stays until the upgraded launcher starts.</summary>
    public UpdateInstallReply StartSetup()
    {
        string exe, top, root, previous; bool test;
        lock (sync)
        {
            if (DropCancelledOtherSide())
                throw new HostBusyException(UiText.Tr("Эта версия больше не предлагается: настройка тестовых версий изменилась. Проверьте обновления ещё раз.",
                    "This version is no longer offered: the test version setting has changed. Check for updates again."));
            if (phase is not ("ready" or "started") || bundleTop is null || offer is null || EdoRoot is null)
                throw new HostBusyException(UiText.Tr("Обновление ещё не готово к установке.", "The update is not ready to install yet."));
            if (starter is null) throw new HostBusyException(UiText.Tr("Установка обновлений недоступна в этом запуске.", "Installing updates is not available in this run."));
            if (phase == "started" && SetupRunningSafe()) throw new HostBusyException(UiText.Tr("Установщик EDO уже запущен.", "EDO Setup is already running."));
            previous = phase; phase = "starting";
            top = bundleTop; exe = Path.Combine(top, SetupExe); root = EdoRoot; test = offer.Audience == UpdateAudience.Test;
        }
        try
        {
            if (!File.Exists(exe))
            {
                lock (sync) { bundleTop = null; previous = "available"; }
                throw new HostBusyException(UiText.Tr("Распакованное обновление пропало: скачайте его снова.", "The extracted update is gone: download it again."));
            }
            if (test)
                try { KeepPlayerFiles(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { throw new HostBusyException(UiText.Tr("Не удалось сохранить копию профилей перед тестовой версией: {0}", "Could not keep a copy of the profiles before the test version: {0}", e.Message)); }
            // ArgumentList quotes for the Windows command line (a drive root "D:\" would otherwise end in \" and break the quoting).
            var start = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = top };
            start.ArgumentList.Add("--root");
            start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(root));
            if (!starter(start)) throw new IOException(UiText.Tr("EDO-Setup.exe не запустился.", "EDO-Setup.exe did not start."));
        }
        catch { lock (sync) phase = previous; throw; }
        string label;
        lock (sync) { phase = "started"; label = offer.Label; }
        log(UiText.Tr("Запущен EDO Setup {0}: лаунчер закрывается, чтобы установщик мог его обновить", "EDO Setup {0} started: the launcher closes so the installer can update it", label), "info");
        return new(true, UiText.Tr("Установщик запущен. Лаунчер закроется.", "The installer was started. The launcher will close."));
    }

    /// <summary>Before a test build: a copy of the launcher's own player files in <c>&lt;root&gt;\Setup\test-channel\&lt;this build&gt;\</c>, for help by hand
    /// (the server's upgrade keeps its own copy of the save). Never read back by the launcher. A failed copy stops the installation.</summary>
    private void KeepPlayerFiles()
    {
        var folder = Path.Combine(EdoRoot!, "Setup", KeptFolder, config!.Commit[..12]);
        CheckStagingPath(folder);
        Directory.CreateDirectory(folder);
        CheckStagingPath(folder);
        foreach (var (source, name) in new[]
        {
            (Path.Combine(profilesDirectory, ProfileRepository.ProfilesFile), ProfileRepository.ProfilesFile),
            (Path.Combine(profilesDirectory, ProfileRepository.StateFile), ProfileRepository.StateFile),
            (Path.Combine(launcherDirectory, "mods", "local.json"), "mods-local.json")
        })
            if (File.Exists(source)) File.Copy(source, Path.Combine(folder, name), true);
    }

    private bool SetupRunningSafe()
    {
        try { return setupRunning(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
    }
    // ---------------------------------------------------------------- staging cleanup and state

    /// <summary>At start: keeps the current release's reusable Setup files, removes stale downloads and unverifiable ones. Skipped while an
    /// EDO-Setup.exe runs (it may run from a staged bundle). The installed release's bundle stays whole while its Setup is
    /// unfinished. Never throws.</summary>
    public void CleanupStaging()
    {
        if (config is null || StagingRoot is not { } stagingRoot || !Directory.Exists(stagingRoot)) return;
        if (SetupRunningSafe()) return;
        // Never while a download writes into the staging folder (it holds the same lock); skip rather than wait at start.
        if (!staging.Wait(0)) return;
        try
        {
        foreach (var folder in SafeDirectories(stagingRoot))
        {
            UpdateFeed? feed = null;
            try { feed = UpdateFeed.Verify(File.ReadAllBytes(Path.Combine(folder, UpdateFeed.FeedFile)), File.ReadAllBytes(Path.Combine(folder, UpdateFeed.SignatureFile)), config, null); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UpdateRejectedException) { }
            if (feed is not null && Path.GetFileName(folder) == config.Channel + "-" + feed.Commit[..12]
                && (StillWanted(feed) || KeepUnfinishedSetup(feed, folder) || KeepInstalledBase(feed, folder))) continue;
            if (TryDelete(folder)) log(UiText.Tr("Удалена загрузка установленного обновления: {0}", "Removed the download of an installed update: {0}", Path.GetFileName(folder)), "info");
        }
        }
        finally { staging.Release(); }
    }

    /// <summary>A staged download that can still be offered: a newer public build, a test build while the tick is on, the way back while it is off.</summary>
    private bool StillWanted(UpdateFeed feed)
    {
        bool ticked;
        lock (sync) ticked = testChannel;
        return feed.Audience switch
        {
            UpdateAudience.Test => ticked && feed.IsNewerThan(config!),
            UpdateAudience.Return => !ticked && feed.Delta?.FromCommit == config!.Commit,
            _ => feed.IsNewerThan(config!)
        };
    }

    // Setup reads the extracted bundle only: the archives it came from go at once, so the next update has their space.
    private bool KeepUnfinishedSetup(UpdateFeed feed, string folder)
    {
        if (feed.Commit != config!.Commit || !SetupUnfinished()) return false;
        if (!Directory.Exists(Path.Combine(folder, BundleFolder))) return true;
        try { DeleteArchives(feed, folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log(UiText.Tr("Не удалось очистить кэш обновления.", "Could not trim the update cache."), "warn"); }
        return true;
    }

    private static void DeleteArchives(UpdateFeed feed, string folder)
    {
        if (feed is { Legacy: true, Package: { } package }) File.Delete(Path.Combine(folder, package.File));
        File.Delete(Path.Combine(folder, "rebuilt.zip"));
        foreach (var delta in feed.Deltas) File.Delete(Path.Combine(folder, delta.File));
    }

    /// <summary>True while EDO Setup's own record (tools/edo-setup/edo_setup/state.py) does not say that step 4 is green. Setup places the new
    /// launcher before its last item (the protection, which asks for administrator rights), so this launcher can already run while the player
    /// still has to repeat that step, and Setup checks its whole payload again then. An unreadable record counts as unfinished: the files cost
    /// disk space only, and a later start removes them. No record at all: nothing to resume.</summary>
    private bool SetupUnfinished()
    {
        try
        {
            using var stream = new FileStream(Path.Combine(EdoRoot!, "Setup", "setup-state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 64 * 1024) return true;
            using var state = JsonDocument.Parse(stream);
            return !(state.RootElement.ValueKind == JsonValueKind.Object
                && state.RootElement.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Object
                && steps.TryGetProperty("4", out var step) && step.ValueKind == JsonValueKind.String && step.ValueEquals("ok"));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    // Only the signed, currently installed alpha bundle can supply optional files missing
    // from the installation (the original layout archive, Setup and documentation).
    private bool KeepInstalledBase(UpdateFeed feed, string folder)
    {
        if (config is null || feed.Channel != "alpha" || feed.Commit != config.Commit || feed.Label != "alpha-" + feed.Commit[..8]) return false;
        var bundle = Path.Combine(folder, BundleFolder);
        var top = Path.Combine(bundle, "EDO-" + feed.Label);
        var payload = Path.Combine(top, "payload");
        var layouts = Path.Combine(payload, "layouts");
        try
        {
            foreach (var path in new[] { StagingRoot!, folder, bundle, top, payload, layouts })
                if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return false;
            if (!File.Exists(Path.Combine(layouts, "four-lists.zip"))) return false;
            // Never remove the extracted files while Setup runs. The caller holds the staging lock.
            DeleteArchives(feed, folder);
            foreach (var component in new[] { "server", "launcher", "data" })
            {
                var path = Path.Combine(payload, component);
                if (Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) TryDelete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log(UiText.Tr("Не удалось очистить кэш обновления.", "Could not trim the update cache."), "warn"); }
        return true;
    }

    private void RemoveOtherStaging(string keep)
    {
        foreach (var folder in SafeDirectories(StagingRoot!))
        {
            // The player can cancel Setup and then receive another offer from the same baseline.
            if (Path.GetFileName(folder) == config!.Channel + "-" + config.Commit[..12]) continue;
            if (!string.Equals(Path.GetFullPath(folder), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) TryDelete(folder);
        }
    }

    private void CheckStagingPath(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(UiText.Tr("Временная папка обновления содержит ссылку.", "The update staging path contains a link."));
            if (string.Equals(current.FullName, EdoRoot, StringComparison.OrdinalIgnoreCase)) return;
        }
        throw new IOException(UiText.Tr("Недопустимая папка обновления.", "Invalid update staging path."));
    }

    private string[] SafeDirectories(string folder)
    {
        try
        {
            if (!Directory.Exists(folder) || config is null) return [];
            CheckStagingPath(folder);
            var prefix = config.Channel + "-";
            return new DirectoryInfo(folder).EnumerateDirectories()
                .Where(d => d.Name.Length == prefix.Length + 12 && d.Name.StartsWith(prefix, StringComparison.Ordinal)
                    && d.Name.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
                    && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => d.FullName).ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log(UiText.Tr("Не удалось проверить папку обновлений.", "Could not inspect the updates folder."), "warn");
            return [];
        }
    }

    private static bool TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private string StatePath => Path.Combine(profilesDirectory, StateFile);

    /// <summary>Reads <c>update-check.json</c>: the last check time and the last feed found, re-verified (a changed file is ignored).</summary>
    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath) || new FileInfo(StatePath).Length > 256 * 1024) return;
            var node = JsonNode.Parse(File.ReadAllBytes(StatePath)) as JsonObject;
            if (node?["format"]?.GetValue<string>() != StateFormat) return;
            if (UpdateConfig.Time(node["lastCheckUtc"]?.GetValue<string>()) is { } last) lastCheck = last;
            // For the mark in the window only; what may be installed is decided by the signed feeds of a check.
            if (node["publicLabel"]?.GetValue<string>() is { Length: <= 64 } label && node["publicCommit"]?.GetValue<string>() is { Length: 40 } commit
                && UpdateConfig.Time(node["publicReleaseUtc"]?.GetValue<string>()) is { } release) current = (label, commit, release);
            if (node["feed"]?.GetValue<string>() is { } feedText && node["signature"]?.GetValue<string>() is { } signatureText)
            {
                var bytes = Convert.FromBase64String(feedText); var signature = Convert.FromBase64String(signatureText);
                var feed = UpdateFeed.Verify(bytes, signature, config!, null);
                // The way back needs the public feed of a fresh check beside it.
                if (feed.Audience == UpdateAudience.Return || !StillWanted(feed)) return;
                offer = feed; offerFeed = bytes; offerSignature = signature;
                servedBy = UpdateConfig.FeedBase(node["servedBy"]?.GetValue<string>()) is { } b && config!.Feeds.Contains(b) ? b : null;
                bundleTop = ReadyBundle(feed);
                phase = bundleTop is not null ? "ready" : "available";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or UpdateRejectedException) { }
    }

    private void SaveState()
    {
        try
        {
            if (!Directory.Exists(profilesDirectory)) return;
            var node = new JsonObject
            {
                ["format"] = StateFormat, ["lastCheckUtc"] = lastCheck?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["feed"] = offerFeed is null ? null : Convert.ToBase64String(offerFeed), ["signature"] = offerSignature is null ? null : Convert.ToBase64String(offerSignature),
                ["servedBy"] = servedBy?.ToString(), ["publicLabel"] = current?.Label, ["publicCommit"] = current?.Commit,
                ["publicReleaseUtc"] = current?.ReleaseUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };
            WriteJson(StatePath, node);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteJson(string file, JsonObject node)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temporary, node.ToJsonString());
        File.Move(temporary, file, true);
    }
}
