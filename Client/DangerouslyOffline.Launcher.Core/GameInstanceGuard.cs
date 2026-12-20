using System.Diagnostics;
using DangerouslyOffline.Client;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher;

/// <summary>What the launcher can see of games already running on this computer.</summary>
public interface IGameInstanceProbe
{
    /// <summary>Any EliteDangerous64 process, whoever started it.</summary>
    bool AnyGameRunning();
    /// <summary>A bootstrapper holds the remote lease of this server + account (<see cref="RemoteGameLease"/>).</summary>
    bool RemoteAccountBusy(RemoteSoloProfile remote);
}

public sealed class SystemGameInstanceProbe(string? leaseRoot = null) : IGameInstanceProbe
{
    private readonly string root = leaseRoot ?? RemoteGameLease.DefaultRoot;
    public bool AnyGameRunning()
    {
        var games = Process.GetProcessesByName("EliteDangerous64");
        try { return games.Length > 0; }
        finally { foreach (var game in games) game.Dispose(); }
    }
    public bool RemoteAccountBusy(RemoteSoloProfile remote) => RemoteGameLease.IsHeld(root, remote);
}

/// <summary>
/// Launch admission. A local (offline) profile keeps the historical rule: refuse while any game runs, because the local
/// bootstrapper and workspace assume one game per installation. A remote-solo profile is refused only while the same
/// server account is already being played here; a game of another account or server may keep running beside it.
/// The bootstrapper enforces the same lease authoritatively, so this check only gives an early, clear message.
/// </summary>
public static class GameInstanceGuard
{
    public const string AnyGameMessage = "A game process is already running; close or coordinate that session first.";

    /// <summary>Null when the launch may proceed, otherwise the refusal text.</summary>
    public static string? Refusal(LaunchProfile profile, IGameInstanceProbe probe)
    {
        ArgumentNullException.ThrowIfNull(profile); ArgumentNullException.ThrowIfNull(probe);
        if (profile.RemoteSolo is { } remote) return probe.RemoteAccountBusy(remote) ? RemoteGameLease.BusyMessage : null;
        return probe.AnyGameRunning() ? AnyGameMessage : null;
    }
}
