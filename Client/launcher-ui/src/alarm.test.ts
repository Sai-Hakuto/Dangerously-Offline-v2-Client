// Run: node --test src/alarm.test.ts (Node 22.18+/24: type stripping). No browser, no launcher, no server.
// The launcher UI has no DOM test runner; the alarm card, offer banner and confirmation dialog render straight from these functions
// (alarmView, alarmDialogReducer, alarmIssue, alarmPlanFacts), so these tests cover what the components show and send.
import { test } from "node:test";
import assert from "node:assert/strict";
import {
  ALARM_CLOSED, ALARM_UNKNOWN, alarmAfterStatus, alarmDialogReducer, alarmIssue, alarmNeedsSecondRead, alarmOutcomeUnknown, alarmPlanFacts,
  alarmRequestId, alarmRetryAfterThrottle, alarmRetryable, alarmView, newAlarmRequestId, validAlarmRequestId,
  type AlarmDialog, type AlarmKnown, type AlarmPlan, type AlarmReply, type AlarmStatus,
} from "./alarm.ts";

const status = (over: Partial<AlarmStatus> = {}): AlarmStatus => ({ schema: 1, loginFailures: 0, offerAlarm: false, offerThreshold: 2, pendingLogin: false, online: false, lastRescue: null, ...over });
const ok = <T,>(data: T): AlarmReply<T> => ({ ok: true, status: 200, data });
const refused = (status: number, code: string | null = null): AlarmReply<never> => ({ ok: false, status, data: null, error: "server text", code });
const ctx = { remote: true, gameRunning: false, sessionBusy: false, dismissed: false };
const plan: AlarmPlan = {
  schema: 1, dryRun: true, changed: false, replayed: false, requestId: null,
  destination: { systemAddress: 6681123623626, systemName: "Deciat", marketId: 3229756160, stationName: "Garay Terminal", stationType: "Orbis", distanceLy: 12.34 },
  missions: [{ missionId: 1, family: "Courier" }, { missionId: 2, family: "Delivery" }], keptServerMissions: [{ missionId: 9, kind: "bank.debt" }],
  missionCargoUnits: 4, passengers: 2, missionItems: 1, storedShip: { vesselId: 3, type: "Python", cargoUnits: 20 }, sidewinder: { vesselId: 7 },
  reset: ["onFoot", "taxi"], backup: null,
};
const T = { open: 1, name: "Live" };
const known = (s: AlarmStatus): AlarmKnown => alarmAfterStatus(ALARM_UNKNOWN, ok(s));

test("offerAlarm true shows the offer banner; the card is visible and enabled", () => {
  const v = alarmView(known(status({ loginFailures: 2, offerAlarm: true })), ctx);
  assert.deepEqual(v, { visible: true, offer: true, block: null, needsPassword: false });
  assert.equal(alarmView(known(status({ loginFailures: 1 })), ctx).offer, false);
});

test("a 404 hides the whole feature; an offline profile never shows it", () => {
  const hidden = alarmAfterStatus(known(status({ offerAlarm: true })), refused(404, "unavailable"));
  assert.equal(hidden.availability, "hidden");
  assert.deepEqual(alarmView(hidden, ctx), { visible: false, offer: false, block: null, needsPassword: false });
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, remote: false }).visible, false);
});

test("before any status (no password yet) the card shows; unreachable and throttled keep what was known", () => {
  assert.equal(alarmView(undefined, ctx).visible, true);
  const k = known(status({ offerAlarm: true }));
  assert.deepEqual(alarmAfterStatus(k, refused(0, "unreachable")), k);
  assert.deepEqual(alarmAfterStatus(k, refused(429)), k);
  const noPw = alarmAfterStatus(ALARM_UNKNOWN, refused(401, "no_password"));
  assert.equal(noPw.needsPassword, true);
  assert.equal(alarmView(noPw, ctx).needsPassword, true);
  assert.equal(alarmAfterStatus(noPw, ok(status())).needsPassword, false);
});

