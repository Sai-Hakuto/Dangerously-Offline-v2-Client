using System.Globalization;
using System.Text;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher;

/// <summary>A server's connection data (RELEASE-ONBOARDING-SPEC.md 3.1): host, game port, certificate pin, optional display name. No secret.</summary>
public sealed record ConnectionInfo(string Host, int Port, string Pin, string? Name)
{
    /// <summary>The game API address the launcher uses today: <c>https://host:port/game/</c>.</summary>
    public string Address => "https://" + Host + ":" + Port.ToString(CultureInfo.InvariantCulture) + "/game/";
}

/// <summary>A saved remote profile of the same server (same host, or same pin) whose pin or address differs from the new data (spec 3.1):
/// the change is applied only after the player confirms it.</summary>
public sealed record ConnectionChange(string Profile, string Kind, string OldAddress, string OldPin, string NewAddress, string NewPin);

/// <summary>
/// The connection string of spec 3.1: <c>edo://server/1?h=&lt;host&gt;:&lt;port&gt;&amp;p=&lt;pin&gt;[&amp;n=&lt;name&gt;]</c>. The text without the
/// <c>edo://</c> scheme is accepted; version 1 only; <c>h</c> is a DNS name or an IPv4 address with a port 1-65535; <c>p</c> is 64 hex
/// (spaces and colons stripped, lower-cased); <c>n</c> is at most 40 printable characters, display only. Unknown or repeated keys, and
/// anything after a <c>#</c>, are refused. A string only fills in fields; it never connects by itself.
/// </summary>
public static class ConnectionString
{
    public const string Scheme = "edo://";
    public const int Version = 1;
    public const int MaximumLength = 512;
    public const int MaximumNameLength = 40;
    public const int MaximumHostLength = 253;

    public static string Format(ConnectionInfo info)
        => Scheme + "server/" + Version.ToString(CultureInfo.InvariantCulture) + "?h=" + info.Host + ":" + info.Port.ToString(CultureInfo.InvariantCulture)
            + "&p=" + info.Pin + (string.IsNullOrEmpty(info.Name) ? "" : "&n=" + Uri.EscapeDataString(info.Name));

