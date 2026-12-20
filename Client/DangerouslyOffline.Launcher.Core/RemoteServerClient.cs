using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher;

public sealed record ServerHealth(bool Online, int? Players, int? Protocol, string? Mode, string? Error);

public enum SummaryStatus { Ok, Unauthorized, Throttled, Unsupported, Unreachable }

/// <summary>Result of the password check + summary call. <see cref="Message"/> is plain Russian for the start step.</summary>
public sealed record SummaryResult(SummaryStatus Status, CommanderSummary? Summary, string? Message, int? RetryAfterSeconds = null);

/// <summary>The server's answer to an admin call. <see cref="Status"/> is the HTTP status, 0 when the server could not be reached.</summary>
public sealed record AdminResult(int Status, JsonNode? Data, string? Error, string? Code, int? RetryAfterSeconds);

public interface IRemoteServer
{
    Task<ServerHealth> HealthAsync(RemoteSoloProfile server, CancellationToken cancellation);
    Task<SummaryResult> SummaryAsync(RemoteSoloProfile server, string password, CancellationToken cancellation);
    /// <summary>The server admin tab (docs/SERVER-ADMIN-TAB.md). The default stands for a server without the route.</summary>
    Task<AdminResult> AdminAsync(RemoteSoloProfile server, string password, string operation, JsonObject? arguments, CancellationToken cancellation)
        => Task.FromResult(new AdminResult(404, null, UiText.Tr("Сервер не поддерживает настройки из лаунчера.", "The server does not support settings from the launcher."), "unavailable", null));
    /// <summary>The unauthenticated capabilities reply (docs/mods/SERVER-MODS-S1.md 5); null when the server cannot be asked (the launch flow then
    /// reports the server as it always did). The default stands for a server without mod sets.</summary>
    Task<DangerouslyOffline.Core.GameServerCapabilities?> CapabilitiesAsync(RemoteSoloProfile server, CancellationToken cancellation)
        => Task.FromResult<DangerouslyOffline.Core.GameServerCapabilities?>(null);
    /// <summary>One call of a server mod route (<c>mods/session</c>, <c>mods/chunk</c>, <c>mods/upload</c>). A refusal is a
    /// <see cref="GameServerException"/>; an unreachable server an <see cref="IOException"/> or <see cref="HttpRequestException"/>.</summary>
    Task<JsonNode> ModsAsync(RemoteSoloProfile server, string route, JsonObject body, CancellationToken cancellation)
        => throw new GameServerException(404, UiText.Tr("Сервер не раздаёт моды.", "The server does not distribute mods."), "unavailable");
    /// <summary>Alarm mode (docs/ALARM-MODE.md section 5). The default stands for a server without the route (the launcher hides the feature).</summary>
    Task<AdminResult> AlarmAsync(RemoteSoloProfile server, string password, string operation, bool dryRun, string? requestId, CancellationToken cancellation)
        => Task.FromResult(new AdminResult(404, null, UiText.Tr("Аварийного режима на этом сервере нет.", "This server has no alarm mode."), "unavailable", null));
}

/// <summary>The pinned HTTPS client for the launcher's two read-only calls. No lease, no game session.</summary>
public sealed class RemoteServerClient(TimeProvider? clock = null) : IRemoteServer
{
    private readonly TimeProvider clock = clock ?? TimeProvider.System;

