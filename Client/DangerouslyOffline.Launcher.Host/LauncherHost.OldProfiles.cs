using System.Text.Json;
using System.Text.RegularExpressions;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>What the launcher can do by itself about profiles of the old type (docs/release/OLD-PROFILES.md).</summary>
/// <param name="State">none: nothing to do or not this launcher's business (no old profile, no server of this installation);
/// register: a pilot can be created, the shell supplies the password saved under <paramref name="ServerKey"/>; tidy: this server's profile
/// exists already, the old ones only have to go; blocked: <paramref name="Message"/> says why not.</param>
public sealed record OldProfilesPlan(string State, string? ServerKey = null, string? Message = null, bool Retry = false);

/// <summary>The outcome. <paramref name="Commander"/> is set only when a pilot was created or found again. <paramref name="Code"/> «duplicate»:
/// the server refused this password and has the account, so a password generated for this very call is worthless.</summary>
public sealed record OldProfilesReply(string State, string? ServerKey = null, string? Profile = null, string? Commander = null,
    string? Message = null, bool Retry = false, string? Code = null);

public sealed partial class LauncherHost
{
    private readonly SemaphoreSlim oldProfilesGate = new(1, 1);
    private const string DefaultCommander = "Commander";

    public async Task<OldProfilesPlan> PlanOldProfilesAsync(CancellationToken cancellation)
    {
        await oldProfilesGate.WaitAsync(cancellation);
        try { return (await PlanOldProfiles(cancellation)).Plan; }
        finally { oldProfilesGate.Release(); }
    }

    /// <summary>
    /// Turns the profiles of the old type into one pilot on the server of this installation: the pilot is registered with the generated
    /// password, its profile is saved, and only then the old profiles go (profiles.json is copied to the backups first). Everything is decided
    /// again here; the plan the shell saw is no permission. An interrupted run is finished by the next one: the e-mail and the password are
    /// the same, so the account made before is signed in to.
    /// </summary>
    public async Task<OldProfilesReply> ConvertOldProfilesAsync(string? password, CancellationToken cancellation,
        Func<string, string, RegistrationRequest, CancellationToken, Task<RegistrationResult>>? register = null, string? serverKey = null)
    {
        await oldProfilesGate.WaitAsync(cancellation);
        try
        {
            var (plan, remote, game) = await PlanOldProfiles(cancellation);
            if (plan.State is not ("register" or "tidy")) return new(plan.State, Message: plan.Message, Retry: plan.Retry);
            repository.RequireStateRead();
            if (plan.State == "tidy")
            {
                var kept = ProfileAt(remote!)!;
                RemoveOldProfiles(kept.Name, UsableSelection(remote!));
                return new("done", ServerKey.For(kept), kept.Name);
            }
            // The password was saved for the server of the shell's plan; a server replaced since then gets it only after a new plan.
            if (serverKey is not null && serverKey != plan.ServerKey)
                return new("blocked", Message: UiText.Tr("Локальный сервер только что изменился. Нажмите «Повторить».", "The local server has just changed. Press «Retry»."), Retry: true);
            if (password is not { Length: 64 } || !password.All(char.IsAsciiHexDigit)) throw new InvalidDataException("A generated password is required.");
            var template = repository.Profiles.Where(p => p.RemoteSolo is null)
                .OrderByDescending(p => repository.State.Selected is { } selected && ProfileMerge.SameName(p.Name, selected)).First();
            CommanderSummary summary;
            try { summary = await LocalPilotAsync(remote!, password, template, register ?? RemoteRegistration.RegisterAsync, cancellation); }
            catch (RegistrationException error)
            { return new("blocked", Message: error.Message, Retry: error.Failure is not (RegistrationFailure.Closed or RegistrationFailure.InviteRejected or RegistrationFailure.Duplicate),
                Code: error.Failure == RegistrationFailure.Duplicate ? "duplicate" : null); }
            var commander = summary.Commander ?? DefaultCommander;
            var (list, index) = RemoteRegistration.AddProfile([], TemplateFor(template, game), remote!.Address, remote.CertificateSha256,
                new RegistrationResult(summary.AccountId ?? "", remote.Email, commander, "", "", ""), DefaultBuildDirectory());
            var before = UsableSelection(remote);
            var saved = repository.Upsert(list[index]);
            ShareSaveFolder(template.PilotSaveFolder ?? (await SetupDefaultsAsync(cancellation)).SaveFolder, saved.Name);
            var key = ServerKey.For(saved)!;
            repository.Remember(key, summary);
            lock (sync) freshSummaries.Add(key);
            RemoveOldProfiles(saved.Name, before);
            return new("done", key, saved.Name, commander);
        }
        finally { oldProfilesGate.Release(); }
    }

