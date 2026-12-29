using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

// The signed update channel, phase U1 (docs/release/UPDATE-CHANNEL-SPEC.md). Pure rules only: the configuration baked into the launcher
// package, the feed's signature and content checks, url resolution and the version order. No network, no files except Read().

/// <summary>A feed or its configuration was refused. <see cref="Code"/> is stable for tests and logs; the message is for the player.</summary>
public sealed class UpdateRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// The update configuration Build-Release.ps1 writes into <c>launcher-package.json</c> (block <c>update</c>, format
/// <see cref="Format"/>): the channel (= release flavor), this package's commit and release time, the feed base urls and the pinned
/// ECDSA P-256 public keys (SubjectPublicKeyInfo). A package without the block (development) has no configuration: updates are off.
/// </summary>
public sealed record UpdateConfig(string Channel, string Commit, DateTimeOffset ReleaseUtc, IReadOnlyList<Uri> Feeds, IReadOnlyList<byte[]> PublicKeys)
{
    public const string Format = "edo-update-config/1";
    // Old release verification tools may explicitly request protocol 1. Installed packages
    // always require protocol 2. A manifest, cached feed or website cannot lower this.
    public int MinFeedVersion { get; init; } = 2;
    /// <summary>The OID of the NIST P-256 curve: the only curve accepted for update signatures.</summary>
    public const string P256Oid = "1.2.840.10045.3.1.7";
    private static readonly Regex ChannelRule = new("^[a-z][a-z0-9-]{0,15}$", RegexOptions.CultureInvariant);
    internal static readonly Regex CommitRule = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

    /// <summary>Checking needs at least one feed and one key. An empty feed list or an empty key list (feeds baked in before the owner created
    /// the signing key) is the "not configured yet" state: no update request is ever made.</summary>
    public bool Enabled => Feeds.Count > 0 && PublicKeys.Count > 0;

    /// <summary>The channel folder of a feed base: <c>&lt;base&gt;&lt;channel&gt;/</c>.</summary>
    public Uri FolderOf(Uri feedBase) => new(feedBase, Channel + "/");

    /// <summary>The folder of the opt-in test channel beside it: <c>&lt;base&gt;&lt;channel&gt;-test/</c> (docs/release/TEST-CHANNEL-SPEC.md).</summary>
    public Uri TestFolderOf(Uri feedBase) => new(feedBase, Channel + "-test/");

    /// <summary>The <c>update</c> block of <c>&lt;package&gt;\launcher-package.json</c>; null when there is none (updates off).
    /// An invalid block is also null, with the reason in <paramref name="problem"/>: a broken block never turns updates on.</summary>
    public static UpdateConfig? Read(string packageDirectory, out string? problem)
    {
        problem = null;
        var file = Path.Combine(packageDirectory, LauncherPackageInfo.FileName);
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > 64 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("update", out var block)) return null;
            return Parse(block);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or UpdateRejectedException)
        {
            problem = error.Message;
            return null;
        }
    }

    /// <summary>Parses and validates the block; throws <see cref="UpdateRejectedException"/> on any violation.</summary>
    public static UpdateConfig Parse(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) throw Bad("config", "The update block is not an object.");
        if (Str(block, "format") != Format) throw Bad("config", "Unknown update config format.");
        var channel = Str(block, "channel") ?? "";
        if (!ChannelRule.IsMatch(channel)) throw Bad("config", "Invalid update channel.");
        var commit = (Str(block, "commit") ?? "").ToLowerInvariant();
        if (!CommitRule.IsMatch(commit)) throw Bad("config", "Invalid commit in the update config.");
        var release = Time(Str(block, "releaseUtc")) ?? throw Bad("config", "Invalid releaseUtc in the update config.");
        var feeds = new List<Uri>();
        foreach (var text in Strings(block, "feeds"))
            feeds.Add(FeedBase(text) ?? throw Bad("config", "Feed urls must be https, end with / and carry no user info, query or fragment."));
        var keys = new List<byte[]>();
        foreach (var text in Strings(block, "publicKeys")) keys.Add(PublicKey(text));
        if (feeds.Count > 8 || keys.Count > 4) throw Bad("config", "Too many feeds or keys.");
        return new(channel, commit, release, feeds, keys);
    }

    /// <summary>A feed base url: absolute https, path ending with '/', no user info, query or fragment. Null otherwise.</summary>
    public static Uri? FeedBase(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || !uri.AbsolutePath.EndsWith('/') || text!.Contains('\\')) return null;
        return uri;
    }

    /// <summary>A base64 SubjectPublicKeyInfo of an ECDSA key on P-256 (the curve OID is checked, not only that a key imported).</summary>
    public static byte[] PublicKey(string? base64)
    {
        byte[] spki;
        try { spki = Convert.FromBase64String((base64 ?? "").Trim()); }
        catch (FormatException) { throw Bad("key", "The update public key is not base64."); }
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length) throw Bad("key", "Trailing bytes after the update public key.");
            var curve = key.ExportParameters(false).Curve;
            if (curve.Oid?.Value != P256Oid && curve.Oid?.FriendlyName is not ("nistP256" or "ECDSA_P256")) throw Bad("key", "The update public key is not on P-256.");
            return spki;
        }
        catch (CryptographicException) { throw Bad("key", "The update public key is not an ECDSA SubjectPublicKeyInfo."); }
    }

    internal static string? Str(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) yield break;
        if (v.ValueKind != JsonValueKind.Array) throw Bad("config", name + " must be a list.");
        foreach (var item in v.EnumerateArray())
            yield return item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Bad("config", name + " must hold strings.");
    }

    private static readonly Regex UtcRule = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?Z$", RegexOptions.CultureInvariant);
    /// <summary>An ISO 8601 UTC time ending with Z; null when absent or malformed.</summary>
    public static DateTimeOffset? Time(string? text)
        => text is not null && UtcRule.IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    internal static UpdateRejectedException Bad(string code, string message) => new(code, message);
}

