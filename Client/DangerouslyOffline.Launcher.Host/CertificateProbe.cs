using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>
/// Registration wizard step 1: reads the SHA-256 of the certificate a server presents, so the player can compare it with the one the
/// server owner gave (trust on first use, shown to the player, never trusted silently). Only the TLS handshake happens: no HTTP
/// request, nothing is sent. Every later request is pinned to the confirmed value.
/// </summary>
public static class CertificateProbe
{
    public static async Task<(string Address, string Pin)> ProbeAsync(string address, CancellationToken cancellation)
    {
        var (normalized, _) = RemoteRegistration.Normalize(address, "");
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/game/")
            throw new RegistrationException(RegistrationFailure.InvalidInput, UiText.Tr("Адрес сервера должен быть вида https://сервер:порт/game/.", "The server address must look like https://server:port/game/."));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(uri.Host, uri.Port, timeout.Token);
            byte[]? raw = null;
            await using var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) => { raw = certificate?.GetRawCertData(); return true; });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, timeout.Token);
            if (raw is null) throw new RegistrationException(RegistrationFailure.BadResponse, UiText.Tr("Сервер не предъявил сертификат.", "The server presented no certificate."));
            return (normalized, Convert.ToHexStringLower(SHA256.HashData(raw)));
        }
        catch (Exception error) when (error is SocketException or IOException or System.Security.Authentication.AuthenticationException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        { throw new RegistrationException(RegistrationFailure.Unreachable, UiText.Tr("Сервер недоступен. Проверьте адрес и сеть.", "The server is unreachable. Check the address and the network."), inner: error); }
    }
}
