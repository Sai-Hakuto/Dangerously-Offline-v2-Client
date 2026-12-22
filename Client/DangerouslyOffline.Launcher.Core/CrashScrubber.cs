using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Launcher;

/// <summary>The personal values the launcher knows (docs/release/CRASH-REPORT-SPEC.md section 4). Every list may be empty: the generic
/// patterns of <see cref="CrashScrubber"/> still apply.</summary>
public sealed record CrashScrubValues
{
    /// <summary>Exact values (passwords, keys): replaced wherever they occur, case-sensitive.</summary>
    public IReadOnlyCollection<string> Secrets { get; init; } = [];
    public IReadOnlyCollection<string> Commanders { get; init; } = [];
    public IReadOnlyCollection<string> Ships { get; init; } = [];
    public IReadOnlyCollection<string> Emails { get; init; } = [];
    public IReadOnlyCollection<string> AccountIds { get; init; } = [];
    /// <summary>Server host names or IP addresses (loopback ones are kept: they identify nobody).</summary>
    public IReadOnlyCollection<string> Hosts { get; init; } = [];
    public IReadOnlyCollection<string> CertificatePins { get; init; } = [];
    /// <summary>Official per-system keys (decimal), e.g. from a profile's EDO_SYSTEM_KEYS file.</summary>
    public IReadOnlyCollection<string> SystemKeys { get; init; } = [];
    /// <summary>User profile folders (%USERPROFILE%); replaced as a whole before the bare user name.</summary>
    public IReadOnlyCollection<string> UserProfiles { get; init; } = [];
    public string? UserName { get; init; }
    public string? MachineName { get; init; }

    /// <summary>The values of this Windows session: user name, profile folder, computer name.</summary>
    public static CrashScrubValues ForThisComputer() => new()
    {
        UserName = Environment.UserName, MachineName = Environment.MachineName,
        UserProfiles = [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)]
    };

    /// <summary>The keys of an <c>edo-system-keys/1</c> file ({"keys": {"&lt;address&gt;": "&lt;key&gt;" | {"key": "&lt;key&gt;"}}}); empty when the file is
    /// missing, larger than 16 MB or unreadable.</summary>
    public static IReadOnlyCollection<string> ReadSystemKeys(string? path)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return keys;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > 16 * 1024 * 1024) return keys;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName), new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("keys", out var table) || table.ValueKind != JsonValueKind.Object)
                return keys;
            foreach (var entry in table.EnumerateObject())
            {
                var value = entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("key", out var inner) ? inner : entry.Value;
                var text = value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null };
                if (text is { Length: >= 6 and <= 20 } && text.All(char.IsAsciiDigit)) keys.Add(text);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { }
        return keys;
    }
}

/// <summary>
/// Removes personal data from the text files of a crash report (docs/release/CRASH-REPORT-SPEC.md section 4): known values first, then
/// generic patterns. Names are matched case-insensitively on word boundaries so ordinary words survive ("maintainer" never touches "sail").
/// JSON documents are parsed before scrubbing, including member names and non-string secret values.
/// </summary>
public sealed class CrashScrubber
{
    public const string Commander = "<COMMANDER>", Ship = "<SHIP>", Email = "<EMAIL>", Account = "<ACCOUNT>", Host = "<HOST>", Ip = "<IP>",
        Pin = "<PIN>", Hex = "<HEX>", Secret = "<SECRET>", SystemKey = "<SYSTEMKEY>", UserProfile = "<USERPROFILE>", User = "<USER>",
        Computer = "<PC>", Encoded = "<ENCODED>", SystemKeysFile = "<SYSTEMKEYS-FILE>", SystemKeysLine = "<SYSTEM KEYS REMOVED>";

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private const RegexOptions Ignore = Options | RegexOptions.IgnoreCase;
    private const string WordBefore = @"(?<![\p{L}\p{N}_])", WordAfter = @"(?![\p{L}\p{N}_])";

