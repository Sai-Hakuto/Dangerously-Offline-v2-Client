// EDO Launcher UI — single-file SPA (sptmm layout: one App.tsx with #regions, one index.css with tokens).
// Look: concept A «Кино» (concepts/A-cinematic, tokens.css). Contract: testing_tools/LauncherDesign/REWORK-SPEC.md §3.
// All backend access goes through the Backend interface: TauriBackend (sidecar HTTP + SSE, Rust invoke) or
// DemoBackend (fake data for the browser and screenshots). Passwords live only in the password field state.

import { Fragment, useCallback, useEffect, useLayoutEffect, useMemo, useReducer, useRef, useState } from "react";
import { GalaxyDirector, type DirectorReply, type DirectorRequest } from "./GalaxyDirector";
import { Dropdown } from "./Dropdown";
import { useAdminHelp } from "./AdminHelp";
import { canToggleMod, modMethod, packageIssue, type ModAction, type ModsView, type ProfileMod } from "./profileMods";
import "./profileMods.css";
import { adminAvailability, baseValue, boolValue, displayValue, invalidDraft, optionLabel, readOnlyHint, settingSummary, writeBool } from "./adminSettings";
import type { FormEvent, KeyboardEvent as ReactKeyboardEvent, ReactNode, RefObject } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { FOCUSABLE, trapFocusTarget } from "./focus";
import {
  crashCause, crashKey, formatSize, initialSelection, selectedIds, selectionBytes, showCrashBanner, toggleSelection,
  type CrashReportPreview, type CrashReportResult, type CrashRunView,
} from "./crashReport";
import {
  balances, blockOf, draftOf, fillable, fillGroup, groupCapacity, heldShips, materialBlock, pilotChanges, pilotIssue, shipChoices, validAmount,
  type Balance, type MaterialGroup, type PilotBlock, type PilotDraft, type PilotIssue, type PilotReply, type PilotRequest, type PilotSnapshot, type PilotSystem,
} from "./testPilot";
import {
  ALARM_CLOSED, ALARM_UNKNOWN, alarmAfterStatus, alarmDialogReducer, alarmNeedsSecondRead, alarmOutcomeUnknown, alarmPlanFacts,
  alarmRetryAfterThrottle, alarmRetryable, alarmView, newAlarmRequestId,
  type AlarmAction, type AlarmBlock, type AlarmDialog, type AlarmIssue, type AlarmKnown, type AlarmPlan, type AlarmReply, type AlarmStatus,
} from "./alarm";
import { openUninstallDialog, updateBanner, updateNotes, updatePolling, updateProgress, updateSize, type UpdateInstallReply, type UpdateView } from "./update";
import { resolveUiLanguage, setUiLanguage, tr, uiLanguage, UI_LANGUAGE_SETTINGS, type UiLanguageSetting } from "./i18n";
// Concept A «Кино»: the pre-rendered nebula, star corona and planet limb (testing_tools/launcher-backdrop renders it; ~25 KB).
import backdropUrl from "./assets/backdrop.webp";

//#region §1 — Data contract (must match the C# sidecar and the Rust shell)

export type Lang = "" | "ru" | "en" | "de" | "fr" | "es" | "pt-BR";

export interface RemoteSolo { address: string; certificateSha256: string; email: string }

/** Sidecar ServerPlacement: the server in owner words. 48081 = live, 48091 = test (docs/TEST-INSTANCE.md). `offline` = the old profile type
 *  without a server (shown, no longer started). `local`: the server runs on this PC; the sidecar decides (ServerPlacement.IsLocal). */
export type ServerRole = "live" | "test" | "other" | "offline";
export interface ServerPlacement { role: ServerRole; label: string; host: string; port: number | null; short: string; local?: boolean }
/** Sidecar ClientPlacement: the game copy and the EDO client build a profile runs. `foreignBuild`: another package's client folder. */
export interface ClientPlacement { gameExecutable: string; gameRoot: string; buildDirectory: string; buildPackage: string | null; buildRevision: string | null; foreignBuild: boolean }
export interface ProfileDefaults { buildDirectory: string; gameExecutable: string }
/** The running launcher package (launcher-package.json next to the exe, else its folder name). */
export interface LauncherInfo { label: string; revision: string | null; directory: string }

export interface LaunchProfile {
  name: string;
  buildDirectory: string;
  workspace: string;
  account: string;
  gameExecutable: string;
  gameLanguage: Lang;
  remoteSolo?: RemoteSolo | null;
  [k: string]: unknown; // other fields pass through untouched when editing
}

/** `legacyServerKey`: the vault key an older launcher used for the same server + e-mail (null when it equals serverKey or is unknown).
 *  Rust looks a saved password up under serverKey first, then under the legacy key. */
export interface ProfileView {
  modsAvailable?: boolean;
  /** Chance of a core asteroid per ring cell; null or absent = as in the original game. */
  coreChance?: number | null;
  name: string; remote: boolean; serverKey: string | null; legacyServerKey: string | null;
  initials: string; subtitle: string; profile: LaunchProfile;
  /** «Терминал командира (F10)»: per-profile settings kept by the sidecar (launcher state, not profiles.json). */
  terminal?: TerminalView | null;
  server?: ServerPlacement;
  /** The pilot (account e-mail, lower case): its profiles on other servers form the server switch and share the game language. */
  pilot?: string | null;
  client?: ClientPlacement | null;
}

/** The personal terminal's settings (sidecar TerminalSettings, camelCase). */
export interface TerminalSettings { enabled: boolean; palette: number; customAccent: string; fullscreen: boolean; minimised: boolean; opacity: number; scale: number; scanlines: boolean; summonsMark: boolean; shortSums: boolean; hotkey: string }
/** `unavailable`: why this profile cannot run the terminal (no server, missing or changed add-on folder); null when it can. */
export interface TerminalView { settings: TerminalSettings; unavailable: string | null; gameAccent: string }
/** `palette`: 0..5 presets (TerminalSettings.PresetCount), 16 «Как в игре» (a new profile's default), 17 the custom colour. */
export const PALETTE_GAME = 16, PALETTE_CUSTOM = 17;
const TERMINAL_PRESETS = (): string[] => [tr("Янтарь"), tr("Лёд"), tr("Зелень"), tr("Фиолет"), tr("Коралл"), tr("Серебро")];
export const DEFAULT_TERMINAL: TerminalSettings = { enabled: true, palette: PALETTE_GAME, customAccent: "", fullscreen: false, minimised: false, opacity: 0.94, scale: 1.15, scanlines: true, summonsMark: true, shortSums: false, hotkey: "F10" };

export type SessionState = "idle" | "checking" | "starting" | "running" | "stopping" | "stopped" | "failed";
export interface SessionView { state: SessionState; profile: string | null; message: string | null; startedAt: string | null; exitCode: number | null }

export type StepStatus = "pending" | "active" | "done" | "failed" | "skipped";
export type StepId = "checks" | "password" | "settings" | "game";
export interface Step { id: StepId; title: string; status: StepStatus; detail: string }

export type CheckStatus = "pending" | "checking" | "passed" | "failed" | "skipped";
export interface CheckItem { id: string; title: string; status: CheckStatus; detail: string }

export type LogKind = "out" | "err" | "warn" | "info" | "attempt";
export interface LogLine { at: string; text: string; kind: LogKind }

export interface Summary {
  commander: string;
  credits: number | null;
  ship: { type: string; name: string | null; ident: string | null } | null;
  location: { system: string | null; station: string | null; docked: boolean } | null;
  at: string;
  stale: boolean;
  /** The server said this account is an administrator: the «Сервер» tab shows only then. */
  administrator?: boolean;
  /** The server runs on this PC and lets this pilot edit the own save: the pilot editor is offered. An older server never says so. */
  pilotEditor?: boolean;
}

// The server admin tab (docs/SERVER-ADMIN-TAB.md). Mirrors ServerSettingsAdmin.View; values are always text, null = not set.
export type AdminOperation = "read" | "stage" | "discard" | "apply" | "restart" | "registration"
  | "local.start" | "local.stop"
  | "mods.read" | "mods.upload" | "mods.stage" | "mods.discard" | "mods.apply";
import type { AdminSetting, AdminBlocked } from "./adminSettings";
export type { AdminSetting, AdminBlocked } from "./adminSettings";
export type AdminRestartBlocked = "in_progress" | "helper_unavailable" | "players_online" | null;
export interface AdminLastResult { id: string | null; action?: "apply" | "restart" | null; status: string | null; code: string | null; at: string | null; changes?: { name: string; old: string | null; new: string | null }[] | null }
export interface AdminView {
  format: string; revision: string; onlinePlayers: number; helperAvailable: boolean; contractMatches: boolean;
  applying: "requested" | "claimed" | null; applyingAction?: "apply" | "restart" | null; pendingCount: number; pendingStale: boolean; canApply: boolean; blocked: AdminBlocked;
  /** Absent on a server older than the restart button. */
  canRestart?: boolean; restartBlocked?: AdminRestartBlocked;
  settings: AdminSetting[]; lastResult: AdminLastResult | null; result?: "requested" | "waiting_players";
}
/** `status` 0 = the server could not be reached. A refusal by the server is a normal reply. */
/** Server mod sets (docs/mods/SERVER-MODS-S1.md 5): the package rows of a set manifest and the admin view of mods.read. */
export interface ServerModPackage { sha256: string; bytes: number; id: string; version: string; title: string; author?: string; effect?: string; parts?: string[] }
export interface ServerModOutput { relPath: string; sha256: string; size: number; integrity: "owner-tested" | "lab-unverified" }
export interface ServerModManifest { revision: number; createdUtc: string; gameplaySetId: string; lab: boolean; packages: ServerModPackage[]; clientOutputs: ServerModOutput[] }
export interface ServerModsView {
  format: string; onlinePlayers: number;
  active: { revision: number; manifestSha256: string; activatedUtc: string | null; manifest: ServerModManifest } | null;
  pending: { revision: number; manifestSha256: string; stagedUtc: string; baseRevision: number; manifest: ServerModManifest } | null;
  limits?: { setBytes: number; packages: number };
  lastResult?: { action: string; status: string; revision: number; at: string } | null;
}
export interface ServerModLibrary { packages: ServerModPackage[]; rejected: { file: string; reason: string }[] }
export interface ServerModCompose { packages: ServerModPackage[]; bytes: number; outputs: number; lab: boolean; gameplaySetId: string }
export interface ServerModsNotice { required: boolean; text: string | null; packages: number; bytes: number; revision: number }

export interface AdminReply { ok: boolean; status: number; data?: AdminView | null; error?: string | null; code?: string | null; retryAfter?: number | null }
export interface AdminRequest { name: string; serverKey: string | null; password: string | null; operation: AdminOperation; arguments?: Record<string, unknown> }

/** Alarm mode (docs/ALARM-MODE.md): the password (typed, else the saved one) is handled by Rust like the admin tab's. */
export interface AlarmRequest { name: string; serverKey: string | null; password: string | null; operation: "status" | "rescue"; dryRun: boolean; requestId: string | null }

export interface Health { online: boolean; players: number | null; protocol: number | null; mode: string | null; error: string | null; canControlLocal?: boolean }

/** The save gate S1 (sidecar PilotSaveView, RELEASE-ONBOARDING-SPEC.md 2.4): the official journals folder of a profile.
 *  `commander` is shown on this screen only (never logged); `message` is the name-free line the checks use. */
export interface PilotSave {
  folder: string; defaultFolder: boolean; found: boolean; journalCount: number; newest: string | null; commander: string | null;
  message: string; developerOverride: boolean; localTestPilot?: boolean;
}

export interface LauncherState {
  profiles: ProfileView[];
  selected: string | null;
  session: SessionView;
  steps: Step[];
  checks: CheckItem[];
  log: LogLine[];
  loadError: string | null;
  /** Profiles a merge could not add (the 64-profile limit), with the backup that still holds them. */
  notice?: string | null;
  launcher?: LauncherInfo | null;
  /** EDO's interface language (launcher-wide): auto, en or ru (an older launcher may have stored lt, et or lv: read as auto). The launcher's own texts (src/i18n.ts) and, from the next
   *  launch, the terminal and the server's terminal texts. Absent (an older sidecar): auto. */
  uiLanguage?: string | null;
  /** The last game run when it crashed and no run is active (docs/release/CRASH-REPORT-SPEC.md). Absent (an older sidecar): none. */
  crash?: CrashRunView | null;
}

export interface SidecarInfo { baseUrl: string; token: string }
export interface PlayRequest { name: string; serverKey: string | null; legacyServerKey: string | null; password: string | null; remember: boolean }
/** `serverKey`: the vault key Rust saved the password under (informational). */
export interface PlayResult { ok: boolean; authenticated: boolean; message: string | null; serverKey?: string | null; warning?: string | null }
/** Rust `refresh_summary`: `savedPasswordRejected` = the server answered 401 to the saved password (Rust then stops retrying it). */
export interface RefreshResult { summary: Summary | null; savedPasswordRejected: boolean }

// Self-registration (MP-10). Mirrors Launcher.Core RemoteRegistration.cs (RegistrationChoice / RegistrationOptions).
export interface Choice { id: string; displayName: string; available: boolean; reason: string | null; detail: string | null }
export interface RegistrationOptions {
  mode: "off" | "open" | "invite"; inviteRequired: boolean; genders: string[]; starts: Choice[]; ships: Choice[];
  startingCredits: number | null; nameMinLength: number; nameMaxLength: number; namePattern: string | null;
  passwordMinLength: number; passwordMaxLength: number;
}
export interface ProbeResult { address: string; pin: string }
export type RegisterCode =
  | "invalidInput" | "pinMismatch" | "unreachable" | "closed" | "inviteRejected" | "duplicateEmail" | "duplicateName" | "duplicate"
  | "rejected" | "tooLarge" | "rateLimited" | "serverError" | "badResponse";
/** The password goes only to the Rust `register` command (never to the sidecar HTTP API). */
export interface RegisterRequest {
  address: string; pin: string; email: string; password: string; commanderName: string; gender: string;
  startId: string; shipId: string; inviteCode: string | null; remember: boolean; templateName: string | null;
}
export type RegisterResult =
  | { ok: true; profile: ProfileView; commanderName: string; email: string; passwordSaved: boolean }
  | { ok: false; error: string; code: string; retryAfter: number | null };
export type CloseAction = "stop" | "tray" | "cancel";

// Setup checklist (RELEASE-ONBOARDING-SPEC.md 2.1, 4.6). Mirrors Launcher.Host LauncherHost.Setup.cs (SetupView and friends).
/** ok, bad, wait (not done yet), locked (an earlier step is not done), later (a later version), info (done or set outside the launcher,
 *  e.g. by EDO Setup, and not re-checked by it: neither green nor red). */
export type SetupStepStatus = "ok" | "bad" | "wait" | "locked" | "later" | "info";
export interface SetupStep { number: number; id: string; title: string; status: SetupStepStatus; value: string; detail: string }
export interface SetupGame { folder: string | null; executable: string | null; ok: boolean; message: string }
/** `commander` is for this screen only (the sidecar never logs or stores it). */
export interface SetupSave { folder: string; defaultFolder: boolean; found: boolean; journalCount: number; newest: string | null; commander: string | null; message: string; localTestPilot?: boolean }
export interface ConnectionChange { profile: string; kind: "pin" | "address"; oldAddress: string; oldPin: string; newAddress: string; newPin: string }
export interface SetupServer {
  mode: string; host: string; port: number; address: string; pin: string; name: string | null; connectionString: string; registration: string | null;
  change: ConnectionChange | null; changeConfirmed: boolean; adminEmail: string | null; profile: string | null;
  /** A saved profile already playable on this server (the administrator's, else one with this host, port and pin), or null. */
  knownProfile: string | null;
}
export interface SetupCheck { id: string; title: string; status: SetupStepStatus; detail: string }
export interface SetupView {
  step: number; completed: boolean; autoOpen: boolean; steps: SetupStep[]; game: SetupGame; save: SetupSave | null; server: SetupServer | null;
  checks: SetupCheck[]; verified: boolean; shortcutAvailable: boolean; shortcutPath: string | null; note: string | null;
  /** «Done» opens the registration: only with a server chosen and no server profile saved yet. The sidecar decides. */
  registerNext: boolean;
}
export interface ConnectParse { host: string; port: number; address: string; pin: string; name: string | null; change: ConnectionChange | null }
export interface SetupServerRequest { mode: "existing" | "linux" | "windows"; connection?: string | null; address?: string | null; pin?: string | null; confirmChange?: boolean }
/** Rust `convert_old_profiles` (docs/release/OLD-PROFILES.md). done: `profile` replaced the old ones, `commander` when a pilot was made for it;
 *  blocked: `message` says why; none: this PC has no server of this installation, the player decides. */
export interface OldProfilesResult { state: "none" | "done" | "blocked"; profile?: string | null; commander?: string | null; message?: string | null; retry?: boolean }
/** Rust `setup_admin`: the sidecar's reply plus `passwordSaved`. */
export interface SetupAdminResult {
  ok: boolean; code: string | null; error: string | null; retryAfter: number | null; serverKey: string | null; profile: ProfileView | null;
  setup: SetupView | null; passwordSaved?: boolean;
}

const LOG_CAP = 2000;
const BUSY_STATES: SessionState[] = ["checking", "starting", "running", "stopping"];

//#endregion

//#region §2 — Formatting helpers (plain Russian)

const nf = new Intl.NumberFormat("ru-RU");
const pr = new Intl.PluralRules("ru-RU");
const dayMonth = {
  ru: new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short" }),
  en: new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short" }),
};

function plural(n: number, one: string, few: string, many: string): string {
  const k = pr.select(n);
  return k === "one" ? one : k === "few" ? few : many;
}

function fmtCredits(n: number): string { return tr("{0} кр", nf.format(n)); }

function pad2(n: number): string { return n < 10 ? `0${n}` : String(n); }

function parseDate(iso: string | null | undefined): Date | null {
  if (!iso) return null;
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? null : d;
}

function fmtClock(iso: string, seconds = true): string {
  const d = parseDate(iso);
  if (!d) return iso;
  return seconds ? `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}` : `${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

/** "12:40, 7 нояб." */
function fmtStamp(iso: string): string {
  const d = parseDate(iso);
  if (!d) return iso;
  return `${pad2(d.getHours())}:${pad2(d.getMinutes())}, ${dayMonth[uiLanguage() === "ru" ? "ru" : "en"].format(d)}`;
}

function fmtElapsed(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  return h > 0 ? `${h}:${pad2(m)}:${pad2(sec)}` : `${m}:${pad2(sec)}`;
}

function initialsOf(text: string): string {
  const words = text.replace(/^cmdr\s+/i, "").split(/[\s\-_.()«»"]+/).filter(Boolean);
  if (words.length === 0) return "?";
  const a = words[0][0] ?? "";
  const b = words.length > 1 ? words[1][0] ?? "" : words[0][1] ?? "";
  return (a + b).toUpperCase();
}

function fmtShip(s: Summary["ship"]): string | null {
  if (!s) return null;
  const model = shipSymbol(s.type) === "mediumsmuggler01" ? "Copperhead" : s.type;
  return `${model}${s.name ? ` «${s.name}»` : ""}${s.ident ? ` · ${s.ident}` : ""}`;
}

function shortPath(p: string, keep = 2): string {
  if (!p) return "—";
  const parts = p.split(/[\\/]+/).filter(Boolean);
  if (parts.length <= keep + 1) return p;
  return `…\\${parts.slice(-keep).join("\\")}`;
}

/** A path that wraps only after a separator (never inside a folder name); the text and its copy stay the full path. */
function pathBreaks(p: string): ReactNode {
  return p.split(/(?<=[\\/])/).map((part, i) => <Fragment key={i}>{i > 0 && <wbr />}{part}</Fragment>);
}

function hostOf(address: string): string {
  try { return new URL(address).host; } catch { return address; }
}

function shortPin(pin: string): string {
  const hex = pin.replace(/[^0-9a-f]/gi, "");
  return hex.length > 16 ? `${hex.slice(0, 8)}…${hex.slice(-6)}`.toUpperCase() : pin || "—";
}

const LANGS = (): { value: Lang; label: string }[] => [
  { value: "", label: tr("По умолчанию") },
  { value: "en", label: "English" },
  { value: "ru", label: tr("Русский") },
  { value: "de", label: "Deutsch" },
  { value: "fr", label: "Français" },
  { value: "es", label: "Español" },
  { value: "pt-BR", label: "Português (Brasil)" },
];
function langLabel(l: Lang | undefined): string { return LANGS().find(x => x.value === (l ?? ""))?.label ?? String(l); }

const oldTypeLabel = () => tr("Старый тип, не поддерживается");
/** The type of a profile in player words; the only place that names it. */
function soloLabel(v: ProfileView): string {
  return !v.remote ? oldTypeLabel() : serverOf(v).local ? tr("Локальный сервер") : tr("Удалённый сервер");
}

/** The view's server, or the same rule as the sidecar when an older sidecar sent none. */
function serverOf(v: ProfileView): ServerPlacement {
  if (v.server) return v.server;
  const address = v.profile.remoteSolo?.address;
  if (!address) return { role: "offline", label: oldTypeLabel(), host: "", port: null, short: oldTypeLabel() };
  let host = address, port: number | null = null;
  try { const u = new URL(address); host = u.hostname; port = u.port ? Number(u.port) : null; } catch { /* keep the raw address */ }
  if (port === 48081) return { role: "live", label: tr("Живой сервер"), host, port, short: tr("Живой сервер · 48081") };
  if (port === 48091) return { role: "test", label: tr("Тестовый сервер"), host, port, short: tr("Тестовый сервер · 48091") };
  const label = tr("Сервер {0}{1}", host, port ? `:${port}` : "");
  return { role: "other", label, host, port, short: label };
}

function shortRev(rev: string | null | undefined): string | null { return rev ? rev.slice(0, 8) : null; }

function errText(e: unknown): string {
  if (e instanceof Error) return e.message || tr("Неизвестная ошибка");
  if (typeof e === "string") return e;
  if (e && typeof e === "object" && typeof (e as { error?: unknown }).error === "string") return (e as { error: string }).error;
  return tr("Неизвестная ошибка");
}

function sleep(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise(resolve => {
    const t = setTimeout(resolve, ms);
    signal?.addEventListener("abort", () => { clearTimeout(t); resolve(); }, { once: true });
  });
}

//#endregion

//#region §3 — Backend interface

export interface BackendEvents {
  onState(state: LauncherState): void;
  onLog(line: LogLine): void;
  onSummary(name: string, summary: Summary | null): void;
  onHealth(name: string, health: Health): void;
  /** The event stream (re)connected: the UI re-reads GET /api/state before trusting it. */
  onOpen(): void;
  /** The stream dropped or could not connect; `failures` counts consecutive failures. */
  onDrop(failures: number): void;
}

export interface Backend {
  mods?(name: string, change?: ModAction): Promise<ModsView>;
  /** Server-owned mod sets (docs/mods/SERVER-MODS-S1.md): this PC's validated package library, import, the admin's dry run, and the
   *  one-time notice before a server's experimental mods. Absent in the demo backend. */
  serverModsLibrary?(): Promise<ServerModLibrary>;
  importServerMod?(file: File): Promise<ServerModPackage>;
  composeServerMods?(name: string, packages: string[]): Promise<ServerModCompose>;
  serverModsNotice?(name: string): Promise<ServerModsNotice>;
  acknowledgeServerMods?(name: string): Promise<unknown>;
  /** The signed update channel (docs/release/UPDATE-CHANNEL-SPEC.md). Absent in the demo backend. */
  updateState?(): Promise<UpdateView>;
  checkUpdate?(manual: boolean): Promise<UpdateView>;
  downloadUpdate?(): Promise<UpdateView>;
  installUpdate?(): Promise<UpdateInstallReply>;
  openUninstall?(): Promise<UpdateInstallReply>;
  readonly kind: "tauri" | "demo";
  getState(): Promise<LauncherState>;
  subscribe(events: BackendEvents, signal: AbortSignal): void;
  /** The launcher's own client folder and a known game file for a new profile; "" = the player has to choose. */
  profileDefaults(): Promise<ProfileDefaults>;
  /** The folder holds the game client files. */
  holdsClient(directory: string): Promise<boolean>;
  createProfile(profile: LaunchProfile): Promise<ProfileView>;
  updateProfile(name: string, profile: LaunchProfile, before?: LaunchProfile): Promise<ProfileView>;
  /** Saves the profile's terminal settings (refused with 409 while that profile's game runs). */
  setTerminal(name: string, terminal: TerminalSettings): Promise<ProfileView>;
  /** RU/EN on the main screen: the game language of this pilot on every server. Returns the profile names that changed. */
  setLanguage(name: string, language: Lang): Promise<string[]>;
  /** How often rings hold core asteroids, from the next start on; null = as in the original game. */
  setCoreChance(name: string, chance: number | null): Promise<ProfileView>;
  /** EDO's interface language (launcher-wide, launcher-state.json): auto, en or ru. Returns the stored setting. */
  setUiLanguage(language: UiLanguageSetting): Promise<UiLanguageSetting>;
  duplicateProfile(name: string): Promise<ProfileView>;
  deleteProfile(name: string): Promise<void>;
  selectProfile(name: string): Promise<void>;
  checkProfile(name: string): Promise<CheckItem[]>;
  health(name: string): Promise<Health>;
  /** The save gate: reads the profile's journals folder (read-only). */
  pilotSave(name: string): Promise<PilotSave>;
  /** Remembers the journals folder for this profile (null = the default Saved Games folder) and reads it again. */
  setPilotSaveFolder(name: string, folder: string | null): Promise<PilotSave>;
  summary(name: string): Promise<Summary | null>;
  stopSession(): Promise<void>;
  vaultHas(serverKey: string, legacyServerKey: string | null): Promise<boolean>;
  vaultForget(serverKey: string): Promise<void>;
  /** Refresh the commander card with the saved password (Rust reads it; the WebView never does). summary null = nothing saved. */
  refreshSummary(name: string, serverKey: string, legacyServerKey: string | null): Promise<RefreshResult>;
  play(request: PlayRequest): Promise<PlayResult>;
  /** The server admin tab. The password (typed, else the saved one) is handled by Rust; the WebView never sees a saved one. */
  admin(request: AdminRequest): Promise<AdminReply>;
  /** Alarm mode: status, the dry-run plan or the executed rescue. Never throws: a failed call is status 0 (outcome unknown for an execute). */
  alarm(request: AlarmRequest): Promise<AlarmReply>;
  /** The pilot editor. `password` null: Rust uses the one saved in Windows. */
  testPilot(name: string, serverKey: string, password: string | null, request: PilotRequest): Promise<PilotReply>;
  director(name:string,serverKey:string,password:string|null,request:DirectorRequest):Promise<DirectorReply>;
  /** Registration: the certificate pin the server presents now (the player compares it with the owner's). */
  registerProbe(address: string): Promise<ProbeResult>;
  /** Registration options over the pinned connection. Errors are ApiError with `code` (a RegisterCode) and `retryAfter`. */
  registerOptions(address: string, pin: string): Promise<RegistrationOptions>;
  register(request: RegisterRequest): Promise<RegisterResult>;
  /** Turns the profiles of the old type into a pilot on the server of this PC. The password never reaches the WebView. */
  convertOldProfiles(): Promise<OldProfilesResult>;
  /** The setup checklist (sidecar state in the profiles folder, setup\wizard.json). Refusals are ApiError 409 with `code`
   *  (blocked, later, knownChange, unavailable). */
  setup(): Promise<SetupView>;
  setupGame(folder: string): Promise<SetupView>;
  setupSave(folder: string | null): Promise<SetupView>;
  setupServer(request: SetupServerRequest): Promise<SetupView>;
  /** «Я администратор»: the password goes to Rust, which saves it only when the server confirmed an administrator and `remember`. */
  setupAdmin(email: string, password: string, remember: boolean): Promise<SetupAdminResult>;
  setupVerify(): Promise<SetupView>;
  setupShortcut(): Promise<SetupView>;
  setupFinish(): Promise<SetupView>;
  setupNavigate(action: "reopen" | "close" | "step", step?: number): Promise<SetupView>;
  connectParse(text: string): Promise<ConnectParse>;
  /** Rust asks before closing the window while the game runs; the UI answers with confirmClose. Tauri only. */
  onCloseRequested(handler: () => void, signal: AbortSignal): void;
  confirmClose(action: CloseAction): Promise<void>;
  gameRunning(): Promise<boolean>;
  openFolder(path: string): Promise<void>;
  /** The crash report's file list (docs/release/CRASH-REPORT-SPEC.md): nothing is written yet. 409 while a game runs. */
  crashReportPreview(): Promise<CrashReportPreview>;
  /** Writes the zip with the ticked ids of that preview into the player's Documents\EDO\crash-reports. Never sends it anywhere. */
  buildCrashReport(planId: string, include: string[]): Promise<CrashReportResult>;
  closeSplash(): Promise<void>;
  restartSidecar(): Promise<void>;
}

export class ApiError extends Error {
  status: number;
  /** Machine-readable `code` from the sidecar's error body (e.g. a RegisterCode), when it sent one. */
  code: string | null;
  retryAfter: number | null;
  /** For a setup `knownChange` refusal: the old and new address and fingerprint (spec 3.1). */
  change: ConnectionChange | null;
  constructor(message: string, status: number, code: string | null = null, retryAfter: number | null = null, change: ConnectionChange | null = null) {
    super(message); this.name = "ApiError"; this.status = status; this.code = code; this.retryAfter = retryAfter; this.change = change;
  }
}

//#endregion

//#region §4 — SSE reader (fetch + ReadableStream; EventSource cannot send the Authorization header)

async function readSse(body: ReadableStream<Uint8Array>, onEvent: (event: string, data: string) => void, signal: AbortSignal): Promise<void> {
  const reader = body.getReader();
  const decoder = new TextDecoder();
  let buf = "";
  let pendingCr = "";
  const abort = () => { reader.cancel().catch(() => {}); };
  signal.addEventListener("abort", abort, { once: true });
  try {
    for (;;) {
      const { value, done } = await reader.read();
      if (done) break;
      let chunk = pendingCr + decoder.decode(value, { stream: true });
      pendingCr = "";
      if (chunk.endsWith("\r")) { pendingCr = "\r"; chunk = chunk.slice(0, -1); } // a CRLF may be split across chunks
      buf += chunk.replace(/\r\n?/g, "\n");
      let idx: number;
      while ((idx = buf.indexOf("\n\n")) >= 0) {
        const block = buf.slice(0, idx);
        buf = buf.slice(idx + 2);
        let event = "message";
        const data: string[] = [];
        for (const line of block.split("\n")) {
          if (!line || line.startsWith(":")) continue;
          const colon = line.indexOf(":");
          const field = colon < 0 ? line : line.slice(0, colon);
          let v = colon < 0 ? "" : line.slice(colon + 1);
          if (v.startsWith(" ")) v = v.slice(1);
          if (field === "event") event = v;
          else if (field === "data") data.push(v);
        }
        if (data.length > 0) onEvent(event, data.join("\n"));
      }
    }
  } finally {
    signal.removeEventListener("abort", abort);
  }
}

function dispatchSse(events: BackendEvents, event: string, data: string): void {
  let payload: unknown;
  try { payload = JSON.parse(data); } catch { return; }
  if (!payload || typeof payload !== "object") return;
  switch (event) {
    case "state": events.onState(payload as LauncherState); break;
    case "log": events.onLog(payload as LogLine); break;
    case "summary": { const p = payload as { name: string; summary: Summary | null }; events.onSummary(p.name, p.summary ?? null); break; }
    case "health": { const p = payload as { name: string; health: Health }; if (p.health) events.onHealth(p.name, p.health); break; }
    default: break; // unknown events (e.g. "step") are ignored on purpose; "state" carries the steps
  }
}

//#endregion

//#region §5 — TauriBackend (sidecar HTTP with bearer token + Rust commands)

class TauriBackend implements Backend {
  serverModsLibrary() { return this.request<ServerModLibrary>("GET", "/api/server-mods/library"); }
  importServerMod(file: File) { return this.request<ServerModPackage>("POST", "/api/server-mods/library", file); }
  composeServerMods(name: string, packages: string[]) {
    return this.request<ServerModCompose>("POST", `/api/profiles/${encodeURIComponent(name)}/server-mods/compose`, { packages });
  }
  serverModsNotice(name: string) { return this.request<ServerModsNotice>("GET", `/api/profiles/${encodeURIComponent(name)}/server-mods/notice`); }
  updateState() { return this.request<UpdateView>("GET", "/api/update"); }
  checkUpdate(manual: boolean) { return this.request<UpdateView>("POST", "/api/update/check", { manual }); }
  downloadUpdate() { return this.request<UpdateView>("POST", "/api/update/download"); }
  installUpdate() { return this.request<UpdateInstallReply>("POST", "/api/update/install"); }
  openUninstall() { return this.request<UpdateInstallReply>("POST", "/api/setup/uninstall"); }
  acknowledgeServerMods(name: string) { return this.request<unknown>("POST", `/api/profiles/${encodeURIComponent(name)}/server-mods/notice`, {}); }
  mods(name: string, change?: ModAction) {
    return this.request<ModsView>(modMethod(change), `${this.p(name)}/mods`, change);
  }
  readonly kind = "tauri" as const;
  private info: Promise<SidecarInfo> | null = null;

  /** sidecar_info is re-read after any connection failure: a restarted sidecar has a new port and token. */
  private sidecar(): Promise<SidecarInfo> {
    if (!this.info) {
      this.info = invoke<SidecarInfo>("sidecar_info").catch(e => { this.info = null; throw new ApiError(errText(e), 0); });
    }
    return this.info;
  }

  private async url(path: string): Promise<{ url: string; token: string }> {
    const info = await this.sidecar();
    return { url: info.baseUrl.replace(/\/+$/, "") + path, token: info.token };
  }

  private async request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const { url, token } = await this.url(path);
    const headers: Record<string, string> = { Authorization: `Bearer ${token}`, Accept: "application/json" };
    if (body !== undefined) headers["Content-Type"] = body instanceof Blob ? "application/octet-stream" : "application/json";
    let res: Response;
    try {
      res = await fetch(url, { method, headers, body: body === undefined ? undefined : body instanceof Blob ? body : JSON.stringify(body), cache: "no-store" });
    } catch {
      this.info = null;
      throw new ApiError(tr("Служба лаунчера не отвечает"), 0);
    }
    if (res.status === 401) this.info = null;
    if (res.status === 204) return null as T;
    const text = await res.text();
    let data: unknown = null;
    if (text) { try { data = JSON.parse(text); } catch { data = null; } }
    if (!res.ok) {
      const o = data && typeof data === "object" ? data as { error?: unknown; code?: unknown; retryAfter?: unknown; change?: unknown } : {};
      const msg = typeof o.error === "string" ? o.error : tr("Служба лаунчера ответила ошибкой {0}", res.status);
      const change = o.change && typeof o.change === "object" ? o.change as ConnectionChange : null;
      throw new ApiError(msg, res.status, typeof o.code === "string" ? o.code : null, typeof o.retryAfter === "number" ? o.retryAfter : null, change);
    }
    return data as T;
  }

  getState() { return this.request<LauncherState>("GET", "/api/state"); }

  subscribe(events: BackendEvents, signal: AbortSignal): void {
    const loop = async () => {
      let failures = 0;
      while (!signal.aborted) {
        try {
          const { url, token } = await this.url("/api/events");
          const res = await fetch(url, { headers: { Authorization: `Bearer ${token}`, Accept: "text/event-stream" }, cache: "no-store", signal });
          if (!res.ok || !res.body) {
            if (res.status === 401) this.info = null;
            throw new ApiError(`events: ${res.status}`, res.status);
          }
          failures = 0;
          events.onOpen();
          await readSse(res.body, (ev, data) => dispatchSse(events, ev, data), signal);
        } catch {
          if (signal.aborted) return;
          this.info = null;
        }
        if (signal.aborted) return;
        failures++;
        events.onDrop(failures);
        await sleep(Math.min(10_000, 500 * 2 ** Math.min(failures, 5)), signal);
      }
    };
    void loop();
  }

  /** "." is encoded too: a name like "." / ".." or one ending in a dot must not be collapsed or trimmed by URL normalisation. */
  private p(name: string) { return `/api/profiles/${encodeURIComponent(name).replace(/\./g, "%2E")}`; }
  /** Saved passwords no profile uses any more after a rename / server change / delete (the sidecar decides which). Errors ignored. */
  private async forgetOrphans(keys: string[] | undefined) {
    for (const k of keys ?? []) await this.vaultForget(k).catch(() => { /* best effort */ });
  }
  profileDefaults() { return this.request<ProfileDefaults>("GET", "/api/profile-defaults"); }
  async holdsClient(directory: string) { return (await this.request<{ ok: boolean }>("POST", "/api/client-folder", { directory })).ok; }
  createProfile(profile: LaunchProfile) { return this.request<ProfileView>("POST", "/api/profiles", { profile }); }
  async updateProfile(name: string, profile: LaunchProfile, before?: LaunchProfile): Promise<ProfileView> {
    const { orphanedServerKeys, passwordFromServerKey, ...view } = await this.request<ProfileView & { orphanedServerKeys?: string[]; passwordFromServerKey?: string }>("PUT", this.p(name), { profile });
    if (passwordFromServerKey && view.serverKey) {
      try { await invoke("vault_copy", { fromServerKey: passwordFromServerKey, serverKey: view.serverKey }); }
      catch (e) {   // nobody knows this password: the profile goes back to the address that has it, so the next «Save» copies again
        if (before) await this.request("PUT", this.p(view.name), { profile: before }).catch(() => { /* the first error is the one to show */ });
        throw e;
      }
    }
    await this.forgetOrphans(orphanedServerKeys);
    return view;
  }
  duplicateProfile(name: string) { return this.request<ProfileView>("POST", `${this.p(name)}/duplicate`); }
  setTerminal(name: string, terminal: TerminalSettings) { return this.request<ProfileView>("PUT", `${this.p(name)}/terminal`, { terminal }); }
  async setLanguage(name: string, language: Lang) {
    const r = await this.request<{ changed?: string[] } | null>("PUT", `${this.p(name)}/language`, { language });
    return r?.changed ?? [];
  }
  setCoreChance(name: string, chance: number | null) { return this.request<ProfileView>("PUT", `${this.p(name)}/core-chance`, { chance }); }
  async setUiLanguage(language: UiLanguageSetting) {
    const r = await this.request<{ uiLanguage?: string } | null>("PUT", "/api/ui-language", { language });
    return (r?.uiLanguage ?? language) as UiLanguageSetting;
  }
  async deleteProfile(name: string) {
    const r = await this.request<{ deleted: boolean; orphanedServerKeys?: string[] } | null>("DELETE", this.p(name));
    await this.forgetOrphans(r?.orphanedServerKeys);
  }
  async selectProfile(name: string) { await this.request<unknown>("POST", "/api/select", { name }); }
  checkProfile(name: string) { return this.request<CheckItem[]>("POST", `${this.p(name)}/check`); }
  health(name: string) { return this.request<Health>("GET", `${this.p(name)}/health`); }
  pilotSave(name: string) { return this.request<PilotSave>("GET", `${this.p(name)}/pilot-save`); }
  setPilotSaveFolder(name: string, folder: string | null) { return this.request<PilotSave>("PUT", `${this.p(name)}/pilot-save`, { folder }); }
  summary(name: string) { return this.request<Summary | null>("GET", `${this.p(name)}/summary`); }
  async stopSession() { await this.request<unknown>("POST", "/api/session/stop"); }

  // Rust commands. Tauri maps camelCase argument keys to the snake_case Rust parameters (serverKey → server_key).
  vaultHas(serverKey: string, legacyServerKey: string | null) { return invoke<boolean>("vault_has", { serverKey, legacyServerKey }); }
  async vaultForget(serverKey: string) { await invoke("vault_forget", { serverKey }); }
  refreshSummary(name: string, serverKey: string, legacyServerKey: string | null) {
    return invoke<RefreshResult>("refresh_summary", { name, serverKey, legacyServerKey });
  }
  play(r: PlayRequest) {
    return invoke<PlayResult>("play", { name: r.name, serverKey: r.serverKey, legacyServerKey: r.legacyServerKey, password: r.password, remember: r.remember });
  }
  admin(r: AdminRequest) { return invoke<AdminReply>("admin_settings", { name: r.name, serverKey: r.serverKey, password: r.password, operation: r.operation, arguments: r.arguments ?? null }); }
  testPilot(name: string, serverKey: string, password: string | null, request: PilotRequest) {
    return invoke<PilotReply>("test_pilot", { name, serverKey, password, ...request });
  }
  director(name:string,serverKey:string,password:string|null,request:DirectorRequest){
    return invoke<DirectorReply>("director",{name,serverKey,password,request});
  }
  async alarm(r: AlarmRequest): Promise<AlarmReply> {
    try {
      return await invoke<AlarmReply>("alarm_mode", { name: r.name, serverKey: r.serverKey, password: r.password, operation: r.operation, dryRun: r.dryRun, requestId: r.requestId });
    } catch (e) { return { ok: false, status: 0, data: null, error: errText(e), code: "unreachable" }; }
  }
  registerProbe(address: string) { return this.request<ProbeResult>("POST", "/api/register/probe", { address }); }
  registerOptions(address: string, pin: string) { return this.request<RegistrationOptions>("POST", "/api/register/options", { address, pin }); }
  async register(r: RegisterRequest): Promise<RegisterResult> {
    // A rejected invoke (a Rust-side error string) is reported like any other failure, so the wizard always gets a code.
    try { return await invoke<RegisterResult>("register", { ...r }); }
    catch (e) { return { ok: false, error: errText(e), code: "serverError", retryAfter: null }; }
  }
  convertOldProfiles() { return invoke<OldProfilesResult>("convert_old_profiles"); }
  setup() { return this.request<SetupView>("GET", "/api/setup"); }
  setupGame(folder: string) { return this.request<SetupView>("POST", "/api/setup/game", { folder }); }
  setupSave(folder: string | null) { return this.request<SetupView>("POST", "/api/setup/save", { folder }); }
  setupServer(r: SetupServerRequest) { return this.request<SetupView>("POST", "/api/setup/server", r); }
  async setupAdmin(email: string, password: string, remember: boolean): Promise<SetupAdminResult> {
    // A rejected invoke (a sidecar refusal or a Rust-side error string) is reported as a failed check.
    try { return await invoke<SetupAdminResult>("setup_admin", { email, password, remember }); }
    catch (e) { return { ok: false, code: "serverError", error: errText(e), retryAfter: null, serverKey: null, profile: null, setup: null }; }
  }
  setupVerify() { return this.request<SetupView>("POST", "/api/setup/verify", {}); }
  setupShortcut() { return this.request<SetupView>("POST", "/api/setup/shortcut", {}); }
  setupFinish() { return this.request<SetupView>("POST", "/api/setup/finish", {}); }
  setupNavigate(action: "reopen" | "close" | "step", step?: number) {
    return this.request<SetupView>("POST", "/api/setup/navigate", { action, step: step ?? null });
  }
  connectParse(text: string) { return this.request<ConnectParse>("POST", "/api/connect/parse", { text }); }
  onCloseRequested(handler: () => void, signal: AbortSignal) {
    if (signal.aborted) return;
    const p = listen("close-requested", () => handler());
    p.catch(e => console.error("close-requested listen failed", e));
    signal.addEventListener("abort", () => { p.then(un => un()).catch(() => { /* already gone */ }); }, { once: true });
  }
  async confirmClose(action: CloseAction) { await invoke("confirm_close", { action }); }
  gameRunning() { return invoke<boolean>("game_running"); }
  async openFolder(path: string) { await invoke("open_folder", { path }); }
  crashReportPreview() { return this.request<CrashReportPreview>("GET", "/api/crash-report"); }
  buildCrashReport(planId: string, include: string[]) { return this.request<CrashReportResult>("POST", "/api/crash-report", { planId, include }); }
  async closeSplash() { await invoke("close_splash"); }
  async restartSidecar() { this.info = null; await invoke("restart_sidecar"); this.info = null; }
}

//#endregion

//#region §6 — DemoBackend (browser preview + screenshots; placeholder data only)

/** Forced registration-wizard screens (?demo=wizard1 … wizard-closed). */
type WizardDemo =
  | "wizard1" | "wizard2" | "wizard3" | "wizard4" | "wizard5" | "wizard-done"
  | "wizard-err-invite" | "wizard-err-email" | "wizard-err-name" | "wizard-err-offline" | "wizard-err-weak" | "wizard-closed";
const WIZARD_DEMOS: WizardDemo[] = ["wizard1", "wizard2", "wizard3", "wizard4", "wizard5", "wizard-done",
  "wizard-err-invite", "wizard-err-email", "wizard-err-name", "wizard-err-offline", "wizard-err-weak", "wizard-closed"];

/** Forced server admin tab screens (?demo=admin …). */
type AdminDemo = "admin" | "admin-pending" | "admin-nohelper" | "admin-refused" | "admin-restart-failed";
const ADMIN_DEMOS: AdminDemo[] = ["admin", "admin-pending", "admin-nohelper", "admin-refused", "admin-restart-failed"];

/** Alarm mode screens (?demo=alarm-offer …): the offer banner, the confirmation dialog in each phase, the disabled and hidden card. */
type AlarmDemo = "alarm-offer" | "alarm-plan" | "alarm-done" | "alarm-error" | "alarm-unknown" | "alarm-online" | "alarm-hidden";
const ALARM_DEMOS: AlarmDemo[] = ["alarm-offer", "alarm-plan", "alarm-done", "alarm-error", "alarm-unknown", "alarm-online", "alarm-hidden"];

/** The pilot editor of an ordinary pilot on a server of this PC (?demo=pilot-editor); -blocked: on foot, with parts that cannot be edited, no journals;
 *  -running: during a game; -late: the server starts after the launcher. */
type PilotDemo = "pilot-editor" | "pilot-editor-blocked" | "pilot-editor-running" | "pilot-editor-late";
const PILOT_DEMOS: PilotDemo[] = ["pilot-editor", "pilot-editor-blocked", "pilot-editor-running", "pilot-editor-late"];

type DemoScenario =
  | "test-pilot" | PilotDemo
  | "live" | "idle" | "checking" | "starting" | "running" | "failed" | "stale" | "offline" | "old-profile" | "old-local"
  | "editor" | "new" | "confirm" | "forget" | "empty" | "log" | "corrupt" | "noprofiles" | "nosel"
  | "closeconfirm" | "staleauth" | "test" | "stopped" | "crash" | "nosave" | "setup" | "setup-badgame" | "setup-seeded" | "setup-seeded-game" | "setup-seeded-verify" | AdminDemo | WizardDemo | AlarmDemo;
const DEMO_SCENARIOS: DemoScenario[] = ["idle", "checking", "starting", "running", "failed", "stale", "offline", "old-profile", "old-local", "editor", "new",
  "confirm", "forget", "empty", "log", "corrupt", "noprofiles", "nosel", "closeconfirm", "staleauth", "test", "stopped", "crash", "nosave", "setup", "setup-badgame", "setup-seeded", "setup-seeded-game", "setup-seeded-verify",
  "test-pilot", ...PILOT_DEMOS, ...ADMIN_DEMOS, ...WIZARD_DEMOS, ...ALARM_DEMOS];

interface DemoUi {
  scenario: DemoScenario;
  forced: boolean;
  editor: "edit" | "new" | null;
  confirm: "delete" | "forget" | null;
  logOpen: boolean;
  password: string;
  checkIntent: boolean;
  checksOpen: boolean;
  pwError: string | null;
  wizard: WizardDemo | null;
  closeAsk: boolean;
  admin: AdminDemo | null;
  /** ?demo=setup / setup-badgame / setup-seeded: the setup checklist opens over the main screen. */
  setup: boolean;
  /** The alarm dialog opens by itself (and, for done / error / unknown, confirms once) in these screens. */
  alarm: AlarmDemo | null;
}

function readDemoUi(): DemoUi {
  let s: string | null = null;
  try { s = new URLSearchParams(window.location.search).get("demo"); } catch { s = null; }
  const scenario: DemoScenario = s && (DEMO_SCENARIOS as string[]).includes(s) ? s as DemoScenario : "live";
  return {
    scenario,
    forced: scenario !== "live",
    editor: scenario === "editor" ? "edit" : scenario === "new" ? "new" : null,
    confirm: scenario === "confirm" ? "delete" : scenario === "forget" ? "forget" : null,
    logOpen: scenario === "log",
    password: scenario === "failed" ? "not-the-password" : "",
    checkIntent: scenario === "checking",
    checksOpen: scenario === "checking",
    pwError: scenario === "failed" ? "Неверная почта или пароль" : null,
    wizard: (WIZARD_DEMOS as string[]).includes(scenario) ? scenario as WizardDemo : null,
    closeAsk: scenario === "closeconfirm",
    admin: (ADMIN_DEMOS as string[]).includes(scenario) ? scenario as AdminDemo : null,
    setup: scenario === "setup" || scenario === "setup-badgame" || scenario.startsWith("setup-seeded"),
    alarm: scenario === "alarm-plan" || scenario === "alarm-done" || scenario === "alarm-error" || scenario === "alarm-unknown" ? scenario : null,
  };
}

/** ?ui=en|ru: the demo's interface language setting (browser preview and screenshots only; absent or anything else = "auto"). */
function readDemoUiLanguage(): UiLanguageSetting | null {
  try {
    const v = new URLSearchParams(window.location.search).get("ui");
    return v && (UI_LANGUAGE_SETTINGS as string[]).includes(v) ? v as UiLanguageSetting : null;
  } catch { return null; }
}

const DEMO_ADDR = "https://edo.example.invalid:48081/game/";
const DEMO_TEST_ADDR = "https://edo.example.invalid:48091/game/";
/** What the demo registration server presents (64 lowercase hex, like the sidecar's probe reply). */
const DEMO_REG_PIN = "ab129bde47eaf02995788c569c234b6ab50acebd009b16e12fe75a7df3b305ca";
const DEMO_PIN = DEMO_REG_PIN.toUpperCase();
const DEMO_OPTIONS: RegistrationOptions = {
  mode: "invite", inviteRequired: true, genders: ["M", "F"],
  starts: [
    { id: "deciat-garay", displayName: "Deciat (docked, Garay Terminal)", available: true, reason: null, detail: "Deciat · Garay Terminal" },
    { id: "diso-shifnalport", displayName: "Diso (docked, Shifnalport)", available: true, reason: null, detail: "Diso · Shifnalport" },
    { id: "soyota-gohar", displayName: "Soyota (docked, Gohar Hub)", available: false,
      reason: "The server's galaxy data does not list this station's market in this system.", detail: "Soyota · Gohar Hub" },
  ],
  ships: [
    { id: "sidewinder", displayName: "Sidewinder", available: true, reason: null, detail: null },
    { id: "hauler", displayName: "Hauler", available: false, reason: "The server price list is not loaded, so only the Sidewinder can be built.", detail: null },
  ],
  startingCredits: 30_000, nameMinLength: 3, nameMaxLength: 32,
  namePattern: "^[\\p{L}\\p{N}][\\p{L}\\p{N} ._'-]{1,30}[\\p{L}\\p{N}]$",
  passwordMinLength: 8, passwordMaxLength: 256,
};
const DEMO_EXE = "D:\\Games\\2026.12.17.337764\\Products\\elite-dangerous-odyssey-64\\EliteDangerous64.exe";
const DEMO_PACKAGE = "D:\\EDO\\edo-launcher-c8";
const DEMO_LAUNCHER: LauncherInfo = { label: "c8", revision: "0f3c2a9be41d", directory: DEMO_PACKAGE };

/** The start steps before the sidecar sent its own (also the real UI's defaults): a function, so the texts follow the UI language. */
const STEP_DEFS = (): { id: StepId; title: string; hint: string }[] => [
  { id: "checks", title: tr("Проверка файлов"), hint: tr("Сборка, игра и сертификат сервера") },
  { id: "password", title: tr("Сервер и пароль"), hint: tr("Вход на сервер с вашей почтой") },
  { id: "settings", title: tr("Настройки игры"), hint: tr("Перенос графики, звука и управления") },
  { id: "game", title: tr("Запуск игры"), hint: tr("Загрузчик запускает игру") },
];

const DEMO_CHECKS: { id: string; title: string; ok: string }[] = [
  { id: "files", title: "Файлы сборки", ok: "Все 1 284 файла на месте" },
  { id: "hashes", title: "Контрольные суммы", ok: "Совпадают со сборкой лаунчера" },
  { id: "game", title: "Игра", ok: "EliteDangerous64.exe найден, версия совпадает" },
  { id: "bootstrap", title: "Контракт загрузчика", ok: "Настройки передаются, остановка поддерживается" },
  { id: "save", title: "Сохранение пилота", ok: "Найдено" },
  { id: "server", title: "Сервер отвечает", ok: "Протокол 3" },
  { id: "pin", title: "Сертификат сервера", ok: "Отпечаток совпадает с профилем" },
  { id: "caps", title: "Возможности сервера", ok: "Вход и сводка командира" },
  { id: "lang", title: "Язык игры", ok: "Русский" },
];

function demoProfile(name: string, lang: Lang, remote: RemoteSolo | null, extra: Record<string, unknown> = {}): LaunchProfile {
  return {
    name,
    buildDirectory: remote ? `${DEMO_PACKAGE}\\client` : "D:\\Old launcher\\build",
    workspace: remote ? "" : "D:\\Old launcher\\workspace",
    account: remote ? "" : "offline-pilot",
    gameExecutable: DEMO_EXE,
    gameLanguage: lang,
    remoteSolo: remote,
    ...extra,
  };
}

function demoKey(p: LaunchProfile): string | null {
  const r = p.remoteSolo;
  if (!r) return null;
  // The real sidecar uses sha256(lower(address) + "\n" + lower(email))[..32]; the demo only needs a stable string.
  return `demo:${r.address.toLowerCase()}|${r.email.toLowerCase()}`;
}

function demoView(p: LaunchProfile, initials?: string): ProfileView {
  const r = p.remoteSolo ?? null;
  const base: ProfileView = { name: p.name, remote: !!r, serverKey: demoKey(p), legacyServerKey: null, initials: initials ?? initialsOf(p.name), subtitle: "", profile: p,
    pilot: r ? r.email.trim().toLowerCase() : null,
    terminal: { settings: DEFAULT_TERMINAL, unavailable: r ? null : "У этого профиля нет сервера, а терминал показывает данные сервера.", gameAccent: "FFA31F" } };
  // Demo data only: the real rule is ServerPlacement.IsLocal in the sidecar.
  const server: ServerPlacement = { ...serverOf(base), local: !!r && new URL(r.address).hostname === "127.0.0.1" };
  const build = p.buildDirectory.replace(/[\\/]+$/, "");
  const parts = build.split(/[\\/]/);
  const exeParts = p.gameExecutable.split(/[\\/]/);
  const products = exeParts.findIndex(x => x.toLowerCase() === "products");
  return { ...base, server,
    subtitle: server.short,
    client: { gameExecutable: p.gameExecutable, gameRoot: products > 0 ? exeParts.slice(0, products).join("\\") : exeParts.slice(0, -1).join("\\"),
      buildDirectory: p.buildDirectory, buildPackage: parts[parts.length - 1]?.toLowerCase() === "client" ? parts[parts.length - 2] ?? null : null,
      buildRevision: r ? "d91db61b1d455d5a37f19bdcf0f94b153f1f4ba1" : null, foreignBuild: !!r && !build.startsWith(DEMO_PACKAGE) } };
}

function demoChecks(status: CheckStatus = "pending"): CheckItem[] {
  return DEMO_CHECKS.map(c => ({
    id: c.id, title: c.title, status,
    detail: status === "passed" ? c.ok : status === "pending" ? "Не проверено" : "",
  }));
}

function demoAlarmPlan(): AlarmPlan {
  return {
    schema: 1, dryRun: true, changed: false, replayed: false, requestId: null,
    destination: { systemAddress: 6681123623626, systemName: "Deciat", marketId: 3229756160, stationName: "Garay Terminal", stationType: "Orbis", distanceLy: 12.34 },
    missions: [{ missionId: 811, family: "Courier" }, { missionId: 812, family: "Delivery" }, { missionId: 813, family: "Passenger" }],
    keptServerMissions: [{ missionId: 900, kind: "bank.debt" }],
    missionCargoUnits: 4, passengers: 2, missionItems: 1,
    storedShip: { vesselId: 3, type: "Python", cargoUnits: 20 }, sidewinder: { vesselId: 7 },
    reset: ["onFoot", "taxi", "vehicle", "death"], backup: null,
  };
}

function demoAdminView(scenario: DemoScenario): AdminView {
  const toggle = (name: string, group: string, title: string, description: string, value: string | null): AdminSetting =>
    ({ name, group, title, description, kind: "bool", location: "server", default: "false", restartRequired: true, required: false, editable: true, value });
  const settings: AdminSetting[] = [
    toggle("online.economy.liveStates", "economy", "Живые состояния", "Расписание состояний фракций.", "true"),
    { ...toggle("online.economy.liveImpact", "economy", "Влияние миссий на экономику", "Завершённые миссии двигают экономику и безопасность фракций.", "false"), needs: [{ setting: "online.economy.liveStates", enforced: true }] },
    { name: "EDO_ENGINEER_ACCESS", group: "engineering", title: "Доступ к инженерам", description: "Как открываются инженеры.", kind: "enum", location: "settings", default: "simplified", restartRequired: true, required: false, editable: true, value: "simplified", values: ["simplified", "open", "missions", "progression", "faithful", "easy"] },
    { name: "EDO_ENGINEER_OPEN_RANK", group: "engineering", title: "Ранг открытых инженеров", description: "С каким рангом инженер доступен в режиме open.", kind: "number", location: "settings", default: "5", restartRequired: true, required: false, editable: true, value: null, min: "1", max: "5" },
    { name: "EDO_ENGINEER_PRICING", group: "engineering", title: tr("Оплата инженеров"), description: "", kind: "enum", location: "settings", default: "coins", restartRequired: true, required: false, editable: true, value: "coins", values: ["coins", "credits"] },
    { name: "EDO_MISSION_OPTIN", group: "missions", title: "Дополнительные семейства миссий", description: "Ключи семейств через запятую.", kind: "list", location: "settings", default: null, restartRequired: true, required: false, editable: true, value: "Massacre,Salvage" },
    { name: "EDO_ECONOMY_PACK", group: "data", title: "Экономический пакет", description: "Каталог пакета экономики. Обязателен на сервере.", kind: "path", location: "settings", default: null, restartRequired: true, required: true, editable: false, value: "/srv/edo/workspace/native-resources/economy" },
    { name: "EDO_RANK_POLICY", group: "missions", title: "Политика рангов", description: "Файл настройки роста рангов; off отключает рост.", kind: "path", location: "settings", default: null, restartRequired: true, required: false, editable: true, value: "off", values: ["off", "0", "false"] },
  ];
  const pending = scenario === "admin-pending" || scenario === "admin-nohelper";
  if (pending) settings[2] = { ...settings[2], pending: { value: "easy" } };
  const helper = scenario !== "admin-nohelper";
  const players = scenario === "admin-pending" ? 1 : 0;
  const count = pending ? 1 : 0;
  const blocked: AdminBlocked = count === 0 ? "nothing_pending" : !helper ? "helper_unavailable" : players > 0 ? "players_online" : null;
  const restartBlocked: AdminRestartBlocked = !helper ? "helper_unavailable" : players > 0 ? "players_online" : null;
  return { format: "edo-admin-settings/1", revision: "demo", onlinePlayers: players, helperAvailable: helper, contractMatches: true, applying: null, pendingCount: count, pendingStale: false, canApply: blocked === null, blocked,
    canRestart: restartBlocked === null, restartBlocked, settings,
    lastResult: scenario === "admin-pending" ? { id: "demo", status: "rolled_back", code: "health_timeout", at: "2026-11-08T12:00:00Z", changes: [] } : null };
}

/** The demo setup checklist (?demo=setup, ?demo=setup-badgame; ?demo=setup-seeded / -game / -verify = steps 4-5 done by EDO Setup, opened at
 *  step 5 / 1 / 6): placeholder data only, nothing is written. */
interface DemoSetupModel {
  step: number; gameFolder: string | null; gameOk: boolean; saveOk: boolean; server: SetupServer | null;
  verified: boolean; completed: boolean; dismissed: boolean; shortcutPath: string | null; checks: SetupCheck[] | null; seeded: boolean;
}

function demoSetupModel(scenario: DemoScenario): DemoSetupModel {
  const seeded = scenario.startsWith("setup-seeded");
  const open = scenario === "setup" || scenario === "setup-badgame" || seeded;
  const pin = "ab129bde47eaf02995788c569c234b6ab50acebd009b16e12fe75a7df3b305ca";
  const server: SetupServer | null = scenario !== "setup-seeded-verify" ? null : { mode: "existing", host: "edo.example.invalid", port: 48081,
    address: "https://edo.example.invalid:48081/game/", pin, name: null, connectionString: `edo://server/1?h=edo.example.invalid:48081&p=${pin}`,
    registration: "open", change: null, changeConfirmed: false, adminEmail: null, profile: null, knownProfile: null };
  return {
    step: scenario === "setup-seeded-verify" ? 6 : scenario === "setup-seeded" ? 5 : scenario === "setup" ? 3 : 1,
    gameFolder: !open ? null : seeded ? "D:\\EDO\\Game" : scenario === "setup-badgame" ? "D:\\Games\\Game (old)" : "D:\\Games\\Game",
    gameOk: scenario === "setup" || seeded, saveOk: scenario === "setup" || seeded, server, verified: false, completed: !open, dismissed: false,
    shortcutPath: null, checks: null, seeded,
  };
}

function demoSetupLater(seeded = false): SetupCheck[] {
  if (seeded) return [
    { id: "baseline", title: tr("Полная сверка копии игры"), status: "info", detail: tr("Копирование завершено в EDO Setup; лаунчер копию по файлам не сверяет.") },
    { id: "client", title: tr("Файлы клиента"), status: "info", detail: tr("Установлены EDO Setup; лаунчер их повторно не сверяет.") },
    { id: "netguard", title: tr("N1 · сетевой барьер"), status: "info", detail: tr("Ставится в EDO Setup; эта сборка лаунчера правила брандмауэра не читает.") },
  ];
  return [
    { id: "baseline", title: tr("Полная сверка копии игры"), status: "later", detail: tr("в следующей версии (после копирования игры)") },
    { id: "client", title: tr("Файлы клиента"), status: "later", detail: tr("в следующей версии") },
    { id: "netguard", title: tr("N1 · сетевой барьер"), status: "later", detail: tr("в следующей версии: правила брандмауэра пока не проверяются") },
  ];
}

function demoSetupView(m: DemoSetupModel, profiles: number): SetupView {
  const later = tr("в следующей версии");
  const first = (n: number) => tr("Сначала завершите шаг {0}.", n);
  const verified = m.verified && m.gameOk && m.saveOk && !!m.server;
  const wrong = tr("Игре нужна копия версии {0} ({1}); укажите папку с ней.", "2026.12.17.337764", "4.5.0.2");
  const game: SetupGame = { folder: m.gameFolder, executable: m.gameFolder ? m.gameFolder + "\\EliteDangerous64.exe" : null, ok: m.gameOk,
    message: m.gameOk ? "Game 4.5.0.2 (337764)" : m.gameFolder ? wrong : tr("Укажите папку игры.") };
  const save: SetupSave | null = m.gameOk ? { folder: "C:\\Users\\pilot\\Saved Games\\Game", defaultFolder: true, found: m.saveOk,
    journalCount: 214, newest: "2026-11-22T18:00:00Z", commander: "KESTREL-9", message: tr("Сохранение пилота найдено: журналов {0}, последний {1}", 214, "2026-11-22") } : null;
  const steps: SetupStep[] = [
    { number: 1, id: "game", title: tr("Игра"), status: m.gameOk ? "ok" : m.gameFolder ? "bad" : "wait", value: m.gameOk ? "337764" : m.gameFolder ? "✗" : "—", detail: game.message },
    { number: 2, id: "save", title: tr("Сохранение"), status: !save ? "locked" : save.found ? "ok" : "bad", value: save?.found ? "214" : "—", detail: save?.message ?? first(1) },
    { number: 3, id: "server", title: tr("Сервер"), status: !m.saveOk || !m.gameOk ? "locked" : m.server ? "ok" : "wait", value: m.server?.host ?? "—", detail: m.server?.address ?? tr("Выберите сервер.") },
    m.seeded
      ? { number: 4, id: "download", title: tr("Загрузка"), status: "ok", value: "EDO Setup", detail: tr("Сделано в EDO Setup: лаунчер и файлы клиента установлены в {0}.", "D:\\EDO\\Launcher") }
      : { number: 4, id: "download", title: tr("Загрузка"), status: "later", value: "—", detail: later },
    m.seeded
      ? { number: 5, id: "copy", title: tr("Копирование игры"), status: "ok", value: "EDO Setup", detail: tr("Сделано в EDO Setup: игра скопирована в {0}; лаунчер проверил файл игры (шаг 1).", "D:\\EDO\\Game") }
      : { number: 5, id: "copy", title: tr("Копирование игры"), status: "later", value: "—", detail: later },
    { number: 6, id: "verify", title: tr("Проверка и ярлык"), status: !m.server ? "locked" : verified ? "ok" : "wait", value: verified ? "OK" : "—", detail: verified ? tr("Проверка пройдена.") : first(3) },
  ];
  const pending: SetupCheck[] = [
    { id: "game", title: tr("G2 · версия игры"), status: "wait", detail: tr("Не проверено") },
    { id: "save", title: tr("S1 · сохранение пилота"), status: "wait", detail: tr("Не проверено") },
    { id: "server", title: tr("Сервер"), status: "wait", detail: tr("Не проверено") },
    ...demoSetupLater(m.seeded),
  ];
  return { step: m.step, completed: m.completed, autoOpen: !m.completed && !m.dismissed && (profiles === 0 || !m.completed), steps, game, save, server: m.server,
    checks: m.checks ?? pending, verified, shortcutAvailable: false, shortcutPath: m.shortcutPath, note: null,
    registerNext: !!m.server && !m.server.knownProfile && profiles === 0 };
}

function demoParseConnection(text: string): ConnectParse {
  const h = /[?&]h=([a-z0-9.-]+):(\d{1,5})/i.exec(text);
  const raw = /[?&]p=([^&#]*)/.exec(text);
  const pin = raw ? raw[1].replace(/[\s:]|%20|%3A/gi, "").toLowerCase() : "";
  if (!h || !/^[0-9a-f]{64}$/.test(pin)) throw new ApiError(tr("Это не строка подключения EDO. Она выглядит так: edo://server/1?h=сервер:порт&p=отпечаток."), 400);
  const n = /[?&]n=([^&#]*)/.exec(text);
  let name: string | null = null;
  try { name = n ? decodeURIComponent(n[1].replace(/\+/g, " ")) : null; } catch { name = null; }
  const host = h[1].toLowerCase(); const port = Number(h[2]);
  return { host, port, address: `https://${host}:${port}/game/`, pin, name, change: null };
}

function demoPilotBlocks(onFoot: boolean): PilotBlock[] {
  const rows: PilotBlock[] = [
    { part: "resources.goods", code: "locker_duplicate", message: "Power Regulator 2 is stored in more than one stack and cannot be edited.", id: "goods2", name: "Power Regulator 2" },
    { part: "navigation.ship", code: "ship_on_carrier", message: "This ship is on a carrier. Board it in the game.", id: "4", name: "Heavy Duty (Type-9 Heavy)" },
    { part: "navigation.ship", code: "ship_in_transit", message: "This ship is still being transferred.", id: "5", name: "Anaconda" },
  ];
  return onFoot ? [...rows,
    { part: "resources.data", code: "locker_unreadable", message: "This part of the ship locker holds rows the server cannot read." },
    { part: "navigation.move", code: "on_foot", message: "The pilot is on foot. Board the ship in the game first." },
    { part: "navigation.travel", code: "system_private", message: "The current system has private data that exists only in this save." },
    { part: "navigation.unlock", code: "permits_unreadable", message: "The permit list could not be read." },
  ] : rows;
}

class DemoBackend implements Backend {
  async director():Promise<DirectorReply>{throw Error("This profile has no local server.")}
  readonly kind = "demo" as const;
  private st: LauncherState;
  private listeners = new Set<BackendEvents>();
  private summaries = new Map<string, Summary | null>();
  private healths = new Map<string, Health>();
  private vault = new Set<string>();
  private running = false;
  private cancel = false;
  private attempt = 0;
  private scenario: DemoScenario;
  private sidecarDown: boolean;
  private setupModel: DemoSetupModel;

  constructor(scenario: DemoScenario) {
    this.scenario = scenario;
    this.sidecarDown = scenario === "empty";
    this.setupModel = demoSetupModel(scenario);
    const now = Date.now();
    // One pilot (one e-mail) on the live and the test server, as on the owner's PC; the language is a setting of that pilot.
    const ru = demoProfile("Живой сервер (48081)", "ru", { address: DEMO_ADDR, certificateSha256: DEMO_PIN, email: "pilot@example.invalid" });
    const test = demoProfile("Тестовый сервер (48091)", "ru", { address: DEMO_TEST_ADDR, certificateSha256: DEMO_PIN.split("").reverse().join(""), email: "pilot@example.invalid" });
    // A profile of the old type (no server), as an older launcher stored it.
    const old = scenario === "old-profile" || scenario === "old-local" ? demoProfile("Офлайн-пилот", "", null) : null;
    if (scenario === "test-pilot") {
      ru.name = "TestPilot-13";
      ru.remoteSolo!.address = "https://127.0.0.1:49091/game/";
    } else if ((PILOT_DEMOS as string[]).includes(scenario)) {
      ru.name = "Nova Vey (127.0.0.1)";
      ru.remoteSolo!.address = "https://127.0.0.1:48081/game/";
    }
    const profiles = scenario === "noprofiles" ? [] : scenario === "old-local" && old ? [demoView(old, "ОП")] : [demoView(ru, "ЖС"), demoView(test, "ТС"), ...(old ? [demoView(old, "ОП")] : [])];
    const selected = scenario === "noprofiles" || scenario === "nosel" ? null : old ? old.name : scenario === "test" ? test.name : ru.name;

    const iso = (msAgo: number) => new Date(now - msAgo).toISOString();
    const nova: Summary = {
      commander: "CMDR Nova Vey", credits: 48_210_553,
      ship: { type: "Python", name: "Silver Lark", ident: "SL-07" },
      location: { system: "Shinrarta Dezhra", station: "Jameson Memorial", docked: true },
      at: iso(60_000), stale: false,
    };
    const staleAt = new Date(now); staleAt.setHours(12, 40, 0, 0);
    if (staleAt.getTime() > now) staleAt.setDate(staleAt.getDate() - 1);
    const novaFor = scenario === "stale" || scenario === "offline" ? { ...nova, at: staleAt.toISOString(), stale: true } : nova;
    this.summaries.set(ru.name, novaFor);
    if (scenario === "test-pilot") this.summaries.set(ru.name, { ...novaFor, commander: ru.name });
    if ((PILOT_DEMOS as string[]).includes(scenario)) this.summaries.set(ru.name, { ...novaFor, commander: "Nova Vey", pilotEditor: true });
    this.summaries.set(test.name, { ...nova, credits: 1_000_000_000, location: { system: "Deciat", station: "Garay Terminal", docked: true }, at: iso(3_600_000 * 26), stale: true });
    if (old) this.summaries.set(old.name, null);
    const online: Health = { online: true, players: 0, protocol: 3, mode: "remote-solo", error: null };
    const down: Health = { online: false, players: null, protocol: null, mode: null, error: "Нет ответа от edo.example.invalid:48081" };
    this.healths.set(ru.name, scenario === "offline" || scenario === "pilot-editor-late" ? down : online);
    this.healths.set(test.name, { online: true, players: 1, protocol: 3, mode: "remote-solo", error: null });
    if (scenario !== "failed" && scenario !== "live" && scenario !== "offline") { this.vault.add(demoKey(ru)!); this.vault.add(demoKey(test)!); }

    const session: SessionView = { state: "idle", profile: null, message: null, startedAt: null, exitCode: null };
    let steps = pendingSteps();
    let checks: CheckItem[] = [];
    let log: LogLine[] = [];
    const L = (msAgo: number, kind: LogKind, text: string): LogLine => ({ at: iso(msAgo), kind, text });
    const failedAttempt = (base: number, n: number): LogLine[] => [
      L(base, "attempt", `Попытка ${n} · Живой сервер (48081)`),
      L(base - 400, "info", "Проверка файлов: 9 из 9 пройдено"),
      L(base - 900, "info", "Сервер: протокол 3"),
      L(base - 1300, "out", "DangerouslyOffline bootstrapper · remote solo"),
      L(base - 1500, "out", `Connecting to ${DEMO_ADDR}`),
      L(base - 2100, "err", "The e-mail or the password is not correct."),
      L(base - 2200, "info", "Загрузчик завершился с кодом 1 до запуска игры"),
    ];
    const goodAttempt = (base: number, n: number): LogLine[] => [
      L(base, "attempt", `Попытка ${n} · Живой сервер (48081)`),
      L(base - 400, "info", "Проверка файлов: 9 из 9 пройдено"),
      L(base - 1200, "info", "Сервер принял пароль"),
      L(base - 1700, "info", "Настройки игры уже перенесены, пропускаем"),
      L(base - 2000, "out", "DangerouslyOffline bootstrapper · remote solo"),
      L(base - 2200, "out", `Connecting to ${DEMO_ADDR}`),
      L(base - 3900, "out", "The game is running with a server connection，PID=18244"),
      L(base - 3950, "info", "Игра запущена"),
      L(base - 21_000, "out", "Game client attached · session: loading"),
      L(base - 48_000, "out", "Session: in game · Shinrarta Dezhra"),
    ];

    if (scenario === "checking") {
      session.state = "checking"; session.profile = selected;
      checks = demoChecks().map((c, i) => i < 5 ? { ...c, status: "passed", detail: DEMO_CHECKS[i].ok } : i === 5 ? { ...c, status: "checking", detail: "Подключаемся к серверу…" } : c);
      steps = steps.map(s => s.id === "checks" ? { ...s, status: "active", detail: "Проверено 5 из 9" } : s);
    } else if (scenario === "starting") {
      session.state = "starting"; session.profile = selected;
      checks = demoChecks("passed");
      steps = steps.map(s =>
        s.id === "checks" ? { ...s, status: "done", detail: "9 из 9 проверок пройдено" }
        : s.id === "password" ? { ...s, status: "done", detail: "Сервер принял пароль" }
        : s.id === "settings" ? { ...s, status: "active", detail: "Переносим настройки игры…" } : s);
      log = goodAttempt(4_000, 1).slice(0, 4);
    } else if (scenario === "running" || scenario === "log" || scenario === "closeconfirm" || scenario === "pilot-editor-running") {
      session.state = "running"; session.profile = selected; session.startedAt = iso((12 * 60 + 34) * 1000);
      checks = demoChecks("passed");
      steps = steps.map(s => ({ ...s, status: "done", detail:
        s.id === "checks" ? "9 из 9 проверок пройдено" : s.id === "password" ? "Сервер принял пароль"
        : s.id === "settings" ? "Уже перенесены раньше" : "Игра запущена · PID 18244" }));
      log = scenario === "log" ? [...failedAttempt(16 * 60_000, 1), ...goodAttempt(12 * 60_000 + 38_000, 2)] : goodAttempt(12 * 60_000 + 38_000, 1);
      this.running = true;
    } else if (scenario === "failed") {
      session.state = "failed"; session.profile = selected; session.message = "Неверная почта или пароль";
      checks = demoChecks("passed");
      steps = steps.map(s =>
        s.id === "checks" ? { ...s, status: "done", detail: "9 из 9 проверок пройдено" }
        : s.id === "password" ? { ...s, status: "failed", detail: "Сервер отклонил вход (401)" }
        : { ...s, status: "skipped", detail: "Пропущено" });
      log = failedAttempt(20_000, 1);
    } else if (scenario === "offline") {
      session.state = "failed"; session.profile = selected; session.message = "Сервер не отвечает: нет ответа от edo.example.invalid:48081";
      checks = demoChecks("passed").map(c =>
        c.id === "server" ? { ...c, status: "failed", detail: "Нет ответа за 5 с" }
        : c.id === "pin" || c.id === "caps" || c.id === "lang" ? { ...c, status: "skipped", detail: "Пропущено" } : c);
      steps = steps.map(s => s.id === "checks" ? { ...s, status: "failed", detail: "Сервер не отвечает" } : { ...s, status: "skipped", detail: "Пропущено" });
    } else if (scenario === "stopped" || scenario === "crash") {
      session.state = "stopped"; session.profile = selected; session.startedAt = iso(50 * 60_000); session.exitCode = 0;
      checks = demoChecks("passed");
      steps = steps.map(s => ({ ...s, status: "done", detail: s.id === "game" ? "Игра закрыта" : "Готово" }));
      log = goodAttempt(50 * 60_000, 1);
      if (scenario === "crash") log.push(L(60_000, "err", "Игра аварийно закрылась (код игры 0xC0000005, новый дамп: 1). «Собрать отчёт» — в карточке «Запуск» или в журнале."));
    }

    this.st = {
      profiles, selected, session, steps, checks, log, launcher: DEMO_LAUNCHER,
      loadError: scenario === "corrupt"
        ? "profiles.json не читается (строка 14: лишняя запятая). Копия сохранена в backups\\profiles-20261107-094012-corrupt.json, лаунчер работает с последней исправной версией."
        : null,
      notice: scenario === "corrupt"
        ? "Не поместились (лимит 64 профиля): Старый тест, Пилот 2. Они остались в копии backups\\profiles-20261107-094012-external.json."
        : null,
      uiLanguage: readDemoUiLanguage(),
      crash: scenario === "crash" && selected
        ? { profile: selected, at: iso(60_000), crashed: true, exitCode: 0, gameExitCode: "0xC0000005", dumps: 1, reasons: ["minidump", "game-exception"] }
        : null,
    };
  }

  // ---- plumbing
  private emit() { const s = this.snapshot(); this.listeners.forEach(l => l.onState(s)); }
  private snapshot(): LauncherState { return structuredClone(this.st); }
  private pushLog(kind: LogKind, text: string) {
    const line: LogLine = { at: new Date().toISOString(), kind, text };
    this.st.log = [...this.st.log, line].slice(-LOG_CAP);
    this.listeners.forEach(l => l.onLog(line));
  }
  private find(name: string): ProfileView {
    const p = this.st.profiles.find(x => x.name === name);
    if (!p) throw new ApiError(`Профиль «${name}» не найден`, 404);
    return p;
  }
  private setStep(id: StepId, status: StepStatus, detail: string) {
    this.st.steps = this.st.steps.map(s => s.id === id ? { ...s, status, detail } : s);
    this.emit();
  }
  private busy(): boolean { return BUSY_STATES.includes(this.st.session.state); }
  private uniqueName(base: string): string {
    if (!this.st.profiles.some(p => p.name === base)) return base;
    for (let i = 2; ; i++) { const n = `${base} (${i})`; if (!this.st.profiles.some(p => p.name === n)) return n; }
  }
  private validate(p: LaunchProfile, original: string | null) {
    if (!p.name.trim()) throw new ApiError("Имя профиля не задано", 400);
    if (this.st.profiles.some(x => x.name === p.name && x.name !== original)) throw new ApiError(`Профиль «${p.name}» уже есть`, 409);
  }

  // ---- Backend
  async getState() {
    await sleep(60);
    if (this.sidecarDown) throw new ApiError("Служба лаунчера не отвечает", 0);
    return this.snapshot();
  }

  subscribe(events: BackendEvents, signal: AbortSignal) {
    this.listeners.add(events);
    signal.addEventListener("abort", () => this.listeners.delete(events), { once: true });
    if (!this.sidecarDown) queueMicrotask(() => { if (!signal.aborted) events.onOpen(); });
  }

  async profileDefaults() {
    await sleep(120);
    return { buildDirectory: `${DEMO_PACKAGE}\\client`, gameExecutable: DEMO_EXE };
  }
  async holdsClient(directory: string) { await sleep(80); return directory.replace(/[\\/]+$/, "") === `${DEMO_PACKAGE}\\client`; }

  async createProfile(profile: LaunchProfile) {
    await sleep(250);
    this.validate(profile, null);
    const v = demoView(profile);
    this.st.profiles = [...this.st.profiles, v];
    this.summaries.set(v.name, null);
    this.emit();
    return v;
  }

  async setTerminal(name: string, terminal: TerminalSettings) {
    await sleep(120);
    if (this.busy() && this.st.session.profile === name) throw new ApiError("Настройки терминала меняются, когда игра этого профиля не запущена.", 409);
    const old = this.find(name);
    const v: ProfileView = { ...old, terminal: { settings: terminal, unavailable: old.terminal?.unavailable ?? null, gameAccent: old.terminal?.gameAccent ?? "FFA31F" } };
    this.st.profiles = this.st.profiles.map(p => p.name === name ? v : p);
    this.emit();
    return v;
  }

  async setUiLanguage(language: UiLanguageSetting) {
    await sleep(100);
    this.st = { ...this.st, uiLanguage: language };
    this.emit();
    return language;
  }

  async setLanguage(name: string, language: Lang) {
    await sleep(150);
    if (this.busy()) throw new ApiError("Профиль занят: идёт проверка или игра. Сначала остановите её.", 409);
    const sel = this.find(name);
    const changed: string[] = [];
    this.st.profiles = this.st.profiles.map(p => {
      if (p.name !== name && !(sel.pilot && p.pilot === sel.pilot)) return p;
      if (p.profile.gameLanguage === language) return p;
      changed.push(p.name);
      return { ...p, profile: { ...p.profile, gameLanguage: language } };
    });
    this.emit();
    return changed;
  }

  async setCoreChance(name: string, chance: number | null) {
    await sleep(150);
    if (this.busy()) throw new ApiError("Профиль занят: идёт проверка или игра. Сначала остановите её.", 409);
    const v: ProfileView = { ...this.find(name), coreChance: chance };
    this.st.profiles = this.st.profiles.map(p => p.name === name ? v : p);
    this.emit();
    return v;
  }

  async updateProfile(name: string, profile: LaunchProfile) {
    await sleep(250);
    if (this.busy()) throw new ApiError("Профиль нельзя менять, пока идёт сессия", 409);
    const old = this.find(name);
    this.validate(profile, name);
    const v = { ...demoView(profile, profile.name === name ? old.initials : undefined), terminal: old.terminal };
    this.st.profiles = this.st.profiles.map(p => p.name === name ? v : p);
    if (this.st.selected === name) this.st.selected = v.name;
    if (v.name !== name) {
      this.summaries.set(v.name, this.summaries.get(name) ?? null);
      const h = this.healths.get(name); if (h) this.healths.set(v.name, h);
    }
    this.emit();
    return v;
  }

  async duplicateProfile(name: string) {
    await sleep(200);
    const src = this.find(name);
    const copy: LaunchProfile = { ...structuredClone(src.profile), name: this.uniqueName(`${name} (копия)`) };
    const v = demoView(copy);
    this.st.profiles = [...this.st.profiles, v];
    this.summaries.set(v.name, this.summaries.get(name) ?? null);
    const h = this.healths.get(name); if (h) this.healths.set(v.name, h);
    this.emit();
    return v;
  }

  /** ?demo=old-local: the server of this PC does not answer the first time; the next try makes the pilot. */
  private oldTries = 0;
  async convertOldProfiles(): Promise<OldProfilesResult> {
    if (this.scenario !== "old-local" || !this.st.profiles.some(p => !p.remote)) return { state: "none" };
    await sleep(200);
    if (this.oldTries++ === 0) return { state: "blocked", message: tr("Локальный сервер не отвечает. Запустите его и нажмите «Повторить»."), retry: true };
    const v = demoView(demoProfile("Nova Vey (127.0.0.1)", "ru", { address: "https://127.0.0.1:48081/game/", certificateSha256: DEMO_PIN, email: "pilot@example.invalid" }), "NV");
    this.st.profiles = [v]; this.st.selected = v.name;
    this.emit();
    return { state: "done", profile: v.name, commander: "Nova Vey" };
  }

  async deleteProfile(name: string) {
    await sleep(200);
    if (this.busy() && this.st.session.profile === name) throw new ApiError("Нельзя удалить профиль, пока идёт сессия", 409);
    this.find(name);
    const idx = this.st.profiles.findIndex(p => p.name === name);
    this.st.profiles = this.st.profiles.filter(p => p.name !== name);
    if (this.st.selected === name) this.st.selected = this.st.profiles[Math.min(idx, this.st.profiles.length - 1)]?.name ?? null;
    if (this.st.selected) this.st.steps = pendingSteps();
    this.emit();
  }

  async selectProfile(name: string) {
    this.find(name);
    if (this.busy()) throw new ApiError("Профиль нельзя сменить, пока идёт сессия", 409);
    this.st.selected = name;
    if (this.st.session.state !== "idle") this.st.session = { state: "idle", profile: null, message: null, startedAt: null, exitCode: null };
    this.st.steps = pendingSteps();
    this.st.checks = [];
    this.emit();
  }

  private async runChecks(v: ProfileView): Promise<boolean> {
    this.st.checks = demoChecks();
    this.setStep("checks", "active", "Проверяем…");
    const health = this.healths.get(v.name);
    for (let i = 0; i < this.st.checks.length; i++) {
      if (this.cancel) return false;
      const c = this.st.checks[i];
      this.st.checks = this.st.checks.map((x, j) => j === i ? { ...x, status: "checking", detail: "Проверяется…" } : x);
      this.st.steps = this.st.steps.map(s => s.id === "checks" ? { ...s, detail: `Проверено ${i} из ${this.st.checks.length}` } : s);
      this.emit();
      await sleep(180);
      const def = DEMO_CHECKS.find(d => d.id === c.id)!;
      if (c.id === "server" && health && !health.online) {
        this.st.checks = this.st.checks.map((x, j) => j === i ? { ...x, status: "failed", detail: "Нет ответа за 5 с" } : j > i ? { ...x, status: "skipped", detail: "Пропущено" } : x);
        this.setStep("checks", "failed", "Сервер не отвечает");
        return false;
      }
      const lang = v.profile.gameLanguage;
      const ok = c.id === "lang" ? (lang ? langLabel(lang) : "По умолчанию (как в игре)") : def.ok;
      this.st.checks = this.st.checks.map((x, j) => j === i ? { ...x, status: "passed", detail: ok } : x);
    }
    this.setStep("checks", "done", `${this.st.checks.length} из ${this.st.checks.length} проверок пройдено`);
    return true;
  }

  async checkProfile(name: string) {
    const v = this.find(name);
    if (this.busy()) throw new ApiError("Сессия уже идёт", 409);
    this.cancel = false;
    this.st.session = { state: "checking", profile: name, message: null, startedAt: null, exitCode: null };
    this.st.steps = pendingSteps();
    this.pushLog("info", `Проверка профиля «${name}»`);
    const ok = await this.runChecks(v);
    this.st.session = { state: "idle", profile: null, message: null, startedAt: null, exitCode: null };
    this.pushLog(ok ? "info" : "err", ok ? "Проверка пройдена" : "Проверка не пройдена: сервер не отвечает");
    this.emit();
    return structuredClone(this.st.checks);
  }

  private pilotFolders = new Map<string, string | null>();
  async pilotSave(name: string): Promise<PilotSave> {
    await sleep(60);
    this.find(name);
    if (this.scenario === "test-pilot" && this.find(name).profile.remoteSolo?.address === "https://127.0.0.1:49091/game/")
      return { folder: "", defaultFolder: false, found: true, journalCount: 0, newest: null, commander: null,
        message: "", developerOverride: false, localTestPilot: true };
    const chosen = this.pilotFolders.get(name) ?? null;
    const folder = chosen ?? "C:\\Users\\pilot\\Saved Games\\Game";
    const found = (this.scenario !== "nosave" && this.scenario !== "pilot-editor-blocked") || chosen !== null;
    return found
      ? { folder, defaultFolder: chosen === null, found, journalCount: 412, newest: new Date(Date.now() - 86_400_000).toISOString(), commander: "CMDR Nova Vey",
          message: "Сохранение пилота найдено: журналов 412", developerOverride: false }
      : { folder, defaultFolder: true, found, journalCount: 0, newest: null, commander: null,
          message: "Сохранение пилота не найдено. Установите игру и создайте в ней персонажа. Если журналы игры лежат в другой папке, укажите её в карточке «Сохранение пилота» лаунчера.", developerOverride: false };
  }
  async setPilotSaveFolder(name: string, folder: string | null): Promise<PilotSave> {
    if (folder !== null && !/^[A-Za-z]:[\\/]/.test(folder)) throw new ApiError("Укажите полный локальный путь к папке журналов.", 400);
    this.pilotFolders.set(name, folder);
    return this.pilotSave(name);
  }

  private serverComes = false;
  private demoPilot?: PilotSnapshot;
  async testPilot(name: string, serverKey: string, password: string | null, request: PilotRequest): Promise<PilotReply> {
    void password;
    const ordinary = !!this.summaries.get(name)?.pilotEditor;
    if (this.running || this.find(name).serverKey !== serverKey || (!ordinary && !(await this.pilotSave(name)).localTestPilot))
      return { ok: false, message: "Demo profile unavailable" };
    const destinations = [
      { id: "1", name: "Shinrarta Dezhra", stations: [{ id: "11", name: "Jameson Memorial" }] },
      { id: "2", name: "Sol", stations: [{ id: "21", name: "Galileo" }, { id: "22", name: "Abraham Lincoln" }] },
      { id: "3", name: "Deciat", stations: [{ id: "31", name: "Garay Terminal" }] },
    ];
    if (request.action === "search") return { ok: true, results: destinations.filter(s => s.name.toLowerCase().includes(request.query.toLowerCase())) };
    const pilot: PilotSnapshot = this.demoPilot ??= {
      ok: true, version: "1", name: ordinary ? this.summaries.get(name)!.commander : name, resources: { credits: 48210553, arx: 800, mercCoins: 24,
        materials: (["raw", "manufactured", "encoded", "goods", "assets", "data"] as const).flatMap((group, i) =>
          Array.from({ length: 15 }, (_, j) => ({ group, id: group + j, count: 10 + j, max: i < 3 ? 150 : 1000,
            name: ["Carbon", "Chemical Processors", "Wake Echoes", "Power Regulator", "Graphene", "Settlement Plans"][i] + (j ? " " + j : "") }))) },
      navigation: { shipId: "1", ships: ordinary ? [{ id: "1", name: "Silver Lark (Python)" }, { id: "2", name: "Cobra Mk III" }, { id: "3", name: "Cobra Mk III" }]
          : [{ id: "1", name: "Sidewinder" }, { id: "2", name: "Python" }], systemId: "1",
        systemName: destinations[0].name, docked: true, stationId: "11", stationName: "Jameson Memorial",
        systems: destinations.map(s => ({ id: s.id, name: s.name, permit: s.id === "1" })) },
      blocked: ordinary ? demoPilotBlocks(this.scenario === "pilot-editor-blocked") : []
    };
    if (request.action === "save") {
      if (request.version !== pilot.version) return { ok: false, status: 409, code: "save_conflict", message: "Stale version" };
      const { name: commander, resources, navigation } = request.changes;
      if (commander === "Taken") return { ok: false, status: 409, code: "name_taken", message: "Another pilot has this name." };
      if (navigation?.location?.stationId === "22") return { ok: false, status: 400, code: "no_berth", message: "The station has no verified berth for this ship." };
      if (commander) pilot.name = commander;
      for (const key of Object.keys(balances) as Balance[]) pilot.resources[key] = resources?.[key] ?? pilot.resources[key];
      for (const m of resources?.materials ?? []) pilot.resources.materials.find(item => item.id === m.id)!.count = m.count;
      const nav = pilot.navigation;
      if (navigation?.shipId) nav.shipId = navigation.shipId;
      for (const id of navigation?.unlockSystems ?? []) {
        const found = nav.systems.find(item => item.id === id);
        if (found) found.permit = true;
        else nav.systems.push({ id, name: destinations.find(item => item.id === id)!.name, permit: true });
      }
      if (navigation?.location) {
        const location = navigation.location, system = destinations.find(s => s.id === location.systemId)!;
        Object.assign(nav, location, { systemName: system.name, stationId: location.stationId ?? "",
          stationName: system.stations.find(station => station.id === location.stationId)?.name ?? "" });
      }
      pilot.version = String(Number(pilot.version) + 1);
      this.summaries.set(name, { ...this.summaries.get(name)!, commander: pilot.name, credits: pilot.resources.credits,
        location: { system: nav.systemName, station: nav.stationName, docked: nav.docked }, ship: { type: nav.ships.find(s => s.id === nav.shipId)!.name, name: null, ident: null } });
    }
    return structuredClone(pilot);
  }

  async health(name: string) {
    await sleep(this.scenario === "live" ? 500 : 0);
    const h = this.healths.get(name);
    if (!h) throw new ApiError("У этого профиля нет сервера", 404);
    if (this.scenario === "pilot-editor-late" && !h.online && !this.serverComes) {
      this.serverComes = true;
      const up: Health = { online: true, players: 0, protocol: 3, mode: "remote-solo", error: null };
      setTimeout(() => { this.healths.set(name, up); this.listeners.forEach(l => l.onHealth(name, up)); }, 600);
    }
    return { ...h };
  }

  async summary(name: string) {
    await sleep(40);
    const s = this.summaries.get(name) ?? null;
    if (s?.pilotEditor && !this.healths.get(name)?.online) return { ...s, pilotEditor: false, stale: true };   // the launcher's stored card
    return s && (ADMIN_DEMOS as string[]).includes(this.scenario) ? { ...s, administrator: true } : s;
  }

  private adminView: AdminView | null = null;
  // Server mod sets in the admin demos (?demo=admin): a library of two visual packages, a one-package active set.
  private demoMods: ServerModsView | null = null;
  private readonly demoLibrary: ServerModPackage[] = [
    { sha256: "a".repeat(64), bytes: 1_843_200, id: "aisling-portrait", version: "1.0.0", title: "Aisling Duval portrait (placeholder art)" },
    { sha256: "b".repeat(64), bytes: 41_233, id: "decal-aislingduval", version: "1.0.0", title: "Aisling Duval decal 01 icon (placeholder art)" },
  ];
  serverModsLibrary() { return (ADMIN_DEMOS as string[]).includes(this.scenario) ? sleep(80).then(() => ({ packages: this.demoLibrary, rejected: [] })) : Promise.reject(new ApiError("demo", 404)); }
  importServerMod(): Promise<ServerModPackage> { return Promise.reject(new ApiError(tr("В демо-режиме пакеты не добавляются"), 400)); }
  async composeServerMods(_name: string, packages: string[]): Promise<ServerModCompose> {
    await sleep(400);
    const rows = this.demoLibrary.filter(p => packages.includes(p.sha256));
    return { packages: rows, bytes: rows.reduce((a, p) => a + p.bytes, 0), outputs: rows.length * 4, lab: rows.some(p => p.id.startsWith("decal")), gameplaySetId: "c".repeat(64) };
  }
  private demoModsReply(r: AdminRequest): AdminReply {
    const manifest = (revision: number, rows: ServerModPackage[]): ServerModManifest =>
      ({ revision, createdUtc: new Date().toISOString(), gameplaySetId: "c".repeat(64), lab: rows.some(p => p.id.startsWith("decal")), packages: rows, clientOutputs: [] });
    const v = this.demoMods ??= { format: "edo-server-mods/1", onlinePlayers: this.scenario === "admin-pending" ? 1 : 0,
      active: { revision: 1, manifestSha256: "d".repeat(64), activatedUtc: new Date().toISOString(), manifest: manifest(1, this.demoLibrary.slice(0, 1)) }, pending: null,
      limits: { setBytes: 256 * 1024 * 1024, packages: 32 }, lastResult: null };
    if (r.operation === "mods.stage") {
      const chosen = this.demoLibrary.filter(p => ((r.arguments?.packages ?? []) as string[]).includes(p.sha256));
      v.pending = { revision: (v.active?.revision ?? 0) + 1, manifestSha256: "e".repeat(64), stagedUtc: new Date().toISOString(), baseRevision: v.active?.revision ?? 0, manifest: manifest((v.active?.revision ?? 0) + 1, chosen) };
    } else if (r.operation === "mods.discard") v.pending = null;
    else if (r.operation === "mods.apply" && v.pending) {
      if (v.onlinePlayers > 0) return { ok: false, status: 409, code: "players_online", error: tr("На сервере есть игроки: применить можно, когда все выйдут") };
      v.active = { revision: v.pending.revision, manifestSha256: v.pending.manifestSha256, activatedUtc: new Date().toISOString(), manifest: v.pending.manifest };
      v.pending = null;
    }
    if (r.operation === "mods.upload") return { ok: true, status: 200, data: { present: true } as unknown as AdminView };
    return { ok: true, status: 200, data: JSON.parse(JSON.stringify(v)) as AdminView };
  }
  private acceptingPilots = true;
  async admin(r: AdminRequest): Promise<AdminReply> {
    await sleep(120);
    if (r.operation === "registration") {
      if (typeof r.arguments?.accepting === "boolean") this.acceptingPilots = r.arguments.accepting;
      return { ok: true, status: 200, data: { accepting: this.acceptingPilots } as unknown as AdminView };
    }
    if (r.operation.startsWith("mods.")) return this.demoModsReply(r);
    if (this.scenario === "admin-refused" && r.operation === "stage")
      return { ok: false, status: 400, code: "invalid_value", error: "«Ранг открытых инженеров»: Нужно целое число от 1 до 5. Ничего не изменено." };
    this.adminView ??= demoAdminView(this.scenario);
    const v = this.adminView;
    if (r.operation === "stage") {
      for (const c of (r.arguments?.changes ?? []) as { name: string; value: string | null }[]) {
        const row = v.settings.find(s => s.name === c.name);
        if (row) row.pending = { value: c.value };
      }
    } else if (r.operation === "discard") {
      v.settings.forEach(s => { delete s.pending; });
    } else if (r.operation === "apply") {
      v.settings.forEach(s => { if (s.pending) { s.value = s.pending.value; delete s.pending; } });
      v.lastResult = { id: "demo", status: "applied", code: "applied", at: new Date().toISOString(), changes: [] };
    } else if (r.operation === "restart") {
      const failed = this.scenario === "admin-restart-failed";
      v.lastResult = { id: `demo-${Date.now()}`, action: "restart", status: failed ? "restart_failed" : "restarted", code: failed ? "health_timeout" : "restarted", at: new Date().toISOString(), changes: [] };
    }
    v.pendingCount = v.settings.filter(s => s.pending).length;
    v.blocked = v.pendingCount === 0 ? "nothing_pending" : !v.helperAvailable ? "helper_unavailable" : v.onlinePlayers > 0 ? "players_online" : null;
    v.canApply = v.blocked === null;
    const data = JSON.parse(JSON.stringify(v)) as AdminView;
    if (r.operation === "restart") data.result = "requested";
    return { ok: true, status: 200, data };
  }

  async stopSession() {
    const s = this.st.session.state;
    if (s === "checking" || s === "starting") { this.cancel = true; return; }
    if (s !== "running") return;
    this.st.session = { ...this.st.session, state: "stopping" };
    this.pushLog("info", "Запрошена штатная остановка");
    this.emit();
    await sleep(1600);
    this.running = false;
    this.st.session = { ...this.st.session, state: "stopped", message: "Игра закрыта, сессия завершена", exitCode: 0 };
    this.pushLog("out", "Session closed cleanly");
    this.pushLog("info", "Загрузчик завершился с кодом 0");
    this.emit();
  }

  async vaultHas(serverKey: string, legacyServerKey: string | null) {
    return this.vault.has(serverKey) || (legacyServerKey !== null && this.vault.has(legacyServerKey));
  }
  async vaultForget(serverKey: string) { await sleep(120); this.vault.delete(serverKey); }
  async refreshSummary(name: string, serverKey: string, legacyServerKey: string | null): Promise<RefreshResult> {
    void serverKey; void legacyServerKey;
    if (this.scenario === "staleauth") { await sleep(300); return { summary: null, savedPasswordRejected: true }; }
    return { summary: await this.summary(name), savedPasswordRejected: false };
  }

  // ---- registration (placeholder server; triggers: address "offline", invite "bad", e-mail "taken", name "Taken")
  private regFail(message: string, status: number, code: RegisterCode, retryAfter: number | null = null): never {
    throw new ApiError(message, status, code, retryAfter);
  }
  private regAddress(address: string): string {
    const text = address.trim();
    let u: URL;
    try { u = new URL(text); } catch {
      return this.regFail("Адрес сервера должен быть вида https://сервер:порт/game/, отпечаток сертификата — 64 шестнадцатеричных символа SHA-256.", 400, "invalidInput");
    }
    if (u.protocol !== "https:") return this.regFail("Адрес сервера должен быть вида https://сервер:порт/game/, отпечаток сертификата — 64 шестнадцатеричных символа SHA-256.", 400, "invalidInput");
    if (text.toLowerCase().includes("offline")) return this.regFail("Сервер недоступен. Проверьте адрес и сеть.", 502, "unreachable");
    return u.pathname === "/" || u.pathname === "" ? `${u.origin}/game/` : text;
  }
  async registerProbe(address: string): Promise<ProbeResult> {
    await sleep(500);
    return { address: this.regAddress(address), pin: DEMO_REG_PIN };
  }
  async registerOptions(address: string, pin: string): Promise<RegistrationOptions> {
    await sleep(500);
    const a = this.regAddress(address);
    if (pin.replace(/[\s:]/g, "").toLowerCase() !== DEMO_REG_PIN) {
      return this.regFail("Сертификат сервера не совпадает с отпечатком SHA-256. Ничего не отправлено. Проверьте отпечаток у владельца сервера.", 502, "pinMismatch");
    }
    if (a.toLowerCase().includes("closed")) {
      return { mode: "off", inviteRequired: false, genders: [], starts: [], ships: [], startingCredits: null,
        nameMinLength: 3, nameMaxLength: 32, namePattern: null, passwordMinLength: 8, passwordMaxLength: 256 };
    }
    return structuredClone(DEMO_OPTIONS);
  }
  private setupNow(): SetupView { return demoSetupView(this.setupModel, this.st.profiles.length); }
  async setup() { await sleep(80); return this.setupNow(); }
  async setupGame(folder: string) {
    await sleep(500);
    const m = this.setupModel; m.gameFolder = folder; m.gameOk = !/old|wrong/i.test(folder); m.verified = false; m.checks = null;
    m.step = m.gameOk ? 2 : 1; if (!m.gameOk) m.saveOk = false;
    return this.setupNow();
  }
  async setupSave(folder: string | null) {
    await sleep(300); void folder;
    const m = this.setupModel;
    if (!m.gameOk) throw new ApiError(tr("Сначала шаг 1: {0}", tr("Игре нужна копия версии {0} ({1}); укажите папку с ней.", "2026.12.17.337764", "4.5.0.2")), 409, "blocked");
    m.saveOk = true; m.step = 3; return this.setupNow();
  }
  async setupServer(r: SetupServerRequest) {
    await sleep(600);
    if (r.mode !== "existing") throw new ApiError(tr("Установка своего сервера появится в следующей версии. Сейчас можно подключиться к существующему серверу."), 409, "later");
    const c = r.connection ? demoParseConnection(r.connection) : demoParseConnection(`server/1?h=${r.address ?? ""}&p=${r.pin ?? ""}`);
    this.setupModel.server = { mode: "existing", host: c.host, port: c.port, address: c.address, pin: c.pin, name: c.name,
      connectionString: `edo://server/1?h=${c.host}:${c.port}&p=${c.pin}`, registration: "open", change: null, changeConfirmed: false, adminEmail: null, profile: null, knownProfile: null };
    this.setupModel.verified = false; this.setupModel.checks = null;
    return this.setupNow();
  }
  async setupAdmin(email: string, password: string, remember: boolean): Promise<SetupAdminResult> {
    await sleep(700);
    const srv = this.setupModel.server;
    if (!srv || !password) return { ok: false, code: "invalidInput", error: tr("Нужен пароль."), retryAfter: null, serverKey: null, profile: null, setup: null };
    srv.adminEmail = email; srv.profile = `KESTREL-9 (${srv.host})`; srv.knownProfile = srv.profile;
    return { ok: true, code: null, error: null, retryAfter: null, serverKey: "demo", profile: null, setup: this.setupNow(), passwordSaved: remember };
  }
  async setupVerify() {
    await sleep(900);
    const m = this.setupModel; m.verified = m.gameOk && m.saveOk && !!m.server; m.step = 6;
    m.checks = [
      { id: "game", title: tr("G2 · версия игры"), status: m.gameOk ? "ok" : "bad", detail: "Game 4.5.0.2 (337764)" },
      { id: "save", title: tr("S1 · сохранение пилота"), status: m.saveOk ? "ok" : "bad", detail: tr("Сохранение пилота найдено: журналов {0}, последний {1}", 214, "2026-11-22") },
      { id: "server", title: tr("Сервер"), status: m.server ? "ok" : "wait",
        detail: m.server ? tr("health и onboarding отвечают, отпечаток {0}…{1}", m.server.pin.slice(0, 4), m.server.pin.slice(-4)) : tr("Не проверено") },
      ...demoSetupLater(m.seeded),
    ];
    return this.setupNow();
  }
  /** The demo never writes a shortcut. */
  async setupShortcut(): Promise<SetupView> { throw new ApiError(tr("Ярлык в этой сборке не создаётся."), 409, "unavailable"); }
  async setupFinish() { await sleep(200); this.setupModel.completed = true; return this.setupNow(); }
  async setupNavigate(action: "reopen" | "close" | "step", step?: number) {
    await sleep(60);
    const m = this.setupModel;
    if (action === "reopen") { m.completed = false; m.dismissed = false; m.verified = false; m.checks = null; m.step = 1; }
    else if (action === "close") m.dismissed = true;
    else {
      const row = this.setupNow().steps[(step ?? 1) - 1];
      if (row.status === "locked") throw new ApiError(row.detail, 409, "blocked");
      m.step = step ?? 1;
    }
    return this.setupNow();
  }
  async connectParse(text: string) { await sleep(50); return demoParseConnection(text); }
  async register(r: RegisterRequest): Promise<RegisterResult> {
    await sleep(900);
    const fail = (error: string, code: RegisterCode, retryAfter: number | null = null): RegisterResult => ({ ok: false, error, code, retryAfter });
    let address: string;
    try { address = this.regAddress(r.address); } catch (e) {
      const code = e instanceof ApiError && e.code ? e.code as RegisterCode : "invalidInput";
      return fail(code === "unreachable"
        ? "Сервер недоступен. Проверьте адрес и сеть. Аккаунт мог быть создан: если повторная регистрация ответит, что почта занята, добавьте профиль вручную (адрес, отпечаток, эта почта)."
        : errText(e), code);
    }
    if (r.inviteCode?.trim().toLowerCase() === "bad") return fail("Неверный код приглашения.", "inviteRejected");
    if (r.email.toLowerCase().includes("taken")) return fail("Эта почта или имя командира уже заняты. Сервер: email already registered.", "duplicateEmail");
    if (r.commanderName.trim().toLowerCase() === "taken") return fail("Эта почта или имя командира уже заняты. Сервер: commander name already taken.", "duplicateName");
    const template = r.templateName ? this.st.profiles.find(p => p.name === r.templateName)?.profile ?? null : null;
    const host = hostOf(address).replace(/:\d+$/, "");
    const profile = demoProfile(this.uniqueName(`${r.commanderName.trim()} (${host})`), template?.gameLanguage ?? "en",
      { address, certificateSha256: r.pin, email: r.email.trim() },
      template ? { buildDirectory: template.buildDirectory, gameExecutable: template.gameExecutable } : {});
    const view = demoView(profile);
    this.st.profiles = [...this.st.profiles, view];
    this.summaries.set(view.name, null);
    this.healths.set(view.name, { online: true, players: 0, protocol: 3, mode: "remote-solo", error: null });
    if (r.remember && view.serverKey) this.vault.add(view.serverKey);
    if (!this.busy()) { this.st.selected = view.name; this.st.steps = pendingSteps(); this.st.checks = []; }
    this.pushLog("info", `Зарегистрирован командир ${r.commanderName.trim()} на ${host}`);
    this.emit();
    return { ok: true, profile: structuredClone(view), commanderName: r.commanderName.trim(), email: r.email.trim(), passwordSaved: r.remember };
  }
  onCloseRequested(handler: () => void, signal: AbortSignal) { void handler; void signal; /* the browser has no window close to intercept */ }
  async confirmClose(action: CloseAction) {
    await sleep(150);
    toast.info(action === "stop" ? "Демо: игра остановлена, лаунчер закрылся бы" : action === "tray" ? "Демо: лаунчер свернулся бы в трей" : "Закрытие отменено");
  }

  private skipAfter(from: StepId, detail = "Пропущено") {
    const order: StepId[] = ["checks", "password", "settings", "game"];
    const k = order.indexOf(from);
    this.st.steps = this.st.steps.map(s => order.indexOf(s.id) > k && s.status !== "skipped" ? { ...s, status: "skipped", detail } : s);
  }

  private cancelled(at: StepId): PlayResult {
    this.st.steps = this.st.steps.map(s => s.id === at ? { ...s, status: "skipped", detail: "Отменено" } : s);
    this.skipAfter(at);
    this.st.session = { state: "stopped", profile: this.st.session.profile, message: "Запуск отменён", startedAt: null, exitCode: null };
    this.pushLog("info", "Запуск отменён");
    this.emit();
    return { ok: false, authenticated: false, message: "Запуск отменён" };
  }

  async play(r: PlayRequest): Promise<PlayResult> {
    const v = this.find(r.name);
    if (this.busy()) return { ok: false, authenticated: false, message: "Сессия уже идёт" };
    this.cancel = false;
    this.attempt++;
    this.st.session = { state: "checking", profile: v.name, message: null, startedAt: null, exitCode: null };
    this.st.steps = pendingSteps();
    this.pushLog("attempt", `Попытка ${this.attempt} · ${v.name}`);
    this.emit();

    if (!(await this.runChecks(v))) {
      if (this.cancel) return this.cancelled("checks");
      this.skipAfter("checks");
      const msg = "Сервер не отвечает: нет ответа от edo.example.invalid:48081";
      this.st.session = { ...this.st.session, state: "failed", message: msg };
      this.pushLog("err", msg);
      this.emit();
      return { ok: false, authenticated: false, message: msg };
    }
    this.pushLog("info", `Проверка файлов: ${this.st.checks.length} из ${this.st.checks.length} пройдено`);
    this.st.session = { ...this.st.session, state: "starting" };

    let authenticated = false;
    if (v.remote && v.serverKey) {
      this.setStep("password", "active", "Проверяем пароль на сервере…");
      await sleep(900);
      if (this.cancel) return this.cancelled("password");
      const usingStored = r.password === null;
      const wrong = usingStored ? !this.vault.has(v.serverKey) : r.password!.toLowerCase().includes("wrong");
      if (wrong) {
        const msg = usingStored ? "Сохранённый пароль не подошёл" : "Неверная почта или пароль";
        this.st.steps = this.st.steps.map(s => s.id === "password" ? { ...s, status: "failed", detail: "Сервер отклонил вход (401)" } : s);
        this.skipAfter("password");
        this.st.session = { ...this.st.session, state: "failed", message: msg };
        this.pushLog("err", "The e-mail or the password is not correct.");
        this.emit();
        return { ok: false, authenticated: false, message: msg };
      }
      authenticated = true;
      if (r.remember && r.password) this.vault.add(v.serverKey);
      this.setStep("password", "done", "Сервер принял пароль");
      this.pushLog("info", "Сервер принял пароль");
      this.setStep("settings", "active", "Переносим настройки игры…");
      await sleep(700);
      if (this.cancel) return this.cancelled("settings");
      this.setStep("settings", "done", "Настройки перенесены");
    }

    this.setStep("game", "active", "Ждём, пока загрузчик запустит игру…");
    this.pushLog("out", "DangerouslyOffline bootstrapper · remote solo");
    await sleep(1400);
    if (this.cancel) return this.cancelled("game");
    this.pushLog("out", "The game is running with a server connection，PID=18244");
    this.running = true;
    this.st.session = { ...this.st.session, state: "running", startedAt: new Date().toISOString() };
    this.setStep("game", "done", "Игра запущена · PID 18244");
    this.pushLog("info", "Игра запущена");
    return { ok: true, authenticated, message: null };
  }

  // ---- alarm mode (placeholder server: the scenario decides the answers)
  private alarmExecuted = false;
  private alarmUnknownOnce = false;
  async alarm(r: AlarmRequest): Promise<AlarmReply> {
    await sleep(r.operation === "rescue" && !r.dryRun ? 900 : 250);
    const s = this.scenario;
    if (s === "alarm-hidden") return { ok: false, status: 404, data: null, error: "Alarm mode is off.", code: "unavailable" };
    if (r.operation === "status") {
      const stuck = !this.alarmExecuted && (s === "alarm-offer" || s === "alarm-plan" || s === "alarm-done" || s === "alarm-error" || s === "alarm-unknown");
      const status: AlarmStatus = { schema: 1, loginFailures: stuck ? 2 : 0, offerAlarm: stuck, offerThreshold: 2, pendingLogin: false, online: s === "alarm-online",
        lastRescue: this.alarmExecuted ? { requestId: "demo", at: Math.floor(Date.now() / 1000), marketId: 3229756160, stationName: "Garay Terminal", systemName: "Deciat", sidewinderId: 7 } : null };
      return { ok: true, status: 200, data: status };
    }
    if (r.dryRun) return { ok: true, status: 200, data: demoAlarmPlan() };
    if (s === "alarm-online") return { ok: false, status: 409, data: null, error: "The commander is in a game session; close the game first.", code: "online" };
    if (s === "alarm-error") return { ok: false, status: 409, data: null, error: "The fleet is full (128 ships).", code: "fleet_full" };
    if (s === "alarm-unknown" && !this.alarmUnknownOnce) {
      this.alarmUnknownOnce = true;
      return { ok: false, status: 0, data: null, error: "Сервер не отвечает: сервер не ответил вовремя", code: "unreachable" };
    }
    const replayed = this.alarmExecuted;
    this.alarmExecuted = true;
    const name = this.st.selected ?? "";
    const was = this.summaries.get(name);
    if (was) this.summaries.set(name, { ...was, ship: { type: "Sidewinder", name: null, ident: null }, location: { system: "Deciat", station: "Garay Terminal", docked: true }, at: new Date().toISOString(), stale: false });
    this.pushLog("info", `Аварийный режим для «${name}»: командир перенесён на Garay Terminal (Deciat)`);
    this.emit();
    return { ok: true, status: 200, data: { ...demoAlarmPlan(), dryRun: false, changed: true, replayed, requestId: r.requestId, backup: "inventory-backups/nova-vey-alarm-20261203T101500Z-7.json" } };
  }

  async gameRunning() { return this.running; }
  async openFolder(path: string) { await sleep(50); void path; }
  async crashReportPreview(): Promise<CrashReportPreview> {
    await sleep(250);
    if (this.st.session.state === "starting" || this.st.session.state === "running" || this.st.session.state === "stopping")
      throw new ApiError("The game is running. Collect the report after it closes.", 409);
    const crash = this.st.crash ?? null;
    const dumpNote = "Двоичный файл: не очищается и может содержать данные из памяти игры. Добавляйте его только при необходимости.";
    return {
      planId: "demo-plan", folder: "C:\\Users\\Player\\Documents\\EDO\\crash-reports", run: crash, limitBytes: 300 * 1024 * 1024,
      items: [
        { id: "launcher", kind: "launcher", name: "launcher-log.txt", bytes: 18_420, scrubbed: true, included: true, note: null },
        { id: "log-0", kind: "log", name: "run/launch.json", bytes: 2_310, scrubbed: true, included: !!crash, note: null },
        { id: "log-1", kind: "log", name: "run/logs/bootstrapper.0000.jsonl", bytes: 412_877, scrubbed: true, included: !!crash, note: null },
        { id: "log-2", kind: "log", name: "run/logs/runtime.0000.jsonl", bytes: 8 * 1024 * 1024, scrubbed: true, included: !!crash, note: "Только последние 8 МБ" },
        { id: "dump-0", kind: "dump", name: "dumps/20261220_100000_MiniDump.dmp", bytes: 61_204_480, scrubbed: false, included: false, note: dumpNote },
      ],
      omitted: crash ? [] : [{ name: "dumps/20261101_000000_MiniDump.dmp", code: "dump-limit", text: "Берутся только 2 самых новых дампа" }],
    };
  }
  async buildCrashReport(planId: string, include: string[]): Promise<CrashReportResult> {
    await sleep(900);
    if (planId !== "demo-plan") throw new ApiError("The file list has changed. Open the report again.", 409);
    const preview = await this.crashReportPreview();
    const files = preview.items.filter(i => include.includes(i.id)).map(i => ({ name: i.name, kind: i.kind, bytes: i.bytes, scrubbed: i.scrubbed }));
    const fileName = "edo-crash-20261220-100506.zip";
    this.pushLog("info", `Crash report saved: ${preview.folder}\\${fileName}. It is not sent anywhere automatically.`);
    this.emit();
    return { path: `${preview.folder}\\${fileName}`, folder: preview.folder, fileName, bytes: Math.round(files.reduce((s, f) => s + f.bytes, 0) * 0.3), files, omitted: [] };
  }
  async closeSplash() { /* no splash in the browser */ }
  async restartSidecar() { await sleep(700); this.sidecarDown = false; this.listeners.forEach(l => l.onOpen()); }
}

//#endregion

//#region §7 — Backend selection

const UI_SETTING_CACHE = "edo.launcher.uiLanguage";
function readCachedUiSetting(): UiLanguageSetting {
  if (!IN_TAURI) return readDemoUiLanguage() ?? "auto";
  try {
    const v = window.localStorage.getItem(UI_SETTING_CACHE);
    return v && (UI_LANGUAGE_SETTINGS as string[]).includes(v) ? v as UiLanguageSetting : "auto";
  } catch { return "auto"; }
}
function writeCachedUiSetting(setting: UiLanguageSetting): void {
  if (!IN_TAURI) return;
  try { window.localStorage.setItem(UI_SETTING_CACHE, setting); } catch { /* storage blocked: the next start follows the Windows language until connected */ }
}

const IN_TAURI = typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;
const DEMO_UI: DemoUi = IN_TAURI
  ? { scenario: "live", forced: false, editor: null, confirm: null, logOpen: false, password: "", checkIntent: false, checksOpen: false, pwError: null, wizard: null, closeAsk: false, admin: null, setup: false, alarm: null }
  : readDemoUi();
// Slight window translucency (owner 2026-12-01, "добавь прозрачности небольшой"): the Tauri window is transparent
// (tauri.conf.json "transparent"), so backgrounds carry alpha and the desktop shows through a little; text, controls, dialogs and
// toasts stay opaque. The browser preview gets it with ?glass=1, over a stand-in desktop so screenshots show the effect.
const GLASS_DEMO = !IN_TAURI && (() => { try { return new URLSearchParams(window.location.search).get("glass") === "1"; } catch { return false; } })();
if (IN_TAURI || GLASS_DEMO) document.documentElement.classList.add("glass");
if (GLASS_DEMO) document.documentElement.classList.add("glass-demo");
// The demo builds its placeholder state (step titles, server labels) with tr() at construction, like the sidecar builds its texts
// in the launcher's language: set the ?ui= language first, so a Russian screenshot is not half English.
if (!IN_TAURI) setUiLanguage(resolveUiLanguage(readDemoUiLanguage()));
const backend: Backend = IN_TAURI ? new TauriBackend() : new DemoBackend(DEMO_UI.scenario);
let splashClosed = false;

//#endregion

//#region §8 — Toasts (global service, errors stay 8 s, others 5 s)

type ToastVariant = "success" | "error" | "info";
interface ToastItem { id: number; message: string; variant: ToastVariant; leaving?: boolean }

let toastSeq = 0;
let toastList: ToastItem[] = [];
const toastListeners = new Set<(t: ToastItem[]) => void>();
function toastNotify() { const snap = [...toastList]; toastListeners.forEach(fn => fn(snap)); }
function toastDismiss(id: number) {
  toastList = toastList.map(t => t.id === id ? { ...t, leaving: true } : t);
  toastNotify();
  setTimeout(() => { toastList = toastList.filter(t => t.id !== id); toastNotify(); }, 200);
}
function toastAdd(message: string, variant: ToastVariant, ms: number) {
  const id = ++toastSeq;
  toastList = [...toastList.slice(-3), { id, message, variant }];
  toastNotify();
  setTimeout(() => toastDismiss(id), ms);
}
const toast = {
  success: (m: string) => toastAdd(m, "success", 5000),
  info: (m: string) => toastAdd(m, "info", 5000),
  error: (m: string) => toastAdd(m, "error", 8000),
};

function Toasts() {
  const [items, setItems] = useState<ToastItem[]>([]);
  useEffect(() => { toastListeners.add(setItems); return () => { toastListeners.delete(setItems); }; }, []);
  if (items.length === 0) return null;
  return (
    <div className="toasts" role="status" aria-live="polite">
      {items.map(t => (
        <div key={t.id} className={`toast ${t.variant}${t.leaving ? " out" : ""}`}>
          <span className="ti"><Icon name={t.variant === "success" ? "check" : t.variant === "error" ? "x" : "info"} size={12} stroke={3} /></span>
          <span className="tm">{t.message}</span>
          <button className="ibtn" aria-label={tr("Закрыть")} onClick={() => toastDismiss(t.id)}><Icon name="close" size={12} stroke={2.4} /></button>
        </div>
      ))}
    </div>
  );
}

//#endregion

//#region §9 — Icons (inline SVG, 24×24 grid, stroke = currentColor)

const ICON_PATHS: Record<string, ReactNode> = {
  settings: <><path d="M3 5h3m4 0h11M3 12h11m4 0h3M3 19h5m4 0h9" /><circle cx="8" cy="5" r="2" /><circle cx="16" cy="12" r="2" /><circle cx="10" cy="19" r="2" /></>,
  check: <path d="M20 6 9 17l-5-5" />,
  x: <path d="M18 6 6 18M6 6l12 12" />,
  close: <path d="M18 6 6 18M6 6l12 12" />,
  plus: <path d="M12 5v14M5 12h14" />,
  edit: <><path d="M12 20h9" /><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z" /></>,
  copy: <><rect x="9" y="9" width="12" height="12" rx="2.5" /><path d="M5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1" /></>,
  trash: <><path d="M3 6h18" /><path d="M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2" /><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6" /><path d="M10 11v6M14 11v6" /></>,
  folder: <path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z" />,
  log: <><path d="M8 6h13M8 12h13M8 18h13" /><path d="M3 6h.01M3 12h.01M3 18h.01" /></>,
  ship: <><path d="M12 2 4 20l8-4 8 4z" /><path d="M12 2v14" /></>,
  pin: <><path d="M12 21s-7-6.2-7-11.5A7 7 0 0 1 19 9.5C19 14.8 12 21 12 21z" /><circle cx="12" cy="9.5" r="2.5" /></>,
  coins: <><ellipse cx="12" cy="6" rx="7" ry="3" /><path d="M5 6v6c0 1.7 3.1 3 7 3s7-1.3 7-3V6" /><path d="M5 12v6c0 1.7 3.1 3 7 3s7-1.3 7-3v-6" /></>,
  mail: <><rect x="3" y="5" width="18" height="14" rx="2.5" /><path d="m3.5 7 8.5 6 8.5-6" /></>,
  eye: <><path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12z" /><circle cx="12" cy="12" r="3" /></>,
  eyeOff: <><path d="M10.6 5.1A10.4 10.4 0 0 1 12 5c6.4 0 10 7 10 7a17.6 17.6 0 0 1-2.4 3.3M6.6 6.6C3.7 8.4 2 12 2 12s3.6 7 10 7c1.9 0 3.6-.6 5-1.5" /><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2M3 3l18 18" /></>,
  lock: <><rect x="5" y="11" width="14" height="10" rx="2" /><path d="M8 11V7a4 4 0 0 1 8 0v4" /></>,
  key: <><circle cx="8" cy="15" r="4" /><path d="m10.8 12.2 9.2-9.2M17 6l3 3M14 9l2 2" /></>,
  chevron: <path d="m9 6 6 6-6 6" />,
  chevronDown: <path d="m6 9 6 6 6-6" />,
  refresh: <><path d="M3 12a9 9 0 1 0 3-6.7L3 8" /><path d="M3 3v5h5" /></>,
  alert: <><path d="M12 8v5" /><path d="M12 16.5h.01" /></>,
  info: <><path d="M12 16v-5" /><path d="M12 8h.01" /></>,
  plug: <><path d="M9 2v6M15 2v6" /><path d="M6 8h12v3a6 6 0 0 1-12 0z" /><path d="M12 17v5" /></>,
  user: <><circle cx="12" cy="8" r="4" /><path d="M4 21a8 8 0 0 1 16 0" /></>,
  userPlus: <><circle cx="10" cy="8" r="4" /><path d="M2.5 21a7.5 7.5 0 0 1 13.4-4.6" /><path d="M19 14v6M16 17h6" /></>,
  shield: <><path d="M12 3 5 6v5c0 4.6 3 8.4 7 10 4-1.6 7-5.4 7-10V6z" /><path d="m9 12 2 2 4-4" /></>,
  tray: <><path d="M4 14h4l1.5 3h5L16 14h4" /><path d="M4 14v4a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-4l-2.5-8h-11z" /></>,
  power: <><path d="M12 3v8" /><path d="M6.4 7.4a8 8 0 1 0 11.2 0" /></>,
};

function Icon({ name, size = 16, stroke = 2 }: { name: string; size?: number; stroke?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={Math.min(stroke, 2.2)}
      strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">{ICON_PATHS[name]}</svg>
  );
}
function PlayGlyph({ size = 20 }: { size?: number }) {
  return <svg width={size} height={size} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M7 4.5v15a1 1 0 0 0 1.5.86l12.2-7.5a1 1 0 0 0 0-1.72L8.5 3.64A1 1 0 0 0 7 4.5z" /></svg>;
}
function StopGlyph({ size = 16 }: { size?: number }) {
  return <svg width={size} height={size} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><rect x="5" y="5" width="14" height="14" rx="2.5" /></svg>;
}

/** Seeded star field for the scene (viewBox 1160×760): one path per brightness tier, fainter on the left where the text is. */
const SCENE_STARS: { d: string; o: number; warm: boolean }[] = (() => {
  let seed = 7;
  const rnd = () => (seed = (seed * 16807) % 2147483647) / 2147483647;
  const tiers = [0, 1, 2].flatMap(t => [{ d: "", o: [.22, .42, .7][t], warm: false }, { d: "", o: [.22, .42, .7][t], warm: true }]);
  for (let i = 0; i < 340; i++) {
    const x = rnd() * 1160, y = rnd() * 760, big = rnd() > .97, a = (.15 + rnd() * .55) * (x / 1160 * .7 + .3), warm = rnd() > .8;
    const r = big ? 1.1 : .55 + rnd() * .35;
    const tier = tiers[(a < .25 ? 0 : a < .45 ? 1 : 2) * 2 + (warm ? 1 : 0)];
    tier.d += `M${(x - r).toFixed(1)} ${y.toFixed(1)}a${r.toFixed(2)} ${r.toFixed(2)} 0 1 0 ${(2 * r).toFixed(2)} 0a${r.toFixed(2)} ${r.toFixed(2)} 0 1 0 ${(-2 * r).toFixed(2)} 0`;
  }
  return tiers.filter(t => t.d);
})();

/** The full-bleed scene behind the window (concept A): backdrop image, live stars, a small back-lit ship (our own generic wedge,
 *  decoration only, never a commander emblem). Running: the engines light and the ambient drift stops (no motion while the game runs).
 *  Failed: the scene desaturates. */
/**
 * Ship side-profile outlines, one file per game ship symbol: src/assets/ships/<symbol>.svg (for example python.svg,
 * krait_mkii.svg, federation_corvette.svg). Dropping a file in that folder is all it takes; Vite bundles it as a local URL.
 * Outline contract (so every ship sits and glows the same way): a side profile with the nose pointing LEFT and the main
 * exhaust at the RIGHT edge, roughly centred vertically, drawn dark (near #040308) with an optional warm rim on the upper
 * edge; transparent background; any aspect ratio (it is fitted into SHIP_BOX with "meet").
 */
const SHIP_OUTLINES: Record<string, string> = Object.fromEntries(
  Object.entries(import.meta.glob<string>("./assets/ships/*.svg", { eager: true, query: "?url", import: "default" }))
    .map(([file, url]) => [file.slice(file.lastIndexOf("/") + 1, -4).toLowerCase(), url]));

/** The game ship symbol from the summary ship type: the server sends the native name with spaces ("Krait MkII" -> krait_mkii). */
export function shipSymbol(type: string | null | undefined): string | null {
  const s = (type ?? "").trim().toLowerCase().replace(/[\s-]+/g, "_");
  return s && s !== "?" ? s : null;
}

/** The box a ship outline is fitted into, in the ship layer's own units (the generic ship spans the same box). */
const SHIP_BOX = { w: 372, h: 120 };

/**
 * Anchor the ship to the title row so viewport height and background cropping cannot move it into the cards.
 * Keep the outline, exhaust and in-game movement in the same coordinate system.
 */
function SceneShip({ type }: { type?: string | null }) {
  const sym = shipSymbol(type);
  const outline = sym ? SHIP_OUTLINES[sym] : undefined;
  return (
    <svg className="flyby" aria-hidden="true" viewBox="-44 -4 464 128">
      <defs>
        <linearGradient id="sc-hullrim" x1="1" y1="0" x2="0" y2="0"><stop offset="0" stopColor="#FFD7B5" stopOpacity=".85" /><stop offset="1" stopColor="#FFD7B5" stopOpacity=".05" /></linearGradient>
        <radialGradient id="sc-eng"><stop offset="0" stopColor="#DFF6FF" /><stop offset=".3" stopColor="#62D0FF" stopOpacity=".7" /><stop offset="1" stopColor="#62D0FF" stopOpacity="0" /></radialGradient>
      </defs>
      <g className="ship" data-ship={outline ? sym ?? undefined : "generic"}>
        {outline ? (
          <image href={outline} x="0" y="0" width={SHIP_BOX.w} height={SHIP_BOX.h} preserveAspectRatio="xMidYMid meet" />
        ) : (
          <>
            <path d="M0 64 L150 40 L288 34 L340 46 L372 58 L340 70 L288 80 L150 84 Z" fill="#040308" />
            <path d="M150 40 L232 22 L318 30 L340 46 L288 34 Z" fill="#0A0810" />
            <path d="M0 64 L150 40 L232 22 L318 30 L340 46 L372 58" fill="none" stroke="url(#sc-hullrim)" strokeWidth="1.6" />
          </>
        )}
        <g className="engine">
          <ellipse cx={outline ? SHIP_BOX.w + 4 : 376} cy={outline ? SHIP_BOX.h / 2 : 58} rx="30" ry="11" fill="url(#sc-eng)" />
        </g>
      </g>
    </svg>
  );
}

function Scene({ running, failed }: { running: boolean; failed: boolean }) {
  return (
    <div className={`scene${running ? " running" : ""}${failed ? " failed" : ""}`} aria-hidden="true">
      <svg viewBox="0 0 1160 760" preserveAspectRatio="xMidYMid slice">
        <g className="drift">
          <image href={backdropUrl} x="0" y="0" width="1160" height="760" preserveAspectRatio="xMidYMid slice" />
          {SCENE_STARS.map((t, i) => <path key={i} d={t.d} fill={t.warm ? "#FFE0C8" : "#DCE8FF"} fillOpacity={t.o} />)}
        </g>
      </svg>
      <div className="scene-scrim" />
    </div>
  );
}

//#endregion

//#region §10 — Hooks: busy flags, clock
// Concept A «Кино» is dark only (owner 2026-12-01): no light theme and no theme switch.

/** A local busy flag that the observed state clears (sptmm App.tsx:7946-7973), always with a safety timeout. */
function useBusyFlag(clearWhen: boolean, timeoutMs: number): [boolean, (v: boolean) => void] {
  const [on, setOn] = useState(false);
  useEffect(() => { if (on && clearWhen) setOn(false); }, [on, clearWhen]);
  useEffect(() => {
    if (!on) return;
    const t = setTimeout(() => setOn(false), timeoutMs);
    return () => clearTimeout(t);
  }, [on, timeoutMs]);
  return [on, setOn];
}

/** Re-renders only its caller once per second while `active`. */
function useNow(active: boolean): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!active) return;
    setNow(Date.now());
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [active]);
  return now;
}

//#endregion

//#region §11 — Derived state: primary button and status (one priority-ordered place each)

type PrimaryKind = "play" | "starting" | "stop" | "stopping" | "blocked";
interface Primary { kind: PrimaryKind; label: string; disabled: boolean }

interface Observed {
  session: SessionView;
  selected: ProfileView | null;
  playPending: boolean;
  stopPending: boolean;
  checkPending: boolean;
  checkIntent: boolean;
  /** The save gate for the selected profile: "checking" until its first result, "failed" when it could not be read (retry in the card),
   *  "missing" when no pilot save was found (and no developer override). «Играть» stays off in all three. */
  saveGate?: "checking" | "failed" | "missing" | null;
}

/** Highest priority first. The button is never driven by ad-hoc flags elsewhere. */
function derivePrimary(o: Observed): Primary {
  const s = o.session.state;
  if (!o.selected) return { kind: "blocked", label: tr("Играть"), disabled: true };
  if (s === "stopping" || o.stopPending) return { kind: "stopping", label: tr("Остановка…"), disabled: true };
  if (s === "running") return { kind: "stop", label: tr("Остановить"), disabled: false };
  if (s === "starting" || o.playPending || (s === "checking" && !o.checkIntent)) return { kind: "starting", label: tr("Запуск…"), disabled: true };
  if (s === "checking" || o.checkPending) return { kind: "blocked", label: tr("Играть"), disabled: true };
  if (!o.selected.remote || o.saveGate) return { kind: "blocked", label: tr("Играть"), disabled: true };
  return { kind: "play", label: tr("Играть"), disabled: false };
}

/** The sidecar's "launch cancelled" message: Russian when its language is Russian, else English (LauncherHost.PlayAsync). */
function isLaunchCancelled(message: string | null | undefined): boolean {
  return message === "Запуск отменён" || message === "Launch cancelled";
}

type Tone = "" | "ok" | "bad" | "acc" | "warn" | "wait";
interface StatusView { tone: Tone; live: boolean; pulse: boolean; title: string; detail: string; line: "none" | "indet" | "full"; center: string }

function deriveStatus(o: Observed, primary: Primary, steps: Step[], checks: CheckItem[]): StatusView {
  const s = o.session;
  const active = steps.find(x => x.status === "active");
  const name = o.selected?.name ?? "";
  const own = s.profile === null || s.profile === name;
  if (primary.kind === "stopping") return { tone: "warn", live: false, pulse: true, title: tr("Остановка…"), detail: tr("Ждём, пока игра закроется"), line: "indet", center: tr("Остановка") };
  if (primary.kind === "stop") return { tone: "ok", live: true, pulse: false, title: tr("Игра идёт"), detail: s.profile ?? name, line: "full", center: "running" };
  if (primary.kind === "starting") {
    return { tone: "acc", live: false, pulse: true, title: tr("Запуск…"), detail: active ? `${active.title} · ${active.detail}` : name, line: "indet", center: tr("Запуск") };
  }
  if (s.state === "checking" || o.checkPending) {
    const c = checks.find(x => x.status === "checking");
    return { tone: "acc", live: false, pulse: true, title: tr("Проверка…"), detail: c ? c.title : name, line: "indet", center: tr("Проверка") };
  }
  if (o.selected && !o.selected.remote) return { tone: "bad", live: false, pulse: false, title: tr("Профиль старого типа"), detail: tr("Создайте пилота или подключите профиль к серверу"), line: "none", center: tr("Игра не запущена") };
  if (s.state === "failed" && own) return { tone: "bad", live: false, pulse: false, title: tr("Запуск не удался"), detail: s.message ?? tr("Подробности в журнале"), line: "none", center: tr("Игра не запущена") };
  if (s.state === "stopped" && own) {
    return { tone: "ok", live: false, pulse: false, title: isLaunchCancelled(s.message) ? tr("Запуск отменён") : tr("Сессия завершена"),
      detail: s.exitCode === 0 ? tr("Игра закрыта") : s.exitCode !== null ? tr("Код выхода {0}", s.exitCode) : (s.message ?? name), line: "none", center: tr("Игра не запущена") };
  }
  if (!o.selected) return { tone: "", live: false, pulse: false, title: tr("Нет профиля"), detail: tr("Создайте пилота или добавьте профиль"), line: "none", center: tr("Игра не запущена") };
  if (o.saveGate === "checking") return { tone: "wait", live: false, pulse: true, title: tr("Проверяем сохранение пилота…"), detail: name, line: "indet", center: tr("Игра не запущена") };
  if (o.saveGate === "failed") return { tone: "bad", live: false, pulse: false, title: tr("Сохранение пилота не проверено"), detail: tr("Нажмите «Проверить» в карточке «Сохранение пилота»"), line: "none", center: tr("Игра не запущена") };
  if (o.saveGate === "missing") return { tone: "bad", live: false, pulse: false, title: tr("Сохранение пилота не найдено"), detail: tr("Установите официальную игру и создайте персонажа, или укажите папку с журналами"), line: "none", center: tr("Игра не запущена") };
  return { tone: "", live: false, pulse: false, title: tr("Готов к запуску"), detail: tr("{0} · нажмите «Играть»", name), line: "none", center: tr("Игра не запущена") };
}

//#endregion

//#region §12 — Small components

function Reveal({ icon, label, onClick, disabled, pressed, danger }: {
  icon: string; label: string; onClick: () => void; disabled?: boolean; pressed?: boolean; danger?: boolean;
}) {
  return (
    <button className={`reveal${danger ? " danger" : ""}`} onClick={onClick} disabled={disabled} aria-label={label} title={label}
      aria-pressed={pressed === undefined ? undefined : pressed}>
      <Icon name={icon} size={17} />
      <span className="lbl">{label}</span>
    </button>
  );
}

function Toggle({ checked, onChange, label, disabled }: { checked: boolean; onChange: (v: boolean) => void; label: string; disabled?: boolean }) {
  return (
    <button type="button" role="switch" className="toggle" aria-checked={checked} aria-label={label} disabled={disabled}
      onClick={() => onChange(!checked)} />
  );
}

function Segmented<T extends string>({ value, options, onChange, label, className }: {
  value: T; options: { value: T; label: string }[]; onChange: (v: T) => void; label: string; className?: string;
}) {
  const refs = useRef<(HTMLButtonElement | null)[]>([]);
  const onKey = (e: ReactKeyboardEvent, i: number) => {
    if (e.key !== "ArrowRight" && e.key !== "ArrowLeft") return;
    e.preventDefault();
    const n = (i + (e.key === "ArrowRight" ? 1 : -1) + options.length) % options.length;
    onChange(options[n].value);
    refs.current[n]?.focus();
  };
  return (
    <div className={`seg ${className ?? ""}`} role="radiogroup" aria-label={label}>
      {options.map((o, i) => (
        <button key={o.value} type="button" role="radio" aria-checked={o.value === value} tabIndex={o.value === value ? 0 : -1}
          ref={el => { refs.current[i] = el; }} onClick={() => onChange(o.value)} onKeyDown={e => onKey(e, i)}>{o.label}</button>
      ))}
    </div>
  );
}

function StatusDot({ tone, live, pulse }: { tone: Tone; live?: boolean; pulse?: boolean }) {
  return <span className={`dot ${tone}${live ? " live" : ""}${pulse ? " pulse" : ""}`} aria-hidden="true" />;
}

//#endregion

//#region §13 — Pilot bar (top): brand, profiles as pills, new profile / registration

function PilotBar({ profiles, selected, liveProfile, locked, launcher, onSelect, onNew, onRegister, onSetup, labelFor }: {
  profiles: ProfileView[]; selected: string | null; liveProfile: string | null; locked: boolean; launcher: LauncherInfo | null;
  labelFor: (profile: ProfileView) => string;
  onSelect: (name: string) => void; onNew: () => void; onRegister: () => void; onSetup: () => void;
}) {
  const listRef = useRef<HTMLDivElement>(null);
  const onKey = (e: ReactKeyboardEvent) => {
    const back = e.key === "ArrowLeft" || e.key === "ArrowUp";
    if (!back && e.key !== "ArrowRight" && e.key !== "ArrowDown") return;
    e.preventDefault();
    const i = profiles.findIndex(p => p.name === selected);
    const n = profiles[Math.max(0, Math.min(profiles.length - 1, i + (back ? -1 : 1)))];
    if (n && n.name !== selected) onSelect(n.name);
  };
  // Keep the selected pill in view when the list is wider than the bar (keyboard or a switch from elsewhere); while the keyboard is in
  // the list, focus follows the selection (roving tabindex), so it never stays on a pill that becomes tabIndex -1 or disabled.
  useEffect(() => {
    const list = listRef.current, el = list?.querySelector<HTMLElement>('[aria-selected="true"]');
    if (!list || !el) return;
    if (list.contains(document.activeElement) && document.activeElement !== el) el.focus({ preventScroll: true });
    const reveal = () => el.scrollIntoView({ block: "nearest", inline: "nearest" });
    reveal();
    const observer = new ResizeObserver(reveal);
    observer.observe(list);
    observer.observe(el);
    return () => observer.disconnect();
  }, [selected]);
  return (
    <header className="topbar">
      <div className="brand" title={launcher ? tr("Запущен из {0}{1}", launcher.directory, launcher.revision ? tr(" · ревизия {0}", launcher.revision) : "") : undefined}>
        <div className="brand-name">Elite <b>Offline</b></div>
        <div className="brand-sub">
          {tr("Лаунчер")} {launcher ? <b className="pkg">{launcher.label}</b> : null}{launcher?.revision ? <span className="mono"> · {shortRev(launcher.revision)}</span> : null}
        </div>
      </div>
      <div className="plist" role="listbox" aria-label={tr("Профили")} aria-orientation="horizontal" onKeyDown={onKey} ref={listRef}>
        {profiles.length === 0 && <div className="side-empty">{tr("Профилей пока нет.")}</div>}
        {profiles.map(p => {
          const sel = p.name === selected;
          const live = liveProfile === p.name;
          const label = labelFor(p);
          return (
            <button key={p.name} className={`pitem${live ? " playing" : ""}`} role="option" aria-selected={sel} title={label}
              disabled={locked && !sel} tabIndex={sel ? 0 : -1} onClick={() => !sel && onSelect(p.name)}>
              <i className={`role-dot ${serverOf(p).role}`} aria-hidden="true" />
              <span className="pname">{label}</span>
              <span className="pmeta">{p.subtitle}</span>
              {live && <span className="sr-only">{tr("Игра запущена")}</span>}
            </button>
          );
        })}
      </div>
      <div className="top-acts">
        <Reveal icon="shield" label={tr("Настройка")} onClick={onSetup} disabled={locked} />
        <button type="button" className="btn secondary sm create-pilot" onClick={onRegister} disabled={locked} aria-haspopup="dialog">
          <Icon name="userPlus" size={16} />{tr("Создать пилота")}
        </button>
        <Reveal icon="plus" label={tr("Добавить профиль")} onClick={onNew} disabled={locked} />
      </div>
    </header>
  );
}

//#endregion

//#region §14 — Hero: server status line, the commander name, facts

/** The server line above the commander name: one dot and one sentence (no box). */
type LocalStart = { pending: "start" | "stop" | null; disabled: boolean; run: (stop: boolean) => void };
function ServerStrip({ sel, health, local }: { sel: ProfileView; health: Health | undefined; local: LocalStart }) {
  if (!sel.remote) {
    return (
      <div className="server">
        <StatusDot tone="bad" />
        <span className="t">{tr("Сервер не указан")}</span>
      </div>
    );
  }
  const host = hostOf(sel.profile.remoteSolo?.address ?? "");
  if (!health) {
    return (
      <div className="server" title={host}>
        <StatusDot tone="wait" pulse />
        <span className="t">{tr("Проверяем сервер…")}</span><span className="d">{host}</span>
      </div>
    );
  }
  const occupied = health.online && health.players !== 0;
  const control = health.canControlLocal && (
    <button type="button" className="btn secondary sm start-local" onClick={() => local.run(health.online)}
      title={occupied ? tr("Сначала дождитесь выхода всех игроков.") : undefined}
      disabled={!!local.pending || local.disabled || occupied} aria-busy={!!local.pending}>
      {local.pending ? <span className="spin"/> : health.online ? <Icon name="power" size={14}/> : <PlayGlyph size={13}/>}
      {local.pending === "start" ? tr("Запуск сервера…") : local.pending === "stop" ? tr("Остановка сервера…")
        : health.online ? tr("Остановить сервер") : tr("Запустить сервер")}
    </button>
  );
  if (!health.online) {
    return (
      <div className="server" title={health.error ?? host}>
        <StatusDot tone="bad" />
        <span className="t">{tr("Сервер не отвечает")}</span>
        {control || <span className="d">{health.error ?? host}</span>}
      </div>
    );
  }
  const parts: string[] = [];
  if (health.players !== null) parts.push(`${health.players} ${plural(health.players, tr("игрок"), tr("игрока"), tr("игроков"))}`);
  if (health.protocol !== null) parts.push(tr("протокол {0}", health.protocol));
  const role = serverOf(sel).role;
  return (
    <div className="server" title={host}>
      <StatusDot tone={role === "test" ? "warn" : "ok"} />
      <span className="t">{serverOf(sel).label} {tr("в сети")}</span><span className="d">{parts.join(" · ") || host}</span>
      {control}
    </div>
  );
}

/** The commander is typography and data only: no avatar, emblem or initials (owner rule 2026-12-01). */
function PilotTitle({ name, title }: { name: string; title: string }) {
  const heading = useRef<HTMLHeadingElement>(null);
  useLayoutEffect(() => {
    const el = heading.current;
    if (!el) return;
    // Measure the rendered glyphs. At the readable floor, let CSS wrap the full name.
    const fit = () => {
      if (!el.isConnected || !el.clientWidth) return;
      el.style.removeProperty("font-size");
      el.style.whiteSpace = "nowrap";
      const max = parseFloat(getComputedStyle(el).fontSize);
      if (el.scrollWidth > el.clientWidth) {
        el.style.fontSize = Math.max(26, Math.floor(max * (el.clientWidth - 2) / el.scrollWidth)) + "px";
      }
      el.style.removeProperty("white-space");
    };
    fit();
    const observer = new ResizeObserver(fit);
    observer.observe(el);
    document.fonts.addEventListener("loadingdone", fit);
    return () => {
      observer.disconnect();
      document.fonts.removeEventListener("loadingdone", fit);
    };
  }, [name]);
  return <h1 ref={heading} title={title}>{name}</h1>;
}

function Hero({ sel, summary, health, local }: { sel: ProfileView; summary: Summary | null | undefined; health: Health | undefined; local: LocalStart }) {
  const s = summary ?? null;
  const title = s?.commander || sel.name;
  const ship = s ? fmtShip(s.ship) : null;
  const place = s?.location ? [s.location.system, s.location.station].filter(Boolean).join(" · ") : null;
  const client = sel.client ?? null;
  return (
    <header className="hero">
      <div className="hero-micro">
        <ServerStrip sel={sel} health={health} local={local} />
        {s?.stale && <span className="badge warn" title={tr("Сервер не ответил, показаны сохранённые данные")}>{tr("данные на")} {fmtStamp(s.at)}</span>}
        {sel.remote && client?.foreignBuild && (
          <span className="badge warn" title={tr("Профиль запускает клиент из {0}, а не из папки этого лаунчера.", client.buildDirectory)}>{tr("клиент из другого пакета")}</span>
        )}
      </div>
      <div className="hero-name">
        <span className="cmdr-k" aria-hidden="true">{s ? "CMDR" : tr("Профиль")}</span>
        <PilotTitle title={title} name={s ? title.replace(/^cmdr\s+/i, "") : title} />
        <SceneShip type={s?.ship?.type} />
      </div>
      {s ? (
        <dl className="facts">
          {ship && <div className="fact"><dt>{tr("Корабль")}</dt><dd className="ell" title={ship}>{ship}</dd></div>}
          {place && (
            <div className="fact"><dt>{tr("Где")}</dt>
              <dd><span className="ell" title={place}>{place}</span>{s.location && <span className="tag">{s.location.docked ? tr("в доке") : tr("в полёте")}</span>}</dd>
            </div>
          )}
          {s.credits !== null && <div className="fact"><dt>{tr("Баланс")}</dt><dd className="num">{fmtCredits(s.credits)}</dd></div>}
        </dl>
      ) : (
        <div className="facts plain">
          <span>{sel.subtitle}</span>
          {sel.remote && <span className="dim">{tr("Данные командира появятся после первого входа")}</span>}
        </div>
      )}
    </header>
  );
}

//#endregion

//#region §15 — Left column: login + profile cards

/** The launcher made this account with a password nobody has seen (GeneratedPilot in the launcher core): the entry in Windows is the only way in. */
const isGeneratedPilot = (email: string | null | undefined) => /@pilot\.invalid\s*$/i.test(email ?? "");

function LoginCard({ sel, password, setPassword, stored, rejected, remember, setRemember, pwError, locked, onForget, onForgetRejected, onEnter, inputRef }: {
  sel: ProfileView; password: string; setPassword: (v: string) => void; stored: boolean | null; rejected: boolean;
  remember: boolean; setRemember: (v: boolean) => void; pwError: string | null; locked: boolean;
  onForget: () => void; onForgetRejected: () => void; onEnter: () => void; inputRef: RefObject<HTMLInputElement | null>;
}) {
  const [show, setShow] = useState(false);
  // Present the built-in owner's name. Keep the full login in the editor and credential store.
  const email = (sel.profile.remoteSolo?.email ?? "").replace(/^local-owner@[^@.]+\.local$/i, "local-owner");
  const hasStored = stored === true;
  const staleStored = hasStored && rejected;
  const generated = isGeneratedPilot(email);
  return (
    <section className="gcard c-login" aria-labelledby="h-login">
      <div className="sec-title">
        <h2 id="h-login">{tr("Вход")}</h2>
        {staleStored
          ? <span className="badge warn"><Icon name="alert" size={11} stroke={3} />{tr("Пароль устарел")}</span>
          : hasStored && <span className="badge ok"><Icon name="check" size={11} stroke={3} />{tr("Пароль сохранён")}</span>}
      </div>
      <div className="card login">
        <div className="row" style={{ justifyContent: "flex-start" }}>
          <span className="dim" style={{ display: "inline-flex", alignItems: "center", gap: 8, minWidth: 0 }}>
            <Icon name="mail" size={16} />
            <span className="ell sel-text" style={{ color: "var(--text)", fontWeight: 600 }} title={email}>{email || tr("почта не указана")}</span>
          </span>
        </div>
        {staleStored && (
          <div className="warnrow" role="alert">
            <span className="bi"><Icon name="alert" size={13} stroke={3} /></span>
            <div className="grow" style={{ minWidth: 0 }}>
              <div className="bt">{tr("Сохранённый пароль не подошёл")}</div>
              <div className="bd">{tr("Сервер его не принял — возможно, пароль сменили. Введите новый: после удачного входа он сохранится вместо старого.")}</div>
              <div className="acts">
                <button type="button" className="btn secondary sm" disabled={locked} onClick={() => inputRef.current?.focus()}>{tr("Ввести заново")}</button>
                {!generated && <button type="button" className="btn ghost sm" disabled={locked} onClick={onForgetRejected}>{tr("Забыть")}</button>}
              </div>
            </div>
          </div>
        )}
        <div className="field">
          <label htmlFor="pw">
            <span>{tr("Пароль")}</span>
            {hasStored && !staleStored && !generated && <button type="button" className="btn link" onClick={onForget} disabled={locked} style={{ fontSize: 12.5 }}>{tr("Забыть")}</button>}
          </label>
          <div className={`input${pwError ? " bad" : ""}`}>
            <input id="pw" ref={inputRef} type={show ? "text" : "password"} value={password} autoComplete="off" spellCheck={false} disabled={locked}
              placeholder={staleStored ? tr("Новый пароль") : hasStored ? tr("Пароль сохранён") : tr("Пароль от сервера")}
              aria-invalid={pwError ? true : undefined} aria-describedby="pw-hint"
              onChange={e => setPassword(e.target.value)} onKeyDown={e => { if (e.key === "Enter") { e.preventDefault(); onEnter(); } }} />
            {password && (
              <button type="button" className="ibtn" onClick={() => setShow(v => !v)} aria-label={show ? tr("Скрыть пароль") : tr("Показать пароль")} title={show ? tr("Скрыть") : tr("Показать")}>
                <Icon name={show ? "eyeOff" : "eye"} size={16} />
              </button>
            )}
          </div>
          <div id="pw-hint" className={`hint${pwError ? " bad" : ""}`}>
            {pwError ?? (staleStored ? tr("Пароль уходит только на ваш сервер.") : hasStored ? tr("Можно не вводить — лаунчер возьмёт сохранённый.") : tr("Пароль уходит только на ваш сервер."))}
          </div>
        </div>
        {(!hasStored || staleStored || password) && (
          <div className="toggle-row" onClick={() => !locked && setRemember(!remember)}>
            <span onClick={e => e.stopPropagation()}><Toggle checked={remember} onChange={setRemember} label={tr("Запомнить пароль")} disabled={locked} /></span>
            <div>
              <div className="k">{tr("Запомнить пароль")}</div>
              <div className="hint">{tr("Хранится в Windows, зашифрован для вашей учётной записи. Сохраняется, только если сервер его принял.")}</div>
            </div>
          </div>
        )}
      </div>
    </section>
  );
}

/** The key name for the sidecar (TerminalHotkey.cs), from a KeyboardEvent.code; null for a key the terminal cannot use. */
function hotkeyKeyName(code: string): string | null {
  const m = /^(?:Key([A-Z])|Digit([0-9])|(F(?:[1-9]|1[0-9]|2[0-4]))|(Numpad(?:[0-9]|Add|Subtract|Multiply|Divide|Decimal)))$/.exec(code);
  if (m) return m[1] ?? m[2] ?? m[3] ?? m[4];
  return ["Insert", "Delete", "Home", "End", "PageUp", "PageDown", "Pause", "ScrollLock"].includes(code) ? code : null;
}
/** The canonical combination (Ctrl, Alt, Shift order), or why it cannot be used. Same rules as TerminalHotkey.Refusal, which has the last word. */
function hotkeyFromEvent(e: ReactKeyboardEvent): { combo: string } | { refused: string } {
  if (e.code === "Escape") return { refused: tr("Esc занят: он закрывает окна терминала.") };
  const key = hotkeyKeyName(e.code);
  if (!key) return { refused: tr("Эта клавиша не подходит.") };
  const modified = e.ctrlKey || e.altKey || e.shiftKey;
  if (!modified && (key.length === 1 || key.startsWith("Numpad"))) return { refused: tr("Буквы, цифры и цифровой блок нужны терминалу и игре: добавьте Shift, Ctrl или Alt.") };
  if (e.altKey && !e.ctrlKey && !e.shiftKey && key === "F4") return { refused: tr("Alt+F4 закрывает игру.") };
  if (e.ctrlKey && e.altKey && key === "Delete") return { refused: tr("Ctrl+Alt+Delete занято системой.") };
  return { combo: (e.ctrlKey ? "Ctrl+" : "") + (e.altKey ? "Alt+" : "") + (e.shiftKey ? "Shift+" : "") + key };
}

/** The key that opens the terminal: click, press the combination; Esc cancels; the reset goes back to F10. */
function HotkeyField({ value, disabled, onChange }: { value: string; disabled: boolean; onChange: (combo: string) => void }) {
  const [capturing, setCapturing] = useState(false);
  const [refused, setRefused] = useState<string | null>(null);
  const onKeyDown = (e: ReactKeyboardEvent) => {
    if (!capturing) return;
    e.preventDefault(); e.stopPropagation();
    if (["ShiftLeft", "ShiftRight", "ControlLeft", "ControlRight", "AltLeft", "AltRight", "MetaLeft", "MetaRight"].includes(e.code)) return;   // waiting for the key itself
    if (e.code === "Escape" && !e.ctrlKey && !e.altKey && !e.shiftKey) { setCapturing(false); setRefused(null); return; }
    const result = hotkeyFromEvent(e);
    if ("refused" in result) { setRefused(result.refused); return; }
    setCapturing(false); setRefused(null); onChange(result.combo);
  };
  return (
    <>
      <button type="button" className="btn ghost sm mono" disabled={disabled} aria-label={tr("Клавиша терминала: нажмите, затем клавишу")} onClick={() => { setCapturing(true); setRefused(null); }}
        onKeyDown={onKeyDown} onBlur={() => setCapturing(false)}>{capturing ? tr("Нажмите клавишу…") : value}</button>
      {" "}<button type="button" className="btn ghost sm" disabled={disabled || value === "F10"} onClick={() => { setCapturing(false); setRefused(null); onChange("F10"); }}>{tr("Сбросить на F10")}</button>
      {refused && <div className="hint" role="alert" style={{ color: "var(--danger)" }}>{refused}</div>}
    </>
  );
}

/** «Терминал командира (F10)»: the per-profile toggle (default on), the key that opens it and the terminal's appearance, written into each launch. */
// Keep pending slider edits alive when the settings sheet closes.
function useTerminalDraft(sel: ProfileView | null | undefined, onSave: (t: TerminalSettings) => Promise<void>) {
  const view = sel?.terminal;
  const [draft, setDraft] = useState<TerminalSettings>(view?.settings ?? DEFAULT_TERMINAL);
  const [error, setError] = useState<string | null>(null);
  const saved = useRef(JSON.stringify(view?.settings ?? DEFAULT_TERMINAL));
  // Reset the draft only when the saved values really changed (every state event brings a new object), so a drag is never undone.
  const savedJson = JSON.stringify(view?.settings ?? DEFAULT_TERMINAL);
  const lastName = useRef(sel?.name);
  const pending = useRef<(() => void) | null>(null);
  const timer = useRef<number | undefined>(undefined);
  const writing = useRef(Promise.resolve());
  const flush = useCallback(() => {
    pending.current?.();
    return writing.current;
  }, []);
  useEffect(() => {
    const switched = lastName.current !== sel?.name; lastName.current = sel?.name;
    const previous = saved.current; saved.current = savedJson;
    // keep a pending edit; take the saved values on a profile switch or when nothing was edited
    setDraft(d => switched || JSON.stringify(d) === previous ? JSON.parse(savedJson) as TerminalSettings : d);
    if (switched) setError(null);
  }, [sel?.name, savedJson]);
  // Capture the target profile when editing. Finish a slider drag before switching profiles,
  // closing the sheet or starting the game. Keep saves ordered even on a slow sidecar.
  useEffect(() => () => { void flush(); }, [sel?.name, flush]);
  const set = (patch: Partial<TerminalSettings>) => {
    const next = { ...draft, ...patch };
    const owner = sel?.name;
    setDraft(next);
    window.clearTimeout(timer.current);
    const write = () => {
      if (pending.current !== write) return;
      window.clearTimeout(timer.current);
      pending.current = null;
      writing.current = writing.current.then(async () => {
        try { await onSave(next); if (lastName.current === owner) setError(null); }
        catch (e) {
          const message = errText(e);
          if (lastName.current === owner) setError(message);
          else toast.error(message);
        }
      });
    };
    pending.current = write;
    if ("opacity" in patch || "scale" in patch) timer.current = window.setTimeout(write, 400);
    else write();
  };
  const key = draft.hotkey || "F10";
  const about = tr("Кошелёк, иски, репутация и миссии с сервера поверх игры, клавиша ") + key + tr(". Работает внутри этого запуска; в папку игры ничего не ставится.");
  return { view, draft, set, key, about, error, flush };
}
type TerminalDraft = ReturnType<typeof useTerminalDraft>;

function TerminalCard({ terminal, locked, onOpen }: { terminal: TerminalDraft; locked: boolean; onOpen: () => void }) {
  const { view, draft, set, key, about, error } = terminal;
  if (!view) return null;
  const off = view.unavailable !== null;
  return (
    <section className="gcard c-term" aria-labelledby="h-term">
      <div className="sec-title"><h2 id="h-term" title={off ? undefined : about}>{tr("Терминал командира (")}{key})</h2></div>
      <div className="term-row">
        <Toggle checked={draft.enabled && !off} onChange={v => set({ enabled: v })} label={tr("Терминал командира ({0})", key)} disabled={locked || off} />
        <span className="hint grow" title={off ? undefined : about}>{off ? view.unavailable : tr("Клавиша {0}", key)}</span>
        {!off && <button type="button" className="btn link term-more" aria-haspopup="dialog" onClick={onOpen}>{tr("Настроить")}</button>}
      </div>
      {error && <div className="hint bad" role="alert">{error}</div>}
    </section>
  );
}

function LaunchSettings({ sel, terminal, locked: sessionLocked, uiLanguage, onUiLanguage, onLanguage, onClose, onEdit, updates, backend }: {
  backend: Backend;
  sel: ProfileView; terminal: TerminalDraft; locked: boolean; uiLanguage: UiLanguageSetting;
  onUiLanguage: (l: UiLanguageSetting) => void; onLanguage: (l: Lang) => void; onClose: () => void; onEdit: () => void; updates?: Updates;
}) {
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => { box.current?.focus(); }, []);
  const { view, draft, set, key, about, error } = terminal;
  const lang = sel.profile.gameLanguage ?? "";
  const [opening, setOpening] = useState(false);
  const [removalError, setRemovalError] = useState<string | null>(null);
  const locked = sessionLocked || opening;
  const unavailable = locked || !backend.openUninstall || updates?.installing || updates?.checking || updatePolling(updates?.view ?? null);
  const removalHint = sessionLocked ? tr("Закройте игру и дождитесь завершения проверки.")
    : tr("Откроется EDO Setup, а лаунчер закроется. Вы сможете выбрать компоненты и подтвердить удаление.");
  const uninstall = async () => {
    const open = backend.openUninstall?.bind(backend);
    if (!open || unavailable) return;
    setOpening(true);
    setRemovalError(null);
    try {
      await terminal.flush();
      await openUninstallDialog(open, () => backend.confirmClose("stop"));
    } catch (e) {
      setRemovalError(errText(e));
      setOpening(false);
    }
  };
  return (
    <Modal onClose={() => { if (!opening) onClose(); }} labelledBy="pref-title">
      <div className="sheet preferences" ref={box} tabIndex={-1}>
        <div className="sheet-head">
          <div className="grow"><h3 id="pref-title">{tr("Настройки")}</h3><p className="sub">{sel.name}</p></div>
          <button type="button" className="ibtn" disabled={opening} onClick={onClose} aria-label={tr("Закрыть")}><Icon name="close" /></button>
        </div>
        <div className="sheet-body">
          <div className="field">
            <label htmlFor="pref-ui">{tr("Язык интерфейса EDO")}</label>
            <Dropdown className="langsel" id="pref-ui" label={tr("Язык интерфейса EDO")} value={uiLanguage}
              options={uiLanguageOptions()} disabled={opening} onChange={onUiLanguage} />
          </div>
          {sel.remote && <div className="field">
            <label htmlFor="pref-language">{tr("Язык игры")}</label>
            <Dropdown<Lang> className="langsel" id="pref-language" label={tr("Язык игры")}
              value={lang} disabled={locked} onChange={onLanguage}
              title={tr("Один пилот — один язык: он общий для всех серверов этого пилота и применяется при следующем запуске игры.")}
              options={[
                { value: "en", label: "English" }, { value: "ru", label: tr("Русский") },
                ...(lang !== "ru" && lang !== "en" ? [{ value: lang, label: lang ? langLabel(lang) : tr("Как в игре") }] : []),
              ]} />
          </div>}
          {view && <section className="full" aria-labelledby="pref-terminal">
            <div className="term-row"><h4 id="pref-terminal" className="grow">{tr("Терминал командира ({0})", key)}</h4>
              <Toggle checked={draft.enabled && !view.unavailable} onChange={v => set({ enabled: v })} label={tr("Терминал командира ({0})", key)} disabled={locked || !!view.unavailable} />
            </div>
            <p className="hint">{view.unavailable ?? about}</p>
            {!view.unavailable && <>
              <dl className="kv term-controls">
                <dt>{tr("Клавиша")}</dt>
                <dd><HotkeyField value={key} disabled={locked} onChange={combo => set({ hotkey: combo })} /></dd>
                <dt>{tr("Цвет")}</dt>
                <dd>
                  <Dropdown className="input inline-sel" value={draft.palette} disabled={locked} label={tr("Цвет терминала")}
                    onChange={palette => set({ palette, customAccent: palette === PALETTE_CUSTOM && !draft.customAccent ? "33AAEE" : draft.customAccent })}
                    options={[
                      { value: PALETTE_GAME, label: tr("Как в игре") },
                      ...TERMINAL_PRESETS().map((label, value) => ({ value, label })),
                      { value: PALETTE_CUSTOM, label: tr("Свой цвет") },
                    ]} />
                  {draft.palette === PALETTE_CUSTOM
                    ? <> <input type="color" aria-label={tr("Свой цвет")} disabled={locked} value={"#" + (draft.customAccent || "33AAEE")} onChange={e => set({ customAccent: e.target.value.slice(1).toUpperCase() })} /></>
                    : draft.palette === PALETTE_GAME
                      ? <> <span aria-hidden style={{ display: "inline-block", width: 14, height: 14, verticalAlign: "middle", background: "#" + view.gameAccent }} /> <span className="mono">#{view.gameAccent}</span></>
                      : null}
                </dd>
                <dt>{tr("На весь экран")}</dt><dd><Toggle checked={draft.fullscreen} onChange={v => set({ fullscreen: v })} label={tr("Открывать терминал на весь экран игры")} disabled={locked} /></dd>
                <dt>{tr("Открывать свёрнутым")}</dt><dd><Toggle checked={draft.minimised} onChange={v => set({ minimised: v })} label={tr("Открывать свёрнутым")} disabled={locked} /></dd>
                <dt>{tr("Прозрачность")}</dt>
                <dd><input type="range" min={0.55} max={1} step={0.01} value={draft.opacity} disabled={locked} aria-label={tr("Прозрачность панели")}
                  onChange={e => set({ opacity: Number(e.target.value) })} /> <span className="mono">{Math.round(draft.opacity * 100) + "%"}</span></dd>
                <dt>{tr("Масштаб")}</dt>
                <dd><input type="range" min={0.75} max={1.25} step={0.01} value={draft.scale} disabled={locked} aria-label={tr("Масштаб интерфейса")}
                  onChange={e => set({ scale: Number(e.target.value) })} /> <span className="mono">{Math.round(draft.scale * 100) + "%"}</span></dd>
                <dt>{tr("Строки развёртки")}</dt><dd><Toggle checked={draft.scanlines} onChange={v => set({ scanlines: v })} label={tr("Строки развёртки")} disabled={locked} /></dd>
                <dt>{tr("Метка повестки")}</dt><dd><Toggle checked={draft.summonsMark} onChange={v => set({ summonsMark: v })} label={tr("Красная метка на кнопке терминала")} disabled={locked} /></dd>
                <dt>{tr("Короткие суммы")}</dt><dd><Toggle checked={draft.shortSums} onChange={v => set({ shortSums: v })} label={tr("Короткие суммы")} disabled={locked} /></dd>
              </dl>
              <div className="hint" style={{ marginTop: "var(--s2)" }}>{tr("«Как в игре»: цвет считается из настроек HUD этого профиля (GraphicsConfigurationOverride.xml) при каждом запуске; слишком тёмный цвет терминал осветлит, чтобы текст читался. Вид, изменённый в игре (вкладка «Вид», полный экран, свёрнутая полоска), сохраняется сюда после выхода из игры.")}</div>
            </>}
            {error && <div className="hint bad" role="alert">{error}</div>}
          </section>}
          {updates && <UpdateSettings updates={updates} />}
        </div>
        {removalError && <p className="removal-error hint bad" role="alert">{removalError}</p>}
        <div className="sheet-foot">
          <button type="button" className="btn ghost uninstall" onClick={() => void uninstall()} title={removalHint}
            disabled={unavailable} aria-haspopup="dialog" aria-description={removalHint}>
            {opening ? <span className="spin" /> : <Icon name="trash" size={15} />}{tr("Удалить EDO…")}
          </button>
          <button className="btn secondary" onClick={onEdit} disabled={locked}><Icon name="edit" />{tr("Изменить профиль")}</button>
          <button className="btn primary" disabled={opening} onClick={onClose}>{tr("Готово")}</button>
        </div>
      </div>
    </Modal>
  );
}

//#region Update channel (docs/release/UPDATE-CHANNEL-SPEC.md)

interface Updates {
  view: UpdateView | null; checking: boolean; checkError: string | null; dismissed: string | null; installing: boolean;
  check(manual: boolean): Promise<void>; download(): Promise<void>; install(): Promise<void>; dismiss(): void;
}

/** The startup check runs once per launcher process. Reconnect checks are throttled for 6 h. Poll while the sidecar downloads,
 *  and the actions of the banner and the Settings section. Never blocks Play: every failure stays inside this hook. `connected`: the
 *  launcher state has loaded; the automatic check waits for it (the sidecar may still be starting) and runs again after a reconnect. */
function useUpdates(backend: Backend, connected: boolean): Updates {
  const [view, setView] = useState<UpdateView | null>(null);
  const [checking, setChecking] = useState(false);
  const [checkError, setCheckError] = useState<string | null>(null);
  const [dismissed, setDismissed] = useState<string | null>(null);
  const [installing, setInstalling] = useState(false);
  const autoChecked = useRef(false);
  useEffect(() => {
    if (!connected) { autoChecked.current = false; return; }
    if (autoChecked.current || !backend.checkUpdate) return;
    autoChecked.current = true;
    backend.checkUpdate(false).then(setView).catch(() => { autoChecked.current = false; /* silent; retried on the next connect */ });
  }, [connected, backend]);
  const polling = updatePolling(view);
  useEffect(() => {
    if (!polling || !backend.updateState) return;
    let alive = true;
    const t = setInterval(() => { backend.updateState?.().then(v => { if (alive) setView(v); }).catch(() => { /* keep the last view */ }); }, 1000);
    return () => { alive = false; clearInterval(t); };
  }, [polling, backend]);
  const check = async (manual: boolean) => {
    if (!backend.checkUpdate) return;
    setChecking(true); setCheckError(null);
    try { const v = await backend.checkUpdate(manual); setView(v); if (manual) setCheckError(v.error); }
    catch (e) { if (manual) setCheckError(errText(e)); }
    finally { setChecking(false); }
  };
  const download = async () => {
    if (!backend.downloadUpdate) return;
    try { setView(await backend.downloadUpdate()); } catch (e) { toast.error(errText(e)); }
  };
  // EDO Setup replaces the launcher folder: once it started, the launcher closes (the sidecar refused while a game or a launch runs).
  const install = async () => {
    if (!backend.installUpdate || installing) return;
    setInstalling(true);
    try {
      const reply = await backend.installUpdate();
      if (!reply.started) return;
      toast.success(reply.message);
      await backend.confirmClose("stop");
    } catch (e) {
      toast.error(errText(e));
    } finally {
      setInstalling(false);
      backend.updateState?.().then(setView).catch(() => { /* keep the last view */ });
    }
  };
  return { view, checking, checkError, dismissed, installing, check, download, install, dismiss: () => setDismissed(view?.offer?.commit ?? null) };
}

function sizeText(bytes: number): string {
  const s = updateSize(bytes);
  return s.gb ? tr("{0} ГБ", s.value) : tr("{0} МБ", s.value);
}

/** «Доступна версия X»: notes, «Скачать и установить», progress, «Установить сейчас». Rendered with the other banners of the main screen. */
function UpdateBanner({ updates, gameRunning }: { updates: Updates; gameRunning: boolean }) {
  const { view } = updates;
  const kind = updateBanner(view, updates.dismissed);
  if (kind === "none" || !view?.offer) return null;
  const offer = view.offer;
  const notes = updateNotes(offer, uiLanguage());
  const progress = updateProgress(view);
  const title = kind === "ready" || kind === "started" ? tr("Обновление {0} готово к установке", offer.label) : tr("Доступна версия {0}", offer.label);
  return (
    <div className="banner" role="status">
      <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
      <div style={{ minWidth: 0, flex: 1 }}>
        <div className="bt">{title}</div>
        {notes && <div className="bd sel-text" style={{ whiteSpace: "pre-line" }}>{notes}</div>}
        {kind === "busy" && <div className="bd">{view.phase === "downloading"
          ? tr("Загрузка: {0}% из {1}", progress ?? 0, sizeText(offer.size))
          : view.phase === "verifying" ? tr("Проверка подписи и контрольной суммы…") : tr("Распаковка…")}</div>}
        {kind === "failed" && view.error && <div className="bd bad sel-text">{tr("Не удалось: {0}", view.error)}</div>}
        {kind === "manual" && view.installNote && <div className="bd sel-text">{view.installNote}</div>}
        {kind === "started" && <div className="bd">{tr("Установщик EDO запущен. Если лаунчер не закрылся сам, закройте его, чтобы установщик мог его обновить.")}</div>}
        {kind === "ready" && <div className="bd">{gameRunning
          ? tr("Закройте игру: установщик обновит файлы, из которых она запущена.")
          : tr("Установщик EDO обновит сервер и лаунчер на месте. Лаунчер закроется; прогресс и настройки сохранятся.")}</div>}
        <div style={{ display: "flex", gap: "var(--s2)", marginTop: "var(--s2)", flexWrap: "wrap" }}>
          {(kind === "available" || kind === "failed") && <button type="button" className="btn primary" onClick={() => void updates.download()}>
            {kind === "failed" ? tr("Повторить загрузку") : tr("Скачать и установить ({0})", sizeText(offer.size))}</button>}
          {kind === "busy" && <span className="spin" aria-label={tr("Загрузка обновления")} />}
          {(kind === "ready" || kind === "started") && <button type="button" className="btn primary"
            disabled={gameRunning || updates.installing || view.phase === "starting"} onClick={() => void updates.install()}>
            {updates.installing || view.phase === "starting" ? <span className="spin" /> : null}{kind === "started" ? tr("Запустить установщик снова") : tr("Установить сейчас")}</button>}
          {kind !== "busy" && kind !== "ready" && kind !== "started" && <button type="button" className="btn ghost" onClick={updates.dismiss}>{tr("Позже")}</button>}
        </div>
      </div>
    </div>
  );
}

/** The Settings section: the current state and «Проверить обновления» (a manual check shows its error). */
function UpdateSettings({ updates }: { updates: Updates }) {
  const { view } = updates;
  const status = !view ? tr("Проверка ещё не выполнялась.")
    : !view.configured ? tr("Обновления отключены в этой сборке.")
    : view.offer ? tr("Доступна версия {0}.", view.offer.label)
    : view.phase === "upToDate" ? tr("Установлена последняя версия.")
    : tr("Проверка ещё не выполнялась.");
  return (
    <section className="full" aria-labelledby="pref-updates">
      <div className="term-row"><h4 id="pref-updates" className="grow">{tr("Обновления")}</h4>
        <button type="button" className={`btn secondary${updates.checking ? " busy" : ""}`} disabled={updates.checking || !!view && !view.configured}
          onClick={() => void updates.check(true)}>{updates.checking ? <span className="spin" /> : null}{tr("Проверить обновления")}</button>
      </div>
      <p className="hint" role="status">{status}</p>
      {updates.checkError && <div className="hint bad" role="alert">{updates.checkError}</div>}
    </section>
  );
}

//#endregion
//#region Server admin tab (docs/SERVER-ADMIN-TAB.md)

const ADMIN_GROUPS = (): Record<string, string> => ({
  economy: tr("Экономика"), missions: tr("Миссии"), engineering: tr("Инженеры"), carrier: tr("Носители"), galaxy: tr("Галактика"), director: tr("Режиссёр событий"),
  justice: tr("Правосудие"), store: tr("Магазин"), thargoid: tr("Таргоиды"), powerplay: "Powerplay", diagnostics: tr("Диагностика"), data: tr("Данные сервера"),
});
const ADMIN_RESULT = (): Record<string, string> => ({
  applied: tr("Настройки применены, сервер перезапущен."),
  rolled_back: tr("Сервер не поднялся с новыми настройками. Прежние настройки восстановлены."),
  rollback_failed: tr("Откат не удался: сервер не запустился. Нужна проверка на сервере."),
  refused: tr("Сервер отказался применять настройки. Ничего не изменено."),
  not_picked_up: tr("Помощник на сервере не ответил. Ничего не изменено."),
});
const ADMIN_CODE = (): Record<string, string> => ({
  health_timeout: tr("Сервер не ответил вовремя после запуска."), start_failed: tr("Служба не запустилась."), service_error: tr("Служба не запустилась."),
  players_online: tr("На сервере появился игрок."), live_drift: tr("Файлы на сервере изменены вручную и не совпадают с проверенным манифестом."),
  verification_failed: tr("Проверка на сервере не пройдена."), invalid_value: tr("Значение не прошло проверку на сервере."), data_changed: tr("Изменились файлы данных сервера."),
  base_changed: tr("Файлы настроек изменились после сохранения."), server_down: tr("Сервер не отвечал."), interrupted: tr("Применение прервалось."), name_not_allowed: tr("Настройка не разрешена."),
  stale_request: tr("Запрос устарел: сервер перезапускался или ждать пришлось слишком долго. Повторите."), wrong_unit: tr("Помощник на сервере настроен на другую службу. Нужна проверка на сервере."),
});
const ADMIN_RESTART_RESULT = (): Record<string, string> => ({
  restarted: tr("Сервер перезапущен. Настройки не менялись."),
  restart_failed: tr("Сервер не поднялся после перезапуска. Настройки не менялись, откатывать нечего. Нужна проверка на сервере."),
  restart_interrupted: tr("Перезапуск не завершился как положено, но сервер работает. Настройки не менялись."),
  refused: tr("Перезапуск не выполнен. Настройки не менялись."),
  not_picked_up: tr("Помощник на сервере не ответил. Перезапуск не выполнен."),
});
const ADMIN_RESTART_CODE = (): Record<string, string> => ({ interrupted: tr("Перезапуск прервался."), stop_failed: tr("Служба не остановилась.") });
const adminResultText = (r: AdminLastResult) => { const s = r.status ?? ""; return (r.action === "restart" ? ADMIN_RESTART_RESULT()[s] : ADMIN_RESULT()[s]) ?? s; };
const adminCodeText = (r: AdminLastResult) => { const c = r.code ?? ""; return (r.action === "restart" ? ADMIN_RESTART_CODE()[c] : undefined) ?? ADMIN_CODE()[c]; };
const adminPlayers = (n: number) => `${n} ${pr.select(n) === "one" ? tr("игрок") : pr.select(n) === "few" ? tr("игрока") : tr("игроков")}`;

function adminBlockedText(v: AdminView): { tone: "warn" | "bad" | "info"; text: string } | null {
  switch (adminAvailability(v)) {
    case "in_progress": return { tone: "info", text: v.applyingAction === "restart" ? tr("Сервер перезапускается. Подождите.") : tr("Сервер применяет настройки и перезапускается. Подождите.") };
    case "stale": return { tone: "warn", text: tr("Файлы настроек изменились после сохранения. Эти изменения устарели: сохраните их заново или сбросьте.") };
    case "helper_unavailable": return { tone: "warn", text: tr("На сервере нет доступной службы применения. Сохранённые изменения останутся в очереди.") };
    case "contract_mismatch": return { tone: "warn", text: tr("Версия схемы настроек не совпадает с сервером. Для применения обновите сервер.") };
    case "players_online": return { tone: "warn", text: tr("На сервере {0}. Изменения ждут: применить можно, когда все выйдут.", adminPlayers(v.onlinePlayers)) };
    default: return null;
  }
}

/** Why the restart button is grey; null = it is not. */
function adminRestartBlockedText(v: AdminView): string | null {
  switch (v.restartBlocked) {
    case "in_progress": return tr("Сервер уже применяет настройки или перезапускается.");
    case "helper_unavailable": return tr("Перезапуск недоступен: на сервере не установлен помощник.");
    case "players_online": return tr("Перезапуск недоступен: на сервере {0}. Можно, когда все выйдут.", adminPlayers(v.onlinePlayers));
    default: return v.canRestart ? null : tr("Этот сервер не умеет перезапускаться из лаунчера. Нужно обновить сервер.");
  }
}

function AdminRow({ s, draft, onDraft, disabled, help, warning }: {
  s: AdminSetting; draft: string | null | undefined; onDraft: (value: string | null | undefined) => void;
  disabled: boolean; help: ReactNode; warning: string | null;
}) {
  const base = baseValue(s);
  const effective = draft !== undefined ? draft : base;
  const change = (next: string | null) => onDraft(next === base ? undefined : next);
  const label = s.title;
  let control: ReactNode;
  if (!s.editable) {
    control = <span className="mono admin-path" title={s.value ?? ""}>{displayValue(s, s.value, tr)}</span>;
  } else if (s.kind === "bool") {
    control = <Toggle checked={boolValue(s, effective)} onChange={v => onDraft(writeBool(s, v))} label={label} disabled={disabled} />;
  } else if (s.kind === "enum" || s.kind === "path") {
    const options = s.values ?? [];
    const canonical = (v: string | null) => v === null ? "" : options.find(x => x.toLowerCase() === v.toLowerCase()) ?? v;
    // Preserve a custom path in the menu until Save so it can be restored without submitting a filesystem path.
    const custom = base !== null && !options.includes(canonical(base));
    control = (
      <Dropdown className="input" label={label} disabled={disabled} value={canonical(effective)}
        onChange={next => change(next === canonical(base) ? base : next || null)}
        options={[
          ...(custom ? [{ value: base, label: s.kind === "path" ? tr("Текущий путь") : base }] : []),
          ...(!s.required ? [{ value: "", label: s.default !== null ? tr("По умолчанию ({0})", optionLabel(s, s.default, tr)) : tr("Не задано") }] : []),
          ...options.map(value => ({ value, label: optionLabel(s, value, tr) })),
        ]} />
    );
  } else {
    control = (
      <div className="input"><input aria-label={label} aria-invalid={!!warning} className="mono" disabled={disabled} value={effective ?? ""} placeholder={s.default !== null ? tr("По умолчанию: {0}", s.default) : tr("Не задано")}
        inputMode={s.kind === "number" ? "numeric" : undefined} spellCheck={false}
        onChange={e => change(e.target.value === "" ? null : e.target.value)} /></div>
    );
  }
  const changed = draft !== undefined;
  const allowed = s.kind === "number" && s.min !== undefined && s.max !== undefined ? tr("от {0} до {1}", s.min, s.max) : s.kind === "list" && s.values ? s.values.join(", ") : null;
  return (
    <div className={"admin-row" + (changed ? " changed" : "")} data-setting={s.name}>
      <div className="admin-main">
        <div className="k">{s.title}{help}{s.pending && <span className="badge warn">{tr("ждёт применения")}</span>}{changed && <span className="badge acc">{tr("изменено")}</span>}</div>
        <div className="hint">{settingSummary(s, tr)}{allowed && tr(" Допустимо: {0}.", allowed)}{s.default !== null && s.kind !== "bool" && tr(" По умолчанию: {0}.", optionLabel(s, s.default, tr))}</div>
        {(s.pending || changed) && <div className="hint">{tr("Сейчас на сервере:")} <span>{displayValue(s, s.value, tr)}</span></div>}
        {s.kind === "path" && s.editable && <div className="hint">{tr("Если выбрать значение вместо пути, путь останется только в резервной копии на сервере.")}</div>}
        {!s.editable && <div className="hint">{readOnlyHint(s, tr)}</div>}
        {warning && <div className="hint admin-validation" role="alert">{warning}</div>}
      </div>
      <div className="admin-control">{control}</div>
    </div>
  );
}

//#region Server mod sets (docs/mods/SERVER-MODS-S1.md)

const MOD_SET_LIMIT = 256 * 1024 * 1024;
const modSize = (bytes: number) => bytes >= 1024 * 1024 ? tr("{0} МБ", (bytes / 1048576).toFixed(1)) : tr("{0} КБ", Math.max(1, Math.ceil(bytes / 1024)));
const modPackages = (n: number) => `${n} ${pr.select(n) === "one" ? tr("пакет") : pr.select(n) === "few" ? tr("пакета") : tr("пакетов")}`;
const sameSet = (a: string[], b: string[]) => { const x = [...a].sort(), y = [...b].sort(); return x.length === y.length && x.every((v, i) => v === y[i]); };
const setBytes = (m: ServerModManifest) => m.packages.reduce((sum, p) => sum + p.bytes, 0);

function ModSetRows({ manifest }: { manifest: ServerModManifest }) {
  if (manifest.packages.length === 0) return <div className="admin-row"><div className="hint">{tr("Без модов (сток).")}</div></div>;
  return <>{manifest.packages.map(p => (
    <div className="admin-row" key={p.sha256}>
      <div className="admin-main"><div className="k">{p.title}</div><div className="hint mono">{p.id} · {p.version} · {modSize(p.bytes)}</div></div>
    </div>))}</>;
}

/** «Моды сервера»: the server's active and pending set, this PC's package library, the local dry run («Проверить»), upload + stage, apply.
 *  Applying needs zero players (owner decision Q3: the admin presses again later). onGone: the server has no mod sets (404). */
function ServerModsPanel({ sel, password, onGone, onRefused }: { sel: ProfileView; password: string; onGone: () => void; onRefused: () => void }) {
  const [view, setView] = useState<ServerModsView | null>(null);
  const [library, setLibrary] = useState<ServerModLibrary | null>(null);
  const [chosen, setChosen] = useState<string[] | null>(null);
  const [checked, setChecked] = useState<{ packages: string[]; result: ServerModCompose } | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [askApply, setAskApply] = useState(false);
  const picker = useRef<HTMLInputElement>(null);
  const typed = useRef(password);
  typed.current = password;

  const call = useCallback(async (operation: AdminOperation, args?: Record<string, unknown>): Promise<AdminReply> => {
    const send = () => backend.admin({ name: sel.name, serverKey: sel.serverKey, password: typed.current || null, operation, arguments: args });
    const first = await send();
    if (first.status !== 429 || (first.retryAfter ?? 9) > 2) return first;
    await sleep(1100);   // the admission gate frees a moment after the previous reply
    return send();
  }, [sel.name, sel.serverKey]);

  const handle = useCallback((r: AdminReply): boolean => {
    if (r.ok) { const data = r.data as unknown as ServerModsView | null; if (data?.format === "edo-server-mods/1") setView(data); setError(null); return true; }
    if (r.status === 404) { onGone(); return false; }
    if (r.status === 403) { toast.error(r.error || tr("Моды сервера недоступны")); onRefused(); return false; }
    setError(r.code === "no_password" ? tr("Введите пароль на вкладке «Запуск».")
      : r.code === "password_rejected" ? tr("Сервер не принял сохранённый пароль. Введите новый на вкладке «Запуск».")
      : r.error || tr("Сервер не ответил"));
    return false;
  }, [onGone, onRefused]);

  const load = useCallback(async () => {
    try {
      const [r, lib] = await Promise.all([call("mods.read"), backend.serverModsLibrary!().catch(e => { setError(errText(e)); return null; })]);
      if (lib) setLibrary(lib);
      handle(r);
    } catch (e) { setError(errText(e)); }
  }, [call, handle]);
  useEffect(() => { void load(); }, [load]);

  // The selection starts as the active set (the packages this PC has).
  const active = view?.active?.manifest ?? null;
  const pending = view?.pending ?? null;
  const shown = chosen ?? (active && library ? active.packages.map(p => p.sha256).filter(s => library.packages.some(l => l.sha256 === s)) : []);
  const known = new Map<string, ServerModPackage>();
  for (const p of [...(library?.packages ?? []), ...(active?.packages ?? []), ...(pending?.manifest.packages ?? [])]) known.set(p.sha256, p);
  const total = shown.reduce((sum, s) => sum + (known.get(s)?.bytes ?? 0), 0);
  const isChecked = checked !== null && sameSet(checked.packages, shown);

  const work = async (label: string, task: () => Promise<void>) => {
    setBusy(label); setError(null);
    try { await task(); } catch (e) { setError(errText(e)); } finally { setBusy(null); }
  };
  const onAdd = (files: File[]) => work(tr("Проверяем пакеты…"), async () => {
    let next = [...shown];
    for (const file of files) {
      const added = await backend.importServerMod!(file);
      toast.success(tr("Пакет {0} {1} добавлен", added.id, added.version));
      next = [...next.filter(s => s !== added.sha256), added.sha256];
    }
    setChosen(next);
    setLibrary(await backend.serverModsLibrary!());
  });
  const onCheck = () => work(tr("Собираем моды на этом ПК…"), async () => {
    const packages = [...shown];
    setChecked({ packages, result: await backend.composeServerMods!(sel.name, packages) });
  });
  const onStage = () => work(tr("Отправляем на сервер…"), async () => {
    const packages = [...shown];
    for (const [i, sha] of packages.entries()) {
      setBusy(tr("Отправляем пакет {0} из {1}…", i + 1, packages.length));
      if (!handle(await call("mods.upload", { sha256: sha }))) return;
    }
    setBusy(tr("Сохраняем набор в ожидание…"));
    if (handle(await call("mods.stage", { packages, baseRevision: view?.active?.revision ?? 0 }))) toast.success(tr("Набор модов ждёт применения"));
  });
  const onDiscard = () => work(tr("Отменяем…"), async () => {
    if (pending && handle(await call("mods.discard", { revision: pending.revision }))) toast.info(tr("Ожидающий набор отменён"));
  });
  const onApply = async () => {
    setAskApply(false);
    await work(tr("Применяем…"), async () => {
      if (!pending) return;
      const r = await call("mods.apply", { revision: pending.revision });
      if (r.code === "players_online") { toast.info(r.error || tr("На сервере есть игроки: применить можно, когда все выйдут")); await load(); return; }
      if (handle(r)) toast.success(tr("Применено, ревизия {0}", pending.revision));
    });
  };

  if (!view) {
    return <section><div className="sec-title"><h2>{tr("Моды сервера")}</h2></div>
      <div className="card admin-empty">{error ? <><div className="hint" role="alert" style={{ color: "var(--danger)" }}>{error}</div>
        <button className="btn secondary" onClick={() => void load()}>{tr("Повторить")}</button></> : <><span className="spin" /> <span className="hint">{tr("Читаем моды сервера…")}</span></>}</div></section>;
  }
  const locked = busy !== null;
  const over = total > (view.limits?.setBytes ?? MOD_SET_LIMIT);
  return (
    <section className="server-mods">
      <div className="sec-title"><h2>{tr("Моды сервера")}</h2></div>
      <div className="card admin-list">
        <div className="admin-row"><div className="admin-main">
          <div className="k">{tr("Активный набор: ревизия {0}", view.active?.revision ?? 0)}{active?.lab && <span className="badge warn">{tr("экспериментальные")}</span>}</div>
          <div className="hint">{active ? tr("{0}, {1}. Игроки получают его сами при «Играть».", modPackages(active.packages.length), modSize(setBytes(active))) : ""}</div>
        </div></div>
        {active && <ModSetRows manifest={active} />}
      </div>
      {pending && (
        <section className="admin-bar card">
          <div className="admin-status">
            <div className="k">{tr("Ждёт применения: ревизия {0}", pending.revision)}{pending.manifest.lab && <span className="badge warn">{tr("экспериментальные")}</span>}</div>
            <div className="hint">{tr("{0}, {1}.", modPackages(pending.manifest.packages.length), modSize(setBytes(pending.manifest)))}{" "}
              {view.onlinePlayers > 0 ? tr("На сервере {0}: применить можно, когда все выйдут.", adminPlayers(view.onlinePlayers)) : tr("Сервер не перезапускается: моды только визуальные.")}</div>
          </div>
          <div className="admin-acts">
            <button className="btn secondary" disabled={locked} onClick={() => void onDiscard()}>{tr("Отменить")}</button>
            <button className="btn primary" disabled={locked || view.onlinePlayers > 0} onClick={() => setAskApply(true)}>{tr("Применить")}</button>
          </div>
        </section>
      )}
      {pending && <div className="card admin-list"><ModSetRows manifest={pending.manifest} /></div>}
      <div className="card admin-list">
        <div className="admin-row">
          <div className="admin-main"><div className="k">{tr("Пакеты на этом ПК")}</div>
            <div className="hint">{tr("Только визуальные моды (.edomod с texture.replace). Отметьте пакеты нового набора; пустой набор вернёт сервер к стоку.")}</div></div>
          <div className="admin-control">
            <input hidden ref={picker} type="file" accept=".edomod" multiple onChange={e => { const files = Array.from(e.target.files ?? []); e.target.value = ""; if (files.length) void onAdd(files); }} />
            <button className="btn secondary" disabled={locked} onClick={() => picker.current?.click()}>{tr("Добавить .edomod…")}</button>
          </div>
        </div>
        {library?.packages.map(p => (
          <label className="admin-row mod-entry" key={p.sha256}>
            <span className="admin-main"><span className="k">{p.title}</span><small className="mono">{p.id} · {p.version} · {modSize(p.bytes)}</small></span>
            <input type="checkbox" checked={shown.includes(p.sha256)} disabled={locked}
              onChange={e => setChosen(e.target.checked ? [...shown, p.sha256] : shown.filter(s => s !== p.sha256))} />
          </label>
        ))}
        {library?.rejected.map(r => <div className="admin-row" key={r.file}><div className="hint">{tr("Пропущен {0}: {1}", r.file, r.reason)}</div></div>)}
        {library && library.packages.length === 0 && <div className="admin-row"><div className="hint">{tr("Библиотека модов пуста")}</div></div>}
      </div>
      <section className="admin-bar card">
        <div className="admin-status">
          <div className="k">{tr("Новый набор: {0}, {1}", modPackages(shown.length), modSize(total))}</div>
          <div className="hint">{over ? tr("Больше 256 МБ: уменьшите набор.") : isChecked
            ? tr("Проверено на этом ПК: файлов игры {0}{1}.", checked!.result.outputs, checked!.result.lab ? tr(", есть экспериментальные (игроки один раз подтвердят)") : "")
            : tr("Сначала «Проверить»: моды соберутся на этом ПК, на сервер ничего не уходит.")}</div>
          {busy && <div className="hint"><span className="spin" /> {busy}</div>}
        </div>
        <div className="admin-acts">
          <button className="btn secondary" disabled={locked || over} onClick={() => void onCheck()}>{tr("Проверить")}</button>
          <button className="btn primary" disabled={locked || over || !isChecked} onClick={() => void onStage()}>{tr("Сохранить в ожидание")}</button>
        </div>
      </section>
      {error && <div className="errbox" role="alert"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div><div className="bt">{error}</div>
        <button className="btn link" onClick={() => void load()}>{tr("Повторить")}</button></div></div>}
      {askApply && pending && (
        <ConfirmDialog title={tr("Применить набор модов?")} icon="refresh" confirmLabel={tr("Применить")}
          body={<>{tr("Ревизия {0}: {1}.", pending.revision, modPackages(pending.manifest.packages.length))}</>}
          hint={tr("Сервер не перезапускается. Игроки получат новый набор при следующем «Играть».")}
          onConfirm={onApply} onCancel={() => setAskApply(false)} />
      )}
    </section>
  );
}

/** The «Сервер» tab: mod sets and settings. Each part hides itself when the server lacks it (404); the tab goes away when both are gone
 *  or the account is not an administrator (403). */
function ServerTab({ sel, password, frozen, onRefused }: { sel: ProfileView; password: string; frozen: boolean; onRefused: () => void }) {
  const [settingsGone, setSettingsGone] = useState(false);
  const [modsGone, setModsGone] = useState(!backend.serverModsLibrary);
  useEffect(() => { if (settingsGone && modsGone) onRefused(); }, [settingsGone, modsGone, onRefused]);
  return <>
    {!modsGone && <ServerModsPanel sel={sel} password={password} onGone={() => setModsGone(true)} onRefused={onRefused} />}
    {!settingsGone && <AdminPanel sel={sel} password={password} frozen={frozen} onRefused={onRefused} onUnavailable={() => setSettingsGone(true)} />}
  </>;
}

//#endregion

function registrationState(reply: AdminReply) {
  const status = reply.data as unknown as { accepting?: boolean } | null;
  if (!reply.ok || typeof status?.accepting !== "boolean")
    throw new Error(reply.status === 401 ? tr("Введите пароль на вкладке «Запуск».") : reply.error || tr("Сервер не ответил"));
  return status.accepting;
}

/** The registration switch is live and shares the admin panel's serialized request queue. */
function RegistrationSwitch({ call, locked }: {
  call: (operation: AdminOperation, args?: Record<string, unknown>) => Promise<AdminReply>; locked: boolean;
}) {
  const [accepting, setAccepting] = useState<boolean | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    let current = true;
    void call("registration").then(reply => {
      if (current && reply.status !== 404) setAccepting(registrationState(reply));
    }).catch(e => { if (current) setError(errText(e)); });
    return () => { current = false; };
  }, [call, retry]);
  const change = async (accepting: boolean) => {
    setSaving(true); setError("");
    try {
      setAccepting(registrationState(await call("registration", { accepting })));
    } catch (e) { setAccepting(null); setError(errText(e)); }
    finally { setSaving(false); }
  };
  if (accepting === null && !error) return null;
  return <section className="admin-bar card">
    <div className="admin-status">
      <div className="k">{tr("Принимать новых пилотов")}</div>
      <div className="hint">{tr("Действует сразу для всего сервера. Существующие пилоты сохраняют доступ.")}</div>
      {error && <div role="alert" className="hint bad">{error}</div>}
    </div>
    {error ? <button className="btn secondary" disabled={locked} onClick={() => { setError(""); setRetry(n => n + 1); }}>{tr("Повторить")}</button>
      : <Toggle checked={!!accepting} disabled={locked || saving} label={tr("Принимать новых пилотов")} onChange={on => void change(on)} />}
  </section>;
}

function AdminPanel({ sel, password, frozen, onRefused, onUnavailable }: { sel: ProfileView; password: string; frozen: boolean; onRefused: () => void; onUnavailable?: () => void }) {
  const [view, setView] = useState<AdminView | null>(null);
  const help = useAdminHelp();
  const [error, setError] = useState<string | null>(null);
  const [drafts, setDrafts] = useState<Record<string, string | null>>({});
  const [busy, setBusy] = useState(false);
  const [askApply, setAskApply] = useState(false);
  const [askRestart, setAskRestart] = useState(false);
  const [restarting, setRestarting] = useState(false);
  const [restartKind, setRestartKind] = useState<"apply" | "restart">("apply");
  const [pollStopped, setPollStopped] = useState(false);
  const restartAt = useRef(0);
  const typed = useRef(password);
  typed.current = password;
  const inFlight = useRef(false);

  // One call at a time: the server's admission gate answers 429 to a second call from the same address while one is in flight.
  const queue = useRef<Promise<unknown>>(Promise.resolve());
  const call = useCallback((operation: AdminOperation, args?: Record<string, unknown>): Promise<AdminReply> => {
    const send = () => backend.admin({ name: sel.name, serverKey: sel.serverKey, password: typed.current || null, operation, arguments: args });
    const next = queue.current.then(async () => {
      const first = await send();
      if (first.status !== 429 || (first.retryAfter ?? 9) > 2) return first;
      await sleep(1100);   // the gate frees a moment after the previous reply
      return send();
    });
    queue.current = next.catch(() => { /* the caller reports it */ });
    return next;
  }, [sel.name, sel.serverKey]);

  /** 403/404: not an administrator (any more), or a server without the route: the tab goes away. */
  const handle = useCallback((r: AdminReply, showError: boolean): boolean => {
    if (r.ok && r.data) { setView(r.data); setError(null); setPollStopped(false); return true; }
    // A server with mod sets but without staged settings (docs/mods/SERVER-MODS-S1.md 1): only this part goes away.
    if (r.status === 404 && onUnavailable) { onUnavailable(); return false; }
    if (r.status === 403 || r.status === 404) { toast.error(r.error || tr("Настройки сервера недоступны")); onRefused(); return false; }
    // A refused password stops the background refresh: repeating it would feed the sign-in throttle and could lock the owner out of the game.
    // The shell's own refusals (Rust, English-only) carry a code: show them in the interface language.
    if (r.status === 401) {
      setPollStopped(true);
      setError(r.code === "no_password" ? tr("Введите пароль на вкладке «Запуск».")
        : r.code === "password_rejected" ? tr("Сервер не принял сохранённый пароль. Введите новый на вкладке «Запуск».")
        : r.error || tr("Сервер не принял пароль"));
      return false;
    }
    if (showError) setError(r.error || tr("Сервер не ответил"));
    return false;
  }, [onRefused, onUnavailable]);

  const load = useCallback(async (quiet: boolean) => {
    if (inFlight.current) return;
    inFlight.current = true;
    try { const r = await call("read"); if (!handle(r, !quiet) && !quiet && r.status === 429) setError(tr("Слишком много запросов. Повторите через {0} с", r.retryAfter ?? 30)); }
    catch (e) { if (!quiet) setError(errText(e)); }
    finally { inFlight.current = false; }
  }, [call, handle]);

  useEffect(() => { void load(false); }, [load]);

  // A slow refresh for the player count; a fast one only while the server restarts.
  const applying = restarting || view?.applying != null;
  useEffect(() => {
    if (frozen || pollStopped) return;
    const t = window.setInterval(() => { void load(true); }, applying ? 5_000 : 30_000);
    return () => clearInterval(t);
  }, [load, applying, frozen, pollStopped]);

  // The restart is over when the server answers and no apply is in flight.
  const resultId = view?.lastResult?.id ?? null;
  const startId = useRef<string | null>(null);
  useEffect(() => {
    if (!restarting || !view || view.applying !== null) return;
    if (resultId === startId.current) {
      // The server answers, nothing is in flight and there is no new outcome: the request never reached it.
      if (Date.now() - restartAt.current < 30_000) return;
      setRestarting(false);
      setError(restartKind === "restart" ? tr("Запрос на перезапуск не дошёл до сервера. Попробуйте ещё раз.") : tr("Запрос на применение не дошёл до сервера. Изменения ждут, попробуйте ещё раз."));
      return;
    }
    setRestarting(false);
    const last = view.lastResult;
    if (last?.status === "applied" || last?.status === "restarted") toast.success(adminResultText(last));
    else if (last?.status) toast.error(adminResultText(last));
  }, [restarting, view, resultId, restartKind]);

  // A restart that never reports back must not leave the tab locked.
  useEffect(() => {
    if (!restarting) return;
    const lost = restartKind === "restart"
      ? tr("Сервер не вернулся после перезапуска и не сообщил результат. Настройки не менялись. Нужна проверка на сервере.")
      : tr("Сервер не сообщил результат. Обновите вкладку позже и проверьте, применились ли настройки.");
    const t = window.setTimeout(() => { setRestarting(false); setError(lost); }, 6 * 60_000);
    return () => clearTimeout(t);
  }, [restarting, restartKind]);

  if (!view) {
    return (
      <div className="card admin-empty">
        {error ? <div className="hint" role="alert" style={{ color: "var(--danger)" }}>{error}</div> : <><span className="spin" /> <span className="hint">{tr("Читаем настройки сервера…")}</span></>}
        {error && <button className="btn secondary" onClick={() => void load(false)}>{tr("Повторить")}</button>}
      </div>
    );
  }

  const dirty = Object.keys(drafts).length;
  const byName = new Map(view.settings.map(s => [s.name, s]));
  const issues = new Map(view.settings.map(s => [s.name, invalidDraft(s, drafts, byName, tr)]));
  const invalid = Array.from(issues.values()).find(Boolean);
  const locked = busy || applying;
  const onDraft = (name: string, value: string | null | undefined) => setDrafts(d => {
    const next = { ...d };
    if (value === undefined) delete next[name]; else next[name] = value;
    return next;
  });
  const groups = Object.keys(ADMIN_GROUPS()).filter(g => view.settings.some(s => s.group === g))
    .concat([...new Set(view.settings.map(s => s.group))].filter(g => !(g in ADMIN_GROUPS())));

  const act = async (work: () => Promise<boolean>) => {
    setBusy(true);
    try { await work(); }
    catch (e) { setError(errText(e)); }
    finally { setBusy(false); }
  };
  const onSave = () => act(async () => {
    const changes = Object.entries(drafts).map(([name, value]) => ({ name, value }));
    const r = await call("stage", { revision: view.revision, changes });
    if (!handle(r, true)) return false;
    setDrafts({});
    toast.success(tr("Изменения сохранены и ждут применения"));
    return true;
  });
  const onDiscard = () => act(async () => {
    const r = await call("discard", { revision: view.revision });
    if (handle(r, true)) toast.info(tr("Ожидающие изменения сброшены"));
    return true;
  });
  const requestRestart = (kind: "apply" | "restart", send: () => Promise<AdminReply>) => act(async () => {
    startId.current = view.lastResult?.id ?? null;
    const begin = () => { restartAt.current = Date.now(); setRestartKind(kind); setRestarting(true); };
    let r: AdminReply;
    try { r = await send(); }
    catch { begin(); return true; }   // the reply can be lost: the helper may already be stopping the server
    if (r.status === 0) { begin(); return true; }
    if (!handle(r, true)) return false;
    if (r.data?.result === "requested") begin();
    else toast.info(tr("На сервере есть игроки: изменения ждут"));
    return true;
  });
  const onApply = async () => { setAskApply(false); await requestRestart("apply", () => call("apply", { revision: view.revision })); };
  const onRestart = async () => { setAskRestart(false); await requestRestart("restart", () => call("restart")); };

  const notice = adminBlockedText(view);
  const last = view.lastResult;
  const restartReason = adminRestartBlockedText(view);
  const restartBusy = applying && (restarting ? restartKind === "restart" : view.applyingAction === "restart");
  return (
    <div className="admin">
      <section className="admin-bar card">
        <div className="admin-status">
          <div className="k">{view.pendingCount > 0 ? tr("Ждут применения: {0}", view.pendingCount) : tr("Ожидающих изменений нет")}</div>
          <div className="hint">{tr("Сохранение добавляет изменение в очередь. «Применить» перезапустит сервер, когда в игре никого нет.")}</div>
        </div>
        <div className="admin-acts">
          <button className="btn secondary" disabled={locked || view.pendingCount === 0} onClick={() => void onDiscard()}>{tr("Сбросить")}</button>
          <button className="btn primary" disabled={locked || !view.canApply || !!adminAvailability(view) || dirty > 0} title={dirty > 0 ? tr("Сначала сохраните изменения") : undefined} onClick={() => setAskApply(true)}>{applying && !restartBusy && <span className="spin" />}{tr("Применить")}</button>
        </div>
      </section>
      <section className="admin-bar card">
        <div className="admin-status">
          <div className="k">{tr("Перезапуск сервера")}</div>
          <div className="hint">{restartReason ?? tr("Перезапуск без изменения настроек. Доступен, только когда никто не играет.")}</div>
        </div>
        <div className="admin-acts">
          <button className="btn secondary" disabled={locked || !view.canRestart || !view.helperAvailable} title={restartReason ?? undefined} onClick={() => setAskRestart(true)}>{restartBusy && <span className="spin" />}{tr("Перезапустить сервер")}</button>
        </div>
      </section>
      {restarting && <div className="warnrow" role="status"><span className="bi"><Icon name="refresh" size={13} stroke={3} /></span><div>{restartKind === "restart" ? tr("Сервер перезапускается. Подождите.") : tr("Сервер применяет настройки и перезапускается. Подождите.")}</div></div>}
      {!restarting && notice && <div className="warnrow" role="status"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div>{notice.text}</div></div>}
      {last?.status && last.status !== "applied" && last.status !== "restarted" && !restarting && (
        <div className="errbox" role="status"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span>
          <div><div className="bt">{adminResultText(last)}</div>{adminCodeText(last) && <div className="hint">{adminCodeText(last)}</div>}</div></div>
      )}
      {last?.status === "restarted" && !restarting && <div className="hint">{tr("Последний перезапуск: сервер поднялся,")} {last.at ? fmtStamp(last.at) : ""}</div>}
      {last?.status === "applied" && !restarting && view.pendingCount === 0 && <div className="hint">{tr("Последнее применение: настройки применены,")} {last.at ? fmtStamp(last.at) : ""}.</div>}
      {error && <div className="errbox" role="alert"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div><div className="bt">{error}</div>{pollStopped && <button className="btn link" onClick={() => void load(false)}>{tr("Повторить")}</button>}</div></div>}
      <RegistrationSwitch call={call} locked={locked || pollStopped} />
      {groups.map(g => (
        <section key={g}>
          <div className="sec-title"><h2>{ADMIN_GROUPS()[g] ?? g}</h2></div>
          <div className="card admin-list">
            {view.settings.filter(s => s.group === g).map(s => <AdminRow key={s.name} s={s} draft={drafts[s.name]} onDraft={v => onDraft(s.name, v)} disabled={locked} warning={issues.get(s.name) ?? null} help={help.button(s)} />)}
          </div>
        </section>
      ))}
      {help.render(byName, drafts)}
      {dirty > 0 && (
        <div className="admin-save">
          <span className="hint">{tr("Несохранённых изменений:")} {dirty}</span>
          <button className="btn ghost" disabled={busy} onClick={() => setDrafts({})}>{tr("Отменить")}</button>
          <button className="btn primary" disabled={locked || !!invalid} title={invalid ?? undefined} onClick={() => void onSave()}>{busy && <span className="spin" />}{tr("Сохранить в ожидание")}</button>
        </div>
      )}
      {askApply && (
        <ConfirmDialog title={tr("Применить и перезапустить?")} icon="refresh" confirmLabel={tr("Применить")}
          body={<>{tr("Изменений:")} <span className="hl">{view.pendingCount}</span>{tr(". Сервер перезапустится.")}</>}
          hint={tr("Если сервер не поднимется с новыми настройками, прежние настройки вернутся сами.")}
          onConfirm={onApply} onCancel={() => setAskApply(false)} />
      )}
      {askRestart && (
        <ConfirmDialog title={tr("Перезапустить сервер?")} icon="refresh" confirmLabel={tr("Перезапустить")}
          body={<>{tr("Сервер перезапустится. Настройки не изменятся.")}</>}
          hint={tr("{0}Если сервер не поднимется, откатывать будет нечего: вкладка об этом скажет, и понадобится проверка на сервере.", view.pendingCount > 0 ? tr("Ожидающие изменения ({0}) не применятся и останутся в ожидании. ", view.pendingCount) : "")}
          onConfirm={onRestart} onCancel={() => setAskRestart(false)} />
      )}
    </div>
  );
}

//#endregion

/** The save gate S1 (RELEASE-ONBOARDING-SPEC.md 2.4): the official journals folder, what was found there, and a folder of the player's
 *  choice (remembered per profile). Read-only towards the folder. */
function PilotSaveCard({ sel, save, error, locked, onSetFolder, onRecheck }: {
  sel: ProfileView; save: PilotSave | null | undefined; error: string | null; locked: boolean;
  onSetFolder: (folder: string | null) => Promise<void>; onRecheck: () => void;
}) {
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState("");
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  useEffect(() => { setEditing(false); setSaveError(null); }, [sel.name]);
  const submit = (folder: string | null) => {
    setSaving(true);
    onSetFolder(folder).then(() => { setEditing(false); setSaveError(null); })
      .catch(e => setSaveError(errText(e))).finally(() => setSaving(false));
  };
  const newest = save?.newest ? parseDate(save.newest) : null;
  const [details, setDetails] = useState(false);
  useEffect(() => setDetails(false), [sel.name]);
  const compact = !!save?.found && !save.developerOverride && !error && !editing;
  return (
    <section className="gcard c-pilotsave" aria-labelledby="h-pilotsave">
      <div className="sec-title">
        <h2 id="h-pilotsave">{tr("Сохранение пилота")}</h2>
        {compact && <button type="button" className="save-details badge ok" aria-expanded={details} aria-controls="save-info" onClick={() => setDetails(v => !v)}>
          <Icon name="check" size={13} />{tr("Найдено")}<Icon name="chevronDown" size={12} />
        </button>}
      </div>
      <div className="card" id="save-info" hidden={compact && !details}>
        {save === undefined && !error && <div className="hint">{tr("Ищем журналы игры…")}</div>}
        {error && <div className="hint bad" role="alert">{error}</div>}
        {save && save.developerOverride && (
          <div className="hint bad" role="status">{tr("Режим разработчика: проверка сохранения выключена (сборка разработчика).")}</div>
        )}
        {save && (
          <dl className="kv" style={{ margin: 0 }}>
            {!compact && <><dt>{tr("Статус")}</dt>
              <dd>{save.found ? <span className="badge ok">{tr("Найдено")}</span> : <span className="badge bad">{tr("Не найдено")}</span>}</dd></>}
            {save.found && save.commander && <><dt>{tr("Командир")}</dt><dd>{save.commander}</dd></>}
            <dt>{tr("Журналов")}</dt><dd>{save.journalCount}{newest ? <span className="dim"> · {tr("последний {0}", newest.toLocaleDateString(uiLanguage()))}</span> : null}</dd>
            <dt>{tr("Папка")}</dt>
            <dd className="mono" title={save.folder}>{shortPath(save.folder, 3)}{save.defaultFolder ? <span className="dim"> {tr("· по умолчанию")}</span> : null}</dd>
          </dl>
        )}
        {save && !save.found && <div className="hint bad" role="alert" style={{ marginTop: "var(--s2)" }}>{save.message}</div>}
        {editing ? (
          <form style={{ marginTop: "var(--s3)" }} onSubmit={e => { e.preventDefault(); submit(draft.trim() || null); }}>
            <div className="input">
              <input aria-label={tr("Папка журналов игры")} className="mono" spellCheck={false} autoComplete="off" disabled={locked || saving}
                value={draft} onChange={e => setDraft(e.target.value)} placeholder="C:\Users\…\Saved Games\Game" />
            </div>
            {saveError && <div className="hint bad" role="alert">{saveError}</div>}
            <div style={{ display: "flex", gap: "var(--s2)", marginTop: "var(--s2)" }}>
              <button className="btn sm" type="submit" disabled={locked || saving || !draft.trim()}>{tr("Сохранить папку")}</button>
              <button className="btn ghost sm" type="button" disabled={saving} onClick={() => { setEditing(false); setSaveError(null); }}>{tr("Отмена")}</button>
            </div>
          </form>
        ) : (
          <div className="save-review">
            <button className="btn ghost sm" onClick={onRecheck} disabled={locked || save === undefined}>{tr("Проверить")}</button>
            <button className="btn ghost sm" disabled={locked} onClick={() => { setDraft(save && !save.defaultFolder ? save.folder : ""); setEditing(true); }}>{tr("Указать папку…")}</button>
            {save && !save.defaultFolder && <button className="btn ghost sm" disabled={locked || saving} onClick={() => submit(null)}>{tr("Папка по умолчанию")}</button>}
          </div>
        )}
        <div className="hint" style={{ marginTop: "var(--s2)" }}>{tr("Лаунчер только читает журналы официальной игры и ничего в этой папке не меняет. Имя командира показывается только здесь.")}</div>
      </div>
    </section>
  );
}

/** The original chance of a core asteroid per ring cell (NativeClientValues); a cell never holds more than one, so 1 is the most there is. */
const STOCK_CORE_CHANCE = 0.05;
function coreChanceOptions(chance: number | null): { value: number; label: string }[] {
  const options = [{ value: STOCK_CORE_CHANCE, label: tr("Как в игре") }, { value: 0.1, label: tr("В 2 раза чаще") }, { value: 0.25, label: tr("В 5 раз чаще") }, { value: 0.5, label: tr("В 10 раз чаще") },
    { value: 1, label: tr("Максимум") }];
  if (chance !== null && !options.some(o => o.value === chance)) options.push({ value: chance, label: tr("Своё значение: {0}%", Math.round(chance * 1000) / 10) });
  return options;
}

/** A profile of the old type (no server). With a server on this PC the launcher replaces it by itself (convertOldProfiles); the card is for the
 *  time that takes, for what stopped it, and for players whose server is elsewhere. */
function OldProfileCard({ sel, working, locked, converting, note, onRetry, onOpen, onRegister, onConnect, onDelete }: {
  sel: ProfileView; working: ProfileView | null; locked: boolean; converting: boolean; note: { message: string; retry: boolean } | null; onRetry: () => void;
  onOpen: (name: string) => void; onRegister: () => void; onConnect: () => void; onDelete: () => void;
}) {
  if (converting) return (
    <section className="gcard c-old-profile" aria-labelledby="h-old">
      <div className="sec-title"><h2 id="h-old">{tr("Профиль старого типа")}</h2></div>
      <div className="card" role="status"><p>{tr("Переводим профиль на сервер этого компьютера…")}</p></div>
    </section>
  );
  const main = working ? "open" : note ? (note.retry ? "retry" : "connect") : "register";
  return (
    <section className="gcard c-old-profile" aria-labelledby="h-old">
      <div className="sec-title"><h2 id="h-old">{tr("Профиль старого типа")}</h2></div>
      <div className="card">
        <p>{tr("Профиль «{0}» сделан в старой версии лаунчера, у него нет сервера. Такие профили больше не запускаются.", sel.name)}</p>
        <p>{tr("Если аккаунта на сервере ещё нет, создайте пилота. Если он уже есть, подключите этот профиль к серверу.")}</p>
        {note && <p role="alert">{note.message}</p>}
        <div className="old-acts">
          {working && <button type="button" className="btn primary lg" onClick={() => onOpen(working.name)} disabled={locked}><span className="ell">{tr("Перейти к профилю «{0}»", working.name)}</span></button>}
          {note?.retry && <button type="button" className={`btn ${main === "retry" ? "primary" : "secondary"} lg`} onClick={onRetry} disabled={locked}>{tr("Повторить")}</button>}
          <button type="button" className={`btn ${main === "register" ? "primary" : "secondary"} lg`} onClick={onRegister} disabled={locked} aria-haspopup="dialog">{tr("Создать пилота")}</button>
          <button type="button" className={`btn ${main === "connect" ? "primary" : "secondary"} lg`} onClick={onConnect} disabled={locked} aria-haspopup="dialog">{tr("Подключить к серверу")}</button>
          <button type="button" className="btn secondary lg" onClick={onDelete} disabled={locked} aria-haspopup="dialog"><Icon name="trash" size={16} />{tr("Удалить")}</button>
        </div>
      </div>
    </section>
  );
}

/** Profile facts and the profile tools (edit, duplicate, open folder, delete). The game language switch lives here: one pilot, one
 *  language, shared by all servers of that pilot (it was in the top context bar before concept A). */
function ProfileCard({ sel, locked, onEdit, onDuplicate, onDelete, onOpenFolder, onLanguage, onCoreChance }: {
  sel: ProfileView; locked: boolean; onEdit: () => void; onDuplicate: () => void; onDelete: () => void; onOpenFolder: () => void; onLanguage: (l: Lang) => void;
  onCoreChance: (chance: number | null) => void;
}) {
  const chance = sel.coreChance ?? null;
  const p = sel.profile;
  const r = p.remoteSolo ?? null;
  const lang = p.gameLanguage ?? "";
  // English first, then Russian (owner 2026-12-07); the game itself has only these two of EDO's languages.
  const langOptions: { value: Lang; label: string }[] = [{ value: "en", label: "English" }, { value: "ru", label: tr("Русский") }];
  if (lang !== "ru" && lang !== "en") langOptions.push({ value: lang, label: lang ? langLabel(lang) : tr("Как в игре") });
  return (
    <section className="gcard c-profile" aria-labelledby="h-profile">
      <div className="sec-title">
        <h2 id="h-profile">{tr("Профиль")}</h2>
        <div className="card-tools">
          <Reveal icon="edit" label={tr("Изменить профиль")} onClick={onEdit} disabled={locked} />
          <Reveal icon="copy" label={tr("Дублировать")} onClick={onDuplicate} disabled={locked} />
          <Reveal icon="folder" label={tr("Открыть папку сборки")} onClick={onOpenFolder} />
          <i className="tools-sep" aria-hidden="true" />
          <Reveal icon="trash" label={tr("Удалить")} onClick={onDelete} disabled={locked} danger />
        </div>
      </div>
      <div className="card">
        <dl className="kv stack">
          <div className="kv-pair">
            <div><dt>{tr("Тип")}</dt><dd>{soloLabel(sel)}</dd></div>
            <div>
              <dt>{tr("Язык игры")}</dt>
              <dd title={tr("Один пилот — один язык: он общий для всех серверов этого пилота и применяется при следующем запуске игры.")}>
                <span className={`ctx-switch${locked ? " locked" : ""}`}>
                  <Segmented<Lang> className="sm" label={tr("Язык игры")} value={lang} options={langOptions} onChange={l => { if (!locked && l !== lang) onLanguage(l); }} />
                </span>
              </dd>
            </div>
          </div>
          {r && (
            <>
              <div><dt>{tr("Сервер")}</dt><dd className="mono" title={`${serverOf(sel).label} · ${r.address}`}>{r.address ? hostOf(r.address) : "—"}</dd></div>
              <div><dt>{tr("Отпечаток")}</dt><dd className="mono" title={r.certificateSha256}>{shortPin(r.certificateSha256)}</dd></div>
            </>
          )}
          <div>
            <dt>{tr("Астероиды с ядром")}</dt>
            <dd title={tr("Как часто в кольцах встречаются астероиды с ядром. Действует со следующего запуска игры, файлы игры не меняются.")}>
              <Dropdown className="input" label={tr("Астероиды с ядром")} value={chance ?? STOCK_CORE_CHANCE} options={coreChanceOptions(chance)} disabled={locked}
                onChange={value => onCoreChance(value === STOCK_CORE_CHANCE ? null : value)} />
            </dd>
          </div>
        </dl>
        <details className="client-details" key={sel.name}>
          <summary>{tr("Файлы клиента")}<Icon name="chevronDown" size={14} /></summary>
          <dl className="kv stack">
            <div>
              <dt>{tr("Игра")}</dt>
              <dd className="mono kv-path sel-text" title={sel.client?.gameExecutable || p.gameExecutable}>{pathBreaks(sel.client?.gameRoot || p.gameExecutable || "—")}</dd>
            </div>
            <div>
              <dt>{tr("Клиент EDO")}</dt>
              <dd className="mono kv-path sel-text" title={sel.client?.buildDirectory || p.buildDirectory}>
                {pathBreaks(sel.client?.buildPackage ?? shortPath(p.buildDirectory))}{sel.client?.buildRevision ? ` · ${shortRev(sel.client.buildRevision)}` : ""}
              </dd>
            </div>
          </dl>
        </details>
      </div>
    </section>
  );
}

//#endregion

//#region §15b — Alarm mode (commander rescue, docs/ALARM-MODE.md): offer banner, card, confirmation dialog

/** A refusal in plain words. Keys come from alarm.ts; every text is a tr() literal here so the catalogue extractor sees it. */
function alarmIssueText(issue: AlarmIssue): string {
  switch (issue) {
    case "online": return tr("Сервер видит командира в игре. Закройте игру полностью и попробуйте снова через минуту.");
    case "no_save": return tr("На сервере нет сохранения этого командира — переносить нечего.");
    case "no_destination": return tr("Сервер не нашёл подходящей станции. Ничего не изменено. Напишите владельцу сервера.");
    case "fleet_full": return tr("Во флоте нет места для нового Sidewinder (128 кораблей). Ничего не изменено. Продайте корабль или напишите владельцу сервера.");
    case "request_id_required": return tr("Запрос ушёл без номера. Ничего не изменено. Закройте окно и откройте аварийный режим заново.");
    case "rescue_refused": return tr("Сервер отказался: новое сохранение не прошло проверку. Ничего не изменено. Напишите владельцу сервера.");
    case "unavailable": return tr("На этом сервере аварийного режима нет.");
    case "no_password": return tr("Нужен пароль: введите его в карточке «Вход».");
    case "password_rejected": return tr("Сервер не принял сохранённый пароль. Введите новый в карточке «Вход».");
    case "wrong_password": return tr("Сервер не принял пароль.");
    case "throttled": return tr("Сервер просит подождать. Попробуйте через минуту.");
    case "unreachable": return tr("Сервер не отвечает.");
    case "rejected": return tr("Сервер не понял запрос. Обновите лаунчер.");
    case "server_error": return tr("Ошибка на сервере.");
  }
}

function alarmBlockText(block: AlarmBlock): string | null {
  switch (block) {
    case "game_running": return tr("Сначала закройте игру: аварийный режим работает только при закрытой игре.");
    case "busy": return tr("Дождитесь конца проверки или запуска.");
    case "online": return tr("Сервер видит командира в игре. Закройте игру полностью; если она уже закрыта, подождите минуту.");
    default: return null;
  }
}

function AlarmOffer({ failures, block, onOpen, onDismiss }: { failures: number; block: AlarmBlock; onOpen: () => void; onDismiss: () => void }) {
  const blockText = alarmBlockText(block);
  return (
    <div className="banner warn alarm-offer" role="status">
      <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
      <div className="grow" style={{ minWidth: 0 }}>
        <div className="bt">{tr("Похоже, командир застрял")}</div>
        <div className="bd">{tr("Игра {0} раза подряд не дошла до входа в мир. Аварийный режим перенесёт командира на ближайшую надёжную станцию — только после вашего подтверждения.", Math.max(2, failures))}</div>
        {blockText && <div className="bd alarm-block">{blockText}</div>}
      </div>
      <button type="button" className="btn secondary sm" disabled={block !== null} onClick={onOpen}>{tr("Аварийный режим…")}</button>
      <button type="button" className="btn ghost sm" onClick={onDismiss}>{tr("Не сейчас")}</button>
    </div>
  );
}

function AlarmButton({ status, offer, block, needsPassword, onOpen }: {
  status: AlarmStatus | null; offer: boolean; block: AlarmBlock; needsPassword: boolean; onOpen: () => void;
}) {
  const blockText = alarmBlockText(block);
  const last = status?.lastRescue ?? null;
  const help = [
    blockText, needsPassword && tr("Нужен пароль: введите его в карточке «Вход»."),
    offer && tr("Предлагается"),
    tr("Перенос застрявшего командира на ближайшую надёжную станцию (с подтверждением)"),
    tr("Если игра не загружается или всё время вылетает: все миссии снимаются без штрафа, командир оказывается на ближайшей надёжной станции в бесплатном Sidewinder, ваш корабль ждёт там в хранилище."),
    last && tr("Последний перенос: {0}, {1}", last.stationName ?? "?", last.systemName ?? "?"),
  ].filter(Boolean).join("\n");
  return (
    <button className={`btn secondary lg alarm-action alarm-open${offer ? " offered" : ""}`} disabled={block !== null}
      onClick={onOpen} aria-haspopup="dialog" title={help}>
      <Icon name="shield" size={17} />{tr("Аварийный режим")}
    </button>
  );
}

function AlarmDialogView({ state, block, onConfirm, onClose }: { state: AlarmDialog; block: AlarmBlock; onConfirm: () => void; onClose: () => void }) {
  const boxRef = useRef<HTMLDivElement>(null);
  useEffect(() => { boxRef.current?.focus(); }, []);
  if (state.phase === "closed") return null;
  const executing = state.phase === "executing";
  const blockText = alarmBlockText(block);
  let body: ReactNode;
  let acts: ReactNode;
  if (state.phase === "loading") {
    body = <p className="alarm-wait"><span className="spin" />{tr("Сервер готовит план…")}</p>;
    acts = <button className="btn secondary lg" onClick={onClose}>{tr("Отмена")}</button>;
  } else if (state.phase === "planError") {
    body = <div className="errbox" role="alert"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div className="grow">
      <div className="bt">{tr("План не получен")}</div><div className="bd">{alarmIssueText(state.issue)}</div></div></div>;
    acts = <button className="btn secondary lg" onClick={onClose}>{tr("Закрыть")}</button>;
  } else if (state.phase === "done") {
    const f = alarmPlanFacts(state.result.destination ? state.result : state.plan);
    body = <>
      <p>{tr("Командир на станции")} <span className="hl ok">{f.station}</span> {tr("в системе")} <span className="hl ok">{f.system}</span>{tr(", в Sidewinder. Можно запускать игру.")}</p>
      {state.result.replayed && <p className="muted">{tr("Сервер уже выполнил этот запрос раньше — повтор ничего не изменил.")}</p>}
      {state.result.backup && <p className="muted sel-text">{tr("Резервная копия сохранения на сервере: {0}", state.result.backup)}</p>}
    </>;
    acts = <button className="btn primary lg" onClick={onClose}>{tr("Готово")}</button>;
  } else {
    const f = alarmPlanFacts(state.plan);
    const extras = [
      f.cargo > 0 ? tr("груз миссий {0} т", f.cargo) : null,
      f.passengers > 0 ? tr("пассажиры: {0}", f.passengers) : null,
      f.items > 0 ? tr("предметы миссий: {0}", f.items) : null,
    ].filter(Boolean).join(", ");
    const failed = state.phase === "failed" ? state : null;
    body = <>
      <ul className="alarm-plan">
        <li><Icon name="pin" size={15} /><span>{tr("Куда:")} <b>{f.station}</b>, {f.system}{f.distanceLy !== null ? tr(" · {0} св. лет", f.distanceLy.toFixed(1)) : ""}</span></li>
        <li><Icon name="log" size={15} /><span>{f.missions > 0 ? tr("Снимаются все миссии ({0}) — без штрафа и без потери репутации.", f.missions) : tr("Активных миссий нет.")}
          {extras && <> {tr("Вместе с ними уходят: {0}.", extras)}</>}</span></li>
        {f.keptServer > 0 && <li><Icon name="info" size={15} /><span>{tr("Остаются долг банка и вызовы в суд ({0}): их снять нельзя.", f.keptServer)}</span></li>}
        <li><Icon name="ship" size={15} /><span>{f.storedShip
          ? (f.storedCargo > 0 ? tr("Ваш {0} отправится в хранилище этой станции, его груз ({1} т) сохранится.", f.storedShip, f.storedCargo) : tr("Ваш {0} отправится в хранилище этой станции.", f.storedShip))
          : tr("Ваш корабль останется где был (он уничтожен или арестован).")}</span></li>
        <li><Icon name="check" size={15} /><span>{tr("Вы получите бесплатный Sidewinder, пристыкованный там.")}</span></li>
        <li><Icon name="shield" size={15} /><span>{tr("Перед изменением сервер сделает резервную копию сохранения.")}</span></li>
      </ul>
      {blockText && !failed && <div className="warnrow" role="note"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div className="grow"><div className="bd">{blockText}</div></div></div>}
      {failed && (
        <div className="errbox" role="alert"><span className="bi"><Icon name="alert" size={13} stroke={3} /></span><div className="grow">
          <div className="bt">{alarmOutcomeUnknown(failed.issue) ? tr("Неизвестно, выполнен ли перенос") : tr("Перенос не выполнен")}</div>
          <div className="bd">{alarmIssueText(failed.issue)}{alarmOutcomeUnknown(failed.issue) ? " " + tr("«Повторить» отправит тот же запрос: сервер не выполнит его дважды.") : ""}</div>
        </div></div>
      )}
    </>;
    const canRetry = failed ? alarmRetryable(failed.issue) : true;
    acts = <>
      <button className="btn secondary lg" onClick={onClose} disabled={executing}>{failed && !canRetry ? tr("Закрыть") : tr("Отмена")}</button>
      {canRetry && (
        <button className="btn danger lg" onClick={onConfirm} disabled={executing || block !== null}>
          {executing && <span className="spin" />}{executing ? tr("Переносим…") : failed ? tr("Повторить") : tr("Перенести командира")}
        </button>
      )}
    </>;
  }
  return (
    <Modal onClose={onClose} labelledBy="al-title">
      <div className="sheet confirm wide alarm-dialog" data-semantic="danger" ref={boxRef} tabIndex={-1} style={{ outline: "none" }} aria-busy={executing || undefined}>
        <div className="ci"><Icon name={state.phase === "done" ? "check" : "shield"} size={20} /></div>
        <h3 id="al-title">{state.phase === "done" ? tr("Командир перенесён") : tr("Аварийный режим")}</h3>
        {state.phase !== "done" && <p className="muted alarm-lead">{tr("Ничего не изменится, пока вы не нажмёте «Перенести командира».")}</p>}
        {body}
        <div className="acts">{acts}</div>
      </div>
    </Modal>
  );
}

//#endregion

//#region §16 — Right column: start steps (+ detailed checks under step 1)

function pendingSteps(): Step[] {
  return STEP_DEFS().map(d => ({ id: d.id, title: d.title, status: "pending", detail: d.hint }));
}

function StepIcon({ status, index }: { status: StepStatus; index: number }) {
  if (status === "done") return <span className="st"><Icon name="check" size={14} stroke={3} /></span>;
  if (status === "failed") return <span className="st"><Icon name="x" size={13} stroke={3} /></span>;
  if (status === "active") return <span className="st"><span className="spin" /></span>;
  if (status === "skipped") return <span className="st"><Icon name="chevron" size={12} stroke={2.4} /></span>;
  return <span className="st">{index + 1}</span>;
}

function CheckIcon({ status }: { status: CheckStatus }) {
  if (status === "passed") return <span className="ci"><Icon name="check" size={10} stroke={3.4} /></span>;
  if (status === "failed") return <span className="ci"><Icon name="x" size={9} stroke={3.4} /></span>;
  if (status === "checking") return <span className="ci"><span className="spin" style={{ width: 14, height: 14 }} /></span>;
  return <span className="ci" />;
}

function StartSteps({ sel, session, steps, checks, checksOpen, setChecksOpen, checkOnly, logOpen, onOpenLog, crash, onCrashReport, onDismissCrash }: {
  sel: ProfileView; session: SessionView; steps: Step[]; checks: CheckItem[];
  checksOpen: boolean; setChecksOpen: (v: boolean) => void; checkOnly: boolean; logOpen: boolean; onOpenLog: () => void;
  /** This profile's last run when it crashed and the banner was not hidden (showCrashBanner). */
  crash: CrashRunView | null; onCrashReport: () => void; onDismissCrash: () => void;
}) {
  const own = session.profile === null || session.profile === sel.name;
  const list = own && steps.length > 0 ? steps : pendingSteps();
  const fresh = list.every(s => s.status === "pending" || s.status === "skipped");
  const failedStep = list.find(s => s.status === "failed");
  const activeIdx = list.findIndex(s => s.status === "active");
  const doneN = list.filter(s => s.status === "done").length;
  const countable = list.filter(s => s.status !== "skipped").length;
  const passed = checks.filter(c => c.status === "passed").length;
  const failedChecks = checks.filter(c => c.status === "failed");
  const showFail = own && session.state === "failed";
  // A failure is explained in the card under the steps; in a small window that card is below the fold, so bring it into view once.
  // Not for a password failure: its error is already under the password field, which must stay in view to be fixed.
  const failRef = useRef<HTMLDivElement>(null);
  const scrollToFail = showFail && failedStep?.id !== "password";
  useEffect(() => { if (scrollToFail) failRef.current?.scrollIntoView({ block: "center" }); }, [scrollToFail]);

  let badge: ReactNode = null;
  if (own && session.state === "running") badge = <span className="badge ok"><Icon name="check" size={11} stroke={3} />{tr("Готово")}</span>;
  else if (showFail || failedStep) badge = <span className="badge bad">{tr("Ошибка")}</span>;
  else if (activeIdx >= 0) badge = <span className="badge acc">{checkOnly ? tr("Проверка") : tr("Шаг {0} из {1}", list.filter((s, i) => s.status !== "skipped" && i <= activeIdx).length, countable)}</span>;
  else if (!fresh && doneN > 0) badge = <span className="badge">{doneN} {tr("из")} {countable}</span>;

  return (
    <section className="gcard c-steps" aria-labelledby="h-steps">
      <div className="sec-title"><h2 id="h-steps">{tr("Запуск")}</h2>{badge}</div>
      <div className="card">
        {fresh && !checkOnly && (
          <div className="idle-hint">
            {tr("«Играть» сам проверит файлы, войдёт на сервер и запустит игру. «Проверить» — только проверка.")}
          </div>
        )}
        <div className="steps">
          {list.map((s, i) => (
            <div key={s.id} className={`stp-wrap ${s.status}${s.id === "checks" && checksOpen && checks.length > 0 ? " open" : ""}`}>
              <div className={`stp ${s.status}`}>
                <StepIcon status={s.status} index={i} />
                <div style={{ minWidth: 0 }}>
                  <div className="n">{s.title}</div>
                  <div className="d">{s.detail || STEP_DEFS().find(d => d.id === s.id)?.hint}</div>
                </div>
                {s.id === "checks" && checks.length > 0 && (
                  <div className="side-r">
                    <button className="disclose" aria-expanded={checksOpen} onClick={() => setChecksOpen(!checksOpen)}>
                      <Icon name="chevron" size={12} stroke={2.6} />
                      {passed} {tr("из")} {checks.length}
                    </button>
                  </div>
                )}
              </div>
              {s.id === "checks" && checksOpen && checks.length > 0 && (
                <div className="checks" role="list" aria-label={tr("Подробная проверка")}>
                  {checks.map(c => (
                    <div key={c.id} className={`chk ${c.status}`} role="listitem">
                      <CheckIcon status={c.status} />
                      <div style={{ minWidth: 0 }}>
                        <div className="cn">{c.title}</div>
                        {c.detail && <div className="cd">{c.detail}</div>}
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          ))}
        </div>
        {showFail && (
          <div className="errbox" role="alert" ref={failRef}>
            <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
            <div style={{ minWidth: 0 }}>
              <div className="bt">{session.message ?? failedStep?.detail ?? tr("Запуск не удался")}</div>
              <div className="bd">
                {failedStep ? <>{tr("Шаг «")}{failedStep.title}»{failedStep.detail && failedStep.detail !== session.message ? `: ${failedStep.detail}` : ""}. </> : null}
                {tr("Исправьте и нажмите «Играть» ещё раз — подробности в журнале.")}
              </div>
              {!logOpen && (
                <div className="acts"><button className="btn secondary sm" onClick={onOpenLog}><Icon name="log" size={14} />{tr("Открыть журнал")}</button></div>
              )}
            </div>
          </div>
        )}
        {crash && !showFail && <CrashBanner crash={crash} onReport={onCrashReport} onDismiss={onDismissCrash} />}
        {!showFail && session.state === "idle" && failedChecks.length > 0 && (
          <div className="errbox" role="alert">
            <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
            <div style={{ minWidth: 0 }}>
              <div className="bt">{tr("Проверка не пройдена")}</div>
              <div className="bd">{failedChecks[0].title}: {failedChecks[0].detail}</div>
            </div>
          </div>
        )}
      </div>
    </section>
  );
}

//#endregion

//#region §16b — Crash report (docs/release/CRASH-REPORT-SPEC.md)

function crashSizeText(bytes: number): string {
  const { amount, unit } = formatSize(bytes);
  const word = unit === "B" ? tr("Б") : unit === "KB" ? tr("КБ") : unit === "MB" ? tr("МБ") : tr("ГБ");
  return `${amount} ${word}`;
}

function crashCauseText(crash: CrashRunView): string {
  const cause = crashCause(crash);
  if (cause.kind === "exception") return tr("Код ошибки игры: {0}.", cause.code);
  if (cause.kind === "dump") return tr("Игра оставила файл аварийного дампа ({0}).", cause.count);
  if (cause.kind === "exit") return tr("Загрузчик завершился с кодом {0}.", cause.code);
  return "";
}

/** «Игра аварийно закрылась» under the launch steps: the cause, «Собрать отчёт», «Скрыть» (this crash only). */
function CrashBanner({ crash, onReport, onDismiss }: { crash: CrashRunView; onReport: () => void; onDismiss: () => void }) {
  return (
    <div className="errbox" role="status">
      <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
      <div style={{ minWidth: 0 }}>
        <div className="bt">{tr("Игра аварийно закрылась")}</div>
        <div className="bd">
          {crashCauseText(crash)} {tr("Отчёт сохраняется на этом компьютере. Дамп добавляется только по вашему выбору. Автоматической отправки нет.")}
        </div>
        <div className="acts">
          <button className="btn secondary sm" onClick={onReport}><Icon name="folder" size={14} />{tr("Собрать отчёт")}</button>
          <button className="btn ghost sm" onClick={onDismiss}>{tr("Скрыть")}</button>
        </div>
      </div>
    </div>
  );
}

type CrashDialogState =
  | { phase: "loading" }
  | { phase: "error"; message: string; preview: CrashReportPreview | null }
  | { phase: "choose" | "building"; preview: CrashReportPreview }
  | { phase: "done"; result: CrashReportResult };

/** The report dialog: the file list first (nothing is written yet), the player unticks what he does not want, then «Собрать». */
function CrashReportDialog({ onClose }: { onClose: () => void }) {
  const [state, setState] = useState<CrashDialogState>({ phase: "loading" });
  const [selection, setSelection] = useState<Set<string>>(new Set());
  const box = useRef<HTMLElement>(null);
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);

  // Only the newest preview counts: the sidecar keeps the plan of the last request, so an older answer arriving late would hold a stale plan id.
  const seq = useRef(0);
  const load = useCallback(() => {
    const mine = ++seq.current;
    setState({ phase: "loading" });
    backend.crashReportPreview().then(preview => {
      if (!alive.current || seq.current !== mine) return;
      setSelection(initialSelection(preview.items));
      setState({ phase: "choose", preview });
    }, e => { if (alive.current && seq.current === mine) setState({ phase: "error", message: errText(e), preview: null }); });
  }, []);
  useEffect(() => { load(); }, [load]);
  useEffect(() => { box.current?.focus(); }, [state.phase]);

  const build = (preview: CrashReportPreview) => {
    setState({ phase: "building", preview });
    backend.buildCrashReport(preview.planId, selectedIds(preview.items, selection)).then(result => {
      if (alive.current) setState({ phase: "done", result });
    }, e => { if (alive.current) setState({ phase: "error", message: errText(e), preview: e instanceof ApiError && e.status === 409 ? null : preview }); });
  };
  const openFolder = (folder: string) => { backend.openFolder(folder).catch(e => toast.error(errText(e))); };

  const preview = state.phase === "choose" || state.phase === "building" ? state.preview : state.phase === "error" ? state.preview : null;
  const busy = state.phase === "building";
  const chosenBytes = preview ? selectionBytes(preview.items, selection) : 0;
  const chosenCount = preview ? selectedIds(preview.items, selection).length : 0;
  const run = preview?.run ?? null;

  return (
    <Modal onClose={busy ? () => { /* the zip is being written */ } : onClose} labelledBy="cr-title">
      <section className="sheet mods-sheet crash-sheet" ref={box} tabIndex={-1} style={{ outline: "none" }} aria-busy={busy || state.phase === "loading" || undefined}>
        <header>
          <div>
            <h2 id="cr-title">{tr("Отчёт о сбое")}</h2>
            <div className="muted">
              {state.phase === "done" ? tr("Отчёт сохранён")
                : run ? tr("Запуск «{0}», {1}", run.profile, fmtClock(run.at, false))
                : preview ? tr("Записанного запуска нет: можно собрать журнал лаунчера и последние дампы.") : tr("Собираю список файлов…")}
            </div>
          </div>
          <button type="button" className="ibtn" onClick={onClose} disabled={busy} aria-label={tr("Закрыть")}><Icon name="close" /></button>
        </header>

        {state.phase === "done" ? <>
          <p>{tr("Архив {0} ({1}) лежит в папке {2}. Он никуда не отправлен: передайте его разработчикам сами, если захотите.", state.result.fileName, crashSizeText(state.result.bytes), state.result.folder)}</p>
          <ul className="crash-files">
            {state.result.files.map(f => <li key={f.name}><span className="mono">{f.name}</span><span className="muted">{crashSizeText(f.bytes)} · {f.scrubbed ? tr("очищен") : tr("не очищается")}</span></li>)}
          </ul>
          {state.result.omitted.length > 0 && <CrashOmitted list={state.result.omitted} />}
          <div className="crash-actions">
            <button className="btn secondary" onClick={() => openFolder(state.result.folder)}><Icon name="folder" />{tr("Открыть папку")}</button>
            <button className="btn primary" onClick={onClose}>{tr("Готово")}</button>
          </div>
        </> : <>
          <p>{tr("Лаунчер соберёт выбранные файлы в архив на этом компьютере. Сам архив никуда не отправляется.")}</p>
          <p className="muted">{tr("Лаунчер скрывает известные имена, адреса, пароли и ключи в текстовых файлах. Проверьте архив перед отправкой. В журналах могут остаться личные данные, а дампы содержат фрагменты памяти игры.")}</p>
          {state.phase === "loading" && <p className="muted" aria-live="polite">{tr("Собираю список файлов…")}</p>}
          {state.phase === "error" && <p role="alert">{state.message}</p>}
          {preview && <>
            <div className="crash-list" role="group" aria-label={tr("Файлы отчёта")}>
              {preview.items.map(item => (
                <label className="mod-entry" key={item.id}>
                  <span>
                    <strong className="mono">{item.name}</strong>
                    <small>{crashSizeText(item.bytes)} · {item.scrubbed ? tr("очищен от личных данных") : tr("двоичный, не очищается")}</small>
                    {item.note && <small className={item.kind === "dump" ? "crash-warn" : undefined}>{item.note}</small>}
                  </span>
                  <input type="checkbox" checked={selection.has(item.id)} disabled={busy} aria-label={item.name}
                    onChange={() => setSelection(s => toggleSelection(s, item.id))} />
                </label>
              ))}
            </div>
            {preview.omitted.length > 0 && <CrashOmitted list={preview.omitted} />}
            <p className="muted">
              {tr("Выбрано файлов: {0} из {1}, {2} до сжатия.", chosenCount, preview.items.length, crashSizeText(chosenBytes))}{" "}
              {chosenBytes > preview.limitBytes && tr("Больше {0}: самые старые дампы не войдут.", crashSizeText(preview.limitBytes))}{" "}
              {tr("Папка: {0}", preview.folder)}
            </p>
          </>}
          <div className="crash-actions">
            {state.phase === "error" && !preview && <button className="btn secondary" onClick={load}><Icon name="refresh" />{tr("Повторить")}</button>}
            <button className="btn secondary" onClick={onClose} disabled={busy}>{tr("Отмена")}</button>
            {preview && <button className="btn primary" onClick={() => build(preview)} disabled={busy || chosenCount === 0}>
              {busy ? tr("Собираю…") : tr("Собрать")}
            </button>}
          </div>
        </>}
      </section>
    </Modal>
  );
}

function CrashOmitted({ list }: { list: { name: string; text: string }[] }) {
  return (
    <div className="crash-omitted">
      <div className="muted">{tr("Не войдут в отчёт:")}</div>
      <ul>{list.map(o => <li key={o.name}><span className="mono">{o.name}</span> — {o.text}</li>)}</ul>
    </div>
  );
}

//#endregion

//#region §17 — Log drawer

function LogDrawer({ lines, onClose, onCrashReport }: { lines: LogLine[]; onClose: () => void; onCrashReport: () => void }) {
  const ref = useRef<HTMLDivElement>(null);
  const stick = useRef(true);
  useLayoutEffect(() => {
    const el = ref.current;
    if (el && stick.current) el.scrollTop = el.scrollHeight;
  }, [lines]);
  const copy = () => {
    const text = lines.map(l => l.kind === "attempt" ? `--- ${fmtClock(l.at)} ${l.text} ---` : `${fmtClock(l.at)} ${l.text}`).join("\n");
    navigator.clipboard?.writeText(text).then(() => toast.success(tr("Журнал скопирован")), () => toast.error(tr("Не удалось скопировать журнал")));
  };
  return (
    <section className="drawer" aria-label={tr("Журнал")}>
      <div className="drawer-head">
        <Icon name="log" size={16} />
        <h2>{tr("Журнал")}</h2>
        <span className="dim" style={{ fontSize: 12 }}>{lines.length} {plural(lines.length, tr("строка"), tr("строки"), tr("строк"))}</span>
        <span className="grow" />
        <button className="btn ghost sm" onClick={onCrashReport} title={tr("Собрать файлы последнего запуска в архив, очищенный от личных данных. Никуда не отправляется.")}><Icon name="alert" size={14} />{tr("Отчёт о сбое")}</button>
        <button className="btn ghost sm" onClick={copy} disabled={lines.length === 0}><Icon name="copy" size={14} />{tr("Копировать")}</button>
        <button className="ibtn" onClick={onClose} aria-label={tr("Скрыть журнал")} title={tr("Скрыть журнал")}><Icon name="close" size={14} stroke={2.4} /></button>
      </div>
      <div className="log" ref={ref} role="log" aria-live="off"
        onScroll={e => { const el = e.currentTarget; stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24; }}>
        {lines.length === 0 && <div className="log-empty">{tr("Журнал пуст. Строки появятся после «Играть» или «Проверить».")}</div>}
        {lines.map((l, i) => l.kind === "attempt"
          ? <div key={i} className="att">{l.text} · {fmtClock(l.at)}</div>
          : <div key={i} className="ln"><span className="tm">{fmtClock(l.at)}</span><span className={l.kind}>{l.text}</span></div>)}
      </div>
    </section>
  );
}

//#endregion

//#region §18 — Transport bar (owns the 1 s clock so the rest of the app does not re-render)

/** Native names: a reader who cannot read the current language still finds their own. */
/** Only English and Russian are offered (owner 2026-12-07); a stored lt, et or lv shows as auto (uiSetting in App). */
const UI_LANGUAGE_LABELS: Record<UiLanguageSetting, string> = { auto: "", en: "EN · English", ru: "RU · Русский" };
const uiLanguageOptions = () => UI_LANGUAGE_SETTINGS.map(value => ({
  value, label: value === "auto" ? tr("Язык: авто") : UI_LANGUAGE_LABELS[value],
}));

function TransportBar({ status, session, uiLanguage, onUiLanguage, logOpen, toggleLog, frozen }: {
  status: StatusView; session: SessionView;
  uiLanguage: UiLanguageSetting; onUiLanguage: (l: UiLanguageSetting) => void;
  logOpen: boolean; toggleLog: () => void; frozen: boolean;
}) {
  const running = status.center === "running";
  const now = useNow(running && !frozen);
  const started = parseDate(session.startedAt);
  const elapsed = started ? fmtElapsed((frozen ? Date.now() : now) - started.getTime()) : null;
  return (
    <footer className="panel bar">
      <div className="state">
        <StatusDot tone={status.tone} live={status.live} pulse={status.pulse} />
        <div>
          <div className="s1">{status.title}</div>
          <div className="s2" title={status.detail}>{status.detail}</div>
        </div>
      </div>
      <div className="center">
        <div className="elapsed" aria-live="off">
          {running ? <><b>{tr("Игра идёт")}</b>{elapsed && <span>· {elapsed}</span>}</> : <span>{status.center}</span>}
        </div>
        <div className={`line${status.line === "indet" ? " indet" : ""}${status.line === "none" ? " idle" : ""}${running ? " ok" : ""}`} role="progressbar"
          aria-label={status.title} aria-valuemin={0} aria-valuemax={100}
          aria-valuenow={status.line === "full" ? 100 : status.line === "none" ? 0 : undefined}>
          <i style={{ width: status.line === "full" ? "100%" : status.line === "none" ? "0%" : undefined }} />
        </div>
      </div>
      <div className="right">
        <label className="micro langsel-label" htmlFor="ui-language">{tr("Интерфейс")}</label>
        <Dropdown id="ui-language" className="langsel" value={uiLanguage} onChange={onUiLanguage}
          label={tr("Язык интерфейса EDO")} options={uiLanguageOptions()}
          title={tr("Язык интерфейса EDO: лаунчер, терминал в игре и тексты сервера в нём. «Авто»: лаунчер на языке Windows (русский, иначе английский), терминал на языке игры. Терминал переключится при следующем запуске игры.")} />
        <button className="ibtn" aria-pressed={logOpen} onClick={toggleLog} title={tr("Журнал")} aria-label={tr("Журнал")}><Icon name="log" size={18} /></button>
      </div>
    </footer>
  );
}

//#endregion

//#region §19 — Modal shell, profile editor, confirm popup

/** Open modals, innermost last: Esc goes only to the top one (the close prompt can open over the wizard). */
const modalStack: number[] = [];
let modalSeq = 0;

function Modal({ onClose, children, labelledBy }: { onClose: () => void; children: ReactNode; labelledBy: string }) {
  const close = useRef(onClose);
  close.current = onClose;
  const scrim = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const id = ++modalSeq;
    modalStack.push(id);
    // Keyboard users stay inside the modal (Tab wraps) and get their focus back on the control that opened it.
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (modalStack[modalStack.length - 1] !== id) return;
      if (e.key === "Escape") {
        e.preventDefault();
        close.current();
        return;
      }
      if (e.key !== "Tab" || !scrim.current) return;
      // An overlay inside the sheet (the wizard's discard prompt, .discard) owns Tab while it is open.
      const scope = scrim.current.querySelector<HTMLElement>(".discard") ?? scrim.current;
      const items = [...scope.querySelectorAll<HTMLElement>(FOCUSABLE)].filter(el => el.offsetParent !== null);
      const active = document.activeElement instanceof HTMLElement && scope.contains(document.activeElement) ? document.activeElement : null;
      const next = trapFocusTarget(items, active, e.shiftKey);
      if (next) { e.preventDefault(); next.focus(); }
    };
    window.addEventListener("keydown", onKey);
    return () => {
      window.removeEventListener("keydown", onKey);
      const i = modalStack.indexOf(id);
      if (i >= 0) modalStack.splice(i, 1);
      if (opener && opener.isConnected && !opener.hasAttribute("disabled")) opener.focus();
    };
  }, []);
  return (
    <div className="scrim" ref={scrim} role="dialog" aria-modal="true" aria-labelledby={labelledBy} onMouseDown={e => { if (e.target === e.currentTarget) close.current(); }}>
      {children}
    </div>
  );
}

interface EditorForm {
  name: string; address: string; pin: string; email: string; buildDirectory: string; gameExecutable: string; gameLanguage: Lang;
}
type EditorField = keyof EditorForm;

const LOCAL_PATH = /^[A-Za-z]:[\\/]/;
/** The launch check takes local paths only (LaunchVerifier.CheckPath), so the dialog refuses a network one with its own sentence. */
const NETWORK_PATH = /^[\\/]{2}/;
const networkPathHelp = () => tr("Сетевые пути не подходят. Укажите путь на диске этого компьютера.");

/** The only thing a player has to know about the client folder. The same sentence as LaunchBuild.NoClientText in the sidecar. */
const clientFolderHelp = () => tr("В этой папке нет файлов игрового клиента. Выберите папку «client» внутри папки лаунчера. Она уже есть на этом компьютере, скачивать ничего не нужно.");

function validateForm(f: EditorForm, taken: string[]): Partial<Record<EditorField, string>> {
  const e: Partial<Record<EditorField, string>> = {};
  const name = f.name.trim();
  if (!name) e.name = tr("Введите имя");
  else if (name.length > 64) e.name = tr("Не длиннее 64 символов");
  else if (taken.includes(name)) e.name = tr("Профиль с таким именем уже есть");
  const a = f.address.trim();
  if (!a) e.address = tr("Введите адрес сервера");
  else if (!/^https:\/\//i.test(a)) e.address = tr("Адрес должен начинаться с https://");
  else { try { new URL(a); } catch { e.address = tr("Адрес не распознан"); } }
  const hex = f.pin.replace(/[\s:]/g, "");
  if (!hex) e.pin = tr("Введите отпечаток сертификата");
  else if (!/^[0-9a-fA-F]{64}$/.test(hex)) e.pin = tr("Нужно 64 шестнадцатеричных символа, сейчас {0}", hex.length);
  const m = f.email.trim();
  if (!m) e.email = tr("Введите почту");
  else if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(m)) e.email = tr("Почта не распознана");
  if (NETWORK_PATH.test(f.buildDirectory.trim())) e.buildDirectory = networkPathHelp();
  else if (!LOCAL_PATH.test(f.buildDirectory.trim())) e.buildDirectory = clientFolderHelp();
  if (!f.gameExecutable.trim()) e.gameExecutable = tr("Укажите путь к EliteDangerous64.exe");
  else if (NETWORK_PATH.test(f.gameExecutable.trim())) e.gameExecutable = networkPathHelp();
  else if (!LOCAL_PATH.test(f.gameExecutable.trim()) || !/\.exe$/i.test(f.gameExecutable.trim())) e.gameExecutable = tr("Нужен полный путь к файлу .exe");
  return e;
}

/** «https://host:48081» means the game address on that server, as in the registration wizard. */
function gameAddress(address: string): string {
  const text = address.trim();
  try {
    const u = new URL(text);
    return (u.pathname === "/" || u.pathname === "/game") && !u.search && !u.hash && !u.username && !u.password ? `${u.origin}/game/` : text;
  } catch { return text; }
}

/** Explorer's «Copy as path» puts the path in quotes. */
const unquoted = (path: string) => /^\s*"(.*)"\s*$/.exec(path)?.[1].trim() ?? path;

/** Every profile is a server profile. The client folder and the game file fill themselves in (Backend.profileDefaults) and stay folded away
 *  unless one of them is missing or wrong. A profile of the old type (no server) becomes a server profile here: its own build folder held
 *  another kind of build and is replaced, everything else it stores passes through. */
function ProfileEditor({ initial, taken, onSave, onCancel, showErrors }: {
  initial: LaunchProfile | null; taken: string[]; onSave: (original: string | null, p: LaunchProfile) => Promise<void>;
  onCancel: () => void; showErrors?: boolean;
}) {
  const connecting = !!initial && !initial.remoteSolo;
  const [f, setF] = useState<EditorForm>(() => ({
    name: initial?.name ?? "",
    address: initial?.remoteSolo?.address ?? "",
    pin: initial?.remoteSolo?.certificateSha256 ?? "",
    email: initial?.remoteSolo?.email ?? "",
    buildDirectory: connecting ? "" : initial?.buildDirectory ?? "",
    gameExecutable: connecting ? "" : initial?.gameExecutable ?? "",
    gameLanguage: initial ? initial.gameLanguage ?? "" : "en",
  }));
  const [touched, setTouched] = useState<Partial<Record<EditorField, boolean>>>({});
  const [submitted, setSubmitted] = useState(!!showErrors);
  const [saving, setSaving] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const firstRef = useRef<HTMLInputElement>(null);
  useEffect(() => { firstRef.current?.focus(); }, []);

  // null while they load. They arrive late, so only an empty field is filled: what the player typed meanwhile stays.
  const [defaults, setDefaults] = useState<ProfileDefaults | null>(null);
  const [filesOpen, setFilesOpen] = useState(false);
  const oldGame = connecting ? initial.gameExecutable : "";
  useEffect(() => {
    let alive = true;
    backend.profileDefaults().catch((): ProfileDefaults => ({ buildDirectory: "", gameExecutable: "" })).then(d => {
      if (!alive) return;
      setF(x => ({ ...x, buildDirectory: x.buildDirectory || d.buildDirectory, gameExecutable: x.gameExecutable || d.gameExecutable || oldGame }));
      setDefaults(d);
    });
    return () => { alive = false; };
  }, [oldGame]);
  // The folder the host refused last. Only a message: every Save asks again, the folder may have become right meanwhile.
  const [wrongClient, setWrongClient] = useState<string | null>(null);

  const errors = validateForm(f, taken);
  if (!errors.buildDirectory && wrongClient === f.buildDirectory.trim()) errors.buildDirectory = clientFolderHelp();
  // Opens by itself for a missing or wrong file and then stays open, also while the player corrects it.
  const filesWrong = !!defaults && !!(errors.buildDirectory || errors.gameExecutable);
  useEffect(() => { if (filesWrong) setFilesOpen(true); }, [filesWrong]);
  const set = <K extends EditorField>(k: K, v: EditorForm[K]) => { setF(x => ({ ...x, [k]: v })); setFormError(null); };
  const err = (k: EditorField) => (submitted || touched[k]) ? errors[k] : undefined;
  const blur = (k: EditorField) => () => setTouched(t => ({ ...t, [k]: true }));

  // A refused Save shows its reason: the first wrong field gets the focus and its sentence comes into view.
  const formRef = useRef<HTMLFormElement>(null);
  const [refusals, setRefusals] = useState(0);
  const refuse = (files: boolean) => { if (files) setFilesOpen(true); setRefusals(n => n + 1); };
  useEffect(() => {
    if (!refusals) return;
    const field = formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]');
    field?.focus({ preventScroll: true });
    field?.closest(".field")?.scrollIntoView({ block: "nearest" });
  }, [refusals]);

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setSubmitted(true);
    const wrong = validateForm(f, taken);
    if (Object.keys(wrong).length > 0) { refuse(!!defaults && !!(wrong.buildDirectory || wrong.gameExecutable)); return; }
    // Unknown fields of the original profile pass through untouched.
    const buildDirectory = f.buildDirectory.trim();
    const base: LaunchProfile = initial ? structuredClone(initial) : { name: "", buildDirectory: "", workspace: "", account: "", gameExecutable: "", gameLanguage: "" };
    const profile: LaunchProfile = {
      ...base,
      name: f.name.trim(),
      buildDirectory,
      gameExecutable: f.gameExecutable.trim(),
      gameLanguage: f.gameLanguage,
      remoteSolo: { ...(base.remoteSolo ?? {}), address: gameAddress(f.address), certificateSha256: f.pin.replace(/[\s:]/g, ""), email: f.email.trim() },
    };
    setSaving(true);
    try {
      const holds = await backend.holdsClient(buildDirectory);
      setWrongClient(holds ? null : buildDirectory);
      if (!holds) { setSaving(false); refuse(true); return; }
      await onSave(initial?.name ?? null, profile);
    }
    catch (x) { setFormError(errText(x)); setSaving(false); }
  };

  const fieldInput = (k: EditorField, label: string, opts: { placeholder?: string; mono?: boolean; hint?: string; full?: boolean; inputRef?: RefObject<HTMLInputElement | null>; type?: string; action?: ReactNode } = {}) => {
    const e = err(k);
    const id = `pf-${k}`;
    return (
      <div className={`field${opts.full ? " full" : ""}`}>
        <label htmlFor={id}>{label}{opts.action}</label>
        <div className={`input${e ? " bad" : ""}`}>
          <input id={id} ref={opts.inputRef} className={opts.mono ? "mono" : undefined} type={opts.type ?? "text"} spellCheck={false} autoComplete="off"
            value={f[k] as string} placeholder={opts.placeholder} onChange={ev => set(k, (k === "buildDirectory" || k === "gameExecutable" ? unquoted(ev.target.value) : ev.target.value) as never)} onBlur={blur(k)}
            aria-invalid={e ? true : undefined} aria-describedby={e || opts.hint ? `${id}-h` : undefined} />
        </div>
        {(e || opts.hint) && <div id={`${id}-h`} className={`hint${e ? " bad" : ""}`}>{e ?? opts.hint}</div>}
      </div>
    );
  };

  const langField = (
    <div className="field">
      <label htmlFor="pf-lang">{tr("Язык игры")}</label>
      <Dropdown id="pf-lang" className="input" label={tr("Язык игры")} value={f.gameLanguage} onChange={lang => set("gameLanguage", lang)}
        options={LANGS().map(({ value, label }) => ({ value, label: value ? `${label} (${value})` : label }))} />
    </div>
  );

  return (
    <Modal onClose={onCancel} labelledBy="pf-title">
      <form className="sheet" ref={formRef} onSubmit={submit} noValidate>
        <div className="sheet-head">
          <div className="grow" style={{ minWidth: 0 }}>
            <h3 id="pf-title">{connecting ? tr("Подключить к серверу") : initial ? tr("Изменить профиль") : tr("Добавить профиль")}</h3>
            <div className={initial && !connecting ? "sub ell" : "sub"}>{initial && !connecting ? initial.name :
              tr("Профиль хранит настройки входа в существующий аккаунт. Для нового аккаунта выберите «Создать пилота».")}</div>
          </div>
          <button type="button" className="ibtn" onClick={onCancel} aria-label={tr("Закрыть")}><Icon name="close" size={16} stroke={2.2} /></button>
        </div>
        <div className="sheet-body">
          {fieldInput("name", tr("Имя"), { placeholder: tr("Например, Мой сервер"), inputRef: firstRef })}
          {langField}
          <div className="group micro">{tr("Сервер")}</div>
          {fieldInput("address", tr("Адрес сервера (HTTPS)"), { placeholder: tr("https://сервер:48081/game/"), full: true, hint: tr("Сервер на этом компьютере: https://127.0.0.1:48081/game/") })}
          {fieldInput("pin", tr("Отпечаток сертификата SHA-256"), { placeholder: tr("64 символа 0–9, A–F"), mono: true, full: true, hint: errors.pin ? undefined : tr("Лаунчер подключится, только если сертификат сервера совпадёт") })}
          {fieldInput("email", tr("Почта"), { placeholder: "you@example.com", type: "email", full: true })}
          <details className="files-details full" open={filesOpen} onToggle={ev => setFilesOpen(ev.currentTarget.open)}>
            {/* The field left first would show its error now and move this line away from under the pointer: the click would be lost. */}
            <summary onMouseDown={ev => ev.preventDefault()}>{tr("Файлы игры и клиента")}<span className="note">{!defaults ? tr("Ищем…") : filesWrong ? tr("Нужно указать") : tr("Уже указаны, менять не нужно")}</span><Icon name="chevronDown" size={14} /></summary>
            {fieldInput("buildDirectory", tr("Папка клиента"), { placeholder: "…\\Launcher\\edo-launcher-…\\client", mono: true,
              action: defaults?.buildDirectory && f.buildDirectory.trim() !== defaults.buildDirectory
                ? <button type="button" className="btn link" onClick={() => set("buildDirectory", defaults.buildDirectory)}>{tr("Взять папку этого лаунчера")}</button> : undefined })}
            {fieldInput("gameExecutable", tr("Файл игры (EliteDangerous64.exe)"), { placeholder: "…\\Products\\elite-dangerous-odyssey-64\\EliteDangerous64.exe", mono: true })}
          </details>
        </div>
        <div className="sheet-foot">
          {formError
            ? <span className="note" style={{ color: "var(--danger)" }} role="alert">{formError}</span>
            : <span className="note">{tr("Пароль здесь не хранится.")}</span>}
          <button type="button" className="btn secondary lg" onClick={onCancel}>{tr("Отмена")}</button>
          <button type="submit" className="btn primary lg" disabled={saving}>{saving && <span className="spin" />}{saving ? tr("Сохраняем…") : tr("Сохранить")}</button>
        </div>
      </form>
    </Modal>
  );
}

function ConfirmDialog({ title, body, hint, confirmLabel, onConfirm, onCancel, icon = "trash" }: {
  title: string; body: ReactNode; hint: string; confirmLabel: string; onConfirm: () => Promise<void>; onCancel: () => void; icon?: string;
}) {
  const [busy, setBusy] = useState(false);
  const boxRef = useRef<HTMLDivElement>(null);
  useEffect(() => { boxRef.current?.focus(); }, []);
  const go = async () => {
    setBusy(true);
    try { await onConfirm(); } finally { setBusy(false); }
  };
  return (
    <Modal onClose={onCancel} labelledBy="cf-title">
      <div className="sheet confirm" data-semantic="danger" ref={boxRef} tabIndex={-1} style={{ outline: "none" }}>
        <div className="ci"><Icon name={icon} size={20} /></div>
        <h3 id="cf-title">{title}</h3>
        <p>{body}</p>
        <p className="muted">{hint}</p>
        <div className="acts">
          <button className="btn secondary lg" onClick={onCancel}>{tr("Отмена")}</button>
          <button className="btn danger lg" onClick={go} disabled={busy}>{busy && <span className="spin" />}{confirmLabel}</button>
        </div>
      </div>
    </Modal>
  );
}

type PilotTab = "pilot" | "materials" | "navigation";
type PilotFields = { snapshot: PilotSnapshot; draft: PilotDraft; edit: (patch: Partial<PilotDraft>) => void };

function pilotGroupLabels(): Record<MaterialGroup, string> {
  return { raw: tr("Сырьё"), manufactured: tr("Промышленные"), encoded: tr("Закодированные"),
    goods: tr("Товары"), assets: tr("Компоненты"), data: tr("Данные") };
}

function PilotPicker({ id, label, value, items, disabled, onPick }: {
  id: string; label: string; value: string; items: { id: string; name: string }[]; disabled?: boolean; onPick: (id: string) => void;
}) {
  return <Dropdown id={id} className="input" label={label} value={value} disabled={disabled} onChange={onPick}
    options={items.map(item => ({ value: item.id, label: item.name }))} />;
}

/** Why something cannot be edited or was refused, in plain words. Codes: docs/v2/TEST-PILOT-EDITOR.md; an unknown one shows the server's text. */
function pilotIssueText(issue: PilotIssue): string {
  switch (issue) {
    case "online": return tr("Сначала закройте игру. Если она уже закрыта, подождите минуту и повторите.");
    case "save_conflict": return tr("Сохранение изменилось, пока редактор был открыт. Закройте редактор и откройте его снова.");
    case "name_taken": return tr("Это имя уже занято другим пилотом.");
    case "no_save": return tr("У этого пилота ещё нет сохранения. Сначала один раз войдите в игру.");
    case "backup_failed": return tr("Сервер не смог записать резервную копию, поэтому ничего не изменил. Проверьте свободное место и права на папку данных сервера.");
    case "editor_unavailable": return tr("Редактор доступен, только когда сервер работает на этом компьютере и закрыт для других компьютеров.");
    case "no_password": return tr("Нужен пароль: введите его в карточке «Вход».");
    case "password_rejected": return tr("Сервер не принял сохранённый пароль. Введите новый в карточке «Вход».");
    case "wrong_password": return tr("Сервер не принял пароль.");
    case "throttled": return tr("Сервер просит подождать. Попробуйте через минуту.");
    case "unreachable": return tr("Сервер не отвечает.");
    case "no_reply": return tr("Сервер не ответил вовремя. Изменения могли сохраниться: закройте редактор, откройте его снова и проверьте.");
    case "outdated": return tr("Обновите сервер: в его версии нет редактора пилота.");
    case "server_error": return tr("Ошибка на сервере.");
    case "locker_unreadable": return tr("Сервер не может прочитать часть этой категории, поэтому менять её нельзя. Остальное менять можно.");
    case "locker_duplicate": return tr("Лежит в нескольких стопках, менять количество нельзя.");
    case "pilot_dead": return tr("Корабль пилота уничтожен. Сначала выберите замену в игре.");
    case "on_foot": return tr("Пилот вне корабля. Сначала вернитесь на корабль в игре.");
    case "in_taxi": return tr("Заказано такси или десантный корабль. Сначала закончите или отмените поездку в игре.");
    case "ship_elsewhere": return tr("Пилот не рядом с кораблём. Сначала вернитесь к нему в игре.");
    case "vehicle_out": return tr("Истребитель или вездеход не на борту. Сначала верните его на корабль в игре.");
    case "ship_departing": return tr("Корабль отходит от станции. Сначала закончите вылет в игре.");
    case "ship_impounded": return tr("Корабль на штрафстоянке. Сначала заберите его в игре.");
    case "ship_in_transit": return tr("Корабль ещё перевозят.");
    case "ship_destroyed": return tr("Корабль уничтожен.");
    case "ship_unavailable": return tr("Этот корабль сейчас недоступен.");
    case "passengers_aboard": return tr("На борту пассажиры миссии. Сначала завершите или отмените её в игре.");
    case "system_private": return tr("Данные этой системы есть только в самом сохранении. Покинуть её можно лишь в игре, а перемещение внутри системы работает.");
    case "ship_not_docked": return tr("Корабль не у станции, поэтому сменить его нельзя. Сначала переместите его к станции и сохраните.");
    case "ship_on_carrier": return tr("Корабль стоит на носителе или стройплощадке. Пересядьте на него в игре.");
    case "ship_landed": return tr("Корабль стоит на планете. Пересядьте на него в игре.");
    case "galaxy_unreadable": return tr("Сервер не смог прочитать данные галактики: часть названий не видна, а место выбрать нельзя.");
    case "galaxy_off": return tr("У сервера нет данных галактики, поэтому место выбрать нельзя.");
    case "permits_unreadable": return tr("Сервер не смог прочитать список пропусков, поэтому открывать системы нельзя.");
    case "no_berth": return tr("На этой станции нет подходящей площадки для этого корабля. Выберите другую станцию.");
    case "place_unavailable": return tr("У сервера нет данных, чтобы поместить корабль в эту систему. Выберите другое место.");
    case "unlock_unavailable": return tr("У сервера нет данных об одной из выбранных систем, поэтому открыть её нельзя. Уберите её из списка.");
    case "discoveries_full": return tr("Список изученных систем пилота заполнен, открыть новые нельзя. Остальные изменения можно сохранить без них.");
  }
}
function blockText(block: PilotBlock): string {
  const issue = pilotIssue(block.code);
  return issue ? pilotIssueText(issue) : block.message;
}

function TestPilotDetails({ snapshot, draft, edit, test }: PilotFields & { test: boolean }) {
  const labels = { credits: tr("Кредиты"), arx: "ARX", mercCoins: tr("Монеты наёмника") };
  const hints = {
    credits: tr("Торговля, миссии и исследования."),
    arx: tr("В EDO за избыток материалов из наград Powerplay начисляется ARX."),
    mercCoins: tr("Боевые миссии на поверхности, охота на пиратов и награды операций."),
  };
  const ships = shipChoices(snapshot.navigation.ships), held = heldShips(snapshot);
  const shipBlock = blockOf(snapshot, "navigation.move") ?? blockOf(snapshot, "navigation.ship");
  return <>
    <div className="tp-pair">
      <div className="field">
        <label htmlFor="tp-name">{tr("Имя командира")}</label>
        <div className="input"><input id="tp-name" maxLength={32} value={draft.name} onChange={e => edit({ name: e.target.value })} /></div>
        {test ? draft.name !== "Test Pilot" && <button className="btn link" onClick={() => edit({ name: "Test Pilot" })}>{tr("Назвать «Test Pilot»")}</button>
          : <div className="hint">{tr("Вход остаётся по той же почте. Название профиля в лаунчере не изменится.")}</div>}
      </div>
      <div className="field">
        <label htmlFor="tp-ship">{tr("Текущий корабль")}</label>
        <PilotPicker id="tp-ship" label={tr("Текущий корабль")} value={draft.shipId} items={ships} disabled={!!shipBlock} onPick={shipId => edit({ shipId })} />
        {shipBlock ? <div className="hint warn">{blockText(shipBlock)}</div>
          : <div className="hint">{tr("При смене корабля пилот окажется на его стоянке, если не выбрать другое место.")}</div>}
      </div>
    </div>
    {held.length > 0 && <details className="client-details tp-held">
      <summary>{tr("Другие корабли, на которые сейчас нельзя пересесть: {0}", held.length)}<Icon name="chevronDown" size={12} /></summary>
      <ul>{held.map(ship => <li key={ship.id}><b>{ship.name ?? ship.id}</b>{blockText(ship)}</li>)}</ul>
    </details>}
    <div className="tp-wallet">
      {(Object.keys(balances) as Balance[]).map(key => {
        const value = draft.money[key], valid = validAmount(value, snapshot.resources[key], balances[key]);
        return <div className="tp-wallet-row" key={key}>
          <div><label htmlFor={"tp-" + key}>{labels[key]}</label><div className="hint">{hints[key]}</div></div>
          <div>
            <div className={"input" + (valid ? "" : " bad")}>
              <input id={"tp-" + key} inputMode="numeric" value={value} aria-invalid={!valid} onChange={e => edit({ money: { ...draft.money, [key]: e.target.value } })} />
            </div>
            <div className={"hint" + (valid ? "" : " bad")}>{valid ? Number(value).toLocaleString(uiLanguage()) : "0 – " + balances[key].toLocaleString(uiLanguage())}</div>
          </div>
        </div>;
      })}
    </div>
  </>;
}

function TestPilotMaterials({ snapshot, draft, edit }: PilotFields) {
  const [group, setGroup] = useState<MaterialGroup>("raw");
  const [filter, setFilter] = useState("");
  const labels = pilotGroupLabels();
  const { items, shared, used, max } = groupCapacity(snapshot, draft, group);
  const visible = items.filter(m => m.name.toLowerCase().includes(filter.trim().toLowerCase()));
  const valid = items.every(m => validAmount(draft.materials.get(m.id) ?? String(m.count), m.count, m.max));
  const groupBlock = blockOf(snapshot, `resources.${group}`);
  const adjust = (id: string, value: string) => edit({ materials: new Map(draft.materials).set(id, value) });
  return <>
    <div className="tp-tools">
      <PilotPicker id="tp-group" label={tr("Категория")} value={group}
        items={Object.entries(labels).map(([id, text]) => ({ id,
          name: (["raw", "manufactured", "encoded"].includes(id) ? tr("Инженеры") : "Odyssey") + " · " + text }))}
        onPick={id => { setGroup(id as MaterialGroup); setFilter(""); }} />
      <div className="input"><input type="search" aria-label={tr("Поиск материала")} placeholder={tr("Поиск материала")} value={filter} onChange={e => setFilter(e.target.value)} /></div>
      <button className="btn secondary" disabled={!!filter.trim() || !!groupBlock || !fillable(snapshot, draft, group).length}
        onClick={() => edit({ materials: fillGroup(snapshot, draft, group) })}>{tr("Заполнить категорию")}</button>
    </div>
    <div className="tp-caption">
      <span>{shared ? tr("Odyssey · единый лимит категории") : tr("Инженеры · лимит у каждого материала свой")}</span>
      <strong className={shared && used > max ? "tp-error" : ""}>{valid && !groupBlock ? used : "—"} / {max}</strong>
    </div>
    {groupBlock && <SetupNote tone="warn">{blockText(groupBlock)}</SetupNote>}
    <div className="tp-scroll tp-materials" key={group}>
      {!visible.length && <div className="tp-empty">{tr("Ничего не найдено")}</div>}
      {visible.map(item => {
        const value = draft.materials.get(item.id) ?? String(item.count);
        const limit = shared ? Math.max(0, max - used + Number(value)) : item.max;
        const bad = !validAmount(value, item.count, item.max);
        const block = groupBlock ?? materialBlock(snapshot, item);
        return <div className="tp-item" key={item.id}>
          <label htmlFor={"tp-m-" + item.id} className={Number(value) !== item.count ? "tp-change" : ""}>{item.name}
            {block && !groupBlock && <span className="hint warn">{blockText(block)}</span>}</label>
          <div className={"input" + (bad ? " bad" : "")}><input id={"tp-m-" + item.id} inputMode="numeric" value={value} aria-invalid={bad} disabled={!!block}
            onChange={e => adjust(item.id, e.target.value)} /></div>
          <button type="button" className="btn ghost sm" title={tr("Максимум для этой позиции")} disabled={!Number.isFinite(limit) || !!block}
            onClick={() => adjust(item.id, String(limit))}>{tr("Макс.")} {Number.isFinite(limit) ? limit : "—"}</button>
        </div>;
      })}
    </div>
  </>;
}

function TestPilotNavigation({ snapshot, draft, edit, search }: PilotFields & { search: (query: string) => Promise<PilotSystem[]> }) {
  const [query, setQuery] = useState("");
  const [results, setResults] = useState<PilotSystem[] | null>(null);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");
  const nav = snapshot.navigation;
  // A pilot who may not move can still look up and unlock systems, and the other way round.
  const moveBlock = blockOf(snapshot, "navigation.move") ?? blockOf(snapshot, "navigation.places");
  const travelBlock = blockOf(snapshot, "navigation.travel"), unlockBlock = blockOf(snapshot, "navigation.unlock");
  const notes = [moveBlock ?? travelBlock, unlockBlock].filter(block => !!block);
  const find = async () => {
    if (pending) return;
    setPending(true); setError(""); setResults(null);
    try { setResults(await search(query.trim() || nav.systemName)); }
    catch (e) { setError(errText(e)); }
    finally { setPending(false); }
  };
  const toggle = (id: string, name: string) => {
    const unlock = new Map(draft.unlock);
    if (unlock.has(id)) unlock.delete(id); else unlock.set(id, name);
    edit({ unlock });
  };
  const current = draft.system;
  const known = useMemo(() => nav.systems.filter(s => !draft.unlock.has(s.id)), [nav.systems, draft.unlock]);
  // Weeks of exploration are thousands of rows: typing in the search field must not build them again.
  const knownRows = useMemo(() => known.map(s => <div className="tp-system" key={s.id}>
    <span>{s.name}</span><span className="hint">{s.permit ? tr("Пропуск") : tr("Изучена")}</span>
  </div>), [known]);
  // "Not docked" in the present system is the place as it is now (in space or on a planet), never a move.
  const stays = current.id === nav.systemId && !nav.docked;
  const space = { id: "", name: stays ? tr("Текущее место") : tr("В космосе") };
  return <>
    {notes.map(block => <SetupNote key={block.part} tone="warn">{blockText(block)}</SetupNote>)}
    <div className="tp-pair">
      <div className="field">
        <label htmlFor="tp-search">{tr("Найти систему")}</label>
        <div className="tp-search">
          <div className="input"><input id="tp-search" value={query} maxLength={96} placeholder={nav.systemName} disabled={pending}
            onChange={e => { setQuery(e.target.value); setResults(null); setError(""); }}
            onKeyDown={e => { if (e.key === "Enter") { e.preventDefault(); void find(); } }} /></div>
          <button className="btn secondary" onClick={() => void find()} disabled={pending}>{pending && <span className="spin" />}{tr("Найти")}</button>
        </div>
      </div>
      <div className="field">
        <label htmlFor="tp-station" className="ell">{current.name}</label>
        <PilotPicker id="tp-station" label={current.name} value={draft.stationId} disabled={!!moveBlock} onPick={stationId => edit({ stationId })}
          items={current.spaceAvailable === false && !stays ? current.stations : [space, ...current.stations]} />
      </div>
    </div>
    {!moveBlock && <div className="hint">{tr("Найдите систему, чтобы выбрать станцию. Сервер проверит размер посадочной площадки.")}</div>}
    <div className="tp-pair tp-charts">
      <div className="tp-chart">
        <div className="tp-caption">{tr("Результаты поиска")}</div>
        <div className="tp-scroll" aria-live="polite">
          {error && <div className="tp-empty tp-error">{error}</div>}
          {!pending && !error && !results?.length && <div className="tp-empty">{results ? tr("Ничего не найдено") : tr("Введите название или нажмите «Найти» для текущей системы.")}</div>}
          {results?.map(s => {
            const selected = s.id === current.id, active = draft.unlock.has(s.id);
            const permit = nav.systems.some(item => item.id === s.id && item.permit);
            return <div key={s.id} className="tp-system">
              <button className="tp-target" aria-pressed={selected} disabled={!!moveBlock || (!!travelBlock && s.id !== nav.systemId) || (s.spaceAvailable === false && !s.stations.length)}
                onClick={() => edit({ system: s, stationId: selected && s.stations.some(st => st.id === draft.stationId)
                  ? draft.stationId : s.spaceAvailable === false ? s.stations[0].id : "" })}>
                <Icon name="pin" size={14} /><span>{s.name}</span>
              </button>
              <button className="btn ghost sm" aria-pressed={active} disabled={permit || !!unlockBlock || (!active && draft.unlock.size >= 32)}
                onClick={() => toggle(s.id, s.name)}>{permit ? tr("Открыта") : active ? tr("Отменить") : tr("Открыть")}</button>
            </div>;
          })}
        </div>
      </div>
      <div className="tp-chart">
        <div className="tp-caption">{tr("Открытые системы")}<strong>{known.length + draft.unlock.size}</strong></div>
        <div className="tp-scroll">
          {[...draft.unlock].map(([id, name]) => <div key={id} className="tp-system tp-change"><span>{name}</span>
            <button className="ibtn" aria-label={tr("Отменить")} onClick={() => toggle(id, name)}><Icon name="close" size={14} /></button></div>)}
          {knownRows}
        </div>
      </div>
    </div>
    <div className="hint">{tr("Нажмите на название, чтобы переместить пилота. «Открыть» добавляет систему на карту и выдаёт пропуск, если он нужен.")}</div>
  </>;
}

/** The pilot editor (docs/v2/TEST-PILOT-EDITOR.md) of the installer's test pilot (`test`) or of any pilot whose server runs on this PC.
 *  `password` is the one typed for this profile, else null: then Rust supplies the Windows credential. */
function TestPilotEditor({ name, serverKey, password, test, locked, onClose, onSaved, onRejected }: {
  name: string; serverKey: string; password: string | null; test: boolean; locked: boolean;
  onClose: () => void; onSaved: () => Promise<void>; onRejected: () => void;
}) {
  const [snapshot, setSnapshot] = useState<PilotSnapshot>();
  const [draft, setDraft] = useState<PilotDraft>();
  const [tab, setTab] = useState<PilotTab>("pilot");
  const [error, setError] = useState("");
  const [discard, setDiscard] = useState(false);
  const [saving, setSaving] = useState(false);
  const savingRef = useRef(false);
  const [attempt, setAttempt] = useState(0);
  const box = useRef<HTMLElement>(null);
  // Latest values by reference: a changed password or callback must not read the save again and drop what was typed.
  const rejected = useRef(onRejected), secret = useRef(password);
  rejected.current = onRejected; secret.current = password;
  const call = useCallback(async (request: PilotRequest) => {
    const typed = secret.current;
    const result = await backend.testPilot(name, serverKey, typed, request);
    if (result.ok) return result;
    // Rust stops using a saved password the server refused; the sign-in card has to say so.
    if (result.status === 401 && typed === null && result.code !== "no_password") rejected.current();
    const issue = pilotIssue(result.code, result.status), text = result.message || result.error;
    // The sidecar says in the launcher's language why nothing answered. A refusal without a code of its own is the server's own sentence.
    if (issue) throw new Error(issue === "unreachable" && text ? text : pilotIssueText(issue));
    throw new Error(text ? tr("Сервер отклонил запрос: {0}", text) : tr("Сервер отклонил запрос."));
  }, [name, serverKey]);
  useEffect(() => {
    box.current?.focus();
    let active = true;
    setError("");
    call({ action: "read" }).then(s => {
      if (!active) return;
      if (!("version" in s) || !s.version) throw new Error(tr("Неверный ответ сервера."));
      setDraft(draftOf(s)); setSnapshot(s);
    }).catch(e => { if (active) setError(errText(e)); });
    return () => { active = false; };
  }, [call, attempt]);
  const patch = snapshot && draft ? pilotChanges(snapshot, draft) : null;
  const invalid = patch?.invalid;
  const edit = (changes: Partial<PilotDraft>) => { setDraft(d => d && ({ ...d, ...changes })); setError(""); };
  const close = () => { if (!savingRef.current) { if (patch?.dirty) setDiscard(true); else onClose(); } };
  const save = async () => {
    if (locked || !snapshot || !patch?.dirty || patch.invalid.size || savingRef.current) return;
    savingRef.current = true; setSaving(true); setError("");
    try {
      const result = await call({ action: "save", version: snapshot.version, changes: patch.changes });
      if (!("version" in result)) throw new Error(tr("Неверный ответ сервера."));
      await onSaved();
    } catch (e) { setError(errText(e)); }
    finally { savingRef.current = false; setSaving(false); }
  };
  const search = async (query: string) => {
    const result = await call({ action: "search", query });
    if (!("results" in result)) throw new Error(tr("Неверный ответ сервера."));
    return result.results;
  };
  const sharedError = (["goods", "assets", "data"] as const).find(group => invalid?.has(group));
  const issue = locked ? tr("Доступно после выхода из игры") : error
    || (invalid?.has("name") ? tr("Имя должно содержать от 3 до 32 символов, начинаться и заканчиваться буквой или цифрой. Допустимы одиночные пробелы и . _ ' -")
    : invalid?.has("money") ? tr("Проверьте суммы на вкладке «Пилот». Нужны целые числа в указанных пределах.")
    : invalid?.has("materials") ? tr("Проверьте количество материалов. Нужны целые числа от нуля до лимита.")
    : invalid?.has("limit") ? tr("За раз можно изменить до 512 материалов.")
    : sharedError ? tr("Превышен лимит категории «{0}».", pilotGroupLabels()[sharedError])
    : invalid?.has("navigation") ? tr("Проверьте корабль и место на вкладке «Навигация».") : "");
  const fields = snapshot && draft && { snapshot, draft, edit };
  return <>
    <Modal onClose={close} labelledBy="tp-title">
      <section className="sheet tp-sheet" ref={box} tabIndex={-1}>
        <header className="sheet-head">
          <div className="grow"><h3 id="tp-title">{test ? tr("Тест режим") : tr("Редактор пилота")}</h3><div className="sub">{snapshot?.name ?? name}</div></div>
          <Segmented<PilotTab> label={tr("Раздел")} value={tab} onChange={setTab}
            options={[{ value: "pilot", label: tr("Пилот") }, { value: "materials", label: tr("Материалы") }, { value: "navigation", label: tr("Навигация") }]} />
          <button className="ibtn" disabled={saving} onClick={close} aria-label={tr("Закрыть")}><Icon name="close" /></button>
        </header>
        <fieldset className="tp-body" disabled={locked || saving}>
          {fields ? tab === "pilot" ? <TestPilotDetails {...fields} test={test} /> : tab === "materials" ? <TestPilotMaterials {...fields} />
            : <TestPilotNavigation {...fields} search={search} />
            : <div className="tp-empty">{error ? <button className="btn secondary" onClick={() => setAttempt(n => n + 1)}>{tr("Повторить")}</button> : <span className="spin" />}</div>}
        </fieldset>
        {issue && <div className="tp-issue"><SetupNote tone="bad">{issue}</SetupNote></div>}
        <footer className="sheet-foot">
          <span className="note">{test ? tr("Перед сохранением сервер создаст резервную копию.")
            : tr("Вы меняете настоящее сохранение. Перед каждой записью сервер делает его копию.")}</span>
          <button className="btn secondary" disabled={saving} onClick={close}>{tr("Отмена")}</button>
          <button className="btn primary" disabled={locked || !patch?.dirty || !!invalid?.size || saving} onClick={() => void save()}>
            {saving && <span className="spin" />}{tr("Сохранить")}
          </button>
        </footer>
      </section>
    </Modal>
    {discard && <ConfirmDialog icon="alert" title={tr("Отменить изменения?")} body={tr("Несохранённые изменения пилота будут потеряны.")}
      hint="" confirmLabel={tr("Не сохранять")} onCancel={() => setDiscard(false)} onConfirm={async () => onClose()} />}
  </>;
}

/** Rust asked before closing: the game is running. Every way out of the popup answers Rust (Esc / scrim = cancel). */
function CloseConfirm({ onAnswer }: { onAnswer: (action: CloseAction) => void }) {
  const boxRef = useRef<HTMLDivElement>(null);
  useEffect(() => { boxRef.current?.focus(); }, []);
  return (
    <Modal onClose={() => onAnswer("cancel")} labelledBy="cc-title">
      <div className="sheet confirm wide" data-semantic="danger" ref={boxRef} tabIndex={-1} style={{ outline: "none" }}>
        <div className="ci"><Icon name="power" size={20} /></div>
        <h3 id="cc-title">{tr("Игра запущена")}</h3>
        <p>{tr("Закрыть лаунчер и")} <span className="hl">{tr("остановить игру")}</span>?</p>
        <p className="muted">{tr("Остановка штатная: загрузчик закроет игру и сессию. «Свернуть в трей» оставит игру работать, лаунчер будет рядом с часами.")}</p>
        <div className="acts">
          <button className="btn secondary lg" onClick={() => onAnswer("cancel")}>{tr("Отмена")}</button>
          <button className="btn secondary lg" onClick={() => onAnswer("tray")}><Icon name="tray" size={16} />{tr("Свернуть в трей")}</button>
          <button className="btn danger lg" onClick={() => onAnswer("stop")}><StopGlyph size={14} />{tr("Остановить и закрыть")}</button>
        </div>
      </div>
    </Modal>
  );
}

//#endregion

//#region §19b — Registration wizard (MP-10 self-registration; contract: Launcher.Core RemoteRegistration.cs)
// The password lives only in this component's state: it goes to the Rust `register` command and is dropped on success
// and when the wizard closes (unmount). Server texts (ship / start names, reasons, errors) are shown as given.

type WizStep = 1 | 2 | 3 | 4 | 5;
type WizField = "address" | "pin" | "invite" | "email" | "password" | "password2" | "name" | "gender" | "ship" | "start";
type WizPhase = "probe" | "options" | "register";

const WIZ_STEPS = (): { n: WizStep; title: string }[] => [
  { n: 1, title: tr("Сервер") }, { n: 2, title: tr("Аккаунт") }, { n: 3, title: tr("Командир") }, { n: 4, title: tr("Старт") }, { n: 5, title: tr("Проверка") },
];
const FIELD_STEP: Record<WizField, WizStep> = { address: 1, pin: 1, invite: 1, email: 2, password: 2, password2: 2, name: 3, gender: 3, ship: 4, start: 4 };
const STEP_FIELDS: Record<WizStep, WizField[]> = { 1: ["address", "pin", "invite"], 2: ["email", "password", "password2"], 3: ["name", "gender"], 4: ["ship", "start"], 5: [] };
/** Launcher.Core RemoteRegistration.Validate / Open message prefixes → the field (and so the step) they are about. */
const MESSAGE_FIELDS: [RegExp, WizField][] = [
  [/^Адрес сервера/, "address"], [/^Введите код приглашения/, "invite"], [/^Введите почту/, "email"], [/^Пароль/, "password"],
  [/^Имя командира/, "name"], [/^Выберите пол/, "gender"], [/^Выберите доступный стартовый корабль/, "ship"], [/^Выберите доступную стартовую/, "start"],
];
const MAX_EMAIL = 254;
const MAX_INVITE = 128;

interface WizBanner { tone: "bad" | "warn"; title: string; text: string; retry: WizPhase | null; until: number | null }
interface WizDone { commanderName: string; profileName: string; passwordSaved: boolean }
interface WizState {
  step: WizStep; reached: WizStep;
  address: string; pasted: string; probe: ProbeResult | null; pinOk: boolean;
  options: RegistrationOptions | null; optKey: string;
  invite: string; email: string; password: string; password2: string; name: string; gender: string; shipId: string; startId: string;
  remember: boolean;
  tried: Partial<Record<WizStep, boolean>>; touched: Partial<Record<WizField, boolean>>; server: Partial<Record<WizField, string>>;
  banner: WizBanner | null; closed: string | null; busy: WizPhase | null; done: WizDone | null; discard: boolean;
}

function normPin(p: string): string { return p.replace(/[\s:]/g, "").toLowerCase(); }
const HEX64 = /^[0-9a-f]{64}$/;
function genderLabel(g: string): string { return g === "M" ? tr("Мужской") : g === "F" ? tr("Женский") : g; }
/** Server text minus a first sentence that only repeats the heading above it (the rest is shown as given). */
function dropLead(text: string, lead: string): string {
  return text.startsWith(lead) ? text.slice(lead.length).replace(/^[.…!]?\s*/, "") || text : text;
}
function pinGroups(pin: string): string[] { return pin.toUpperCase().match(/.{1,4}/g) ?? []; }
/** The server's pattern is .NET syntax (\p{L}); JS needs the "u" flag. A pattern JS cannot compile is skipped: the server re-checks. */
function nameMatches(name: string, pattern: string): boolean {
  try { return new RegExp(pattern, "u").test(name); } catch { return true; }
}

/** The pin the next call will use: a valid pasted pin (must equal the probed one when both exist), else a confirmed probed pin. */
function wizPin(s: WizState): string | null {
  const pasted = normPin(s.pasted);
  if (HEX64.test(pasted)) return s.probe && s.probe.pin !== pasted ? null : pasted;
  return s.probe && s.pinOk ? s.probe.pin : null;
}
function wizAddress(s: WizState): string { return s.probe?.address ?? s.address.trim(); }
function wizOptions(s: WizState): RegistrationOptions | null {
  const pin = wizPin(s);
  return s.options && pin && s.optKey === `${wizAddress(s)}\n${pin}` ? s.options : null;
}
function firstAvailable(list: Choice[], current: string): string {
  return list.find(c => c.id === current && c.available)?.id ?? list.find(c => c.available)?.id ?? "";
}

function wizErrors(s: WizState): Partial<Record<WizField, string>> {
  const e: Partial<Record<WizField, string>> = {};
  const o = wizOptions(s);
  const a = s.address.trim();
  if (!a) e.address = tr("Введите адрес сервера");
  else if (!/^https:\/\//i.test(a)) e.address = tr("Адрес должен начинаться с https://");
  else { try { new URL(a); } catch { e.address = tr("Адрес не распознан"); } }
  const pasted = normPin(s.pasted);
  if (pasted && !HEX64.test(pasted)) e.pin = tr("Нужно 64 шестнадцатеричных символа, сейчас {0}", pasted.length);
  else if (HEX64.test(pasted) && s.probe && s.probe.pin !== pasted) e.pin = tr("Не совпадает с отпечатком, который прислал сервер. Не продолжайте — спросите владельца сервера.");
  else if (!wizPin(s)) e.pin = s.probe ? tr("Сверьте отпечаток с владельцем и отметьте «Отпечаток совпадает»") : tr("Узнайте отпечаток у сервера или вставьте его от владельца");
  if (o?.inviteRequired) {
    const inv = s.invite.trim();
    if (!inv) e.invite = tr("Введите код приглашения от владельца сервера");
    else if (inv.length > MAX_INVITE) e.invite = tr("Код не длиннее {0} символов", MAX_INVITE);
  }
  const minPw = Math.max(1, o?.passwordMinLength ?? 8), maxPw = Math.min(o?.passwordMaxLength ?? 256, 1024);
  const m = s.email.trim();
  if (!m) e.email = tr("Введите почту");
  else if (m.length > MAX_EMAIL || !/^[^\s@]+@[^\s@]+$/.test(m)) e.email = tr("Введите почту вида pilot@example.org");
  if (!s.password) e.password = tr("Придумайте пароль");
  else if (s.password.length < minPw) e.password = tr("Слишком короткий пароль: нужно не меньше {0} {1}, сейчас {2}", minPw, plural(minPw, tr("символа"), tr("символов"), tr("символов")), s.password.length);
  else if (s.password.length > maxPw) e.password = tr("Пароль не длиннее {0} символов", maxPw);
  if (!s.password2) e.password2 = tr("Повторите пароль");
  else if (s.password2 !== s.password) e.password2 = tr("Пароли не совпадают");
  const name = s.name.trim();
  const minN = Math.max(1, o?.nameMinLength ?? 3), maxN = Math.min(o?.nameMaxLength ?? 32, 128);
  if (!name) e.name = tr("Введите имя командира");
  else if (name.length < minN || name.length > maxN) e.name = tr("Имя командира: от {0} до {1} символов", minN, maxN);
  else if (o?.namePattern && !nameMatches(name, o.namePattern)) e.name = tr("Можно буквы, цифры, пробел и . _ ' -; первая и последняя — буква или цифра");
  if (o && !o.genders.includes(s.gender)) e.gender = tr("Выберите пол командира");
  if (o && !o.ships.some(c => c.id === s.shipId && c.available)) e.ship = tr("Выберите доступный корабль");
  if (o && !o.starts.some(c => c.id === s.startId && c.available)) e.start = tr("Выберите доступное место старта");
  return e;
}

/** Puts a failed call's result where the player can fix it (spec: codes from RegisterResult / the sidecar's error body). */
function routeWizError(x: WizState, code: string, message: string, retryAfter: number | null, phase: WizPhase): WizState {
  const base: WizState = { ...x, busy: null, banner: null };
  const at = (f: WizField, text: string, extra: Partial<WizState> = {}): WizState =>
    ({ ...base, ...extra, step: FIELD_STEP[f], server: { ...x.server, [f]: text } });
  const msg = message || tr("Неизвестная ошибка");
  switch (code) {
    case "inviteRejected": return at("invite", tr("Код приглашения неверный или уже использован"));
    case "duplicateEmail": return at("email", tr("Эта почта уже зарегистрирована"));
    case "duplicateName": return at("name", tr("Это имя командира уже занято"));
    case "duplicate": return at("email", msg);
    case "pinMismatch": return at("pin", msg, { options: null, optKey: "", pinOk: false, reached: 1 });
    case "closed": return { ...base, closed: msg };
    case "unreachable":
      return { ...base, banner: { tone: "bad", title: tr("Сервер недоступен"), text: dropLead(msg, tr("Сервер недоступен")), retry: phase, until: null } };
    case "rateLimited":
      return { ...base, banner: { tone: "warn", title: tr("Слишком много попыток"), text: msg, retry: phase, until: retryAfter !== null ? Date.now() + Math.max(1, retryAfter) * 1000 : null } };
    case "invalidInput":
    case "rejected": {
      const f = MESSAGE_FIELDS.find(([re]) => re.test(msg))?.[1];
      if (f) return at(f, msg);
      break;
    }
    default: break;
  }
  return { ...base, banner: { tone: "bad", title: phase === "register" ? tr("Регистрация не удалась") : tr("Не удалось подключиться"), text: msg, retry: phase === "register" ? null : phase, until: null } };
}

function wizInit(template: ProfileView | null, prefill: { address: string; pin: string } | null = null): WizState {
  const r = template?.remote ? template.profile.remoteSolo : null;
  return {
    step: 1, reached: 1,
    address: prefill?.address ?? r?.address ?? "", pasted: prefill?.pin ?? r?.certificateSha256 ?? "", probe: null, pinOk: false, options: null, optKey: "",
    invite: "", email: "", password: "", password2: "", name: "", gender: "", shipId: "", startId: "", remember: false,
    tried: {}, touched: {}, server: {}, banner: null, closed: null, busy: null, done: null, discard: false,
  };
}

/** Only ask a saved HTTPS endpoint for its registration options, using its existing certificate pin. */
function savedRegistrationServer(s: WizState): boolean {
  if (!HEX64.test(normPin(s.pasted)) || !/^https:\/\//i.test(s.address.trim())) return false;
  try {
    const url = new URL(s.address.trim());
    return !url.username && !url.password && !url.search && !url.hash;
  } catch { return false; }
}

/** Forced screens for ?demo=wizard… (placeholder data only). */
function wizDemo(kind: WizardDemo): WizState {
  const s = wizInit(null);
  const o = structuredClone(DEMO_OPTIONS);
  const connected: WizState = {
    ...s, address: DEMO_ADDR, probe: { address: DEMO_ADDR, pin: DEMO_REG_PIN }, pinOk: true, options: o, optKey: `${DEMO_ADDR}\n${DEMO_REG_PIN}`,
    invite: "EDO-7Q4K-2M9X", gender: "F", shipId: "sidewinder", startId: "deciat-garay",
  };
  const account: WizState = { ...connected, email: "nova@example.invalid", password: "correct-horse-7", password2: "correct-horse-7" };
  const cmdr: WizState = { ...account, name: "Nova Vey" };
  switch (kind) {
    case "wizard1": return connected;
    case "wizard2": return { ...account, step: 2, reached: 2 };
    case "wizard3": return { ...cmdr, step: 3, reached: 3 };
    case "wizard4": return { ...cmdr, step: 4, reached: 4 };
    case "wizard5": return { ...cmdr, step: 5, reached: 5 };
    case "wizard-done": return { ...cmdr, step: 5, reached: 5, password: "", password2: "",
      done: { commanderName: "Nova Vey", profileName: "Nova Vey (edo.example.invalid)", passwordSaved: true } };
    case "wizard-err-invite": return routeWizError({ ...cmdr, invite: "bad", step: 5, reached: 5 }, "inviteRejected", tr("Неверный код приглашения."), null, "register");
    case "wizard-err-email": return routeWizError({ ...cmdr, email: "taken@example.invalid", step: 5, reached: 5 }, "duplicateEmail", "", null, "register");
    case "wizard-err-name": return routeWizError({ ...cmdr, name: "Taken", step: 5, reached: 5 }, "duplicateName", "", null, "register");
    case "wizard-err-offline": return routeWizError({ ...s, address: "https://offline.example.invalid:48081" }, "unreachable", tr("Сервер недоступен. Проверьте адрес и сеть."), null, "probe");
    case "wizard-err-weak": return { ...connected, step: 2, reached: 2, email: "nova@example.invalid", password: "short", password2: "short", tried: { 2: true } };
    case "wizard-closed": return { ...s, address: "https://closed.example.invalid:48081/game/", pasted: DEMO_REG_PIN,
      closed: tr("Регистрация на этом сервере закрыта. Попросите владельца сервера открыть её.") };
  }
}

function WizInput({ id, label, value, onChange, onBlur, error, hint, type = "text", mono, placeholder, after, inputRef, aside }: {
  id: string; label: ReactNode; value: string; onChange: (v: string) => void; onBlur?: () => void; error?: string; hint?: ReactNode;
  type?: string; mono?: boolean; placeholder?: string; after?: ReactNode; inputRef?: RefObject<HTMLInputElement | null>; aside?: ReactNode;
}) {
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <div className="inline-row">
        <div className={`input${error ? " bad" : ""}`}>
          <input id={id} ref={inputRef} className={mono ? "mono" : undefined} type={type} value={value} placeholder={placeholder}
            spellCheck={false} autoComplete="off" onChange={e => onChange(e.target.value)} onBlur={onBlur}
            aria-invalid={error ? true : undefined} aria-describedby={error || hint ? `${id}-h` : undefined} />
          {after}
        </div>
        {aside}
      </div>
      {(error || hint) && <div id={`${id}-h`} className={`hint${error ? " bad" : ""}`}>{error ?? hint}</div>}
    </div>
  );
}

function ChoiceCards({ label, list, value, onChange, error }: { label: string; list: Choice[]; value: string; onChange: (id: string) => void; error?: string }) {
  return (
    <div className="field">
      <span className="flabel">{label}</span>
      <div className="choices" role="radiogroup" aria-label={label}>
        {list.map(c => {
          const on = c.id === value;
          return (
            <button key={c.id} type="button" role="radio" aria-checked={on} className="choice" disabled={!c.available}
              title={c.displayName} onClick={() => onChange(c.id)}>
              <span className="ctop">
                <span className="cn">{c.detail ?? c.displayName}</span>
                {c.available ? <span className="radio" aria-hidden="true" /> : <span className="badge warn">{tr("недоступно")}</span>}
              </span>
              {c.detail && <span className="cd">{c.displayName}</span>}
              {!c.available && c.reason && <span className="why">{c.reason}</span>}
            </button>
          );
        })}
      </div>
      {error && <div className="hint bad">{error}</div>}
    </div>
  );
}

/** `prefill`: the server chosen in the setup checklist (address and pin), used instead of the selected profile's. */
function RegisterWizard({ template, prefill, forced, frozen, onClose, openRegistration }: {
  openRegistration?: () => Promise<AdminReply>;
  template: ProfileView | null; prefill?: { address: string; pin: string } | null; forced: WizardDemo | null; frozen: boolean; onClose: (done: WizDone | null) => void;
}) {
  const [s, setS] = useState<WizState>(() => forced ? wizDemo(forced) : wizInit(template, prefill ?? null));
  const start = useRef({ address: s.address, pasted: s.pasted });
  const checkSavedServer = useRef(!forced && savedRegistrationServer(s));
  const [showPw, setShowPw] = useState(false);
  const bodyRef = useRef<HTMLDivElement>(null);
  const counting = !!s.banner?.until && !frozen;
  const now = useNow(counting);
  const waitLeft = s.banner?.until ? Math.max(0, Math.ceil((s.banner.until - (counting ? now : Date.now())) / 1000)) : 0;

  const errors = wizErrors(s);
  const o = wizOptions(s);
  const pin = wizPin(s);
  const pasted = normPin(s.pasted);
  const pastedMatchesProbe = !!s.probe && HEX64.test(pasted) && pasted === s.probe.pin;
  const err = (f: WizField): string | undefined => s.server[f] ?? ((s.tried[FIELD_STEP[f]] || s.touched[f]) ? errors[f] : undefined);
  const touch = (f: WizField) => () => setS(x => ({ ...x, touched: { ...x.touched, [f]: true } }));
  const dirty = !!(s.email || s.password || s.password2 || s.name || s.invite) || s.address !== start.current.address || s.pasted !== start.current.pasted;

  /** Never carry account details, an invitation or confirmed trust across a server change. */
  const edit = (f: WizField, patch: Partial<WizState>) => setS(x => {
    if (f === "address") return { ...wizInit(null), ...patch };
    if (f === "pin") return { ...wizInit(null), address: x.address, probe: x.probe, ...patch };
    return { ...x, ...patch, server: { ...x.server, [f]: undefined } };
  });

  // Focus: the field with an error, else the first input of the step.
  useEffect(() => {
    const body = bodyRef.current;
    if (!body) return;
    const el = body.querySelector<HTMLElement>('[aria-invalid="true"]') ?? body.querySelector<HTMLElement>("input:not([disabled])");
    el?.focus({ preventScroll: true });
  }, [s.step, s.done, s.closed, s.busy]);

  const probe = async () => {
    if (errors.address) { setS(x => ({ ...x, touched: { ...x.touched, address: true } })); return; }
    setS(x => ({ ...x, busy: "probe", banner: null, server: { ...x.server, address: undefined, pin: undefined } }));
    try {
      const r = await backend.registerProbe(s.address.trim());
      setS(x => ({ ...x, busy: null, probe: { address: r.address, pin: normPin(r.pin) }, address: r.address, pinOk: false, options: null, optKey: "", reached: 1 }));
    } catch (e) {
      setS(x => routeWizError(x, e instanceof ApiError && e.code ? e.code : "unreachable", errText(e), e instanceof ApiError ? e.retryAfter : null, "probe"));
    }
  };

  const address = wizAddress(s);
  const connect = useCallback(async () => {
    const p = pin;
    if (!p) return;
    setS(x => ({ ...x, busy: "options", banner: null }));
    try {
      const opts = await backend.registerOptions(address, p);
      setS(x => {
        const n: WizState = { ...x, busy: null, options: opts, optKey: `${address}\n${p}` };
        if (opts.mode === "off") return { ...n, closed: tr("Регистрация на этом сервере закрыта. Попросите владельца сервера открыть её.") };
        const filled: WizState = {
          ...n,
          gender: opts.genders.includes(x.gender) ? x.gender : opts.genders[0] ?? "",
          shipId: firstAvailable(opts.ships, x.shipId), startId: firstAvailable(opts.starts, x.startId),
        };
        // With an invite the player stays on this step to type it; otherwise straight on.
        return opts.inviteRequired ? filled : { ...filled, step: 2, reached: 2 };
      });
    } catch (e) {
      setS(x => routeWizError(x, e instanceof ApiError && e.code ? e.code : "unreachable", errText(e), e instanceof ApiError ? e.retryAfter : null, "options"));
    }
  }, [address, pin]);

  // Run once per explicit opening, including under StrictMode. Editing the form never connects automatically.
  useEffect(() => {
    if (!checkSavedServer.current) return;
    checkSavedServer.current = false;
    void connect();
  }, [connect]);

  const submit = async () => {
    const p = wizPin(s);
    if (!o || !p) { setS(x => ({ ...x, step: 1, tried: { ...x.tried, 1: true } })); return; }
    setS(x => ({ ...x, busy: "register", banner: null }));
    const r = await backend.register({
      address: wizAddress(s), pin: p, email: s.email.trim(), password: s.password, commanderName: s.name.trim(), gender: s.gender,
      startId: s.startId, shipId: s.shipId, inviteCode: o.inviteRequired ? s.invite.trim() : null, remember: s.remember,
      templateName: template?.name ?? null,
    });
    if (r.ok) {
      setShowPw(false);
      setS(x => ({ ...x, busy: null, password: "", password2: "",
        done: { commanderName: r.commanderName, profileName: r.profile.name, passwordSaved: r.passwordSaved } }));
    } else {
      setS(x => r.code === "closed" ? { ...x, busy: null, closed: r.error } : routeWizError(x, r.code, r.error, r.retryAfter, "register"));
    }
  };

  const goto = (step: WizStep) => {
    if (step === 1) setShowPw(false);
    setS(x => ({ ...x, step, banner: x.banner?.retry === "register" ? null : x.banner }));
  };

  const next = () => {
    if (s.busy || waitLeft > 0) return;
    const bad = STEP_FIELDS[s.step].filter(f => errors[f] || s.server[f]);
    if (s.step === 1) {
      if (errors.address || errors.pin) { setS(x => ({ ...x, tried: { ...x.tried, 1: true } })); return; }
      if (!o) { void connect(); return; }
    }
    if (s.step === 5) { void submit(); return; }
    if (bad.length > 0) { setS(x => ({ ...x, tried: { ...x.tried, [x.step]: true } })); return; }
    const n = (s.step + 1) as WizStep;
    setS(x => ({ ...x, step: n, reached: Math.max(x.reached, n) as WizStep, banner: null }));
  };

  const retry = () => {
    const phase = s.banner?.retry;
    if (phase === "probe") void probe();
    else if (phase === "options") void connect();
    else if (phase === "register") void submit();
  };

  const requestClose = () => {
    if (s.busy === "register") return; // the reply decides whether an account exists
    if (s.done) { onClose(s.done); return; }
    if (s.discard) { setS(x => ({ ...x, discard: false })); return; }
    if (dirty && !s.closed) setS(x => ({ ...x, discard: true }));
    else onClose(null);
  };

  const host = hostOf(wizAddress(s)).replace(/:\d+$/, "");
  const ship = o?.ships.find(c => c.id === s.shipId);
  const startPlace = o?.starts.find(c => c.id === s.startId);
  const tplProfile = template?.profile ?? null;
  // Never offer to change a different server from the one that actually refused registration.
  const selectedRemote = tplProfile?.remoteSolo;
  const canOpen = openRegistration && selectedRemote && pin && normPin(selectedRemote.certificateSha256) === pin
    && selectedRemote.address.trim().replace(/\/$/, "") === wizAddress(s).replace(/\/$/, "");
  const enableRegistration = async () => {
    if (!canOpen || !openRegistration || s.busy) return;
    setS(x => ({ ...x, busy: "register" }));
    try {
      if (!registrationState(await openRegistration())) throw new Error(tr("Регистрация на этом сервере закрыта"));
      setS(x => ({ ...x, closed: null, step: 1, reached: 1 }));
      await connect();
    } catch (e) {
      setS(x => ({ ...x, busy: null }));
      toast.error(errText(e));
    }
  };

  const banner = s.banner && (
    <div className={`banner${s.banner.tone === "warn" ? " warn" : ""}`} role="alert">
      <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
      <div className="grow" style={{ minWidth: 0 }}>
        <div className="bt">{s.banner.title}</div>
        <div className="bd sel-text">{s.banner.until ? (waitLeft > 0 ? tr("Повторить можно через {0} с.", waitLeft) : tr("Можно повторить.")) : s.banner.text}</div>
      </div>
      {s.banner.retry && (
        <button type="button" className="btn secondary sm" onClick={retry} disabled={!!s.busy || waitLeft > 0}>
          <Icon name="refresh" size={14} stroke={2.2} />{tr("Повторить")}
        </button>
      )}
    </div>
  );

  const pwToggle = (
    <button type="button" className="ibtn" onClick={() => setShowPw(v => !v)} aria-label={showPw ? tr("Скрыть пароль") : tr("Показать пароль")} title={showPw ? tr("Скрыть") : tr("Показать")}>
      <Icon name={showPw ? "eyeOff" : "eye"} size={16} />
    </button>
  );

  let body: ReactNode;
  if (s.step === 1) {
    body = (
      <>
        {banner}
        <WizInput id="rg-address" label={tr("Адрес сервера")} value={s.address} onChange={v => edit("address", { address: v })} onBlur={touch("address")}
          placeholder={tr("https://сервер:48081")} error={err("address")}
          hint={tr("Адрес даёт владелец сервера. Путь /game/ лаунчер добавит сам.")}
          aside={
            <button type="button" className={`btn secondary lg${s.busy === "probe" ? " busy" : ""}`} onClick={() => void probe()} disabled={!!s.busy}>
              {s.busy === "probe" ? <span className="spin" /> : <Icon name="shield" size={16} />}
              {s.busy === "probe" ? tr("Подключаемся…") : tr("Узнать отпечаток")}
            </button>
          } />
        {s.probe && (
          <div className="pinbox">
            <div className="micro">{tr("Отпечаток сертификата сервера · SHA-256")}</div>
            <div className="pin-grid sel-text" aria-label={tr("Отпечаток сертификата")}>{pinGroups(s.probe.pin).map((g, i) => <span key={i}>{g}</span>)}</div>
            {pastedMatchesProbe ? (
              <div className="okline"><Icon name="check" size={14} stroke={3} />{tr("Совпадает с отпечатком от владельца ниже")}</div>
            ) : (
              <>
                <div className="warnline"><Icon name="alert" size={14} stroke={3} />{tr("Сверьте отпечаток с владельцем сервера: все 64 знака должны совпасть.")}</div>
                <button type="button" role="checkbox" aria-checked={s.pinOk} className="check-row" disabled={!!s.busy}
                  onClick={() => setS(x => ({ ...x, pinOk: !x.pinOk, options: null, optKey: "", reached: 1, server: { ...x.server, pin: undefined } }))}>
                  <span className="cbox">{s.pinOk && <Icon name="check" size={13} stroke={3.2} />}</span>
                  {tr("Отпечаток совпадает")}
                </button>
              </>
            )}
          </div>
        )}
        <WizInput id="rg-pin" mono value={s.pasted} onChange={v => edit("pin", { pasted: v })} onBlur={touch("pin")}
          label={<span>{s.probe ? tr("Или вставьте отпечаток от владельца") : tr("Отпечаток от владельца")} <span className="opt">{tr("· если он у вас есть")}</span></span>}
          placeholder={tr("64 символа 0–9, A–F; пробелы и двоеточия можно")} error={err("pin")}
          hint={pin && HEX64.test(pasted) ? tr("Лаунчер подключится, только если сертификат сервера совпадёт с этим отпечатком.") : undefined} />
        {o && (
          <div className="srvinfo">
            <span className="badge ok"><Icon name="check" size={11} stroke={3} />{tr("Подключено")}</span>
            <span className="dim">{o.mode === "invite" ? tr("Регистрация по приглашению") : tr("Регистрация открыта")}
              {o.startingCredits !== null && <> · {fmtCredits(o.startingCredits)} {tr("на старте")}</>}</span>
          </div>
        )}
        {o?.inviteRequired && (
          <WizInput id="rg-invite" label={tr("Код приглашения")} value={s.invite} onChange={v => edit("invite", { invite: v })} onBlur={touch("invite")}
            mono placeholder={tr("Код от владельца сервера")} error={err("invite")} hint={tr("Один код — одна регистрация.")} />
        )}
      </>
    );
  } else if (s.step === 2) {
    const min = o?.passwordMinLength ?? 8, max = o?.passwordMaxLength ?? 256;
    body = (
      <>
        {banner}
        <div className="srvinfo">
          <span className="badge ok"><Icon name="check" size={11} stroke={3} />{tr("Подключено")}</span>
          <span className="mono ell" title={address}>{hostOf(address)}</span>
          <button type="button" className="btn link" onClick={() => goto(1)}>{tr("Другой сервер")}</button>
        </div>
        <WizInput id="rg-email" label={tr("Почта")} type="email" value={s.email} onChange={v => edit("email", { email: v })} onBlur={touch("email")}
          placeholder="pilot@example.org" error={err("email")} hint={tr("Это логин на сервере. Письма никто не шлёт.")} />
        <div className="two">
          <WizInput id="rg-pw" label={tr("Пароль")} type={showPw ? "text" : "password"} value={s.password} onChange={v => edit("password", { password: v })}
            onBlur={touch("password")} error={err("password")} hint={tr("От {0} до {1} символов", min, max)} after={pwToggle} />
          <WizInput id="rg-pw2" label={tr("Повторите пароль")} type={showPw ? "text" : "password"} value={s.password2} onChange={v => edit("password2", { password2: v })}
            onBlur={touch("password2")} error={err("password2")} />
        </div>
        <div className="hint">{tr("Пароль уходит только на этот сервер. Лаунчер сохранит его, только если вы попросите на последнем шаге.")}</div>
      </>
    );
  } else if (s.step === 3) {
    const min = o?.nameMinLength ?? 3, max = o?.nameMaxLength ?? 32;
    body = (
      <>
        {banner}
        <WizInput id="rg-name" label={tr("Имя командира")} value={s.name} onChange={v => edit("name", { name: v })} onBlur={touch("name")}
          placeholder={tr("Например, Nova Vey")} error={err("name")}
          hint={<>{tr("От")} {min} {tr("до")} {max} {tr("символов")}{o?.namePattern ? tr(": буквы, цифры, пробел и . _ ' -; первая и последняя — буква или цифра") : ""}{tr(". Имя видят другие игроки.")}</>} />
        <div className="field">
          <span className="flabel">{tr("Пол")}</span>
          <Segmented<string> label={tr("Пол командира")} value={s.gender} onChange={v => edit("gender", { gender: v })}
            options={(o?.genders ?? []).map(g => ({ value: g, label: genderLabel(g) }))} />
          {err("gender") && <div className="hint bad">{err("gender")}</div>}
        </div>
      </>
    );
  } else if (s.step === 4) {
    body = (
      <>
        {banner}
        <ChoiceCards label={tr("Стартовый корабль")} list={o?.ships ?? []} value={s.shipId} onChange={id => edit("ship", { shipId: id })} error={err("ship")} />
        <ChoiceCards label={tr("Где начать")} list={o?.starts ?? []} value={s.startId} onChange={id => edit("start", { startId: id })} error={err("start")} />
        {o?.startingCredits !== null && o?.startingCredits !== undefined && (
          <div className="srvinfo"><Icon name="coins" size={15} /><span>{tr("На счёте при старте:")} <b>{fmtCredits(o.startingCredits)}</b></span></div>
        )}
      </>
    );
  } else {
    body = (
      <>
        {banner}
        <div className="card wsum">
          <dl className="kv" style={{ margin: 0 }}>
            <dt>{tr("Сервер")}</dt><dd className="mono" title={wizAddress(s)}>{hostOf(wizAddress(s))}</dd>
            <dt>{tr("Отпечаток")}</dt><dd className="mono" title={pin ?? ""}>{shortPin(pin ?? "")}</dd>
            {o?.inviteRequired && <><dt>{tr("Приглашение")}</dt><dd className="mono">{s.invite.trim()}</dd></>}
            <dt>{tr("Почта")}</dt><dd title={s.email}>{s.email.trim()}</dd>
            <dt>{tr("Пароль")}</dt><dd>•••••••• <span className="dim" style={{ fontWeight: 400 }}>{tr("· не показан")}</span></dd>
            <dt>{tr("Командир")}</dt><dd title={s.name}>{s.name.trim()} <span className="dim" style={{ fontWeight: 400 }}>· {genderLabel(s.gender).toLowerCase()}</span></dd>
            <dt>{tr("Корабль")}</dt><dd>{ship?.displayName ?? "—"}</dd>
            <dt>{tr("Старт")}</dt><dd title={startPlace?.displayName}>{startPlace ? startPlace.detail ?? startPlace.displayName : "—"}</dd>
            {o?.startingCredits !== null && o?.startingCredits !== undefined && <><dt>{tr("На счёте")}</dt><dd>{fmtCredits(o.startingCredits)}</dd></>}
          </dl>
        </div>
        <div className="card wsum">
          <dl className="kv" style={{ margin: 0 }}>
            <dt>{tr("Профиль")}</dt><dd title={`${s.name.trim()} (${host})`}>{s.name.trim()} ({host})</dd>
            {template?.remote && tplProfile ? (
              <>
                <dt>{tr("Сборка")}</dt><dd title={tplProfile.buildDirectory}><span className="mono" style={{ fontWeight: 400 }}>{shortPath(tplProfile.buildDirectory)}</span> <span className="dim" style={{ fontWeight: 400 }}>{tr("· как в «")}{template!.name}»</span></dd>
                <dt>{tr("Игра")}</dt><dd className="mono" title={tplProfile.gameExecutable}>{shortPath(tplProfile.gameExecutable, 3)}</dd>
              </>
            ) : (
              <><dt>{tr("Сборка")}</dt><dd>{tr("Папка по умолчанию")} <span className="dim" style={{ fontWeight: 400 }}>{tr("· поменяете потом в профиле")}</span></dd></>
            )}
          </dl>
        </div>
        <div className="toggle-row" onClick={() => !s.busy && setS(x => ({ ...x, remember: !x.remember }))}>
          <span onClick={e => e.stopPropagation()}><Toggle checked={s.remember} onChange={v => setS(x => ({ ...x, remember: v }))} label={tr("Запомнить пароль")} disabled={!!s.busy} /></span>
          <div>
            <div className="k">{tr("Запомнить пароль")}</div>
            <div className="hint">{tr("Хранится в Windows, зашифрован для вашей учётной записи. Без этого пароль спросим при запуске.")}</div>
          </div>
        </div>
      </>
    );
  }

  const primaryLabel = s.step === 1 && !o
    ? (s.busy === "options" ? tr("Подключаемся…") : tr("Подключиться"))
    : s.step === 5 ? (s.busy === "register" ? tr("Регистрируем…") : tr("Создать пилота")) : tr("Далее");
  const primaryBusy = (s.step === 1 && s.busy === "options") || (s.step === 5 && s.busy === "register");

  return (
    <Modal onClose={requestClose} labelledBy="rg-title">
      <div className="sheet wiz">
        <div className="sheet-head">
          <div className="grow" style={{ minWidth: 0 }}>
            <h3 id="rg-title">{tr("Создать пилота")}</h3>
            <div className="sub ell">{tr("Новый аккаунт и командир с нуля. Лаунчер сам создаст профиль.")}</div>
          </div>
          <button type="button" className="ibtn" onClick={requestClose} aria-label={tr("Закрыть")} disabled={s.busy === "register"}><Icon name="close" size={16} stroke={2.2} /></button>
        </div>

        {s.done ? (
          <div className="wend">
            <div className="empty-ic ok"><Icon name="check" size={30} stroke={2.6} /></div>
            <h2>{tr("Командир")} {s.done.commanderName} {tr("зарегистрирован")}</h2>
            <p>{tr("Профиль")} <b>{s.done.profileName}</b> {tr("создан и выбран вверху.")} {s.done.passwordSaved
              ? tr("Пароль сохранён в Windows — можно сразу нажать «Играть».")
              : tr("Пароль не сохранён — введите его при запуске.")}</p>
            <button type="button" className="btn primary lg" onClick={() => onClose(s.done)}>{tr("Готово")}</button>
          </div>
        ) : s.closed ? (
          <div className="wend">
            <div className="empty-ic"><Icon name="lock" size={28} /></div>
            <h2>{tr("Регистрация на этом сервере закрыта")}</h2>
            <p className="sel-text">{canOpen ? tr("Как администратор, вы можете открыть регистрацию для всех, у кого есть доступ к этому серверу. Закрыть её можно на вкладке «Сервер».")
              : dropLead(s.closed, tr("Регистрация на этом сервере закрыта"))}</p>
            <div className="empty-acts">
              <button type="button" disabled={!!s.busy} className="btn secondary lg" onClick={() => setS(x => ({ ...x, closed: null, options: null, optKey: "", step: 1, reached: 1 }))}>{tr("Другой сервер")}</button>
              {canOpen ? <button type="button" className="btn primary lg" disabled={!!s.busy} onClick={() => void enableRegistration()}>{tr("Открыть регистрацию")}</button>
                : <button type="button" className="btn primary lg" onClick={() => onClose(null)}>{tr("Закрыть")}</button>}
            </div>
          </div>
        ) : (
          <>
            <ol className="wsteps" aria-label={tr("Шаги регистрации")}>
              {WIZ_STEPS().map(w => {
                const cls = w.n === s.step ? "cur" : w.n < s.step || w.n <= s.reached ? "done" : "";
                const bad = STEP_FIELDS[w.n].some(f => s.server[f]);
                return (
                  <li key={w.n}>
                    <button type="button" className={`wstep ${cls}${bad ? " bad" : ""}`} aria-current={w.n === s.step ? "step" : undefined}
                      disabled={w.n > s.reached || !!s.busy || w.n === s.step} onClick={() => goto(w.n)}>
                      <span className="track" />
                      <span className="lbl"><span className="num">{w.n}</span>{w.title}</span>
                    </button>
                  </li>
                );
              })}
            </ol>
            <div className="sheet-body wbody" ref={bodyRef} inert={!!s.busy} onKeyDown={e => {
              if (e.key === "Enter" && (e.target as HTMLElement).tagName === "INPUT") { e.preventDefault(); next(); }
            }}>
              {body}
            </div>
            <div className="sheet-foot">
              <span className="note">{tr("Шаг")} {s.step} {tr("из 5")}</span>
              {s.step > 1 && <button type="button" className="btn secondary lg" onClick={() => goto((s.step - 1) as WizStep)} disabled={!!s.busy}>{tr("Назад")}</button>}
              <button type="button" className={`btn primary lg${primaryBusy ? " busy" : ""}`} onClick={next} disabled={!!s.busy || waitLeft > 0}>
                {primaryBusy && <span className="spin" />}{primaryLabel}
              </button>
            </div>
          </>
        )}

        {s.discard && (
          <div className="discard" role="alertdialog" aria-labelledby="rg-discard">
            <div className="discard-card" data-semantic="danger">
              <h3 id="rg-discard">{tr("Закрыть регистрацию?")}</h3>
              <p>{tr("Введённые данные пропадут. Аккаунт на сервере не создан.")}</p>
              <div className="acts">
                <button type="button" className="btn secondary lg" autoFocus onClick={() => setS(x => ({ ...x, discard: false }))}>{tr("Продолжить")}</button>
                <button type="button" className="btn danger lg" onClick={() => onClose(null)}>{tr("Закрыть")}</button>
              </div>
            </div>
          </div>
        )}
      </div>
    </Modal>
  );
}

//#endregion

//#region §19c — Setup checklist (RELEASE-ONBOARDING-SPEC.md 2.1, 4.6; P1). The state lives in the sidecar (LauncherHost.Setup.cs);
// this only renders it. Structure follows docs/release/ui-concept/launcher.html screen (a); the visual restyle is a later phase.

function SetupStateIcon({ status }: { status: SetupStepStatus }) {
  if (status === "ok") return <span className="badge ok" aria-label={tr("готово")}><Icon name="check" size={12} stroke={3} /></span>;
  if (status === "bad") return <span className="badge bad" aria-label={tr("ошибка")}><Icon name="alert" size={12} stroke={3} /></span>;
  if (status === "locked") return <span className="badge on-surface" aria-label={tr("закрыто")}><Icon name="lock" size={12} stroke={2.6} /></span>;
  if (status === "later") return <span className="badge on-surface">{tr("позже")}</span>;
  if (status === "info") return <span className="badge on-surface" aria-label={tr("сведения")}><Icon name="info" size={12} stroke={2.6} /></span>;
  return <span className="badge acc" aria-label={tr("ожидает")}>…</span>;
}

/** Button-style checkbox, as in the registration wizard. */
function SetupCheckbox({ checked, onChange, disabled, children }: { checked: boolean; onChange: (v: boolean) => void; disabled?: boolean; children: ReactNode }) {
  return (
    <button type="button" role="checkbox" aria-checked={checked} className="check-row" disabled={disabled} onClick={() => onChange(!checked)}>
      <span className="cbox">{checked && <Icon name="check" size={13} stroke={3.2} />}</span>
      {children}
    </button>
  );
}

function SetupNote({ tone, children }: { tone: "ok" | "bad" | "warn" | "info"; children: ReactNode }) {
  const icon = tone === "ok" ? "check" : tone === "info" ? "info" : "alert";
  return (
    <div className={`setup-note ${tone}`} role={tone === "bad" ? "alert" : "status"}>
      <Icon name={icon} size={14} stroke={2.8} /><div className="sel-text">{children}</div>
    </div>
  );
}

function SetupWizard({ initial, onClose, onDone }: {
  initial: SetupView; onClose: () => void; onDone: (view: SetupView) => void;
}) {
  const [v, setV] = useState<SetupView>(initial);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [gameFolder, setGameFolder] = useState(initial.game.folder ?? "");
  const [saveFolder, setSaveFolder] = useState(initial.save && !initial.save.defaultFolder ? initial.save.folder : "");
  const [connection, setConnection] = useState(initial.server?.connectionString ?? "");
  const [manual, setManual] = useState(false);
  const [address, setAddress] = useState(initial.server ? `${initial.server.host}:${initial.server.port}` : "");
  const [pin, setPin] = useState(initial.server?.pin ?? "");
  const [change, setChange] = useState<{ text: string; change: ConnectionChange | null } | null>(null);
  const [isAdmin, setIsAdmin] = useState(!!initial.server?.adminEmail);
  const [adminEmail, setAdminEmail] = useState(initial.server?.adminEmail ?? "");
  const [adminPassword, setAdminPassword] = useState("");
  const [showPw, setShowPw] = useState(false);
  const [remember, setRemember] = useState(false);
  const [adminResult, setAdminResult] = useState<{ ok: boolean; text: string } | null>(null);
  const [shortcut, setShortcut] = useState(initial.shortcutAvailable && !initial.shortcutPath);
  const step = v.steps[v.step - 1];

  const run = async (key: string, work: () => Promise<SetupView | void>) => {
    setBusy(key); setError(null);
    try { const next = await work(); if (next) setV(next); }
    catch (e) { setError(errText(e)); }
    finally { setBusy(null); }
  };
  const go = (n: number) => { setAdminPassword(""); void run("nav", () => backend.setupNavigate("step", n)); };

  const sendServer = (confirmChange: boolean) => run("server", async () => {
    setChange(null);
    try {
      const next = await backend.setupServer(manual
        ? { mode: "existing", address: address.trim(), pin: pin.trim(), confirmChange }
        : { mode: "existing", connection: connection.trim(), confirmChange });
      // Another server drops the administrator check of the previous one (the sidecar cleared it too).
      setAdminResult(null); setAdminPassword("");
      setIsAdmin(!!next.server?.adminEmail); setAdminEmail(next.server?.adminEmail ?? "");
      return next;
    } catch (e) {
      if (e instanceof ApiError && e.code === "knownChange") { setChange({ text: e.message, change: e.change }); return; }
      throw e;
    }
  });

  const checkAdmin = () => run("admin", async () => {
    setAdminResult(null);
    const r = await backend.setupAdmin(adminEmail.trim(), adminPassword, remember);
    if (r.ok) {
      setAdminPassword("");
      setAdminResult({ ok: true, text: r.passwordSaved ? tr("Администратор подтверждён. Профиль «{0}» создан, пароль сохранён в Windows.", r.profile?.name ?? "")
        : tr("Администратор подтверждён. Профиль «{0}» создан, пароль не сохранён.", r.profile?.name ?? "") });
      return r.setup ?? undefined;
    }
    setAdminPassword("");
    setAdminResult({ ok: false, text: r.retryAfter ? `${r.error ?? ""} (${tr("повторите через {0} с", r.retryAfter)})` : r.error ?? tr("Проверка не удалась") });
  });

  const finish = () => run("finish", async () => {
    if (shortcut && v.shortcutAvailable && !v.shortcutPath) await backend.setupShortcut();
    const done = await backend.setupFinish();
    onDone(done);
    return done;
  });

  const close = () => { if (busy) return; void backend.setupNavigate("close").catch(() => { /* not fatal */ }); onClose(); };

  let body: ReactNode;
  if (step.id === "game") {
    body = (
      <>
        <p className="setup-lead">{tr("Где установлена игра? Нужна версия 2026.12.17.337764 (4.5.0.2). Пока версия не совпадёт, дальше ничего не делается.")}</p>
        <WizInput id="su-game" label={tr("Папка игры")} value={gameFolder} onChange={setGameFolder} mono
          placeholder="D:\\Games\\Game" hint={tr("Папка с EliteDangerous64.exe или папка установки (Products\\elite-dangerous-odyssey-64). Steam не изменяется никогда.")}
          aside={<button type="button" className={`btn secondary lg${busy === "game" ? " busy" : ""}`} disabled={!!busy || !gameFolder.trim()}
            onClick={() => void run("game", () => backend.setupGame(gameFolder.trim()))}>{busy === "game" ? <span className="spin" /> : <Icon name="shield" size={16} />}{tr("Проверить")}</button>} />
        {v.game.folder && (v.game.ok
          ? <SetupNote tone="ok">{v.game.message}{v.game.executable && <div className="setup-path mono">{shortPath(v.game.executable, 3)}</div>}</SetupNote>
          : <SetupNote tone="bad">{v.game.message}</SetupNote>)}
        {(() => {
          // Step 5's own status decides the note: done by EDO Setup, interrupted there, or not in this version.
          const copy = v.steps.find(s => s.id === "copy")?.status;
          return copy === "ok"
            ? <SetupNote tone="info">{tr("Копию игры в папке EDO (шаг 5) сделал EDO Setup; здесь проверяется именно она.")}</SetupNote>
            : copy === "bad"
              ? <SetupNote tone="info">{tr("Копирование игры в папку EDO (шаг 5) в EDO Setup не завершено. Запустите EDO Setup ещё раз: он продолжит с места остановки.")}</SetupNote>
              : <SetupNote tone="info">{tr("Копирование игры в отдельную папку EDO (шаг 5) появится в следующей версии. До тех пор лаунчер запускает копию игры, указанную в профиле.")}</SetupNote>;
        })()}
      </>
    );
  } else if (step.id === "save") {
    const s = v.save;
    body = s?.localTestPilot ? <SetupNote tone="ok">{s.message}</SetupNote> : (
      <>
        <p className="setup-lead">{tr("Папка журналов официальной игры. Читается только на этом компьютере; имя пилота не попадает в журнал лаунчера.")}</p>
        <WizInput id="su-save" label={tr("Папка журналов")} value={saveFolder} onChange={setSaveFolder} mono
          placeholder={s?.defaultFolder ? s.folder : "%USERPROFILE%\\Saved Games\\Game"}
          hint={tr("Пусто — стандартная папка «Сохранённые игры».")}
          aside={<button type="button" className={`btn secondary lg${busy === "save" ? " busy" : ""}`} disabled={!!busy}
            onClick={() => void run("save", () => backend.setupSave(saveFolder.trim() || null))}>{busy === "save" ? <span className="spin" /> : <Icon name="refresh" size={16} />}{tr("Проверить")}</button>} />
        {s && (s.found
          ? <SetupNote tone="ok">{tr("Найден пилот")} <b>{s.commander}</b> · {tr("журналов {0}, последний {1}", s.journalCount, s.newest ? s.newest.slice(0, 10) : "—")}</SetupNote>
          : <SetupNote tone="bad">{s.message}</SetupNote>)}
      </>
    );
  } else if (step.id === "server") {
    const srv = v.server;
    body = (
      <>
        <div className="choices setup-modes" role="radiogroup" aria-label={tr("Где будет сервер")}>
          {[
            { k: "a", t: tr("Отдельный Linux-компьютер"), d: tr("Установка по SSH. Ключ или пароль только на время установки.") },
            { k: "b", t: tr("Этот компьютер (Windows)"), d: tr("Без прав администратора: автозапуск для пользователя.") },
          ].map(c => (
            <button key={c.k} type="button" role="radio" aria-checked={false} className="choice" disabled>
              <span className="ctop"><span className="cn">({c.k.toUpperCase()}) {c.t}</span></span>
              <span className="cd">{c.d}</span>
              <span className="badge warn setup-later-badge">{tr("в следующей версии")}</span>
            </button>
          ))}
          <button type="button" role="radio" aria-checked className="choice">
            <span className="ctop"><span className="cn">(C) {tr("Существующий сервер")}</span><span className="radio" aria-hidden="true" /></span>
            <span className="cd">{tr("Строка подключения или адрес + отпечаток.")}</span>
          </button>
        </div>
        {manual ? (
          <div className="two">
            <WizInput id="su-addr" label={tr("Адрес и порт")} value={address} onChange={x => { setAddress(x); setChange(null); }} mono placeholder="server.example.lan:48081" />
            <WizInput id="su-pin" label={tr("Отпечаток сертификата (SHA-256)")} value={pin} onChange={x => { setPin(x); setChange(null); }} mono placeholder="3f7a 9c21 …" />
          </div>
        ) : (
          <WizInput id="su-conn" label={tr("Строка подключения")} value={connection} onChange={x => { setConnection(x); setChange(null); }} mono
            placeholder="edo://server/1?h=server.example.lan:48081&p=…" hint={tr("С сайта сервера, раздел «Подключение». Строка только заполняет поля; сервер проверяется по отпечатку.")} />
        )}
        <div className="setup-row">
          <button type="button" className="btn ghost" onClick={() => setManual(m => !m)} disabled={!!busy}>{manual ? tr("Вставить строку подключения") : tr("Ввести вручную")}</button>
          <span className="grow" />
          <button type="button" className={`btn secondary lg${busy === "server" ? " busy" : ""}`} disabled={!!busy || (manual ? !address.trim() || !pin.trim() : !connection.trim())}
            onClick={() => void sendServer(false)}>{busy === "server" ? <span className="spin" /> : <Icon name="plug" size={16} />}{tr("Проверить сервер")}</button>
        </div>
        {change && (
          <div className="warnrow" role="alert">
            <span className="bi"><Icon name="alert" size={13} stroke={3} /></span>
            <div>
              <div className="bt">{tr("Этот сервер уже есть в лаунчере с другими данными")}</div>
              <div className="sel-text">{change.text}</div>
              {change.change && (
                <div className="setup-change">
                  <div className="micro">{tr("Было")} · {change.change.profile}</div>
                  <div className="mono sel-text">{change.change.oldAddress}</div>
                  <div className="pin-grid sel-text" aria-label={tr("Старый отпечаток")}>{pinGroups(change.change.oldPin).map((g, i) => <span key={i}>{g}</span>)}</div>
                  <div className="micro">{tr("Стало")}</div>
                  <div className="mono sel-text">{change.change.newAddress}</div>
                  <div className="pin-grid sel-text" aria-label={tr("Новый отпечаток")}>{pinGroups(change.change.newPin).map((g, i) => <span key={i}>{g}</span>)}</div>
                </div>
              )}
              <button type="button" className="btn secondary" style={{ marginTop: 8 }} disabled={!!busy} onClick={() => void sendServer(true)}>{tr("Да, сервер переустановлен / переехал")}</button>
            </div>
          </div>
        )}
        {srv && (
          <div className="pinbox">
            <div className="srvinfo"><Icon name="plug" size={14} /><span><b>{srv.name ?? srv.host}</b> · {srv.host}:{srv.port}{srv.registration ? ` · ${tr("регистрация")}: ${srv.registration === "off" ? tr("закрыта") : tr("открыта")}` : ""}</span></div>
            <div className="pin-grid sel-text" aria-label={tr("Отпечаток сертификата")}>{pinGroups(srv.pin).map((g, i) => <span key={i}>{g}</span>)}</div>
            {srv.registration
              ? <div className="okline"><Icon name="check" size={14} stroke={3} />{tr("Сервер ответил с этим отпечатком. Сверьте его с сайтом сервера.")}</div>
              : <div className="warnline"><Icon name="info" size={14} stroke={3} />{tr("Сервер сохранён с прошлого раза; в этот раз он ещё не проверялся — проверка на шаге 6.")}</div>}
          </div>
        )}
        {srv && (
          <>
            <SetupCheckbox checked={isAdmin} onChange={x => { setIsAdmin(x); if (!x) { setAdminPassword(""); setAdminResult(null); } }} disabled={!!busy}>{tr("Я администратор этого сервера")}</SetupCheckbox>
            {isAdmin && (
              <>
                <div className="two">
                  <WizInput id="su-mail" label={tr("Почта администратора")} value={adminEmail} onChange={setAdminEmail} placeholder="admin@example.org" />
                  <WizInput id="su-pass" label={tr("Пароль")} value={adminPassword} onChange={setAdminPassword} type={showPw ? "text" : "password"}
                    after={<button type="button" className="ibtn" onClick={() => setShowPw(x => !x)} aria-label={showPw ? tr("Скрыть пароль") : tr("Показать пароль")}><Icon name={showPw ? "eyeOff" : "eye"} size={15} /></button>} />
                </div>
                <div className="setup-row">
                  <SetupCheckbox checked={remember} onChange={setRemember} disabled={!!busy}>{tr("Запомнить пароль в Windows")}</SetupCheckbox>
                  <span className="grow" />
                  <button type="button" className={`btn secondary lg${busy === "admin" ? " busy" : ""}`} disabled={!!busy || !adminEmail.trim() || !adminPassword}
                    onClick={() => void checkAdmin()}>{busy === "admin" ? <span className="spin" /> : <Icon name="key" size={16} />}{tr("Проверить администратора")}</button>
                </div>
                {adminResult ? <SetupNote tone={adminResult.ok ? "ok" : "bad"}>{adminResult.text}</SetupNote>
                  : srv.profile && <SetupNote tone="ok">{tr("Администратор {0} подтверждён, профиль «{1}».", srv.adminEmail ?? "", srv.profile)}</SetupNote>}
              </>
            )}
            {!isAdmin && <SetupNote tone="info">{tr("Пилота на этом сервере вы создадите после настройки: откроется регистрация с этим сервером.")}</SetupNote>}
          </>
        )}
      </>
    );
  } else if ((step.id === "download" || step.id === "copy") && step.status !== "later") {
    // Done (or interrupted) in EDO Setup: the sidecar's detail says what Setup did and where.
    body = (
      <div className="wend">
        <div className="empty-ic"><Icon name={step.id === "download" ? "tray" : "copy"} size={28} /></div>
        <h2>{step.title}</h2>
        <SetupNote tone={step.status === "ok" ? "ok" : step.status === "bad" ? "bad" : "info"}>{step.detail}</SetupNote>
      </div>
    );
  } else if (step.id === "download" || step.id === "copy") {
    body = (
      <div className="wend setup-later">
        <div className="empty-ic"><Icon name={step.id === "download" ? "tray" : "copy"} size={28} /></div>
        <h2>{step.title}</h2>
        <p>{step.id === "download"
          ? tr("Загрузка сервера, баз данных и файлов клиента появится в следующей версии.")
          : tr("Копирование игры в новую папку EDO и установка клиента появятся в следующей версии.")}</p>
      </div>
    );
  } else {
    body = (
      <>
        <div className="setup-checks" role="list">
          {v.checks.map(c => (
            <div key={c.id} className={`setup-check ${c.status}`} role="listitem">
              <SetupStateIcon status={c.status} />
              <div className="grow" style={{ minWidth: 0 }}><div className="t">{c.title}</div><div className="d sel-text">{c.detail}</div></div>
            </div>
          ))}
        </div>
        <div className="setup-row">
          <span className="grow" />
          <button type="button" className={`btn secondary lg${busy === "verify" ? " busy" : ""}`} disabled={!!busy || step.status === "locked"}
            onClick={() => void run("verify", () => backend.setupVerify())}>{busy === "verify" ? <span className="spin" /> : <Icon name="refresh" size={16} />}{tr("Проверить всё")}</button>
        </div>
        <SetupCheckbox checked={shortcut && v.shortcutAvailable && !v.shortcutPath} onChange={setShortcut} disabled={!!busy || !v.shortcutAvailable || !!v.shortcutPath}>
          {tr("Создать ярлык на рабочем столе «EDO»")}
        </SetupCheckbox>
        {v.shortcutPath ? <SetupNote tone="ok">{tr("Ярлык создан: {0}", v.shortcutPath)}</SetupNote>
          : !v.shortcutAvailable && <SetupNote tone="info">{tr("Ярлык создаётся только из установленного пакета лаунчера.")}</SetupNote>}
        {v.server && v.registerNext && <SetupNote tone="info">{tr("После «Готово» откроется регистрация пилота на сервере {0}.", v.server.host)}</SetupNote>}
      </>
    );
  }

  const next = v.steps.find(s => s.number > v.step && s.status !== "later");
  return (
    <Modal onClose={close} labelledBy="su-title">
      <div className="sheet wiz setup">
        <div className="sheet-head">
          <div className="grow" style={{ minWidth: 0 }}>
            <h3 id="su-title">{tr("Чек-лист настройки")}</h3>
            <div className="sub ell">{tr("Прогресс хранится в папке лаунчера (setup\\wizard.json, без паролей). Закрыли лаунчер — продолжите отсюда.")}</div>
          </div>
          <button type="button" className="ibtn" onClick={close} aria-label={tr("Закрыть")} disabled={!!busy}><Icon name="close" size={16} stroke={2.2} /></button>
        </div>
        <div className="setup-grid">
          <ol className="setup-steps" aria-label={tr("Шаги настройки")}>
            {v.steps.map(s => (
              <li key={s.id}>
                <button type="button" className={`setup-step${s.number === v.step ? " cur" : ""}`} aria-current={s.number === v.step ? "step" : undefined}
                  disabled={!!busy || s.status === "locked" || s.status === "later" || s.number === v.step} onClick={() => go(s.number)} title={s.detail}>
                  <SetupStateIcon status={s.status} />
                  <span className="main"><span className="n">{tr("Шаг")} {s.number}</span><span className="t">{s.title}</span></span>
                  <span className="val mono">{s.status === "later" ? "" : s.value}</span>
                </button>
              </li>
            ))}
          </ol>
          <div className="setup-detail" aria-live="polite">
            <h4 className="setup-title">{step.title}<span className="r">{tr("Шаг")} {v.step} / 6</span></h4>
            {v.note && <SetupNote tone="warn">{v.note}</SetupNote>}
            {body}
            {error && <SetupNote tone="bad">{error}</SetupNote>}
          </div>
        </div>
        <div className="sheet-foot">
          <span className="note">{v.steps.filter(s => s.status === "ok").length} / 6 {tr("готово")}</span>
          {v.step > 1 && <button type="button" className="btn secondary lg" disabled={!!busy} onClick={() => go(v.steps.slice(0, v.step - 1).reverse().find(s => s.status !== "later")?.number ?? 1)}>{tr("Назад")}</button>}
          {step.id === "verify"
            ? <button type="button" className={`btn primary lg${busy === "finish" ? " busy" : ""}`} disabled={!!busy || !v.verified} onClick={() => void finish()}>
                {busy === "finish" && <span className="spin" />}{tr("Готово")}</button>
            : <button type="button" className="btn primary lg" disabled={!!busy || !next || next.status === "locked" || (step.status !== "ok" && step.id !== "download" && step.id !== "copy")}
                onClick={() => next && go(next.number)}>{tr("Далее")}</button>}
        </div>
      </div>
    </Modal>
  );
}

//#endregion

//#region §20 — Blocking empty states

function Unreachable({ onRestart }: { onRestart: () => Promise<void> }) {
  const [busy, setBusy] = useState(false);
  return (
    <div className="panel empty">
      <div className="empty-card">
        <div className="empty-ic"><Icon name="plug" size={28} /></div>
        <h2>{tr("Служба лаунчера не отвечает")}</h2>
        <p>{tr("Лаунчер не может связаться со своей службой. Перезапустите её — профили и сохранённые пароли не пострадают.")}</p>
        <button className="btn primary lg" disabled={busy} onClick={async () => { setBusy(true); try { await onRestart(); } finally { setBusy(false); } }}>
          {busy ? <span className="spin" /> : <Icon name="refresh" size={16} stroke={2.2} />}
          {busy ? tr("Перезапускаем…") : tr("Перезапустить")}
        </button>
      </div>
    </div>
  );
}

//#endregion

//#region §21 — App

const IDLE_SESSION: SessionView = { state: "idle", profile: null, message: null, startedAt: null, exitCode: null };

function ProfileMods({ name, locked, onWriting }: {
  name: string; locked: string | null; onWriting: (writing: boolean) => void;
}) {
  const [view, setView] = useState<ModsView | null>(null);
  const [error, setError] = useState("");
  const [working, setWorking] = useState(false);
  const [remove, setRemove] = useState<ProfileMod | null>(null);
  const picker = useRef<HTMLInputElement>(null);
  const request = useRef(0);
  const load = useCallback(async (change?: ModAction) => {
    if (!backend.mods) return;
    const current = ++request.current;
    setWorking(true);
    setError("");
    if (change) onWriting(true);
    try {
      const next = await backend.mods(name, change);
      if (!Array.isArray(next?.mods)) throw new Error(tr("Менеджер модов недоступен"));
      if (current === request.current) setView(next);
    } catch (e) {
      if (current === request.current) {
        if (!change) setView(null);
        setError(errText(e));
      }
    } finally {
      if (change) onWriting(false);
      if (current === request.current) setWorking(false);
    }
  }, [name, onWriting]);

  // The sidecar locks even read access during launch. Re-read after the game closes.
  useEffect(() => {
    if (!locked) void load();
    else {
      setRemove(null);
      setWorking(false);
      setError("");
    }
    return () => { request.current++; };
  }, [load, locked]);

  const unavailable = locked || (!backend.mods || view?.available === false
    ? view?.message || tr("Менеджер модов недоступен") + ". " + tr("Выберите профиль с поддерживаемой сборкой игры.") : null);
  const disabled = working || !!unavailable || !view;
  const pick = (file: File) => {
    if (disabled) return;
    const issue = packageIssue(file, view.legacy);
    if (issue === "extension") setError(tr("Выберите файл .edomod"));
    else if (issue === "empty") setError(tr("Файл мода пуст. Выберите другой файл."));
    else if (issue === "size") setError(view.legacy ? tr("Пакет превышает 256 КБ") : tr("Пакет превышает 64 МБ"));
    else void load(file);
  };

  return <>
    <section className="gcard profile-mods" aria-labelledby="mods-title" aria-busy={working}>
      <header className="sec-title">
        <h2 id="mods-title">{tr("Моды профиля")}</h2>
        <span className="ell dim" title={name}>{name}</span>
        {view?.build && <span className="badge on-surface">{tr("Сборка {0}", view.build)}</span>}
        <button type="button" className="ibtn" title={tr("Обновить")} aria-label={tr("Обновить")}
          disabled={working || !!locked || !backend.mods} onClick={() => void load()}>
          {working ? <span className="spin" /> : <Icon name="refresh" size={16} />}
        </button>
        <button type="button" className="btn secondary" disabled={disabled} onClick={() => picker.current?.click()}>
          <Icon name="plus" size={16} />{tr("Добавить .edomod")}
        </button>
        <input hidden ref={picker} type="file" accept=".edomod" disabled={disabled} onChange={e => {
          const file = e.target.files?.[0];
          e.target.value = "";
          if (file) pick(file);
        }} />
      </header>
      <div className="mods-info" role="status">
        {unavailable ? <span className="mod-issue">{unavailable}</span> :
          working ? tr("Проверка…") : view && <>
            <span>{view.legacy ? tr("Выберите пакет .edomod до 256 КБ.") : tr("Добавьте визуальный мод .edomod v2 до 64 МБ и включите его в списке.")}</span>
            {view.pending && <span className="mod-pending">{tr("Изменения применятся перед запуском игры")}</span>}
          </>}
      </div>
      {error && <div className="mods-error sel-text" role="alert">
        <Icon name="alert" size={15} /><span>{error}</span>
        <button type="button" className="btn sm secondary" disabled={working || !!locked} onClick={() => void load()}>{tr("Обновить")}</button>
      </div>}
      {!unavailable && view?.mods.length === 0 && <p className="mods-empty">{tr("Библиотека модов пуста")}</p>}
      {view?.mods.map(mod => {
        const { id, version, title, enabled } = mod;
        const label = title + " · " + version;
        const reason = mod.reason || (mod.compatible === false ? tr("Мод не подходит для этой сборки игры.") : null);
        const conflict = mod.conflicts?.length ? tr("Сначала отключите {0}", mod.conflicts.join(", ")) : null;
        return <article className="mod-entry" key={id + "@" + version}>
          <div className="mod-copy sel-text">
            <strong>{title}</strong> <span className="mono dim">{version}</span>
            <small>{mod.author && <>{mod.author} · </>}{id}</small>
            {mod.description && <p>{mod.description}</p>}
            {reason && <p className="mod-issue">{reason}</p>}
            {conflict && <p className="mod-issue">{conflict}</p>}
          </div>
          <Toggle checked={enabled} disabled={disabled || !canToggleMod(mod)} label={label}
            onChange={value => void load({ id, version, enabled: value })} />
          {view.canRemove !== false && <button type="button" className="ibtn mod-remove" disabled={disabled}
            aria-label={tr("Удалить {0}", label)} title={tr("Удалить")} onClick={() => setRemove(mod)}>
            <Icon name="trash" size={16} />
          </button>}
        </article>;
      })}
    </section>
    {remove && !unavailable && <ConfirmDialog title={tr("Удалить мод?")} confirmLabel={tr("Удалить")}
      body={<><span className="hl" title={remove.title}>{remove.title} · {remove.version}</span> {tr("исчезнет из этого профиля.")}</>}
      hint={tr("Чтобы вернуть мод, снова добавьте файл .edomod.")}
      onCancel={() => setRemove(null)} onConfirm={async () => {
        setRemove(null);
        await load({ id: remove.id, version: remove.version });
      }} />}
  </>;
}

export default function App() {
  const [modsSaving, setModsSaving] = useState(false);
  const [modsNotice, setModsNotice] = useState<{ name: string; text: string } | null>(null);
  const frozen = DEMO_UI.forced;
  const [st, setSt] = useState<LauncherState | null>(null);
  // EDO's interface language: set before any child renders, so every tr() of this render uses it.
  // Before the first state arrives (connecting, or the service is down) the last known SETTING is used (not a resolved language): an
  // explicit choice shows as chosen, and "auto" (also the first run, when nothing is cached) follows the Windows display language, so
  // a Russian Windows gets a Russian "service is not responding" screen. Per-viewer convenience only: the setting lives in
  // launcher-state.json.
  const uiSetting: UiLanguageSetting = (UI_LANGUAGE_SETTINGS as string[]).includes(st?.uiLanguage ?? "") ? st!.uiLanguage as UiLanguageSetting
    : st ? "auto" : readCachedUiSetting();
  const hasState = st !== null;
  useEffect(() => { if (hasState) writeCachedUiSetting(uiSetting); }, [hasState, uiSetting]);
  const uiLang = resolveUiLanguage(uiSetting);
  setUiLanguage(uiLang);
  useEffect(() => { document.documentElement.lang = uiLang; }, [uiLang]);
  const [unreachable, setUnreachable] = useState(false);
  const [summaries, setSummaries] = useState<Record<string, Summary | null>>({});
  const [healths, setHealths] = useState<Record<string, Health>>({});
  const [localAction, setLocalAction] = useState<LocalStart["pending"]>(null);
  const [stopTarget, setStopTarget] = useState<string | null>(null);
  const [gameRunning, setGameRunning] = useState(false);
  const updates = useUpdates(backend, !!st);

  const [logOpen, setLogOpen] = useState(DEMO_UI.logOpen);
  // Crash report (docs/release/CRASH-REPORT-SPEC.md): the dialog, and the crash whose banner the player hid (crashKey; per window, not stored).
  const [crashReport, setCrashReport] = useState(false);
  const [crashHidden, setCrashHidden] = useState<string | null>(null);
  const [editor, setEditor] = useState<"new" | "edit" | null>(DEMO_UI.editor);
  const [confirm, setConfirm] = useState<"delete" | "forget" | null>(DEMO_UI.confirm);
  const [checksOpenUser, setChecksOpenUser] = useState<boolean | null>(DEMO_UI.checksOpen ? true : null);

  // Password: only ever in this component state (never in LauncherState, never logged).
  const [password, setPassword] = useState(DEMO_UI.password);
  const [stored, setStored] = useState<boolean | null>(null);
  const [remember, setRemember] = useState(false);
  const [pwError, setPwError] = useState<string | null>(DEMO_UI.pwError);
  const pwRef = useRef<HTMLInputElement>(null);
  // Profiles whose saved password the server rejected (401) in this session; their warning row stays until a new password works.
  const rejectedSaved = useRef(new Set<string>());
  const [savedRejected, setSavedRejected] = useState(false);

  const [wizard, setWizard] = useState(DEMO_UI.wizard !== null);
  const [wizardPrefill, setWizardPrefill] = useState<{ address: string; pin: string; keepFor?: string } | null>(null);
  // Profiles of the old type: replaced by a pilot on the server of this PC at start and after the checklist; what stopped it stays on the card.
  const [oldNote, setOldNote] = useState<{ message: string; retry: boolean } | null>(null);
  const [converting, setConverting] = useState(false);
  const [oldPending, setOldPending] = useState(false);   // it is not known yet whether the conversion starts: nothing else may be opened meanwhile
  const convertingRef = useRef(false);
  // The setup checklist: opened by itself on first start or while it is in progress (the sidecar decides: SetupView.autoOpen).
  const [setupView, setSetupView] = useState<SetupView | null>(null);
  const setupAsked = useRef(false);
  const [closeAsk, setCloseAsk] = useState(DEMO_UI.closeAsk);
  const [mainTab, setMainTab] = useState<"run" | "admin" | "mods">(DEMO_UI.admin ? "admin" : "run");
  // Profiles whose admin call the server refused (403/404) in this session: their tab is gone until the launcher restarts.
  const [adminRefused, setAdminRefused] = useState<Record<string, boolean>>({});
  // Alarm mode (docs/ALARM-MODE.md): what each remote profile's server said, the offers the player put off ("Не сейчас", this session),
  // and the one confirmation dialog (its requestId lives in the dialog state: one per confirmation, reused on its retry).
  const [alarms, setAlarms] = useState<Record<string, AlarmKnown>>({});
  const [alarmDismissed, setAlarmDismissed] = useState<Record<string, boolean>>({});
  const [alarmDialog, dispatchAlarm] = useReducer(alarmDialogReducer, ALARM_CLOSED);
  const alarmDialogRef = useRef<AlarmDialog>(ALARM_CLOSED);
  alarmDialogRef.current = alarmDialog;
  const [alarmFor, setAlarmFor] = useState<{ name: string; serverKey: string | null; open: number } | null>(null);
  const alarmOpenSeq = useRef(0);
  // The typed password belongs to the profile it was typed for (passwordOwner): it is sent only with that profile's calls (play, admin,
  // alarm), never to another profile's server, and the field is cleared on every profile switch.
  const typedPassword = useRef(password);
  typedPassword.current = password;
  const passwordOwner = useRef<string | null>(null);
  const typedFor = useCallback((name: string): string => (passwordOwner.current === name ? typedPassword.current : ""), []);

  // #region state sync
  const refresh = useCallback(async (quiet = false): Promise<boolean> => {
    try {
      const s = await backend.getState();
      setSt(s);
      setUnreachable(false);
      return true;
    } catch {
      if (!quiet) setUnreachable(true);
      return false;
    }
  }, []);

  useEffect(() => {
    const ac = new AbortController();
    (async () => {
      for (let i = 0; i < 4 && !ac.signal.aborted; i++) {
        if (await refresh(i < 3)) return;
        await sleep(400 * (i + 1), ac.signal);
      }
    })();
    backend.subscribe({
      onState: s => { setSt(s); setUnreachable(false); },
      onLog: l => setSt(s => s ? { ...s, log: s.log.length >= LOG_CAP ? [...s.log.slice(-(LOG_CAP - 1)), l] : [...s.log, l] } : s),
      onSummary: (name, summary) => setSummaries(m => ({ ...m, [name]: summary })),
      onHealth: (name, health) => setHealths(m => ({ ...m, [name]: health })),
      onOpen: () => { void refresh(); },
      onDrop: n => { if (n >= 3) void refresh(); },
    }, ac.signal);
    return () => ac.abort();
  }, [refresh]);

  // Rust emits "close-requested" when the window is closed while the game runs; the answer is confirm_close.
  useEffect(() => {
    if (!IN_TAURI) return;
    const ac = new AbortController();
    backend.onCloseRequested(() => setCloseAsk(true), ac.signal);
    return () => ac.abort();
  }, []);

  /** "done": the old profiles are gone. "none": there is none, or this PC has no server of this installation. "blocked": the card says why. */
  const convertOld = useCallback(async (): Promise<OldProfilesResult> => {
    const stopped: OldProfilesResult = { state: "blocked" };
    if (convertingRef.current) return stopped;
    convertingRef.current = true;
    setConverting(true);
    setConfirm(null);   // an open «Delete» dialog follows the selection and would end up naming the new pilot
    try {
      const r = await backend.convertOldProfiles();
      setOldNote(r.state === "blocked" && r.message ? { message: r.message, retry: r.retry === true } : null);
      if (r.state !== "done") return r;
      await refresh(true);
      toast.success(r.commander ? tr("Профиль переведён на локальный сервер. Пилот: {0}", r.commander) : tr("Старый профиль убран: на локальном сервере уже есть профиль «{0}»", r.profile ?? ""));
      return r;
    } catch (e) {
      setOldNote({ message: errText(e), retry: true });
      return { ...stopped, message: errText(e) };
    } finally { convertingRef.current = false; setConverting(false); }
  }, [refresh]);
  const hasOld = st?.profiles.some(p => !p.remote) ?? false;

  useEffect(() => {
    if (!st || setupAsked.current || DEMO_UI.wizard !== null) return;
    setupAsked.current = true;
    const old = st.profiles.some(p => !p.remote);
    setOldPending(old);
    backend.setup().then(v => {
      if (v.autoOpen || DEMO_UI.setup) setSetupView(v);
      else if (old) void convertOld();
    }).catch(() => { /* an older sidecar without the checklist */ }).finally(() => setOldPending(false));
  }, [st, convertOld]);

  useEffect(() => {
    if (splashClosed) return;
    splashClosed = true;
    backend.closeSplash().catch(() => { /* not fatal */ });
  }, []);

  useEffect(() => {
    let alive = true;
    const tick = () => backend.gameRunning().then(v => { if (alive) setGameRunning(v); }).catch(() => { /* keep last */ });
    tick();
    const t = setInterval(tick, 3000);
    return () => { alive = false; clearInterval(t); };
  }, []);
  // #endregion

  const profiles = st?.profiles ?? [];
  const sel = st ? profiles.find(p => p.name === st.selected) ?? profiles[0] ?? null : null;
  const selName = sel?.name ?? null;
  const selNameRef = useRef<string | null>(selName);
  selNameRef.current = selName;
  const selRemote = sel?.remote ?? false;
  const selKey = sel?.serverKey ?? null;
  const selLegacy = sel?.legacyServerKey ?? null;
  // Another server is selected: the checklist's one is no longer meant. Except when the conversion of old profiles made that selection.
  useEffect(() => { if (selKey) setWizardPrefill(p => p?.keepFor !== undefined && p.keepFor === selNameRef.current ? p : null); }, [selKey]);
  const saveTerminal = useCallback(async (terminal: TerminalSettings) => { if (selName) await backend.setTerminal(selName, terminal); }, [selName]);
  const terminal = useTerminalDraft(sel, saveTerminal);
  const [preferences, setPreferences] = useState(false);
  useEffect(() => setPreferences(false), [selName]);
  // The save gate S1: read for the selected profile, again when its folder changes, after every check or game, and on «Проверить».
  const [pilotSaves, setPilotSaves] = useState<Record<string, PilotSave | null>>({});
  const [pilotSaveError, setPilotSaveError] = useState<string | null>(null);
  const [pilotSaveTick, setPilotSaveTick] = useState(0);
  const [testEditor, setTestEditor] = useState<string | null>(null);
  const [atlasProfile,setAtlasProfile]=useState<string|null>(null);
  // A profile can change endpoint without changing its display name. Never reuse another server's local-test flag.
  const pilotCacheKey = JSON.stringify([selName, selKey]);
  useEffect(() => setTestEditor(null), [pilotCacheKey]);
  const pilotSessionIdle = !st || !BUSY_STATES.includes(st.session.state);
  useEffect(() => {
    if (!selName || !pilotSessionIdle) return;
    let alive = true;
    setPilotSaveError(null);
    backend.pilotSave(selName).then(v => { if (alive) setPilotSaves(m => ({ ...m, [pilotCacheKey]: v })); })
      .catch(e => { if (alive) { setPilotSaves(m => ({ ...m, [pilotCacheKey]: null })); setPilotSaveError(errText(e)); } });
    return () => { alive = false; };
  }, [selName, pilotCacheKey, pilotSaveTick, pilotSessionIdle]);
  const setPilotFolder = useCallback(async (folder: string | null) => {
    if (!selName) return;
    const v = await backend.setPilotSaveFolder(selName, folder);
    setPilotSaves(m => ({ ...m, [pilotCacheKey]: v }));
  }, [selName, pilotCacheKey]);
  const launcher = st?.launcher ?? null;
  const selServer = sel ? serverOf(sel) : null;

  // The window title says which launcher package runs and where it will connect (taskbar, Alt+Tab).
  const title = `EDO Launcher${launcher ? ` ${launcher.label}` : ""}${selServer ? ` — ${selServer.short}` : ""}`;
  useEffect(() => {
    document.title = title;
    if (IN_TAURI) getCurrentWindow().setTitle(title).catch(() => { /* the static title stays */ });
  }, [title]);

  // #region alarm mode calls (status at launcher start / profile open, after the game exits, after a rescue; never on a timer)
  const alarmCall = useCallback(async (name: string, serverKey: string | null, operation: "status" | "rescue", dryRun: boolean, requestId: string | null): Promise<AlarmReply> => {
    const typed = typedFor(name);
    const send = () => backend.alarm({ name, serverKey, password: typed || null, operation, dryRun, requestId });
    let reply = await send();
    // The server admits one call per address at a time (the card refresh may still be in flight): one late retry, never for an execute.
    if ((operation === "status" || dryRun) && alarmRetryAfterThrottle(reply)) { await sleep(1100); reply = await send(); }
    // A saved password the server refused: Rust stops using it (shared with the card refresh); the login card says so.
    if (reply.status === 401 && !typed && reply.code !== "no_password") { rejectedSaved.current.add(name); if (selNameRef.current === name) setSavedRejected(true); }
    return reply;
  }, [typedFor]);
  const alarmSecondRead = useRef<number>(0);
  const readAlarm = useCallback(async (name: string, serverKey: string | null, afterExit: boolean) => {
    const reply = await alarmCall(name, serverKey, "status", true, null) as AlarmReply<AlarmStatus>;
    setAlarms(m => ({ ...m, [name]: alarmAfterStatus(m[name] ?? ALARM_UNKNOWN, reply) }));
    // Right after the game exits the server may not have noticed the session end yet: one more read, ten seconds later.
    if (afterExit && alarmNeedsSecondRead(reply)) {
      window.clearTimeout(alarmSecondRead.current);
      alarmSecondRead.current = window.setTimeout(() => { if (selNameRef.current === name) void readAlarm(name, serverKey, false); }, 10_000);
    }
  }, [alarmCall]);
  // A profile switch cancels the pending second read of the previous profile.
  useEffect(() => () => window.clearTimeout(alarmSecondRead.current), [selName]);
  // #endregion

  // #region per-profile data: summary, health, vault
  useEffect(() => {
    if (!selName) return;
    let alive = true;
    backend.summary(selName).then(s => { if (alive) setSummaries(m => ({ ...m, [selName]: s })); }).catch(() => { /* card falls back to the profile */ });
    if (!selRemote) return () => { alive = false; };
    const load = () => backend.health(selName)
      .then(h => { if (alive) setHealths(m => ({ ...m, [selName]: h })); })
      .catch(e => { if (alive) setHealths(m => ({ ...m, [selName]: { online: false, players: null, protocol: null, mode: null, error: errText(e) } })); });
    void load();
    const t = frozen ? 0 : window.setInterval(load, 30_000);
    return () => { alive = false; if (t) clearInterval(t); };
  }, [selName, selKey, selRemote, frozen]);   // selKey: the same profile name can move to another server, and this card is not that one's

  /** Signs in with the saved password and shows the fresh card (with the administration tab and the pilot editor in it). False: the password was refused. */
  const refreshCard = useCallback(async (name: string, serverKey: string, legacyServerKey: string | null, current: () => boolean): Promise<boolean> => {
    const r = await backend.refreshSummary(name, serverKey, legacyServerKey);
    if (r.savedPasswordRejected) {
      rejectedSaved.current.add(name);
      if (current()) setSavedRejected(true);
    }
    if (current() && r.summary) setSummaries(m => ({ ...m, [name]: r.summary }));
    return !r.savedPasswordRejected;
  }, []);

  const prevSel = useRef<string | null>(null);
  useEffect(() => {
    const isSwitch = prevSel.current !== null && prevSel.current !== selName;
    const first = prevSel.current === null;
    prevSel.current = selName;
    // A password typed for one profile never travels to another: cleared on every switch (and unbound at once, before the field re-renders).
    if (isSwitch) { setPwError(null); setPassword(""); passwordOwner.current = null; typedPassword.current = ""; }
    else if (first && typedPassword.current) passwordOwner.current = selName;   // the demo's preset field
    setSavedRejected(selName !== null && rejectedSaved.current.has(selName));
    if (!selKey) { setStored(null); return; }
    let alive = true;
    // Alarm status when the profile opens (also at launcher start): after the card refresh, so the two sign-ins never overlap.
    const alarmStatus = () => { if (alive && selName && selRemote) void readAlarm(selName, selKey, false); };
    backend.vaultHas(selKey, selLegacy)
      .then(has => {
        if (!alive) return;
        setStored(has); setRemember(has);
        // A saved password lets the card show who is on the profile without starting anything. After one 401 the
        // saved password is not tried again for this profile in this session (Rust blocks it too).
        if (!has || !selName || rejectedSaved.current.has(selName)) { if (has) alarmStatus(); else if (selName) setAlarms(m => ({ ...m, [selName]: { ...(m[selName] ?? ALARM_UNKNOWN), needsPassword: true } })); return; }
        refreshCard(selName, selKey, selLegacy, () => alive)
          .then(accepted => { if (accepted) alarmStatus(); })
          .catch(() => { /* the cached (stale) card stays */ });
      })
      .catch(() => { if (alive) setStored(false); });
    return () => { alive = false; };
  }, [selName, selKey, selLegacy, selRemote, readAlarm, refreshCard]);
  // #endregion

  // #region derived state
  const session = st?.session ?? IDLE_SESSION;
  const crashBanner = showCrashBanner(st?.crash, sel?.name ?? null, crashHidden) ? st!.crash! : null;
  const dismissCrash = () => { if (st?.crash) setCrashHidden(crashKey(st.crash)); };
  const sState = session.state;
  const [playPending, setPlayPending] = useBusyFlag(sState === "running", 180_000);
  const [stopPending, setStopPending] = useBusyFlag(sState === "idle" || sState === "stopped" || sState === "failed", 30_000);
  const [checkPending, setCheckPending] = useBusyFlag(false, 120_000);
  const checkIntent = checkPending || (DEMO_UI.checkIntent && sState === "checking");
  const selPilotSave = selName ? pilotSaves[pilotCacheKey] : undefined;
  const saveGate: Observed["saveGate"] = !sel ? null : selPilotSave === undefined ? "checking" : selPilotSave === null ? "failed"
    : !selPilotSave.found && !selPilotSave.developerOverride ? "missing" : null;
  const observed: Observed = { session, selected: sel, playPending, stopPending, checkPending, checkIntent, saveGate };
  const primary = derivePrimary(observed);
  const steps = st?.steps ?? [];
  const checks = st?.checks ?? [];
  const status = deriveStatus(observed, primary, steps, checks);
  const sessionBusy = BUSY_STATES.includes(sState) || playPending || stopPending || checkPending;
  const busy = sessionBusy || modsSaving || converting || oldPending;
  const liveProfile = sState === "running" ? session.profile : null;

  // Alarm status after the game process exits (a failed login is counted when the game closes): once, when neither the game process nor a
  // check/start of this launcher is active any more.
  const gameActive = gameRunning || BUSY_STATES.includes(sState);
  const wasGameActive = useRef(false);
  useEffect(() => {
    const ended = wasGameActive.current && !gameActive;
    wasGameActive.current = gameActive;
    if (ended && selName && selRemote) void readAlarm(selName, selKey, true);
  }, [gameActive, selName, selRemote, selKey, readAlarm]);

  // The server came up after this profile was opened (after a PC start, or with «Запустить»): read the card again, once per server start. Never
  // while a check, a game or the start command signs in (the server admits one sign-in per address at a time); a game start reads the card itself.
  const selOnline = selName ? healths[selName]?.online : undefined;
  const seenOffline = useRef<string | null>(null);
  useEffect(() => {
    if (selOnline === false) seenOffline.current = pilotCacheKey;
    if (!selOnline || seenOffline.current !== pilotCacheKey) return;
    if (gameRunning || sState === "running") { seenOffline.current = null; return; }
    if (sessionBusy || localAction || !stored || savedRejected || !selName || !selKey) return;
    seenOffline.current = null;
    refreshCard(selName, selKey, selLegacy, () => selNameRef.current === selName).catch(() => { /* the cached (stale) card stays */ });
  }, [selOnline, pilotCacheKey, gameRunning, sState, sessionBusy, localAction, stored, savedRejected, selName, selKey, selLegacy, refreshCard]);
  const checksOpen = checksOpenUser ?? (checkIntent || checks.some(c => c.status === "failed"));
  const checkingNow = checkPending || (checkIntent && sState === "checking");

  // The sidecar's selection can be null or point at a deleted / renamed profile; the UI then shows the first
  // profile and makes the sidecar agree (once per name, never while a session is busy).
  const syncedSel = useRef<string | null>(null);
  const selectedRaw = st?.selected ?? null;
  useEffect(() => {
    if (!selName || selectedRaw === selName || busy || syncedSel.current === selName) return;
    syncedSel.current = selName;
    backend.selectProfile(selName).catch(() => { /* the next state event shows the truth */ });
  }, [selName, selectedRaw, busy]);
  // #endregion

  // #region actions
  const onSelect = (name: string) => {
    if (busy) return;
    setSt(s => s ? { ...s, selected: name } : s);
    setWizardPrefill(null);
    setChecksOpenUser(null);
    backend.selectProfile(name).catch(e => { toast.error(errText(e)); void refresh(); });
  };

  const onStop = () => {
    setStopPending(true);
    backend.stopSession().catch(e => { setStopPending(false); toast.error(errText(e)); });
  };

  const onAdminRefused = useCallback(() => { if (sel) setAdminRefused(m => ({ ...m, [sel.name]: true })); setMainTab("run"); }, [sel]);
  const powerLocal = async (stop: boolean) => {
    if (!sel || !selKey || !healths[sel.name]?.canControlLocal || localAction || healths[sel.name].online !== stop) return;
    const name = sel.name;
    setLocalAction(stop ? "stop" : "start");
    try {
      const reply = await backend.admin({ name, serverKey: selKey, password: typedFor(name) || null,
        operation: stop ? "local.stop" : "local.start" });
      const status = await backend.health(name);
      setHealths(m => ({ ...m, [name]: status }));
      if (!reply.ok) {
        if (reply.status === 401) { setSavedRejected(true); rejectedSaved.current.add(name); }
        toast.error(reply.error || tr("Проверьте пароль администратора."));
        return;
      }
      if (status.online === stop) { toast.error(tr("Проверьте состояние сервера.")); return; }
      if (stop) { setMainTab("run"); toast.success(tr("Сервер остановлен")); return; }
      toast.success(tr("Сервер запущен"));   // the card is read again as soon as the server is seen online (seenOffline)
    } catch (e) { toast.error(errText(e)); }
    finally { setLocalAction(null); }
  };

  const onPlay = async (noticeSeen = false) => {
    if (!sel || primary.disabled || modsSaving) return;
    if (mainTab === "mods") setMainTab("run");
    // A server's experimental mods need a one-time «Понятно» (docs/mods/SERVER-MODS-S1.md 6, owner decision Q2).
    if (sel.remote && backend.serverModsNotice && !noticeSeen) {
      const notice = await backend.serverModsNotice(sel.name).catch(() => null);
      if (notice?.required && notice.text) { setModsNotice({ name: sel.name, text: notice.text }); return; }
    }
    let pw: string | null = null;
    if (sel.remote) {
      if (password && passwordOwner.current === sel.name) pw = password;
      else if (stored !== true || savedRejected) {
        setPwError(savedRejected ? tr("Сохранённый пароль не подошёл — введите новый") : tr("Введите пароль"));
        pwRef.current?.focus();
        return;
      }
    }
    setPwError(null);
    setPlayPending(true);
    try {
      await terminal.flush();
      const r = await backend.play({ name: sel.name, serverKey: sel.serverKey, legacyServerKey: sel.legacyServerKey, password: pw, remember: pw !== null && remember });
      if (r.ok) {
        if (r.warning) toast.error(r.warning);
        if (pw !== null && r.authenticated) { rejectedSaved.current.delete(sel.name); setSavedRejected(false); }
        if (sel.serverKey && pw !== null && remember) {
          const has = await backend.vaultHas(sel.serverKey, sel.legacyServerKey).catch(() => false);
          setStored(has);
        }
      } else if (sel.remote && !r.authenticated && r.message && /парол|password|401/i.test(r.message)) {
        if (pw === null) { rejectedSaved.current.add(sel.name); setSavedRejected(true); }
        setPwError(pw === null ? tr("Сохранённый пароль не подошёл") : r.message);
        pwRef.current?.focus();
      } else if (isLaunchCancelled(r.message)) {
        toast.info(tr("Запуск отменён"));
      }
    } catch (e) {
      toast.error(errText(e));
    } finally {
      setPlayPending(false);
    }
  };

  const onPrimary = () => { if (primary.kind === "stop") onStop(); else void onPlay(); };

  const onUiLanguage = async (language: UiLanguageSetting) => {
    if (language === uiSetting) return;
    try {
      await backend.setUiLanguage(language);
      await refresh();
    } catch (e) { toast.error(errText(e)); }
  };

  const onLanguage = async (language: Lang) => {
    if (!sel || busy) return;
    try {
      const changed = await backend.setLanguage(sel.name, language);
      const label = language ? langLabel(language) : tr("как в игре");
      toast.success(changed.length > 1 ? tr("Язык игры: {0} — для {1} серверов этого пилота", label, changed.length) : tr("Язык игры: {0}", label));
      await refresh();
    } catch (e) { toast.error(errText(e)); }
  };

  const onCoreChance = async (chance: number | null) => {
    if (!sel || busy) return;
    try {
      await backend.setCoreChance(sel.name, chance);
      toast.success(tr("Сохранено. Действует со следующего запуска игры."));
      await refresh();
    } catch (e) { toast.error(errText(e)); }
  };

  const onCheck = async () => {
    if (!sel || busy) return;
    if (mainTab === "mods") setMainTab("run");
    setCheckPending(true);
    setChecksOpenUser(true);
    try {
      const items = await backend.checkProfile(sel.name);
      setSt(s => s ? { ...s, checks: items } : s);
      const failed = items.filter(c => c.status === "failed");
      if (failed.length === 0) toast.success(tr("Проверка пройдена · {0} из {1}", items.length, items.length));
      else toast.error(tr("Проверка не пройдена: {0}", failed[0].title));
    } catch (e) {
      toast.error(errText(e));
    } finally {
      setCheckPending(false);
    }
  };

  const onSaveProfile = async (original: string | null, p: LaunchProfile) => {
    const view = original ? await backend.updateProfile(original, p, profiles.find(x => x.name === original)?.profile) : await backend.createProfile(p);
    setEditor(null);
    toast.success(original ? tr("Профиль «{0}» сохранён", view.name) : tr("Профиль «{0}» создан", view.name));
    // A new profile becomes the selected one; a renamed selected profile stays selected under its new name.
    if (!original || (original === selName && view.name !== original)) await backend.selectProfile(view.name).catch(() => { /* list still refreshes */ });
    await refresh();
  };

  const onDuplicate = async () => {
    if (!sel) return;
    try {
      const v = await backend.duplicateProfile(sel.name);
      toast.success(tr("Создан профиль «{0}»", v.name));
      await backend.selectProfile(v.name).catch(() => { /* ignore */ });
      await refresh();
    } catch (e) { toast.error(errText(e)); }
  };

  const onDelete = async () => {
    if (!sel) return;
    const name = sel.name;
    try {
      await backend.deleteProfile(name);
      setConfirm(null);
      toast.success(tr("Профиль «{0}» удалён", name));
      await refresh();
    } catch (e) { toast.error(errText(e)); }
  };

  const onForget = async () => {
    if (!selKey || !sel) return;
    try {
      await backend.vaultForget(selKey);
      // vault_has also finds a password saved by an older launcher under the legacy key; forget that one too.
      if (selLegacy && selLegacy !== selKey) await backend.vaultForget(selLegacy).catch(() => { /* may not exist */ });
      setStored(false);
      setRemember(false);
      setConfirm(null);
      rejectedSaved.current.delete(sel.name);
      setSavedRejected(false);
      toast.success(tr("Сохранённый пароль удалён из Windows"));
    } catch (e) { toast.error(errText(e)); }
  };

  const onCloseAnswer = async (action: CloseAction) => {
    setCloseAsk(false);
    try { await backend.confirmClose(action); }
    catch (e) { toast.error(errText(e)); }
  };

  const openSetup = async () => {
    try {
      const v = await backend.setup();
      setSetupView(v.completed ? await backend.setupNavigate("reopen") : v);
    } catch (e) { toast.error(errText(e)); }
  };

  /** Setup done: a profile for the chosen server is already selected by the sidecar. Registration opens (with that server filled in) only
   *  without any server profile (SetupView.registerNext): profiles carried over by an EDO Setup upgrade are ready to play. */
  const onSetupDone = async (v: SetupView) => {
    setSetupView(null);
    setWizardPrefill(null);
    const old = hasOld ? await convertOld() : null;
    if (old?.state === "done" && (old.commander || !v.server || v.server.knownProfile || v.registerNext)) return;
    void refresh(true);
    if (old?.state === "blocked") {   // the card says why; a registration form over it would lead to a second pilot
      if (v.server) setWizardPrefill({ address: v.server.address, pin: v.server.pin });
      toast.success(tr("Настройка завершена"));
      if (sel?.remote && old.message) toast.error(old.message);   // the card belongs to a profile that is not on screen
    } else if (v.server && v.registerNext) {
      setWizardPrefill({ address: v.server.address, pin: v.server.pin });
      setWizard(true);
    } else if (v.server?.knownProfile) toast.success(tr("Настройка завершена · профиль «{0}» готов к игре", v.server.knownProfile));
    else if (v.server) {
      setWizardPrefill({ address: v.server.address, pin: v.server.pin, keepFor: old?.profile ?? undefined });   // «Создать пилота» opens with the server just chosen
      toast.success(tr("Настройка завершена. Чтобы завести аккаунт на сервере {0}, нажмите «Создать пилота».", v.server.host));
    } else toast.success(tr("Настройка завершена"));
  };

  const onRegistered = (done: { commanderName: string } | null) => {
    setWizard(false);
    if (done || sel?.remote) setWizardPrefill(null);   // a cancelled first pilot keeps the server chosen in the checklist
    if (done) toast.success(tr("Командир {0} зарегистрирован", done.commanderName));
  };

  const onOpenFolder = () => {
    if (!sel) return;
    backend.openFolder(sel.profile.buildDirectory).catch(e => toast.error(errText(e)));
  };

  const onRestart = async () => {
    try {
      await backend.restartSidecar();
      if (!(await refresh())) toast.error(tr("Служба не запустилась. Попробуйте ещё раз."));
    } catch (e) { toast.error(errText(e)); }
  };
  // #endregion

  // Alarm mode: open = a new confirmation (dry run first); confirm = the rescue with this confirmation's requestId.
  const onAlarmOpen = async () => {
    if (!sel || !sel.remote) return;
    const target = { name: sel.name, serverKey: sel.serverKey, open: alarmOpenSeq.current + 1 };
    const openAction: AlarmAction = { type: "open", open: target.open, name: target.name };
    const opened = alarmDialogReducer(alarmDialogRef.current, openAction);
    if (opened.phase !== "loading") return;
    alarmOpenSeq.current = target.open;
    alarmDialogRef.current = opened;
    setAlarmFor(target);
    dispatchAlarm(openAction);
    const reply = await alarmCall(target.name, target.serverKey, "rescue", true, null) as AlarmReply<AlarmPlan>;
    if (reply.status === 404) setAlarms(m => ({ ...m, [target.name]: alarmAfterStatus(m[target.name] ?? ALARM_UNKNOWN, reply as AlarmReply<never>) }));
    // Tagged with this opening: dropped by the reducer if the dialog was closed and opened again (maybe for another profile) meanwhile.
    dispatchAlarm({ type: "planned", open: target.open, name: target.name, reply });
  };
  const onAlarmConfirm = async () => {
    if (!alarmFor) return;
    const action: AlarmAction = { type: "confirm", newId: newAlarmRequestId() };
    // Only from the plan or a retryable failure: a second press while executing must not send the rescue twice.
    if (alarmDialogRef.current.phase !== "plan" && alarmDialogRef.current.phase !== "failed") return;
    const next = alarmDialogReducer(alarmDialogRef.current, action);
    if (next.phase !== "executing") return;
    const target = alarmFor;
    if (target.name !== next.name || target.open !== next.open) return;
    alarmDialogRef.current = next;   // a double click in the same frame sees the executing state
    dispatchAlarm(action);
    const reply = await alarmCall(target.name, target.serverKey, "rescue", false, next.requestId) as AlarmReply<AlarmPlan>;
    dispatchAlarm({ type: "executed", open: target.open, name: target.name, reply });
    if (reply.ok) {
      setAlarmDismissed(m => ({ ...m, [target.name]: false }));
      void readAlarm(target.name, target.serverKey, false);
      // The card shows the new place and ship: read the summary again (Rust uses the saved password; nothing when none is saved).
      if (target.serverKey) backend.refreshSummary(target.name, target.serverKey, null)
        .then(r => { if (r.summary) setSummaries(m => ({ ...m, [target.name]: r.summary })); }).catch(() => { /* the card refreshes at the next start */ });
    } else if (reply.status === 404) {
      setAlarms(m => ({ ...m, [target.name]: alarmAfterStatus(m[target.name] ?? ALARM_UNKNOWN, reply as AlarmReply<never>) }));
    }
  };
  const onAlarmClose = () => dispatchAlarm({ type: "close" });

  // Demo screens (?demo=alarm-plan|done|error|unknown): open the dialog by itself, and confirm once where the screen shows the answer.
  const alarmDemoStep = useRef(0);
  useEffect(() => {
    if (!DEMO_UI.alarm || !sel || !sel.remote) return;
    if (alarmDemoStep.current === 0 && alarms[sel.name]?.availability === "available") { alarmDemoStep.current = 1; void onAlarmOpen(); }
    else if (alarmDemoStep.current === 1 && alarmDialog.phase === "plan" && DEMO_UI.alarm !== "alarm-plan") { alarmDemoStep.current = 2; void onAlarmConfirm(); }
  });

  const alarmCtx = sel ? alarmView(alarms[sel.name], { remote: sel.remote, gameRunning, sessionBusy: busy, dismissed: alarmDismissed[sel.name] === true }) : null;
  const alarmStatus = sel ? alarms[sel.name]?.status ?? null : null;
  const localTest = !!(selPilotSave?.localTestPilot && selRemote && selKey && !pilotSaveError);
  const canEditPilot = localTest || !!(selName && selRemote && selKey && summaries[selName]?.pilotEditor);
  const pilotSaveCard = localTest ? (
    <section className="gcard c-pilotsave">
      <div className="sec-title"><h2>{tr("Тест режим")}</h2></div>
      <button type="button" className="btn secondary lg test-pilot-open" disabled={busy || gameRunning}
        onClick={() => setTestEditor(pilotCacheKey)}>
        <Icon name="settings" />{busy || gameRunning ? tr("Доступно после выхода из игры") : tr("Изменить пилота")}
      </button>
    </section>
  ) : sel && (
    <PilotSaveCard sel={sel} save={selPilotSave} error={pilotSaveError} locked={busy} onSetFolder={setPilotFolder}
      onRecheck={() => setPilotSaveTick(t => t + 1)} />
  );
  const alarmOffer = alarmCtx?.offer && sel && (
    <AlarmOffer failures={alarmStatus?.loginFailures ?? 2} block={alarmCtx.block} onOpen={() => void onAlarmOpen()}
      onDismiss={() => setAlarmDismissed(m => ({ ...m, [sel.name]: true }))} />
  );

  const adminVisible = !!sel && sel.remote && summaries[sel.name]?.administrator === true && !adminRefused[sel.name];
  const showAdmin = adminVisible && mainTab === "admin";

  const winClass = `win${frozen ? " no-motion" : ""}`;
  // Rust waits for confirm_close even when the sidecar is down, so the popup is rendered in every branch.
  const closePopup = closeAsk && <CloseConfirm onAnswer={a => void onCloseAnswer(a)} />;

  if (unreachable) {
    return <div className={winClass}><Scene running={false} failed /><Unreachable onRestart={onRestart} />{closePopup}<Toasts /></div>;
  }
  if (!st) {
    return (
      <div className={winClass}>
        <Scene running={false} failed={false} />
        <div className="empty"><div className="empty-card"><span className="spin lg" style={{ color: "var(--accent)" }} /><p>{tr("Подключаемся к службе лаунчера…")}</p></div></div>
        {closePopup}
      </div>
    );
  }

  const updateBannerShown = updateBanner(updates.view, updates.dismissed) !== "none";
  const loadBanner = (st.loadError || st.notice || updateBannerShown) && (
    <>
      {updateBannerShown && <UpdateBanner updates={updates} gameRunning={gameRunning} />}
      {st.loadError && (
        <div className="banner" role="alert">
          <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
          <div style={{ minWidth: 0 }}>
            <div className="bt">{tr("Файл профилей не прочитан")}</div>
            <div className="bd sel-text">{st.loadError}</div>
          </div>
        </div>
      )}
      {st.notice && (
        <div className="banner warn" role="status">
          <span className="bi"><Icon name="alert" size={14} stroke={3} /></span>
          <div style={{ minWidth: 0 }}>
            <div className="bt">{tr("Не все профили поместились")}</div>
            <div className="bd sel-text">{st.notice}</div>
          </div>
        </div>
      )}
    </>
  );

  return (
    <div className={winClass}>
      <Scene running={gameRunning || primary.kind === "stop"} failed={status.tone === "bad"} />
      <PilotBar profiles={profiles} selected={selName} liveProfile={liveProfile} locked={busy} launcher={launcher}
        labelFor={p => pilotSaves[JSON.stringify([p.name, p.serverKey])]?.localTestPilot ? summaries[p.name]?.commander || p.name : p.name}
        onSelect={onSelect} onNew={() => setEditor("new")} onRegister={() => setWizard(true)} onSetup={() => void openSetup()} />

      <main className={`main role-${selServer?.role ?? "none"}${logOpen ? " with-log" : ""}`}>
        {sel ? (
          <>
            <Hero key={sel.name} sel={sel} summary={summaries[sel.name]} health={healths[sel.name]}
              local={{ pending: localAction, disabled: busy || gameRunning || modsSaving,
                run: stop => stop ? setStopTarget(selKey) : void powerLocal(false) }} />
            {stopTarget && stopTarget === selKey && (
              <ConfirmDialog title={tr("Остановить локальный сервер?")} icon="power" confirmLabel={tr("Остановить сервер")}
                body={tr("Сервер сохранит прогресс и завершит работу.")}
                hint={tr("Его можно снова запустить здесь.")}
                onCancel={() => setStopTarget(null)} onConfirm={async () => { setStopTarget(null); await powerLocal(true); }} />
            )}

            <div className="actions">
              <button className={`btn primary go${primary.kind === "stop" || primary.kind === "stopping" ? " stop" : ""}${primary.kind === "starting" || primary.kind === "stopping" ? " busy" : ""}`}
                disabled={primary.disabled || modsSaving} onClick={onPrimary} aria-live="polite">
                {primary.kind === "starting" || primary.kind === "stopping" ? <span className="spin lg" />
                  : primary.kind === "stop" ? <StopGlyph size={16} /> : <PlayGlyph size={18} />}
                {primary.label}
              </button>
              {primary.kind === "starting" && !stopPending && (
                <button className="btn ghost lg" onClick={onStop}>{tr("Отмена")}</button>
              )}
              <button className={`btn secondary lg${checkingNow ? " busy" : ""}`} onClick={onCheck} disabled={busy || !sel.remote}>
                {checkingNow ? <span className="spin" /> : <Icon name="check" size={16} stroke={2.2} />}
                {checkingNow ? tr("Проверка…") : tr("Проверить")}
              </button>
              <button type="button" className="btn secondary lg prefs-open" aria-haspopup="dialog" onClick={() => setPreferences(true)}>
                <Icon name="settings" size={17} />{tr("Настройки")}
              </button>
              {alarmCtx?.visible && (
                <AlarmButton status={alarmStatus} offer={alarmCtx.offer} block={alarmCtx.block} needsPassword={alarmCtx.needsPassword} onOpen={() => void onAlarmOpen()} />
              )}
              {gameRunning && (
                <span className="badge ok chip-live" title={tr("Процесс EliteDangerous64.exe запущен")}>
                  <StatusDot tone="ok" live /><span className="txt">{tr("Игра запущена")}</span>
                </span>
              )}
            </div>

            {sel.remote && <div className="main-tabs gd-tabs">
              <Segmented<typeof mainTab> className="sm" label={tr("Раздел")} value={mainTab === "admin" && !showAdmin ? "run" : mainTab}
                onChange={value => { if (!modsSaving) setMainTab(value); }}
                options={[{ value: "run", label: tr("Запуск") }, ...(adminVisible ? [{ value: "admin" as const, label: tr("Сервер") }] : []),
                  { value: "mods", label: tr("Моды") }]} />
              {selRemote && selKey && <button type="button" className="btn secondary gd-open" disabled={busy}
                onClick={()=>setAtlasProfile(pilotCacheKey)}>✦ {uiLanguage()==="ru"?"Галактика":"Galaxy"}</button>}
              {canEditPilot && !localTest && <button type="button" className="btn secondary gd-open test-pilot-open" aria-haspopup="dialog" disabled={busy || gameRunning}
                title={busy || gameRunning ? tr("Доступно после выхода из игры") : undefined} onClick={() => setTestEditor(pilotCacheKey)}>
                <Icon name="settings" size={14} />{tr("Редактор пилота")}
              </button>}
            </div>}

            {!sel.remote ? (
              <div className="content old-content">
                {loadBanner}
                <OldProfileCard sel={sel} working={profiles.find(p => p.remote) ?? null} locked={busy} converting={converting} note={oldNote}
                  onRetry={() => void convertOld()} onOpen={onSelect} onRegister={() => setWizard(true)}
                  onConnect={() => setEditor("edit")} onDelete={() => setConfirm("delete")} />
              </div>
            ) : mainTab === "mods" ? (
              <div className="content mods-content">
                {loadBanner}
                <ProfileMods key={pilotCacheKey} name={sel.name} onWriting={setModsSaving}
                  locked={gameRunning || sState === "running" ? tr("Моды меняются, только когда игра закрыта")
                    : sessionBusy ? tr("Дождитесь конца проверки или запуска") : null} />
              </div>
            ) : showAdmin ? (
              <div className="content admin-content">
                {loadBanner}
                <ServerTab key={sel.name} sel={sel} password={typedFor(sel.name)} frozen={frozen} onRefused={onAdminRefused} />
              </div>
            ) : (
            <div className="content">
              {loadBanner}
              {alarmOffer}
              <div className="col col-a">
                    {(!selPilotSave?.localTestPilot || stored === false || savedRejected) && <LoginCard sel={sel} password={password} setPassword={v => { passwordOwner.current = sel.name; setPassword(v); if (pwError) setPwError(null); }}
                      stored={stored} rejected={savedRejected} remember={remember} setRemember={setRemember} pwError={pwError} locked={busy}
                      onForget={() => setConfirm("forget")} onForgetRejected={() => void onForget()} onEnter={() => { if (primary.kind === "play") void onPlay(); }} inputRef={pwRef} />}
                    <TerminalCard terminal={terminal} locked={busy} onOpen={() => setPreferences(true)} />
              </div>
              <div className="col col-b">
                <StartSteps sel={sel} session={session} steps={steps} checks={checks} checksOpen={checksOpen}
                    setChecksOpen={v => setChecksOpenUser(v)} checkOnly={checkIntent} logOpen={logOpen} onOpenLog={() => setLogOpen(true)}
                    crash={crashBanner} onCrashReport={() => setCrashReport(true)} onDismissCrash={dismissCrash} />
              </div>
              <div className="col col-c">
                {/* The pilot save card (release S1 gate) goes first while it blocks «Играть», so the fix is in view without scrolling. */}
                {(saveGate === "missing" || saveGate === "failed") && pilotSaveCard}
                <ProfileCard sel={sel} locked={busy} onEdit={() => setEditor("edit")} onDuplicate={onDuplicate} onDelete={() => setConfirm("delete")}
                  onOpenFolder={onOpenFolder} onLanguage={l => void onLanguage(l)} onCoreChance={c => void onCoreChance(c)} />
                {saveGate !== "missing" && saveGate !== "failed" && pilotSaveCard}
              </div>
            </div>
            )}

            {logOpen && <LogDrawer lines={st.log} onClose={() => setLogOpen(false)} onCrashReport={() => setCrashReport(true)} />}
          </>
        ) : (
          <>
            {loadBanner && <div className="empty-banners">{loadBanner}</div>}
            <div className="main-empty">
              <div className="empty-card">
                <h2>{tr("Профилей пока нет")}</h2>
                <p>{tr("Создайте пилота для новой игры или добавьте профиль для существующего аккаунта.")}</p>
                <div className="empty-acts">
                  <button className="btn primary lg" onClick={() => void openSetup()}><Icon name="shield" size={17} />{tr("Настройка")}</button>
                  <button className="btn secondary lg" onClick={() => setWizard(true)}><Icon name="userPlus" size={17} />{tr("Создать пилота")}</button>
                  <button className="btn secondary lg" onClick={() => setEditor("new")}><Icon name="plus" size={16} stroke={2.2} />{tr("Добавить профиль")}</button>
                </div>
              </div>
            </div>
          </>
        )}
      </main>

      <TransportBar status={status} session={session}
        uiLanguage={uiSetting} onUiLanguage={l => void onUiLanguage(l)}
        logOpen={logOpen} toggleLog={() => setLogOpen(v => !v)} frozen={frozen} />

      {editor && (
        <ProfileEditor
          key={editor === "edit" ? `edit:${sel?.name}` : "new"}
          initial={editor === "edit" ? sel?.profile ?? null : null}
          taken={profiles.map(p => p.name).filter(n => !(editor === "edit" && n === sel?.name))}
          onSave={onSaveProfile} onCancel={() => setEditor(null)}
          showErrors={DEMO_UI.scenario === "new"} />
      )}
      {crashReport && <CrashReportDialog onClose={() => setCrashReport(false)} />}
      {modsNotice && (
        <ConfirmDialog title={tr("Экспериментальные моды сервера")} icon="alert" confirmLabel={tr("Понятно")}
          body={<>{modsNotice.text}</>}
          hint={tr("Это сообщение показывается один раз для этого сервера. Без согласия играть на нём нельзя.")}
          onConfirm={async () => {
            const name = modsNotice.name;
            try { await backend.acknowledgeServerMods!(name); }
            catch (e) { toast.error(errText(e)); setModsNotice(null); return; }
            setModsNotice(null);
            if (sel?.name === name) void onPlay(true);
          }} onCancel={() => setModsNotice(null)} />
      )}
      {confirm === "delete" && sel && (
        <ConfirmDialog title={tr("Удалить профиль?")} confirmLabel={tr("Удалить")}
          body={<>{tr("Профиль")} <span className="hl" title={sel.name}>{sel.name}</span> {tr("исчезнет из списка.")}</>}
          hint={!sel.remote ? tr("Папка со старыми сохранениями этого профиля останется на диске.") : isGeneratedPilot(sel.profile.remoteSolo?.email)
            ? tr("Командир и сохранения на сервере останутся, пароль тоже останется в Windows. Чтобы вернуть профиль, подключите его к этому серверу с почтой {0}.", sel.profile.remoteSolo?.email ?? "")
            : tr("Командир и сохранения на сервере останутся. Сохранённый пароль будет удалён из Windows, если он не нужен другому профилю.")}
          onConfirm={onDelete} onCancel={() => setConfirm(null)} />
      )}
      {confirm === "forget" && sel && (
        <ConfirmDialog title={tr("Забыть пароль?")} confirmLabel={tr("Забыть")} icon="key"
          body={<>{tr("Пароль для")} <span className="hl" title={sel.profile.remoteSolo?.email ?? ""}>{sel.profile.remoteSolo?.email ?? sel.name}</span> {tr("будет удалён из Windows.")}</>}
          hint={tr("Профили с той же почтой и сервером тоже перестанут входить сами. При следующем запуске пароль нужно будет ввести.")}
          onConfirm={onForget} onCancel={() => setConfirm(null)} />
      )}
      {preferences && sel && (
        <LaunchSettings sel={sel} terminal={terminal} locked={busy || gameRunning} uiLanguage={uiSetting} updates={backend.checkUpdate ? updates : undefined} backend={backend}
          onUiLanguage={l => void onUiLanguage(l)} onLanguage={l => void onLanguage(l)} onClose={() => { void terminal.flush(); setPreferences(false); }}
          onEdit={() => { void terminal.flush(); setPreferences(false); setEditor("edit"); }} />
      )}
      {atlasProfile&&atlasProfile===pilotCacheKey&&selName&&selKey&&selRemote&&<GalaxyDirector key={pilotCacheKey}
        call={request=>backend.director(selName,selKey,localTest?null:typedFor(selName)||null,request)}
        busy={busy||gameRunning} ru={uiLanguage()==="ru"} onClose={()=>setAtlasProfile(null)}/>}
      {selName && selKey && testEditor === pilotCacheKey && (
        <TestPilotEditor name={selName} serverKey={selKey} password={localTest ? null : typedFor(selName) || null} test={localTest}
          locked={busy || gameRunning} onClose={() => setTestEditor(null)}
          onRejected={() => { rejectedSaved.current.add(selName); setSavedRejected(true); }}
          onSaved={async () => {
            setTestEditor(null);
            setPilotSaveTick(t => t + 1);
            toast.success(tr("Изменения пилота сохранены"));
            await refresh(true);
            try {
              // The sidecar already refreshed the card on a successful save. Read its cache without a second login.
              const result = await backend.summary(selName);
              if (result) setSummaries(m => ({ ...m, [selName]: result }));
              else toast.info(tr("Карточка командира обновится при следующем входе."));
            } catch { toast.info(tr("Карточка командира обновится при следующем входе.")); }
          }} />
      )}
      {alarmDialog.phase !== "closed" && (
        <AlarmDialogView state={alarmDialog} block={alarmCtx?.block ?? null} onConfirm={() => void onAlarmConfirm()} onClose={onAlarmClose} />
      )}
      {wizard && (
        <RegisterWizard template={sel} prefill={wizardPrefill} forced={DEMO_UI.wizard} frozen={frozen} onClose={onRegistered}
          openRegistration={!wizardPrefill && sel && sel.serverKey && adminVisible ? () => backend.admin({
            name: sel.name, serverKey: sel.serverKey, password: typedFor(sel.name) || null,
            operation: "registration", arguments: { accepting: true },
          }) : undefined} />
      )}
      {setupView && !wizard && (
        <SetupWizard key="setup" initial={setupView} onClose={() => { setSetupView(null); if (hasOld) void convertOld(); }} onDone={v => void onSetupDone(v)} />
      )}
      {closePopup}
      <Toasts />
    </div>
  );
}

//#endregion
