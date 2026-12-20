using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.OnlineClient;

public sealed record RemoteSoloProfile(string Address, string CertificateSha256, string Email)
{
    public OnlineConnection Connect()
    {
        if (string.IsNullOrWhiteSpace(Email) || Email.Length > 254 || !Email.Contains('@') ||
            Email.Any(char.IsWhiteSpace) || CertificateSha256 is null)
            throw new InvalidDataException(UiText.Tr("Проверьте почту и отпечаток сертификата сервера.", "Check the e-mail and the server certificate fingerprint."));
        return new OnlineConnection(new OnlineServerProfile(Address, CertificateSha256));
    }
}

// A single UTF-8 line on the owned pipe. The same reader then processes stop/EOF.
public sealed class RemoteSoloLogin
{
    public required RemoteSoloProfile Profile { get; init; }
    public required string Password { get; init; }
    /// <summary>The <c>gameplaySetId</c> of the server mod set the launcher mounted (docs/mods/SERVER-MODS-S1.md), sent as <c>modSetId</c> in the connect
    /// body. Null (not written) when the server has no mods: a bootstrapper before this member refuses an unknown one, and that is only right when
    /// the server needs mods.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModSetId { get; init; }
    /// <summary>The exact client build the launcher verified (334925 or 337337), sent as <c>nativeBuild</c> in the connect body.
    /// Null (not written) when the launcher could not identify the image: the bootstrapper then sends the historical default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NativeBuild { get; init; }
    private const int Limit = 8192;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public string Encode()
    {
        Validate();
        var line = JsonSerializer.Serialize(this, Json);
        if (Encoding.UTF8.GetByteCount(line) > Limit) throw new InvalidDataException(UiText.Tr("Слишком длинные данные входа.", "The sign-in data is too long."));
        return line;
    }

    public static async Task<RemoteSoloLogin> ReadAsync(TextReader input, CancellationToken cancel)
    {
        var buffer = new char[Limit + 1];
        try
        {
            for (int n = 0; n <= Limit; n++)
            {
                cancel.ThrowIfCancellationRequested();
                if (await input.ReadAsync(buffer.AsMemory(n, 1), cancel) == 0)
                    throw new EndOfStreamException(UiText.Tr("Вход отменён до получения данных.", "Sign-in was cancelled before the data arrived."));
                if (buffer[n] != '\n') continue;
                if (Encoding.UTF8.GetByteCount(buffer.AsSpan(0, n)) > Limit) break;
                var result = JsonSerializer.Deserialize<RemoteSoloLogin>(buffer.AsSpan(0,n), Json)
                    ?? throw new JsonException();
                result.Validate();
                return result;
            }
            throw new InvalidDataException(UiText.Tr("Слишком длинные данные входа.", "The sign-in data is too long."));
        }
        catch (JsonException) { throw new InvalidDataException(UiText.Tr("Некорректный запрос на вход.", "Invalid sign-in request.")); }
        finally { Array.Clear(buffer); }
    }

    private void Validate()
    {
        if (Profile is null || string.IsNullOrEmpty(Password) || Password.Length > 1024)
            throw new InvalidDataException(UiText.Tr("Введите пароль для подключения к серверу.", "Enter the password to connect to the server."));
        if (ModSetId is not null && !IsSetId(ModSetId))
            throw new InvalidDataException(UiText.Tr("Некорректный идентификатор набора модов.", "Invalid mod set id."));
        if (NativeBuild is { } build && !GameServerCapabilities.SupportsNativeBuild(build))
            throw new InvalidDataException(UiText.Tr("Неподдерживаемая сборка клиента.", "Unsupported client build."));
    }

    /// <summary>A mod set id: 64 lowercase hex digits (a SHA-256).</summary>
    public static bool IsSetId(string? text) => text is { Length: 64 } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
