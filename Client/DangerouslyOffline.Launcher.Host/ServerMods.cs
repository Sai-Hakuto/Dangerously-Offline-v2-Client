using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DangerouslyOffline.Core;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>What Play-time server mod preparation decided (docs/mods/SERVER-MODS-S1.md 6). <see cref="Active"/> false: the server has no mod set,
/// the launch runs exactly as before (the P1 path included). Active: start <see cref="Game"/> (the play copy) and send <see cref="SetId"/>.</summary>
internal sealed record ServerModsPlay(bool Active, string? Game, string? SetId, int Patched, bool LayoutOnly = false)
{
    public static readonly ServerModsPlay None = new(false, null, null, 0);

    /// <summary>Transient launch target. Preserve the source of settings for a separately bound game.</summary>
    public LaunchProfile ApplyTo(LaunchProfile profile)
    {
        if (!Active) return profile;
        var same = string.Equals(Path.GetFullPath(Game!), Path.GetFullPath(profile.GameExecutable), StringComparison.OrdinalIgnoreCase);
        return profile with { SettingsSourceExecutable = same ? profile.SettingsSourceExecutable : profile.GameExecutable,
            GameExecutable = Game!, ServerModSetId = SetId };
    }
}

/// <summary>The one-time «Понятно» before a server's experimental (lab) mods: shown by the UI before Play (owner decision Q2, once per server).</summary>
public sealed record ServerModsNotice(bool Required, string? Text, int Packages, long Bytes, int Revision);

/// <summary>
/// Server-owned visual mod sets (docs/mods/SERVER-MODS-S1.md): the player's download, verify and mount before Play, and the admin's library,
/// dry run and upload. Every byte travels over the profile's pinned connection (<see cref="IRemoteServer"/>); the mod manager bridge builds and
/// mounts. Packages live in <c>&lt;manager root&gt;\server-mods\library\&lt;sha256&gt;.edomod</c>, shared by every server.
/// </summary>
internal sealed class ServerMods(LauncherMods bridge, IRemoteServer server, TimeProvider clock)
{
    internal const string LayoutFeature="preinstalled-layout-337574-v1";
    internal const string GalaxyNames="d30f11c57448cff8ec3dd0c5c80d9868482ccadb";
    internal const string GalaxySystems="fdf774f3f18fdb890f92f5d7990fe9e61a98b52b";

    /// <summary>EDO Setup's record of the galaxy systems it built into a game copy (tools/edo-setup/edo_setup/layouts_receipt.py).</summary>
    internal const string LayoutReceipt="edo-layouts.json";
    private const string LayoutReceiptFormat="edo-layouts/1";

