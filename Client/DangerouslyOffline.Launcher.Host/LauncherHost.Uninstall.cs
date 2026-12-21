using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DangerouslyOffline.OnlineClient;

namespace DangerouslyOffline.Launcher.Host;

public sealed partial class LauncherHost
{
    private readonly object setupHandoff = new();
    private bool uninstallStarted;

    private void RequireLauncher()
    {
        if (uninstallStarted)
            throw new HostBusyException(UiText.Tr("Окно удаления уже открывается.", "The uninstall window is already opening."));
    }

    /// <summary>The request has no parameters. Setup owns component selection and explicit confirmation.</summary>
    public UpdateInstallReply OpenUninstall()
    {
        lock (setupHandoff)
        {
            RequireLauncher();
            if (!operation.Wait(0)) throw Locked();
            try
            {
                lock (sync) { if (Busy || session.Active) throw Locked(); }
                if (Updates.View().Phase is "checking" or "downloading" or "verifying" or "extracting" or "starting")
                    throw new HostBusyException(UiText.Tr("Дождитесь завершения обновления.", "Wait for the update to finish."));
                if (GameProbe.AnyGameRunning())
                    throw new HostBusyException(UiText.Tr("Сначала закройте игру.", "Close the game first."));
                if (options.SetupRunning?.Invoke() != false)
                    throw new HostBusyException(UiText.Tr("Закройте установщик EDO и попробуйте ещё раз.", "Close EDO Setup and try again."));
                if (options.StartProcess is null || !InstalledUninstaller.Open(options.PackageDirectory, options.StartProcess))
                    throw new HostBusyException(UiText.Tr("Не удалось открыть окно удаления. Лаунчер останется открыт.",
                        "Could not open the uninstall window. The launcher will stay open."));
                uninstallStarted = true;
                return new(true, UiText.Tr("Удаление нужно подтвердить в EDO Setup.", "Confirm removal in EDO Setup."));
            }
            catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException or JsonException or CryptographicException
                                          || e is InvalidOperationException and not HostBusyException)
            {
                throw new HostBusyException(UiText.Tr("Не удалось проверить установку EDO. Запустите последнюю версию EDO Setup для этой папки.",
                    "Could not verify the EDO installation. Run the latest EDO Setup for this folder."));
            }
            finally
            {
                // Keep Play and Check out until the window closes its own sidecar after the successful reply.
                if (!uninstallStarted) operation.Release();
            }
        }
    }
}

internal static class InstalledUninstaller
{
    private static HostBusyException Unsupported() => new(UiText.Tr(
        "Для удаления нужен EDO Setup с выбором компонентов. Завершите установку последней версией EDO Setup и повторите попытку.",
        "Component selection requires a newer EDO Setup. Finish installing with the latest EDO Setup and try again."));

    internal static bool Open(string packageDirectory, Func<ProcessStartInfo, bool> start)
    {
        // PackageDirectory is AppContext.BaseDirectory in the real host. Neither the profile nor a request may set it.
        if (!Path.IsPathFullyQualified(packageDirectory)) throw Unsupported();
        var package = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageDirectory));
        if (package.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(package)!).DriveType == DriveType.Network) throw Unsupported();
        CheckDirectory(new DirectoryInfo(package));
        if (UpdateService.RootOf(package) is not { } root || Path.GetDirectoryName(root) is null)
            throw new HostBusyException(UiText.Tr("Удаление из лаунчера доступно только для копии, установленной через EDO Setup.",
                "Uninstall from the launcher is available only for an installation made by EDO Setup."));
        var setup = Path.Combine(root, "Setup");
        CheckDirectory(new DirectoryInfo(setup));

        using var state = Read(setup, "setup-state.json", 64 * 1024);
        using var receipt = Read(setup, "launcher-install.json", 4 * 1024 * 1024);
        if (Text(state.RootElement, "format") != "edo-setup-state/1" || !Matches(Text(state.RootElement, "root"), root)
            || !Matches(Text(receipt.RootElement, "package"), package)
            || !state.RootElement.TryGetProperty("install", out var installation)
            || !Matches(Text(installation, "launcherPackage"), package)) throw Unsupported();

        // An older --uninstall entry could proceed without the new dialog. No marker or changed EXE means no handoff.
        using var marker = Read(setup, "uninstall-ui.json", 4096);
        var expected = Text(marker.RootElement, "sha256");
        if (Text(marker.RootElement, "format") != "edo-uninstall-ui/1" || expected is not { Length: 64 }) throw Unsupported();
        var exe = Path.Combine(setup, UpdateService.SetupExe);
        using var image = ReadFile(exe, 256 * 1024 * 1024);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(image)), expected, StringComparison.OrdinalIgnoreCase)) throw Unsupported();

        var command = new ProcessStartInfo(exe) { WorkingDirectory = setup, UseShellExecute = false };
        command.ArgumentList.Add("--uninstall");
        command.ArgumentList.Add("--root");
        command.ArgumentList.Add(root);
        return start(command);
    }

    private static bool Matches(string? value, string actual) => value is not null && Path.IsPathFullyQualified(value)
        && string.Equals(Path.TrimEndingDirectorySeparator(value), actual, StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CheckDirectory(DirectoryInfo directory)
    {
        // Check ancestors first so a junction is rejected before inspecting any child below it.
        if (directory.Parent is { } parent) CheckDirectory(parent);
        if ((directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
            throw Unsupported();
    }

    private static FileStream ReadFile(string path, int limit)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Unsupported();
        var stream = info.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 0 && stream.Length <= limit) return stream;
        stream.Dispose();
        throw Unsupported();
    }

    private static JsonDocument Read(string folder, string name, int limit)
    {
        using var stream = ReadFile(Path.Combine(folder, name), limit);
        return JsonDocument.Parse(stream);
    }
}
