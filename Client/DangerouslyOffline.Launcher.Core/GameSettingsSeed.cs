using System.Security.Cryptography;
using System.Text;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

public enum SeedOutcome { Seeded, AlreadyPresent, NoSource, NoAccount, Failed }
public sealed record SeedResult(SeedOutcome Outcome, int Files, string Detail);

/// <summary>
/// Copy option files for one server account into the installation actually launched.
/// The bootstrapper owns the marker, profile lock and AppContainer. No game saves or caches are shared.
/// </summary>
public static class GameSettingsSeed
{
    public static readonly string[] Groups = ["Audio", "Graphics", "Controls", "Bindings", "Startup", "GUI", "Player"];
    private static readonly string[] Extensions = [".xml", ".start", ".binds", ".gui", ".fov"];
    private const long MaximumFile = 4 * 1024 * 1024, MaximumTotal = 16 * 1024 * 1024;
    private const int MaximumFiles = 256;
    private static readonly string OptionsPath = Path.Combine("LocalAppData", "Frontier Developments", "Elite Dangerous", "Options");

    public static string DefaultRoot => Path.Combine(DangerouslyOffline.Client.ProductStorage.Root, "GameProfiles");

    /// <summary>OwnedOfflineGame.cs: the parent of "Products" when the exe sits in Products\&lt;product&gt;, else the exe's directory.</summary>
    public static string InstallationDirectory(string gameExecutable)
    {
        var product = Path.GetDirectoryName(Path.GetFullPath(gameExecutable)) ?? throw new ArgumentException("A game executable path is required.");
        var parent = Directory.GetParent(product);
        return parent?.Name.Equals("Products", StringComparison.OrdinalIgnoreCase) == true ? parent.Parent!.FullName : product;
    }

