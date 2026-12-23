using System.Text;
using System.Text.RegularExpressions;

namespace DangerouslyOffline.Launcher;

/// <summary>
/// The player's own ReShade next to the game exe, which breaks the F10 terminal (player report 2026-12-23, reproduced with ReShade 6.8.0):
/// its DLL (dxgi.dll, d3d11.dll, ...) loads first, then the terminal's ReShade refuses to load and the launch stops; and a ReShade.ini with
/// [INSTALL] BasePath wins over RESHADE_BASE_PATH_OVERRIDE, so the terminal's ReShade looks for the add-on in the game folder (not there)
/// and cannot save its settings (the game may only read that folder). EDO Setup no longer copies these files (game_copy.py); this handles
/// the copies made before.
/// </summary>
public static partial class PlayerReShade
{
    public const string Suffix = ".edo-off";
    private const string IniFile = "ReShade.ini";
    private const long DllLimit = 64 * 1024 * 1024;

    // The version resource of every ReShade DLL, whatever its file name: ProductName = "ReShade" (UTF-16).
    [GeneratedRegex(@"P\0r\0o\0d\0u\0c\0t\0N\0a\0m\0e\0(?:\0\0){1,3}R\0e\0S\0h\0a\0d\0e\0\0\0", RegexOptions.CultureInvariant)]
    private static partial Regex Product();

    /// <summary>The names of the files in <paramref name="gameFolder"/> that would break the terminal. A file that cannot be read is not listed.</summary>
    public static IReadOnlyList<string> Find(string gameFolder)
    {
        try
        {
            return new DirectoryInfo(gameFolder).EnumerateFiles().Where(Breaks).Select(file => file.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    private static bool Breaks(FileInfo file)
    {
        try
        {
            if (file.Name.Equals(IniFile, StringComparison.OrdinalIgnoreCase)) return file.Length < 1024 * 1024 && MovesTheBaseFolder(File.ReadAllLines(file.FullName));
            return file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && file.Length <= DllLimit
                && Product().IsMatch(Encoding.Latin1.GetString(File.ReadAllBytes(file.FullName)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool MovesTheBaseFolder(IEnumerable<string> lines)
    {
        var install = false;
        foreach (var line in lines.Select(text => text.Trim()))
        {
            if (line.StartsWith('[')) install = line.Equals("[INSTALL]", StringComparison.OrdinalIgnoreCase);
            else if (install && line.Split('=', 2) is [var key, var value] && key.Trim().Equals("BasePath", StringComparison.OrdinalIgnoreCase) && value.Trim().Length > 0) return true;
        }
        return false;
    }

    /// <summary>Renames the files to <c>name.edo-off</c> (a number is added when that name is taken). Nothing is deleted. Throws when a file cannot be renamed.</summary>
    public static void SetAside(string gameFolder, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var target = Path.Combine(gameFolder, name + Suffix);
            for (var number = 2; File.Exists(target); number++) target = Path.Combine(gameFolder, name + Suffix + number);
            File.Move(Path.Combine(gameFolder, name), target);
        }
    }
}
