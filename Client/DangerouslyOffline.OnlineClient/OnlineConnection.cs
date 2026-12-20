using DangerouslyOffline.Client;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.OnlineClient;

public sealed class GameServerException(int status,string message,string? code=null,int? retryAfterSeconds=null):IOException(message)
{
    public int Status{get;}=status;
    /// <summary>The server's machine-readable error code ("request_rejected", "invite_rejected", ...), when it sent one.</summary>
    public string? Code{get;}=code;
    /// <summary>Seconds from the Retry-After header of a 429 reply, when present.</summary>
    public int? RetryAfterSeconds{get;}=retryAfterSeconds;
}

// The one connection to a game server (docs/contracts/small/OnlineClient.OnlineConnection.md): HTTPS to a single explicit
// https://host/game/ address, trusting exactly the certificate whose SHA-256 fingerprint the profile names and nothing else.
// It holds the session ("lease") and its token, forwards game requests and signs out on disposal. No proxy, no redirect, no fallback.
public sealed class OnlineConnection : IAsyncDisposable {
    private const int ReplyBound = 24 * 1024 * 1024;
    private const int DirectorReplyBound = 16 * 1024 * 1024;
    private static readonly TimeSpan DirectorLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(25), SignOutLimit = TimeSpan.FromSeconds(2);
    // A reply body must keep arriving: when no byte comes for this long the read ends with a timeout. A large reply that
    // keeps moving is never cut off. Tests shorten it for their own async flow only.
    private static readonly TimeSpan BodyIdleLimit = TimeSpan.FromSeconds(30);
    internal static readonly AsyncLocal<TimeSpan?> BodyIdleOverride = new();
    private readonly OnlineServerProfile profile;
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly byte[] pin;
    private string? sessionToken;
    private OnlineGameLease? attached;
    private long lastInvokeTicks;
    /// <summary>When the last <see cref="InvokeAsync"/> reply arrived (any channel: data, world, irc, overlay). The server closes a
    /// session after 30 s without an invoke; the overlay relay's keep-alive reads this.</summary>
    public DateTime LastInvokeUtc => new(Interlocked.Read(ref lastInvokeTicks), DateTimeKind.Utc);
    public OnlineServerProfile Server => profile;
    public OnlineGameLease? Lease { get => attached; private set => attached = value; }

    public OnlineConnection(OnlineServerProfile server) {
        if (!Uri.TryCreate(server.Address, UriKind.Absolute, out var parsed) || !IsGameAddress(parsed) || !IsFingerprintText(server.CertificateSha256))
            throw new ArgumentException(AppText.Get("OnlineConnection.Text043"));
        profile = server;
        endpoint = parsed;
        pin = Convert.FromHexString(server.CertificateSha256);
        // The trust decision lives in this handler only: no store, no process-wide setting, no chain or name check.
        // gzip: the server compresses large replies when offered (the login digests, ~134 MB plain; ReplyCompression on the server). The reply
        // bound and the idle limit below apply to the decompressed body.
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, MaxConnectionsPerServer = 4,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) => IsPinned(presented);
        // PostAsync supplies a per-operation deadline (a cold galaxy index can take longer).
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static bool IsGameAddress(Uri candidate)
        => candidate.Scheme == Uri.UriSchemeHttps && candidate.AbsolutePath == "/game/"
           && candidate.UserInfo.Length == 0 && candidate.Query.Length == 0 && candidate.Fragment.Length == 0;

    private static bool IsFingerprintText(string? text) {
        if (text is not { Length: 64 }) return false;
        foreach (var digit in text) if (!char.IsAsciiHexDigit(digit)) return false;
        return true;
    }