    /// <summary>The galaxy layout id of a game copy (the folder of EliteDangerous64.exe), from its <see cref="LayoutReceipt"/>
    /// (spec 2026-12-18-edo-layouts-in-release §3). The id is SHA-256 of "edo-layout/1\n" + the decoded MilkyWay and StarSystems content
    /// hashes, so it does not depend on the zlib build that wrote the files; the receipt binds it to the installed bytes, and both
    /// catalogs must still match its SHA-256 and size. Null: no receipt, a damaged one, or catalogs that no longer match it.</summary>
    internal static async Task<string?> ReceiptLayoutIdAsync(string product,CancellationToken cancellation)
    {
        JsonObject receipt;
        try { receipt=JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(product,LayoutReceipt),cancellation)) as JsonObject??throw new JsonException("not an object"); }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or ArgumentException){return null;}
        if(Text(receipt,"format")!=LayoutReceiptFormat||Text(receipt,"layoutId") is not {} id||!RemoteSoloLogin.IsSetId(id)
            ||receipt["files"] is not JsonObject files||receipt["decoded"] is not JsonObject decoded)return null;
        var source=new StringBuilder("edo-layout/1\n");
        foreach(var name in new[]{GalaxyNames,GalaxySystems})
        {
            if(Text(decoded,name) is not {} content||!RemoteSoloLogin.IsSetId(content))return null;
            source.Append(content).Append('\n');
        }
        if(Sha(Encoding.ASCII.GetBytes(source.ToString()))!=id)return null;
        foreach(var name in new[]{GalaxyNames,GalaxySystems})
        {
            if(files[name] is not JsonObject row||Text(row,"sha256") is not {} sha||!RemoteSoloLogin.IsSetId(sha)
                ||row["size"] is not JsonValue sizeValue||!sizeValue.TryGetValue<long>(out var size))return null;
            var file=Path.Combine(product,"Win64","0"+name[0],name);
            try
            {
                if(new FileInfo(file) is not {Exists:true} info||info.Length!=size)return null;
                await using var stream=File.OpenRead(file);
                if(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,cancellation))!=sha)return null;
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException){return null;}
        }
        return id;
    }

    /// <summary>Only builds verified with the same stock catalog pair can use this layout set.</summary>
    internal Func<string,CancellationToken,Task> VerifyGameAsync { get; set; }=async(exe,cancellation)=>
    {
        await using var input=File.OpenRead(exe);
        var hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(input,cancellation));
        if(DangerouslyOffline.Client.NativeClientBuild.TryFromHash(hash)?.Version is not (337574 or 337764))
            throw new InvalidDataException("Unrecognized game image for the installed galaxy catalogs.");
    };

    // The executable is the profile's own game copy (EDO Setup: <root>\Game) or, for an older copy without a receipt, the local server
    // binding. The remote end can require a layout id, but cannot provide a path, package or executable.
    private async Task<ServerModsPlay> PrepareLayoutAsync(LaunchProfile profile,RemoteSoloProfile remote,GameServerModSet set,CancellationToken cancellation)
    {
        if(!set.Gameplay||set.Packages!=0||set.Bytes!=0||!RemoteSoloLogin.IsSetId(set.GameplaySetId))
            throw new InvalidDataException("Invalid 337574 layout requirement.");
        var exe=profile.GameExecutable;
        var binding=Path.Combine(Servers,ServerId(remote)+".layout-337574.txt");
        if(!File.Exists(Path.Combine(Path.GetDirectoryName(exe)??"",LayoutReceipt))&&File.Exists(binding))
        {
            exe=(await File.ReadAllTextAsync(binding,cancellation)).Trim();
            if(!Path.IsPathFullyQualified(exe)||Path.GetFileName(exe)!="EliteDangerous64.exe")
                throw new InvalidDataException("Invalid local 337574 game path.");
        }
        var id=await ReceiptLayoutIdAsync(Path.GetDirectoryName(exe)??"",cancellation)??throw new InvalidDataException(UiText.Tr(
            "Системы галактики не установлены в этой копии игры. Запустите EDO Setup ещё раз (восстановление).",
            "Galaxy systems are not installed in this game copy. Run EDO Setup (Repair)."));
        if(id!=set.GameplaySetId)throw new InvalidDataException(UiText.Tr(
            "Системы галактики не совпадают с этим сервером. Запустите EDO Setup ещё раз (восстановление).",
            "Galaxy systems do not match this server. Run EDO Setup (Repair)."));
        await VerifyGameAsync(exe,cancellation);
        return new(true,exe,id,0,LayoutOnly:true);
    }
    public const int MaxPackages = 32;
    public const long MaxSetBytes = 256L * 1024 * 1024;
    /// <summary>The largest package the parser accepts (packages.MAX_PACKAGE: manifest + 8 recipes of 256 KiB, 64 MiB of assets, 64 KiB slack).</summary>
    public const long MaxPackageBytes = 9L * 256 * 1024 + 64L * 1024 * 1024 + 64 * 1024;
    private const int ChunkLimit = 1024 * 1024;
    private const int UploadChunk = 256 * 1024;
    /// <summary>The admin's last dry run per server: «Сохранить в ожидание» stages exactly what «Проверить» built and showed.</summary>
    private readonly Dictionary<string, (string[] Packages, JsonObject Draft)> drafts = new(StringComparer.Ordinal);

    public string Library => Path.Combine(bridge.ManagerRoot, "server-mods", "library");
    private string Servers => Path.Combine(bridge.ManagerRoot, "server-mods", "servers");

    /// <summary>The per-server identity of the local records: first 24 hex of SHA-256(lower(address) "\n" lower(pin)) (spec 3.6 step 2).</summary>
    public static string ServerId(RemoteSoloProfile remote) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        remote.Address.Trim().TrimEnd('/').ToLowerInvariant() + "\n" + (remote.CertificateSha256 ?? "").Trim().ToLowerInvariant()))).ToLowerInvariant()[..24];

    private static GameServerModSet? ActiveSet(GameServerCapabilities? capabilities)
        => capabilities is { ModSet: { } set } && capabilities.Features?.Contains(GameServerCapabilities.ServerModsFeature, StringComparer.Ordinal) == true ? set : null;

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + UiText.Tr(" МБ", " MB")
        : Math.Max(1, (bytes + 1023) / 1024) + UiText.Tr(" КБ", " KB");

    // ---------------------------------------------------------------- player: notice and Play

    public async Task<ServerModsNotice> NoticeAsync(LaunchProfile profile, CancellationToken cancellation)
    {
        if (profile.RemoteSolo is not { } remote || ActiveSet(await server.CapabilitiesAsync(remote, cancellation)) is not { Packages: > 0 } set)
            return new(false, null, 0, 0, 0);
        var text = UiText.Tr("Этот сервер использует экспериментальные моды: {0} пакет(ов), {1}. Они ещё не проверены владельцем в игре. Лаунчер скачает и установит их сам в отдельную копию игры.",
            "This server uses experimental mods: {0} package(s), {1}. They have not been tested in game by the owner yet. The launcher downloads and installs them itself into a separate copy of the game.",
            set.Packages, Size(set.Bytes));
        return new(set.Lab && !Acknowledged(remote), text, set.Packages, set.Bytes, set.Revision);
    }

    private string AckFile(RemoteSoloProfile remote) => Path.Combine(Servers, ServerId(remote) + ".json");
    private bool Acknowledged(RemoteSoloProfile remote)
    {
        try { return JsonNode.Parse(File.ReadAllBytes(AckFile(remote)))?["labNoticeAcknowledged"] is JsonValue value && value.TryGetValue<bool>(out var on) && on; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public void Acknowledge(LaunchProfile profile)
    {
        if (profile.RemoteSolo is not { } remote) throw new InvalidOperationException(UiText.Tr("Моды сервера есть только у профиля удалённого сервера.", "Server mods exist only for a remote server profile."));
        Directory.CreateDirectory(Servers);
        var file = AckFile(remote);
        File.WriteAllText(file + ".tmp", new JsonObject { ["labNoticeAcknowledged"] = true, ["at"] = clock.GetUtcNow().ToString("O") }.ToJsonString());
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>Check only reads public capabilities and local files. Never authenticate, download or mount mods here.</summary>
    public async Task<LaunchProfile> CheckLayoutAsync(LaunchProfile profile, CancellationToken cancellation)
    {
        if (profile.RemoteSolo is not { } remote) return profile;
        var capabilities = await server.CapabilitiesAsync(remote, cancellation);
        return (await ResolveLayoutAsync(profile, remote, capabilities, cancellation)).ApplyTo(profile);
    }

    private Task<ServerModsPlay> ResolveLayoutAsync(LaunchProfile profile, RemoteSoloProfile remote,
        GameServerCapabilities? capabilities, CancellationToken cancellation) =>
        capabilities?.Features?.Contains(LayoutFeature, StringComparer.Ordinal) == true
            ? PrepareLayoutAsync(profile, remote, ActiveSet(capabilities) ?? throw new InvalidDataException("Missing galaxy layout identifier."), cancellation)
            : Task.FromResult(ServerModsPlay.None);

    /// <summary>Play: the server's active set is downloaded, verified, built and mounted before the launch flow, or the start is refused with the reason.</summary>
    public async Task<ServerModsPlay> PrepareAsync(LaunchProfile profile, string? password, Action<string> note, CancellationToken cancellation)
    {
        if (profile.RemoteSolo is not { } remote || string.IsNullOrEmpty(password)) return ServerModsPlay.None;
        var capabilities = await server.CapabilitiesAsync(remote, cancellation);
        var layout = await ResolveLayoutAsync(profile, remote, capabilities, cancellation);
        if (layout.Active) return layout;
        if (ActiveSet(capabilities) is not { Packages: > 0 } set) return ServerModsPlay.None;
        if (!bridge.BridgeInstalled)
            throw new InvalidOperationException(UiText.Tr("Этому серверу нужны моды, а менеджер модов не входит в этот пакет лаунчера. Обновите лаунчер.",
                "This server needs mods, and this launcher package has no mod manager. Update the launcher."));
        if (set.Lab && !Acknowledged(remote))
            throw new InvalidOperationException(UiText.Tr("Сначала подтвердите экспериментальные моды сервера («Понятно») и нажмите «Играть» ещё раз.",
                "Confirm the server's experimental mods first («Understood»), then press Play again."));
        note(UiText.Tr("Моды сервера: {0} пакет(ов), {1}, ревизия {2}", "Server mods: {0} package(s), {1}, revision {2}", set.Packages, Size(set.Bytes), set.Revision));
        var (token, manifestText) = await SessionAsync(remote, password, set, cancellation);
        var manifest = JsonNode.Parse(manifestText)?.AsObject() ?? throw new InvalidDataException("Empty mod manifest.");
        if (manifest["gameplaySetId"]?.GetValue<string>() != set.GameplaySetId)
            throw new InvalidDataException(UiText.Tr("Манифест модов сервера не совпадает с его объявлением; нажмите «Играть» ещё раз.", "The server's mod manifest differs from what it announced; press Play again."));
        var rows = (manifest["packages"] as JsonArray ?? []).Select(row => (Sha: row?["sha256"]?.GetValue<string>() ?? "", Bytes: row?["bytes"]?.GetValue<long>() ?? -1)).ToArray();
        if (rows.Length > MaxPackages || rows.Any(r => !RemoteSoloLogin.IsSetId(r.Sha) || r.Bytes is < 0 or > MaxPackageBytes) || rows.Sum(r => r.Bytes) > MaxSetBytes)
            throw new InvalidDataException(UiText.Tr("Манифест модов сервера превышает ограничения.", "The server's mod manifest exceeds the limits."));
        var missing = rows.Where(r => !File.Exists(LibraryFile(r.Sha))).ToArray();
        if (missing.Length > 0)
        {
            RequireFreeSpace(missing.Sum(r => r.Bytes));
            note(UiText.Tr("Загружаю моды: {0} пакет(ов), {1}", "Downloading mods: {0} package(s), {1}", missing.Length, Size(missing.Sum(r => r.Bytes))));
            // The mods token lives 10 minutes: a slow link signs in again once per expiry and resumes from the .part file.
            async Task<string> Renew() => (await SessionAsync(remote, password, set, cancellation)).Token;
            foreach (var (sha, bytes) in missing) token = await DownloadAsync(remote, token, Renew, sha, bytes, cancellation);
        }
        note(UiText.Tr("Сборка и установка модов…", "Building and installing mods…"));
        var reply = await bridge.RunServerSet(new JsonObject { ["action"] = "prepare-server-set", ["manifest"] = manifestText, ["manifestSha256"] = set.ManifestSha256 }, cancellation);
        var game = reply["game"]?.GetValue<string>() ?? throw new InvalidDataException("The mod manager named no game.");
        return new(true, game, set.GameplaySetId, reply["patched"]?.GetValue<int>() ?? 0);
    }

    private async Task<(string Token, string Manifest)> SessionAsync(RemoteSoloProfile remote, string password, GameServerModSet set, CancellationToken cancellation)
    {
        JsonNode reply;
        try { reply = await server.ModsAsync(remote, "mods/session", new JsonObject { ["email"] = remote.Email, ["password"] = password }, cancellation); }
        catch (GameServerException refused) when (refused.Status == 401) { throw new InvalidOperationException(UiText.Tr("Неверная почта или пароль", "Wrong e-mail or password")); }
        var manifest = reply["manifest"]?.GetValue<string>() ?? throw new InvalidDataException("The server sent no mod manifest.");
        var token = reply["token"]?.GetValue<string>() ?? throw new InvalidDataException("The server sent no mods token.");
        if (Sha(Encoding.UTF8.GetBytes(manifest)) != set.ManifestSha256 || reply["manifestSha256"]?.GetValue<string>() != set.ManifestSha256)
            throw new InvalidDataException(UiText.Tr("Моды сервера изменились во время запуска; нажмите «Играть» ещё раз.", "The server's mods changed during the start; press Play again."));
        return (token, manifest);
    }

    private string LibraryFile(string sha) => Path.Combine(Library, sha + ".edomod");

    private void RequireFreeSpace(long bytes)
    {
        Directory.CreateDirectory(Library);
        var root = Path.GetPathRoot(Path.GetFullPath(Library));
        if (root is not null && new DriveInfo(root) is { IsReady: true } drive && drive.AvailableFreeSpace < bytes + bytes / 10 + 64L * 1024 * 1024)
            throw new IOException(UiText.Tr("Мало места на диске {0} для модов сервера ({1} нужно).", "Not enough space on {0} for the server's mods ({1} needed).", root, Size(bytes)));
    }

    /// <summary>One package into the library: appended to <c>.part</c> (resumed by its length), checked against its SHA-256, then renamed. A wrong
    /// final hash deletes the part (spec E16).</summary>
    private async Task<string> DownloadAsync(RemoteSoloProfile remote, string token, Func<Task<string>> renew, string sha, long bytes, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Library);
        var part = LibraryFile(sha) + ".part";
        // A part longer than the package is stale (an Append stream cannot truncate it): start over.
        if (new FileInfo(part) is { Exists: true } stale && stale.Length > bytes) stale.Delete();
        await using (var output = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            var renewed = false;
            while (output.Length < bytes)
            {
                JsonNode reply;
                try { reply = await server.ModsAsync(remote, "mods/chunk", new JsonObject { ["token"] = token, ["sha256"] = sha, ["offset"] = output.Length }, cancellation); }
                catch (GameServerException expired) when (expired.Status == 401 && !renewed)
                {
                    renewed = true;
                    token = await renew();
                    continue;
                }
                renewed = false;
                var data = Convert.FromBase64String(reply["data"]?.GetValue<string>() ?? "");
                if (reply["offset"]?.GetValue<long>() != output.Length || reply["total"]?.GetValue<long>() != bytes || data.Length == 0 || data.Length > ChunkLimit
                    || output.Length + data.Length > bytes)
                    throw new InvalidDataException(UiText.Tr("Сервер прислал повреждённую часть мода; нажмите «Играть» ещё раз.", "The server sent a damaged part of a mod; press Play again."));
                await output.WriteAsync(data, cancellation);
            }
            await output.FlushAsync(cancellation);
        }
        if (Sha(await File.ReadAllBytesAsync(part, cancellation)) != sha)
        {
            File.Delete(part);
            throw new InvalidDataException(UiText.Tr("Мод сервера не прошёл проверку SHA-256 и удалён; нажмите «Играть» ещё раз.", "A server mod failed its SHA-256 check and was deleted; press Play again."));
        }
        File.Move(part, LibraryFile(sha), true);
        return token;
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    // ---------------------------------------------------------------- admin: library, dry run, upload, stage

    public Task<JsonNode> LibraryAsync(CancellationToken cancellation) => bridge.RunServerSet(new JsonObject { ["action"] = "library" }, cancellation);

    /// <summary>A local .edomod into the library, validated by the same parser every player's launcher runs (visual-only in S1).</summary>
    public Task<JsonNode> ImportAsync(byte[] data, CancellationToken cancellation)
    {
        if (data.Length == 0 || data.Length > MaxPackageBytes) throw new InvalidDataException(UiText.Tr("Пакет пуст или больше допустимого размера.", "The package is empty or over the size limit."));
        return bridge.RunServerSet(new JsonObject { ["action"] = "inspect-package", ["data"] = Convert.ToBase64String(data) }, cancellation);
    }

    /// <summary>«Проверить»: the local build of a selection (nothing is sent). Its draft is what «Сохранить в ожидание» stages for this server.</summary>
    public async Task<JsonNode> ComposeAsync(LaunchProfile profile, IReadOnlyList<string> packages, CancellationToken cancellation)
    {
        if (profile.RemoteSolo is not { } remote) throw new InvalidOperationException(UiText.Tr("Моды сервера есть только у профиля удалённого сервера.", "Server mods exist only for a remote server profile."));
        var chosen = CheckSelection(packages);
        var reply = await bridge.RunServerSet(new JsonObject { ["action"] = "compose-server-set", ["packages"] = new JsonArray(chosen.Select(p => (JsonNode)p).ToArray()) }, cancellation);
        if (reply["draft"] is not JsonObject draft) throw new InvalidDataException("The mod manager returned no draft.");
        lock (drafts) drafts[ServerId(remote)] = (chosen.Order(StringComparer.Ordinal).ToArray(), (JsonObject)draft.DeepClone());
        return reply;
    }

    private static string[] CheckSelection(IReadOnlyList<string> packages)
    {
        if (packages.Count > MaxPackages || packages.Distinct(StringComparer.Ordinal).Count() != packages.Count || packages.Any(p => !RemoteSoloLogin.IsSetId(p)))
            throw new InvalidDataException(UiText.Tr("Выберите до {0} разных пакетов.", "Choose up to {0} different packages.", MaxPackages));
        return [.. packages];
    }

    /// <summary>The admin operations the host performs itself (they need several calls): <c>mods.upload</c> {sha256} sends one library package,
    /// <c>mods.stage</c> {packages, baseRevision} uploads the dry run's draft and stages it. Everything else is a plain pass-through.</summary>
    public static bool HostOperation(string operation) => operation is "mods.upload" or "mods.stage";

    public async Task<AdminResult> AdminAsync(RemoteSoloProfile remote, string password, string operation, JsonObject? arguments, CancellationToken cancellation)
    {
        try
        {
            if (operation == "mods.upload")
            {
                var sha = Text(arguments, "sha256");
                if (!RemoteSoloLogin.IsSetId(sha)) throw new InvalidDataException("sha256 must be 64 lowercase hex.");
                var path = LibraryFile(sha!);
                if (!File.Exists(path)) throw new InvalidDataException(UiText.Tr("Пакета нет в библиотеке модов этого ПК.", "The package is not in this PC's mod library."));
                var data = await File.ReadAllBytesAsync(path, cancellation);
                if (Sha(data) != sha) throw new InvalidDataException(UiText.Tr("Пакет в библиотеке повреждён; добавьте его заново.", "The library package is damaged; add it again."));
                return await UploadAsync(remote, password, "package", sha!, data, cancellation);
            }
            // mods.stage: the draft of the last «Проверить» for exactly these packages.
            var packages = CheckSelection((arguments?["packages"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").ToArray());
            JsonObject draft;
            lock (drafts)
            {
                if (!drafts.TryGetValue(ServerId(remote), out var last) || !last.Packages.SequenceEqual(packages.Order(StringComparer.Ordinal)))
                    throw new InvalidOperationException(UiText.Tr("Сначала нажмите «Проверить» для этого набора.", "Press «Check» for this selection first."));
                draft = (JsonObject)last.Draft.DeepClone();
            }
            var bytes = Encoding.UTF8.GetBytes(draft.ToJsonString());
            var sent = await UploadAsync(remote, password, "draft", Sha(bytes), bytes, cancellation);
            if (sent.Status != 200) return sent;
            var stage = new JsonObject { ["draft"] = Sha(bytes), ["baseRevision"] = arguments?["baseRevision"]?.DeepClone() };
            return await server.AdminAsync(remote, password, "mods.stage", stage, cancellation);
        }
        catch (GameServerException refused) { return new(refused.Status, null, refused.Message, refused.Code, refused.RetryAfterSeconds); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or FormatException)
        { return new(400, null, error.Message, "invalid_request", null); }
    }

    private static string? Text(JsonObject? arguments, string name) => arguments?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>mods.upload.begin (one sign-in) then sequential chunks on the upload token; a 409 <c>offset</c> continues from the server's count.</summary>
    private async Task<AdminResult> UploadAsync(RemoteSoloProfile remote, string password, string kind, string sha, byte[] data, CancellationToken cancellation)
    {
        var begun = await server.AdminAsync(remote, password, "mods.upload.begin", new JsonObject { ["kind"] = kind, ["sha256"] = sha, ["bytes"] = data.LongLength }, cancellation);
        if (begun.Status != 200 || begun.Data is not JsonObject reply) return begun;
        if (reply["present"] is JsonValue present && present.TryGetValue<bool>(out var already) && already) return new(200, new JsonObject { ["present"] = true, ["sha256"] = sha }, null, null, null);
        var token = reply["token"]?.GetValue<string>() ?? throw new InvalidDataException("The server sent no upload token.");
        var chunk = Math.Clamp(reply["chunk"]?.GetValue<int>() ?? UploadChunk, 1, UploadChunk);
        long offset = 0;
        var complete = false;
        while (!complete)
        {
            var length = (int)Math.Min(chunk, data.LongLength - offset);
            try
            {
                var sent = await server.ModsAsync(remote, "mods/upload", new JsonObject { ["token"] = token, ["offset"] = offset,
                    ["data"] = Convert.ToBase64String(data, (int)offset, length) }, cancellation);
                offset = sent["received"]?.GetValue<long>() ?? offset + length;
                complete = sent["complete"]?.GetValue<bool>() == true;
            }
            catch (GameServerException refused) when (refused.Code == "offset" && refused.Status == 409)
            {
                throw new InvalidOperationException(UiText.Tr("Загрузка на сервер сбилась; нажмите ещё раз.", "The upload to the server went out of step; try again."));
            }
            if (!complete && offset >= data.LongLength) throw new InvalidDataException("The server did not complete the upload.");
        }
        return new(200, new JsonObject { ["present"] = false, ["sha256"] = sha, ["bytes"] = data.LongLength }, null, null, null);
    }
}
