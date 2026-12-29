using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    // Resolve from the running package only. Neither the profile nor an API client supplies a command or a folder.
    internal static string? LocalServerFolder(string package, RemoteSoloProfile remote)
    {
        if (!Uri.TryCreate(remote.Address, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "127.0.0.1" || uri.AbsolutePath != "/game/" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || UpdateService.RootOf(package) is not { } root)
            return null;
        var dir = Path.Combine(root, "Server");
        try
        {
            foreach (var part in new[] { "", "config", "app", "app/tools", "app/server", "data", "data/server",
                         "app/server/DangerouslyOffline.Server.exe", "config/install.json", "data/server/game-client.json",
                         "app/tools/Start-EdoServer.ps1", "app/tools/EdoServer.Common.ps1" })
                if (File.GetAttributes(Path.Combine(dir, part)).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var installed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "config", "install.json")));
            using var connection = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "data", "server", "game-client.json")));
            var data = installed.RootElement;
            if (data.GetProperty("format").GetString() != "edo-server-install/1" ||
                data.GetProperty("state").GetString() != "installed" || data.GetProperty("bindAddress").GetString() != uri.Host ||
                data.GetProperty("gamePort").GetInt32() != uri.Port || remote.CertificateSha256 is not { Length: 64 } ||
                !remote.CertificateSha256.All(char.IsAsciiHexDigit) ||
                !string.Equals(connection.RootElement.GetProperty("certificateSha256").GetString(),
                    remote.CertificateSha256, StringComparison.OrdinalIgnoreCase)) return null;
            return dir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    /// <param name="orOnlyPilot">The only pilot of the server counts as its administrator: the role follows with the next health check.</param>
    internal static bool IsLocalAdmin(string dir, RemoteSoloProfile remote, string? password = null, bool orOnlyPilot = false)
    {
        try
        {
            var workspace = Path.Combine(dir, "data", "workspace");
            // A power cut in the middle of a save leaves the state file missing or unreadable and the previous one as .bak: the server recovers it
            // when it starts (StateStore), so the start is offered from the backup.
            var state = Path.Combine(workspace, "state.json");
            try { return Matches(state); }
            catch (Exception e) when (e is FileNotFoundException or JsonException) { return Matches(state + ".bak"); }
            bool Matches(string file)
            {
                if ((File.GetAttributes(workspace) | File.GetAttributes(file)).HasFlag(FileAttributes.ReparsePoint)) return false;
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return Core.OfflineWorkspace.LocalAdministrator(input, remote.Email, password, orOnlyPilot);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private async Task<AdminReply> LocalPowerAsync(string name, RemoteSoloProfile remote, string password, bool start)
    {
        static AdminReply Refuse(int status, string code, string message) => new(false, status, null, message, code, null);
        if (!await operation.WaitAsync(0)) throw Locked();
        try
        {
            lock (sync)
                if (Busy || session.Active || updates.View().Phase is "starting" or "started") throw Locked();
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(password) ||
                LocalServerFolder(package.Directory, remote) is not { } dir || !IsLocalAdmin(dir, remote, orOnlyPilot: true))
                return Refuse(403, "not_local_admin", UiText.Tr("Нужны права администратора локального сервера.", "Local server administrator required."));
            var health = await server.HealthAsync(remote, CancellationToken.None);
            if (health.Online == start)
                return Refuse(409, "changed", UiText.Tr("Состояние сервера изменилось.", "The server status changed."));
            if (start)
            {
                if (!IsLocalAdmin(dir, remote, password, orOnlyPilot: true))
                    return Refuse(401, "unauthorized", UiText.Tr("Проверьте пароль.", "Check your password."));
                await StartInstalledAsync(dir);
            }
            else
            {
                // A profile or cached commander card alone never authorizes a shutdown.
                var admin = await server.AdminAsync(remote, password, "read", null, CancellationToken.None);
                if (admin.Status != 200)
                    return new(false, admin.Status, null, admin.Error, admin.Code, admin.RetryAfterSeconds);
                if (health.Players != 0 || admin.Data?["onlinePlayers"]?.GetValue<int>() != 0 || admin.Data?["applying"] is not null)
                    throw ServerOccupied();
                await StopInstalledAsync(dir);
            }
            var result = await HealthAsync(name, CancellationToken.None);
            if (result.Online != start)
                throw new HostBusyException(UiText.Tr("Проверьте журнал сервера.", "Check the server log."));
            return new(true, 200, null, null, null, null);
        }
        catch (Core.LoginThrottledException e) { return new(false, 429, null, e.Message, "throttled", e.RetryAfterSeconds); }
        finally { operation.Release(); }
    }

    private static HostBusyException ServerOccupied() => new(UiText.Tr(
        "На сервере есть игроки или применяются настройки.", "Players are connected or settings are being applied."));

    /// <summary>The management port of the server installed in <paramref name="dir"/>. The caller gets it only after its health report named this
    /// installation's workspace and its process is this installation's server, so the owner key never goes to another program.</summary>
    private static async Task<(HttpClient Http, Process Process, JsonElement Health, string Key)> OpenManagementAsync(string dir, CancellationToken cancellation)
    {
        using var installed = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "config", "install.json")));
        var port = installed.RootElement.GetProperty("managementPort").GetInt32();
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/api/"), Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        Process? process = null;
        try
        {
            using var info = JsonDocument.Parse(await http.GetByteArrayAsync("health", cancellation));
            var report = info.RootElement.Clone();
            process = Process.GetProcessById(report.GetProperty("pid").GetInt32());
            if (!string.Equals(report.GetProperty("workspace").GetString()?.TrimEnd('\\', '/').Replace('/', '\\'),
                    Path.Combine(dir, "data", "workspace"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(process.MainModule?.FileName, Path.Combine(dir, "app", "server", "DangerouslyOffline.Server.exe"),
                    StringComparison.OrdinalIgnoreCase))
                throw new HostBusyException(UiText.Tr("Проверьте установку сервера.", "Check the server installation."));
            using var access = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "data", "server", "admin-access.json")));
            return (http, process, report, access.RootElement.GetProperty("key").GetString() ?? throw new JsonException("No owner key."));
        }
        catch { process?.Dispose(); http.Dispose(); throw; }
    }

    private static async Task StopInstalledAsync(string dir)
    {
        var (client, server, report, key) = await OpenManagementAsync(dir, CancellationToken.None);
        using var http = client;
        using var process = server;
        if (!report.TryGetProperty("onlinePlayers", out var players) || players.ValueKind != JsonValueKind.Number || players.GetInt32() != 0)
            throw ServerOccupied();
        using var request = new HttpRequestMessage(HttpMethod.Post, "shutdown");
        request.Headers.Authorization = new("Bearer", key);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        // A timeout is never an instruction to kill the server.
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) { throw new HostBusyException(UiText.Tr("Сервер ещё сохраняет данные.", "Server is still saving.")); }
    }

    // The two scripts of scripts/release/windows this launcher agrees to run. Every edit of either one needs its new hash here
    // (LauncherIdentityTests.TheStartButtonAcceptsTheServerScriptsOfThisSource), else "Start server" refuses the server it ships with.
    internal const string StartScriptSha256 = "EDB2543173EEC4A45742EBB96E7FBCF44F2FEEB2BDEA41FDC135240BCF799328",
        CommonScriptSha256 = "3DB5CEEFE39CD8C46CD5D4C0ED854910CF8AD52BCB5E6445C645CA847D2B3E8B";

    // The pairs of the public builds: a launcher newer than the installed server must still start it. The other way round cannot be helped here:
    // Setup updates the server first, so an upgrade that stops before the launcher step leaves an older launcher that refuses the new scripts
    // (finish the upgrade, or use the desktop shortcut). Taken from git with CRLF, as packaged. Always a whole pair, never one script of each.
    private static readonly (string Start, string Common)[] StartScripts =
    [
        (StartScriptSha256, CommonScriptSha256),
        ("EDB2543173EEC4A45742EBB96E7FBCF44F2FEEB2BDEA41FDC135240BCF799328", "F419D064B03A53D0C4B4B9FB4FBBD21698E35DD38E535BC8B1EE94A56CC27A3F"),   // f059f1a7, f8169520
        ("9EC004E0A4CC6D302D38A0153549BC811A95D3A57DA0C51187667C388945CCDE", "254916B2C4AAD4D9CF77AE1296CE673E7892D1295FFB52756818173B66423AD9"),   // 52c3937c, 49a4346e
        ("9EC004E0A4CC6D302D38A0153549BC811A95D3A57DA0C51187667C388945CCDE", "DBC691F522EC9254EA4A87DC8977AA3785887393ADF00393F7083344A940ECB5"),   // 40456047, 2b1fa545, d2a6c63f
    ];

    internal static bool KnownStartScripts(string start, string common) => StartScripts.Contains((start, common));

    private static async Task StartInstalledAsync(string dir)
    {
        var script = Path.Combine(dir, "app", "tools", "Start-EdoServer.ps1");
        var common = Path.Combine(dir, "app", "tools", "EdoServer.Common.ps1");
        // Hold both verified files read-only until PowerShell has loaded the installed start gate.
        using var a = File.OpenRead(script);
        using var b = File.OpenRead(common);
        if (!KnownStartScripts(Convert.ToHexString(SHA256.HashData(a)), Convert.ToHexString(SHA256.HashData(b))))
            throw new HostBusyException(UiText.Tr("Проверьте установку сервера.", "Check the server installation."));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, WorkingDirectory = dir, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallDir", dir })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new IOException("Cannot start the installed server helper.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { throw new HostBusyException(UiText.Tr("Сервер ещё запускается.", "The server is still starting.")); }
        if (child.ExitCode != 0)
            throw new HostBusyException(UiText.Tr("Проверьте журнал запуска сервера.", "Check the server startup log."));
    }
}
