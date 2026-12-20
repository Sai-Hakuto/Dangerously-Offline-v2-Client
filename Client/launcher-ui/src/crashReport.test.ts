// Run: node --test src/crashReport.test.ts (Node 22.18+/24: type stripping). No browser, no launcher, no server.
// The crash banner and the report dialog render from these functions, so these tests cover what they show and send.
import { test } from "node:test";
import assert from "node:assert/strict";
import {
  crashCause, crashKey, formatSize, initialSelection, selectedIds, selectionBytes, showCrashBanner, toggleSelection,
  type CrashReportItem, type CrashRunView,
} from "./crashReport.ts";

const crash = (over: Partial<CrashRunView> = {}): CrashRunView => ({
  profile: "Nova", at: "2026-12-20T10:00:00Z", crashed: true, exitCode: 0, gameExitCode: "0xC0000005", dumps: 1, reasons: ["minidump", "game-exception"], ...over,
});
const item = (id: string, bytes: number, included = true, kind = "log"): CrashReportItem => ({ id, kind, name: id, bytes, scrubbed: kind !== "dump", included, note: null });

test("the banner shows for a crash of the selected profile until that crash is dismissed", () => {
  assert.equal(showCrashBanner(crash(), "Nova", null), true);
  assert.equal(showCrashBanner(crash(), "Other", null), false);
  assert.equal(showCrashBanner(null, "Nova", null), false);
  assert.equal(showCrashBanner(undefined, "Nova", null), false);
  assert.equal(showCrashBanner(crash({ crashed: false }), "Nova", null), false);
  assert.equal(showCrashBanner(crash(), "Nova", crashKey(crash())), false);
  assert.equal(showCrashBanner(crash({ at: "2026-12-20T11:00:00Z" }), "Nova", crashKey(crash())), true);   // a later crash shows again
});

test("the cause names the exception code first, then the dump, then the loader's exit code", () => {
  assert.deepEqual(crashCause(crash()), { kind: "exception", code: "0xC0000005" });
  assert.deepEqual(crashCause(crash({ reasons: ["minidump"], gameExitCode: null, dumps: 2 })), { kind: "dump", count: 2 });
  assert.deepEqual(crashCause(crash({ reasons: ["bootstrapper-exit"], gameExitCode: null, dumps: 0, exitCode: 3 })), { kind: "exit", code: 3 });
  assert.deepEqual(crashCause(crash({ reasons: [] })), { kind: "unknown" });
});

test("the selection starts from the offer, toggles, and sends only listed ids in order", () => {
  const items = [item("launcher", 100), item("log-0", 2048), item("dump-0", 5 << 20, false, "dump"), item("dump-1", 1 << 20, true, "dump")];
  let sel = initialSelection(items);
  assert.deepEqual([...sel].sort(), ["launcher", "log-0"]);
  assert.equal(selectionBytes(items, sel), 100 + 2048);
  assert.equal(sel.has("dump-1"), false);   // older sidecars could preselect a raw dump
  sel = toggleSelection(sel, "dump-0");
  sel = toggleSelection(sel, "C:\\Windows\\win.ini");
  assert.deepEqual(selectedIds(items, sel), ["launcher", "log-0", "dump-0"]);
  assert.equal(selectionBytes(items, new Set()), 0);
});

test("sizes read as a short number and a unit code", () => {
  assert.deepEqual(formatSize(0), { amount: "0", unit: "B" });
  assert.deepEqual(formatSize(1023), { amount: "1023", unit: "B" });
  assert.deepEqual(formatSize(1024), { amount: "1", unit: "KB" });
  assert.deepEqual(formatSize(1536), { amount: "1.5", unit: "KB" });
  assert.deepEqual(formatSize(300 * 1024 * 1024), { amount: "300", unit: "MB" });
  assert.deepEqual(formatSize(5 * 1024 ** 4), { amount: "5120", unit: "GB" });
  assert.deepEqual(formatSize(Number.NaN), { amount: "0", unit: "B" });
  assert.deepEqual(formatSize(-5), { amount: "0", unit: "B" });
});