test("online or the game running disables the button with a reason; the offer waits while the game runs", () => {
  assert.equal(alarmView(known(status({ online: true, offerAlarm: true })), ctx).block, "online");
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, gameRunning: true }).block, "game_running");
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, gameRunning: true }).offer, false);
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, sessionBusy: true }).block, "busy");
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, dismissed: true }).offer, false);
  assert.equal(alarmView(known(status({ offerAlarm: true })), { ...ctx, dismissed: true }).visible, true);
});

test("the read right after the game exits is repeated once when it still says online or a login is pending", () => {
  assert.equal(alarmNeedsSecondRead(ok(status({ online: true }))), true);
  assert.equal(alarmNeedsSecondRead(ok(status({ pendingLogin: true }))), true);
  assert.equal(alarmNeedsSecondRead(ok(status())), false);
  assert.equal(alarmNeedsSecondRead(refused(0)), false);
});

test("refusals map to plain-word keys", () => {
  const cases: [AlarmReply, string][] = [
    [refused(409, "online"), "online"], [refused(409, "no_save"), "no_save"], [refused(409, "no_destination"), "no_destination"],
    [refused(409, "fleet_full"), "fleet_full"], [refused(409, "request_id_required"), "request_id_required"], [refused(409, "rescue_refused"), "rescue_refused"],
    [refused(409, "something_new"), "server_error"], [refused(404, "unavailable"), "unavailable"], [refused(404), "unavailable"],
    [refused(401, "no_password"), "no_password"], [refused(401, "password_rejected"), "password_rejected"], [refused(401), "wrong_password"],
    [refused(429), "throttled"], [refused(0, "unreachable"), "unreachable"], [refused(400, "request_rejected"), "rejected"], [refused(500), "server_error"],
  ];
  for (const [reply, key] of cases) assert.equal(alarmIssue(reply), key, `${reply.status} ${reply.code}`);
  assert.equal(alarmOutcomeUnknown("unreachable"), true);
  assert.equal(alarmOutcomeUnknown("fleet_full"), false);
  assert.equal(alarmRetryable("online"), true);
  assert.equal(alarmRetryable("no_destination"), false);
  assert.equal(alarmRetryAfterThrottle({ ok: false, status: 429, retryAfter: 1 }), true);
  assert.equal(alarmRetryAfterThrottle({ ok: false, status: 429, retryAfter: 30 }), false);
  assert.equal(alarmRetryAfterThrottle({ ok: false, status: 429 }), false);
});

test("confirm dialog: open -> dry-run plan -> confirm with one new requestId -> done", () => {
  let d: AlarmDialog = alarmDialogReducer(ALARM_CLOSED, { type: "open", ...T });
  assert.equal(d.phase, "loading");
  d = alarmDialogReducer(d, { type: "planned", ...T, reply: ok(plan) });
  assert.equal(d.phase, "plan");
  assert.equal(alarmRequestId(d), null);
  d = alarmDialogReducer(d, { type: "confirm", newId: "11111111-aaaa" });
  assert.equal(alarmRequestId(d), "11111111-aaaa");
  // A second press while the rescue is on its way changes nothing, and the dialog cannot be closed under it.
  assert.deepEqual(alarmDialogReducer(d, { type: "confirm", newId: "22222222-bbbb" }), d);
  assert.deepEqual(alarmDialogReducer(d, { type: "close" }), d);
  d = alarmDialogReducer(d, { type: "executed", ...T, reply: ok({ ...plan, dryRun: false, changed: true, requestId: "11111111-aaaa" }) });
  assert.equal(d.phase, "done");
  assert.equal(alarmDialogReducer(d, { type: "close" }).phase, "closed");
});

