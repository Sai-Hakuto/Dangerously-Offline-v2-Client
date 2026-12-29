using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// The personal terminal's per-profile settings (CONCEPT 3.6): on/off and the appearance. The launcher keeps them in its state, the
/// bootstrapper writes them into the per-launch ReShade.ini [EDO_TERMINAL] section and reads the section back when the game exits.
/// That file is writable by the game's AppContainer, so everything read back is parsed strictly and clamped.
/// </summary>
public sealed record TerminalSettings
{
    public bool Enabled { get; init; } = true;
    /// <summary>The accent: 0..<see cref="PresetCount"/>-1 a preset (0 amber, 1 ice as in older saves), <see cref="PaletteGame"/> «Как в игре» (the default of a
    /// new profile; a stored profile keeps the palette it saved), <see cref="PaletteCustom"/> <see cref="CustomAccent"/>.</summary>
    public int Palette { get; init; } = PaletteGame;
    /// <summary>The custom colour, RRGGBB ("" = none). Chosen in the terminal or on the launcher card.</summary>
    public string CustomAccent { get; init; } = "";
    /// <summary>The terminal opens over the whole game window.</summary>
    public bool Fullscreen { get; init; }
    /// <summary>The terminal was left as the strip with the status badges instead of the closed button.</summary>
    public bool Minimised { get; init; }
    /// <summary>The accent derived from this launch's HUD colours, RRGGBB (<see cref="HudAccent"/>). Launch-only, like the key: never stored and never read back from the game's ini.</summary>
    [JsonIgnore] public string GameAccent { get; init; } = "";
    public double Opacity { get; init; } = 0.94;
    public double Scale { get; init; } = 1.15;
    public bool Scanlines { get; init; } = true;
    public bool SummonsMark { get; init; } = true;
    public bool ShortSums { get; init; }
    /// <summary>The open/close key (<see cref="TerminalHotkey"/>): the launcher's choice, default F10. Written into the launch; never read back from the game's ini.</summary>
    public string Hotkey { get; init; } = TerminalHotkey.Default;
    /// <summary>EDO's interface language for this launch (<see cref="UiLanguages"/>: ru, en, lt, et, lv), or "" to follow the game's language
    /// (<see cref="Language(string?)"/>). The launcher's global setting (launcher-state.json UiLanguage), copied in at launch: never stored per
    /// profile and never read back from the game's ini.</summary>
    [JsonIgnore] public string UiLanguage { get; init; } = "";
    /// <summary>The languages of EDO's own UI (the terminal, the server's terminal texts, the launcher). The game itself has no lt, et or lv
    /// (Latvian since 2026-12-06: a bootstrapper below contract "terminal":5 refuses it, see LauncherSession.ForBuild).</summary>
    public static readonly IReadOnlyList<string> UiLanguages = ["ru", "en", "lt", "et", "lv"];
    /// <summary>True for a language of <see cref="UiLanguages"/> (exact, lower case).</summary>
    public static bool IsUiLanguage(string? code) => code is "ru" or "en" or "lt" or "et" or "lv";
    /// <summary>The interface languages a player can choose in the launcher, in display order (owner 2026-12-07: the game itself has only a few
    /// languages, so EDO offers English and Russian only). The terminal contract still understands every code of <see cref="UiLanguages"/>;
    /// the launcher just never stores or sends the others any more.</summary>
    public static readonly IReadOnlyList<string> OfferedUiLanguages = ["en", "ru"];
    /// <summary>True for a language of <see cref="OfferedUiLanguages"/> (exact, lower case).</summary>
    public static bool IsOfferedUiLanguage(string? code) => code is "en" or "ru";

    public const double MinimumOpacity = 0.55, MaximumOpacity = 1.0, MinimumScale = 0.75, MaximumScale = 1.25;
    public const int PresetCount = 6, PaletteGame = 16, PaletteCustom = 17;
    public const string IniSection = "EDO_TERMINAL";
    /// <summary>The bootstrapper's stdout line when ReShade did not take the launch folder: F10 will not work in this launch.</summary>
    public const string FolderIgnored = "terminal-folder-ignored";
    /// <summary>The bootstrapper's stdout line after the game exits; the launcher stores the values for the profile.</summary>
    public const string ReportPrefix = "terminal-settings ";

    public TerminalSettings Clamped() => this with
    {
        Palette = ValidPalette(Palette) ? Palette : 0,
        CustomAccent = Colour(CustomAccent) ?? "",
        GameAccent = Colour(GameAccent) ?? "",
        Opacity = double.IsFinite(Opacity) ? Math.Round(Math.Clamp(Opacity, MinimumOpacity, MaximumOpacity), 2) : 0.94,
        Scale = double.IsFinite(Scale) ? Math.Round(Math.Clamp(Scale, MinimumScale, MaximumScale), 2) : 1.15,
        Hotkey = TerminalHotkey.Normalize(Hotkey) ?? TerminalHotkey.Default,
        UiLanguage = IsUiLanguage(UiLanguage) ? UiLanguage : "",
    };