public sealed record UpdateNotes(string? Ru, string? En);

/// <summary>Who a signed feed is for (its <c>audience</c> member; docs/release/TEST-CHANNEL-SPEC.md). A feed is accepted only from the address of its
/// own audience. <see cref="Public"/>: no member. <see cref="Test"/> ("test"): a build for players who ticked the test channel.
/// <see cref="Return"/> ("test-return"): the public build again, with a delta from a test build.</summary>
public enum UpdateAudience { Public, Test, Return }

public sealed record UpdatePackage(string File, long Size, string Sha256, IReadOnlyList<string> Urls, Uri? GitHubDataUrl = null);

/// <summary>The transfer and the locally rebuilt installer have independent signed sizes and hashes.</summary>
public sealed record UpdateDelta(string FromCommit, string File, long Size, string Sha256, long ResultSize, string ResultSha256);

/// <summary>
/// One verified feed (<c>update.json</c>, format <see cref="Format"/>). Only <see cref="Verify"/> makes one: the signature over the exact
/// bytes is checked against the pinned keys BEFORE the JSON is read, then every field is checked (fail closed).
/// </summary>
public sealed record UpdateFeed(string Channel, string Label, string Commit, DateTimeOffset ReleaseUtc, DateTimeOffset PublishedUtc,
    DateTimeOffset? MinLauncherReleaseUtc, UpdateNotes Notes, UpdatePackage? Package)
{
    public const string Format = "edo-update-feed/2", LegacyFormat = "edo-update-feed/1";
    public const string FeedFile = "update.json", SignatureFile = "update.json.sig";
    public const int MaximumFeedBytes = 64 * 1024, MaxSignatureBytes = 1024, MaxNotes = 2000, MaxUrls = 8;
    public const long MaxPackageBytes = 32L * 1024 * 1024 * 1024;
    public const long MaxDeltaResultBytes = 8L << 30;
    public const int MaxDeltas = 64;
    public bool Legacy { get; private init; }
    public UpdateAudience Audience { get; private init; }
    public IReadOnlyList<UpdateDelta> Deltas { get; private init; } = [];
    public UpdateDelta? Delta { get; private init; }
    private static readonly Regex LabelRule = new(@"^[A-Za-z0-9._()+-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex FileRule = new(@"^EDO-[A-Za-z0-9._-]{1,80}\.zip$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Rule = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex RelativeRule = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]*(/[A-Za-z0-9_-][A-Za-z0-9._-]*)*$", RegexOptions.CultureInvariant);

    /// <summary>The signature check and every content rule of spec 3.4. Throws <see cref="UpdateRejectedException"/>. <paramref name="audience"/>
    /// is what the address it came from serves; null accepts every audience (a feed read back from this PC: check <see cref="Audience"/>).</summary>
    public static UpdateFeed Verify(byte[] feed, byte[] signatureFile, UpdateConfig config, UpdateAudience? audience = UpdateAudience.Public)
    {
        ArgumentNullException.ThrowIfNull(feed); ArgumentNullException.ThrowIfNull(signatureFile); ArgumentNullException.ThrowIfNull(config);
        if (feed.Length == 0 || feed.Length > MaximumFeedBytes) throw Bad("size", UiText.Tr("Файл обновления слишком большой или пустой.", "The update file is too large or empty."));
        if (signatureFile.Length == 0 || signatureFile.Length > MaxSignatureBytes) throw Bad("signature", UiText.Tr("Подпись обновления отсутствует или повреждена.", "The update signature is missing or damaged."));
        if (!SignatureValid(feed, signatureFile, config.PublicKeys)) throw Bad("signature", UiText.Tr("Подпись обновления не подходит: файл изменён или подписан чужим ключом.", "The update signature does not match: the file was changed or signed with another key."));
        JsonDocument document;
        try { document = JsonDocument.Parse(feed, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { throw Bad("format", UiText.Tr("Файл обновления не читается.", "The update file cannot be read.")); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count(p => p.NameEquals("format")) != 1 ||
                UpdateConfig.Str(root, "format") is not (Format or LegacyFormat))
                throw Bad("format", UiText.Tr("Неизвестный формат файла обновления.", "Unknown update file format."));
            var legacy = UpdateConfig.Str(root, "format") == LegacyFormat;
            if (legacy && config.MinFeedVersion != 1)
                throw Bad("format", UiText.Tr("Лента устарела. Используйте актуальные Web Setup и Data.", "This update feed is obsolete. Use the current Web Setup and Data ZIP."));
            var channel = UpdateConfig.Str(root, "channel");
            if (channel != config.Channel) throw Bad("channel", UiText.Tr("Обновление для другого канала ({0}), этот лаунчер — {1}.", "The update is for another channel ({0}); this launcher is {1}.", channel ?? "?", config.Channel));
            var target = !root.TryGetProperty("audience", out var a) ? UpdateAudience.Public
                : a.ValueKind == JsonValueKind.String && a.ValueEquals("test") ? UpdateAudience.Test
                : a.ValueKind == JsonValueKind.String && a.ValueEquals("test-return") ? UpdateAudience.Return
                : throw Bad("audience", "Unknown update audience.");
            if (legacy && target != UpdateAudience.Public || audience is { } wanted && wanted != target)
                throw Bad("audience", UiText.Tr("Обновление предназначено не для этого адреса.", "The update is not meant for this address."));
            var label = UpdateConfig.Str(root, "label") ?? "";
            if (!LabelRule.IsMatch(label)) throw Bad("format", "Invalid label.");
            var commit = UpdateConfig.Str(root, "commit") ?? "";
            if (!UpdateConfig.CommitRule.IsMatch(commit)) throw Bad("format", "Invalid commit.");
            var release = UpdateConfig.Time(UpdateConfig.Str(root, "releaseUtc")) ?? throw Bad("format", "Invalid releaseUtc.");
            var published = UpdateConfig.Time(UpdateConfig.Str(root, "publishedUtc")) ?? throw Bad("format", "Invalid publishedUtc.");
            DateTimeOffset? minimum = null;
            if (root.TryGetProperty("minLauncherReleaseUtc", out var min) && min.ValueKind != JsonValueKind.Null)
                minimum = (min.ValueKind == JsonValueKind.String ? UpdateConfig.Time(min.GetString()) : null) ?? throw Bad("format", "Invalid minLauncherReleaseUtc.");
            var notes = new UpdateNotes(null, null);
            if (root.TryGetProperty("notes", out var n) && n.ValueKind != JsonValueKind.Null)
            {
                if (n.ValueKind != JsonValueKind.Object) throw Bad("format", "Invalid notes.");
                notes = new(Note(n, "ru"), Note(n, "en"));
            }
            if (!legacy)
            {
                if (channel != "alpha" || commit.Length != 40 || label != "alpha-" + commit[..8] ||
                    root.TryGetProperty("package", out _) || !root.TryGetProperty("deltas", out var array)
                    || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxDeltas ||
                    root.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
                    throw Bad("format", "Invalid delta feed.");
                var deltas = new List<UpdateDelta>();
                var bases = new HashSet<string>(StringComparer.Ordinal);
                var files = new HashSet<string>(StringComparer.Ordinal);
                foreach (var descriptor in array.EnumerateArray())
                {
                    var delta = ReadDelta(descriptor, commit);
                    if (!bases.Add(delta.FromCommit) || !files.Add(delta.File))
                        throw Bad("format", "Ambiguous delta source or file.");
                    deltas.Add(delta);
                }
                var selected = deltas.SingleOrDefault(d => d.FromCommit == config.Commit);
                UpdatePackage? transfer = selected is null ? null : new(selected.File, selected.Size, selected.Sha256,
                    ["packages/" + selected.File],
                    // Test builds live on our site only: GitHub never holds them.
                    target == UpdateAudience.Public ? new Uri($"https://{GitHubHost}/{GitHubDataRepository}/releases/download/{label}/{selected.File}") : null);
                return new(channel, label, commit, release, published, minimum, notes, transfer)
                { Delta = selected, Deltas = deltas.AsReadOnly(), Audience = target };
            }
            if (!root.TryGetProperty("package", out var p) || p.ValueKind != JsonValueKind.Object) throw Bad("format", "Missing package.");
            var file = UpdateConfig.Str(p, "file") ?? "";
            if (!FileRule.IsMatch(file)) throw Bad("format", "Invalid package file name.");
            if (!p.TryGetProperty("size", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var size) || size <= 0 || size > MaxPackageBytes)
                throw Bad("format", "Invalid package size.");
            var sha = UpdateConfig.Str(p, "sha256") ?? "";
            if (!Sha256Rule.IsMatch(sha)) throw Bad("format", "Invalid package sha256.");
            if (!p.TryGetProperty("urls", out var u) || u.ValueKind != JsonValueKind.Array || u.GetArrayLength() is 0 or > MaxUrls) throw Bad("format", "Invalid package urls.");
            var urls = new List<string>();
            foreach (var item in u.EnumerateArray())
            {
                var text = item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Bad("format", "Invalid package url.");
                CheckUrl(text, config, label, file);
                urls.Add(text);
            }
            // Older launchers validate every entry in urls and ignore this optional, signed field.
            Uri? dataUrl = null;
            if (p.TryGetProperty("githubDataUrl", out var data))
            {
                var expected = $"https://{GitHubHost}/{GitHubDataRepository}/releases/download/{label}/{file}";
                if (channel != "alpha" || label != "alpha-" + commit[..8] || data.ValueKind != JsonValueKind.String || data.GetString() != expected)
                    throw Bad("url", UiText.Tr("Неверный адрес пакета GitHub Data.", "Invalid GitHub Data package URL."));
                dataUrl = new Uri(expected);
            }
            return new(channel, label, commit, release, published, minimum, notes, new(file, size, sha, urls, dataUrl)) { Legacy = true };
        }
    }

    private static UpdateDelta ReadDelta(JsonElement d, string commit)
    {
        if (d.ValueKind != JsonValueKind.Object || d.EnumerateObject().Count() != 7 || UpdateConfig.Str(d, "format") != "edo-delta/1")
            throw Bad("format", "Invalid update delta.");
        var from = UpdateConfig.Str(d, "fromCommit") ?? "";
        var file = UpdateConfig.Str(d, "file") ?? "";
        var sha = UpdateConfig.Str(d, "sha256") ?? "";
        var resultSha = UpdateConfig.Str(d, "resultSha256") ?? "";
        if (from.Length != 40 || !UpdateConfig.CommitRule.IsMatch(from) || from == commit
            || file != $"EDO-delta-{from[..8]}-{commit[..8]}.zip"
            || sha.Length != 64 || !Sha256Rule.IsMatch(sha) || resultSha.Length != 64 || !Sha256Rule.IsMatch(resultSha)
            || !d.TryGetProperty("size", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var size)
            || size <= 0 || size >= 1L << 31
            || !d.TryGetProperty("resultSize", out var r) || r.ValueKind != JsonValueKind.Number || !r.TryGetInt64(out var resultSize)
            || resultSize <= 0 || resultSize > MaxDeltaResultBytes)
            throw Bad("format", "Invalid update delta descriptor.");
        return new(from, file, size, sha, resultSize, resultSha);
    }


    /// <summary>The feed is a later build than the running package (strictly newer release time, another commit): no downgrade, no loop.</summary>
    public bool IsNewerThan(UpdateConfig config) => ReleaseUtc > config.ReleaseUtc && !string.Equals(Commit, config.Commit, StringComparison.OrdinalIgnoreCase);

    /// <summary>The running package is later than this feed's build: seen from the public feed, a test build runs.</summary>
    public bool IsOlderThan(UpdateConfig config) => ReleaseUtc < config.ReleaseUtc && !string.Equals(Commit, config.Commit, StringComparison.OrdinalIgnoreCase);

    /// <summary>The only way to an older build: this return feed leads from exactly the running package to exactly the build that the verified
    /// <paramref name="current"/> public feed serves now. An old signed pair can never take a player to any other version.</summary>
    public bool IsReturnTo(UpdateFeed current, UpdateConfig config)
        => Audience == UpdateAudience.Return && current.Audience == UpdateAudience.Public && !Legacy && Commit == current.Commit && ReleaseUtc == current.ReleaseUtc
            && IsOlderThan(config) && Delta?.FromCommit == config.Commit;

    /// <summary>False when the feed says this launcher is too old to install it itself (the player installs it by hand).</summary>
    public bool LauncherSupported(UpdateConfig config) => MinLauncherReleaseUtc is not { } minimum || config.ReleaseUtc >= minimum;

    /// <summary>The download candidates in order: optional GitHub Data first, then each package url, a relative one under the channel folder of the feed base that served
    /// the feed first, then of every other configured base. Absolute urls were checked by <see cref="Verify"/>.</summary>
    public IReadOnlyList<Uri> PackageUrls(UpdateConfig config, Uri? servedBy)
    {
        if (Package is null || (Legacy ? config.MinFeedVersion != 1 : Delta?.FromCommit != config.Commit)) return [];
        var bases = config.Feeds.OrderBy(f => servedBy is not null && f == servedBy ? 0 : 1).ToList();
        var list = new List<Uri>();
        if (Package.GitHubDataUrl is { } dataUrl) list.Add(dataUrl);
        foreach (var text in Package.Urls)
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out var absolute)) { if (!list.Contains(absolute)) list.Add(absolute); continue; }
            foreach (var b in bases) { var uri = new Uri(Audience == UpdateAudience.Public ? config.FolderOf(b) : config.TestFolderOf(b), text); if (!list.Contains(uri)) list.Add(uri); }
        }
        return list;
    }

    /// <summary>True when one of the keys verifies the base64 IEEE P1363 signature (r||s, 64 bytes) over the exact feed bytes.</summary>
    public static bool SignatureValid(byte[] feed, byte[] signatureFile, IReadOnlyList<byte[]> keys)
    {
        byte[] signature;
        try { signature = Convert.FromBase64String(Encoding.ASCII.GetString(signatureFile).Trim()); }
        catch (FormatException) { return false; }
        if (signature.Length != 64) return false;
        foreach (var spki in keys)
        {
            using var key = ECDsa.Create();
            try { key.ImportSubjectPublicKeyInfo(spki, out _); }
            catch (CryptographicException) { continue; }
            if (key.VerifyData(feed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return true;
        }
        return false;
    }

    // Client serves metadata and legacy packages. Data serves updates. CDN paths are bound to each repository.
    public const string GitHubHost = "github.com", GitHubRepository = "Sai-Hakuto/Dangerously-Offline-v2-Client";
    public const string GitHubCdnHost = "release-assets.githubusercontent.com", GitHubCdnPrefix = "/github-production-release-asset/1504710509/";
    private const string GitHubDataRepository = "Sai-Hakuto/Dangerously-Offline-v2-Data", GitHubDataCdnPrefix = "/github-production-release-asset/1504710549/";
    public static readonly Uri GitHubLatestFeed = new($"https://{GitHubHost}/{GitHubRepository}/releases/latest/download/{FeedFile}");

    /// <summary>The GitHub release url of an asset: <c>https://github.com/&lt;repo&gt;/releases/download/&lt;label&gt;/&lt;file&gt;</c>.</summary>
    public static Uri GitHubReleaseUrl(string label, string file) => new($"https://{GitHubHost}/{GitHubRepository}/releases/download/{label}/{file}");

    /// <summary>Accept only the canonical tagged update.json URL. Both assets are requested by this tag, never by "latest" again.</summary>
    public static string? GitHubFeedLabel(Uri? location)
    {
        if (location is not { IsAbsoluteUri: true } || location.Segments is not [.., var tag, FeedFile]) return null;
        var label = tag.TrimEnd('/');
        return Regex.IsMatch(label, @"\Aalpha-[0-9a-f]{8}\z", RegexOptions.CultureInvariant)
            && location.OriginalString == GitHubReleaseUrl(label, FeedFile).AbsoluteUri ? label : null;
    }

    /// <summary>True only for the exact GitHub release url of this feed's package (repository, tag and file name compared ordinally).</summary>
    public bool IsGitHubPackageUrl(Uri uri) => GitHubPackageCdnPrefix(uri) is not null;

    private string? GitHubPackageCdnPrefix(Uri uri)
        => Package?.GitHubDataUrl?.OriginalString == uri.OriginalString ? GitHubDataCdnPrefix
            : Legacy && Package is not null && IsGitHubPackageUrl(uri, Label, Package.File) ? GitHubCdnPrefix : null;

    public bool IsGitHubPackageRedirect(Uri source, Uri location)
        => GitHubPackageCdnPrefix(source) is { } prefix && IsGitHubCdnRedirect(location, prefix);

    private static bool IsGitHubPackageUrl(Uri uri, string label, string file)
        => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort
           && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
           && string.Equals(uri.AbsolutePath, GitHubReleaseUrl(label, file).AbsolutePath, StringComparison.Ordinal);

    /// <summary>The one redirect a tagged GitHub asset url may take: https to the release CDN of the approved repository (a signed query is
    /// allowed; it is never logged or stored).</summary>
    public static bool IsGitHubCdnRedirect(Uri location) => IsGitHubCdnRedirect(location, GitHubCdnPrefix);

    private static bool IsGitHubCdnRedirect(Uri location, string prefix)
        => location.IsAbsoluteUri && location.Scheme == Uri.UriSchemeHttps && string.Equals(location.Host, GitHubCdnHost, StringComparison.OrdinalIgnoreCase)
           && location.IsDefaultPort && location.UserInfo.Length == 0 && location.Fragment.Length == 0
           && location.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) && location.AbsolutePath.Length > prefix.Length
           && !location.AbsolutePath.Contains("/../", StringComparison.Ordinal);

    private static void CheckUrl(string text, UpdateConfig config, string label, string file)
    {
        if (text.Length is 0 or > 512) throw Bad("url", "Invalid package url.");
        if (text.Contains(':'))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) throw Bad("url", "Invalid package url.");
            if (uri.Scheme != Uri.UriSchemeHttps) throw Bad("url", UiText.Tr("Адрес пакета обновления не https: {0}", "The update package address is not https: {0}", uri.Scheme));
            if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || text.Contains('\\'))
                throw Bad("url", "The package url carries user info, a query or a fragment.");
            if (string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsGitHubPackageUrl(uri, label, file))
                    throw Bad("url", UiText.Tr("Адрес GitHub не совпадает с репозиторием, тегом или файлом обновления.", "The GitHub address does not match the update's repository, tag or file."));
                return;
            }
            if (!config.Feeds.Any(f => string.Equals(f.Host, uri.Host, StringComparison.OrdinalIgnoreCase) && f.Port == uri.Port))
                throw Bad("url", UiText.Tr("Адрес пакета обновления ведёт на чужой сервер ({0}).", "The update package address points to another server ({0}).", uri.Host));
            return;
        }
        var segments = text.Split('/');
        if (!RelativeRule.IsMatch(text) || segments.Any(s => s is "." or "..")) throw Bad("url", "Invalid relative package url.");
    }

    private static string? Note(JsonElement notes, string language)
    {
        if (!notes.TryGetProperty(language, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw Bad("format", "Invalid notes.");
        var text = new string(v.GetString()!.Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();
        if (text.Length > MaxNotes) throw Bad("format", "The notes are too long.");
        return text.Length == 0 ? null : text;
    }

    private static UpdateRejectedException Bad(string code, string message) => UpdateConfig.Bad(code, message);
}
