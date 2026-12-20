using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher;

/// <summary>What the launcher passes to the bootstrapper for the personal terminal: the verified add-on folder and the profile's settings.</summary>
public sealed record TerminalLaunch(string AddOnDirectory, TerminalSettings Settings);

/// <summary>
/// The terminal add-on folder packaged next to the launcher (<c>reshade-ui/</c>): ReShade64.dll, EDOTerminal.addon64, ReShade.ini and
/// terminal-package.json with their SHA-256. Verified before every launch; ReShade itself is also pinned here (the bootstrapper checks it again).
/// </summary>
public static class TerminalPackage
{
    public const string ManifestFile = "terminal-package.json";
    public const string ReShadeSha256 = "0cee63f9c9f13f3ac909c5b4903f4dbb4b719a7ab3b4f13b0deaf83c814b94f7";
    public static readonly string[] Files = ["ReShade64.dll", "EDOTerminal.addon64", "ReShade.ini"];

    public sealed record Manifest(int Schema, string Revision, IReadOnlyDictionary<string, string> Files);
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    private static readonly object CacheGate = new();
    private static (string Key, string? Result)? cache;

    /// <summary><see cref="Verify"/> with a cache keyed on the files' sizes and write times (the launcher asks on every state view).</summary>
    public static string? VerifyCached(string directory)
    {
        var key = directory + "|" + string.Join("|", Files.Append(ManifestFile).Select(name =>
        { var info = new FileInfo(Path.Combine(directory, name)); return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : "-"; }));
        lock (CacheGate) if (cache is { } hit && hit.Key == key) return hit.Result;
        var result = Verify(directory);
        lock (CacheGate) cache = (key, result);
        return result;
    }

    /// <summary>Null when the folder is complete and every hash matches; otherwise a plain Russian reason.</summary>
    public static string? Verify(string directory)
    {
        try
        {
            var manifestPath = Path.Combine(directory, ManifestFile);
            if (!File.Exists(manifestPath)) return UiText.Tr("нет папки терминала рядом с лаунчером ({0})", "no terminal folder next to the launcher ({0})", directory);
            if (new FileInfo(manifestPath).Length > 16 * 1024) return UiText.Tr("описание терминала слишком большое", "the terminal manifest is too large");
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(manifestPath), ManifestJson);
            if (manifest is not { Schema: 1 } || manifest.Files is null || manifest.Files.Count != Files.Length || !Files.All(manifest.Files.ContainsKey))
                return UiText.Tr("описание терминала не того формата", "the terminal manifest has the wrong format");
            if (!string.Equals(manifest.Files["ReShade64.dll"], ReShadeSha256, StringComparison.OrdinalIgnoreCase)) return UiText.Tr("ReShade не той версии", "wrong ReShade version");
            foreach (var name in Files)
            {
                var path = Path.Combine(directory, name);
                if (!File.Exists(path)) return UiText.Tr("нет файла {0}", "missing file {0}", name);
                using var stream = File.OpenRead(path);
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), manifest.Files[name], StringComparison.OrdinalIgnoreCase))
                    return UiText.Tr("файл {0} изменён", "file {0} was modified", name);
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { return UiText.Tr("папка терминала не прочитана: {0}", "the terminal folder could not be read: {0}", error.Message); }
    }
}
