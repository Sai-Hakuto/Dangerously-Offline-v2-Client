using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.OnlineClient;

/// <summary>What the relay needs from the session: invoke with the bearer, the event stream, and the time of the last invoke.</summary>
public interface IOverlayUpstream
{
    Task<GameLinkReply> InvokeAsync(GameLinkRequest request, CancellationToken cancel);
    Task<WebSocket> OpenEventsAsync(CancellationToken cancel);
    DateTime LastInvokeUtc { get; }
}

/// <summary>The real upstream: the launcher's pinned <see cref="OnlineConnection"/> (it holds the bearer; the overlay never sees it).</summary>
public sealed class OnlineOverlayUpstream(OnlineConnection connection) : IOverlayUpstream
{
    public Task<GameLinkReply> InvokeAsync(GameLinkRequest request, CancellationToken cancel) => connection.InvokeAsync(request, cancel);
    public Task<WebSocket> OpenEventsAsync(CancellationToken cancel) => connection.OpenEventsAsync(cancel);
    public DateTime LastInvokeUtc => connection.LastInvokeUtc;
}

public sealed record OverlayRelayOptions
{
    /// <summary>The launcher's own answer when the server does not reply in time (504 upstream_timeout).</summary>
    public TimeSpan InvokeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>No frame from the stream for this long: close, mark stale, reconnect (the server beats every 15 s).</summary>
    public TimeSpan StreamSilence { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>Bound application-level keep-alives on an active event stream. Control frames do not reset the server's receive timeout.</summary>
    public TimeSpan StreamKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Reconnect delays (API-CONTRACT 6.3), plus up to 20 % jitter; the last one repeats.</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = new[] { 1, 2, 4, 8, 15, 30 }.Select(s => TimeSpan.FromSeconds(s)).ToArray();
    /// <summary>Keep-alive (POLICY): when nobody (game or overlay) invoked for this long and the overlay is attached, one cheap read is sent.
    /// The server closes a session after 30 s without an invoke and sweeps every 5 s.</summary>
    public TimeSpan KeepAliveAfter { get; init; } = TimeSpan.FromSeconds(18);
    /// <summary>The overlay counts as attached while its heartbeat (written every second by the add-on) is younger than this.</summary>
    public TimeSpan OverlayAttached { get; init; } = TimeSpan.FromSeconds(5);
    public double ReadsPerSecond { get; init; } = 2;
    public double ReadBurst { get; init; } = 10;
    public double ActionsPerMinute { get; init; } = 10;
    public double ActionBurst { get; init; } = 10;
    public bool Events { get; init; } = true;
}

/// <summary>
/// Launcher end of overlay.bridge (testing_tools/TerminalConcept/BRIDGE.md). Creates both files, relays only Kind "overlay" under /edo/v1/
/// to <c>/game/invoke</c> with the session bearer, answers every local refusal as the contract's JSON error, and writes the server's event
/// stream, a heartbeat and the link state into the ring. Its failures never reach the game's own bridges.
/// </summary>
public sealed class OverlayRelay : IAsyncDisposable
{
    public const string RequestFile = "overlay.bridge", EventsFile = "overlay-events.bridge";
    public const int MaximumFields = 32, MaximumBody = 64 * 1024, MaximumFrame = 64 * 1024;
    private static readonly string[] Methods = ["GET", "POST"];

    private readonly NativeGameBridge bridge;
    private readonly OverlayEventRing ring;
    private readonly IOverlayUpstream upstream;
    private readonly OverlayRelayOptions options;
    private readonly Action<string, string, string> log;
    private readonly CancellationTokenSource halt = new();
    private readonly TokenBucket reads, actions;
    private readonly Task pump, events, heartbeat;
    private readonly string directory;
    private volatile bool streamOnline, unauthorized;
    private string? lastSeq;
    private long keepAliveTicks;
    private int disposed;

    public int Forwarded, Refused, KeepAlives, Connects, Hellos;
    public string? LastClose { get; private set; }
    public string? LastSeq => lastSeq;
    public OverlayEventRing Ring => ring;

    public OverlayRelay(string directory, IOverlayUpstream upstream, bool remoteSolo, OverlayRelayOptions? options = null, Action<string, string, string>? log = null)
    {
        this.directory = directory; this.upstream = upstream; this.options = options ?? new();
        this.log = log ?? ((level, code, message) => OfflineDiagnostics.Current?.Write(level, "overlay.relay", code, message));
        reads = new(this.options.ReadBurst, this.options.ReadsPerSecond);
        actions = new(this.options.ActionBurst, this.options.ActionsPerMinute / 60.0);
        Directory.CreateDirectory(directory);
        bridge = NativeGameBridge.Create(Path.Combine(directory, RequestFile), world: true, remoteSolo: remoteSolo);
        try { ring = new OverlayEventRing(Path.Combine(directory, EventsFile)); }
        catch { bridge.Dispose(); throw; }
        ring.SetLink(OverlayEventRing.Link.Starting, 0, 0);
        ring.Beat();
        pump = Task.Run(ServeRequestsAsync);
        heartbeat = Task.Run(HeartbeatAsync);
        events = this.options.Events ? Task.Run(EventsAsync) : Task.CompletedTask;
    }

