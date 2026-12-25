using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

public sealed record SummaryShip(string Type, string? Name, string? Ident);
public sealed record SummaryLocation(string? System, string? Station, bool Docked);

/// <summary>
/// Who is on a profile (launcher card): the server's read-only <c>summary</c> reply. Never contains a token or a password.
/// <see cref="At"/> is when the launcher received it; a cached copy is shown as stale.
/// </summary>
public sealed record CommanderSummary
{
    public required string Commander { get; init; }
    public long? Credits { get; init; }
    public SummaryShip? Ship { get; init; }
    public SummaryLocation? Location { get; init; }
    public DateTimeOffset At { get; init; }
    /// <summary>Server account id (32 hex): the game settings seed needs it. Kept in the launcher state, not shown.</summary>
    [JsonIgnore] public string? AccountId { get; init; }
    /// <summary>The server said this account may use the admin tab. Not kept in the launcher state: a role is never trusted from a cache.</summary>
    [JsonIgnore] public bool Administrator { get; init; }
    /// <summary>The server lets this pilot edit the own save (docs/v2/TEST-PILOT-EDITOR.md: the server runs on this PC). Not kept in the launcher state either.</summary>
    [JsonIgnore] public bool PilotEditor { get; init; }

    private const int MaximumText = 128;

    /// <summary>
    /// Parses a <c>summary</c> reply (schema 1). Unknown members are ignored (a newer server may add some); every text is bounded and
    /// stripped of control characters; a reply without a commander name is rejected.
    /// </summary>
    public static CommanderSummary Parse(string json, DateTimeOffset at)
    {
        if (json.Length > 64 * 1024) throw new InvalidDataException(UiText.Tr("Ответ сервера слишком большой.", "The server reply is too large."));
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)
            throw new InvalidDataException(UiText.Tr("Сервер прислал сводку командира в неизвестном формате.", "The server sent the commander summary in an unknown format."));
        var commander = Text(root, "commander") ?? throw new InvalidDataException(UiText.Tr("В сводке нет имени командира.", "The summary has no commander name."));
        var account = Text(root, "accountId");
        if (account is not null && (account.Length != 32 || !account.All(Uri.IsHexDigit))) account = null;
        SummaryShip? ship = null;
        if (root.TryGetProperty("ship", out var s) && s.ValueKind == JsonValueKind.Object && Text(s, "type") is { } type)
            ship = new(type, Text(s, "name"), Text(s, "ident"));
        SummaryLocation? location = null;
        if (root.TryGetProperty("location", out var l) && l.ValueKind == JsonValueKind.Object)
            location = new(Text(l, "system"), Text(l, "station"), l.TryGetProperty("docked", out var d) && d.ValueKind == JsonValueKind.True);
        long? credits = root.TryGetProperty("credits", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var value) ? value : null;
        return new() { Commander = commander, Credits = credits, Ship = ship, Location = location, At = at, AccountId = account?.ToLowerInvariant(),
            Administrator = root.TryGetProperty("administrator", out var administrator) && administrator.ValueKind == JsonValueKind.True,
            PilotEditor = root.TryGetProperty("pilotEditor", out var editor) && editor.ValueKind == JsonValueKind.True };
    }

    private static string? Text(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = new string(value.GetString()!.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (text.Length == 0) return null;
        return text.Length <= MaximumText ? text : text[..MaximumText];
    }
}

public static class ServerKey
{
    /// <summary>
    /// Identity of one account on one server: first 32 hex of SHA-256(lower(address) "\n" lower(email) "\n" lower(certificate pin)).
    /// Profiles that differ only in name or game language (RU/EN) share it, and with it the saved password and the cached summary. The
    /// pin is part of it, so a saved password is never offered to a server presenting another certificate.
    /// </summary>
    public static string? For(LaunchProfile profile) => profile.RemoteSolo is { } remote
        && !string.IsNullOrWhiteSpace(remote.Address) && !string.IsNullOrWhiteSpace(remote.Email)
        ? Hash(remote.Address.Trim().ToLowerInvariant() + "\n" + remote.Email.Trim().ToLowerInvariant() + "\n"
            + new string((remote.CertificateSha256 ?? "").Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant())
        : null;

    /// <summary>The first launcher build's key (address + e-mail only). Read once to carry saved passwords and cached cards over.</summary>
    public static string? Legacy(LaunchProfile profile) => profile.RemoteSolo is { } remote
        && !string.IsNullOrWhiteSpace(remote.Address) && !string.IsNullOrWhiteSpace(remote.Email)
        ? Hash(remote.Address.Trim().ToLowerInvariant() + "\n" + remote.Email.Trim().ToLowerInvariant())
        : null;

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
}
