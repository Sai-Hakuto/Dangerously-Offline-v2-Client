using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// The terminal's «Как в игре» accent: the player's GUIColour matrix (GraphicsConfigurationOverride.xml) applied to the standard orange
/// HUD colour and clamped for readability. The matrix convention is the one of the community HUD editor at arkku.com/elite/hud_editor
/// (its updateMatrix(): each Matrix tag says where that INPUT channel goes), so
/// out.R = in.R·MatrixRed[0] + in.G·MatrixGreen[0] + in.B·MatrixBlue[0], and likewise [1] for G and [2] for B. The base orange is #FF8000,
/// the game-matching default of EDMarketConnector's theme.py (dark_text). The file is writable by the game, so it is read defensively.
/// </summary>
public static class HudAccent
{
    public const string Amber = "FFA31F";               // the terminal's default accent, also the fallback
    public static readonly double[] BaseOrange = [1.0, 128 / 255.0, 0.0];
    private const double ContrastFloor = 4.5;
    private const int MaximumBytes = 4 * 1024 * 1024;   // the limit the launcher already uses for one settings file
    private static readonly double[] Panel = [.018, .032, .037];   // the terminal's window background (accent.cpp panel_background)
    public const string OptionsFile = "GraphicsConfigurationOverride.xml";
    private static readonly string OptionsDirectory = Path.Combine("LocalAppData", "Frontier Developments", "Elite Dangerous", "Options", "Graphics");

    /// <summary>The matrix as the three tag rows (MatrixRed, MatrixGreen, MatrixBlue), or null when the text is not a usable GUIColour block.</summary>
    public static double[][]? ParseMatrix(string xml)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumBytes };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var root = XDocument.Load(reader).Root;
            var block = root?.Element("GUIColour")?.Element("Default");
            if (block is null) return null;
            var rows = new[] { "MatrixRed", "MatrixGreen", "MatrixBlue" }.Select(tag => Row(block.Element(tag)?.Value)).ToArray();
            return rows.Any(row => row is null) ? null : rows!;
        }
        catch (XmlException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static double[]? Row(string? text)
    {
        if (text is null) return null;
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3) return null;
        var row = new double[3];
        for (var i = 0; i < 3; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out row[i]) || !double.IsFinite(row[i])) return null;
        return row;
    }

    /// <summary>The matrix applied to the base orange, channels clipped to 0..1 (no contrast floor yet).</summary>
    public static double[] Apply(double[][] m)
    {
        double Out(int channel) => Math.Clamp(BaseOrange[0] * m[0][channel] + BaseOrange[1] * m[1][channel] + BaseOrange[2] * m[2][channel], 0, 1);
        return [Out(0), Out(1), Out(2)];
    }

    /// <summary>The colour moved towards white just enough to reach the contrast floor against the panel (the same rule as accent.cpp readable()).</summary>
    public static double[] Readable(double[] colour)
    {
        if (Contrast(colour, Panel) >= ContrastFloor) return colour;
        double lo = 0, hi = 1;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) / 2;
            if (Contrast(Towards(colour, mid), Panel) >= ContrastFloor + .02) hi = mid; else lo = mid;
        }
        return Towards(colour, hi);
    }
    private static double[] Towards(double[] c, double t) => [c[0] + (1 - c[0]) * t, c[1] + (1 - c[1]) * t, c[2] + (1 - c[2]) * t];
    private static double Linear(double v) => v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
    private static double Luminance(double[] c) => .2126 * Linear(c[0]) + .7152 * Linear(c[1]) + .0722 * Linear(c[2]);
    public static double Contrast(double[] a, double[] b)
    { double x = Luminance(a), y = Luminance(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05); }

    public static string Hex(double[] c) => string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(c[0] * 255):X2}{(int)Math.Round(c[1] * 255):X2}{(int)Math.Round(c[2] * 255):X2}");

    /// <summary>The accent for the XML text: the readable colour of the matrix, or null when the text has no usable matrix.</summary>
    public static string? FromXml(string xml) => ParseMatrix(xml) is { } matrix ? Hex(Readable(Apply(matrix))) : null;

    /// <summary>The Graphics options file inside one persistent game profile folder.</summary>
    public static string PathIn(string profileDirectory) => Path.Combine(profileDirectory, OptionsDirectory, OptionsFile);

    /// <summary>The accent of one profile folder: a missing, oversized, linked, unreadable or invalid file reads as amber (the game shows its standard HUD then).</summary>
    public static string ForProfile(string profileDirectory)
    {
        try
        {
            var path = PathIn(profileDirectory);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaximumBytes) return Amber;
            for (FileSystemInfo? item = info; item is not null && !string.Equals(item.FullName, Path.GetFullPath(profileDirectory), StringComparison.OrdinalIgnoreCase);
                 item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return Amber;
            return FromXml(File.ReadAllText(path)) ?? Amber;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return Amber; }
    }
}
