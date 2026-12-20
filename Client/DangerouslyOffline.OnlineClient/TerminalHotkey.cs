using System.Globalization;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// The terminal's open/close key (per profile; the add-on's <c>terminal/hotkey.cpp</c> has the same rules). Canonical text: optional <c>Ctrl+</c>, <c>Alt+</c>,
/// <c>Shift+</c> in that order, then one key, e.g. <c>Shift+K</c>, <c>F10</c>. Keys: A-Z, 0-9, F1-F24, Insert, Delete, Home, End, PageUp, PageDown, Pause, ScrollLock, Numpad0-9,
/// NumpadAdd, NumpadSubtract, NumpadMultiply, NumpadDivide, NumpadDecimal. Esc is the terminal's own close key and never allowed; letters, digits and the numeric keypad need a
/// modifier (the terminal's navigation and the usual flight binds).
/// </summary>
public static class TerminalHotkey
{
    public const string Default = "F10";
    private static readonly string[] Named = ["Insert", "Delete", "Home", "End", "PageUp", "PageDown", "Pause", "ScrollLock"];
    private static readonly string[] NumpadOperators = ["NumpadAdd", "NumpadSubtract", "NumpadMultiply", "NumpadDivide", "NumpadDecimal"];

    /// <summary>The canonical text of a key token (any case), or null when it is not a usable key.</summary>
    private static string? Key(string token)
    {
        if (token.Length == 1 && char.IsAsciiLetterOrDigit(token[0])) return token.ToUpperInvariant();
        if (token.Length is 2 or 3 && token[0] is 'f' or 'F' && int.TryParse(token[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 24)
            return "F" + number.ToString(CultureInfo.InvariantCulture);
        if (token.Length == 7 && token.StartsWith("Numpad", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(token[6])) return "Numpad" + token[6];
        return Named.Concat(NumpadOperators).FirstOrDefault(name => name.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Why <paramref name="text"/> cannot be the terminal's key (a Russian sentence for the launcher), or null when it can. Null or empty text means the default.</summary>
    public static string? Refusal(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > 40) return UiText.Tr("Сочетание клавиш слишком длинное.", "The key combination is too long.");
        var parts = text.Split('+');
        var (ctrl, alt, shift) = (false, false, false);
        foreach (var part in parts[..^1])
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) && !ctrl) ctrl = true;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase) && !alt) alt = true;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase) && !shift) shift = true;
            else return UiText.Tr("Неверное сочетание клавиш: {0}.", "Invalid key combination: {0}.", text);
        }
        var last = parts[^1];
        if (last.Equals("Esc", StringComparison.OrdinalIgnoreCase) || last.Equals("Escape", StringComparison.OrdinalIgnoreCase)) return UiText.Tr("Esc занят: он закрывает окна терминала.", "Esc is taken: it closes the terminal windows.");
        if (Key(last) is not { } key) return UiText.Tr("Эта клавиша не подходит: {0}.", "This key cannot be used: {0}.", last);
        var modified = ctrl || alt || shift;
        if (!modified && (key.Length == 1 || key.StartsWith("Numpad", StringComparison.Ordinal)))
            return UiText.Tr("Буквы, цифры и цифровой блок нужны терминалу и игре: добавьте Shift, Ctrl или Alt.", "Letters, digits and the numeric keypad are needed by the terminal and the game: add Shift, Ctrl or Alt.");
        if (alt && !ctrl && !shift && key == "F4") return UiText.Tr("Alt+F4 закрывает игру.", "Alt+F4 closes the game.");
        if (ctrl && alt && key == "Delete") return UiText.Tr("Ctrl+Alt+Delete занято системой.", "Ctrl+Alt+Delete is reserved by the system.");
        return null;
    }

    /// <summary>The canonical text of a valid key combination (empty or null: the default), or null when <see cref="Refusal"/> refuses it.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Default;
        if (Refusal(text) is not null) return null;
        var parts = text.Split('+');
        bool Has(string name) => parts[..^1].Any(part => part.Equals(name, StringComparison.OrdinalIgnoreCase));
        return (Has("Ctrl") ? "Ctrl+" : "") + (Has("Alt") ? "Alt+" : "") + (Has("Shift") ? "Shift+" : "") + Key(parts[^1]);
    }
}
