// Run: node --test src/focus.test.ts (Node 22.18+/24: type stripping). No browser, no launcher.
import { test } from "node:test";
import assert from "node:assert/strict";
import { trapFocusTarget } from "./focus.ts";

const stops = ["cancel", "tray", "stop"];

test("Tab inside the modal: the browser moves on until the last stop", () => {
  assert.equal(trapFocusTarget(stops, "cancel", false), null);
  assert.equal(trapFocusTarget(stops, "tray", false), null);
});

test("Tab on the last stop wraps to the first", () => {
  assert.equal(trapFocusTarget(stops, "stop", false), "cancel");
});

test("Shift+Tab on the first stop wraps to the last", () => {
  assert.equal(trapFocusTarget(stops, "cancel", true), "stop");
  assert.equal(trapFocusTarget(stops, "stop", true), null);
});

test("focus outside the stops (the sheet itself, the page behind) enters the modal", () => {
  assert.equal(trapFocusTarget(stops, null, false), "cancel");
  assert.equal(trapFocusTarget(stops, null, true), "stop");
  assert.equal(trapFocusTarget(stops, "page-button", false), "cancel");
});

test("a modal without stops leaves Tab alone", () => {
  assert.equal(trapFocusTarget([], null, false), null);
  assert.equal(trapFocusTarget([], "x", true), null);
});

test("a single stop keeps focus on itself", () => {
  assert.equal(trapFocusTarget(["close"], "close", false), "close");
  assert.equal(trapFocusTarget(["close"], "close", true), "close");
});
