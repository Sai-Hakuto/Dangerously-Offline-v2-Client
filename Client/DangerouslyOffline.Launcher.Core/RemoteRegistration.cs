using System.Buffers;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher;

/// <summary>One start or starter ship offered by the server's <c>onboarding</c> reply. <see cref="Available"/> false means the server
/// lists it but refuses it at registration; <see cref="Reason"/> is the server's text.</summary>
public sealed record RegistrationChoice(string Id, string DisplayName, bool Available, string? Reason, string? Detail)
{
    public string Label => Available ? DisplayName : DisplayName + UiText.Tr(" — недоступно", " — unavailable") + (string.IsNullOrWhiteSpace(Reason) ? "" : ": " + Reason);
}

/// <summary>Parsed <c>onboarding</c> reply (docs/ONBOARDING.md). <see cref="Mode"/> "off" means registration is closed and the lists are empty.</summary>
public sealed record RegistrationOptions(string Mode, bool InviteRequired, IReadOnlyList<string> Genders, IReadOnlyList<RegistrationChoice> Starts,
    IReadOnlyList<RegistrationChoice> Ships, long? StartingCredits, int NameMinLength, int NameMaxLength, string? NamePattern,
    int PasswordMinLength, int PasswordMaxLength)
{
    public bool Open => Mode is "open" or "invite";
}

/// <summary>What the player typed. The password is a char array so the caller and the service can clear it; it is never logged,
/// never put in an exception message and never written to a profile. <see cref="Dispose"/> clears it.</summary>
public sealed class RegistrationRequest : IDisposable
{
    public required string Email { get; init; }
    public required char[] Password { get; init; }
    public required string CommanderName { get; init; }
    public required string Gender { get; init; }
    public required string StartId { get; init; }
    public required string ShipId { get; init; }
    public string? InviteCode { get; init; }
    public void Dispose() => Array.Clear(Password);
}

/// <summary>The 201 reply: the new account's canonical email and commander name.</summary>
public sealed record RegistrationResult(string AccountId, string Email, string CommanderName, string Start, string Ship, string Gender);

public enum RegistrationFailure { InvalidInput, PinMismatch, Unreachable, Closed, InviteRejected, Duplicate, Rejected, TooLarge, RateLimited, ServerError, BadResponse }

