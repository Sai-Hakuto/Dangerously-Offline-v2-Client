using DangerouslyOffline.Client;
using DangerouslyOffline.Core;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DangerouslyOffline.Launcher.Tests")]

namespace DangerouslyOffline.OnlineClient;

/// <summary>Launcher-side relay for the game's shared-memory bridges: the game itself has no network access, so each request it leaves in
/// data.bridge, world.bridge (and irc.bridge in remote-solo mode) is sent to the authoritative server here and the answer is written back.</summary>
public sealed class OnlineBridgeHost : IAsyncDisposable
{
    private readonly Func<GameLinkRequest,CancellationToken,Task<GameLinkReply>> invoke;
    // Both native world and IRC calls sever their shared memory bridge at 10 s.
    // Leave time for a normal refusal even if HTTP (25 s for headers) is stalled.
    internal static readonly TimeSpan DefaultChannelBudget=TimeSpan.FromSeconds(8);
    // The data bridge waits 30 s in total. The 25 s HTTP header timeout alone
    // does not cover a server that stalls midway through a successful response.
    internal static readonly TimeSpan DefaultDataBudget=TimeSpan.FromSeconds(28);
    private readonly TimeSpan channelBudget;
    private readonly TimeSpan dataBudget;
    private readonly NativeGameBridge world,data;   // the two channels every mode has
    private readonly NativeGameBridge? irc;
    private readonly OverlayRelay? overlay;
    /// <summary>The personal terminal's relay (overlay.bridge + overlay-events.bridge), when it was requested and could start.</summary>
    public OverlayRelay? Overlay => overlay;
    private readonly CancellationTokenSource shutdown=new();   // cancelled by DisposeAsync; every pump watches it
    private readonly Task[] pumps;   // one PumpAsync per bridge
    public OnlineBridgeHost(string directory,OnlineConnection connection,bool terminal=false,OverlayRelayOptions? terminalOptions=null)
        :this(directory,connection.InvokeAsync,connection.Lease?.Mode==GameServerCapabilities.RemoteSolo,
            terminal?solo=>new OverlayRelay(directory,new OnlineOverlayUpstream(connection),solo,terminalOptions):null){}
    /// <summary>Test seam: the bridges and pumps against any authoritative invoke (no server, no terminal unless a factory is given).</summary>
    internal OnlineBridgeHost(string directory,Func<GameLinkRequest,CancellationToken,Task<GameLinkReply>> invoke,bool solo,Func<bool,OverlayRelay>? terminal=null,
        TimeSpan? channelBudget=null,TimeSpan? dataBudget=null)
    {
        this.channelBudget=channelBudget??DefaultChannelBudget;
        this.dataBudget=dataBudget??DefaultDataBudget;
        this.invoke=invoke;Directory.CreateDirectory(directory);
        data=NativeGameBridge.Create(Path.Combine(directory,"data.bridge"),remoteSolo:solo);
        try{world=NativeGameBridge.Create(Path.Combine(directory,"world.bridge"),true,solo);}catch{data.Dispose();throw;}
        try { if(solo)irc=NativeGameBridge.Create(Path.Combine(directory,"irc.bridge"),world:true,remoteSolo:true); }
        catch {data.Dispose();world.Dispose();throw;}
        // The terminal relay is optional and isolated: if it cannot start, the game's own bridges still run unchanged.
        if(terminal is not null)
            try { overlay=terminal(solo); }
            catch(Exception error)   // any failure: the game runs without the terminal, never without its bridges
            { OfflineDiagnostics.Current?.Write("error","overlay.relay","start.failed","Terminal relay did not start; the game runs without it.",exception:error); }
        pumps=irc is null ? [Task.Run(()=>PumpAsync(data)),Task.Run(()=>PumpAsync(world))]
            : [Task.Run(()=>PumpAsync(data)),Task.Run(()=>PumpAsync(world)),Task.Run(()=>PumpAsync(irc))];
    }
    /// <summary>Short status of a server reply that does not fit the bridge's reply area (16 MiB data, 512 KiB world/irc).</summary>
    internal const string ReplyTooLarge="The server reply exceeds the game bridge bound.";
    // One channel: request after request, strictly in order, each answered exactly once. Nothing that happens to a single
    // request may end the loop (the game would wait on this channel for ever); only the shutdown or an unusable bridge does.
    private async Task PumpAsync(NativeGameBridge bridge) {
        var ending = shutdown.Token;
        try {
            while (!ending.IsCancellationRequested) {
                if (!bridge.TryRead(out var id, out var request)) {
                    await Task.Delay(1, ending).ConfigureAwait(false);
                    continue;
                }
                GameLinkReply reply;
                try {
                    // Do not retry a datagram batch or a state-changing data request.
                    // A world 503 makes the existing runtime reconnect with an empty probe.
                    using var budget=CancellationTokenSource.CreateLinkedTokenSource(ending);
                    budget.CancelAfter(ReferenceEquals(bridge,data)?dataBudget:channelBudget);
                    reply=await invoke(request!,budget.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ending.IsCancellationRequested) { return; }   // shutdown: not answered, not logged
                catch (OperationCanceledException failure) {
                    Report("warning","channel.timeout","No channel reply before the native bridge deadline.",failure,
                        new Dictionary<string,string?> { ["channel"]=ReferenceEquals(bridge,world)?"world":ReferenceEquals(bridge,irc)?"irc":"data" });
                    reply=new GameLinkReply(503,AppText.Get("OnlineBridgeHost.Text042"));
                }
                catch (GameServerException gone) when (gone.Status == 401 && ReferenceEquals(bridge, world)) {
                    // The server does not know the lease (closed, replaced, expired, or restarted without keeping leases). Only the game's tunnel
                    // hears the 401 itself: it ends at once instead of retrying (docs/LEASE-RESTART.md); every other failure stays a 503.
                    Report("warning", "request.lease-gone", "The server no longer knows this session; the game's tunnel is told so.", gone);
                    reply = new GameLinkReply(401, gone.Message);
                }
                catch (Exception failure) {
                    Report("error", "request.failed", "The server request failed. There is no local or official fallback; the game was told the server is unavailable.", failure);
                    reply = new GameLinkReply(503, AppText.Get("OnlineBridgeHost.Text042"));
                }
                Answer(bridge, id, reply);
            }
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested) { }
        catch (Exception failure) {
            Report("critical", "bridge.failed", "A game bridge became unusable; its request channel has stopped.", failure);
        }
    }

    // Writes the reply; one that does not fit the bridge's reply area is replaced by a short 502.
    private static void Answer(NativeGameBridge bridge, long id, GameLinkReply reply) {
        try { bridge.Reply(id, reply); }
        catch (InvalidDataException oversized) {
            Report("error", "reply.too-large", "The server reply does not fit the game bridge; a short error is sent to the game instead.", oversized,
                new Dictionary<string, string?> { ["status"] = reply.Status.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            try { bridge.Reply(id, new GameLinkReply(502, ReplyTooLarge)); }
            catch (InvalidDataException refused) {
                Report("error", "reply.failed", "Even the short error reply could not be written; this request stays unanswered.", refused);
            }
        }
    }

    // A diagnostic entry must never be the reason a pump stops, so a failing log is swallowed here.
    private static void Report(string level, string eventName, string message, Exception exception, IReadOnlyDictionary<string, string?>? fields = null) {
        try { OfflineDiagnostics.Current?.Write(level, "online.launcher", eventName, message, fields, exception); }
        catch (Exception) { }
    }
    public async ValueTask DisposeAsync(){if(overlay is not null)await overlay.DisposeAsync().ConfigureAwait(false);shutdown.Cancel();await Task.WhenAll(pumps).ConfigureAwait(false);data.Dispose();world.Dispose();irc?.Dispose();shutdown.Dispose();}
}