    /// <summary>PersistentGameProfile.OpenCore: first 32 hex of SHA-256(UTF-8(UPPER(full path without a trailing separator))).</summary>
    public static string Key(string path)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant())))[..32];

    public static string OnlineIdentity(string installation, string certificateSha256, string accountId)
        => Path.Combine(installation, "EDO-online-" + certificateSha256 + "-" + accountId);

    /// <summary>The «Как в игре» accent of one remote-solo account: from that account's own game profile. No account or no usable file: amber.</summary>
    public static string HudAccentFor(string root, string gameExecutable, string certificateSha256, string? accountId)
    {
        if (accountId is not { Length: 32 } || !accountId.All(Uri.IsHexDigit)) return DangerouslyOffline.OnlineClient.HudAccent.Amber;
        try { return DangerouslyOffline.OnlineClient.HudAccent.ForProfile(Path.Combine(root, Key(OnlineIdentity(InstallationDirectory(gameExecutable), certificateSha256, accountId)))); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return DangerouslyOffline.OnlineClient.HudAccent.Amber; }
    }

    public static string LocalGameOptions => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Frontier Developments", "Elite Dangerous", "Options");

    private static string History(string root, string certificate, string account)
        => Path.Combine(root, "last-client-" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(certificate.ToUpperInvariant() + "-" + account.ToUpperInvariant())))[..32] + ".txt");

    private static bool Recognized(string folder)
    {
        var file = new FileInfo(Path.Combine(folder, "profile.json"));
        if (!file.Exists || file.Length > 4096 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        var key = Path.GetFileName(folder);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file.FullName));
        var marker = doc.RootElement;
        return marker.ValueKind == System.Text.Json.JsonValueKind.Object &&
            marker.TryGetProperty("Version", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var version) && version == 1 &&
            marker.TryGetProperty("InstallationKey", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String && id.GetString() == key &&
            marker.TryGetProperty("AppContainerName", out var container) && container.ValueKind == System.Text.Json.JsonValueKind.String &&
            (container.GetString() == "DangerouslyOffline.Play." + key);
    }

    // Remember the install only after a successful launch. Recompute the profile key from the
    // current account on every use rather than trusting a saved directory as a source of files.
    public static string? Remember(string root, string executable, string certificate, string? account)
    {
        if (account is not { Length: 32 } || !account.All(Uri.IsHexDigit)) return null;
        try
        {
            var installation = InstallationDirectory(executable);
            var profile = Path.Combine(root, Key(OnlineIdentity(installation, certificate, account)));
            if (!Recognized(profile)) return null;
            var history = History(root, certificate, account);
            var temp = history + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, installation);
            File.Move(temp, history, true);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        { return UiText.Tr("Не удалось запомнить папку настроек игры. {0}", "Could not remember the game settings folder. {0}", error.Message); }
    }

    private static void CheckDirectory(string path, string root)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
        {
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked settings directory: " + dir.Name);
            if (dir.FullName.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase)) return;
        }
        throw new IOException("Unexpected settings location.");
    }

    private static bool Allowed(FileInfo file, string group)
    {
        if (group == "Player") return file.Name.Equals("StartPreset.start", StringComparison.OrdinalIgnoreCase) ||
            (file.Name.StartsWith("Custom.", StringComparison.OrdinalIgnoreCase) && file.Extension.Equals(".misc", StringComparison.OrdinalIgnoreCase));
        return Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase) ||
            group == "Graphics" && file.Extension.Equals(".fxcfg", StringComparison.OrdinalIgnoreCase) ||
            file.Name.EndsWith(".binds.backup", StringComparison.OrdinalIgnoreCase);
    }

    public static SeedResult Run(string root, string gameExecutable, string certificateSha256, string? accountId,
        string? sourceGameExecutable = null, string? localOptions = null)
    {
        if (accountId is not { Length: 32 } || !accountId.All(Uri.IsHexDigit))
            return new(SeedOutcome.NoAccount, 0, UiText.Tr("Пропущено: сервер ещё не сообщил номер аккаунта", "Skipped: the server has not reported the account number yet"));
        var present = new SeedResult(SeedOutcome.AlreadyPresent, 0, UiText.Tr("Настройки игры для этого аккаунта уже есть", "Game settings for this account already exist"));
        var missing = new SeedResult(SeedOutcome.NoSource, 0, UiText.Tr("Нет настроек для переноса", "No settings to copy"));
        try
        {
            var installation = InstallationDirectory(gameExecutable);
            var configured = sourceGameExecutable is null ? installation : InstallationDirectory(sourceGameExecutable);
            string AccountFolder(string install) => Path.Combine(root, Key(OnlineIdentity(install, certificateSha256, accountId)));
            var online = AccountFolder(installation);
            var exists = Directory.Exists(online);
            var options = Path.Combine(online, OptionsPath);
            CheckDirectory(options, root);
            if (exists && !Recognized(online)) return present;

            var history = new FileInfo(History(root, certificateSha256, accountId));
            var previous = history.Exists && history.Length <= 4096 && !history.Attributes.HasFlag(FileAttributes.ReparsePoint)
                ? File.ReadAllText(history.FullName) : null;
            if (exists && previous is not null && string.Equals(previous, installation, StringComparison.OrdinalIgnoreCase)) return present;

            var sources = new List<string>();
            foreach (var install in new[] { previous, configured })
            {
                if (string.IsNullOrEmpty(install) || !Path.IsPathFullyQualified(install)) continue;
                var folder = AccountFolder(install);
                if (folder == online || !Directory.Exists(folder)) continue;
                CheckDirectory(folder, root);
                if (Recognized(folder)) sources.Add(Path.Combine(folder, OptionsPath));
            }
            // A partial existing account can only be repaired from that same account.
            if (!exists)
            {
                sources.Add(Path.Combine(root, Key(configured), OptionsPath));
                if (localOptions is not null) sources.Add(localOptions);
            }
            var copies = new List<(FileInfo File, string Group)>();
            foreach (var source in sources.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(source)) continue;
                CheckDirectory(source, source == localOptions ? source : root);
                long total = 0;
                foreach (var group in Groups)
                {
                    var directory = new DirectoryInfo(Path.Combine(source, group));
                    if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    foreach (var file in directory.EnumerateFiles())
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > MaximumFile || !Allowed(file, group)) continue;
                        if (copies.Count >= MaximumFiles || (total += file.Length) > MaximumTotal)
                            return new(SeedOutcome.Failed, 0, UiText.Tr("Превышен размер настроек игры", "Game settings exceed the size limit"));
                        copies.Add((file, group));
                    }
                }
                if (copies.Count != 0) break;
            }
            if (copies.Count == 0) return exists ? present : missing;
            Directory.CreateDirectory(root);
            var lockFile = online + ".lock";
            if (new FileInfo(lockFile).LinkTarget is not null) throw new IOException("Linked profile lock.");
            using var lease = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (Directory.Exists(online) != exists || exists && !Recognized(online)) return present;
            var stage = online + ".seed-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stage);
            var count = 0;
            try
            {
                foreach (var (file, group) in copies)
                {
                    var target = Path.Combine(stage, OptionsPath, group);
                    Directory.CreateDirectory(target);
                    file.CopyTo(Path.Combine(target, file.Name), false);
                }
                if (exists)
                {
                    foreach (var (file, group) in copies)
                    {
                        var target = Path.Combine(options, group);
                        CheckDirectory(target, root);
                        Directory.CreateDirectory(target);
                        var destination = Path.Combine(target, file.Name);
                        if (File.Exists(destination)) continue;
                        File.Move(Path.Combine(stage, OptionsPath, group, file.Name), destination);
                        count++;
                    }
                }
                else
                {
                    var key = Path.GetFileName(online);
                    File.WriteAllText(Path.Combine(stage, "profile.json"),
                        System.Text.Json.JsonSerializer.Serialize(new { Version = 1, InstallationKey = key, AppContainerName = "DangerouslyOffline.Play." + key }));
                    Directory.Move(stage, online);
                    count = copies.Count;
                }
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
            return count == 0 ? present : new(SeedOutcome.Seeded, count,
                UiText.Tr("Перенесено файлов настроек: {0}", "Settings files copied: {0}", count));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        { return new(SeedOutcome.Failed, 0, UiText.Tr("Настройки не перенесены: {0}", "Settings not copied: {0}", error.Message)); }
    }
}