    // JSON printed inside an ordinary log line keeps its escapes. An escaped backslash before the "u" ("\\ubeef") is a path, not an escape.
    private static readonly Regex EscapedCharacter = new(@"(?<!\\)((?:\\\\)*)\\u([0-9A-Fa-f]{4})", Options);
    // One such character inside a value: a rule whose value cannot hold a backslash must still run past it, or the rest stays readable.
    private const string Escape = @"\\u[0-9A-Fa-f]{4}";
    private static readonly Regex UsersPath = new(@"(?<![\p{L}\p{N}_])([A-Za-z]:(?:\\\\|\\|/)(?:Users|Documents and Settings)(?:\\\\|\\|/))(?!<)((?:[^\\/:*?""<>|\r\n]|" + Escape + ")+)", Ignore);
    private static readonly Regex EmailPattern = new(@"(?<![\w.%+-])(?:[A-Za-z0-9._%+-]|" + Escape + @")+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}(?![\w-])", Ignore);
    private static readonly Regex UrlCredentials = new(@"\b((?:https?|wss?|tcp|udp)://)(?:[^/\s""'<>\\?#]|" + Escape + ")*@", Ignore);
    private static readonly Regex UrlHost = new(@"\b((?:https?|wss?|tcp|udp)://)(?!<)(\[[0-9A-Fa-f:.]+\]|(?:[^/\s:""'<>\\@]|" + Escape + ")+)", Ignore);
    private static readonly Regex Ipv4 = new(@"(?<![\w.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?!\w|\.\d)", Options);
    private static readonly Regex HexRun = new(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{32,}(?![0-9A-Fa-f])", Options);
    private static readonly Regex BearerValue = new(@"\b(Bearer|Basic)\s+(?!<)(?:[A-Za-z0-9._~+/=-]|" + Escape + "){4,}", Ignore);
    // A quoted value runs to its closing quote ("two words"); a bare one to the next space or separator.
    private static readonly Regex SecretValue = new(WordBefore + @"(?<name>password|passwd|pwd|pass|token|access[_-]?token|refresh[_-]?token|id[_-]?token|secret|client[_-]?secret|passphrase|(?:private|signing|session|client)[_-]?key|authorization|api[_-]?key|cookie|set-cookie|nonce|ticket|credentials?)(?<sep>[""']?\s*[:=]\s*)(?:(?<q>[""'])(?!<|Bearer\b|Basic\b)(?:\\[^\r\n]|(?!\k<q>)[^\\\r\n])+(?:\k<q>|$)|(?!<|Bearer\b|Basic\b)[^""'\s,;&}\]]+)", Ignore);
    private static readonly Regex SystemKeyValue = new(@"(system[_-]?keys?[""']?\s*[:=]\s*[""']?)(\d{3,20})", Ignore);
    private static readonly Regex SystemKeysPath = new(@"(EDO_SYSTEM_KEYS[""']?\s*[:=]\s*[""']?)(?!<)([^""'\r\n;]+)", Ignore);
    private static readonly Regex EncodedRun = new(@"(?<![A-Za-z0-9+/=_-])(?:[A-Za-z0-9+/_-]|\\u00(?:2[BbDdFf]|5[Ff])){64,}(?:=|\\u003[Dd]){0,2}(?![A-Za-z0-9+/=_-])", Options);
    private static readonly Regex CommanderValue = new(WordBefore + @"(commander|commandername|commander_name|cmdr|pilotname|pilot_name)([""']?\s*[:=]\s*[""']?)(?!<|\s*[""']?<COMMANDER>(?:[""'\r\n,;}\]]|$))([^""'\r\n,;}\]]+)", Ignore);
    // "CMDR First Last": the first word, plus up to two more that start with a capital (so "CMDR Kestrel left" keeps "left").
    private static readonly Regex CmdrName = new(WordBefore + @"(CMDR)\s+(?!<)((?:[\p{L}\p{N}_'-]|" + Escape + @")+(?:[ \t]+(?:(?-i:\p{Lu})|" + Escape + @")(?:[\p{L}\p{N}_'-]|" + Escape + "){0,64}){0,2})", Ignore);
    private static readonly Regex LongNumber = new(@"(?<!\d)\d{6,20}(?!\d)", Options);

    private static readonly string[] SecretNames = ["password", "passwd", "pwd", "token", "secret", "authorization", "apikey", "cookie", "nonce", "ticket", "credential", "privatekey", "signingkey", "passphrase", "sessionkey", "clientkey"];
    private static readonly string[] CommanderNames = ["commander", "commandername", "cmdr", "pilotname"];
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string[] secrets;
    private readonly HashSet<string> systemKeys;
    private readonly Regex? profiles, emails, hosts, pins, accounts, shortAccounts, commanders, ships, user, computer;

    public CrashScrubber(CrashScrubValues values)
    {
        secrets = values.Secrets.Where(s => s is { Length: >= 4 }).SelectMany(s => new[] { s, JavaScriptEncoder.Default.Encode(s) }).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length).ToArray();
        systemKeys = new HashSet<string>(values.SystemKeys.Where(k => k is { Length: >= 6 }), StringComparer.Ordinal);
        profiles = Literal(values.UserProfiles.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.TrimEndingDirectorySeparator(p.Trim()))
            .SelectMany(p => new[] { p, p.Replace('\\', '/'), p.Replace("\\", "\\\\") }), 3, "", @"(?![\p{L}\p{N}_])");
        emails = Literal(values.Emails, 3, "", "");
        hosts = Literal(values.Hosts.Select(HostOf).Where(h => h.Length > 0 && !IsLoopback(h)), 3, @"(?<![\p{L}\p{N}.-])", @"(?![\p{L}\p{N}-]|\.[\p{L}\p{N}])");
        pins = Literal(values.CertificatePins, 16, "", "");
        accounts = Literal(values.AccountIds, 8, "", "");
        // An offline account id may be short ("kx7"): those only as whole words, so they do not eat parts of other words.
        shortAccounts = Literal(values.AccountIds.Where(id => id is { Length: < 8 }), 3, WordBefore, WordAfter);
        commanders = Literal(values.Commanders, 2, WordBefore, WordAfter);
        ships = Literal(values.Ships, 3, WordBefore, WordAfter);
        user = Literal(values.UserName is { } name ? [name] : [], 3, WordBefore, WordAfter);
        computer = Literal(values.MachineName is { } machine ? [machine] : [], 3, WordBefore, WordAfter);
    }

    /// <summary>One character of a known name as a pattern: itself, or for those a JSON encoder escapes also the \uXXXX form of either case
    /// ("Pat O\u0027Brien").</summary>
    private static string AsWritten(char character)
    {
        var plain = Regex.Escape(character.ToString());
        if (char.IsAsciiLetterOrDigit(character) || character is '\\' or '/' or ':' or '.' or '-' or '_') return plain;
        return $@"(?:{plain}|\\u{(int)char.ToUpperInvariant(character):X4}|\\u{(int)char.ToLowerInvariant(character):X4})";
    }

    private static Regex? Literal(IEnumerable<string> values, int shortest, string before, string after)
    {
        var list = values.Where(v => v is not null).Select(v => v.Trim()).Where(v => v.Length >= shortest)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(v => v.Length).Select(v => string.Concat(v.Select(AsWritten))).ToArray();
        return list.Length == 0 ? null : new Regex(before + "(?:" + string.Join("|", list) + ")" + after, Ignore, TimeSpan.FromSeconds(2));
    }

    /// <summary>The host of an address ("https://host:port/" or a bare host).</summary>
    public static string HostOf(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return "";
        var text = address.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)) return uri.Host.Trim('[', ']');
        var colon = text.LastIndexOf(':');
        return colon > 0 && text.IndexOf(':') == colon ? text[..colon] : text;
    }

    private static bool IsLoopback(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.", StringComparison.Ordinal) || host is "::1" or "0.0.0.0";

    /// <summary>The placeholder a whole line becomes when scrubbing it took too long: the line is dropped, never passed through.</summary>
    public const string LineRemoved = "<LINE REMOVED>";

    /// <summary>Structured report files must be processed as a whole. A fragment could lack the member name that marks a secret.</summary>
    internal string? ScrubDocument(string text)
    {
        try
        {
            if (JsonNode.Parse(text.TrimStart('\uFEFF'), documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) is not {} node) return null;
            return node is JsonObject or JsonArray ? ScrubNode(node, null)!.ToJsonString(Relaxed) : null;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or RegexMatchTimeoutException) { return null; }
    }

    /// <summary>One line of a text or JSON-lines file.</summary>
    public string ScrubLine(string line)
    {
        try
        {
            var trimmed = line.TrimStart();
            // An incomplete, duplicate-member or invalid structured row is unsafe to flatten.
            // Ordinary bracketed log lines still use the text rules.
            if (trimmed.StartsWith('{') && trimmed.AsSpan(1).TrimStart().StartsWith("\"") ||
                trimmed.StartsWith('[') && trimmed.TrimEnd().EndsWith(']'))
                return ScrubDocument(trimmed) ?? LineRemoved;
            return ScrubText(line);
        }
        catch (RegexMatchTimeoutException) { return LineRemoved; }
    }

    /// <summary>
    /// A JSON value rebuilt with personal data removed. Member names are scrubbed as text too (a map keyed by a name or an id). Under a
    /// member whose name says what it holds (a password, a system key, an e-mail, a commander, an account) the whole value becomes that
    /// placeholder, also when it is a number, an array or an object; true, false and null stay. Other numbers keep their value unless
    /// they are a known system key.
    /// </summary>
    private JsonNode? ScrubNode(JsonNode? node, string? member)
    {
        if (node is null) return null;
        if (member is not null && Classify(member) is { } placeholder)
            return node is JsonValue flag && (flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False) ? flag.DeepClone() : JsonValue.Create(placeholder);
        switch (node)
        {
            case JsonObject map:
                if (map.ContainsKey("kty") && (map.ContainsKey("d") || map.ContainsKey("k"))) return JsonValue.Create(Secret);
                var copy = new JsonObject();
                foreach (var (name, child) in map)
                {
                    var scrubbed = ScrubText(name);
                    var unique = scrubbed;
                    for (var n = 2; copy.ContainsKey(unique); n++) unique = scrubbed + "#" + n.ToString(CultureInfo.InvariantCulture);
                    copy[unique] = ScrubNode(child, name);
                }
                return copy;
            case JsonArray list:
                var items = new JsonArray();
                foreach (var child in list) items.Add(ScrubNode(child, member));
                return items;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                return JsonValue.Create(text.Length == 0 ? text : ScrubText(text));
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                var digits = value.ToJsonString();
                return systemKeys.Contains(digits) ? JsonValue.Create(SystemKey) : value.DeepClone();
            default:
                return node.DeepClone();
        }
    }

    /// <summary>The placeholder a member name stands for, or null when the name says nothing about its value.</summary>
    private static string? Classify(string name)
    {
        var key = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (key == "pass" || SecretNames.Any(part => key.Contains(part, StringComparison.Ordinal))) return Secret;
        if (key.StartsWith("systemkey", StringComparison.Ordinal)) return SystemKey;
        if (key is "email" or "mail" or "emailaddress") return Email;
        if (CommanderNames.Contains(key)) return Commander;
        if (key is "accountid" or "account" or "frontierid" or "customerid" or "cmdrid" or "commanderid") return Account;
        if (key is "shipname" or "shipident") return Ship;
        if (key is "server" or "serverhost" or "serveraddress") return Host;
        return null;
    }

    /// <summary>A JSON string value: by its member name first (a password member is a secret whatever it holds), then as text.</summary>
    public string ScrubField(string name, string value) => value.Length == 0 ? value : Classify(name) ?? ScrubText(value);

    /// <summary>Free text (one line or more).</summary>
    public string ScrubText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (HasPrivateMaterial(text)) return LineRemoved;
        if (!text.Contains(@"\u", StringComparison.Ordinal)) return ApplyRules(text);
        // The text as written first: a decoded character could end a value early or join a word, and so let through what is hidden here.
        // Whole values go before the parts of one (an e-mail with a tail). Then what is left of the escapes is decoded, for names and
        // addresses only readable that way.
        text = ApplyRules(NamedValues(text));
        var decoded = EscapedCharacter.Replace(text, Unescape);
        return decoded == text ? text : ApplyRules(decoded);
    }

    /// <summary>The values whose name says that they are personal.</summary>
    private static string NamedValues(string text)
    {
        text = SystemKeysPath.Replace(text, "$1" + SystemKeysFile);
        text = SecretValue.Replace(text, HideSecret);
        return CommanderValue.Replace(text, "$1$2" + Commander);
    }

    private static string HideSecret(Match match) => match.Groups["name"].Value + match.Groups["sep"].Value
        + (match.Groups["q"].Success ? match.Groups["q"].Value + Secret + match.Groups["q"].Value : Secret);

    private string ApplyRules(string text)
    {
        text = UrlCredentials.Replace(text, "$1");
        foreach (var secret in secrets) text = text.Replace(secret, Secret, StringComparison.Ordinal);
        if (text.Contains("edo-system-keys/1", StringComparison.OrdinalIgnoreCase)) return SystemKeysLine;
        text = SystemKeysPath.Replace(text, "$1" + SystemKeysFile);
        if (profiles is not null) text = profiles.Replace(text, UserProfile);
        text = UsersPath.Replace(text, "$1" + User);
        if (emails is not null) text = emails.Replace(text, Email);
        text = EmailPattern.Replace(text, Email);
        if (hosts is not null) text = hosts.Replace(text, Host);
        text = UrlHost.Replace(text, match => IsLoopback(match.Groups[2].Value.Trim('[', ']')) ? match.Value : match.Groups[1].Value + Host);
        text = Ipv4.Replace(text, IpAddress);
        if (pins is not null) text = pins.Replace(text, Pin);
        if (accounts is not null) text = accounts.Replace(text, Account);
        if (shortAccounts is not null) text = shortAccounts.Replace(text, Account);
        text = HexRun.Replace(text, Hex);
        text = BearerValue.Replace(text, "$1 " + Secret);
        text = SecretValue.Replace(text, HideSecret);
        text = SystemKeyValue.Replace(text, "$1" + SystemKey);
        if (systemKeys.Count > 0) text = LongNumber.Replace(text, match => systemKeys.Contains(match.Value) ? SystemKey : match.Value);
        text = EncodedRun.Replace(text, match => match.Value.Any(char.IsAsciiDigit) && match.Value.Any(char.IsAsciiLetter) ? Encoded : match.Value);
        if (commanders is not null) text = commanders.Replace(text, Commander);
        text = CommanderValue.Replace(text, "$1$2" + Commander);
        text = CmdrName.Replace(text, "$1 " + Commander);
        if (ships is not null) text = ships.Replace(text, Ship);
        // The computer name can contain the user name ("PILOT-DESKTOP").
        if (computer is not null) text = computer.Replace(text, Computer);
        if (user is not null) text = user.Replace(text, User);
        return text;
    }

    /// <summary>The character of a \uXXXX escape. The characters that end a value in any rule (quotes, separators, brackets, spaces, line
    /// breaks) and the backslash stay escaped: decoded they would cut a value short.</summary>
    private static string Unescape(Match match)
    {
        var character = (char)int.Parse(match.Groups[2].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return char.IsControl(character) || char.IsWhiteSpace(character) || "\"'\\<>&;,{}[]".Contains(character) ? match.Value : match.Groups[1].Value + character;
    }

    internal static bool HasPrivateMaterial(string text) =>
        text.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) || text.Contains("<RSAKeyValue>", StringComparison.OrdinalIgnoreCase);

    private static string IpAddress(Match match)
    {
        var octets = new int[4];
        for (var i = 0; i < 4; i++)
            if (!int.TryParse(match.Groups[i + 1].ValueSpan, out octets[i]) || octets[i] > 255) return match.Value;
        if (octets[0] == 127 || octets.All(o => o == 0)) return match.Value;
        return Ip;
    }
}
