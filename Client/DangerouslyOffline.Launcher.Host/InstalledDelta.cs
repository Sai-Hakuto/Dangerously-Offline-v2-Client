using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>Read a signed delta as a bounded recipe. Only the caller's fresh staging file
/// is writable. The recipe never supplies a destination or a process to start.</summary>
internal static class InstalledDelta
{
    private const long Limit = UpdateFeed.MaxDeltaResultBytes;
    private const int MaxRecipe = 16 << 20;
    private sealed record Source(string[] Paths, long Size, string Sha, int Last = -1);
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid installed-update delta.");
    }

    public static void Rebuild(string deltaPath, string outputPath, string launcherDirectory, string edoRoot,
        UpdateDelta delta, string targetCommit)
    {
        Require(delta.ResultSize is > 0 and <= Limit && delta.Size is > 0 and <= Limit);
        Require(Commit(delta.FromCommit) && Commit(targetCommit) && targetCommit != delta.FromCommit);
        using var input = File.OpenRead(deltaPath);
        CheckHash(input, delta.Size, delta.Sha256);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var recipe = zip.GetEntry("recipe.json");
        var literal = zip.GetEntry("literal.bin");
        if (zip.Entries.Count != 2 || recipe is null || literal is null || recipe.Length is <= 0 or > MaxRecipe ||
            literal.Length > delta.ResultSize) throw new InvalidDataException("Invalid delta contents.");
        var bytes = new byte[recipe.Length];
        using (var reader = recipe.Open())
        {
            reader.ReadExactly(bytes);
            Require(reader.ReadByte() < 0);
        }
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
        var root = doc.RootElement;
        Fields(root, "format", "fromCommit", "commit", "sources", "ops");
        Require(Text(root, "format") == "edo-delta/1" && Text(root, "fromCommit") == delta.FromCommit &&
                Text(root, "commit") == targetCommit);
        var entries = root.GetProperty("sources");
        var ops = root.GetProperty("ops");
        Require(entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() <= 5000 &&
                ops.ValueKind == JsonValueKind.Array && ops.GetArrayLength() is > 0 and <= 250000);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long sourceSize = 0;
        var sources = new Source[entries.GetArrayLength()];
        int i = 0;
        foreach (var item in entries.EnumerateArray())
        {
            Fields(item, "path", "size", "sha256");
            var path = Text(item, "path");
            long size = Number(item.GetProperty("size"));
            Require(size > 0 && size <= Limit - sourceSize && seen.Add(path));
            sourceSize += size;
            sources[i++] = new Source(Resolve(path, launcherDirectory, edoRoot, delta.FromCommit),
                size, Text(item, "sha256"));
        }

        long end = 0, nextLiteral = 0;
        i = 0;
        foreach (var op in ops.EnumerateArray())
        {
            Require(op.ValueKind == JsonValueKind.Array && op.GetArrayLength() == 3);
            long id = Number(op[0]), offset = Number(op[1]), length = Number(op[2]);
            Require(id >= -1 && id < sources.Length && offset >= 0 && length > 0 && length <= delta.ResultSize - end);
            if (id == -1)
            {
                Require(offset == nextLiteral && length <= literal.Length - offset);
                nextLiteral += length;
            }
            else
            {
                Require(length <= sources[id].Size - offset);
                sources[id] = sources[id] with { Last = i };
            }
            end += length;
            i++;
        }
        Require(end == delta.ResultSize && nextLiteral == literal.Length && sources.All(s => s.Last >= 0));

        using var literals = literal.Open();
        var active = new Dictionary<int, FileStream>();
        bool created = false, verified = false;
        try
        {
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            created = true;
            var buffer = new byte[256 * 1024];
            i = 0;
            foreach (var op in ops.EnumerateArray())
            {
                int id = (int)Number(op[0]);
                Stream src = literals;
                if (id >= 0)
                {
                    if (!active.TryGetValue(id, out var file))
                    {
                        file = OpenVerified(sources[id]);
                        active.Add(id, file);
                    }
                    file.Position = Number(op[1]);
                    src = file;
                }
                long left = Number(op[2]);
                while (left != 0)
                {
                    var take = (int)Math.Min(buffer.Length, left);
                    src.ReadExactly(buffer.AsSpan(0, take));
                    output.Write(buffer, 0, take);
                    left -= take;
                }
                if (id >= 0 && sources[id].Last == i)
                {
                    active[id].Dispose();
                    active.Remove(id);
                }
                i++;
            }
            Require(literals.ReadByte() < 0);
            output.Flush(true);
            CheckHash(output, delta.ResultSize, delta.ResultSha256);
            verified = true;
        }
        finally
        {
            foreach (var file in active.Values) file.Dispose();
            if (created && !verified) File.Delete(outputPath);
        }
    }

    private static string Text(JsonElement obj, string name)
    {
        var v = obj.GetProperty(name);
        if (v.ValueKind != JsonValueKind.String) throw new InvalidDataException("Invalid delta value.");
        return v.GetString()!;
    }

    private static long Number(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var n))
            throw new InvalidDataException("Invalid delta range.");
        return n;
    }

    private static void Fields(JsonElement obj, params string[] expected)
    {
        Require(obj.ValueKind == JsonValueKind.Object);
        var remaining = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (var item in obj.EnumerateObject()) Require(remaining.Remove(item.Name));
        Require(remaining.Count == 0);
    }

    private static void CheckHash(FileStream file, long size, string hash)
    {
        Require(file.Length == size);
        file.Position = 0;
        Require(Convert.ToHexStringLower(SHA256.HashData(file)) == hash);
        file.Position = 0;
    }

    private static bool Commit(string text) => Regex.IsMatch(text, @"\A[0-9a-f]{40}\z");

    private static FileStream OpenVerified(Source item)
    {
        Exception? first = null;
        foreach (var path in item.Paths)
        {
            FileStream? file = null;
            try
            {
                if (!File.Exists(path)) continue;
                for (string? dir = path; dir != null; dir = Path.GetDirectoryName(dir))
                    Require((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0);
                file = File.OpenRead(path);
                CheckHash(file, item.Size, item.Sha);
                return file;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Staging and Web Setup are independent caches. Only an exact match may be read.
                first ??= error;
                file?.Dispose();
            }
            catch
            {
                file?.Dispose();
                throw;
            }
        }
        if (first is not null) throw new InvalidDataException("No verified copy of the delta source.", first);
        throw new FileNotFoundException("Missing delta source.");
    }

    private static string[] Resolve(string path, string launcher, string root, string from)
    {
        Require(path.Length is > 0 and <= 1024 && path.IndexOfAny(['\\', ':']) < 0);
        var parts = path.Split('/');
        Require(parts.Length >= 2 && parts.All(p => p.Length is > 0 and <= 255 && p != "." && !p.EndsWith('.') &&
            p.Trim() == p && p.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            p.ToLowerInvariant() is not ("profiles" or "saves" or "logs" or "accounts" or "user" or "settings" or "tw-war" or "workspace") &&
            !Regex.IsMatch(p, @"(?i)\A(con|prn|aux|nul|com[0-9]|lpt[0-9])(\.|$)")));
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var file = parts[^1].ToLowerInvariant();
        string Below(string parent, int skip)
        {
            var anchor = Path.GetFullPath(parent);
            var result = Path.GetFullPath(Path.Join(anchor, string.Join(Path.DirectorySeparatorChar, parts.Skip(skip))));
            Require(result.StartsWith(Path.TrimEndingDirectorySeparator(anchor) + Path.DirectorySeparatorChar,
                                      StringComparison.OrdinalIgnoreCase));
            return result;
        }

        switch (parts[0])
        {
            case "launcher":
                Require(file is "edo-launcher-host.exe" or "edo-launcher.exe" && parts.Length == 2 ||
                    parts.Length >= 3 && parts[1] is "client" or "mods" or "reshade-ui" or "docs" &&
                    ext is ".exe" or ".dll" or ".addon64" or ".png" or ".pdf");
                return [Below(launcher, 1)];
            case "server" when parts.Length >= 3 && parts[1] == "app":
                Require(ext is ".dll" or ".exe");
                return [Below(Path.Combine(root, "Server"), 1)];
            case "server" when parts.Length >= 4 && parts[1] == "data" && parts[2] == "native-resources":
                Require((ext is ".gz" or ".dds" or ".json") &&
                    !parts.Any(p => p.ToLowerInvariant() is "state.json" or "settings.json" or "server.json" or "accounts.json" or "config.json" or "credentials.json") &&
                    !file.StartsWith("tw-war", StringComparison.Ordinal));
                return [Below(Path.Combine(root, "Server", "data", "workspace"), 2)];
            case "setup" when parts.Length >= 3 && Regex.IsMatch(parts[1], @"\A[0-9a-f]{16}\z"):
                Require(parts is [_, _, "EDO-Setup.exe"] or [_, _, "payload", "layouts", "four-lists.zip"] ||
                    parts.Length >= 4 && parts[2] == "docs" && ext is ".png" or ".pdf");
                var staged = Path.Combine(root, "Setup", "updates", "alpha-" + from[..12], "bundle", "EDO-alpha-" + from[..8]);
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return local.Length == 0 ? [Below(staged, 2)] :
                    [Below(staged, 2), Below(Path.Combine(local, "DangerouslyOffline", "WebSetup", parts[1], "full"), 2)];
            default:
                throw new InvalidDataException("Unsupported delta source.");
        }
    }
}
