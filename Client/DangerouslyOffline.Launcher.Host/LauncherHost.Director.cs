using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    internal async Task<JsonObject> DirectorAsync(string name, string password, string serverKey, JsonObject request, CancellationToken cancel)
    {
        static JsonObject Refused(int status, string message) =>
            new() { ["ok"] = false, ["status"] = status, ["message"] = message };

        var profile = LaunchProfileFor(name);
        RequireVaultKey(profile, serverKey);
        if (profile.RemoteSolo is not { } remote || ConnectionString.TryFromProfile(remote) is null)
            return Refused(403, UiText.Tr("Выберите профиль одиночного сервера.", "Select a solo server profile."));
        if (string.IsNullOrEmpty(password))
            return Refused(401, UiText.Tr("Введите пароль пилота.", "Enter the pilot password."));
        if (request["action"] is not JsonValue field || !field.TryGetValue<string>(out var action) ||
            action is not ("map" or "detail" or "start" or "stop"))
            throw new InvalidDataException("Unknown director action.");
        if (action is "start" or "stop")
        {
            lock (sync)
                if (Busy) return Refused(409, UiText.Tr("Сначала закройте игру.", "Close the game first."));
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(new { email = remote.Email, password, request });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(95));
            await using var connection = new OnlineConnection(new(remote.Address, remote.CertificateSha256));
            var reply = await connection.PostDirectorAsync(data, timeout.Token);
            return JsonNode.Parse(reply) as JsonObject ?? throw new InvalidDataException("Invalid director reply.");
        }
        catch (GameServerException error)
        {
            return Refused(error.Status, error.Status switch
            {
                401 => UiText.Tr("Проверьте почту и пароль пилота.", "Check the pilot credentials."),
                403 => UiText.Tr("Нужен локальный одиночный сервер или права администратора на удалённом одиночном сервере.",
                                 "Use a local solo server or sign in as administrator on a remote solo server."),
                404 => UiText.Tr("Обновите сервер для работы с директором.", "Update the server to enable the director."),
                429 => UiText.Tr("Слишком много запросов. Повторите через минуту.", "Too many requests. Try again in a minute."),
                400 or 409 when !error.Message.Contains(password, StringComparison.Ordinal) => error.Message,
                _ => UiText.Tr("Сервер отклонил запрос.", "The server refused the director request.")
            });
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return Refused(504, UiText.Tr("Сервер не ответил вовремя. Обновите карту перед повторной попыткой.",
                                         "The server did not reply in time. Refresh the map before trying again."));
        }
        finally { Array.Clear(data); }
    }
}
