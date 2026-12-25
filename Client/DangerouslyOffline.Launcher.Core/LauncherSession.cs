using System.Diagnostics;
using System.Text.Json;
using DangerouslyOffline.Client;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

public sealed class LauncherSession
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IGameInstanceProbe probe;
    private Process? process;
    private Task completion = Task.CompletedTask;
    private bool stopRequested;
    public bool Active => process is not null;
    public int? LastExitCode { get; private set; }
    /// <summary>Last stderr line of the current or last owner (the bootstrapper writes its fatal error there before exit 1).</summary>
    public string? LastErrorLine { get; private set; }
    /// <summary>True once the owner printed its "session started" line (contains <c>PID=</c>), i.e. after server login and game creation.</summary>
    public bool GameStarted { get; private set; }
    public event Action<string>? Output;
    /// <summary>The same lines as <see cref="Output"/>, with the stream they came from.</summary>
    public event Action<SessionLine>? Line;
    public event Action<int>? Exited;
    /// <summary>The same exit with the owner's number (<see cref="Runs"/>) and whether that owner had reported the started game, both read before
    /// the session is free for the next start (a Play right after the exit must not lend its numbers to this one).</summary>
    public event Action<OwnerExit>? Finished;
    /// <summary>How many owners this session started; the current (or last) one is this number.</summary>
    public int Runs { get; private set; }
    private TaskCompletionSource<StartOutcome> started = NewStarted();
    private static TaskCompletionSource<StartOutcome> NewStarted() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LauncherSession(IGameInstanceProbe? probe = null) => this.probe = probe ?? new SystemGameInstanceProbe();

    /// <summary>The personal terminal for the next start (set by the host); used only for a remote-solo profile whose verified build
    /// advertises it. Null: the historical arguments exactly.</summary>
    public TerminalLaunch? Terminal { get; set; }
    /// <summary>True when the last start actually passed the terminal (the verified build advertised it).</summary>
    public bool TerminalPassed { get; private set; }
    /// <summary>True when the last start passed the terminal to a bootstrapper below contract level 3: its settings report carries no accent or window state.</summary>
    public bool TerminalAccentDropped { get; private set; }

    public static ProcessStartInfo StartInfo(LaunchProfile profile, LaunchBuild build, TerminalLaunch? terminal = null)
    {
        var info = new ProcessStartInfo(LaunchBuild.Resolve(profile.BuildDirectory, build.Bootstrapper.File))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = profile.BuildDirectory
        };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("EDO_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(name);
        foreach (var (name, value) in profile.Environment)
            if (profile.RemoteSolo is null || OfflineLaunchEnvironment.RemoteClientSetting(name)) info.Environment[name] = value;
        info.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        info.ArgumentList.Add("--launch");
        var modeArgs = profile.RemoteSolo is not null ? new[] {"--remote-solo-stdin","true"}
            : new[] {"--workspace",profile.Workspace,"--account",profile.Account,"--telemetry-bridge",profile.Telemetry ? "true" : "false"};
        foreach (var arg in modeArgs.Concat(new[] {"--game",profile.GameExecutable,"--runtime",
            LaunchBuild.Resolve(profile.BuildDirectory,build.Runtime.File),"--launcher-stdin","true"})) info.ArgumentList.Add(arg);
        // Only when chosen, so a default profile keeps the exact historical arguments.
        if (!string.IsNullOrEmpty(profile.GameLanguage))
        {
            if (!GameLanguage.IsValid(profile.GameLanguage)) throw new InvalidDataException("Unsupported game language.");
            info.ArgumentList.Add("--game-language"); info.ArgumentList.Add(profile.GameLanguage);
        }
        if (terminal is not null && profile.RemoteSolo is not null)
        {
            info.ArgumentList.Add("--reshade-ui"); info.ArgumentList.Add(terminal.AddOnDirectory);
            info.ArgumentList.Add("--terminal-settings"); info.ArgumentList.Add(terminal.Settings.ToArgument());
        }
        return info;
    }

    /// <summary>What the launcher passes for this build: an older bootstrapper refuses an unknown setting, so it gets exactly the argument it knows
    /// (level 4: no Latvian, an lv choice follows the game; level 3: no language, the terminal follows the game; level 2: no accent or window keys,
    /// palette folded to amber or ice; level 1: the default key as well).</summary>
    public static TerminalLaunch ForBuild(TerminalLaunch terminal, bool hotkeySupported, bool accentSupported = false, bool languageSupported = false, bool latvianSupported = false)
    {
        var settings = terminal.Settings;
        if (!languageSupported || (!latvianSupported && settings.UiLanguage == "lv")) settings = settings with { UiLanguage = "" };
        if (!hotkeySupported) settings = settings with { Hotkey = DangerouslyOffline.OnlineClient.TerminalHotkey.Default };
        if (!accentSupported) settings = settings with { Palette = settings.Palette is 0 or 1 ? settings.Palette : 0, CustomAccent = "", GameAccent = "", Fullscreen = false, Minimised = false };
        return terminal with { Settings = settings };
    }

    /// <summary>The launch's HUD accent, read from the profile's own game settings. Called after the settings step, so a first launch sees the files it just seeded.</summary>
    public void ResolveTerminalAccent(string seedRoot, LaunchProfile profile, string? accountId)
    {
        if (Terminal is null || profile.RemoteSolo is not { } remote) return;
        Terminal = Terminal with { Settings = Terminal.Settings with { GameAccent = GameSettingsSeed.HudAccentFor(seedRoot, profile.GameExecutable, remote.CertificateSha256, accountId) } };
    }

    /// <returns>The personal terminal level a remote-solo bootstrapper advertises ("terminal":1, 2 = a chosen key, 3 = accent and window settings, 4 = the interface language, 5 = also Latvian); 0 without it.</returns>
    public static async Task<int> VerifyContractAsync(LaunchProfile profile, LaunchBuild build, CancellationToken cancellation = default)
    {
        var info = StartInfo(profile, build); info.ArgumentList.Clear();
        if (profile.RemoteSolo is null) info.ArgumentList.Add("--launcher-contract");
        else
        {
            info.ArgumentList.Add("--remote-solo-contract");
            info.ArgumentList.Add(LaunchBuild.Resolve(profile.BuildDirectory,build.Runtime.File));
        }
        using var child = Process.Start(info) ?? throw new IOException("Could not start bootstrapper contract check.");
        child.StandardInput.Close();
        var output = child.StandardOutput.ReadToEndAsync(cancellation);
        var error = child.StandardError.ReadToEndAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await child.WaitForExitAsync(timeout.Token);
        if (child.ExitCode != 0) throw new InvalidDataException("Bootstrapper contract check failed: " + await error);
        var text = await output;
        if (text.Length > 8192) throw new InvalidDataException("Bootstrapper contract response exceeds its limit.");
        using var doc = JsonDocument.Parse(text); var root = doc.RootElement;
        if (profile.RemoteSolo is {} remote)
        {
            if (root.GetProperty("schema").GetInt32()!=2 || root.GetProperty("bridge").GetInt32()!=3
                || root.GetProperty("credentialLine").GetInt32()!=1 || !root.GetProperty("gracefulStdin").GetBoolean())
                throw new InvalidDataException(UiText.Tr("Файлы клиента в папке этого профиля устарели. Обновите лаунчер или выберите папку «client» внутри его папки.",
                    "The client files in this profile's folder are out of date. Update the launcher, or choose the “client” folder inside the launcher folder."));
            var terminal = root.TryGetProperty("terminal", out var feature) && feature.ValueKind == JsonValueKind.Number ? Math.Max(0, feature.GetInt32()) : 0;
            await using var connection = remote.Connect();
            await connection.PreflightRemoteSoloAsync(cancellation);
            return terminal;
        }
        if (root.GetProperty("schema").GetInt32() != 1 || !root.GetProperty("offlineOnly").GetBoolean() || !root.GetProperty("gracefulStdin").GetBoolean()
            || root.GetProperty("environment").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Bootstrapper does not support the required offline launcher contract.");
        return 0;
    }

    /// <summary>
    /// Dry-run save check through the bootstrapper (<c>--save-check</c>, which reads and validates the workspace state without writing):
    /// a short note for the check detail, or an <see cref="InvalidDataException"/> when the save would be refused at launch. Returns null
    /// when the build's bootstrapper predates the check (it rejects the argument); the launch itself still validates the save.
    /// </summary>
    public static async Task<string?> VerifySaveAsync(LaunchProfile profile, LaunchBuild build, CancellationToken cancellation = default)
    {
        var info = StartInfo(profile, build); info.ArgumentList.Clear();
        info.ArgumentList.Add("--save-check"); info.ArgumentList.Add("--workspace"); info.ArgumentList.Add(profile.Workspace);
        using var child = Process.Start(info) ?? throw new IOException("Could not start the bootstrapper save check.");
        child.StandardInput.Close();
        var output = child.StandardOutput.ReadToEndAsync(cancellation);
        var error = child.StandardError.ReadToEndAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } throw; }
        _ = await error;
        if (child.ExitCode != 0) return null;
        var text = await output;
        if (text.Length > 64 * 1024) throw new InvalidDataException("Bootstrapper save check response exceeds its limit.");
        using var doc = JsonDocument.Parse(text); var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("saveCheck", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1) return null;
        if (root.GetProperty("error") is { ValueKind: JsonValueKind.String } refusal)
            throw new InvalidDataException(UiText.Tr("Сохранение повреждено, запуск будет отклонён: {0}", "The save is damaged; the launch will be refused: {0}", refusal.GetString()));
        var repairs = root.GetProperty("repairs").EnumerateArray().Select(value => value.GetString()).ToArray();
        return repairs.Length == 0 ? UiText.Tr("сохранение в порядке", "the save is fine")
            : UiText.Tr("сохранение будет исправлено при запуске (копия рядом): {0}", "the save will be repaired at launch (a copy is kept next to it): {0}", string.Join("; ", repairs));
    }

    public static async Task<LaunchCheck> CheckForLaunchAsync(LaunchProfile profile, CancellationToken cancellation = default, IProgress<LaunchCheckItem>? progress = null)
    {
        var check = await new LaunchVerifier().CheckAsync(profile, cancellation, progress);
        if (!check.Ready) return check;
        var item = check.Checks.Single(x => x.Id == "contract") with { Status = LaunchCheckState.Checking, Detail = UiText.Tr("Проверка…", "Checking…") };
        progress?.Report(item);
        try
        {
            var terminalLevel = await VerifyContractAsync(profile, check.Build!, cancellation);
            check = check with { TerminalSupported = terminalLevel >= 1, TerminalHotkeySupported = terminalLevel >= 2, TerminalAccentSupported = terminalLevel >= 3, TerminalLanguageSupported = terminalLevel >= 4, TerminalLatvianSupported = terminalLevel >= 5 };
            // Local profiles: the saved state is validated before launch. A remote-solo save lives on the server, which validates and
            // repairs it when it starts (its startup log names every repair) and does not start on an unrecoverable save.
            var save = profile.RemoteSolo is null ? await VerifySaveAsync(profile, check.Build!, cancellation) : null;
            item = item with { Status = LaunchCheckState.Passed, Detail = UiText.Tr("Настройки и штатная остановка поддерживаются", "Settings and graceful stop are supported") + (save is null ? "" : "; " + save) };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException or HttpRequestException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            item = item with { Status = LaunchCheckState.Failed, Detail = e is HttpRequestException or OperationCanceledException ? UiText.Tr("сервер: ", "server: ") + RemoteServerClient.Explain(e) : e.Message };
            check = check with { Errors = [..check.Errors, e.Message] };
        }
        progress?.Report(item);
        return check with { Checks = check.Checks.Select(x => x.Id == "contract" ? item : x).ToArray() };
    }

    /// <summary>The exact client build of the profile's game image (334925 or 337337), or null when the file cannot be read or is not a
    /// recognized build. The server gates a remote-solo connect on this value; the bootstrapper verifies the same image again.</summary>
    private static int? VerifiedNativeBuild(LaunchProfile profile)
    {
        try
        {
            using var stream = File.OpenRead(profile.GameExecutable);
            var build = NativeClientBuild.TryFromHash(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)));
            return build is null ? null : (int)build.Version;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public Task StartAsync(LaunchProfile profile, CancellationToken cancellation = default) => StartAsync(profile,null,cancellation);
    public Task StartAsync(LaunchProfile profile, string? password, CancellationToken cancellation) => StartAsync(profile, password, null, cancellation);

    /// <summary>
    /// Starts the owner. <paramref name="verified"/> is a ready check of this same profile made just before (the launch flow's first
    /// step); it avoids hashing every file twice. Without it the full check runs here, as before.
    /// </summary>
    public async Task StartAsync(LaunchProfile profile, string? password, LaunchCheck? verified, CancellationToken cancellation)
    {
        var firstLine = profile.RemoteSolo is {} remote
            ? new DangerouslyOffline.OnlineClient.RemoteSoloLogin { Profile=remote, Password=password ?? "", ModSetId=profile.ServerModSetId,
                NativeBuild=VerifiedNativeBuild(profile) }.Encode() : null;
        await gate.WaitAsync(cancellation);
        try
        {
            if (Active) throw new InvalidOperationException("This launcher already owns a running session.");
            var check = verified is { Ready: true } ? verified : await CheckForLaunchAsync(profile, cancellation);
            if (!check.Ready) throw new InvalidDataException(string.Join(Environment.NewLine, check.Errors));
            // The save gate again, right before the game starts: a check passed earlier (or handed in by a caller) never stands in for it.
            if (!PilotSaves.DeveloperOverride() && await PilotSaves.ScanAsync(profile, null, cancellation) is { Found: false } missing)
                throw new InvalidDataException(missing.Describe());
            if (GameInstanceGuard.Refusal(profile, probe) is { } refusal) throw new InvalidOperationException(refusal);
            cancellation.ThrowIfCancellationRequested();
            foreach (var ignored in profile.IgnoredTestOptIns) { var note = UiText.Tr("Настройка профиля пропущена: {0}", "Profile setting skipped: {0}", ignored); Output?.Invoke(note); Line?.Invoke(new(note, false)); }
            TerminalPassed = check.TerminalSupported && Terminal is not null && profile.RemoteSolo is not null;
            TerminalAccentDropped = TerminalPassed && !check.TerminalAccentSupported;
            StartChild(StartInfo(profile, check.Build!, TerminalPassed ? ForBuild(Terminal!, check.TerminalHotkeySupported, check.TerminalAccentSupported, check.TerminalLanguageSupported, check.TerminalLatvianSupported) : null));
            if (firstLine is not null)
            {
                try { await process!.StandardInput.WriteLineAsync(firstLine); await process.StandardInput.FlushAsync(); }
                catch { process!.StandardInput.Close(); throw; }
            }
        }
        finally { gate.Release(); }
    }

    private void StartChild(ProcessStartInfo info)
    {
        var child = new Process { StartInfo = info, EnableRaisingEvents = true };
        try { if (!child.Start()) throw new IOException("Could not start the owned offline bootstrapper."); }
        catch { child.Dispose(); throw; }
        process = child;
        LastExitCode = null;
        LastErrorLine = null;
        GameStarted = false;
        started = NewStarted();
        stopRequested = false;
        Runs++;
        completion = ObserveAsync(child, Runs);
    }

    /// <summary>
    /// Waits until the owner reports the started game (stdout line with <c>PID=</c>) or exits first. An exit before that line is a
    /// failed start (wrong password, busy account, refused save...) whose reason is <see cref="StartOutcome.Error"/>.
    /// </summary>
    public Task<StartOutcome> WaitStartedAsync(CancellationToken cancellation = default) => started.Task.WaitAsync(cancellation);

    /// <summary>The owner's "session started" line. Not localized: <c>PID=</c> follows a localized text and a comma in every build.</summary>
    public static bool IsStartedLine(string line) => line.Contains("PID=", StringComparison.Ordinal);

    // The no-game fixture exercises the same process/stream/cleanup lifetime after preflight.
    internal async Task StartFixtureAsync(ProcessStartInfo info)
    {
        await gate.WaitAsync();
        try { if (Active) throw new InvalidOperationException("Session is already active."); StartChild(info); }
        finally { gate.Release(); }
    }

    private async Task ObserveAsync(Process child, int run)
    {
        var signal = started;
        async Task Drain(StreamReader reader, bool error)
        {
            while (await reader.ReadLineAsync() is { } raw)
            {
                var line = raw.Length <= 2048 ? raw : raw[..2048];
                if (error) { if (line.Trim().Length > 0) LastErrorLine = line; }
                else if (!GameStarted && IsStartedLine(line)) { GameStarted = true; signal.TrySetResult(new(true, null, null)); }
                Output?.Invoke(line); Line?.Invoke(new(line, error));
            }
        }
        var streams = Task.WhenAll(Drain(child.StandardOutput, false), Drain(child.StandardError, true));
        var code = -1;
        bool gameStarted = false, stopped = false;
        try { await child.WaitForExitAsync(); code = child.ExitCode; LastExitCode = code; await streams; }
        finally
        {
            await gate.WaitAsync();
            gameStarted = GameStarted; stopped = stopRequested;
            try { process = null; child.Dispose(); }
            finally { gate.Release(); }
            signal.TrySetResult(new(false, code, LastErrorLine));
        }
        Finished?.Invoke(new(run, code, gameStarted, stopped));   // first: a host's verdict is then in the state that Exited publishes
        Exited?.Invoke(code);
    }

    public async Task StopAsync()
    {
        Task wait;
        await gate.WaitAsync();
        try
        {
            if (process is null)
            {
                if (LastExitCode is not null and not 0) throw new InvalidOperationException("Owner exited with code " + LastExitCode + "; cleanup is not confirmed.");
                return;
            }
            if (!stopRequested)
            {
                stopRequested = true;
                try { await process.StandardInput.WriteLineAsync("stop"); await process.StandardInput.FlushAsync(); process.StandardInput.Close(); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { /* Still await the owner's cleanup. */ }
            }
            wait = completion;
        }
        finally { gate.Release(); }
        await wait; // Never kill the owner: its normal disposal restores the installation leases.
        if (LastExitCode is not null and not 0) throw new InvalidOperationException("Owner exited with code " + LastExitCode + "; cleanup is not confirmed.");
    }
}

/// <summary>One owner output line and its stream.</summary>
public sealed record SessionLine(string Text, bool Error);
/// <summary>An owner's exit: its number (<see cref="LauncherSession.Runs"/>), its exit code, whether it had reported the started game, and whether a Stop was requested.</summary>
public sealed record OwnerExit(int Run, int Code, bool GameStarted, bool StopRequested);
/// <summary>How a start ended: the game started, or the owner exited first (code, last stderr line).</summary>
public sealed record StartOutcome(bool Started, int? ExitCode, string? Error);