test("retry of the same confirmation reuses its requestId; a new confirmation gets a new one", () => {
  let d: AlarmDialog = alarmDialogReducer(alarmDialogReducer(ALARM_CLOSED, { type: "open", ...T }), { type: "planned", ...T, reply: ok(plan) });
  d = alarmDialogReducer(d, { type: "confirm", newId: "first-id-0001" });
  d = alarmDialogReducer(d, { type: "executed", ...T, reply: refused(0, "unreachable") });
  assert.equal(d.phase, "failed");
  assert.equal(d.phase === "failed" && d.issue, "unreachable");
  d = alarmDialogReducer(d, { type: "confirm", newId: "second-id-002" });
  assert.equal(alarmRequestId(d), "first-id-0001");
  d = alarmDialogReducer(d, { type: "executed", ...T, reply: refused(409, "online") });
  d = alarmDialogReducer(d, { type: "confirm", newId: "third-id-0003" });
  assert.equal(alarmRequestId(d), "first-id-0001");
  // A final refusal offers no retry; closing and opening again is a new confirmation with a new id.
  d = alarmDialogReducer(d, { type: "executed", ...T, reply: refused(409, "fleet_full") });
  assert.deepEqual(alarmDialogReducer(d, { type: "confirm", newId: "fourth-id-004" }), d);
  d = alarmDialogReducer(alarmDialogReducer(d, { type: "close" }), { type: "open", ...T });
  d = alarmDialogReducer(alarmDialogReducer(d, { type: "planned", ...T, reply: ok(plan) }), { type: "confirm", newId: "fifth-id-0005" });
  assert.equal(alarmRequestId(d), "fifth-id-0005");
});

test("a refused dry run shows the reason and can be reopened", () => {
  let d = alarmDialogReducer(alarmDialogReducer(ALARM_CLOSED, { type: "open", ...T }), { type: "planned", ...T, reply: refused(409, "no_destination") });
  assert.deepEqual(d, { phase: "planError", issue: "no_destination", detail: "server text", ...T });
  assert.deepEqual(alarmDialogReducer(d, { type: "confirm", newId: "x-x-x-x-x" }), d);
  d = alarmDialogReducer(d, { type: "open", ...T });
  assert.equal(d.phase, "loading");
});

test("request ids are fresh and inside the server's rule", () => {
  const a = newAlarmRequestId(), b = newAlarmRequestId();
  assert.ok(validAlarmRequestId(a) && validAlarmRequestId(b));
  assert.notEqual(a, b);
  assert.ok(validAlarmRequestId(newAlarmRequestId(() => "bad id")));
  assert.equal(validAlarmRequestId("short"), false);
  assert.equal(validAlarmRequestId("x".repeat(65)), false);
  assert.equal(validAlarmRequestId("has space 1234"), false);
});

test("plan facts for the dialog: station, system, counts, the stored ship or none", () => {
  assert.deepEqual(alarmPlanFacts(plan), { station: "Garay Terminal", system: "Deciat", distanceLy: 12.34, missions: 2, keptServer: 1, cargo: 4, passengers: 2, items: 1, storedShip: "Python", storedCargo: 20 });
  const bare = alarmPlanFacts({ dryRun: true, changed: false, replayed: false, requestId: null, destination: null, storedShip: null, missions: null });
  assert.deepEqual(bare, { station: "?", system: "?", distanceLy: null, missions: 0, keptServer: 0, cargo: 0, passengers: 0, items: 0, storedShip: null, storedCargo: 0 });
});

test("a late answer of an earlier opening or another profile never lands in the open dialog", () => {
  const A1 = { open: 1, name: "Live" }, B2 = { open: 2, name: "Test" };
  // Opened for A, closed before the plan came, opened for B: A's plan is dropped, B's is taken.
  let d: AlarmDialog = alarmDialogReducer(ALARM_CLOSED, { type: "open", ...A1 });
  d = alarmDialogReducer(alarmDialogReducer(d, { type: "close" }), { type: "open", ...B2 });
  const loadingB = d;
  assert.deepEqual(alarmDialogReducer(d, { type: "planned", ...A1, reply: ok(plan) }), loadingB);
  assert.deepEqual(alarmDialogReducer(d, { type: "planned", open: 2, name: "Live", reply: ok(plan) }), loadingB);
  d = alarmDialogReducer(d, { type: "planned", ...B2, reply: ok(plan) });
  assert.equal(d.phase, "plan");
  d = alarmDialogReducer(d, { type: "confirm", newId: "b-request-01" });
  // An execute answer with another token changes nothing; the matching one finishes it.
  assert.deepEqual(alarmDialogReducer(d, { type: "executed", ...A1, reply: refused(409, "fleet_full") }), d);
  d = alarmDialogReducer(d, { type: "executed", ...B2, reply: ok({ ...plan, dryRun: false, changed: true }) });
  assert.equal(d.phase, "done");
  assert.equal(d.phase === "done" && d.name, "Test");
});
