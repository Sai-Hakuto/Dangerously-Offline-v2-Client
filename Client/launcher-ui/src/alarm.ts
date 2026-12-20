// Alarm mode (commander rescue, docs/ALARM-MODE.md on development): the launcher's logic without React or the catalogues, so
// node --test can run it (src/alarm.test.ts). Owner decisions 2026-12-03: a button plus an automatic offer after 2 failed logins in a row
// (status.offerAlarm); nothing happens without the player's confirmation; ONE requestId per confirmation, reused on a retry of that
// confirmation and never replaced by an automatic retry; hidden when the server answers 404; disabled with a reason while the game runs.
// Display texts are not here: the UI maps the keys below to tr("...") literals (the catalogue extractor needs literal first arguments).

/** The sidecar's reply (AdminReply shape): `status` 0 = the server could not be reached; a refusal by the server is a normal reply. */
export interface AlarmReply<T = unknown> { ok: boolean; status: number; data?: T | null; error?: string | null; code?: string | null; retryAfter?: number | null }

export interface AlarmLastRescue { requestId: string; at: number; marketId: number; stationName: string | null; systemName: string | null; sidewinderId: number | null }
/** `operation: "status"` (section 5). */
export interface AlarmStatus {
  schema?: number; loginFailures: number; offerAlarm: boolean; offerThreshold?: number; pendingLogin?: boolean; online: boolean;
  lastRescue?: AlarmLastRescue | null;
}
export interface AlarmDestination { systemAddress?: number; systemName: string | null; marketId?: number; stationName: string | null; stationType?: string | null; distanceLy?: number | null }
/** `operation: "rescue"`: the plan (dryRun true) or the executed result (dryRun false; `replayed` when the same requestId came again). */
export interface AlarmPlan {
  schema?: number; dryRun: boolean; changed: boolean; replayed: boolean; requestId: string | null;
  destination: AlarmDestination | null;
  missions?: { missionId: number; family?: string | null }[] | null;
  keptServerMissions?: { missionId: number; kind?: string | null }[] | null;
  missionCargoUnits?: number | null; passengers?: number | null; missionItems?: number | null;
  storedShip?: { vesselId: number; type: string | null; cargoUnits?: number | null } | null;
  sidewinder?: { vesselId: number } | null;
  reset?: string[] | null; backup?: string | null;
}

// ---------------------------------------------------------------- what the launcher knows per profile

/** "unknown": no status read yet (no password, server not reached); "hidden": the server answered 404 (switch off or no route). */
export type AlarmAvailability = "unknown" | "available" | "hidden";
export interface AlarmKnown { availability: AlarmAvailability; status: AlarmStatus | null; needsPassword: boolean }
export const ALARM_UNKNOWN: AlarmKnown = { availability: "unknown", status: null, needsPassword: false };

/** The next known state after a status reply. Only a 404 hides the feature; an unreachable or throttled server keeps what was known. */
export function alarmAfterStatus(prev: AlarmKnown, reply: AlarmReply<AlarmStatus>): AlarmKnown {
  if (reply.ok && reply.data) return { availability: "available", status: reply.data, needsPassword: false };
  if (reply.status === 404) return { availability: "hidden", status: null, needsPassword: false };
  if (reply.status === 401) return { ...prev, needsPassword: true };
  return prev;
}

/** The status read right after the game exits can still say online (the server notices the session end a moment later): read once more. */
export function alarmNeedsSecondRead(reply: AlarmReply<AlarmStatus>): boolean {
  return reply.ok === true && !!reply.data && (reply.data.online || reply.data.pendingLogin === true);
}

/** Why the button is disabled now, or null. Order: the game process, a check/start of this launcher, the server's live session. */
export type AlarmBlock = "game_running" | "busy" | "online" | null;
export interface AlarmContext { remote: boolean; gameRunning: boolean; sessionBusy: boolean; dismissed: boolean }
export interface AlarmView { visible: boolean; offer: boolean; block: AlarmBlock; needsPassword: boolean }

