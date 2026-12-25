using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    /// <summary>
    /// The pilot editor (docs/v2/TEST-PILOT-EDITOR.md), called by the Tauri shell only (it holds the password). The server decides who may edit;
    /// here the profile must name a pinned server on this PC, so an edit never leaves it. A refusal is a normal reply {ok:false, status, code,
    /// message}: status 0 means that no server answered, and the launcher window turns status and code into plain words.
    /// </summary>
    internal async Task<JsonObject> TestPilotAsync(string name, string password, string vaultKey, JsonObject body, CancellationToken cancel)
    {
        static JsonObject Refused(int status, string? code, string message) =>
            new() { ["ok"] = false, ["status"] = status, ["code"] = code, ["message"] = message };

        var profile = repository.Get(name);
        RequireVaultKey(profile, vaultKey);
        if (profile.RemoteSolo is not { } remote || !ConnectionString.IsThisPc(remote))
            return Refused(403, "editor_unavailable", UiText.Tr("Редактор пилота доступен, только когда сервер работает на этом компьютере.",
                                                               "The pilot editor is available only when the server runs on this PC."));
        if (string.IsNullOrEmpty(password)) return Refused(401, "no_password", UiText.Tr("Введите пароль пилота.", "Enter the pilot password."));
        if (body["action"] is not JsonValue field || !field.TryGetValue<string>(out var action) || action is not ("read" or "search" or "save"))
            throw new InvalidDataException("Unknown pilot editor action.");
        lock (sync)
            if (Busy) return Refused(409, "online", UiText.Tr("Сначала закройте игру.", "Close the game first."));
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            email = remote.Email, password, action, query = body["query"], version = body["version"], changes = body["changes"]
        });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var connection = new OnlineConnection(new(remote.Address, remote.CertificateSha256));
            var reply = await connection.PostTestPilotAsync(data, timeout.Token);
            var result = JsonNode.Parse(reply) as JsonObject ?? throw new InvalidDataException("Invalid pilot editor reply.");
            if (action == "save" && result["ok"]?.GetValue<bool>() == true)
            {
                // The edit is already committed. A separate card refresh must never turn it into a failed edit.
                try { await RefreshSummaryAsync(name, password, cancel, vaultKey); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Append(UiText.Tr("Пилот сохранён. Обновите карточку.", "Pilot saved. Refresh the commander card."), "warn");
                }
            }
            return result;
        }
        catch (GameServerException error)
        {
            return Refused(error.Status, error.Code, error.Message.Contains(password, StringComparison.Ordinal)
                ? UiText.Tr("Сервер отклонил запрос.", "The server refused the request.") : error.Message);
        }
        catch (Exception error) when (error is HttpRequestException or IOException || error is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            // Without a connection nothing was sent. In every other case a save may be written although its reply was lost.
            var sent = error is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError };
            return Refused(0, action == "save" && sent ? "no_reply" : "unreachable",
                UiText.Tr("Сервер не отвечает: ", "The server does not respond: ") + RemoteServerClient.Explain(error));
        }
        finally { Array.Clear(data); }
    }
}
