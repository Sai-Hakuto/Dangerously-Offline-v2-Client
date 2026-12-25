using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using DangerouslyOffline.Client;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed record SidecarOptions
{
    public required string ProfilesDirectory { get; init; }
    public IReadOnlyList<string> MergeProfiles { get; init; } = [];
    public string SeedRoot { get; init; } = GameSettingsSeed.DefaultRoot;
    /// <summary>The personal terminal's add-on folder (packaged as <c>reshade-ui</c> next to the sidecar).</summary>
    public string TerminalPackage { get; init; } = Path.Combine(AppContext.BaseDirectory, "reshade-ui");
    /// <summary>The launcher package folder (launcher-package.json, client\): shown in the window so the owner sees which launcher runs.</summary>
    public string PackageDirectory { get; init; } = AppContext.BaseDirectory;
    /// <summary>The journals folder of a profile without its own choice (the save gate); null = the Windows "Saved Games" known folder.
    /// Tests set a fixture folder so the real one is never read.</summary>
    public Func<string>? DefaultJournalsFolder { get; init; }
    /// <summary>The setup checklist's desktop shortcut writer. Null (the default) = no shortcut can be made: only Program.cs wires the real
    /// Windows writer, so a test host can never create a shortcut.</summary>
    public IShortcutWriter? Shortcuts { get; init; }
    /// <summary>The final check's read-only count of the «EDO netguard» firewall rules (after an EDO Setup install). Null (the default) = not
    /// read: only Program.cs wires the real Windows reader, so a test host never reads the machine's firewall.</summary>
    public INetguardProbe? Netguard { get; init; }
    /// <summary>The setup checklist's server check (the pinned onboarding call); null = <see cref="RemoteRegistration.GetOptionsAsync"/>. Tests
    /// pass a fake so nothing reaches the network.</summary>
    public Func<string, string, CancellationToken, Task<RegistrationOptions>>? ServerOptions { get; init; }
    /// <summary>Default image for a standalone wizard. A packaged client supplies its own exact pin.</summary>
    public string GameHash { get; init; } = DangerouslyOffline.Client.NativeClientBuild.V2Patch2Hash;
    /// <summary>The update channel's HTTP handler (public HTTPS, system trust, no redirects). Null (the default) = no update request is ever
    /// made: only Program.cs wires the real handler, so a test host never reaches the network (docs/release/UPDATE-CHANNEL-SPEC.md).</summary>
    public HttpMessageHandler? UpdateHttp { get; init; }
    /// <summary>Starts the downloaded EDO-Setup.exe. Null (the default) = never: only Program.cs wires the real process start.</summary>
    public Func<System.Diagnostics.ProcessStartInfo, bool>? StartProcess { get; init; }
    /// <summary>True while an EDO-Setup.exe runs (the staged update is then not cleaned up). Null = assume none.</summary>
    public Func<bool>? SetupRunning { get; init; }
    /// <summary>Where «Собрать отчёт» writes crash report zips (docs/release/CRASH-REPORT-SPEC.md). Null (the default) = no report can be written:
    /// only Program.cs wires Documents\EDO\crash-reports, so a test host never writes into the real Documents folder.</summary>
    public Func<string>? CrashReportsFolder { get; init; }
}

/// <summary>The save gate S1 for one profile (GET/PUT /api/profiles/{name}/pilot-save). <see cref="Commander"/> is for the player's screen
/// only; the log and the checks carry <see cref="Message"/> (counts and dates, no names).</summary>
public sealed record PilotSaveView(string Folder, bool DefaultFolder, bool Found, int JournalCount, DateTimeOffset? Newest, string? Commander,
    string Message, bool DeveloperOverride, bool LocalTestPilot = false);

/// <summary>The profile's personal terminal: its settings, and why it cannot run when it cannot (null when it can).</summary>
public sealed record TerminalView(TerminalSettings Settings, string? Unavailable, string GameAccent);

public sealed record ProfileView(string Name, bool Remote, string? ServerKey, string? LegacyServerKey, string Initials, string Subtitle, JsonNode Profile)
{
    public bool ModsAvailable { get; init; }
    /// <summary>The profile's chance of a core asteroid per ring cell (docs/CLIENT-VALUES.md); null = as in the original game.</summary>
    public float? CoreChance { get; init; }
    /// <summary>Set on edit/delete replies: server keys no profile uses any more (their saved password can be forgotten).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? OrphanedServerKeys { get; init; }
    /// <summary>Set on an edit reply: the saved generated password is to be copied from this key to <see cref="ServerKey"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PasswordFromServerKey { get; init; }
    /// <summary>«Терминал командира (F10)» for this profile.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TerminalView? Terminal { get; init; }
    /// <summary>The server in owner words (live 48081 / test 48091 / other / offline).</summary>
    public ServerPlacement Server { get; init; } = ServerPlacement.Of(new LaunchProfile());
    /// <summary>The pilot (account e-mail, lower case) whose profiles on other servers form the server switch; null offline.</summary>
    public string? Pilot { get; init; }
    /// <summary>The game copy and EDO client build this profile runs (set in <see cref="LauncherHost.State"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ClientPlacement? Client { get; init; }
}
/// <summary>The running launcher package (label such as "c8", git revision, folder).</summary>
public sealed record LauncherView(string Label, string? Revision, string Directory);
public sealed record SessionView(string State, string? Profile, string? Message, DateTimeOffset? StartedAt, int? ExitCode);
public sealed record StepView(string Id, string Title, string Status, string Detail);
public sealed record CheckView(string Id, string Title, string Status, string Detail);
public sealed record LogLine(DateTimeOffset At, string Text, string Kind);
public sealed record SummaryView(string Commander, long? Credits, SummaryShip? Ship, SummaryLocation? Location, DateTimeOffset At, bool Stale)
{
    /// <summary>The server said this account is an administrator (docs/SERVER-ADMIN-TAB.md); the admin tab shows only then.</summary>
    public bool Administrator { get; init; }
    /// <summary>The pilot editor may be offered: the server said so and the profile names a server on this PC (docs/v2/TEST-PILOT-EDITOR.md).</summary>
    public bool PilotEditor { get; init; }
}
/// <summary>An admin call's outcome for the Tauri shell: a refusal by the server is a normal reply, not a failure of the sidecar.</summary>
public sealed record AdminReply(bool Ok, int Status, System.Text.Json.Nodes.JsonNode? Data, string? Error, string? Code, int? RetryAfter);
public sealed record HealthView(bool Online, int? Players, int? Protocol, string? Mode, string? Error, bool CanControlLocal = false);
/// <summary><see cref="ServerKey"/> is the started profile's own key: the shell saves a password under it, never under a key the WebView named.</summary>
/// <remarks><see cref="Warning"/> is set when the launch went ahead despite a problem the owner must know about (TEST still paired for mods).</remarks>
public sealed record StartReply(bool Ok, bool Authenticated, string? Message, string? ServerKey = null, string? Warning = null);
public sealed record RefreshReply(SummaryView? Summary, bool SavedPasswordRejected);
public sealed record LauncherStateView(IReadOnlyList<ProfileView> Profiles, string? Selected, SessionView Session, IReadOnlyList<StepView> Steps,
    IReadOnlyList<CheckView> Checks, IReadOnlyList<LogLine> Log, string? LoadError, string? Notice = null, LauncherView? Launcher = null, string UiLanguage = "auto")
{
    /// <summary>The last game run of this launcher crashed (docs/release/CRASH-REPORT-SPEC.md): the «Запуск» card offers «Собрать отчёт». Null otherwise
    /// and while a new run is being started or played.</summary>
    public CrashRunView? Crash { get; init; }
}

