using DangerouslyOffline.Client;
using UiText = DangerouslyOffline.OnlineClient.UiText;

namespace DangerouslyOffline.Launcher;

public enum StepStatus { Pending, Active, Done, Failed, Skipped }
public sealed record LaunchStep(string Id, string Title, StepStatus Status, string Detail);

/// <summary>Outcome of Play (or Check). <see cref="Authenticated"/> = the server accepted the password (safe to remember it).</summary>
public sealed record LaunchFlowResult(bool Ok, bool Authenticated, string? Message, string? FailedStep, CommanderSummary? Summary);

/// <summary>The side effects of the launch flow, replaceable in tests.</summary>
public interface ILaunchBackend
{
    Task<LaunchCheck> CheckAsync(LaunchProfile profile, IProgress<LaunchCheckItem>? progress, CancellationToken cancellation);
    Task<SummaryResult> VerifyAsync(LaunchProfile profile, string password, CancellationToken cancellation);
    SeedResult Seed(LaunchProfile profile, string? accountId);
    Task StartAsync(LaunchProfile profile, string? password, LaunchCheck check, CancellationToken cancellation);
    Task<StartOutcome> WaitStartedAsync(CancellationToken cancellation);
}

public sealed class SessionLaunchBackend(LauncherSession session, IRemoteServer server, string seedRoot) : ILaunchBackend
{
    public Task<LaunchCheck> CheckAsync(LaunchProfile profile, IProgress<LaunchCheckItem>? progress, CancellationToken cancellation)
        => LauncherSession.CheckForLaunchAsync(profile, cancellation, progress);
    public Task<SummaryResult> VerifyAsync(LaunchProfile profile, string password, CancellationToken cancellation)
        => server.SummaryAsync(profile.RemoteSolo!, password, cancellation);
    public SeedResult Seed(LaunchProfile profile, string? accountId)
    {
        var result = GameSettingsSeed.Run(seedRoot, profile.GameExecutable, profile.RemoteSolo!.CertificateSha256, accountId,
            profile.SettingsSourceExecutable, GameSettingsSeed.LocalGameOptions);
        session.ResolveTerminalAccent(seedRoot, profile, accountId);   // after the seed: a first launch reads the files it just got
        return result;
    }
    public Task StartAsync(LaunchProfile profile, string? password, LaunchCheck check, CancellationToken cancellation)
        => session.StartAsync(profile, password, check, cancellation);
    public Task<StartOutcome> WaitStartedAsync(CancellationToken cancellation) => session.WaitStartedAsync(cancellation);
}

/// <summary>
/// Play without a prior Check: files and server → password → game settings → game. Each step reports its state; the first failure
/// stops the flow with a plain Russian message and the later steps are skipped. Check only = the first step.
/// </summary>
public sealed class LaunchFlow(ILaunchBackend backend)
{
    public const string Checks = "checks", Password = "password", Settings = "settings", Game = "game";

    public static LaunchStep[] Pending(bool remote) =>
    [
        new(Checks, remote ? UiText.Tr("Файлы сборки и сервер", "Build files and server") : UiText.Tr("Файлы, данные и сохранение", "Files, data and save"), StepStatus.Pending, UiText.Tr("Ожидание", "Waiting")),
        new(Password, UiText.Tr("Пароль", "Password"), remote ? StepStatus.Pending : StepStatus.Skipped, remote ? UiText.Tr("Ожидание", "Waiting") : UiText.Tr("Не нужен для офлайн-профиля", "Not needed for an offline profile")),
        new(Settings, UiText.Tr("Настройки игры", "Game settings"), remote ? StepStatus.Pending : StepStatus.Skipped, remote ? UiText.Tr("Ожидание", "Waiting") : UiText.Tr("Не нужно", "Not needed")),
        new(Game, UiText.Tr("Запуск игры", "Game start"), StepStatus.Pending, UiText.Tr("Ожидание", "Waiting"))
    ];