export function alarmView(known: AlarmKnown | undefined, ctx: AlarmContext): AlarmView {
  const k = known ?? ALARM_UNKNOWN;
  const visible = ctx.remote && k.availability !== "hidden";
  const block: AlarmBlock = ctx.gameRunning ? "game_running" : ctx.sessionBusy ? "busy" : k.status?.online ? "online" : null;
  // The offer is for a commander who failed to log in: not while the game is up (it may still be loading), not after "not now".
  const offer = visible && k.status?.offerAlarm === true && !ctx.dismissed && !ctx.gameRunning && !ctx.sessionBusy;
  return { visible, offer, block, needsPassword: k.needsPassword };
}

// ---------------------------------------------------------------- refusals in plain words (keys; the UI holds the texts)

export type AlarmIssue =
  | "online" | "no_save" | "no_destination" | "fleet_full" | "request_id_required" | "rescue_refused" | "unavailable"
  | "no_password" | "password_rejected" | "wrong_password" | "throttled" | "unreachable" | "rejected" | "server_error";

export function alarmIssue(reply: AlarmReply): AlarmIssue {
  const code = reply.code ?? "";
  switch (reply.status) {
    case 0: return "unreachable";
    case 404: return "unavailable";
    case 401: return code === "no_password" ? "no_password" : code === "password_rejected" ? "password_rejected" : "wrong_password";
    case 429: return "throttled";
    case 400: return "rejected";
    case 409:
      return code === "online" || code === "no_save" || code === "no_destination" || code === "fleet_full" || code === "request_id_required" || code === "rescue_refused"
        ? code : "server_error";
    default: return "server_error";
  }
}

/** After a failed execute: the outcome is unknown (nothing or everything was written), so the retry must carry the same requestId. */
export function alarmOutcomeUnknown(issue: AlarmIssue): boolean { return issue === "unreachable" || issue === "throttled" || issue === "server_error"; }
/** A retry of the same confirmation makes sense (same requestId): unknown outcome, or the game was still open. */
export function alarmRetryable(issue: AlarmIssue): boolean { return alarmOutcomeUnknown(issue) || issue === "online"; }

/** One status or dry-run retry after a throttle that clears within 2 s (the server admits one call per address at a time). Never for execute. */
export function alarmRetryAfterThrottle(reply: AlarmReply): boolean { return reply.status === 429 && (reply.retryAfter ?? 9) <= 2; }

// ---------------------------------------------------------------- the confirmation dialog

/** Every open dialog carries `open` (a number that grows with each opening) and the profile `name` it was opened for: a late answer
 *  of an earlier opening or another profile (planned / executed with another token) is dropped and never lands in this dialog. */
export interface AlarmToken { open: number; name: string }
export type AlarmDialog =
  | { phase: "closed" }
  | ({ phase: "loading" } & AlarmToken)
  | ({ phase: "planError"; issue: AlarmIssue; detail: string | null } & AlarmToken)
  | ({ phase: "plan"; plan: AlarmPlan; requestId: string | null } & AlarmToken)
  | ({ phase: "executing"; plan: AlarmPlan; requestId: string } & AlarmToken)
  | ({ phase: "failed"; plan: AlarmPlan; requestId: string; issue: AlarmIssue; detail: string | null } & AlarmToken)
  | ({ phase: "done"; plan: AlarmPlan; result: AlarmPlan } & AlarmToken);

export type AlarmAction =
  /** A new confirmation for profile `name`; `open` must be greater than any earlier one (the caller keeps a counter). */
  | ({ type: "open" } & AlarmToken)
  | ({ type: "planned"; reply: AlarmReply<AlarmPlan> } & AlarmToken)
  /** The player pressed Confirm (or Retry). `newId` is used only when this confirmation has no requestId yet. */
  | { type: "confirm"; newId: string }
  | ({ type: "executed"; reply: AlarmReply<AlarmPlan> } & AlarmToken)
  | { type: "close" };

export const ALARM_CLOSED: AlarmDialog = { phase: "closed" };

