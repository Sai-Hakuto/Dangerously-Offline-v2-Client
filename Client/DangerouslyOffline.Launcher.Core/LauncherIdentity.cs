using System.Text.Json;
using System.Text.RegularExpressions;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

/// <summary>
/// Which launcher package is running. Package-Launcher.ps1 writes <see cref="FileName"/> next to the exes
/// (<c>{"schema":1,"label":"c8","revision":"&lt;git sha&gt;"}</c>); without it the label falls back to the folder name
/// (<c>edo-launcher-terminal-c7</c> gives <c>c7</c>), and a development run shows <c>dev</c>.
/// </summary>
public sealed record LauncherPackageInfo(string Label, string? Revision, string Directory)
{
    public const string FileName = "launcher-package.json";
    private static readonly Regex PackageSuffix = new(@"-(c\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SafeLabel = new(@"^[\p{L}\p{N} ._()+-]{1,40}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeRevision = new(@"^[0-9a-fA-F]{7,64}$", RegexOptions.CultureInvariant);

    /// <summary>The package's own client folder (<c>client\</c> next to the launcher), when this is a full package.</summary>
    public string? ClientDirectory => System.IO.Directory.Exists(Path.Combine(Directory, "client")) ? Path.Combine(Directory, "client") : null;

    public static LauncherPackageInfo Read(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string? label = null, revision = null;
        var file = Path.Combine(full, FileName);
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length <= 16 * 1024)
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (document.RootElement.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String && l.GetString() is { } text && SafeLabel.IsMatch(text.Trim()))
                        label = text.Trim();
                    if (document.RootElement.TryGetProperty("revision", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { } sha && SafeRevision.IsMatch(sha))
                        revision = sha.ToLowerInvariant();
                }
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        if (label is null)
        {
            var folder = Path.GetFileName(full);
            label = PackageSuffix.Match(folder) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant()
                : folder.Equals("release", StringComparison.OrdinalIgnoreCase) || folder.Equals("debug", StringComparison.OrdinalIgnoreCase)
                  || folder.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? "dev"
                : SafeLabel.IsMatch(folder) ? folder : "dev";
        }
        return new(label, revision, full);
    }
}

/// <summary>The server a profile plays on, in owner words. Ports from docs/TEST-INSTANCE.md: 48081 is the live server, 48091 the test copy.</summary>
public sealed record ServerPlacement(string Role, string Label, string Host, int? Port)
{
    public const int LivePort = 48081, TestPort = 48091;
    /// <summary><see cref="Offline"/> is the old profile type without a server: still shown, no longer started.</summary>
    public const string Live = "live", Test = "test", Other = "other", Offline = "offline";

    /// <summary>The server runs on this PC (<see cref="IsLocal"/>): the launcher then says «Local server», otherwise «Remote server».</summary>
    public bool Local { get; init; }

