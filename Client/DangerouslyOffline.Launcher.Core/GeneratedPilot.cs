namespace DangerouslyOffline.Launcher;

/// <summary>
/// Accounts the launcher registers by itself with a generated password. Nobody has seen that password and the server cannot reset one, so the
/// entry in Windows is the only way in: it is never treated as left over (docs/release/OLD-PROFILES.md).
/// </summary>
public static class GeneratedPilot
{
    private const string Domain = "@pilot.invalid";

    /// <summary>One address per server certificate.</summary>
    public static string EmailFor(string pin) => $"pilot-{pin[..16].ToLowerInvariant()}{Domain}";

    /// <summary>A converted old profile or the EDO Setup test pilot. «.invalid» can never be a player's own address.</summary>
    public static bool Is(string? email) => email?.Trim().EndsWith(Domain, StringComparison.OrdinalIgnoreCase) == true;
}