    private static bool ValidPalette(int value) => value is >= 0 and < PresetCount or PaletteGame or PaletteCustom;
    /// <summary>RRGGBB in upper case, or null when the text is not exactly six hex digits.</summary>
    private static string? Colour(string? text) => text is { Length: 6 } && text.All(Uri.IsHexDigit) ? text.ToUpperInvariant() : null;

    /// <summary>The bootstrapper argument: <c>palette=0;opacity=0.94;scale=1.15;scanlines=1;summons=1;short=0</c>, then only what is set: <c>;hotkey=Shift+K</c>,
    /// <c>;custom=RRGGBB</c>, <c>;gameaccent=RRGGBB</c>, <c>;fullscreen=1</c>, <c>;minimised=1</c>, <c>;language=lt</c>. What an older bootstrapper refuses is removed by
    /// LauncherSession.ForBuild.</summary>
    public string ToArgument()
    {
        var c = Clamped();
        return FormattableString.Invariant(
            $"palette={c.Palette};opacity={c.Opacity:0.00};scale={c.Scale:0.00};scanlines={(c.Scanlines ? 1 : 0)};summons={(c.SummonsMark ? 1 : 0)};short={(c.ShortSums ? 1 : 0)}{(c.Hotkey == TerminalHotkey.Default ? "" : ";hotkey=" + c.Hotkey)}{(c.CustomAccent.Length == 0 ? "" : ";custom=" + c.CustomAccent)}{(c.GameAccent.Length == 0 ? "" : ";gameaccent=" + c.GameAccent)}{(c.Fullscreen ? ";fullscreen=1" : "")}{(c.Minimised ? ";minimised=1" : "")}{(c.UiLanguage.Length == 0 ? "" : ";language=" + c.UiLanguage)}");
    }

    /// <summary>Strict parse of <see cref="ToArgument"/>: known keys only, each once, numbers in range.</summary>
    public static TerminalSettings ParseArgument(string text)
    {
        if (text.Length > 256) throw new ArgumentException("Terminal settings are too long.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0 || !values.TryAdd(part[..eq], part[(eq + 1)..])) throw new ArgumentException("Invalid terminal settings.");
        }
        return FromValues(values, strict: true);
    }

    private static readonly Dictionary<string, string> IniKeys = new(StringComparer.Ordinal)
    { ["palette"] = "Palette", ["opacity"] = "Opacity", ["scale"] = "Scale", ["scanlines"] = "Scanlines", ["summons"] = "SummonsMark", ["short"] = "ShortSums", ["custom"] = "CustomAccent", ["fullscreen"] = "Fullscreen", ["minimised"] = "Minimised" };   // GameAccent is the launcher's, never read back