/** True when `action` answers the dialog's current opening (same opening number and profile). */
export function alarmSameOpening(state: AlarmDialog, token: AlarmToken): boolean {
  return state.phase !== "closed" && state.open === token.open && state.name === token.name;
}

export function alarmDialogReducer(state: AlarmDialog, action: AlarmAction): AlarmDialog {
  switch (action.type) {
    case "open":
      // A new confirmation: any earlier requestId is gone with the closed dialog.
      return state.phase === "closed" || state.phase === "done" || state.phase === "planError"
        ? { phase: "loading", open: action.open, name: action.name } : state;
    case "planned": {
      if (state.phase !== "loading" || !alarmSameOpening(state, action)) return state;
      const token = { open: state.open, name: state.name };
      return action.reply.ok && action.reply.data
        ? { phase: "plan", plan: action.reply.data, requestId: null, ...token }
        : { phase: "planError", issue: alarmIssue(action.reply), detail: action.reply.error ?? null, ...token };
    }
    case "confirm":
      if (state.phase === "plan") return { phase: "executing", plan: state.plan, requestId: state.requestId ?? action.newId, open: state.open, name: state.name };
      if (state.phase === "failed" && alarmRetryable(state.issue)) return { phase: "executing", plan: state.plan, requestId: state.requestId, open: state.open, name: state.name };
      return state;
    case "executed": {
      if (state.phase !== "executing" || !alarmSameOpening(state, action)) return state;
      const token = { open: state.open, name: state.name };
      return action.reply.ok && action.reply.data
        ? { phase: "done", plan: state.plan, result: action.reply.data, ...token }
        : { phase: "failed", plan: state.plan, requestId: state.requestId, issue: alarmIssue(action.reply), detail: action.reply.error ?? null, ...token };
    }
    case "close":
      // Never while the rescue is on its way: its answer must land in this dialog.
      return state.phase === "executing" ? state : ALARM_CLOSED;
  }
}

/** The requestId the next execute call carries: the dialog's own (set by the confirm action). */
export function alarmRequestId(state: AlarmDialog): string | null { return state.phase === "executing" ? state.requestId : null; }

const ID_PATTERN = /^[A-Za-z0-9_-]{8,64}$/;
export function validAlarmRequestId(id: string | null | undefined): boolean { return typeof id === "string" && ID_PATTERN.test(id); }

/** A fresh requestId (a UUID: 36 characters of [0-9a-f-], inside the server's 8-64 [A-Za-z0-9_-] rule). */
export function newAlarmRequestId(random: () => string = defaultRandom): string {
  const id = random();
  return validAlarmRequestId(id) ? id : fallbackId();
}
function defaultRandom(): string {
  const c = (globalThis as { crypto?: { randomUUID?: () => string } }).crypto;
  return typeof c?.randomUUID === "function" ? c.randomUUID() : fallbackId();
}
function fallbackId(): string {
  let s = "alarm-";
  for (let i = 0; i < 24; i++) s += Math.floor(Math.random() * 36).toString(36);
  return s;
}

// ---------------------------------------------------------------- the plan in numbers (the UI words them)

export interface AlarmPlanFacts {
  station: string; system: string; distanceLy: number | null; missions: number; keptServer: number;
  cargo: number; passengers: number; items: number; storedShip: string | null; storedCargo: number;
}
export function alarmPlanFacts(plan: AlarmPlan): AlarmPlanFacts {
  const n = (v: number | null | undefined) => (typeof v === "number" && Number.isFinite(v) && v > 0 ? v : 0);
  return {
    station: plan.destination?.stationName || "?",
    system: plan.destination?.systemName || "?",
    distanceLy: typeof plan.destination?.distanceLy === "number" && Number.isFinite(plan.destination.distanceLy) ? plan.destination.distanceLy : null,
    missions: plan.missions?.length ?? 0,
    keptServer: plan.keptServerMissions?.length ?? 0,
    cargo: n(plan.missionCargoUnits), passengers: n(plan.passengers), items: n(plan.missionItems),
    storedShip: plan.storedShip ? plan.storedShip.type || "?" : null,
    storedCargo: n(plan.storedShip?.cargoUnits),
  };
}