/// <summary>A registration failure with a Russian message for the player. The message never contains the password.</summary>
public sealed class RegistrationException(RegistrationFailure failure, string message, int? retryAfterSeconds = null, Exception? inner = null)
    : Exception(message, inner)
{
    public RegistrationFailure Failure { get; } = failure;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>
/// Launcher side of MP-10 self-registration. Every request goes through <see cref="OnlineConnection"/>, the pinned HTTPS client used for
/// connect (exact SHA-256 certificate pin, no proxy, no redirects). <see cref="RegisterAsync"/> first repeats the empty <c>onboarding</c>
/// request on the same connection, so a wrong pin fails on a request with no credentials before the password is serialized.
/// </summary>
public static class RemoteRegistration
{
    public const int MaximumEmailLength = 254;
    public const int MaximumInviteLength = 128;
    private const int BodyLimit = 8192;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Normalises what a player pastes: "https://host:port" gets the "/game/" path; a pin may contain spaces or colons.</summary>
    public static (string Address, string Pin) Normalize(string address, string pin)
    {
        var text = (address ?? "").Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath is "/" or ""
            && string.IsNullOrEmpty(uri.Query + uri.Fragment + uri.UserInfo))
            text = uri.GetLeftPart(UriPartial.Authority) + "/game/";
        var hex = new string((pin ?? "").Where(c => !char.IsWhiteSpace(c) && c != ':').ToArray()).ToLowerInvariant();
        return (text, hex);
    }

    public static async Task<RegistrationOptions> GetOptionsAsync(string address, string pin, CancellationToken cancel = default)
    {
        await using var connection = Open(address, pin);
        return await OptionsAsync(connection, cancel);
    }

    public static async Task<RegistrationResult> RegisterAsync(string address, string pin, RegistrationRequest request, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            await using var connection = Open(address, pin);
            var options = await OptionsAsync(connection, cancel);
            if (!options.Open) throw Closed(null);
            if (Validate(request, options) is { } refused) throw new RegistrationException(RegistrationFailure.InvalidInput, refused);
            var body = new ArrayBufferWriter<byte>(4 * BodyLimit);
            try
            {
                using (var json = new Utf8JsonWriter(body))
                {
                    json.WriteStartObject();
                    json.WriteString("email", request.Email.Trim());
                    json.WritePropertyName("password");
                    WritePassword(json, request.Password);
                    json.WriteString("commanderName", request.CommanderName.Trim());
                    json.WriteString("gender", request.Gender);
                    json.WriteString("startId", request.StartId);
                    json.WriteString("shipId", request.ShipId);
                    if (options.InviteRequired) json.WriteString("inviteCode", request.InviteCode!.Trim());
                    json.WriteEndObject();
                }
                if (body.WrittenCount > BodyLimit) throw new RegistrationException(RegistrationFailure.TooLarge, UiText.Tr("Слишком длинные данные регистрации.", "The registration data is too long."));
                string reply;
                try { reply = await Call(() => connection.RegisterAsync(body.WrittenMemory, cancel), cancel); }
                catch (RegistrationException error) when (error.Failure == RegistrationFailure.Unreachable)
                {
                    // The body may have reached the server before the connection failed.
                    throw new RegistrationException(RegistrationFailure.Unreachable, error.Message + UiText.Tr(" Аккаунт мог быть создан: если повторная регистрация ответит, что почта занята, добавьте профиль вручную (адрес, отпечаток, эта почта).",
                        " The account may have been created: if a repeated registration says the e-mail is taken, add the profile manually (address, fingerprint, this e-mail)."), inner: error);
                }
                return ParseResult(reply);
            }
            finally { body.Clear(); }
        }
        finally { request.Dispose(); }
    }

    /// <summary>Client-side checks before anything is sent. With <paramref name="options"/> it also applies the server's hints and lists.
    /// Returns a Russian message, or null when the request may be sent.</summary>
    public static string? Validate(RegistrationRequest request, RegistrationOptions? options)
    {
        var email = (request.Email ?? "").Trim();
        if (email.Length is 0 or > MaximumEmailLength || !email.Contains('@') || email.Any(char.IsWhiteSpace))
            return UiText.Tr("Введите почту вида pilot@example.org.", "Enter an e-mail like pilot@example.org.");
        var minPassword = Math.Max(1, options?.PasswordMinLength ?? 8); var maxPassword = Math.Min(options?.PasswordMaxLength ?? 256, 1024);
        if (request.Password is null || request.Password.Length < minPassword || request.Password.Length > maxPassword)
            return UiText.Tr("Пароль: от {0} до {1} символов.", "Password: {0} to {1} characters.", minPassword, maxPassword);
        var name = (request.CommanderName ?? "").Trim();
        var minName = Math.Max(1, options?.NameMinLength ?? 3); var maxName = Math.Min(options?.NameMaxLength ?? 32, 128);
        if (name.Length < minName || name.Length > maxName) return UiText.Tr("Имя командира: от {0} до {1} символов.", "Commander name: {0} to {1} characters.", minName, maxName);
        if (options?.NamePattern is { } pattern && !NameMatches(name, pattern))
            return UiText.Tr("Имя командира: буквы, цифры, пробел и . _ ' -, начинается и заканчивается буквой или цифрой.", "Commander name: letters, digits, space and . _ ' -, starting and ending with a letter or a digit.");
        if (options is null) return null;
        if (!options.Genders.Contains(request.Gender, StringComparer.Ordinal)) return UiText.Tr("Выберите пол командира.", "Choose the commander's gender.");
        if (options.Ships.FirstOrDefault(s => s.Id == request.ShipId) is not { Available: true }) return UiText.Tr("Выберите доступный стартовый корабль.", "Choose an available starting ship.");
        if (options.Starts.FirstOrDefault(s => s.Id == request.StartId) is not { Available: true }) return UiText.Tr("Выберите доступную стартовую систему.", "Choose an available starting system.");
        if (options.InviteRequired && (string.IsNullOrWhiteSpace(request.InviteCode) || request.InviteCode.Trim().Length > MaximumInviteLength))
            return UiText.Tr("Введите код приглашения от владельца сервера.", "Enter the invite code from the server owner.");
        return null;
    }

    /// <summary>
    /// The remote profile for a new commander: "commander (host)", the template's build, game executable and game language (English without a template), and
    /// remoteSolo {address, pin, email}. No password: <see cref="LaunchProfile"/> has no field for one. Replaces a profile with the same
    /// address and email, otherwise appends. Returns the new list and the index of the registered profile.
    /// </summary>
    public static (LaunchProfile[] Profiles, int Index) AddProfile(IReadOnlyList<LaunchProfile> profiles, LaunchProfile? template,
        string address, string pin, RegistrationResult result, string defaultBuildDirectory)
    {
        var host = Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.Host : address;
        var remote = new RemoteSoloProfile(address, pin, result.Email);
        var profile = new LaunchProfile
        {
            Name = result.CommanderName + " (" + host + ")", RemoteSolo = remote,
            BuildDirectory = string.IsNullOrWhiteSpace(template?.BuildDirectory) ? defaultBuildDirectory : template.BuildDirectory,
            GameExecutable = template?.GameExecutable ?? "", GameLanguage = template?.GameLanguage ?? "en"
        };
        var list = profiles.ToList();
        var index = list.FindIndex(p => p.RemoteSolo is { } r && string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Email, result.Email, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) list[index] = profile;
        else
        {
            if (list.Count >= 64) throw new InvalidDataException(UiText.Tr("В лаунчере уже 64 профиля. Удалите лишний и добавьте сервер вручную.", "The launcher already has 64 profiles. Delete one and add the server manually."));
            list.Add(profile); index = list.Count - 1;
        }
        return (list.ToArray(), index);
    }

    /// <summary>Writes the password as a JSON string without the writer's escaping path (which may use pooled, uncleared buffers):
    /// UTF-8 encode into a local array, escape quote, backslash and control bytes, write it raw, then clear both arrays.</summary>
    private static void WritePassword(Utf8JsonWriter json, char[] password)
    {
        var utf8 = new byte[System.Text.Encoding.UTF8.GetMaxByteCount(password.Length)];
        var escaped = new byte[utf8.Length * 6 + 2];
        try
        {
            var count = System.Text.Encoding.UTF8.GetBytes(password, utf8);
            var n = 0; escaped[n++] = (byte)'"';
            foreach (var b in utf8.AsSpan(0, count))
            {
                if (b == '"' || b == '\\') { escaped[n++] = (byte)'\\'; escaped[n++] = b; }
                else if (b < 0x20) { "\\u00"u8.CopyTo(escaped.AsSpan(n)); n += 4; escaped[n++] = Hex(b >> 4); escaped[n++] = Hex(b & 15); }
                else escaped[n++] = b;
            }
            escaped[n++] = (byte)'"';
            json.WriteRawValue(escaped.AsSpan(0, n), skipInputValidation: true);
        }
        finally { Array.Clear(utf8); Array.Clear(escaped); }
        static byte Hex(int v) => (byte)(v < 10 ? '0' + v : 'a' + v - 10);
    }

    private static bool NameMatches(string name, string pattern)
    {
        try { return Regex.IsMatch(name, pattern, RegexOptions.CultureInvariant, PatternTimeout); }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException) { return true; } // The server checks again.
    }

    private static OnlineConnection Open(string address, string pin)
    {
        try { return new OnlineConnection(new DangerouslyOffline.Core.OnlineServerProfile(address, pin)); }
        catch (ArgumentException error)
        {
            throw new RegistrationException(RegistrationFailure.InvalidInput,
                UiText.Tr("Адрес сервера должен быть вида https://сервер:порт/game/, отпечаток сертификата — 64 шестнадцатеричных символа SHA-256.", "The server address must look like https://server:port/game/, the certificate fingerprint must be 64 hexadecimal SHA-256 characters."), inner: error);
        }
    }

    private static async Task<RegistrationOptions> OptionsAsync(OnlineConnection connection, CancellationToken cancel)
        => ParseOptions(await Call(() => connection.GetOnboardingAsync(cancel), cancel));

    private static async Task<string> Call(Func<Task<string>> call, CancellationToken cancel)
    {
        try { return await call(); }
        catch (GameServerException error) { throw Map(error); }
        catch (IOException error)
        {
            throw new RegistrationException(RegistrationFailure.Unreachable, UiText.Tr("Соединение с сервером прервано.", "The connection to the server was interrupted."), inner: error);
        }
        catch (System.Net.Http.HttpRequestException error) when (Has<AuthenticationException>(error))
        {
            throw new RegistrationException(RegistrationFailure.PinMismatch,
                UiText.Tr("Сертификат сервера не совпадает с отпечатком SHA-256. Ничего не отправлено. Проверьте отпечаток у владельца сервера.", "The server certificate does not match the SHA-256 fingerprint. Nothing was sent. Check the fingerprint with the server owner."), inner: error);
        }
        catch (System.Net.Http.HttpRequestException error)
        {
            throw new RegistrationException(RegistrationFailure.Unreachable, UiText.Tr("Сервер недоступен. Проверьте адрес и сеть.", "The server is unreachable. Check the address and the network."), inner: error);
        }
        catch (OperationCanceledException error) when (!cancel.IsCancellationRequested)
        {
            throw new RegistrationException(RegistrationFailure.Unreachable, UiText.Tr("Сервер не ответил вовремя.", "The server did not answer in time."), inner: error);
        }
        catch (InvalidDataException error)
        {
            throw new RegistrationException(RegistrationFailure.BadResponse, UiText.Tr("Сервер вернул слишком большой ответ.", "The server returned a reply that is too large."), inner: error);
        }
    }

    internal static RegistrationException Map(GameServerException error)
    {
        string Detail() => string.IsNullOrWhiteSpace(error.Message) ? "" : UiText.Tr(" Сервер: ", " Server: ") + error.Message;
        return error.Status switch
        {
            403 when error.Code == "invite_rejected" => new(RegistrationFailure.InviteRejected, UiText.Tr("Неверный код приглашения.", "Wrong invite code."), inner: error),
            403 => Closed(error),
            409 when error.Code is "email_taken" or "name_taken" || error.Code is null or "request_rejected" && KnownDuplicate(error.Message)
                => new(RegistrationFailure.Duplicate, UiText.Tr("Эта почта или имя командира уже заняты.", "This e-mail or commander name is already taken.") + Detail(), inner: error),
            409 => new(RegistrationFailure.Rejected, UiText.Tr("Сервер отклонил регистрацию.", "The server rejected the registration.") + Detail(), inner: error),
            400 => new(RegistrationFailure.Rejected, UiText.Tr("Сервер отклонил данные регистрации.", "The server rejected the registration data.") + Detail(), inner: error),
            413 => new(RegistrationFailure.TooLarge, UiText.Tr("Слишком длинные данные регистрации.", "The registration data is too long."), inner: error),
            429 => new(RegistrationFailure.RateLimited, error.RetryAfterSeconds is { } seconds
                ? UiText.Tr("Слишком много попыток. Повторите через {0} с.", "Too many attempts. Try again in {0} s.", Math.Max(1, seconds)) : UiText.Tr("Слишком много попыток. Повторите позже.", "Too many attempts. Try again later."), error.RetryAfterSeconds, error),
            _ => new(RegistrationFailure.ServerError, UiText.Tr("Ошибка сервера (код {0}).", "Server error (code {0}).", error.Status) + Detail(), inner: error)
        };
    }

    /// <summary>Servers before the email_taken/name_taken codes sent request_rejected for every conflict: recognise their commander-name text.</summary>
    private static bool KnownDuplicate(string message)
        => message.Contains("commander name is already taken", StringComparison.OrdinalIgnoreCase);

    private static RegistrationException Closed(GameServerException? error)
        => new(RegistrationFailure.Closed, UiText.Tr("Регистрация на этом сервере закрыта. Попросите владельца сервера открыть её.", "Registration on this server is closed. Ask the server owner to open it.")
            + (error is null || string.IsNullOrWhiteSpace(error.Message) ? "" : UiText.Tr(" Сервер: ", " Server: ") + error.Message), inner: error);

    private static bool Has<T>(Exception error) where T : Exception
    {
        for (Exception? e = error; e is not null; e = e.InnerException) if (e is T) return true;
        return false;
    }

    internal static RegistrationOptions ParseOptions(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException();
            var mode = Text(root, "registration") ?? throw new InvalidDataException();
            if (mode == "off") return new(mode, false, [], [], [], null, 3, 32, null, 8, 256);
            if (mode is not ("open" or "invite")) throw new InvalidDataException();
            var name = root["commanderName"] as JsonObject; var password = root["password"] as JsonObject;
            var genders = (root["genders"] as JsonArray ?? []).Select(g => (g as JsonValue)?.TryGetValue<string>(out var t) == true ? t : null)
                .OfType<string>().Where(g => g.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            return new(mode, root["inviteRequired"] is JsonValue invite && invite.TryGetValue<bool>(out var required) ? required : mode == "invite",
                genders.Length > 0 ? genders : ["M", "F"], Choices(root["starts"], start => Text(start, "systemName") is { } system
                    ? system + (Text(start, "stationName") is { } station ? " · " + station : "") : null),
                Choices(root["ships"], _ => null), Number(root, "startingCredits"),
                (int)(Number(name, "minLength") ?? 3), (int)(Number(name, "maxLength") ?? 32), Text(name, "pattern"),
                (int)(Number(password, "minLength") ?? 8), (int)(Number(password, "maxLength") ?? 256));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new RegistrationException(RegistrationFailure.BadResponse,
                UiText.Tr("Сервер вернул непонятный ответ о регистрации. Обновите лаунчер или сервер.", "The server returned an unrecognised registration reply. Update the launcher or the server."), inner: error);
        }
    }

    internal static RegistrationResult ParseResult(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException();
            var account = root["account"] as JsonObject ?? throw new InvalidDataException();
            var email = Text(account, "email") ?? throw new InvalidDataException();
            var name = Text(account, "displayName") ?? Text(root["commander"] as JsonObject, "name") ?? throw new InvalidDataException();
            return new(Text(account, "id") ?? "", email, name, Text(root, "start") ?? "", Text(root, "ship") ?? "", Text(root, "gender") ?? "");
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            throw new RegistrationException(RegistrationFailure.BadResponse,
                UiText.Tr("Сервер не подтвердил регистрацию понятным ответом. Попробуйте войти: аккаунт мог быть создан.", "The server did not confirm the registration with a recognisable reply. Try to sign in: the account may have been created."), inner: error);
        }
    }

    private static IReadOnlyList<RegistrationChoice> Choices(JsonNode? node, Func<JsonObject, string?> detail)
        => (node as JsonArray ?? []).OfType<JsonObject>().Select(item =>
        {
            var id = Text(item, "id") ?? throw new InvalidDataException();
            return new RegistrationChoice(id, Text(item, "displayName") ?? id,
                item["available"] is not JsonValue available || !available.TryGetValue<bool>(out var open) || open, Text(item, "reason"), detail(item));
        }).ToArray();

    private static string? Text(JsonObject? node, string key)
        => node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Number(JsonObject? node, string key)
        => node?[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
}