    private static TerminalSettings FromValues(IReadOnlyDictionary<string, string> values, bool strict)
    {
        var result = new TerminalSettings();
        foreach (var (key, raw) in values)
        {
            switch (key)
            {
                case "palette": result = result with { Palette = PaletteValue(raw, strict, result.Palette) }; break;
                case "custom": result = result with { CustomAccent = ColourValue(raw, strict, result.CustomAccent) }; break;
                case "gameaccent" when strict: result = result with { GameAccent = ColourValue(raw, strict, result.GameAccent) }; break;
                case "fullscreen": result = result with { Fullscreen = Int(raw, 0, 1, strict, result.Fullscreen ? 1 : 0) == 1 }; break;
                case "minimised": result = result with { Minimised = Int(raw, 0, 1, strict, result.Minimised ? 1 : 0) == 1 }; break;
                case "opacity": result = result with { Opacity = Real(raw, MinimumOpacity, MaximumOpacity, strict, result.Opacity) }; break;
                case "scale": result = result with { Scale = Real(raw, MinimumScale, MaximumScale, strict, result.Scale) }; break;
                case "scanlines": result = result with { Scanlines = Int(raw, 0, 1, strict, result.Scanlines ? 1 : 0) == 1 }; break;
                case "summons": result = result with { SummonsMark = Int(raw, 0, 1, strict, result.SummonsMark ? 1 : 0) == 1 }; break;
                case "short": result = result with { ShortSums = Int(raw, 0, 1, strict, result.ShortSums ? 1 : 0) == 1 }; break;
                case "hotkey" when strict: result = result with { Hotkey = TerminalHotkey.Normalize(raw) ?? throw new ArgumentException("Invalid terminal hotkey.") }; break;
                case "language" when strict: result = result with { UiLanguage = IsUiLanguage(raw) ? raw : throw new ArgumentException("Invalid terminal language.") }; break;
                default: if (strict) throw new ArgumentException("Unknown terminal setting: " + key); break;
            }
        }
        return result.Clamped();
    }
    private static int PaletteValue(string raw, bool strict, int fallback)
    {
        var value = Int(raw, 0, PaletteCustom, strict, fallback);
        if (ValidPalette(value)) return value;
        if (strict) throw new ArgumentException("Terminal setting out of range."); return fallback;
    }
    private static string ColourValue(string raw, bool strict, string fallback)
    {
        if (raw.Trim().Length == 0 && !strict) return "";
        if (Colour(raw.Trim()) is { } colour) return colour;
        if (strict) throw new ArgumentException("Invalid terminal colour."); return fallback;
    }
    private static int Int(string raw, int min, int max, bool strict, int fallback)
    {
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max) return v;
        if (strict) throw new ArgumentException("Terminal setting out of range."); return fallback;
    }
    private static double Real(string raw, double min, double max, bool strict, double fallback)
    {
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)) return Math.Clamp(v, min, max);
        if (strict) throw new ArgumentException("Terminal setting out of range."); return fallback;
    }

    /// <summary>The terminal's language for a launch when EDO's interface language is "auto": "ru" for the Russian game, "en" for every other game
    /// language and for the game's own default (no /language switch; INFERENCE, not verified: the default client is English).</summary>
    public static string Language(string? gameLanguage) => gameLanguage == "ru" ? "ru" : "en";
    /// <summary>The terminal's language for a launch: the chosen interface language (<paramref name="uiLanguage"/>: ru, en, lt, et, lv), else the game's
    /// (<see cref="Language(string?)"/>).</summary>
    public static string Language(string? gameLanguage, string? uiLanguage) => IsUiLanguage(uiLanguage) ? uiLanguage! : Language(gameLanguage);

    /// <summary>Replaces the [EDO_TERMINAL] section of a ReShade.ini text with these settings and the launch's language. The data source is always the server
    /// (<c>Data=bridge</c>): the terminal has no sample data in the game
    /// (<c>Language=ru|en|lt|et|lv</c>: <see cref="UiLanguage"/> of these settings, else from the profile's game language; launch-only like the key: never read back).</summary>
    public string WriteIni(string ini, string? gameLanguage = null)
    {
        var c = Clamped();
        var kept = new StringBuilder();
        var skipping = false;
        foreach (var line in ini.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']')) skipping = trimmed[1..^1].Equals(IniSection, StringComparison.OrdinalIgnoreCase);
            if (!skipping) kept.Append(line).Append("\r\n");
        }
        var text = kept.ToString().TrimEnd('\r', '\n') + "\r\n\r\n";
        return text + string.Create(CultureInfo.InvariantCulture,
            $"[{IniSection}]\r\nData=bridge\r\nLanguage={Language(gameLanguage, c.UiLanguage)}\r\nBridgeDirectory=\r\nHotkey={c.Hotkey}\r\nPalette={c.Palette}\r\nOpacity={c.Opacity:0.00}\r\nScale={c.Scale:0.00}\r\nScanlines={(c.Scanlines ? 1 : 0)}\r\nSummonsMark={(c.SummonsMark ? 1 : 0)}\r\nShortSums={(c.ShortSums ? 1 : 0)}\r\nCustomAccent={c.CustomAccent}\r\nGameAccent={c.GameAccent}\r\nFullscreen={(c.Fullscreen ? 1 : 0)}\r\nMinimised={(c.Minimised ? 1 : 0)}\r\n");
    }

    /// <summary>Reads the appearance back from a ReShade.ini the game may have rewritten: unknown keys and bad values are ignored, numbers
    /// are clamped. <see cref="Enabled"/> stays true (the game cannot turn the terminal off in the launcher).</summary>
    public static TerminalSettings ReadIni(string ini)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inside = false;
        foreach (var line in ini.Replace("\r\n", "\n").Split('\n').Take(2000))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']')) { inside = trimmed[1..^1].Equals(IniSection, StringComparison.OrdinalIgnoreCase); continue; }
            var eq = trimmed.IndexOf('=');
            if (!inside || eq <= 0 || trimmed.Length > 128) continue;
            var key = IniKeys.FirstOrDefault(pair => pair.Value.Equals(trimmed[..eq].Trim(), StringComparison.OrdinalIgnoreCase)).Key;
            if (key is not null) values[key] = trimmed[(eq + 1)..];
        }
        return FromValues(values, strict: false);
    }

    /// <summary>What the profile keeps after a game. The on/off, the key and the HUD accent are the launcher's. <paramref name="accentDropped"/>: this launch's bootstrapper
    /// did not know the accent and window settings (ForBuild removed them), so its report says nothing about them and the profile keeps its own.</summary>
    public static TerminalSettings AfterGame(TerminalSettings reported, TerminalSettings current, bool accentDropped)
    {
        var kept = reported with { Enabled = current.Enabled, Hotkey = current.Hotkey, GameAccent = "", UiLanguage = "" };
        return accentDropped ? kept with { Palette = current.Palette, CustomAccent = current.CustomAccent, Fullscreen = current.Fullscreen, Minimised = current.Minimised } : kept;
    }

    /// <summary>The stdout report: the prefix plus <see cref="ToArgument"/> (digits, letters, '=', ';', '+' and '.' only, never "PID=").</summary>
    public string ToReport() => ReportPrefix + ToArgument();
    public static TerminalSettings? FromReport(string line) =>
        line.StartsWith(ReportPrefix, StringComparison.Ordinal) && line.Length < 256 ? TryParse(line[ReportPrefix.Length..]) : null;
    private static TerminalSettings? TryParse(string text) { try { return ParseArgument(text.Trim()); } catch (ArgumentException) { return null; } }
}
