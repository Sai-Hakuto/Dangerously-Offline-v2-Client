using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.ManagementClient;

// Client of the server's management interface (docs/contracts/small/ManagementClient.ManagementApi.md).
// One named operation per POST, answered with JSON. The server must be on this machine: only plain http
// to a literal loopback IP address is accepted, so nothing here can reach another host.
public sealed class ManagementApi : IDisposable {
    private const int ReplyBound = 8 * 1024 * 1024;
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(30);
    // A reply body must keep arriving: no byte for this long ends the read; a large reply that keeps moving is not cut.
    private static readonly TimeSpan BodyIdleLimit = TimeSpan.FromSeconds(30);

    private readonly HttpClient transport;
    private readonly Uri root;

    public Uri Address => root;   // always ends in "/"

    public ManagementApi(string address) {
        var candidate = new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
        if (!IsPlainLoopbackHttp(candidate)) throw new ArgumentException(AppText.Get("ManagementApi.Text038"));
        root = candidate;
        transport = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }, disposeHandler: true) { Timeout = CallLimit };
    }

    public async Task<JsonNode> CallAsync(string operation, JsonObject? arguments = null, string? token = null, CancellationToken cancel = default) {
        cancel.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(CallLimit);
        try {
            using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(Address, "control")) { Content = Envelope(operation, arguments) };
            post.Headers.TryAddWithoutValidation("Accept-Language", AppText.Language);
            if (!string.IsNullOrEmpty(token)
                && (token.AsSpan().IndexOfAny('\r', '\n') >= 0 || !post.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token)))
                throw new InvalidDataException("The management token cannot be sent: it contains a line break.");
            using var answer = await transport.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            // The limit covers the wait for the reply headers only, as before the rewrite.
            limit.CancelAfter(Timeout.InfiniteTimeSpan);
            var body = await ReadBoundedAsync(answer.Content, cancel).ConfigureAwait(false);
            var reply = JsonNode.Parse(body) ?? throw new InvalidDataException(AppText.Get("ManagementApi.Text040"));
            var status = (int)answer.StatusCode;
            if (status is >= 200 and <= 299) return reply;
            throw Refusal(status, reply);
        }
        catch (OperationCanceledException expired) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested) {
            var text = "The management call did not finish within " + CallLimit.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds.";
            throw new TaskCanceledException(text, new TimeoutException(text, expired));
        }
    }

    public void Dispose() => transport.Dispose();

    private static bool IsPlainLoopbackHttp(Uri candidate)
        => candidate.Scheme == Uri.UriSchemeHttp
           && candidate.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
           && IPAddress.TryParse(candidate.DnsSafeHost, out var host) && IPAddress.IsLoopback(host)
           && candidate.UserInfo.Length == 0 && candidate.Query.Length == 0 && candidate.Fragment.Length == 0;

    // {"operation": ..., "arguments": {...}} with a private copy of the caller's argument object.
    private static ByteArrayContent Envelope(string operation, JsonObject? arguments) {
        var envelope = new JsonObject { ["operation"] = operation, ["arguments"] = arguments?.DeepClone() ?? new JsonObject() };
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(envelope.ToJsonString()));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancel) {
        if (content.Headers.ContentLength is > ReplyBound) throw new InvalidDataException(AppText.Get("ManagementApi.Text039"));
        await using var source = await content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        using var collected = new MemoryStream();
        var chunk = new byte[64 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        while (true) {
            idle.CancelAfter(BodyIdleLimit);
            int got;
            try { got = await source.ReadAsync(chunk, idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException stalled) when (idle.IsCancellationRequested && !cancel.IsCancellationRequested) {
                var late = "The management server stopped sending its reply for "
                    + BodyIdleLimit.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " seconds.";
                throw new TaskCanceledException(late, new TimeoutException(late, stalled));
            }
            if (got == 0) break;
            if (collected.Length + got > ReplyBound) throw new InvalidDataException(AppText.Get("ManagementApi.Text039"));
            collected.Write(chunk, 0, got);
        }
        return collected.ToArray();
    }

    private static Exception Refusal(int status, JsonNode reply) {
        var fields = reply as JsonObject;
        var reason = fields?["error"] switch {
            null => AppText.Get("ManagementApi.Text041"),
            JsonValue value when value.TryGetValue<string>(out var said) => said,
            var other => other.ToJsonString(),
        };
        return status switch {
            401 => new LocalSessionException(reason),
            403 => new UnauthorizedAccessException(reason),
            409 when IsSaveConflict(fields) => new SaveConflictException(),
            _ => new InvalidOperationException(reason),
        };
    }

    private static bool IsSaveConflict(JsonObject? fields)
        => fields?["code"] is JsonValue code && code.TryGetValue<string>(out var name) && name == "save_conflict";
}
