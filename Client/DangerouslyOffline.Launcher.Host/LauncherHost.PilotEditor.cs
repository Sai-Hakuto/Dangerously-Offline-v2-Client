using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    internal async Task<JsonObject> TestPilotAsync(string name, string password, string vaultKey, JsonObject body, CancellationToken cancel)
    {
        static JsonObject Refused(string message) => new() { ["ok"] = false, ["message"] = message };
        var profile = LaunchProfileFor(name);
        RequireVaultKey(profile, vaultKey);
        if (profile.LocalTestPilotKey is null || profile.RemoteSolo is not { } remote ||
            ConnectionString.TryFromProfile(remote) is not { Host: "127.0.0.1" } || string.IsNullOrEmpty(password) ||
            !SetupSeed.MatchesLocalTestInstall(package.Directory, Store, Clone(LoadSetup())))
            return Refused(UiText.Tr("Выберите локального тестового пилота.", "Select the local test pilot."));
        lock (sync)
            if (Busy) return Refused(UiText.Tr("Сначала закройте игру.", "Close the game first."));
        var action = body["action"]?.GetValue<string>();
        if (action is not ("read" or "search" or "save"))
            throw new InvalidDataException("Unknown test pilot action.");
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
            var result = JsonNode.Parse(reply) as JsonObject ?? throw new InvalidDataException("Invalid test pilot reply.");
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
            return Refused(error.Status switch
            {
                401 or 403 => UiText.Tr("Редактор доступен только локальному тестовому пилоту.", "Only the local test pilot can use this editor."),
                404 => UiText.Tr("Обновите локальный сервер для редактирования пилота.", "Update the local server to enable the pilot editor."),
                409 => UiText.Tr("Выйдите из игры и заново откройте редактор. Сохранение занято или уже изменилось.",
                                "Exit the game and reopen the editor. The save is in use or has changed."),
                429 => UiText.Tr("Слишком много запросов. Повторите через минуту.", "Too many requests. Try again in a minute."),
                _ => error.Message
            });
        }
        finally { Array.Clear(data); }
    }
}
