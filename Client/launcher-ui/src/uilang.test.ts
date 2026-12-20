// Run: node --test src/uilang.test.ts (Node 22.18+/24: type stripping). No browser, no launcher.
import { test } from "node:test";
import assert from "node:assert/strict";
import { OFFERED_UI_LANGUAGES, osUiLanguage, resolveUiLanguage } from "./uilang.ts";

test("only English and Russian are offered, English first (owner 2026-12-07)", () => {
  assert.deepEqual(OFFERED_UI_LANGUAGES, ["en", "ru"]);
});

test("Windows display language maps to the launcher language, region variants included", () => {
  const cases: [string, string][] = [
    ["ru-RU", "ru"], ["ru-UA", "ru"], ["ru", "ru"], ["RU-ru", "ru"], ["ru_RU", "ru"],
    ["en-US", "en"], ["en-GB", "en"], ["de-DE", "en"], ["uk-UA", "en"], ["be-BY", "en"], ["sr-Cyrl-RS", "en"],
  ];
  for (const [tag, want] of cases) assert.equal(osUiLanguage([tag]), want, tag);
});

test("a Lithuanian, Estonian or Latvian Windows gets English (those languages are no longer offered)", () => {
  for (const tag of ["lt-LT", "lt", "et-EE", "et", "lv-LV", "lv"]) assert.equal(osUiLanguage([tag]), "en", tag);
});

test("only the first (display) language counts", () => {
  assert.equal(osUiLanguage(["en-US", "ru-RU"]), "en");
  assert.equal(osUiLanguage(["ru-RU", "en-US"]), "ru");
  assert.equal(osUiLanguage(["lv-LV", "ru-RU"]), "en");
});

test("no language information means English", () => {
  assert.equal(osUiLanguage([]), "en");
  assert.equal(osUiLanguage(null), "en");
  assert.equal(osUiLanguage(undefined), "en");
  assert.equal(osUiLanguage([""]), "en");
});

test("auto follows Windows; an explicit en or ru wins", () => {
  assert.equal(resolveUiLanguage("auto", ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("auto", ["lt-LT"]), "en");
  assert.equal(resolveUiLanguage("auto", ["et-EE"]), "en");
  assert.equal(resolveUiLanguage("auto", ["lv-LV"]), "en");
  assert.equal(resolveUiLanguage("auto", ["de-DE"]), "en");
  assert.equal(resolveUiLanguage(null, ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage(undefined, ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("", ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("xx", ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("en", ["ru-RU"]), "en");
  assert.equal(resolveUiLanguage("ru", ["en-US"]), "ru");
});

test("a stale lt, et or lv from an older launcher-state.json behaves as auto", () => {
  assert.equal(resolveUiLanguage("lv", ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("lt", ["ru-RU"]), "ru");
  assert.equal(resolveUiLanguage("et", ["de-DE"]), "en");
  assert.equal(resolveUiLanguage("lv", ["lv-LV"]), "en");
});
