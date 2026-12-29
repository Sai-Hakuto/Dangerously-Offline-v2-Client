// Run: node --test src/update.test.ts (Node 22.18+/24: type stripping). The update banner and Settings section render from these functions.
import { test } from "node:test";
import assert from "node:assert/strict";
import { openUninstallDialog, updateBanner, updateNotes, updatePolling, updateProgress, updateSize, type UpdateOffer, type UpdateView } from "./update.ts";

test("uninstall closes only after a successful Setup handoff", async () => {
  const calls: string[] = [];
  const close = async () => { calls.push("close"); };
  await assert.rejects(openUninstallDialog(async () => ({ started: false, message: "busy" }), close), /busy/);
  await assert.rejects(openUninstallDialog(async () => { throw new Error("host unavailable"); }, close), /host unavailable/);
  assert.equal(calls.length, 0);
  await openUninstallDialog(async () => {
    calls.push("open");
    return { started: true, message: "ok" };
  }, close);
  assert.deepEqual(calls, ["open", "close"]);
});

const offer = (over: Partial<UpdateOffer> = {}): UpdateOffer => ({
  kind: "update", label: "alpha-22222222", commit: "2".repeat(40), releaseUtc: "2026-12-10T10:00:00+00:00", publishedUtc: "2026-12-10T12:00:00+00:00",
  notesRu: "Исправлено: одно", notesEn: "Fixed: one", size: 1610612736, launcherSupported: true, ...over,
});
const view = (over: Partial<UpdateView> = {}): UpdateView => ({
  phase: "available", configured: true, channel: "alpha", currentReleaseUtc: "2026-12-01T10:00:00+00:00", offer: offer(),
  received: 0, total: 0, error: null, lastCheckUtc: null, canInstall: true, installNote: null,
  testChannel: false, onTestBuild: false, publicLabel: null, testNote: null, ...over,
});

test("no banner when updates are off or nothing is offered", () => {
  assert.equal(updateBanner(null, null), "none");
  assert.equal(updateBanner(view({ phase: "disabled", configured: false, offer: null }), null), "none");
  assert.equal(updateBanner(view({ phase: "upToDate", offer: null }), null), "none");
  assert.equal(updateBanner(view({ phase: "upToDate", offer: null, configured: true }), "x"), "none");
});

test("offer, progress, ready and failed states", () => {
  assert.equal(updateBanner(view(), null), "available");
  assert.equal(updateBanner(view({ phase: "downloading" }), null), "busy");
  assert.equal(updateBanner(view({ phase: "extracting" }), null), "busy");
  assert.equal(updateBanner(view({ phase: "ready" }), null), "ready");
  assert.equal(updateBanner(view({ phase: "failed", error: "x" }), null), "failed");
});

test("Setup starting and started: the button is locked, then the window says to close and may start Setup again", () => {
  assert.equal(updateBanner(view({ phase: "starting" }), null), "ready");
  assert.equal(updateBanner(view({ phase: "started" }), null), "started");
  assert.equal(updateBanner(view({ phase: "started" }), "2".repeat(40)), "started");
});

test("a launcher that cannot install gets the manual banner", () => {
  assert.equal(updateBanner(view({ canInstall: false, installNote: "by hand" }), null), "manual");
});

test("dismissing hides only that offer, never a ready bundle or a running download", () => {
  const commit = "2".repeat(40);
  assert.equal(updateBanner(view(), commit), "none");
  assert.equal(updateBanner(view({ offer: offer({ commit: "3".repeat(40) }) }), commit), "available");
  assert.equal(updateBanner(view({ phase: "ready" }), commit), "ready");
  assert.equal(updateBanner(view({ phase: "downloading" }), commit), "busy");
});

test("polling only while the sidecar works on the download", () => {
  assert.equal(updatePolling(view({ phase: "downloading" })), true);
  assert.equal(updatePolling(view({ phase: "verifying" })), true);
  assert.equal(updatePolling(view({ phase: "ready" })), false);
  assert.equal(updatePolling(null), false);
});

test("notes follow the window language with a fallback", () => {
  assert.equal(updateNotes(offer(), "ru"), "Исправлено: одно");
  assert.equal(updateNotes(offer(), "en"), "Fixed: one");
  assert.equal(updateNotes(offer({ notesEn: null }), "en"), "Исправлено: одно");
  assert.equal(updateNotes(offer({ notesRu: "  " }), "ru"), "Fixed: one");
  assert.equal(updateNotes(null, "ru"), null);
});

test("a test build shows its notes, the way back shows none and stays hidden after Later", () => {
  assert.equal(updateNotes(offer({ kind: "test" }), "en"), "Fixed: one");
  const back = offer({ kind: "return" });
  assert.equal(updateNotes(back, "en"), null);
  assert.equal(updateBanner(view({ offer: back }), null), "available");
  assert.equal(updateBanner(view({ offer: back }), back.commit), "none");
});

test("progress and size", () => {
  assert.equal(updateProgress(view({ received: 50, total: 200 })), 25);
  assert.equal(updateProgress(view({ received: 300, total: 200 })), 100);
  assert.equal(updateProgress(view({ total: 0 })), null);
  assert.deepEqual(updateSize(1610612736), { value: "1.5", gb: true });
  assert.deepEqual(updateSize(681574400), { value: "650", gb: false });
});