/// <summary>Thrown for a request that conflicts with the current session (409).</summary>
public sealed class HostBusyException(string message) : InvalidOperationException(message);

/// <summary>
/// The headless launcher behind the Tauri UI: profiles, checks, the launch flow, the session, the log and an SSE event stream.
/// Holds a password only for the duration of one start; never logs or publishes it.
/// </summary>
public sealed partial class LauncherHost : IAsyncDisposable
{
    public const int LogLimit = 2000;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    private readonly SidecarOptions options;
    private readonly IRemoteServer server;
    private readonly ProfileRepository repository;
    private readonly LauncherSession session;
    private readonly Func<LauncherSession, ILaunchBackend> backendFactory;
    private readonly TimeProvider clock;
    private readonly object sync = new();
    private readonly LinkedList<LogLine> log = new();
    private readonly List<Channel<string>> subscribers = [];
    private readonly HashSet<string> freshSummaries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim operation = new(1, 1);
    private SessionView sessionView = new("idle", null, null, null, null);
    private List<StepView> steps = [];
    private List<CheckView> checks = [];
    private CancellationTokenSource? running;
    private string? secret; // the password of the start in progress, for log redaction only
    private readonly LauncherPackageInfo package;
    private readonly LauncherMods mods;
    private readonly ServerMods serverMods;
    /// <summary>Tests replace the game image check of the galaxy layout path here (<see cref="ServerMods.VerifyGameAsync"/>).</summary>
    internal ServerMods ServerModsForTests => serverMods;

    public LauncherHost(SidecarOptions options, IRemoteServer? server = null, Func<LauncherSession, ILaunchBackend>? backend = null,
        LauncherSession? session = null, TimeProvider? clock = null) : this(options, server, backend, session, clock, null) { }

    /// <summary>Tests substitute the mod bridge (manager root and the py process) here.</summary>
    internal LauncherHost(SidecarOptions options, IRemoteServer? server, Func<LauncherSession, ILaunchBackend>? backend,
        LauncherSession? session, TimeProvider? clock, LauncherMods? mods)
    {
        this.options = options; this.server = server ?? new RemoteServerClient(clock); this.clock = clock ?? TimeProvider.System;
        repository = new ProfileRepository(options.ProfilesDirectory, this.clock);
        package = LauncherPackageInfo.Read(options.PackageDirectory);
        this.mods = mods ?? new LauncherMods(options.PackageDirectory);
        serverMods = new ServerMods(this.mods, this.server, this.clock);
        this.session = session ?? new LauncherSession();
        backendFactory = backend ?? (s => new SessionLaunchBackend(s, this.server, options.SeedRoot));
        this.session.Line += line => { Append(Redact(line.Text), line.Error ? "err" : "out"); if (!line.Error) { RememberTerminal(line.Text); NoteRunLine(line.Text); } };
        this.session.Finished += FinishRun;   // raised before Exited: the crash verdict is in the state that OnExited publishes
        this.session.Exited += OnExited;
        updates = NewUpdates();
    }

    public ProfileRepository Repository => repository;
    public LauncherSession Session => session;

    /// <summary>Set when the profile directory could not be opened at all; the API still runs and shows it.</summary>
    public string? OpenError { get; private set; }

    public void Open()
    {
        // The chosen language first (a tolerant peek at launcher-state.json): Open writes its notes and load errors, and the catch below its
        // error, in that language; after Open the repository's own value is authoritative.
        UiText.SetLauncherLanguage(ProfileRepository.PeekUiLanguage(options.ProfilesDirectory));
        try
        {
            var report = repository.Open(options.MergeProfiles);
            UiText.SetLauncherLanguage(repository.UiLanguage);
            Append(UiText.Tr("Лаунчер {0} запущен из {1} · папка профилей: {2} · профилей: {3}", "Launcher {0} started from {1} · profiles folder: {2} · profiles: {3}",
                package.Label + (package.Revision is { } revision ? " (" + revision[..Math.Min(8, revision.Length)] + ")" : ""), package.Directory, repository.Directory, repository.Profiles.Count), "info");
            foreach (var note in report.Notes) Append(note, "info");
            if (report.LoadError is { } error) Append(error, "err");
            // An upgrade in place carried the profiles of the previous package: they run this package's own client from now on.
            if (package.ClientDirectory is { } ownClient)
                foreach (var name in repository.AdoptPackageClient(ownClient))
                    Append(UiText.Tr("Профиль «{0}» перенесён из прежней версии лаунчера и теперь запускает клиент этой версии", "Profile “{0}” was carried over from the previous launcher version and now runs this version's client", name), "info");
            // The EDO Setup pre-seed (EDO-SETUP-SPEC.md 3.4): consumed once, fills only empty setup fields; never throws.
            var seed = SetupSeed.Consume(options.PackageDirectory, Store, HasPilotSave);
            foreach (var note in seed.Notes) Append(note, "info");
            foreach (var warning in seed.Warnings) Append(warning, "warn");
            // Shown by the setup checklist too (SetupView.Note), not only in the log.
            if (seed.Warnings.Count > 0) seedWarning = string.Join(" ", seed.Warnings);
            // The pilot save folder reaches the profiles that already exist and have none (an upgrade or a re-run of EDO Setup), also when
            // setup was already completed. Always the checklist's folder as the seed left it (the seed refreshes a completed checklist's folder
            // that has no save), so the profiles filled here and the profiles created later (Create, RegisterAsync) get the same folder; only a
            // folder holding a pilot save is shared (ShareSaveFolder). Only when a seed was consumed this start: a player who later set a
            // profile back to the default folder does not get it refilled on every start. Known and accepted: that «back to the default»
            // choice is remembered only until the next seed consumption (a re-run of EDO Setup fills it again).
            if (seed.Consumed) ShareSaveFolder(Store.Load(out _).SaveFolder);
            CleanupUpdates();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException)
        {
            OpenError = UiText.Tr("Папка профилей недоступна ({0}): {1}", "The profiles folder is unavailable ({0}): {1}", options.ProfilesDirectory, error.Message);
            Append(OpenError, "err");
        }
    }

    // ---------------------------------------------------------------- views