    private async Task<(OldProfilesPlan Plan, RemoteSoloProfile? Remote, string? Game)> PlanOldProfiles(CancellationToken cancellation)
    {
        (OldProfilesPlan, RemoteSoloProfile?, string?) Nothing() => (new("none"), null, null);
        if (OpenError is not null || repository.LoadError is not null || repository.Profiles.All(p => p.RemoteSolo is not null)) return Nothing();
        if (LocalServerRemote(package.Directory) is not { } remote || LocalServerFolder(package.Directory, remote) is not { } folder) return Nothing();
        lock (sync) { if (Busy) return Nothing(); }
        if (ProfileAt(remote) is not null) return (new("tidy"), remote, null);
        var setup = LoadSetup();
        // The player chose another server in the checklist: their pilot belongs there.
        if (setup.Server is { } chosen && !string.Equals(new ConnectionInfo(chosen.Host, chosen.Port, chosen.Pin, null).Address, remote.Address, StringComparison.OrdinalIgnoreCase))
            return Nothing();
        var game = (await SetupDefaultsAsync(cancellation)).GameExecutable;
        if (game is null)
            return (new("blocked", Message: UiText.Tr("Сначала укажите папку игры в настройке лаунчера.", "Choose the game folder in the launcher setup first."), Retry: true), remote, null);
        if (!NoOtherPilot(folder, remote.Email))
            return (new("blocked", Message: UiText.Tr("На сервере этого компьютера уже есть пилот. Подключите профиль к серверу с его почтой и паролем.",
                "The server on this PC already has a pilot. Connect the profile to the server with that pilot's e-mail and password.")), remote, null);
        return (new("register", ServerKey.For(new LaunchProfile { RemoteSolo = remote })), remote, game);
    }

