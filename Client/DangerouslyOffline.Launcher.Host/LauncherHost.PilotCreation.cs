using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>What the wizard asks before the account (docs/release/LAUNCHER-PILOT-CREATION.md). Never a save: an installed launcher asks for
/// none (owner, 2026-12-29).</summary>
/// <param name="Local">The server is the one of this installation.</param>
/// <param name="FirstPilot">It has no pilot yet: the server makes the first one administrator by itself.</param>
public sealed record PilotCreationView(bool Local, bool FirstPilot);

public sealed partial class LauncherHost
{
    private const int RoleAttempts = 3;
    private readonly Dictionary<string, int> roleAsked = new(StringComparer.Ordinal);

    public PilotCreationView PilotCreation(string address, string pin)
    {
        var (normalizedAddress, normalizedPin) = RemoteRegistration.Normalize(address, pin);
        var local = LocalFolderOf(normalizedAddress, normalizedPin);
        return new(local is not null, local is not null && NoOtherPilot(local, ""));
    }

    private string? LocalFolderOf(string address, string pin) => LocalServerFolder(package.Directory, new RemoteSoloProfile(address, pin, ""));

    /// <summary>
    /// Gives a new pilot of the local server the administrator role. The role never travels with the registration itself: a flag on the game
    /// port could come from anybody, the owner key only from this PC. Null when it went well, else why not; the pilot stays either way.
    /// </summary>
    public async Task<string?> MakeAdministratorAsync(string name, CancellationToken cancellation)
    {
        var profile = repository.Get(name);
        if (!OperatingSystem.IsWindows() || profile.RemoteSolo is not { } remote || LocalServerFolder(package.Directory, remote) is not { } dir)
            return UiText.Tr("Сервер не на этом компьютере.", "The server is not on this PC.");
        return await TryGiveAsync(profile, dir, remote.Email, cancellation);
    }

    private async Task<string?> TryGiveAsync(LaunchProfile profile, string dir, string email, CancellationToken cancellation)
    {
        try { await (options.GiveAdministrator ?? GiveAdministratorAsync)(dir, email, cancellation); }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellation.IsCancellationRequested)
        {
            Append(UiText.Tr("«{0}»: права администратора не выданы: {1}", "“{0}”: the administrator role was not given: {1}", profile.Name, error.Message), "err");
            return error.Message;
        }
        Append(UiText.Tr("«{0}»: теперь администратор локального сервера", "“{0}”: now an administrator of the local server", profile.Name), "info");
        return null;
    }

    /// <summary>Whether this profile may start and stop the local server, and whether it got the role just now: the only pilot of a local
    /// server becomes its administrator while nobody plays. A few attempts while the server stays online: its management port may come up last.</summary>
    private async Task<(bool Control, bool Granted)> LocalRightsAsync(LaunchProfile profile, RemoteSoloProfile remote, ServerHealth health, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows() || ServerKey.For(profile) is not { } key || LocalServerFolder(package.Directory, remote) is not { } dir) return (false, false);
        if (!health.Online) lock (sync) roleAsked.Remove(key);
        if (IsLocalAdmin(dir, remote)) return (true, false);
        if (!IsLocalAdmin(dir, remote, orOnlyPilot: true)) return (false, false);
        if (!health.Online) return (true, false);
        if (health.Players != 0) return (false, false);
        lock (sync)
        {
            var asked = roleAsked.GetValueOrDefault(key);
            if (asked >= RoleAttempts) return (false, false);
            roleAsked[key] = asked + 1;
        }
        if (await TryGiveAsync(profile, dir, remote.Email, cancellation) is not null) return (false, false);
        lock (sync) roleAsked[key] = RoleAttempts;
        // The card in memory says so until the next sign-in reads it. The role is given either way.
        try { if (repository.Server(key)?.Summary is { } card) repository.Remember(key, card with { Administrator = true }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Append(error.Message, "err"); }
        return (true, true);
    }

    /// <summary>The role through the server's own management commands, which every public server has: owner sign-in, account list, role.</summary>
    internal static async Task GiveAdministratorAsync(string dir, string email, CancellationToken cancellation)
    {
        var (client, server, _, key) = await OpenManagementAsync(dir, cancellation);
        using var http = client;
        using var process = server;
        async Task<JsonNode?> Call(string token, string operation, JsonObject arguments)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "control")
            { Content = JsonContent.Create(new JsonObject { ["operation"] = operation, ["arguments"] = arguments }) };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await http.SendAsync(request, cancellation);
            var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellation));
            return response.IsSuccessStatusCode ? reply : throw new InvalidDataException((string?)reply?["error"] ?? "HTTP " + (int)response.StatusCode);
        }
        var session = (string?)(await Call(key, "auth/local-owner", []))?["token"] ?? throw new InvalidDataException("No owner session.");
        try
        {
            var account = (await Call(session, "accounts", []))?.AsArray().FirstOrDefault(a => string.Equals((string?)a?["email"], email, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(UiText.Tr("Аккаунт не найден на сервере.", "The account was not found on the server."));
            if ((string?)account["role"] != Core.AccountRoles.Administrator)
                await Call(session, "accounts/role", new() { ["accountId"] = (string?)account["id"], ["role"] = Core.AccountRoles.Administrator });
        }
        finally
        {
            try { await Call(session, "auth/logout", []); }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException or JsonException) { }   // it expires by itself
        }
    }
}
