using System.Globalization;

namespace DangerouslyOffline.OnlineClient;

/// <summary>
/// The language of the texts this process shows the player itself (the launcher's sidecar and the bootstrapper: errors, step and check
/// details, log lines). English is the default; Russian only when the player explicitly chose it. EDO's interface also has Lithuanian,
/// Estonian and Latvian, but the sidecar's own texts exist only in Russian and English: lt, et, lv, auto and any unknown value fall back to English.
/// Never use the result as a protocol value or compare it with other text.
/// </summary>
public static class UiText
{
    private static string language = "en";

    /// <summary>The current process language: "ru" or "en".</summary>
    public static string Language => Volatile.Read(ref language);

    /// <summary>True when the process shows Russian texts.</summary>
    public static bool IsRussian => Language == "ru";

    /// <summary>Sets the process language. Only the exact code "ru" selects Russian; anything else (null, "auto", "en", "lt", "et", "lv", ...) selects English.</summary>
    public static void SetLanguage(string? code) => Volatile.Write(ref language, code == "ru" ? "ru" : "en");

    /// <summary>The launcher sidecar's language for its interface setting: an explicit "ru" (or anything else) as <see cref="SetLanguage"/>;
    /// "auto", empty or null follow the Windows display language (<see cref="CultureInfo.CurrentUICulture"/>): Russian selects "ru",
    /// everything else English. Same rule as the launcher window's «Язык: авто».</summary>
    public static void SetLauncherLanguage(string? setting) => SetLanguage(ResolveLauncherLanguage(setting, CultureInfo.CurrentUICulture));

    /// <summary>Pure form of <see cref="SetLauncherLanguage"/>: "ru" or "en".</summary>
    public static string ResolveLauncherLanguage(string? setting, CultureInfo osUi) =>
        string.IsNullOrEmpty(setting) || setting == "auto"
            ? (osUi.TwoLetterISOLanguageName == "ru" ? "ru" : "en")
            : (setting == "ru" ? "ru" : "en");

    /// <summary>The text for an explicit language (pure; "ru" exactly selects <paramref name="ru"/>, anything else <paramref name="en"/>).</summary>
    public static string Pick(string? code, string ru, string en) => code == "ru" ? ru : en;

    /// <summary>The text in the process language.</summary>
    public static string Tr(string ru, string en) => Pick(Language, ru, en);

    /// <summary>A composite format (<c>{0}</c>, <c>{1}</c>, ...; both texts carry the same placeholders) in the process language, formatted with the invariant culture.</summary>
    public static string Tr(string ru, string en, params object?[] args) => string.Format(CultureInfo.InvariantCulture, Tr(ru, en), args);
}