    /// <summary>The server of this installation, with the e-mail of the pilot the launcher creates there. One address per server
    /// certificate: a second run finds the same account instead of making another.</summary>
    internal static RemoteSoloProfile? LocalServerRemote(string package)
    {
        if (UpdateService.RootOf(package) is not { } root) return null;
        try
        {
            using var installed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Server", "config", "install.json")));
            using var connection = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Server", "data", "server", "game-client.json")));
            if (connection.RootElement.GetProperty("certificateSha256").GetString() is not { Length: 64 } pin || !pin.All(char.IsAsciiHexDigit)) return null;
            pin = pin.ToLowerInvariant();
            var address = new ConnectionInfo("127.0.0.1", installed.RootElement.GetProperty("gamePort").GetInt32(), pin, null).Address;
            return new RemoteSoloProfile(address, pin, GeneratedPilot.EmailFor(pin));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>A profile for exactly this server. One with another fingerprint belongs to a server that was here before a reinstallation.</summary>
    private LaunchProfile? ProfileAt(RemoteSoloProfile remote) => repository.Profiles.FirstOrDefault(p => p.RemoteSolo is { } r
        && string.Equals(r.Address, remote.Address, StringComparison.OrdinalIgnoreCase)
        && string.Equals(r.CertificateSha256, remote.CertificateSha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>The selected profile when it has a server that can still answer: the conversion must not move the player away from it.</summary>
    private string? UsableSelection(RemoteSoloProfile remote) => repository.Profiles.FirstOrDefault(p => repository.State.Selected is { } selected
        && ProfileMerge.SameName(p.Name, selected) && p.RemoteSolo is { } r
        && !(string.Equals(r.Address, remote.Address, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(r.CertificateSha256, remote.CertificateSha256, StringComparison.OrdinalIgnoreCase)))?.Name;

    /// <summary>Reads the accounts of the local server from its state file, or from the previous one after a power cut (as
    /// <see cref="IsLocalAdmin"/>). A state that cannot be read counts as «there may be a pilot»; a server without a state has none.</summary>
    internal static bool NoOtherPilot(string folder, string email)
    {
        var state = Path.Combine(folder, "data", "workspace", "state.json");
        var backup = state + ".bak";
        if (!File.Exists(state) && !File.Exists(backup)) return true;
        foreach (var file in new[] { state, backup })
            try
            {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return Core.OfflineWorkspace.NoPilotBesides(input, email);
            }
            catch (Exception e) when (e is FileNotFoundException or JsonException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return false;
    }

    /// <summary>Registers the pilot with the first offered start, ship and body, or signs in to the account an interrupted run left.</summary>
    private async Task<CommanderSummary> LocalPilotAsync(RemoteSoloProfile remote, string password, LaunchProfile template,
        Func<string, string, RegistrationRequest, CancellationToken, Task<RegistrationResult>> register, CancellationToken cancellation)
    {
        var earlier = await server.SummaryAsync(remote, password, cancellation);
        if (earlier is { Status: SummaryStatus.Ok, Summary: { } known }) return known;
        if (earlier.Status == SummaryStatus.Unreachable)
            throw new RegistrationException(RegistrationFailure.Unreachable, UiText.Tr(
                "Локальный сервер не отвечает. Запустите его ярлыком «EDO Server - Start» на рабочем столе, подождите минуту и нажмите «Повторить».",
                "The local server does not answer. Start it with the desktop shortcut «EDO Server - Start», wait a minute and press «Retry»."));
        // Too many calls: whether the account exists is not known yet, so nothing may be registered.
        if (earlier.Status == SummaryStatus.Throttled)
            throw new RegistrationException(RegistrationFailure.RateLimited, earlier.Message ?? UiText.Tr("Сервер просит подождать. Нажмите «Повторить» через минуту.",
                "The server asks to wait. Press «Retry» in a minute."));
        if (earlier.Status != SummaryStatus.Unauthorized)
            throw new RegistrationException(RegistrationFailure.ServerError, UiText.Tr("Локальный сервер не смог проверить вход. Нажмите «Повторить».",
                "The local server could not check the sign-in. Press «Retry»."));
        var offered = await (options.ServerOptions ?? RemoteRegistration.GetOptionsAsync)(remote.Address, remote.CertificateSha256, cancellation);
        if (!offered.Open || offered.InviteRequired || offered.Starts.FirstOrDefault(s => s.Available) is not { } start
            || offered.Ships.FirstOrDefault(s => s.Available) is not { } ship || offered.Genders.Count == 0)
            throw new RegistrationException(RegistrationFailure.Closed, UiText.Tr("Регистрация на локальном сервере закрыта.", "Registration on the local server is closed."));
        var name = await CommanderNameAsync(template, offered, cancellation);
        try { await RegisterAs(name); }
        catch (RegistrationException error) when (error.Failure is RegistrationFailure.Rejected or RegistrationFailure.Duplicate)
        {
            // The server may refuse a name its published pattern allows. A taken e-mail is refused again with any name.
            try { await RegisterAs(DefaultCommander); }
            catch (RegistrationException again) when (again.Failure == RegistrationFailure.Duplicate)
            {
                throw new RegistrationException(RegistrationFailure.Duplicate, UiText.Tr(
                    "Лаунчер уже создавал пилота на этом сервере, но для этого адреса в Windows нет его пароля. Прогресс пилота на сервере цел.",
                    "The launcher already made a pilot on this server, but Windows has no password of that pilot for this address. The pilot's progress on the server is intact."));
            }
        }
        async Task RegisterAs(string commander)
        {
            using var request = new RegistrationRequest
            {
                Email = remote.Email, Password = password.ToCharArray(), CommanderName = commander,
                Gender = offered.Genders[0], StartId = start.Id, ShipId = ship.Id
            };
            await register(remote.Address, remote.CertificateSha256, request, cancellation);
        }
        var login = await server.SummaryAsync(remote, password, cancellation);
        return login is { Status: SummaryStatus.Ok, Summary: { } summary } ? summary
            : throw new RegistrationException(RegistrationFailure.ServerError, login.Message ?? UiText.Tr("Сервер не подтвердил вход нового пилота.", "The server did not confirm the new pilot's sign-in."));
    }

    /// <summary>The player's own commander name from the game journals when the server takes it, else a plain one (the pilot editor renames).</summary>
    private async Task<string> CommanderNameAsync(LaunchProfile template, RegistrationOptions offered, CancellationToken cancellation)
    {
        var folder = template.PilotSaveFolder ?? (await SetupDefaultsAsync(cancellation)).SaveFolder;
        var name = (await PilotSaves.ScanAsync(template with { PilotSaveFolder = folder }, options.DefaultJournalsFolder, cancellation)).Commander?.Trim();
        return name is not null && name.Length >= offered.NameMinLength && name.Length <= offered.NameMaxLength
            && (offered.NamePattern is not { } pattern || Regex.IsMatch(name, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) ? name : DefaultCommander;
    }

    /// <summary>Every profile of the old type goes; profiles.json with them stays in the backups folder. The player stays on
    /// <paramref name="selection"/>, the usable profile they had selected, else goes to <paramref name="working"/>.</summary>
    private void RemoveOldProfiles(string working, string? selection)
    {
        var old = repository.Profiles.Where(p => p.RemoteSolo is null).Select(p => p.Name).ToArray();
        repository.Backup(repository.ProfilesPath, "old-type");
        foreach (var name in old) repository.Delete(name);
        repository.Select(selection ?? working);
        Changed(UiText.Tr("Старые профили без сервера заменены профилем «{0}» на локальном сервере (копия списка — в папке backups)",
            "The old profiles without a server were replaced by the profile “{0}” on the local server (a copy of the list is in the backups folder)", working));
    }
}
