using System.Runtime.InteropServices;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>
/// The real «EDO netguard» rule reader of the setup checklist's final check: counts the ENABLED Windows Firewall rules whose group is
/// <see cref="Group"/> (the group Apply-EdoFirewall.ps1 writes; EDO Setup checks the same group); a disabled rule protects nothing. It also
/// lists the programs an outbound block rule of the group names, and whether the firewall is on for the networks in use. Read-only, through the
/// firewall's own COM object (<c>HNetCfg.FwPolicy2</c>), with no elevation. Verify-EdoFirewall.ps1 is the full check. Wired only in
/// Program.cs, never in tests. Any failure is null («could not read»), never a count.
/// </summary>
public sealed class WindowsNetguardProbe : INetguardProbe
{
    public const string Group = "EDO netguard";
    /// <summary>A bound for a damaged or unusual rule store: the count stops here.</summary>
    public const int MaximumRulesRead = 100_000;

    /// <summary>One rule counts when it is in <see cref="Group"/> (case-insensitive) and enabled.</summary>
    internal static bool Counts(string? grouping, bool enabled) => enabled && string.Equals(grouping, Group, StringComparison.OrdinalIgnoreCase);

    /// <summary>NET_FW_RULE_DIR_OUT, NET_FW_ACTION_BLOCK and the three NET_FW_PROFILE_TYPE2 bits (domain, private, public).</summary>
    private const int Outbound = 2, Block = 0;
    private static readonly int[] ProfileTypes = [1, 2, 4];

    public Task<NetguardRules?> ReadRulesAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult<NetguardRules?>(null);
        return Task.Run(() => Read(cancellation), cancellation);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static NetguardRules? Read(CancellationToken cancellation)
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", false);
        if (type is null) return null;
        object? policy = null;
        try
        {
            policy = Activator.CreateInstance(type);
            if (policy is null) return null;
            dynamic firewall = policy;
            int count = 0, read = 0, active = (int)firewall.CurrentProfileTypes;
            var on = true;
            foreach (var type2 in ProfileTypes) if ((active & type2) != 0 && !(bool)firewall.FirewallEnabled[type2]) on = false;
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in firewall.Rules)
            {
                if(cancellation.IsCancellationRequested)throw new OperationCanceledException(cancellation);
                try
                {
                    dynamic rule = item;
                    // Grouping first: Enabled is read only for the group's own rules.
                    var grouping = (string?)rule.Grouping;
                    if (string.Equals(grouping, Group, StringComparison.OrdinalIgnoreCase) && Counts(grouping, (bool)rule.Enabled))
                    {
                        count++;
                        if ((int)rule.Direction == Outbound && (int)rule.Action == Block && (string?)rule.ApplicationName is { Length: > 0 } program) blocked.Add(program);
                    }
                }
                finally { if (item is not null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item); }
                if (++read >= MaximumRulesRead) break;
            }
            return new(count, blocked, on);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or UnauthorizedAccessException or NotSupportedException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or System.Reflection.TargetInvocationException or MissingMethodException)
        { return null; }
        finally { if (policy is not null && Marshal.IsComObject(policy)) Marshal.FinalReleaseComObject(policy); }
    }
}