    // ------------------------------------------------------------------ request/reply

    // The request channel: runs until the relay stops; a failure of the channel itself is logged once and ends only this task.
    private async Task ServeRequestsAsync()
    {
        try { await ServeUntilHaltedAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) when (halt.IsCancellationRequested) { }
        catch (Exception error) { log("error", "pump.failed", "Overlay request channel stopped: " + error.GetType().Name + ": " + error.Message); }
    }

    private async Task ServeUntilHaltedAsync()
    {
        while (!halt.IsCancellationRequested)
        {
            ring.FlushPending();
            if (!bridge.TryRead(out var id, out var request))
            {
                await KeepAliveAsync().ConfigureAwait(false);
                await Task.Delay(1, halt.Token).ConfigureAwait(false);
                continue;
            }
            GameLinkReply reply;
            try { reply = await HandleAsync(request!).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException || !halt.IsCancellationRequested)
            {
                log("error", "request.failed", "Overlay request failed: " + error.GetType().Name + ": " + error.Message);
                reply = Error(500, "internal", UiText.Tr("Ошибка лаунчера при обработке запроса.", "The launcher failed to handle the request."));
            }
            try { bridge.Reply(id, reply); }
            catch (InvalidDataException)   // the server's reply does not fit the 512 KiB reply area
            { bridge.Reply(id, Error(502, "reply_too_large", UiText.Tr("Ответ сервера слишком большой для терминала.", "The server reply is too large for the terminal."))); }
        }
    }

    /// <summary>Validates, rate-limits and forwards one request; every refusal is the contract's JSON error envelope.</summary>
    public async Task<GameLinkReply> HandleAsync(GameLinkRequest request)
    {
        if (request.Kind != "overlay" || request.Method is null || !Methods.Contains(request.Method) || request.Path is null
            || !request.Path.StartsWith("/edo/v1/", StringComparison.Ordinal) || request.Path.Length > 256 || request.Path.Contains("..", StringComparison.Ordinal)
            || request.Path.Any(c => c is < '!' or > '~' or '?' or '#') || request.Fields is { Count: > MaximumFields } || request.Body is { Length: > MaximumBody }
            || request.Datagrams is not null)
        { Interlocked.Increment(ref Refused); return Error(400, "bad_request", UiText.Tr("Только Kind overlay, GET/POST под /edo/v1/.", "Only Kind overlay, GET/POST under /edo/v1/.")); }
        var bucket = request.Method == "GET" ? reads : actions;
        if (!bucket.TryTake(out var wait))
        { Interlocked.Increment(ref Refused); return Error(429, "rate_limited", UiText.Tr("Слишком много запросов, повторите позже.", "Too many requests, try again later."), retryAfterMs: (long)Math.Ceiling(wait.TotalMilliseconds)); }
        return await ForwardAsync(new GameLinkRequest("overlay", request.Method, request.Path, request.Fields is null ? null : new(request.Fields), request.Body)).ConfigureAwait(false);
    }

    private async Task<GameLinkReply> ForwardAsync(GameLinkRequest request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(halt.Token);
        timeout.CancelAfter(options.InvokeTimeout);
        try
        {
            var reply = await upstream.InvokeAsync(request, timeout.Token).ConfigureAwait(false);
            Interlocked.Increment(ref Forwarded);
            if (unauthorized) { unauthorized = false; UpdateLink(); }
            return reply;
        }
        catch (GameServerException error) when (error.Status == 401)
        {
            unauthorized = true; UpdateLink();
            return Error(401, "unauthorized", UiText.Tr("Сессия на сервере закрыта.", "The server session is closed."));
        }
        catch (GameServerException error)
        {
            // An HTTP error from /game/invoke itself (for example a server without the terminal API answering Kind overlay with 400).
            log("warning", "invoke.refused", "Server refused an overlay request: HTTP " + error.Status + " " + error.Code);
            return Error(502, "upstream_error", UiText.Tr("Сервер не принял запрос терминала (HTTP {0}).", "The server rejected the terminal request (HTTP {0}).", error.Status));
        }
        catch (OperationCanceledException) when (!halt.IsCancellationRequested)
        { return Error(504, "upstream_timeout", UiText.Tr("Сервер не ответил за {0} с.", "The server did not answer within {0} s.", (int)options.InvokeTimeout.TotalSeconds)); }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or JsonException or InvalidOperationException)
        { return Error(503, "upstream_unavailable", UiText.Tr("Сервер недоступен.", "The server is unavailable.")); }
    }