    public async Task<LaunchFlowResult> RunAsync(LaunchProfile profile, string? password, bool checkOnly, string? cachedAccountId,
        IProgress<LaunchStep>? steps = null, IProgress<LaunchCheckItem>? checks = null, CancellationToken cancellation = default)
    {
        var remote = profile.RemoteSolo is not null;
        var state = Pending(remote);
        void Set(string id, StepStatus status, string detail)
        {
            var index = Array.FindIndex(state, s => s.Id == id);
            state[index] = state[index] with { Status = status, Detail = detail };
            steps?.Report(state[index]);
        }
        LaunchFlowResult Fail(string id, string message, bool authenticated = false, CommanderSummary? summary = null)
        {
            Set(id, StepStatus.Failed, message);
            foreach (var later in state.SkipWhile(s => s.Id != id).Skip(1).Where(s => s.Status == StepStatus.Pending).ToArray()) Set(later.Id, StepStatus.Skipped, UiText.Tr("Пропущено", "Skipped"));
            return new(false, authenticated, message, id, summary);
        }
        if (!checkOnly && remote && string.IsNullOrEmpty(password))
        {
            Set(Checks, StepStatus.Skipped, UiText.Tr("Не начата", "Not started"));
            return Fail(Password, UiText.Tr("Введите пароль", "Enter the password"));
        }

        Set(Checks, StepStatus.Active, UiText.Tr("Проверяем…", "Checking…"));
        var check = await backend.CheckAsync(profile, checks, cancellation);
        foreach (var item in check.Checks) checks?.Report(item); // final states, including "skipped" after a failure
        if (!check.Ready)
        {
            var failed = check.Checks.FirstOrDefault(c => c.Status == LaunchCheckState.Failed);
            return Fail(Checks, Explain(failed, check));
        }
        Set(Checks, StepStatus.Done, remote ? UiText.Tr("Сборка цела, сервер на связи", "Build intact, server reachable") : UiText.Tr("Всё на месте", "Everything is in place"));
        if (checkOnly)
        {
            foreach (var id in new[] { Password, Settings, Game }) if (state.Single(s => s.Id == id).Status == StepStatus.Pending) Set(id, StepStatus.Skipped, UiText.Tr("Только проверка", "Check only"));
            return new(true, false, UiText.Tr("Проверка пройдена", "Check passed"), null, null);
        }

        var authenticated = false; CommanderSummary? summary = null; var accountId = cachedAccountId;
        if (remote)
        {
            Set(Password, StepStatus.Active, UiText.Tr("Проверяем пароль на сервере…", "Checking the password on the server…"));
            var verified = await backend.VerifyAsync(profile, password!, cancellation);
            if (verified is { Status: SummaryStatus.Throttled, RetryAfterSeconds: <= 2 })
            {
                await Task.Delay(TimeSpan.FromSeconds((verified.RetryAfterSeconds ?? 1) + 0.3), cancellation);
                verified = await backend.VerifyAsync(profile, password!, cancellation);
            }
            switch (verified.Status)
            {
                case SummaryStatus.Ok:
                    authenticated = true; summary = verified.Summary; accountId = summary?.AccountId ?? accountId;
                    Set(Password, StepStatus.Done, UiText.Tr("Пароль принят", "Password accepted")); break;
                case SummaryStatus.Unsupported:
                case SummaryStatus.Unreachable:
                    // Step 1 already reached this server (capabilities), so a failed summary call means a server without the route
                    // (an old deploy may reset or drop the request): the bootstrapper's own login checks the password.
                    Set(Password, StepStatus.Done, UiText.Tr("Сервер проверит пароль при входе в игру", "The server will check the password when you enter the game")); break;
                default:
                    return Fail(Password, verified.Message ?? UiText.Tr("Сервер не принял пароль", "The server rejected the password"));
            }
            cancellation.ThrowIfCancellationRequested();
            Set(Settings, StepStatus.Active, UiText.Tr("Переносим настройки…", "Copying settings…"));
            var seed = backend.Seed(profile, accountId);
            Set(Settings, StepStatus.Done, seed.Detail); // a failed carry-over never blocks the game
        }

        cancellation.ThrowIfCancellationRequested();
        Set(Game, StepStatus.Active, remote ? UiText.Tr("Вход на сервер и запуск игры…", "Signing in to the server and starting the game…") : UiText.Tr("Запуск игры…", "Starting the game…"));
        try { await backend.StartAsync(profile, password, check, cancellation); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return Fail(Game, error.Message, authenticated, summary); }
        var outcome = await backend.WaitStartedAsync(cancellation);
        if (outcome.Started)
        {
            Set(Game, StepStatus.Done, UiText.Tr("Игра запущена", "Game started"));
            return new(true, remote, null, null, summary);
        }
        if (IsAuthFailure(outcome.Error)) return Fail(Game, UiText.Tr("Неверная почта или пароль", "Wrong e-mail or password"), false, summary);
        return Fail(Game, outcome.Error is { Length: > 0 } reason ? UiText.Tr("Загрузчик остановился: {0}", "The bootstrapper stopped: {0}", reason)
            : UiText.Tr("Загрузчик завершился с кодом {0} до запуска игры", "The bootstrapper exited with code {0} before the game started", outcome.ExitCode), authenticated, summary);
    }