    public async Task<ServerHealth> HealthAsync(RemoteSoloProfile server, CancellationToken cancellation)
    {
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(8));
            return ParseHealth(await connection.GetHealthAsync(timeout.Token));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or ArgumentException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return new(false, null, null, null, Explain(error)); }
    }

    internal static ServerHealth ParseHealth(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        int? Int(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        var mode = root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        return new(true, Int("onlinePlayers"), Int("protocol"), mode, null);
    }

    public async Task<SummaryResult> SummaryAsync(RemoteSoloProfile server, string password, CancellationToken cancellation)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["email"] = server.Email, ["password"] = password });
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var reply = await connection.GetCommanderSummaryAsync(body, timeout.Token);
            try { return new(SummaryStatus.Ok, CommanderSummary.Parse(reply, clock.GetUtcNow()), UiText.Tr("Пароль принят", "Password accepted")); }
            catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
            { return Unsupported(); }
        }
        catch (GameServerException error) { return Classify(error.Status, error.RetryAfterSeconds); }
        catch (Exception error) when (error is HttpRequestException or IOException or ArgumentException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return new(SummaryStatus.Unreachable, null, UiText.Tr("Сервер не отвечает: ", "The server does not respond: ") + Explain(error)); }
        finally { Array.Clear(body); }
    }

    /// <summary>
    /// The admin request body. The tab's language rides in <c>arguments.language</c> ("ru" only for an explicit Russian choice, else "en"): a server before the
    /// language accepts only email, password, operation and arguments at the top and ignores unknown arguments, so this is safe for every server version.
    /// </summary>
    internal static byte[] AdminBody(RemoteSoloProfile server, string password, string operation, JsonObject? arguments, string language)
    {
        var withLanguage = arguments?.DeepClone().AsObject() ?? new JsonObject();
        withLanguage["language"] = language;
        return Encoding.UTF8.GetBytes(new JsonObject { ["email"] = server.Email, ["password"] = password, ["operation"] = operation, ["arguments"] = withLanguage }.ToJsonString());
    }

    public async Task<AdminResult> AdminAsync(RemoteSoloProfile server, string password, string operation, JsonObject? arguments, CancellationToken cancellation)
    {
        var body = AdminBody(server, password, operation, arguments, UiText.Language);
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(20));
            return new(200, JsonNode.Parse(await connection.PostAdminAsync(body, timeout.Token)), null, null, null);
        }
        catch (GameServerException error) { return new(error.Status, null, error.Message, error.Code, error.RetryAfterSeconds); }
        catch (Exception error) when (error is HttpRequestException or IOException or ArgumentException or JsonException or InvalidDataException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return new(0, null, UiText.Tr("Сервер не отвечает: ", "The server does not respond: ") + Explain(error), "unreachable", null); }
        finally { Array.Clear(body); }
    }

    public async Task<DangerouslyOffline.Core.GameServerCapabilities?> CapabilitiesAsync(RemoteSoloProfile server, CancellationToken cancellation)
    {
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(8));
            return JsonSerializer.Deserialize(await connection.GetCapabilitiesAsync(timeout.Token), DangerouslyOffline.Core.GameLinkJson.Default.GameServerCapabilities);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or ArgumentException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return null; }
    }

    public async Task<JsonNode> ModsAsync(RemoteSoloProfile server, string route, JsonObject body, CancellationToken cancellation)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(60));
            return JsonNode.Parse(await connection.PostModsAsync(route, bytes, timeout.Token)) ?? throw new InvalidDataException("Empty mods reply.");
        }
        finally { Array.Clear(bytes); }
    }

    /// <summary>
    /// The alarm request body. The server accepts exactly email, password, operation, dryRun and requestId (anything else is a 400), and an
    /// omitted dryRun means a dry run: status sends the three base members only, a rescue always names dryRun, and only an executed rescue
    /// carries the requestId.
    /// </summary>
    internal static byte[] AlarmBody(RemoteSoloProfile server, string password, string operation, bool dryRun, string? requestId)
    {
        var body = new JsonObject { ["email"] = server.Email, ["password"] = password, ["operation"] = operation };
        if (operation == "rescue")
        {
            body["dryRun"] = dryRun;
            if (!dryRun) body["requestId"] = requestId;
        }
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }

    public async Task<AdminResult> AlarmAsync(RemoteSoloProfile server, string password, string operation, bool dryRun, string? requestId, CancellationToken cancellation)
    {
        var body = AlarmBody(server, password, operation, dryRun, requestId);
        try
        {
            await using var connection = new OnlineConnection(new(server.Address, server.CertificateSha256));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return new(200, JsonNode.Parse(await connection.PostAlarmAsync(body, timeout.Token)), null, null, null);
        }
        catch (GameServerException error) { return new(error.Status, null, error.Message, error.Code, error.RetryAfterSeconds); }
        catch (Exception error) when (error is HttpRequestException or IOException or ArgumentException or JsonException or InvalidDataException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return new(0, null, UiText.Tr("Сервер не отвечает: ", "The server does not respond: ") + Explain(error), "unreachable", null); }
        finally { Array.Clear(body); }
    }

    /// <summary>Maps the summary route's HTTP status. 404/405/400/500 and anything else mean a server without the route.</summary>
    internal static SummaryResult Classify(int status, int? retryAfter) => status switch
    {
        401 => new(SummaryStatus.Unauthorized, null, UiText.Tr("Неверная почта или пароль", "Wrong e-mail or password")),
        403 => new(SummaryStatus.Unauthorized, null, UiText.Tr("Сервер не пускает этот аккаунт (он отключён или без сохранения)", "The server does not admit this account (it is disabled or has no save)")),
        429 => new(SummaryStatus.Throttled, null, UiText.Tr("Слишком много попыток входа. Повторите через {0} с", "Too many sign-in attempts. Try again in {0} s", retryAfter ?? 30), retryAfter),
        _ => Unsupported()
    };

    private static SummaryResult Unsupported() => new(SummaryStatus.Unsupported, null, UiText.Tr("Сервер проверит пароль при входе в игру", "The server will check the password when you enter the game"));

    internal static string Explain(Exception error) => error switch
    {
        HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException }
            => UiText.Tr("сертификат сервера не совпадает с отпечатком в профиле", "the server certificate does not match the fingerprint in the profile"),
        HttpRequestException http when http.HttpRequestError == HttpRequestError.SecureConnectionError
            => UiText.Tr("сертификат сервера не совпадает с отпечатком в профиле", "the server certificate does not match the fingerprint in the profile"),
        HttpRequestException http when http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
            => UiText.Tr("нет соединения с сервером", "no connection to the server"),
        OperationCanceledException => UiText.Tr("сервер не ответил вовремя", "the server did not answer in time"),
        ArgumentException => UiText.Tr("адрес или отпечаток сервера в профиле указаны неверно", "the server address or fingerprint in the profile is wrong"),
        _ => error.Message
    };
}