    /// <summary>
    /// Keep-alive (POLICY, BRIDGE.md 2): the server closes a session after 30 s without any invoke. While the game runs its own traffic keeps
    /// the session open; when the game is idle and the terminal is attached, one read of /edo/v1/meta every <see cref="OverlayRelayOptions.KeepAliveAfter"/>
    /// keeps it open. Without an attached overlay the relay never extends the session.
    /// </summary>
    private async Task KeepAliveAsync()
    {
        var now = DateTime.UtcNow;
        if (now - upstream.LastInvokeUtc < options.KeepAliveAfter || now - new DateTime(Interlocked.Read(ref keepAliveTicks), DateTimeKind.Utc) < options.KeepAliveAfter)
            return;
        if (!OverlayAttached(now)) return;
        Interlocked.Exchange(ref keepAliveTicks, now.Ticks);
        if (!reads.TryTake(out _)) return;
        var reply = await ForwardAsync(new GameLinkRequest("overlay", "GET", "/edo/v1/meta", [])).ConfigureAwait(false);
        Interlocked.Increment(ref KeepAlives);
        if (reply.Status != 200)
        {
            log("warning", "keepalive.failed", "Terminal keep-alive read answered " + reply.Status + ".");
            Interlocked.Exchange(ref keepAliveTicks, (DateTime.UtcNow - options.KeepAliveAfter + TimeSpan.FromSeconds(5)).Ticks);
        }
    }

    public bool OverlayAttached(DateTime now)
    {
        var beat = ring.OverlayBeatMs;
        return beat > 0 && now - DateTimeOffset.FromUnixTimeMilliseconds(beat).UtcDateTime < options.OverlayAttached;
    }

    // ------------------------------------------------------------------ events

