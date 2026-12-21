using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>Client visuals installed by the player. Separate from the developer bridge and server administration.</summary>
internal sealed class PlayerMods(string packageDirectory, ModBridgeRunner? testRunner = null)
{
    public const int MaxBytes = 64 * 1024 * 1024;
    private readonly string? root = UpdateService.RootOf(packageDirectory);
    private readonly string executable = Path.Combine(packageDirectory, "mods", "edo-visual-mods.exe");

    private bool Owns(LaunchProfile profile) => root is not null && Path.IsPathFullyQualified(profile.GameExecutable)
        && string.Equals(Path.GetFullPath(profile.GameExecutable), Path.Combine(root, "Game", "EliteDangerous64.exe"),
            StringComparison.OrdinalIgnoreCase);

    public bool Available(LaunchProfile profile) => Owns(profile) && File.Exists(executable)
        && File.Exists(Path.Combine(root!, "Setup", "setup-state.json"));

    public bool HasRecords(LaunchProfile profile)
    {
        if (!Owns(profile)) return false;
        var home = Path.Combine(root!, "Setup", "PlayerMods");
        return File.Exists(Path.Combine(home, "mounted.json"))
            || File.Exists(Path.Combine(home, LauncherMods.ProfileKey(profile), "enabled.json"));
    }

    public async Task<JsonNode> Execute(LaunchProfile profile, JsonObject request, CancellationToken cancellation)
    {
        var action = request["action"]?.GetValue<string>();
        if (action is not ("list" or "toggle" or "delete" or "import" or "prepare"))
            throw new InvalidDataException("Unknown player mod operation.");
        if (!Available(profile))
        {
            var message = Owns(profile)
                ? UiText.Tr("Для модов обновите или восстановите лаунчер через EDO Setup.",
                    "Update or repair the launcher with EDO Setup to use mods.")
                : UiText.Tr("Выберите профиль с копией игры из этой установки EDO Setup.",
                    "Select a profile using this EDO Setup installation's game copy.");
            if (action == "list")
                return new JsonObject { ["available"] = false, ["message"] = message, ["mods"] = new JsonArray(), ["pending"] = false };
            throw new InvalidDataException(message);
        }
        if (action != "list" && testRunner is null)
        {
            var games = Process.GetProcessesByName("EliteDangerous64");
            foreach (var game in games) game.Dispose();
            if (games.Length != 0)
                throw new HostBusyException(UiText.Tr("Сначала закройте игру.", "Close the game first."));
        }
        request["root"] = root;
        request["key"] = LauncherMods.ProfileKey(profile);
        request["language"] = UiText.Language;
        if (testRunner is not null) return await testRunner(request, cancellation);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        return await LauncherMods.RunBridge(start, request, cancellation);
    }
}
