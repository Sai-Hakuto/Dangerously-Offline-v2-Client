// The launcher's interface language from its setting and the Windows display language (owner 2026-12-01: «Язык: авто» follows
// Windows). Pure functions with no catalogue imports, so node --test can run them (src/uilang.test.ts).

/** Every language the launcher has a catalogue for. Only OFFERED_UI_LANGUAGES can be chosen or resolved (owner 2026-12-07); the lt, et
 *  and lv catalogues stay in the repository for later. */
export type UiLanguage = "ru" | "en" | "lt" | "et" | "lv";
/** The languages a player can pick, in display order: English, then Russian (owner 2026-12-07: the game itself has only a few
 *  languages, so EDO offers no more than these two). */
export type OfferedUiLanguage = "en" | "ru";
export const OFFERED_UI_LANGUAGES: readonly OfferedUiLanguage[] = ["en", "ru"];

/**
 * The launcher language for the Windows display language: Russian -> ru, anything else (Lithuanian, Estonian and Latvian included,
 * owner 2026-12-07) -> en.
 * `tags` are BCP 47 tags in preference order (navigator.languages); only the first one counts, because WebView2 puts the
 * Windows display language first and the rest are extra preferences, not what Windows shows. Region and script variants count as
 * their language (ru-UA is Russian); a different language never maps across (uk-UA is Ukrainian, so English).
 */
export function osUiLanguage(tags: readonly string[] | null | undefined): OfferedUiLanguage {
  const primary = (tags?.[0] ?? "").trim().toLowerCase().split(/[-_]/)[0];
  return primary === "ru" ? "ru" : "en";
}

/** The Windows display language as the webview reports it (navigator.languages, else navigator.language); empty outside a browser. */
export function systemLanguageTags(): readonly string[] {
  if (typeof navigator === "undefined") return [];
  if (navigator.languages && navigator.languages.length > 0) return navigator.languages;
  return navigator.language ? [navigator.language] : [];
}

/**
 * The launcher's language for a setting (launcher-state.json uiLanguage): an explicit en or ru wins; "auto" (or null, empty, or any
 * other value, including a stale lt, et or lv written by an older launcher) follows the Windows display language through osUiLanguage.
 * The in-game terminal's "auto" is a separate rule owned by the sidecar and is not changed here.
 */
export function resolveUiLanguage(setting: string | null | undefined, osTags: readonly string[] = systemLanguageTags()): OfferedUiLanguage {
  return setting === "en" || setting === "ru" ? setting : osUiLanguage(osTags);
}
