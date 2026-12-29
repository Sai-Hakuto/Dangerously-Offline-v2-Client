using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    // Finishes the installation of a launcher that EDO Setup set up in its old test mode, when it was interrupted before the pilot existed. New
    // installations have no such mode any more, and the pilot made here is an ordinary one (owner, 2026-12-29). Only the installed package and
    // its private profiles folder participate; the wizard and the consumed installer seed must still agree.
    internal async Task InitializeLocalTestPilotAsync(Func<string, string?> credential, CancellationToken cancellation,
        Func<string, string, RegistrationRequest, CancellationToken, Task<RegistrationResult>>? register = null)
    {
        if (OpenError is not null || repository.LoadError is not null || !Store.Exists) return;
        var state = Clone(LoadSetup());
        // Only an interrupted first registration needs the installer marker. Existing profiles sign in through the normal UI.
        if (state.Completed || repository.Profiles.Count != 0 ||
            state.Server is not { LocalTestPilotId: { } id, LocalTestPilotKey: null } target
            || !SetupSeed.MatchesLocalTestInstall(package.Directory, Store, state)) return;

        var endpoint = new ConnectionInfo(target.Host, target.Port, target.Pin, null);
        var remote = new RemoteSoloProfile(endpoint.Address, endpoint.Pin, $"test-{id}@pilot.invalid");
        var key = ServerKey.For(new LaunchProfile { RemoteSolo = remote })!;

        var game = await GameOf(state, true, cancellation);
        if (!game.Ok || DefaultBuildDirectory().Length == 0)
            throw new InvalidDataException(UiText.Tr("Проверьте файлы игры и клиента EDO.", "Check the game and EDO client files."));
        var password = credential(key);
        if (password is not { Length: 64 } || !password.All(char.IsAsciiHexDigit))
            throw new InvalidDataException(UiText.Tr("Не удалось получить ключ тестового пилота.", "Could not obtain the test pilot credential."));

        const string commander = "Test Pilot";
        RegistrationException? recovery = null;
        {
            using var request = new RegistrationRequest
            {
                Email = remote.Email, Password = password.ToCharArray(), CommanderName = commander,
                Gender = "F", StartId = "shinrarta-jameson", ShipId = "sidewinder"
            };
            try
            {
                var reply = await (register ?? RemoteRegistration.RegisterAsync)(remote.Address, remote.CertificateSha256, request, cancellation);
                if (reply.Email != remote.Email || reply.CommanderName != commander)
                    throw new InvalidDataException(UiText.Tr("Сервер подтвердил другого пилота.", "The server returned a different pilot."));
            }
            catch (RegistrationException error) when (error.Failure is RegistrationFailure.Closed or RegistrationFailure.Duplicate
                or RegistrationFailure.InvalidInput or RegistrationFailure.Rejected)
            {
                // An interrupted setup may have consumed the one-time offer. The regular pack can then
                // reject the old start during local validation, before the duplicate ever reaches the server.
                recovery = error;
            }
        }

        var login = await server.SummaryAsync(remote, password, cancellation);
        if (recovery is not null && login is not { Status: SummaryStatus.Ok })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(recovery).Throw();
        if (login is not { Status: SummaryStatus.Ok, Summary: { } summary } || summary.Commander != commander)
            throw new InvalidDataException(UiText.Tr("Сервер не подтвердил вход тестового пилота.", "The server did not confirm the test pilot login."));
        var pilot = repository.Add(TemplateFor(null, game.Executable) with { Name = commander, RemoteSolo = remote });
        repository.Select(pilot.Name);
        repository.Remember(key, summary);
        freshSummaries.Add(key);
        target.LocalTestPilotKey = key;
        state.Completed = true;
        state.Step = 5;
        SaveSetup(state);
        Append(UiText.Tr("Тестовый пилот готов на локальном сервере.", "The test pilot is ready on the local server."), "info");
    }
}