    /// <summary>Parses a pasted connection string. Throws <see cref="ArgumentException"/> with a player-facing message.</summary>
    public static ConnectionInfo Parse(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) throw Bad(UiText.Tr("Вставьте строку подключения с сайта сервера.", "Paste the connection string from the server site."));
        if (value.Length > MaximumLength) throw Bad(UiText.Tr("Строка подключения слишком длинная.", "The connection string is too long."));
        if (value.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) value = value[Scheme.Length..];
        const string prefix = "server/";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw NotAString();
        var query = value.IndexOf('?');
        if (query < 0) throw NotAString();
        var version = value[prefix.Length..query];
        if (version.Length is 0 or > 4 || !version.All(char.IsAsciiDigit)) throw NotAString();
        if (version != Version.ToString(CultureInfo.InvariantCulture))
            throw Bad(UiText.Tr("Строка подключения версии {0} не поддерживается этим лаунчером. Обновите лаунчер.", "Connection string version {0} is not supported by this launcher. Update the launcher.", version));
        var rest = value[(query + 1)..];
        if (rest.Contains('#')) throw NotAString();
        string? h = null, p = null, n = null;
        foreach (var pair in rest.Split('&'))
        {
            if (pair.Length == 0) continue;
            var equals = pair.IndexOf('=');
            if (equals <= 0) throw NotAString();
            var key = pair[..equals];
            var raw = pair[(equals + 1)..];
            string decoded;
            try { decoded = Uri.UnescapeDataString(key == "n" ? raw.Replace('+', ' ') : raw); }
            catch (UriFormatException) { throw NotAString(); }
            switch (key)
            {
                case "h": if (h is not null) throw Repeated(key); h = decoded; break;
                case "p": if (p is not null) throw Repeated(key); p = decoded; break;
                case "n": if (n is not null) throw Repeated(key); n = decoded; break;
                default: throw Bad(UiText.Tr("В строке подключения неизвестное поле «{0}».", "The connection string has an unknown field “{0}”.", Shorten(key)));
            }
        }
        if (h is null || p is null) throw Bad(UiText.Tr("В строке подключения нет адреса (h) или отпечатка (p).", "The connection string has no address (h) or fingerprint (p)."));
        var (host, port) = HostPort(h);
        return new(host, port, Pin(p), DisplayName(n));
    }

    /// <summary>Manual entry: an address (<c>host:port</c>, <c>https://host:port</c> or <c>https://host:port/game/</c>) and a fingerprint.
    /// The same host, port and pin rules as the string.</summary>
    public static ConnectionInfo FromManual(string? address, string? pin)
    {
        var text = (address ?? "").Trim();
        if (text.Length is 0 or > MaximumLength) throw BadAddress();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath is not ("/" or "/game/" or "/game"))
                throw BadAddress();
            var authority = text["https://".Length..];
            var end = authority.IndexOf('/');
            authority = end < 0 ? authority : authority[..end];
            // A URL without a port means the HTTPS default (443), as the address field accepted before.
            text = authority.Contains(':') ? authority : authority + ":443";
        }
        var (host, port) = HostPort(text);
        return new(host, port, Pin(pin ?? ""), null);
    }

    /// <summary>Address and pin from a saved remote profile, when they follow the rules (else null).</summary>
    public static ConnectionInfo? TryFromProfile(RemoteSoloProfile remote)
    {
        try { return FromManual(remote.Address, remote.CertificateSha256); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>True for a pinned profile whose server address is this PC itself: 127.0.0.0/8 or localhost.</summary>
    public static bool IsThisPc(RemoteSoloProfile remote)
        => TryFromProfile(remote) is { Host: var host } && (host == "localhost" || System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address));

    /// <summary>The first saved remote profile of the same server (same host, or same pin) whose address or pin differs (spec 3.1, 5.9).</summary>
    public static ConnectionChange? KnownChange(ConnectionInfo info, IEnumerable<LaunchProfile> profiles)
    {
        var known = profiles.Where(p => p.RemoteSolo is not null).Select(p => (p.Name, Old: TryFromProfile(p.RemoteSolo!))).Where(x => x.Old is not null).ToArray();
        // A profile with exactly this address and pin means the player already uses it: an older profile of the same host is not a change.
        if (known.Any(x => string.Equals(x.Old!.Host, info.Host, StringComparison.OrdinalIgnoreCase) && x.Old.Port == info.Port && x.Old.Pin == info.Pin)) return null;
        // The same pin elsewhere means the server moved; checked first, so it wins over an old pin of the same host.
        foreach (var (name, old) in known)
            if (old!.Pin == info.Pin) return new(name, "address", old.Address, old.Pin, info.Address, info.Pin);
        foreach (var (name, old) in known)
            if (string.Equals(old!.Host, info.Host, StringComparison.OrdinalIgnoreCase)) return new(name, "pin", old.Address, old.Pin, info.Address, info.Pin);
        return null;
    }

    /// <summary><c>host:port</c>: a DNS name of LDH labels or a dotted IPv4 address, then a decimal port 1-65535. Lower-cased host.</summary>
    internal static (string Host, int Port) HostPort(string text)
    {
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || colon == text.Length - 1) throw BadAddress();
        var host = text[..colon].ToLowerInvariant();
        var portText = text[(colon + 1)..];
        if (portText.Length > 5 || !portText.All(char.IsAsciiDigit) || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
            throw Bad(UiText.Tr("Порт сервера должен быть числом от 1 до 65535.", "The server port must be a number from 1 to 65535."));
        if (!IsIPv4(host) && !IsDnsName(host)) throw BadAddress();
        return (host, port);
    }

    private static bool IsIPv4(string host)
    {
        var parts = host.Split('.');
        return parts.Length == 4 && parts.All(part => part.Length is >= 1 and <= 3 && part.All(char.IsAsciiDigit)
            && (part.Length == 1 || part[0] != '0') && int.Parse(part, CultureInfo.InvariantCulture) <= 255);
    }

    private static bool IsDnsName(string host)
    {
        if (host.Length is 0 or > MaximumHostLength) return false;
        var labels = host.Split('.');
        foreach (var label in labels)
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
                return false;
        // An all-digit last label is an IPv4 attempt, not a name ("1.2.3.999", "300").
        return !labels[^1].All(char.IsAsciiDigit);
    }

    internal static string Pin(string text)
    {
        var hex = new string(text.Where(c => !char.IsWhiteSpace(c) && c != ':').ToArray()).ToLowerInvariant();
        if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigitLower))
            throw Bad(UiText.Tr("Отпечаток сертификата — 64 шестнадцатеричных символа SHA-256 (как на сайте сервера).", "The certificate fingerprint is 64 hexadecimal SHA-256 characters (as on the server site)."));
        return hex;
    }

    private static string? DisplayName(string? text)
    {
        if (text is null) return null;
        var name = text.Trim();
        if (name.Length == 0) return null;
        var runes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            runes++;
            var category = Rune.GetUnicodeCategory(rune);
            if (rune == Rune.ReplacementChar || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw Bad(UiText.Tr("Имя сервера в строке подключения содержит непечатаемые символы.", "The server name in the connection string has non-printable characters."));
        }
        if (runes > MaximumNameLength)
            throw Bad(UiText.Tr("Имя сервера в строке подключения длиннее {0} символов.", "The server name in the connection string is longer than {0} characters.", MaximumNameLength));
        return name;
    }

    private static string Shorten(string text) => text.Length <= 16 ? text : text[..16] + "…";
    private static ArgumentException Bad(string message) => new(message);
    private static ArgumentException NotAString() => Bad(UiText.Tr("Это не строка подключения EDO. Она выглядит так: edo://server/1?h=сервер:порт&p=отпечаток.", "This is not an EDO connection string. It looks like edo://server/1?h=server:port&p=fingerprint."));
    private static ArgumentException Repeated(string key) => Bad(UiText.Tr("Поле «{0}» повторяется в строке подключения.", "The field “{0}” is repeated in the connection string.", key));
    private static ArgumentException BadAddress() => Bad(UiText.Tr("Адрес сервера: имя или IPv4-адрес и порт, например server.example.lan:48081.", "Server address: a name or an IPv4 address and a port, for example server.example.lan:48081."));
}