    /// <summary>
    /// The server's "wrong credentials" texts in every language it ships (the bootstrapper prints the server's error to stderr and
    /// exits 1). Compared exactly, after trimming.
    /// </summary>
    public static bool IsAuthFailure(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        var text = line.Trim();
        foreach (var language in new[] { "en-US", "zh-CN" })
        {
            var catalog = AppText.Catalog(language);
            foreach (var key in new[] { "OfflineWorkspace.Text385", "OnlineGameHost.Text438" })
                if (catalog.TryGetValue(key, out var value) && string.Equals(value.Trim(), text, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>The most common English core texts in Russian; anything else is kept as it is.</summary>
    public static string Russian(string text) => text
        .Replace("Path does not exist: ", "путь не найден: ", StringComparison.Ordinal)
        .Replace("Use an absolute local path.", "укажите полный локальный путь", StringComparison.Ordinal)
        .Replace("SHA-256 mismatch: ", "хеш не совпадает: ", StringComparison.Ordinal)
        .Replace("Missing SHA-256 pin: ", "нет хеша в манифесте: ", StringComparison.Ordinal)
        .Replace("Build targets a different game image.", "сборка сделана для другой версии игры", StringComparison.Ordinal)
        .Replace("Reparse paths are not supported: ", "ссылки и точки соединения не поддерживаются: ", StringComparison.Ordinal)
        .Replace("Profile name is required (maximum 80 characters).", "нужно имя профиля (до 80 символов)", StringComparison.Ordinal)
        .Replace("Unsupported launcher build manifest.", "неподдерживаемый манифест сборки", StringComparison.Ordinal)
        .Replace("Build: ", "Сборка: ", StringComparison.Ordinal).Replace("Game: ", "Игра: ", StringComparison.Ordinal);

    /// <summary>A plain message (<see cref="UiText"/> language) for a failed preflight item; the core's original detail is kept after a dash for diagnosis
    /// (its common texts in Russian when the process language is Russian).</summary>
    public static string Explain(LaunchCheckItem? failed, LaunchCheck check)
    {
        var detail = failed?.Detail ?? string.Join("; ", check.Errors);
        // The save gate's own text already says what to do (install the official game and create a character, or point to the folder).
        if (failed?.Id == LaunchCheckItem.PilotSave && !string.IsNullOrWhiteSpace(detail)) return detail;
        if (detail.StartsWith(LaunchBuild.NoClientText, StringComparison.Ordinal)) return detail;   // says what to pick, no prefix needed
        if (UiText.IsRussian) detail = Russian(detail);
        var prefix = failed?.Id switch
        {
            "identity" => UiText.Tr("Проверьте имя профиля, почту и адрес сервера", "Check the profile name, e-mail and server address"),
            "policy" => UiText.Tr("Недопустимый режим инженеров", "Invalid engineer mode"),
            "paths" => UiText.Tr("Не найдена папка сборки или файл игры", "Build folder or game file not found"),
            "staging" => UiText.Tr("Данные должны лежать внутри рабочей папки", "Data must be inside the workspace"),
            "game" => UiText.Tr("Версия игры не подходит к этой сборке", "The game version does not match this build"),
            "artifacts" => UiText.Tr("Файлы сборки повреждены или изменены", "Build files are damaged or modified"),
            "account" => UiText.Tr("Аккаунт не найден или без сохранения", "Account not found or has no save"),
            "hot" => UiText.Tr("Модуль рабочей папки не совпадает со сборкой", "The workspace module does not match the build"),
            "data" => UiText.Tr("Набор данных не читается", "A data set cannot be read"),
            "pins" => UiText.Tr("Закреплённые системы не прошли проверку", "Pinned systems failed the check"),
            "contract" => UiText.Tr("Загрузчик или сервер не готов", "The bootstrapper or the server is not ready"),
            _ => UiText.Tr("Проверка не пройдена", "Check failed")
        };
        return string.IsNullOrWhiteSpace(detail) ? prefix : prefix + " — " + detail;
    }
}