    private async Task EventsAsync()
    {
        var attempt = 0;
        var buffer = new byte[MaximumFrame];
        while (!halt.IsCancellationRequested)
        {
            WebSocket? socket = null;
            try
            {
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(halt.Token))
                {
                    connect.CancelAfter(options.ConnectTimeout);
                    socket = await upstream.OpenEventsAsync(connect.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref Connects);
                    var hello = new JsonObject { ["type"] = "hello", ["after"] = lastSeq }.ToJsonString();
                    await socket.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, connect.Token).ConfigureAwait(false);
                }
                var fresh = lastSeq is null;
                var lastSend = Stopwatch.GetTimestamp();
                while (!halt.IsCancellationRequested)
                {
                    var text = await ReceiveAsync(socket, buffer).ConfigureAwait(false);
                    if (text is null) break;   // closed by the server
                    ring.MarkServerFrame();
                    if (text.Length == 0) { ring.Publish("{\"type\":\"resync\",\"data\":{\"reason\":\"oversize\",\"tabs\":[\"all\"]}}"); continue; }
                    string? type = null, seq = null;
                    try
                    {
                        var frame = JsonNode.Parse(text);
                        type = (frame?["type"] as JsonValue)?.GetValue<string>();
                        seq = (frame?["seq"] as JsonValue)?.GetValue<string>();
                    }
                    catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
                    switch (type)
                    {
                        case "hello":
                            Interlocked.Increment(ref Hellos);
                            attempt = 0; streamOnline = true; unauthorized = false; UpdateLink();
                            if (fresh) lastSeq = seq;   // nothing to replay; otherwise the replayed events advance it
                            break;
                        case "heartbeat":
                            if (seq is not null) lastSeq = seq;   // every event before a heartbeat was already delivered, in order
                            break;
                        case "resync":
                            lastSeq = null;   // the next hello starts fresh; the overlay refetches its snapshots
                            ring.Publish(text);
                            break;
                        default:
                            if (seq is not null) lastSeq = seq;
                            ring.Publish(text);
                            break;
                    }
                    // The server reads hello once and drains subsequent text frames. Keep that read alive
                    // even while continuous events replace the server's idle heartbeats. No second writer.
                    if (Stopwatch.GetElapsedTime(lastSend) >= options.StreamKeepAliveInterval)
                    {
                        using var send = CancellationTokenSource.CreateLinkedTokenSource(halt.Token);
                        send.CancelAfter(options.ConnectTimeout);
                        await socket.SendAsync("{\"type\":\"heartbeat\"}"u8.ToArray(), WebSocketMessageType.Text, true, send.Token).ConfigureAwait(false);
                        lastSend = Stopwatch.GetTimestamp();
                    }
                }
                LastClose = socket.CloseStatus is { } status ? ((int)status).ToString() : "closed";
                if ((int?)socket.CloseStatus == 4401) unauthorized = true;
                if ((int?)socket.CloseStatus == 4400) log("error", "events.hello.refused", "The server refused the stream hello (4400).");
            }
            catch (OperationCanceledException) when (halt.IsCancellationRequested) { break; }
            catch (Exception error) when (error is WebSocketException or IOException or HttpRequestException or OperationCanceledException or InvalidOperationException or GameServerException)
            {
                LastClose = error is OperationCanceledException ? "silent" : error.GetType().Name;
            }
            catch (Exception error)
            {
                LastClose = error.GetType().Name;
                log("error", "events.failed", "Terminal event stream failed: " + error.GetType().Name + ": " + error.Message);
            }
            finally { socket?.Abort(); socket?.Dispose(); }
            streamOnline = false;
            var delay = options.Backoff[Math.Min(attempt, options.Backoff.Count - 1)];
            delay += TimeSpan.FromMilliseconds(delay.TotalMilliseconds * 0.2 * Random.Shared.NextDouble());
            attempt++;
            UpdateLink(DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds());
            log("info", "events.reconnect", "Terminal event stream closed (" + LastClose + "); reconnect in " + delay.TotalSeconds.ToString("0.0") + " s.");
            try { await Task.Delay(delay, halt.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One whole text message, "" when it exceeds <see cref="MaximumFrame"/>, null when the server closed. Times out after
    /// <see cref="OverlayRelayOptions.StreamSilence"/> without a frame (OperationCanceledException, which aborts the socket).</summary>
    private async Task<string?> ReceiveAsync(WebSocket socket, byte[] buffer)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(halt.Token);
        silence.CancelAfter(options.StreamSilence);
        var count = 0; var oversize = false;
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, Math.Min(count, buffer.Length - 1), buffer.Length - Math.Min(count, buffer.Length - 1)), silence.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false); } catch (WebSocketException) { }
                return null;
            }
            count += result.Count;
            if (count >= buffer.Length - 1) { oversize = true; count = 0; }
            if (result.EndOfMessage) return oversize ? "" : Encoding.UTF8.GetString(buffer, 0, count);
        }
    }

    private void UpdateLink(long reconnectAt = 0)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var state = unauthorized ? OverlayEventRing.Link.Unauthorized
            : streamOnline ? OverlayEventRing.Link.Online
            : !options.Events ? OverlayEventRing.Link.Online
            : Volatile.Read(ref Connects) == 0 && reconnectAt == 0 ? OverlayEventRing.Link.Starting : OverlayEventRing.Link.ServerUnreachable;
        ring.SetLink(state, streamOnline ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0, state == OverlayEventRing.Link.Online ? 0 : reconnectAt);
    }

    private async Task HeartbeatAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try { do ring.Beat(); while (await timer.WaitForNextTickAsync(halt.Token).ConfigureAwait(false)); }
        catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------------ helpers

    public static GameLinkReply Error(int status, string code, string message, long? retryAfterMs = null) =>
        new(status, new JsonObject { ["api"] = "1.0", ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["details"] = null, ["retryAfterMs"] = retryAfterMs } }
            .ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        halt.Cancel();   // aborts the stream receive first, then the pump and the heartbeat
        // Never let a relay fault escape teardown: the caller still has to close the game's bridges and the session.
        try { await Task.WhenAll(events, pump, heartbeat).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException) { log("error", "dispose.fault", "Terminal relay task fault at shutdown: " + error.Message); }
        catch (OperationCanceledException) { }
        ring.SetLink(OverlayEventRing.Link.Stopping, 0, 0);
        bridge.Dispose(); ring.Dispose(); halt.Dispose();
        foreach (var name in new[] { RequestFile, EventsFile })
            try { File.Delete(Path.Combine(directory, name)); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A simple token bucket (API-CONTRACT 7): <paramref name="capacity"/> burst, <paramref name="perSecond"/> refill.</summary>
    private sealed class TokenBucket(double capacity, double perSecond)
    {
        private readonly object gate = new();
        private double tokens = capacity;
        private long stamp = Stopwatch.GetTimestamp();
        public bool TryTake(out TimeSpan wait)
        {
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                tokens = Math.Min(capacity, tokens + Stopwatch.GetElapsedTime(stamp, now).TotalSeconds * perSecond);
                stamp = now;
                if (tokens >= 1) { tokens -= 1; wait = TimeSpan.Zero; return true; }
                wait = TimeSpan.FromSeconds((1 - tokens) / perSecond);
                return false;
            }
        }
    }
}
