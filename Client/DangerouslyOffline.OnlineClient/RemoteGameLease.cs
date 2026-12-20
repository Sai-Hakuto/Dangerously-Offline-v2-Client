using System.Security.Cryptography;
using System.Text;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// Host-local "this remote account is being played" lease. The bootstrapper holds it for the whole remote-solo session,
/// from before the server login until after the disconnect, so a second launch of the same account fails before it
/// contacts the server. The launcher probes it to refuse early with a clear message. Different accounts or servers have
/// different leases, so two remote games can run side by side.
/// <para>Identity = server certificate pin + account email (case-folded). The post-login persistent game profile is keyed by
/// installation + pin + account id; the id is only known after login, so the pre-login lease cannot use it. Dropping the
/// installation is deliberately stricter: the server rejects the same account twice anyway (SaveConflict).</para>
/// <para>"Running" means the lock is contended, never that the file exists: a crashed owner leaves the file behind,
/// but the operating system releases its handle.</para>
/// </summary>
public sealed class RemoteGameLease : IDisposable
{
    public static string BusyMessage => UiText.Tr("Эта игра (тот же сервер и аккаунт) уже запущена на этом компьютере. Закройте её или выберите другой профиль.",
        "This game (same server and account) is already running on this computer. Close it or choose another profile.");
    private readonly FileStream handle;
    public string Path { get; }

    private RemoteGameLease(string path, FileStream handle) { Path = path; this.handle = handle; }

    public static string DefaultRoot => System.IO.Path.Combine(
        DangerouslyOffline.Client.ProductStorage.Root, "GameProfiles", "remote-sessions");

    public static string Key(RemoteSoloProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var pin = (profile.CertificateSha256 ?? "").Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        var email = (profile.Email ?? "").Trim().ToLowerInvariant();
        if (pin.Length != 64 || !pin.All(Uri.IsHexDigit) || email.Length == 0)
            throw new InvalidDataException(UiText.Tr("Проверьте почту и отпечаток сертификата сервера.", "Check the e-mail and the server certificate fingerprint."));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("edo-remote-session/1\n" + pin + "\n" + email)))[..32];
    }

    private static string LockPath(string root, RemoteSoloProfile profile)
    {
        if (string.IsNullOrWhiteSpace(root) || !System.IO.Path.IsPathFullyQualified(root))
            throw new ArgumentException("An absolute lease root is required.", nameof(root));
        return System.IO.Path.Combine(root, Key(profile) + ".lock");
    }

    /// <summary>
    /// Takes the lease or throws <see cref="IOException"/> with <see cref="BusyMessage"/>. A sharing violation is retried for
    /// about two seconds, so a launcher probe that briefly holds the file cannot fail a real launch.
    /// </summary>
    public static RemoteGameLease Acquire(string root, RemoteSoloProfile profile, int attempts = 8, int delayMilliseconds = 250)
    {
        var path = LockPath(root, profile);
        Directory.CreateDirectory(root);
        for (var attempt = 1; ; attempt++)
        {
            try { return new(path, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
            catch (IOException failure) when (IsSharingViolation(failure))
            {
                if (attempt >= attempts) throw new IOException(BusyMessage, failure);
                Thread.Sleep(delayMilliseconds);
            }
        }
    }

    /// <summary>True only when a live process holds the lease. A missing or stale file means not running.</summary>
    public static bool IsHeld(string root, RemoteSoloProfile profile)
    {
        var path = LockPath(root, profile);
        try { using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return false; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException failure) when (IsSharingViolation(failure)) { return true; }
    }

    private static bool IsSharingViolation(IOException failure) =>
        (failure.HResult & 0xFFFF) is 32 or 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION

    public void Dispose() => handle.Dispose(); // The file stays; only the handle marks a running owner.
}
