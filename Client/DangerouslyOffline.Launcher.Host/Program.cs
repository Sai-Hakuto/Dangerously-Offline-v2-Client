using System.Text.Json;
using DangerouslyOffline.Launcher;
using DangerouslyOffline.Launcher.Host;

// edo-launcher-host: the headless launcher behind the Tauri window (REWORK-SPEC.md section 3).
//   stdin line 1   the per-run bearer token (never on the command line)
//   optional private test setup: stdout {"localTestPilotKey":"..."} requests a generated credential on stdin
//   stdout         {"port":N} once the API listens on 127.0.0.1:N
//   stdin EOF      the window is gone: stop the session gracefully and exit
// Options: --profiles-dir <dir> (default %LOCALAPPDATA%\EDO Launcher), --merge-profiles <file> (repeatable),
//          --seed-root <dir> (game settings profiles root), --allow-origin <origin> (repeatable, replaces the default list).
var profilesDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EDO Launcher");
var merge = new List<string>(); var origins = new List<string>(); var seedRoot = GameSettingsSeed.DefaultRoot;
for (var i = 0; i < args.Length; i++)
{
    string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException("Missing value for " + args[i]);
    switch (args[i])
    {
        case "--profiles-dir": profilesDirectory = Path.GetFullPath(Value()); break;
        case "--merge-profiles": merge.Add(Path.GetFullPath(Value())); break;
        case "--seed-root": seedRoot = Path.GetFullPath(Value()); break;
        case "--allow-origin": origins.Add(Value()); break;
        default: Console.Error.WriteLine("Unknown option: " + args[i]); return 2;
    }
}
var token = Console.In.ReadLine()?.Trim();
if (token is not { Length: >= 32 } || !token.All(char.IsAsciiLetterOrDigit)) { Console.Error.WriteLine("A token line is required on stdin."); return 2; }

await using var host = new LauncherHost(new SidecarOptions { ProfilesDirectory = profilesDirectory, MergeProfiles = merge, SeedRoot = seedRoot,
    Shortcuts = new WindowsShortcutWriter(), Netguard = new WindowsNetguardProbe() });
host.Open();
try
{
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    await host.InitializeLocalTestPilotAsync(key =>
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new { localTestPilotKey = key }));
        Console.Out.Flush();
        return Console.In.ReadLine();
    }, startup.Token);
}
catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException
    or RegistrationException or SetupRefusedException or OperationCanceledException or JsonException or NotSupportedException)
{
    // Never relay a server-supplied error or a request body over the startup channel.
    var reason = error is RegistrationException refused ? refused.Failure.ToString() : error.GetType().Name;
    var startupError = DangerouslyOffline.OnlineClient.UiText.Tr(
        "Не удалось подготовить тестового пилота ({0}). Проверьте локальный сервер и файлы игры, затем перезапустите лаунчер.",
        "Could not prepare the test pilot ({0}). Check the local server and game files, then restart the launcher.", reason);
    Console.Out.WriteLine(JsonSerializer.Serialize(new { startupError }));
    return 2;
}
var (app, port) = await HostApi.StartAsync(host, token, origins.Count > 0 ? origins : null);
Console.Out.WriteLine(JsonSerializer.Serialize(new { port }));
Console.Out.Flush();
// The parent holds our stdin open for its lifetime; EOF (or a "quit" line) ends the sidecar.
while (Console.In.ReadLine() is { } line && line.Trim() != "quit") { }
await host.DisposeAsync();
await app.StopAsync(TimeSpan.FromSeconds(5));
return 0;
