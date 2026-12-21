using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>What Play-time mod preparation decided: the game to start (null = the profile's own stock client), the resources it rewrote,
/// and a warning for the owner when the stock launch goes ahead while TEST is still paired for mods.</summary>
internal sealed record ModPreparation(string? Game, int Patched, bool ServerStillPaired);

/// <summary>Runs one bridge request (JSON in, JSON out). The real one starts <c>py launcher_bridge.py</c>; tests substitute it.</summary>
internal delegate Task<JsonNode> ModBridgeRunner(JsonObject request, CancellationToken cancellation);

internal sealed class LauncherMods
{
    /// <summary>The mod manager root the bridge uses.</summary>
    public static readonly string DefaultManagerRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DangerouslyOffline", "Mods");

    private readonly string packageDirectory;
    private readonly string managerRoot;
    private readonly string script;
    private readonly ModBridgeRunner runner;

    /// <summary>The absolute py.exe found on PATH at host start (null when none): never the bare name, so the launcher folder or the
    /// current directory can never supply it.</summary>
    public string? Python { get; }

    /// <param name="pathVariable">The PATH searched for py.exe (default: this process's PATH).</param>
    public LauncherMods(string packageDirectory, string? managerRoot = null, ModBridgeRunner? runner = null, string? pathVariable = null,
        ModBridgeRunner? playerRunner = null)
    {
        this.packageDirectory = packageDirectory;
        Player = new PlayerMods(packageDirectory, playerRunner);
        this.managerRoot = managerRoot ?? LocalManagerRoot(packageDirectory) ?? DefaultManagerRoot;
        script = Path.Combine(packageDirectory, "mods", "testing_tools", "mod-manager", "launcher_bridge.py");
        Python = ResolvePython(pathVariable ?? Environment.GetEnvironmentVariable("PATH"),
            [Environment.CurrentDirectory, AppContext.BaseDirectory, packageDirectory]);
        this.runner = runner ?? RunPython;
    }

    /// <summary>This PC's mod manager root: <c>managerRoot</c> of <c>mods/local.json</c> (the one-time setup of a PC whose drives differ,
    /// docs/mods/SERVER-MODS-S1.md 8), else <see cref="DefaultManagerRoot"/>. The bridge reads the same file.</summary>
    public string ManagerRoot => managerRoot;
    public PlayerMods Player { get; }

    internal static string? LocalManagerRoot(string packageDirectory)
    {
        var file = Path.Combine(packageDirectory, "mods", "local.json");
        if (!File.Exists(file)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllBytes(file)) is JsonObject doc && doc["managerRoot"] is JsonValue value && value.TryGetValue<string>(out var root)
                && Path.IsPathFullyQualified(root) ? root : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The P1 TEST pairing exists in developer builds only: a release launcher never offers P1, whatever the
    /// package holds (a stray <c>mods/p1-enabled</c> marker included).</summary>
    public bool Available(LaunchProfile profile) => false;

    /// <summary>The bridge's per-profile key: launcher profile name and server account key.</summary>
    public static string ProfileKey(LaunchProfile profile) =>
        "p1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Name + "\n" + ServerKey.For(profile)))).ToLowerInvariant()[..24];

    /// <summary>True when Play must run the bridge: this profile has an enabled mod or ever applied a selection (its manager lock exists),
    /// or this machine's mount record says another profile left TEST and the ModTest copy paired for mods (the stock launch then restores
    /// stock first). Otherwise the profile launches stock without Python or SSH. An unreadable document counts as a record, so the
    /// bridge reports the problem.</summary>
    public bool HasRecords(LaunchProfile profile) => ProfileHasRecords(profile) || MountedForMods();

    private bool ProfileHasRecords(LaunchProfile profile)
    {
        var directory = Path.Combine(managerRoot, "profiles", ProfileKey(profile));
        if (!Directory.Exists(directory)) return false;
        if (File.Exists(Path.Combine(directory, "profile.lock.json")) || File.Exists(Path.Combine(directory, "profile.lock.json.new"))) return true;
        var document = Path.Combine(directory, "profile.json");
        if (!File.Exists(document)) return false;
        try
        {
            return JsonNode.Parse(File.ReadAllBytes(document))?["mods"] is not JsonArray list
                || list.Any(mod => mod?["enabled"] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var on) || on);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return true; }
    }

    /// <summary>launcher_bridge.py's ownership record (cache/launcher-mount.json): the modded resources mounted on the ModTest copy. At rest it is
    /// non-empty only after a mod pairing succeeded (or was interrupted), and it is emptied only after TEST was paired back to stock.</summary>
    private bool MountedForMods()
    {
        var record = Path.Combine(managerRoot, "cache", "launcher-mount.json");
        if (!File.Exists(record)) return false;
        try { return JsonNode.Parse(File.ReadAllBytes(record)) is not JsonObject owned || owned.Count > 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    public async Task<JsonNode> Execute(LaunchProfile profile, JsonObject request, CancellationToken cancellation)
    {
        if (!Available(profile)) throw new InvalidOperationException("Mods are available on the paired TEST profile only.");
        if (!File.Exists(script)) throw new InvalidDataException("The mod manager is missing from this launcher package.");
        request["key"] = ProfileKey(profile);
        return await runner(request, cancellation);
    }

    /// <summary>The mod manager bridge ships with this launcher package (server mod sets need it, without the P1 opt-in marker).</summary>
    public bool BridgeInstalled => File.Exists(script);

    /// <summary>A server mod set action of the bridge (docs/mods/SERVER-MODS-S1.md 6): no launcher profile key, no TEST address gate. The bridge
    /// takes its manager root and play copy from this PC's defaults or <c>mods/local.json</c>, never from the request.</summary>
    public async Task<JsonNode> RunServerSet(JsonObject request, CancellationToken cancellation)
    {
        if (request["action"]?.GetValue<string>() is not ("library" or "inspect-package" or "compose-server-set" or "prepare-server-set"))
            throw new InvalidDataException("Unknown server mod operation.");
        if (!BridgeInstalled) throw new InvalidDataException(UiText.Tr("Менеджер модов не входит в этот пакет лаунчера.", "The mod manager is missing from this launcher package."));
        return await runner(request, cancellation);
    }

    /// <summary>Play-time preparation for a profile with mod records (<see cref="HasRecords"/>): build, mount and pair its selection,
    /// or restore stock after its mods were switched off.</summary>
    public async Task<ModPreparation> Prepare(LaunchProfile profile, CancellationToken cancellation)
    {
        var reply = await Execute(profile, new JsonObject { ["action"] = "prepare", ["originalGame"] = profile.GameExecutable }, cancellation);
        return new(reply["game"]?.GetValue<string>(), reply["patched"]?.GetValue<int>() ?? 0, reply["serverPaired"]?.GetValue<bool>() ?? false);
    }

    /// <summary>The first <c>py.exe</c> in an absolute PATH entry that is not one of <paramref name="excluded"/>
    /// (the current, host and launcher folders). Relative entries such as "." are ignored.</summary>
    public static string? ResolvePython(string? path, IEnumerable<string> excluded)
    {
        var skip = excluded.Where(d => !string.IsNullOrWhiteSpace(d)).Select(Normal).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (path ?? "").Split(Path.PathSeparator))
        {
            var entry = raw.Trim().Trim('"');
            if (entry.Length == 0 || !Path.IsPathFullyQualified(entry)) continue;
            string directory;
            try { directory = Normal(entry); } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (skip.Contains(directory)) continue;
            var candidate = Path.Combine(directory, "py.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string Normal(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private async Task<JsonNode> RunPython(JsonObject request, CancellationToken cancellation)
    {
        if (Python is null)
            throw new InvalidOperationException(UiText.Tr(
                "Для модов нужен Python 3.13+ для Windows (py.exe в PATH), но он не найден. Установите Python с лаунчером py и перезапустите лаунчер.",
                "Mods need Windows Python 3.13+ (py.exe on PATH), and none was found. Install Python with the py launcher, then restart the launcher."));
        var start = new ProcessStartInfo(Python) {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-3", "-B", "-X", "utf8", script }) start.ArgumentList.Add(arg);
        return await RunBridge(start, request, cancellation);
    }

    internal static async Task<JsonNode> RunBridge(ProcessStartInfo start, JsonObject request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start the mod manager.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // Stream UTF-8 directly. A large .edomod must not allocate a second UTF-16 copy or escape Base64 '+'.
        await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, request, new JsonSerializerOptions {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        process.StandardInput.Close();
        // Finish any atomic resource switch before releasing the host's launch/selection gate.
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidDataException(Failure(process.ExitCode, error));
        return JsonNode.Parse(output) ?? throw new InvalidDataException("Empty mod manager reply.");
    }

    /// <summary>The bridge's error text, or the exit code when it printed nothing (never an empty error).</summary>
    public static string Failure(int exitCode, string? stderr) => string.IsNullOrWhiteSpace(stderr)
        ? UiText.Tr("Менеджер модов завершился с кодом {0} без сообщения об ошибке.", "The mod manager exited with code {0} and no error message.", exitCode)
        : stderr.Trim();
}
