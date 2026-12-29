using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

// The signed update channel U1 (docs/release/UPDATE-CHANNEL-SPEC.md): GET /api/update, POST /api/update/{check,download,install}, and
// the opt-in test channel (docs/release/TEST-CHANNEL-SPEC.md): POST /api/update/channel.
public sealed partial class LauncherHost
{
    private readonly UpdateService updates;
    /// <summary>The update channel of this launcher package (configuration from launcher-package.json; network and process start from
    /// <see cref="SidecarOptions"/>, null in tests).</summary>
    internal UpdateService Updates => updates;

    private UpdateService NewUpdates() => new(UpdateConfig.Read(options.PackageDirectory, out _), options.ProfilesDirectory, options.PackageDirectory,
        options.UpdateHttp, options.StartProcess, options.SetupRunning, clock, Append);

    public UpdateView UpdateState() => Updates.View();

    /// <summary>The start check (automatic: at most every 6 h, silent) or «Проверить обновления» (manual: errors shown).</summary>
    public async Task<UpdateView> CheckUpdateAsync(bool manual, CancellationToken cancellation)
    {
        var view = await Updates.CheckAsync(manual, cancellation);
        PublishState();
        return view;
    }

    /// <summary>The player ticks or unticks the test channel. Allowed while a game runs: it only changes what is offered.</summary>
    public async Task<UpdateView> SetTestChannelAsync(bool on, CancellationToken cancellation)
    {
        lock (setupHandoff) RequireLauncher();
        var view = await Updates.SetTestChannelAsync(on, cancellation);
        PublishState();
        return view;
    }

    public UpdateView DownloadUpdate()
    {
        lock (setupHandoff) { RequireLauncher(); return Updates.StartDownload(); }
    }

    /// <summary>
    /// Starts the downloaded bundle's EDO-Setup.exe. Refused while this launcher checks, starts or runs a game, and while any game runs on
    /// this computer: EDO Setup replaces the client the game runs from. The window closes the launcher after a started reply.
    /// </summary>
    public UpdateInstallReply InstallUpdate()
    {
        lock (setupHandoff) { RequireLauncher(); return StartUpdate(); }
    }

    private UpdateInstallReply StartUpdate()
    {
        lock (sync) { if (Busy) throw new HostBusyException(UiText.Tr("Сначала остановите игру или проверку: установщик обновит файлы, из которых она запущена.", "Stop the game or the check first: the installer updates the files it runs from.")); }
        if (GameProbe.AnyGameRunning())
            throw new HostBusyException(UiText.Tr("Игра запущена на этом компьютере. Закройте её, затем установите обновление.", "A game is running on this computer. Close it, then install the update."));
        return Updates.StartSetup();
    }

    /// <summary>At start: staged downloads of a build this launcher already runs are removed (in the background; never fails Open).</summary>
    private void CleanupUpdates() => _ = Task.Run(() => { try { Updates.CleanupStaging(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } });
}