    public LauncherStateView State()
    {
        var terminalPackage = TerminalPackage.VerifyCached(options.TerminalPackage);   // hashing stays outside the lock (cached by size and time)
        LaunchProfile[] known; lock (sync) known = repository.Profiles.ToArray();
        var accents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // so does reading the HUD files
        var clients = new Dictionary<string, ClientPlacement>(StringComparer.OrdinalIgnoreCase);   // and the build revisions (cached)
        var packageClient = package.ClientDirectory;
        foreach (var profile in known) { accents[profile.Name] = GameAccentOf(profile); clients[profile.Name] = ClientPlacement.Of(profile, packageClient); }
        lock (sync)
        {
            var profiles = repository.Profiles.Select(p => View(p) with
            {
                Terminal = TerminalOf(p, terminalPackage, accents.GetValueOrDefault(p.Name) ?? HudAccent.Amber),
                Client = clients.GetValueOrDefault(p.Name) ?? ClientPlacement.Of(p, packageClient, _ => null),
                ModsAvailable = mods.Available(p) || mods.Player.Available(p)
            }).ToArray();
            var selected = repository.State.Selected is { } name && profiles.Any(p => ProfileMerge.SameName(p.Name, name)) ? profiles.First(p => ProfileMerge.SameName(p.Name, name)).Name : ProfileRepository.FirstUsable(repository.Profiles)?.Name;
            return new(profiles, selected, sessionView, steps.ToArray(), checks.ToArray(), log.ToArray(), OpenError ?? repository.LoadError, repository.OverflowNotice,
                new LauncherView(package.Label, package.Revision, package.Directory), repository.UiLanguage ?? "auto") { Crash = CrashNoticeLocked() };
        }
    }

    public static ProfileView View(LaunchProfile profile)
    {
        var remote = profile.RemoteSolo is not null;
        var server = ServerPlacement.Of(profile);
        // The server, not the language: two profiles of one pilot differ by server (RU/EN is a setting on the main screen).
        return new(profile.Name, remote, ServerKey.For(profile), ServerKey.Legacy(profile), Initials(profile.Name), server.Short, JsonSerializer.SerializeToNode(profile, ProfileStore.Options)!)
            { Server = server, Pilot = PilotKey.For(profile), CoreChance = CoreChanceOf(profile) };
    }

    private static float? CoreChanceOf(LaunchProfile profile)
        => NativeClientValues.Parse(profile.TestOptIns?.GetValueOrDefault(NativeClientValues.Variable), out _) is { } values
            && values.TryGetValue(NativeClientValues.CoreChance, out var chance) && chance != NativeClientValues.Values.First(v => v.Name == NativeClientValues.CoreChance).StockValue ? chance : null;