    // True only for a presented certificate whose DER bytes hash to the pin; both sides are 32 bytes, compared in fixed time.
    private bool IsPinned(System.Security.Cryptography.X509Certificates.X509Certificate? presented)
        => presented is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(presented.GetRawCertData()), pin);

    private void RequireNoLease() {
        if (attached is not null) throw new InvalidOperationException(AppText.Get("OnlineConnection.Text045"));
    }

    public async Task<OnlineGameLease> LoginAsync(string email, string password, CancellationToken cancel = default) {
        var credentials = new JsonObject { ["email"] = email, ["password"] = password };
        return await ConnectAsync(credentials, null, cancel).ConfigureAwait(false);
    }

    public async Task<GameServerCapabilities> PreflightRemoteSoloAsync(CancellationToken cancel=default)
    {
        var json = await PostAsync("capabilities", "{}", null, cancel);
        var capabilities = JsonSerializer.Deserialize(json, GameLinkJson.Default.GameServerCapabilities)
            ?? throw new InvalidDataException("The server returned no remote-solo capabilities.");
        capabilities.RequireRemoteSolo();
        return capabilities;
    }

    public Task<OnlineGameLease> LoginRemoteSoloAsync(string email,string password,CancellationToken cancel=default)
        =>LoginRemoteSoloAsync(email,password,null,null,cancel);

    public Task<OnlineGameLease> LoginRemoteSoloAsync(string email,string password,string? modSetId,CancellationToken cancel=default)
        =>LoginRemoteSoloAsync(email,password,modSetId,null,cancel);

    /// <param name="modSetId">The server mod set the launcher mounted (docs/mods/SERVER-MODS-S1.md). Sent as <c>modSetId</c> only when the server
    /// lists <c>server-mods-v1</c>: an older server refuses an unknown connect member.</param>
    /// <param name="nativeBuild">The exact client build the launcher verified (334925 or 337337). Null sends the historical default so a
    /// build-detecting launcher keeps the old wire shape.</param>
    public async Task<OnlineGameLease> LoginRemoteSoloAsync(string email,string password,string? modSetId,int? nativeBuild,CancellationToken cancel=default)
    {
        RequireNoLease();
        var capabilities=await PreflightRemoteSoloAsync(cancel);
        var request=new JsonObject { ["email"]=email, ["password"]=password,
            ["mode"]=GameServerCapabilities.RemoteSolo, ["protocolVersion"]=GameServerCapabilities.CurrentProtocol,
            ["nativeBuild"]=nativeBuild??GameServerCapabilities.CurrentNativeBuild };
        if(modSetId is not null&&capabilities.Features.Contains(GameServerCapabilities.ServerModsFeature,StringComparer.Ordinal))request["modSetId"]=modSetId;
        return await ConnectAsync(request, null, cancel, remoteSolo:true);
    }

    public async Task<OnlineGameLease> OpenLocalAsync(string account, string key, CancellationToken cancel = default) {
        // The local administrator key must never leave this machine, so the host is checked before anything else.
        if (!PointsAtThisMachine()) throw new UnauthorizedAccessException(AppText.Get("OnlineConnection.Text044"));
        return await ConnectAsync(new JsonObject { ["accountId"] = account }, key, cancel).ConfigureAwait(false);
    }

    private bool PointsAtThisMachine()
        => endpoint.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? IPAddress.TryParse(endpoint.DnsSafeHost, out var literal) && IPAddress.IsLoopback(literal)
            : endpoint.Host == "localhost";

    private async Task<OnlineGameLease> ConnectAsync(JsonObject request, string? key, CancellationToken cancel, bool remoteSolo = false) {
        RequireNoLease();
        var answer = await PostAsync("connect", request.ToJsonString(), key, cancel).ConfigureAwait(false);
        var lease = JsonSerializer.Deserialize(answer, GameLinkJson.Default.OnlineGameLease)
            ?? throw new InvalidDataException(AppText.Get("OnlineConnection.Text046"));
        if (remoteSolo) ResumeRemoteSolo(lease);
        else Resume(lease);
        return lease;
    }

    public void ResumeRemoteSolo(OnlineGameLease lease)
    {
        if (lease.Mode != GameServerCapabilities.RemoteSolo || lease.ProtocolVersion != GameServerCapabilities.CurrentProtocol)
            throw new InvalidDataException("The server lease has an incompatible game mode or protocol.");
        Resume(lease);
    }
    public void Resume(OnlineGameLease lease){if(Lease is not null||lease.Token is not {Length:64}||!lease.Token.All(Uri.IsHexDigit))throw new InvalidDataException(AppText.Get("OnlineConnection.Text047"));Lease=lease;sessionToken=lease.Token;}

    public OnlineGameLease DetachLease() {
        var handedOver = attached ?? throw new InvalidOperationException(AppText.Get("OnlineConnection.Text048"));
        attached = null;
        sessionToken = null;
        return handedOver;
    }

    public async Task<GameLinkReply> InvokeAsync(GameLinkRequest request, CancellationToken cancel = default) {
        var session = sessionToken ?? throw new InvalidOperationException(AppText.Get("OnlineConnection.Text049"));
        var body = JsonSerializer.Serialize(request, GameLinkJson.Default.GameLinkRequest);
        var answer = await PostAsync("invoke", body, session, cancel).ConfigureAwait(false);
        Interlocked.Exchange(ref lastInvokeTicks, DateTime.UtcNow.Ticks);
        return JsonSerializer.Deserialize(answer, GameLinkJson.Default.GameLinkReply)
            ?? throw new InvalidDataException(AppText.Get("OnlineConnection.Text050"));
    }

    /// <summary>
    /// The personal terminal's event stream (TERMINAL-API.md 5.3): <c>wss://&lt;host&gt;/game/events</c> on the same pinned endpoint, with the
    /// session bearer on the upgrade. No proxy (the class contract), the same exact-certificate pin, nothing else trusted.
    /// </summary>
    public async Task<System.Net.WebSockets.WebSocket> OpenEventsAsync(CancellationToken cancel=default)
    {
        var bearer=sessionToken??throw new InvalidOperationException(AppText.Get("OnlineConnection.Text049"));
        var socket=new System.Net.WebSockets.ClientWebSocket();
        try
        {
            socket.Options.Proxy=null;
            socket.Options.KeepAliveInterval=TimeSpan.FromSeconds(15);
            socket.Options.RemoteCertificateValidationCallback=(_,certificate,_,_)=>certificate is not null&&CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()),pin);
            socket.Options.SetRequestHeader("Authorization","Bearer "+bearer);
            await socket.ConnectAsync(EventsUri(endpoint),cancel).ConfigureAwait(false);
            return socket;
        }
        catch{socket.Dispose();throw;}
    }
    /// <summary><c>https://host:port/game/</c> → <c>wss://host:port/game/events</c>.</summary>
    public static Uri EventsUri(Uri gameAddress)=>new UriBuilder(new Uri(gameAddress,"events")){Scheme="wss",Port=gameAddress.Port}.Uri;
    /// <summary>Self-registration choices (MP-10, docs/ONBOARDING.md): the raw <c>onboarding</c> reply over the pinned client.</summary>
    public Task<string> GetOnboardingAsync(CancellationToken cancel=default)=>PostAsync("onboarding","{}",null,cancel);
    /// <summary>Self-registration (MP-10): posts the caller's UTF-8 JSON body to <c>register</c> over the pinned client without copying it
    /// into a string, so the caller can clear the buffer that holds the password. Returns the raw 201 reply.</summary>
    public Task<string> RegisterAsync(ReadOnlyMemory<byte> utf8Json,CancellationToken cancel=default)
    {
        var content=new ReadOnlyMemoryContent(utf8Json);content.Headers.ContentType=new MediaTypeHeaderValue("application/json"){CharSet="utf-8"};
        return PostAsync("register",content,null,cancel);
    }
    /// <summary>Unauthenticated server status: the raw <c>health</c> reply (service, mode, protocol, onlinePlayers).</summary>
    public Task<string> GetHealthAsync(CancellationToken cancel=default)=>PostAsync("health","{}",null,cancel);
    public Task<string> PostDirectorAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken cancel = default)
    {
        var content = new ReadOnlyMemoryContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return PostAsync("director", content, null, cancel);
    }
    public Task<string> PostTestPilotAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken cancel = default)
    {
        var content = new ReadOnlyMemoryContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return PostAsync("test-pilot", content, null, cancel);
    }

    /// <summary>
    /// Read-only commander summary (<c>summary</c>, launcher card): posts the caller's UTF-8 JSON <c>{email,password}</c> body like
    /// <see cref="RegisterAsync"/>, so the caller can clear the buffer. Opens no game lease. Returns the raw reply.
    /// </summary>
    public Task<string> GetCommanderSummaryAsync(ReadOnlyMemory<byte> utf8Json,CancellationToken cancel=default)
    {
        var content=new ReadOnlyMemoryContent(utf8Json);content.Headers.ContentType=new MediaTypeHeaderValue("application/json"){CharSet="utf-8"};
        return PostAsync("summary",content,null,cancel);
    }
    /// <summary>The server admin tab (<c>admin</c>, docs/SERVER-ADMIN-TAB.md): posts the caller's UTF-8 JSON body so the caller can clear the buffer that holds the password. Returns the raw reply.</summary>
    public Task<string> PostAdminAsync(ReadOnlyMemory<byte> utf8Json,CancellationToken cancel=default)
    {
        var content=new ReadOnlyMemoryContent(utf8Json);content.Headers.ContentType=new MediaTypeHeaderValue("application/json"){CharSet="utf-8"};
        return PostAsync("admin",content,null,cancel);
    }
    /// <summary>The raw <c>capabilities</c> reply (unauthenticated): the launcher reads <c>modSet</c> from it (docs/mods/SERVER-MODS-S1.md).</summary>
    public Task<string> GetCapabilitiesAsync(CancellationToken cancel=default)=>PostAsync("capabilities","{}",null,cancel);
    /// <summary>The server mod routes (docs/mods/SERVER-MODS-S1.md 5): <c>mods/session</c> (email+password), <c>mods/chunk</c> and <c>mods/upload</c>
    /// (a token in the body). Posts the caller's UTF-8 JSON body so the caller can clear a buffer that holds a password. Returns the raw reply.</summary>
    public Task<string> PostModsAsync(string route,ReadOnlyMemory<byte> utf8Json,CancellationToken cancel=default)
    {
        if(route is not("mods/session" or "mods/chunk" or "mods/upload"))throw new ArgumentException("Unknown mods route.",nameof(route));
        var content=new ReadOnlyMemoryContent(utf8Json);content.Headers.ContentType=new MediaTypeHeaderValue("application/json"){CharSet="utf-8"};
        return PostAsync(route,content,null,cancel);
    }

    /// <summary>Alarm mode (docs/ALARM-MODE.md section 5): <c>POST /game/alarm</c> with the summary credentials. The body carries the password: never logged.</summary>
    public Task<string> PostAlarmAsync(ReadOnlyMemory<byte> utf8Json,CancellationToken cancel=default)
    {
        var content=new ReadOnlyMemoryContent(utf8Json);content.Headers.ContentType=new MediaTypeHeaderValue("application/json"){CharSet="utf-8"};
        return PostAsync("alarm",content,null,cancel);
    }
    private Task<string> PostAsync(string path,string json,string? bearer,CancellationToken cancel)
        =>PostAsync(path,new StringContent(json,Encoding.UTF8,"application/json"),bearer,cancel);

    private async Task<string> PostAsync(string path, HttpContent content, string? bearer, CancellationToken cancel) {
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, path)) { Content = content };
        cancel.ThrowIfCancellationRequested();
        post.Headers.TryAddWithoutValidation("Accept-Language", AppText.Language);
        if (bearer is not null) {
            if (bearer.AsSpan().IndexOfAny('\r', '\n') >= 0 || !post.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer))
                throw new InvalidDataException("The session token cannot be sent: it contains a line break.");
        }
        // The limit covers the wait for the reply headers only; the body is then read under the caller's token.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var deadline = path == "director" ? DirectorLimit : RequestLimit;
        limit.CancelAfter(deadline);
        try {
            using var reply = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            limit.CancelAfter(Timeout.InfiniteTimeSpan);
            var text = await ReadTextAsync(reply.Content, cancel, path == "director" ? DirectorReplyBound : ReplyBound).ConfigureAwait(false);
            var status = (int)reply.StatusCode;
            if (status is >= 200 and <= 299) return text;
            var (reason, code) = Explanation(text);
            throw new GameServerException(status, reason ?? AppText.Format("OnlineConnection.Text052", status), code, RetryAfter(reply.Headers));
        }
        catch (OperationCanceledException expired) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested) {
            var late = "The game server did not answer within " + deadline.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds.";
            throw new TaskCanceledException(late, new TimeoutException(late, expired));
        }
    }

    // The whole body as UTF-8 text, never more than the bound: refused on the announced size alone, else while reading.
    private static async Task<string> ReadTextAsync(HttpContent content, CancellationToken cancel, int bound) {
        var announced = content.Headers.ContentLength;
        if (announced > bound) throw new InvalidDataException(AppText.Get("OnlineConnection.Text051"));
        await using var source = await content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var collected = new MemoryStream(announced is > 0 ? (int)announced.Value : 0);
        var chunk = new byte[64 * 1024];
        var quiet = BodyIdleOverride.Value ?? BodyIdleLimit;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        while (true) {
            idle.CancelAfter(quiet);
            int got;
            try { got = await source.ReadAsync(chunk, idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException stalled) when (idle.IsCancellationRequested && !cancel.IsCancellationRequested) {
                var late = "The game server stopped sending its reply for "
                    + quiet.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds.";
                throw new TaskCanceledException(late, new TimeoutException(late, stalled));
            }
            if (got == 0) break;
            if (collected.Length + got > bound) throw new InvalidDataException(AppText.Get("OnlineConnection.Text051"));
            collected.Write(chunk, 0, got);
        }
        return Encoding.UTF8.GetString(collected.GetBuffer(), 0, (int)collected.Length);
    }

    // "error" and "code" of an error body, each only when the body is a JSON object and the member is a string.
    private static (string? Reason, string? Code) Explanation(string body) {
        try {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            return (StringMember(root, "error"), StringMember(root, "code"));
        }
        catch (JsonException) { return (null, null); }

        static string? StringMember(JsonElement holder, string name)
            => holder.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;
    }

    // Retry-After in its number-of-seconds form, read from the raw header (the typed parser drops values above
    // int.MaxValue) and limited to 0..86400. The date form and malformed values give null.
    private static int? RetryAfter(HttpResponseHeaders headers) {
        if (!headers.NonValidated.TryGetValues("Retry-After", out var values)) return null;
        string? raw = null;
        foreach (var value in values) { raw = value.Trim(); break; }
        if (string.IsNullOrEmpty(raw) || !raw.All(char.IsAsciiDigit)) return null;
        var digits = raw.TrimStart('0');
        if (digits.Length == 0) return 0;
        return digits.Length > 5 ? 86400 : Math.Min(int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture), 86400);
    }

    public async ValueTask DisposeAsync() {
        try {
            if (sessionToken is { } session) {
                sessionToken = null;
                attached = null;
                using var limit = new CancellationTokenSource(SignOutLimit);
                try { await PostAsync("disconnect", "{}", session, limit.Token).ConfigureAwait(false); }
                catch (Exception ignored) when (ignored is HttpRequestException or IOException or OperationCanceledException) { }
            }
        }
        finally { client.Dispose(); }   // also when the sign-out reply is refused (e.g. over the size bound)
    }
}
