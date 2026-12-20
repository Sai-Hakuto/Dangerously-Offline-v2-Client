using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DangerouslyOffline.Launcher.Host;

/// <summary>
/// The real desktop shortcut writer of the setup checklist (RELEASE-ONBOARDING-SPEC.md 4.6): an ASCII-named <c>.lnk</c> on the user's desktop,
/// written through the Windows Shell API (<c>IShellLinkW</c> + <c>IPersistFile</c>). Wired only in Program.cs, never in tests.
/// </summary>
public sealed class WindowsShortcutWriter(Func<string>? desktopFolder = null) : IShortcutWriter
{
    /// <summary>The folder the shortcut goes to: the user's desktop unless a test passes its own temp folder.</summary>
    private readonly Func<string> desktop = desktopFolder ?? (() => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    public string Create(string name, string target, string arguments, string workingDirectory, string description)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Desktop shortcuts are made on Windows only.");
        if (name.Length is 0 or > 32 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_'))
            throw new ArgumentException("A shortcut name of ASCII letters, digits, space, - or _ is required.");
        var folder = desktop();
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) throw new IOException("The desktop folder was not found.");
        var path = Path.Combine(folder, name + ".lnk");
        IShellLinkW link;
        try { link = (IShellLinkW)new ShellLink(); }
        catch (COMException error) { throw new IOException("Windows could not start the shortcut service (" + error.Message + ").", error); }
        try
        {
            link.SetPath(target);
            link.SetArguments(arguments);
            link.SetWorkingDirectory(workingDirectory);
            link.SetDescription(description.Length <= 200 ? description : description[..200]);
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(path, true);
        }
        catch (COMException error) { throw new IOException("Windows could not write the shortcut " + path + " (" + error.Message + ").", error); }
        catch (UnauthorizedAccessException error) { throw new IOException("No permission to write the shortcut " + path + ".", error); }
        finally { Marshal.FinalReleaseComObject(link); }
        return path;
    }

    /// <summary>Reads a shortcut back through the Shell API (target and arguments). Used by tests.</summary>
    internal static (string Target, string Arguments) Read(string path)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new System.Text.StringBuilder(1024); var arguments = new System.Text.StringBuilder(4096);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0x4 /* SLGP_RAWPATH */);
            link.GetArguments(arguments, arguments.Capacity);
            return (target.ToString(), arguments.ToString());
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int length, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int length, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