    public static string Initials(string name)
    {
        var words = name.Split([' ', '(', ')', '-', '_', '·'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).ToArray();
        var text = string.Concat(words.Take(2).Select(w => char.ToUpperInvariant(w[0])));
        return text.Length > 0 ? text : "ED";
    }

    public SummaryView? Summary(string name)
    {
        var profile = repository.Get(name);
        var key = ServerKey.For(profile);
        if (repository.Server(key)?.Summary is not { } summary) return null;
        bool fresh; lock (sync) fresh = freshSummaries.Contains(key!);
        return new(summary.Commander, summary.Credits, summary.Ship, summary.Location, summary.At, !fresh)
        {
            Administrator = summary.Administrator, PilotEditor = summary.PilotEditor && ConnectionString.IsThisPc(profile.RemoteSolo!)
        };
    }

    /// <summary>
    /// A saved password may only be used for the profile whose current server key (address, e-mail and certificate pin) it was saved
    /// under. Legacy (pin-less) entries are never offered: the shell only deletes them after a successful sign-in of that profile.
    /// </summary>
    public static void RequireVaultKey(LaunchProfile profile, string? vaultKey)
    {
        if (vaultKey is not null && !string.Equals(vaultKey, ServerKey.For(profile), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Tr("Сохранённый пароль относится к другому серверу, почте или сертификату.", "The saved password belongs to another server, e-mail or certificate."));
    }

    /// <summary>
    /// Refreshes the commander card with a saved password (called by the Tauri shell only, never by the WebView). A refused password is
    /// reported as <see cref="RefreshReply.SavedPasswordRejected"/> (the shell then stops refreshing that key for the session); a throttled
    /// sign-in is an error; an old server without the route keeps the cached card.
    /// </summary>
    public async Task<RefreshReply> RefreshSummaryAsync(string name, string password, CancellationToken cancellation, string? vaultKey = null)
    {
        var profile = repository.Get(name);
        RequireVaultKey(profile, vaultKey);
        if (profile.RemoteSolo is not { } remote || ServerKey.For(profile) is not { } key || string.IsNullOrEmpty(password)) return new(Summary(name), false);
        var result = await server.SummaryAsync(remote, password, cancellation);
        if (result.Status is SummaryStatus.Unauthorized)
        {
            Append(UiText.Tr("Сохранённый пароль не подошёл для «{0}»: {1}", "The saved password did not work for “{0}”: {1}", profile.Name, result.Message), "err");
            return new(Summary(name), true);
        }
        if (result.Status is SummaryStatus.Throttled) throw new HostBusyException(result.Message ?? UiText.Tr("Слишком много попыток входа.", "Too many sign-in attempts."));
        if (result.Summary is { } summary)
        {
            repository.Remember(key, summary);
            lock (sync) freshSummaries.Add(key);
        }
        var view = Summary(name);
        Publish("summary", new { name = profile.Name, summary = view });
        return new(view, false);
    }

    /// <summary>The server admin tab (docs/SERVER-ADMIN-TAB.md), called by the Tauri shell only: it holds the password. The server decides everything; this only carries the call over the pinned connection.</summary>
    public async Task<AdminReply> AdminAsync(string name, string password, string? vaultKey, string operation, System.Text.Json.Nodes.JsonObject? arguments, CancellationToken cancellation)
    {
        var profile = repository.Get(name);
        RequireVaultKey(profile, vaultKey);
        if (profile.RemoteSolo is not { } remote) return new(false, 404, null, UiText.Tr("Настройки сервера есть только у профиля с сервером.", "Server settings exist only for a profile with a server."), "unavailable", null);
        if (string.IsNullOrEmpty(password)) return new(false, 401, null, UiText.Tr("Нужен пароль.", "A password is required."), "no_password", null);
        if (operation is "local.start" or "local.stop")
            return await LocalPowerAsync(name, remote, password, operation == "local.start");
        var result = ServerMods.HostOperation(operation) ? await serverMods.AdminAsync(remote, password, operation, arguments, cancellation)
            : await server.AdminAsync(remote, password, operation, arguments, cancellation);
        return new(result.Status == 200, result.Status, result.Data, result.Error, result.Code, result.RetryAfterSeconds);
    }

    /// <summary>What an executed rescue checks on this computer first (tests substitute it).</summary>
    internal IGameInstanceProbe GameProbe { get; set; } = new SystemGameInstanceProbe();

    /// <summary>The executed rescue's requestId rule (docs/ALARM-MODE.md section 5): 8-64 characters [A-Za-z0-9_-].</summary>
    public static bool ValidAlarmRequestId(string? id)
        => id is { Length: >= 8 and <= 64 } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    /// <summary>
    /// Alarm mode (docs/ALARM-MODE.md), called by the Tauri shell only (it holds the password): status, the dry-run plan, or the executed rescue.
    /// The server decides everything; a refusal is a normal reply. An executed rescue is refused here while this launcher runs a check or the
    /// game of the profile (the server refuses an online commander anyway) and without a valid requestId; it is written to the log.
    /// </summary>
    public async Task<AdminReply> AlarmAsync(string name, string password, string? vaultKey, string operation, bool dryRun, string? requestId, CancellationToken cancellation)
    {
        var profile = repository.Get(name);
        RequireVaultKey(profile, vaultKey);
        if (profile.RemoteSolo is not { } remote) return new(false, 404, null, UiText.Tr("Аварийный режим есть только у профиля с сервером.", "Alarm mode exists only for a profile with a server."), "unavailable", null);
        if (string.IsNullOrEmpty(password)) return new(false, 401, null, UiText.Tr("Нужен пароль.", "A password is required."), "no_password", null);
        var execute = operation == "rescue" && !dryRun;
        if (execute)
        {
            if (!ValidAlarmRequestId(requestId)) return new(false, 409, null, UiText.Tr("Нужен номер запроса.", "A request id is required."), "request_id_required", null);
            lock (sync)
            {
                if (Busy && Owns(profile.Name))
                    return new(false, 409, null, UiText.Tr("Игра этого профиля ещё запущена. Сначала закройте её.", "The game of this profile is still running. Close it first."), "online", null);
            }
            // Any game on this computer (started by this launcher or not) or a bootstrapper holding this account's lease: the same "online"
            // reason. The server's own 409 online stays the final guard.
            if (GameProbe.AnyGameRunning() || GameProbe.RemoteAccountBusy(remote))
                return new(false, 409, null, UiText.Tr("Игра запущена на этом компьютере. Сначала закройте её.", "A game is running on this computer. Close it first."), "online", null);
        }
        var result = await server.AlarmAsync(remote, password, operation, dryRun, execute ? requestId : null, cancellation);
        if (execute)
        {
            var destination = result.Data?["destination"];
            Append(result.Status == 200
                ? UiText.Tr("Аварийный режим для «{0}»: командир перенесён на {1} ({2}){3}", "Alarm mode for “{0}”: the commander was moved to {1} ({2}){3}", profile.Name,
                    destination?["stationName"]?.ToString() ?? "?", destination?["systemName"]?.ToString() ?? "?",
                    result.Data?["replayed"] is JsonValue replayed && replayed.TryGetValue<bool>(out var again) && again ? UiText.Tr(" (повтор того же запроса)", " (the same request again)") : "")
                : UiText.Tr("Аварийный режим для «{0}» не выполнен: {1} {2}", "Alarm mode for “{0}” was not run: {1} {2}", profile.Name, result.Status, result.Code ?? result.Error ?? ""),
                result.Status == 200 ? "info" : "err");
        }
        return new(result.Status == 200, result.Status, result.Data, result.Error, result.Code, result.RetryAfterSeconds);
    }

    public async Task<HealthView> HealthAsync(string name, CancellationToken cancellation)
    {
        var profile = repository.Get(name);
        if (profile.RemoteSolo is not { } remote) return new(true, null, null, "local", null);
        var health = await server.HealthAsync(remote, cancellation);
        var view = new HealthView(health.Online, health.Players, health.Protocol, health.Mode, health.Error,
            OperatingSystem.IsWindows() && LocalServerFolder(package.Directory, remote) is { } dir && IsLocalAdmin(dir, remote));
        Publish("health", new { name = profile.Name, health = view });
        return view;
    }

    // ---------------------------------------------------------------- profiles

    public ProfileView Create(LaunchProfile profile)
    {
        lock (sync) { if (Busy) throw Locked(); }
        var view = View(repository.Add(profile));
        // A new profile has no pilot save folder of its own yet: it takes the setup checklist's (EDO Setup's pilotSaveFolder or step 2).
        ShareSaveFolder((Volatile.Read(ref setupState) ?? Store.Load(out _)).SaveFolder, view.Name);
        Changed(UiText.Tr("Профиль «{0}» создан", "Profile “{0}” created", view.Name));
        return view;
    }
    public ProfileView Update(string name, LaunchProfile profile)
    {
        lock (sync) { if (Busy && Owns(name)) throw Locked(); }
        var old = repository.Get(name);
        var next = repository.Update(name, profile, out var orphaned);
        var view = View(next) with { OrphanedServerKeys = orphaned, PasswordFromServerKey = GeneratedKeyBefore(old, next) };
        Changed(UiText.Tr("Профиль «{0}» сохранён", "Profile “{0}” saved", view.Name)); return view;
    }
    /// <summary>The key that holds the generated password after an edit moved the same account of the same server to another address, else null.
    /// Never across a fingerprint change: a saved password must not reach a server with another certificate.</summary>
    private static string? GeneratedKeyBefore(LaunchProfile old, LaunchProfile next) =>
        old.RemoteSolo is { } from && next.RemoteSolo is { } to && GeneratedPilot.Is(from.Email)
        && string.Equals(from.Email, to.Email, StringComparison.OrdinalIgnoreCase)
        && string.Equals(from.CertificateSha256, to.CertificateSha256, StringComparison.OrdinalIgnoreCase)
        && ServerKey.For(old) is { } key && key != ServerKey.For(next) ? key : null;

    /// <summary>The main screen's RU/EN switch: the language of this pilot on every server (<see cref="ProfileRepository.SetLanguage"/>).
    /// Refused while a check or game of one of those profiles runs (the change applies to the next start anyway).</summary>
    public IReadOnlyList<string> SetLanguage(string name, string language)
    {
        var target = repository.Get(name);
        lock (sync)
        {
            if (Busy && sessionView.Profile is { } owner
                && repository.Profiles.Any(p => ProfileMerge.SameName(p.Name, owner) && (ProfileMerge.SameName(p.Name, target.Name) || PilotKey.Same(p, target))))
                throw Locked();
        }
        var changed = repository.SetLanguage(name, language);
        if (changed.Count > 0)
            Changed(UiText.Tr("Язык игры {0} для {1}", "Game language {0} for {1}", string.IsNullOrEmpty(language) ? UiText.Tr("по умолчанию", "default") : language.ToUpperInvariant(),
                string.Join(", ", changed.Select(n => UiText.Tr("«{0}»", "“{0}”", n)))));
        return changed;
    }
    /// <summary>«Ядра в астероидах»: how often the game puts a core asteroid into a ring cell, from the next start on. Null = as in the
    /// original game: the switch leaves the profile, so nothing in the game is touched.</summary>
    public ProfileView SetCoreChance(string name, float? chance)
    {
        lock (sync) { if (Busy && Owns(name)) throw Locked(); }
        var view = View(repository.Edit(name, profile =>
        {
            var values = new Dictionary<string, string>(profile.TestOptIns ?? new Dictionary<string, string>());
            string? text;
            try { text = NativeClientValues.With(values.GetValueOrDefault(NativeClientValues.Variable), NativeClientValues.CoreChance, chance); }
            catch (ArgumentOutOfRangeException) { throw new InvalidDataException(UiText.Tr("Недопустимое значение: {0}", "Value out of range: {0}", chance ?? 0)); }
            if (text is null) values.Remove(NativeClientValues.Variable); else values[NativeClientValues.Variable] = text;
            return profile with { TestOptIns = values.Count == 0 ? null : values };
        }));
        Changed(UiText.Tr("Профиль «{0}» сохранён", "Profile “{0}” saved", view.Name));
        return view;
    }
    public ProfileView Duplicate(string name)
    {
        if (repository.Get(name) is { RemoteSolo: null } old) throw new InvalidDataException(UiText.Tr("Профиль «{0}» старого типа, без сервера: копию сделать нельзя. Сначала подключите его к серверу.",
            "Profile “{0}” is of an old type without a server and cannot be copied. Connect it to a server first.", old.Name));
        var view = View(repository.Duplicate(name)); Changed(UiText.Tr("Создана копия «{0}»", "Copy “{0}” created", view.Name)); return view;
    }
    public IReadOnlyList<string> Delete(string name)
    {
        lock (sync) { if (Busy && Owns(name)) throw Locked(); }
        repository.Delete(name, out var orphaned); Changed(UiText.Tr("Профиль «{0}» удалён", "Profile “{0}” deleted", name)); return orphaned;
    }

    // ---------------------------------------------------------------- registration (MP-10)

    /// <summary>
    /// Creates the account on the server (the password reaches this call from the Tauri shell only), then the profile for it:
    /// the template profile's build folder, game file and language, selected. A failure comes back as a <see cref="RegistrationException"/>.
    /// </summary>
    public async Task<(ProfileView Profile, RegistrationResult Result)> RegisterAsync(string address, string pin, RegistrationRequest request,
        string? templateName, Func<string, string, RegistrationRequest, CancellationToken, Task<RegistrationResult>>? register = null,
        CancellationToken cancellation = default)
    {
        var (normalizedAddress, normalizedPin) = RemoteRegistration.Normalize(address, pin);
        // A named template of the old type still gives its game file and language, never its build folder (TemplateFor).
        var template = templateName is not null && repository.Profiles.Any(p => ProfileMerge.SameName(p.Name, templateName)) ? repository.Get(templateName)
            : repository.Profiles.FirstOrDefault(p => p.RemoteSolo is not null) ?? repository.Profiles.FirstOrDefault();
        repository.RequireStateRead();   // before the server is asked: an account whose profile cannot be saved would be lost to the player
        var result = await (register ?? RemoteRegistration.RegisterAsync)(normalizedAddress, normalizedPin, request, cancellation);
        // A template without a build folder or game file (a fresh PC) is completed from the package build and the setup checklist's game.
        var defaults = await SetupDefaultsAsync(cancellation);
        var completed = TemplateFor(template, defaults.GameExecutable);
        var (list, index) = RemoteRegistration.AddProfile([], completed, normalizedAddress, normalizedPin, result, DefaultBuildDirectory());
        var saved = repository.Upsert(list[index]);
        // The setup checklist's pilot save folder (EDO Setup's pilotSaveFolder or step 2), unless this profile already has its own.
        ShareSaveFolder(defaults.SaveFolder, saved.Name);
        Changed(UiText.Tr("Командир {0} зарегистрирован, профиль «{1}» создан (без пароля)", "Commander {0} registered, profile “{1}” created (no password)", result.CommanderName, saved.Name));
        return (View(saved), result);
    }
    public void Select(string name) { repository.Select(name); PublishState(); }

    // ---------------------------------------------------------------- save gate (RELEASE-ONBOARDING-SPEC.md 2.4, S1)

    /// <summary>Reads the profile's journals folder (read-only). The commander name is returned to the UI only, never logged.</summary>
    public async Task<PilotSaveView> PilotSaveAsync(string name, CancellationToken cancellation)
    {
        var profile = LaunchProfileFor(name);
        var result = await PilotSaves.ScanAsync(profile, options.DefaultJournalsFolder, cancellation);
        return new(result.Folder, result.DefaultFolder, result.Found, result.JournalCount, result.Newest, result.Commander, result.Describe(), PilotSaves.DeveloperOverride(), result.LocalTestPilot);
    }

    /// <summary>Remembers the journals folder for this profile (null or empty = back to the default folder) and re-reads it.</summary>
    public async Task<PilotSaveView> SetPilotSaveFolderAsync(string name, string? folder, CancellationToken cancellation)
    {
        lock (sync) { if (Busy && Owns(name)) throw Locked(); }
        var profile = repository.Get(name);
        var chosen = string.IsNullOrWhiteSpace(folder) ? null : PilotSaves.NormalizeChosenFolder(folder);
        if (!string.Equals(profile.PilotSaveFolder, chosen, StringComparison.OrdinalIgnoreCase))
        {
            repository.SetPilotSaveFolder(name, chosen);
            Changed(chosen is null ? UiText.Tr("«{0}»: папка журналов — по умолчанию", "“{0}”: journals folder is the default one", profile.Name)
                : UiText.Tr("«{0}»: папка журналов {1}", "“{0}”: journals folder {1}", profile.Name, PilotSaves.Display(chosen)));
        }
        var view = await PilotSaveAsync(name, cancellation);
        Append(UiText.Tr("«{0}»: {1}", "“{0}”: {1}", profile.Name, view.Message), view.Found ? "info" : "err");
        return view;
    }

    public async Task<JsonNode> ManageMods(string name, JsonObject request, CancellationToken cancellation)
    {
        if (!await operation.WaitAsync(0,cancellation)) throw Locked();
        try {
            lock(sync) { if(Busy) throw Locked(); }
            var profile = repository.Get(name);
            if (!mods.Available(profile)) return await mods.Player.Execute(profile, request, cancellation);
            if (request["action"]?.GetValue<string>() == "delete" || request["data"]?.GetValue<string>()?.Length > 349528)
                throw new InvalidDataException("P1 does not support deletion or packages larger than 256 KiB.");
            var legacy = await mods.Execute(profile, request, cancellation);
            legacy["legacy"] = true;
            legacy["canRemove"] = false;
            return legacy;
        } finally { operation.Release(); }
    }

    // ---------------------------------------------------------------- server mod sets (docs/mods/SERVER-MODS-S1.md)

    /// <summary>Before Play: whether this server's experimental mods still need the one-time «Понятно» (owner decision Q2).</summary>
    public Task<ServerModsNotice> ServerModsNoticeAsync(string name, CancellationToken cancellation) => serverMods.NoticeAsync(repository.Get(name), cancellation);

    public void AcknowledgeServerMods(string name)
    {
        var profile = repository.Get(name);
        serverMods.Acknowledge(profile);
        Append(UiText.Tr("«{0}»: экспериментальные моды сервера подтверждены", "“{0}”: the server's experimental mods were confirmed", profile.Name), "info");
    }

    /// <summary>The admin section's library, import and dry run. Serialized with Play and the P1 window; never while a game of this launcher runs.</summary>
    public Task<JsonNode> ServerModsLibraryAsync(CancellationToken cancellation) => Exclusive(() => serverMods.LibraryAsync(cancellation), cancellation);
    public Task<JsonNode> ImportServerModAsync(byte[] data, CancellationToken cancellation) => Exclusive(() => serverMods.ImportAsync(data, cancellation), cancellation);
    public Task<JsonNode> ComposeServerModsAsync(string name, IReadOnlyList<string> packages, CancellationToken cancellation)
        => Exclusive(() => serverMods.ComposeAsync(repository.Get(name), packages, cancellation), cancellation);

    private async Task<JsonNode> Exclusive(Func<Task<JsonNode>> action, CancellationToken cancellation)
    {
        if (!await operation.WaitAsync(0, cancellation)) throw Locked();
        try { lock (sync) { if (Busy) throw Locked(); } return await action(); }
        finally { operation.Release(); }
    }

    private bool Busy => sessionView.State is "checking" or "starting" or "running" or "stopping";
    private bool Owns(string name) => sessionView.Profile is { } owner && ProfileMerge.SameName(owner, name);
    private static HostBusyException Locked() => new(UiText.Tr("Профиль занят: идёт проверка или игра. Сначала остановите её.", "The profile is busy: a check or a game is running. Stop it first."));
    /// <summary>The old profile type without a server: kept and shown, never started (its launch path lives on in Launcher.Core for the WPF window).</summary>
    private static LaunchProfile WithServer(LaunchProfile profile) => profile.RemoteSolo is not null ? profile
        : throw new InvalidDataException(UiText.Tr("Профиль «{0}» старого типа, без сервера, и больше не запускается. Подключите его к серверу или удалите.",
            "Profile “{0}” is of an old type without a server and can no longer be started. Connect it to a server or delete it.", profile.Name));
    private void Changed(string note) { Append(note, "info"); PublishState(); }

    // ---------------------------------------------------------------- check and start

    public async Task<IReadOnlyList<CheckView>> CheckAsync(string name, CancellationToken cancellation)
    {
        var profile = WithServer(LaunchProfileFor(name));
        await Begin("checking", profile, UiText.Tr("Проверка «{0}»", "Checking “{0}”", profile.Name), cancellation);
        try
        {
            try { profile = await serverMods.CheckLayoutAsync(profile, running!.Token); }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                var skipped = UiText.Tr("Пропущено", "Skipped");
                lock (sync)
                {
                    checks = checks.Select(c => c.Id == "game" ? c with { Status = "failed", Detail = error.Message }
                        : c with { Status = "skipped", Detail = skipped }).ToList();
                    steps = steps.Select(s => s.Id == LaunchFlow.Checks ? s with { Status = "failed", Detail = error.Message }
                        : s with { Status = "skipped", Detail = skipped }).ToList();
                }
                SetSession(new("idle", profile.Name, error.Message, null, null));
                return checks.ToArray();
            }
            var result = await new LaunchFlow(backendFactory(session)).RunAsync(profile, null, true, null, StepProgress(), CheckProgress(), running!.Token);
            SetSession(new("idle", profile.Name, result.Ok ? UiText.Tr("Проверка пройдена", "Check passed") : result.Message, null, null));
            return checks.ToArray();
        }
        catch (OperationCanceledException) { SetSession(new("idle", profile.Name, UiText.Tr("Проверка отменена", "Check cancelled"), null, null)); return checks.ToArray(); }
        catch (Exception error) { SetSession(new("failed", profile.Name, UiText.Tr("Проверка не удалась: {0}", "Check failed: {0}", error.Message), null, null)); throw; }
        finally { End(); }
    }

    /// <param name="vaultKey">Set by the Tauri shell when <paramref name="password"/> came from the saved-password vault: it must be this
    /// profile's server key, so a saved password is never sent to another server.</param>
    public async Task<StartReply> StartAsync(string name, string? password, CancellationToken cancellation, string? vaultKey = null)
    {
        var profile = WithServer(LaunchProfileFor(name));
        var key = ServerKey.For(profile);
        RequireVaultKey(profile, vaultKey);
        await Begin("starting", profile, UiText.Tr("Запуск «{0}»", "Starting “{0}”", profile.Name), cancellation);
        WatchRun(profile);
        secret = string.IsNullOrEmpty(password) ? null : password;
        session.Terminal = TerminalFor(profile);
        string? modWarning = null;
        try
        {
            // A server that owns a mod set decides the mods (docs/mods/SERVER-MODS-S1.md 6); the P1 selection is not used for this launch.
            var serverSet = await serverMods.PrepareAsync(profile, password, note => Append(note, "info"), running!.Token);
            if(serverSet.Active) {
                profile = serverSet.ApplyTo(profile);
                Append(UiText.Tr("Моды сервера установлены. Обновлено файлов: {0}", "Server mods installed. Files updated: {0}", serverSet.Patched),"info");
            }
            // The preinstalled galaxy layout is independent of client visuals. A server-owned visual set wins.
            if ((!serverSet.Active || serverSet.LayoutOnly) && mods.Player.HasRecords(profile)) {
                Append(UiText.Tr("Проверка визуальных модов", "Checking visual mods"), "info");
                var resultMods = await mods.Player.Execute(profile, new JsonObject { ["action"] = "prepare" }, running!.Token);
                Append(UiText.Tr("Моды проверены. Обновлено файлов: {0}", "Mods verified. Files updated: {0}",
                    resultMods["patched"]?.GetValue<int>() ?? 0), "info");
            }
            else if(!serverSet.Active && mods.Available(profile) && mods.HasRecords(profile)) {
                // A profile that never enabled or applied a mod launches stock: no Python, no SSH, no TEST pairing.
                Append(UiText.Tr("Проверка ресурсов модов", "Checking mod resources"),"info");
                var prepared=await mods.Prepare(profile,running!.Token);
                if(prepared.Game is {} game)
                    profile=profile with { SettingsSourceExecutable=profile.GameExecutable, GameExecutable=game };
                Append(UiText.Tr("Ресурсы проверены. Обновлено файлов: {0}", "Resources verified. Files updated: {0}", prepared.Patched),"info");
                if(prepared.ServerStillPaired) {
                    modWarning=UiText.Tr("На TEST сейчас есть игроки, поэтому сервер всё ещё настроен под моды. Запущен обычный клиент без модов; сервер вернётся к стоку при следующем «Играть», когда TEST будет свободен.",
                        "TEST has players online, so the server is still paired for mods. The stock client was started without mods; the server returns to stock on the next Play while TEST is free.");
                    Append(modWarning,"err");
                }
            }
            // Only now is the game folder final: mods can switch the launch to another copy.
            if (session.Terminal is not null && !ClearPlayerReShade(profile.GameExecutable)) session.Terminal = null;
            var result = await new LaunchFlow(backendFactory(session)).RunAsync(profile, password, false, repository.Server(key)?.AccountId,
                StepProgress(), CheckProgress(), running!.Token);
            if (result.Summary is { } summary && key is not null)
            {
                try
                {
                    repository.Remember(key, summary);
                    lock (sync) freshSummaries.Add(key);
                    Publish("summary", new { name = profile.Name, summary = Summary(profile.Name) });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Append(UiText.Tr("Карточка командира не сохранена: {0}", "Commander card not saved: {0}", error.Message), "err"); }
            }
            if (result.Ok)
            {
                if(profile.RemoteSolo is {} remote && key is not null)
                {
                    var warning=GameSettingsSeed.Remember(options.SeedRoot,profile.GameExecutable,remote.CertificateSha256,
                        result.Summary?.AccountId??repository.Server(key)?.AccountId);
                    if(warning is not null) Append(warning,"err");
                }
                SetSession(new("running", profile.Name, UiText.Tr("Игра запущена", "Game started"), clock.GetUtcNow(), null));
                Append(UiText.Tr("Игра запущена", "Game started"), "info");
                if (session.Terminal is not null)
                    Append(session.TerminalPassed ? UiText.Tr("Терминал командира ({0}) включён для этого запуска.", "Commander terminal ({0}) is on for this launch.", session.Terminal.Settings.Hotkey)
                        : UiText.Tr("Терминал не включён: клиентская сборка этого профиля его не поддерживает.", "Terminal not enabled: the client build of this profile does not support it."), session.TerminalPassed ? "info" : "err");
                // The owner may already have exited between its PID line and this point; OnExited ignored it while "starting".
                if (!session.Active && session.LastExitCode is int code) ReportExit(code);
            }
            else
            {
                SetSession(new("failed", profile.Name, result.Message, null, session.LastExitCode));
                Append(UiText.Tr("Запуск остановлен: {0}", "Launch stopped: {0}", result.Message), "err");
            }
            return new(result.Ok, result.Authenticated, Redact(result.Message), key, modWarning);
        }
        catch (OperationCanceledException)
        {
            if (session.Active) await StopCoreAsync();
            SetSession(new("idle", profile.Name, UiText.Tr("Запуск отменён", "Launch cancelled"), null, null));
            return new(false, false, UiText.Tr("Запуск отменён", "Launch cancelled"), key);
        }
        catch (Exception error)
        {
            if (session.Active) await StopCoreAsync();
            var message = UiText.Tr("Запуск не удался: {0}", "Launch failed: {0}", error.Message);
            SetSession(new("failed", profile.Name, message, null, session.LastExitCode));
            Append(message, "err");
            return new(false, false, Redact(message), key);
        }
        finally { secret = null; ForgetFailedStart(); End(); }
    }

    // ---------------------------------------------------------------- personal terminal

    /// <summary>Why this profile cannot run the terminal, or null. A profile of the old type has no server data for it (it would show mock data).</summary>
    public string? TerminalUnavailable(LaunchProfile profile) => TerminalUnavailable(profile, TerminalPackage.VerifyCached(options.TerminalPackage));
    private static string? TerminalUnavailable(LaunchProfile profile, string? packageProblem) =>
        profile.RemoteSolo is null ? UiText.Tr("У этого профиля нет сервера, а терминал показывает данные сервера.", "This profile has no server, and the terminal shows server data.")
        : packageProblem is { } problem ? UiText.Tr("Терминал недоступен: {0}.", "Terminal unavailable: {0}.", problem) : null;

    private TerminalView TerminalOf(LaunchProfile profile, string? packageProblem, string gameAccent) => new(repository.Terminal(profile.Name), TerminalUnavailable(profile, packageProblem), gameAccent);

    /// <summary>The colour «Как в игре» gives this profile now (the card shows it; the launch reads it again after the settings step).</summary>
    private string GameAccentOf(LaunchProfile profile) => profile.RemoteSolo is { } remote && ServerKey.For(profile) is { } key
        ? GameSettingsSeed.HudAccentFor(options.SeedRoot, profile.GameExecutable, remote.CertificateSha256, repository.Server(key)?.AccountId) : HudAccent.Amber;

    /// <summary>What the next start passes to the bootstrapper: null when off or unavailable (the launch then runs exactly as before).</summary>
    private TerminalLaunch? TerminalFor(LaunchProfile profile)
    {
        var settings = repository.Terminal(profile.Name);
        if (!settings.Enabled) return null;
        // full hashes at launch, never the cache
        if (TerminalUnavailable(profile, TerminalPackage.Verify(options.TerminalPackage)) is { } reason) { if (profile.RemoteSolo is not null) Append(reason, "err"); return null; }
        // EDO's interface language (launcher-wide; auto leaves Language empty and the terminal follows the game).
        return new(options.TerminalPackage, settings with { UiLanguage = repository.UiLanguage ?? "" });
    }

    /// <summary>Makes room for the terminal's ReShade (<see cref="PlayerReShade"/>). In the game copy EDO Setup made, the player's own ReShade is
    /// renamed; any other game folder is the player's and stays untouched. False: the terminal cannot run in this launch (the game still starts).</summary>
    private bool ClearPlayerReShade(string executable)
    {
        if (Path.GetDirectoryName(executable) is not { } folder || PlayerReShade.Find(folder) is not { Count: > 0 } found) return true;
        var names = string.Join(", ", found);
        if (!IsSetupCopy(folder))
        {
            Append(UiText.Tr("F10 в этом запуске не работает: в папке игры стоит свой ReShade ({0}). Уберите его из {1}.",
                "F10 does not work in this launch: the game folder has its own ReShade ({0}). Remove it from {1}.", names, folder), "err");
            return false;
        }
        try
        {
            PlayerReShade.SetAside(folder, found);
            Append(UiText.Tr("В копии игры отключён чужой ReShade: он мешал F10. Файлы переименованы, в конец имени добавлено {1}: {0}.",
                "Another ReShade in the game copy was switched off because it blocked F10. The files were renamed with {1} at the end: {0}.", names, PlayerReShade.Suffix), "info");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Append(UiText.Tr("F10 в этом запуске не работает: чужой ReShade ({0}) не удалось отключить: {1}",
                "F10 does not work in this launch: the other ReShade ({0}) could not be switched off: {1}", names, error.Message), "err");
            return false;
        }
    }

    /// <summary>EDO's interface language for the launcher, the terminal (next launch) and the server's terminal texts: auto, en or ru (the offered languages, TerminalSettings.OfferedUiLanguages).</summary>
    public string SetUiLanguage(string language)
    {
        repository.SetUiLanguage(language);
        UiText.SetLauncherLanguage(repository.UiLanguage);
        PublishState();
        return repository.UiLanguage ?? "auto";
    }

    public ProfileView SetTerminal(string name, TerminalSettings settings)
    {
        lock (sync) { if (sessionView.State is "starting" or "running" && sessionView.Profile is { } active && ProfileMerge.SameName(active, name)) throw new HostBusyException(UiText.Tr("Настройки терминала меняются, когда игра этого профиля не запущена.", "Terminal settings can be changed only while the game of this profile is not running.")); }
        if (TerminalHotkey.Refusal(settings.Hotkey) is { } refusal) throw new InvalidDataException(refusal);   // only the UI's choice is checked: older stored values are clamped to the default
        repository.SetTerminal(name, settings);
        var profile = repository.Get(name);
        Publish("state", State());
        return View(profile) with { Terminal = TerminalOf(profile, TerminalPackage.VerifyCached(options.TerminalPackage), GameAccentOf(profile)) };
    }

    /// <summary>The bootstrapper's last line after the game exits: the appearance left in the terminal (clamped); on/off stays the launcher's.</summary>
    internal void RememberTerminal(string line)
    {
        if (TerminalSettings.FromReport(line) is not { } reported) return;
        string? name; lock (sync) name = sessionView.Profile;
        if (name is null) return;
        try
        {
            var current = repository.Terminal(name);
            repository.SetTerminal(name, TerminalSettings.AfterGame(reported, current, session.TerminalAccentDropped));
            Append(UiText.Tr("Вид терминала сохранён для профиля «{0}».", "Terminal look saved for profile “{0}”.", name), "info");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException)
        { Append(UiText.Tr("Вид терминала не сохранён: {0}", "Terminal look not saved: {0}", error.Message), "err"); }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? pending; lock (sync) pending = running;
        // Before the game has started (checks, password, settings, login) Stop cancels the start, which cleans up itself.
        if (pending is not null && !(session.Active && session.GameStarted))
        {
            try { pending.Cancel(); } catch (ObjectDisposedException) { } // the start just ended on its own
            return;
        }
        if (!session.Active) return;
        await StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        var profile = sessionView.Profile;
        SetSession(new("stopping", profile, UiText.Tr("Остановка и очистка…", "Stopping and cleaning up…"), sessionView.StartedAt, null));
        try
        {
            var wait = session.StopAsync();
            if (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(30))) != wait)
            { SetSession(new("stopping", profile, UiText.Tr("Ждём штатную остановку загрузчика…", "Waiting for the bootstrapper to stop gracefully…"), sessionView.StartedAt, null)); await wait; }
            else await wait;
            SetSession(new("stopped", profile, UiText.Tr("Игра остановлена, очистка выполнена", "Game stopped, cleanup done"), null, 0));
        }
        catch (InvalidOperationException error) { SetSession(new("failed", profile, UiText.Tr("Остановка не подтверждена: {0}", "Stop not confirmed: {0}", error.Message), null, session.LastExitCode)); }
    }

    private void OnExited(int code)
    {
        lock (sync) { if (sessionView.State is not ("running" or "stopping")) return; }
        ReportExit(code);
    }

    private void ReportExit(int code)
    {
        var reason = session.LastErrorLine;
        if (code == 0) SetSession(new("stopped", sessionView.Profile, UiText.Tr("Игра закрыта", "Game closed"), null, 0));
        else SetSession(new("failed", sessionView.Profile, UiText.Tr("Загрузчик завершился с кодом {0}", "The bootstrapper exited with code {0}", code) + (reason is { Length: > 0 } ? ": " + Redact(reason) : ""), null, code));
        Append(UiText.Tr("Загрузчик завершился, код {0}", "The bootstrapper exited, code {0}", code), code == 0 ? "info" : "err");
    }

    private async Task Begin(string state, LaunchProfile profile, string header, CancellationToken cancellation)
    {
        if (!await operation.WaitAsync(0, cancellation)) throw new HostBusyException(UiText.Tr("Уже идёт проверка или запуск.", "A check or a launch is already running."));
        if (session.Active) { operation.Release(); throw new HostBusyException(UiText.Tr("Игра уже запущена этим лаунчером. Сначала остановите её.", "The game is already running from this launcher. Stop it first.")); }
        lock (sync)
        {
            running = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            steps = LaunchFlow.Pending(profile.RemoteSolo is not null).Select(StepViewOf).ToList();
            checks = LaunchCheckItem.Pending(profile.RemoteSolo is not null).Select(CheckViewOf).ToList();
        }
        Append(header, "attempt");
        SetSession(new(state, profile.Name, null, null, null));
    }

    private void End()
    {
        lock (sync) { running?.Dispose(); running = null; }
        operation.Release();
        PublishState();
    }

    private IProgress<LaunchStep> StepProgress() => new SyncProgress<LaunchStep>(step =>
    {
        lock (sync) { var i = steps.FindIndex(s => s.Id == step.Id); if (i >= 0) steps[i] = StepViewOf(step) with { Detail = Redact(step.Detail) }; }
        PublishState();
    });
    private IProgress<LaunchCheckItem> CheckProgress() => new SyncProgress<LaunchCheckItem>(item =>
    {
        lock (sync) { var i = checks.FindIndex(c => c.Id == item.Id); if (i >= 0) checks[i] = CheckViewOf(item); }
        PublishState();
    });
    private static StepView StepViewOf(LaunchStep s) => new(s.Id, s.Title, s.Status.ToString().ToLowerInvariant(), s.Detail);
    private static CheckView CheckViewOf(LaunchCheckItem c) => new(c.Id, c.Title, c.Status.ToString().ToLowerInvariant(), c.Detail);

    /// <summary>Progress that runs inline (no SynchronizationContext hop), so steps arrive in order.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }

    private void SetSession(SessionView view) { lock (sync) sessionView = view with { Message = view.Message is null ? null : Redact(view.Message) }; PublishState(); }

    // ---------------------------------------------------------------- log and events

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    private string? Redact(string? text) => text is not null && secret is { Length: > 0 } s && text.Contains(s, StringComparison.Ordinal) ? text.Replace(s, "***", StringComparison.Ordinal) : text;

    public void Append(string text, string kind)
    {
        text = Redact(text);
        var line = new LogLine(clock.GetUtcNow(), text.Length <= 2048 ? text : text[..2048], kind);
        lock (sync) { log.AddLast(line); while (log.Count > LogLimit) log.RemoveFirst(); }
        Publish("log", line);
    }

    public ChannelReader<string> Subscribe(CancellationToken cancellation)
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (sync) subscribers.Add(channel);
        channel.Writer.TryWrite(Frame("state", State()));
        cancellation.Register(() => { lock (sync) subscribers.Remove(channel); channel.Writer.TryComplete(); });
        return channel.Reader;
    }

    private void PublishState() => Publish("state", State());

    private void Publish(string name, object data)
    {
        var frame = Frame(name, data);
        Channel<string>[] targets; lock (sync) targets = subscribers.ToArray();
        foreach (var target in targets) target.Writer.TryWrite(frame);
    }

    public static string Frame(string name, object data) => "event: " + name + "\ndata: " + JsonSerializer.Serialize(data, Json) + "\n\n";

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch (InvalidOperationException) { }
        Channel<string>[] targets; lock (sync) { targets = subscribers.ToArray(); subscribers.Clear(); }
        foreach (var target in targets) target.Writer.TryComplete();
    }
}
