// EDO's interface language for the launcher UI (owner request 2026-11-13: ru, en, lt, et; 2026-12-06: lv; 2026-12-07: only en and ru
// are offered, see uilang.ts; the lt, et and lv catalogues stay for later and are loaded but never selected).
// The source text is Russian (the launcher was written in Russian): every display text is tr("Русский текст", ...args).
// Catalogues src/i18n/{en,lt,et,lv}.json are keyed by the Russian text and written by testing_tools/i18n/extract.py (write launcher);
// a translator fills only the field named after the file's language. Lookup: the language's text, then (lt/et/lv) the English text,
// then the Russian source. Composite placeholders {0}, {1} are filled from the arguments.
//
// Rules: call tr() where the text is rendered (or in a function called at render time), never in a module-level constant:
// the language is set by App on every render from the launcher state (uiLanguage), after the module has loaded.

import en from "./i18n/en.json";
import lt from "./i18n/lt.json";
import et from "./i18n/et.json";
import lv from "./i18n/lv.json";
import { OFFERED_UI_LANGUAGES, type OfferedUiLanguage, type UiLanguage } from "./uilang";

export type { OfferedUiLanguage, UiLanguage } from "./uilang";
export { resolveUiLanguage } from "./uilang";
/** The launcher-wide setting (launcher-state.json uiLanguage). "auto": the launcher follows the Windows display language
 *  (Russian, else English; owner 2026-12-01 and 2026-12-07, see uilang.ts) and the in-game terminal keeps its own rule (the sidecar's).
 *  Any other stored value (a stale lt, et or lv from an older launcher) is treated as "auto". */
export type UiLanguageSetting = "auto" | OfferedUiLanguage;
/** The choices of the interface-language select, in display order: auto, English, Russian. */
export const UI_LANGUAGE_SETTINGS: UiLanguageSetting[] = ["auto", ...OFFERED_UI_LANGUAGES];

interface CatalogueEntry { key: string; [field: string]: unknown }
interface Catalogue { entries: CatalogueEntry[] }

const PLACEHOLDER = /\{(\d+)\}/g;
const holes = (text: string) => (text.match(PLACEHOLDER) ?? []).slice().sort().join("|");
const edges = (text: string) => `${/^\s/.test(text)}|${/\s$/.test(text)}`;
const percents = (text: string) => text.replace(/%%/g, "").split("%").length;

/** A translation replaces the key only when it keeps its placeholders, edge spaces, line breaks and percent signs (extract.py check). */
export function accepted(key: string, text: string): boolean {
  return text.trim().length > 0 && holes(key) === holes(text) && edges(key) === edges(text)
    && key.split("\n").length === text.split("\n").length && percents(key) === percents(text);
}

function load(doc: Catalogue, code: string): Map<string, string> {
  const table = new Map<string, string>();
  for (const entry of doc.entries ?? []) {
    const text = entry[code];
    if (typeof entry.key === "string" && typeof text === "string" && accepted(entry.key, text)) table.set(entry.key, text);
  }
  return table;
}

const tables: Record<Exclude<UiLanguage, "ru">, Map<string, string>> = {
  en: load(en as Catalogue, "en"),
  lt: load(lt as Catalogue, "lt"),
  et: load(et as Catalogue, "et"),
  lv: load(lv as Catalogue, "lv"),
};

let current: UiLanguage = "en";

/** The language the next tr() calls use (App sets it on every render). */
export function setUiLanguage(language: UiLanguage): void { current = language; }
export function uiLanguage(): UiLanguage { return current; }

/** The display text of a Russian source text in the current language, with {0}, {1}... filled from args. */
export function tr(ru: string, ...args: unknown[]): string {
  let text = ru;
  if (current !== "ru") text = tables[current].get(ru) ?? (current !== "en" ? tables.en.get(ru) : undefined) ?? ru;
  return args.length === 0 ? text : text.replace(PLACEHOLDER, (all, index: string) => {
    const value = args[Number(index)];
    return value === undefined ? all : String(value);
  });
}
