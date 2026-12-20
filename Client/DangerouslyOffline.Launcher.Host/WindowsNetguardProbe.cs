using System.Runtime.InteropServices;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>
/// The real «EDO netguard» rule reader of the setup checklist's final check: counts the ENABLED Windows Firewall rules whose group is
/// <see cref="Group"/> (the group Apply-EdoFirewall.ps1 writes; EDO Setup checks the same group); a disabled rule protects nothing. Read-only, through the firewall's own
/// COM object (<c>HNetCfg.FwPolicy2</c>), with no elevation. It only counts: Verify-EdoFirewall.ps1 is the full check. Wired only in
/// Program.cs, never in tests. Any failure is null («could not read»), never a count.
/// </summary>
public sealed class WindowsNetguardProbe : INetguardProbe
{
    public const string Group = "EDO netguard";
    /// <summary>A bound for a damaged or unusual rule store: the count stops here.</summary>
    public const int MaximumRulesRead = 100_000;

    /// <summary>One rule counts when it is in <see cref="Group"/> (case-insensitive) and enabled.</summary>
    internal static bool Counts(string? grouping, bool enabled) => enabled && string.Equals(grouping, Group, StringComparison.OrdinalIgnoreCase);

    public Task<int?> CountRulesAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult<int?>(null);
        return Task.Run(() => Count(cancellation), cancellation);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int? Count(CancellationToken cancellation)
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", false);
        if (type is null) return null;
        object? policy = null;
        try
        {
            policy = Activator.CreateInstance(type);
            if (policy is null) return null;
            dynamic firewall = policy;
            int count = 0, read = 0;
            foreach (var item in firewall.Rules)
            {
                if(cancellation.IsCancellationRequested)throw new OperationCanceledException(cancellation);
                try
                {
                    dynamic rule = item;
                    // Grouping first: Enabled is read only for the group's own rules.
                    var grouping = (string?)rule.Grouping;
                    if (string.Equals(grouping, Group, StringComparison.OrdinalIgnoreCase) && Counts(grouping, (bool)rule.Enabled)) count++;
                }
                finally { if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item); }
                if (++read >= MaximumRulesRead) break;
            }
            return count;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or UnauthorizedAccessException or NotSupportedException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or System.Reflection.TargetInvocationException or MissingMethodException)
        { return null; }
        finally { if (policy is not null && Marshal.IsComObject(policy)) Marshal.FinalReleaseComObject(policy); }
    }
}