    /// <summary>The one rule for "this PC": the host is localhost or a loopback address (127.0.0.0/8, ::1). Words only: a check that guards
    /// something (the local server's folder, the pilot save override) keeps its own stricter rule.</summary>
    public static bool IsLocal(string? address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)) return false;
        var host = uri.DnsSafeHost.TrimEnd('.');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    public static ServerPlacement Of(LaunchProfile profile)
    {
        if (profile.RemoteSolo is not { } remote) return new(Offline, UiText.Tr("Старый тип, не поддерживается", "Old type, not supported"), "", null);
        if (!Uri.TryCreate(remote.Address?.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return new(Other, UiText.Tr("Сервер (адрес не распознан)", "Server (address not recognised)"), remote.Address ?? "", null);
        var port = uri.IsDefaultPort ? (int?)null : uri.Port;
        ServerPlacement placement = port switch
        {
            LivePort => new(Live, UiText.Tr("Живой сервер", "Live server"), uri.Host, port),
            TestPort => new(Test, UiText.Tr("Тестовый сервер", "Test server"), uri.Host, port),
            _ => new(Other, UiText.Tr("Сервер ", "Server ") + uri.Host + (port is { } p ? ":" + p : ""), uri.Host, port)
        };
        return placement with { Local = IsLocal(remote.Address) };
    }

    /// <summary>The sidebar line: "Live server · 48081" (Russian: "Живой сервер · 48081").</summary>
    public string Short => Role is Live or Test && Port is { } p ? Label + " · " + p : Label;
}

/// <summary>
/// One pilot = one server account e-mail. Profiles of the same pilot on different servers (live, test) share the game language and
/// are offered as a server switch. Offline profiles are their own pilot.
/// </summary>
public static class PilotKey
{
    public static string? For(LaunchProfile profile) => profile.RemoteSolo is { } r && !string.IsNullOrWhiteSpace(r.Email) ? r.Email.Trim().ToLowerInvariant() : null;

    public static bool Same(LaunchProfile a, LaunchProfile b) => For(a) is { } x && For(b) is { } y && x == y;
}

/// <summary>What the profile runs: the game copy (its root folder, not the deep exe path) and the EDO client build with its revision.</summary>
public sealed record ClientPlacement(string GameExecutable, string GameRoot, string BuildDirectory, string? BuildPackage, string? BuildRevision, bool ForeignBuild)
{
    /// <summary>
    /// <paramref name="packageClient"/> is the running launcher package's own client folder (null in development): a profile whose build
    /// folder is another package's client folder (...\<package>\client) runs that package's client (the c7 BUILD.md trap) and is flagged;
    /// an offline build folder of its own is not.
    /// </summary>
    public static ClientPlacement Of(LaunchProfile profile, string? packageClient, Func<string, string?>? revisionOf = null)
    {
        var exe = profile.GameExecutable?.Trim() ?? "";
        var build = profile.BuildDirectory?.Trim() ?? "";
        var trimmedBuild = build.Length == 0 ? "" : Path.TrimEndingDirectorySeparator(build.Replace('/', '\\'));
        string? package = null;
        if (trimmedBuild.Length > 0 && string.Equals(Path.GetFileName(trimmedBuild), "client", StringComparison.OrdinalIgnoreCase))
            package = Path.GetFileName(Path.GetDirectoryName(trimmedBuild));
        var foreign = packageClient is not null && !string.IsNullOrEmpty(package)
            && !string.Equals(Normal(trimmedBuild), Normal(packageClient), StringComparison.OrdinalIgnoreCase);
        return new(exe, GameRootOf(exe), build, string.IsNullOrEmpty(package) ? null : package, trimmedBuild.Length == 0 ? null : (revisionOf ?? DangerouslyOffline.Launcher.BuildRevision.Of)(trimmedBuild), foreign);
    }

    private static string Normal(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>"game-library/2026.10.23.334925/Products/elite-dangerous-odyssey-64/EliteDangerous64.exe" gives
    /// "game-library/2026.10.23.334925"; an exe outside a Products folder gives its own folder.</summary>
    public static string GameRootOf(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return "";
        var parts = executable.Trim().Split('/', '\\');
        for (var i = parts.Length - 2; i > 0; i--)
            if (string.Equals(parts[i], "Products", StringComparison.OrdinalIgnoreCase))
                return string.Join(executable.Contains('\\') ? '\\' : '/', parts.Take(i));
        return parts.Length > 1 ? string.Join(executable.Contains('\\') ? '\\' : '/', parts.Take(parts.Length - 1)) : executable;
    }
}

/// <summary>The "revision" of a build folder's launch-build.json, cached by size and write time (the file lists every managed file).</summary>
public static class BuildRevision
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, (long Length, DateTime Written, string? Revision)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string? Of(string buildDirectory)
    {
        try
        {
            var file = new FileInfo(Path.Combine(buildDirectory, "launch-build.json"));
            if (!file.Exists || file.Length > 8 * 1024 * 1024) return null;
            lock (Sync) if (Cache.TryGetValue(file.FullName, out var hit) && hit.Length == file.Length && hit.Written == file.LastWriteTimeUtc) return hit.Revision;
            string? revision = null;
            using (var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName)))
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("revision", out var r)
                    && r.ValueKind == JsonValueKind.String && r.GetString() is { } sha && sha.Length is >= 7 and <= 64 && sha.All(Uri.IsHexDigit))
                    revision = sha.ToLowerInvariant();
            lock (Sync) Cache[file.FullName] = (file.Length, file.LastWriteTimeUtc, revision);
            return revision;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
