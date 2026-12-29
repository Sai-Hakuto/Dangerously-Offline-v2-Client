// The signed update channel in the window (docs/release/UPDATE-CHANNEL-SPEC.md): GET /api/update, POST /api/update/{check,download,install},
// and the opt-in test channel (docs/release/TEST-CHANNEL-SPEC.md): POST /api/update/channel.
// Pure logic only (no React, no tr): App.tsx renders the banner and the Settings section from these functions, and update.test.ts
// covers them (node --test, no DOM runner exists).

/** The sidecar's phases (UpdateService.UpdateView.Phase). */
export type UpdatePhase = "disabled" | "idle" | "checking" | "upToDate" | "available" | "downloading" | "verifying" | "extracting"
  | "ready" | "failed" | "starting" | "started";

/** A newer public build, a build of the test channel, or the public build again for a player on a test build. */
export type UpdateKind = "update" | "test" | "return";

export interface UpdateOffer {
  kind: UpdateKind;
  label: string; commit: string; releaseUtc: string; publishedUtc: string;
  notesRu: string | null; notesEn: string | null; size: number; launcherSupported: boolean;
}

export interface UpdateView {
  phase: UpdatePhase; configured: boolean; channel: string | null; currentReleaseUtc: string | null; offer: UpdateOffer | null;
  received: number; total: number; error: string | null; lastCheckUtc: string | null; canInstall: boolean; installNote: string | null;
  /** The player's tick; a test build runs; the public build of the last check; what the check says about test builds or the way back. */
  testChannel: boolean; onTestBuild: boolean; publicLabel: string | null; testNote: string | null;
}

export interface UpdateInstallReply { started: boolean; message: string }

/** The native host selects Setup. Never close the launcher on a refusal or transport error. */
export async function openUninstallDialog(open: () => Promise<UpdateInstallReply>, close: () => Promise<void>) {
  const reply = await open();
  if (reply.started !== true) throw new Error(reply.message);
  await close();
}

/** The background download is working: the window polls GET /api/update every second. */
export function updatePolling(view: UpdateView | null): boolean {
  return !!view && (view.phase === "downloading" || view.phase === "verifying" || view.phase === "extracting");
}

/** What the banner shows: nothing, an offer («Скачать и установить»), progress, the ready bundle («Установить сейчас»), a failed download
 *  (try again), or an offer to install by hand (this launcher cannot install it itself). Hidden for a dismissed offer until it changes. */
export type UpdateBannerKind = "none" | "available" | "busy" | "ready" | "failed" | "manual" | "started";

export function updateBanner(view: UpdateView | null, dismissedCommit: string | null): UpdateBannerKind {
  if (!view || !view.configured || !view.offer) return "none";
  if (updatePolling(view)) return "busy";
  if (view.phase === "ready" || view.phase === "starting") return "ready";
  // Setup started but this window is still open (the close failed or Setup was cancelled): say so and allow starting it again.
  if (view.phase === "started") return "started";
  if (dismissedCommit === view.offer.commit) return "none";
  if (!view.canInstall) return "manual";
  return view.phase === "failed" ? "failed" : "available";
}

/** The notes in the window's language: Russian for "ru", otherwise English; the other one when only one is given. */
export function updateNotes(offer: UpdateOffer | null, language: string): string | null {
  if (!offer || offer.kind === "return") return null;   // the way back is not news
  const ru = offer.notesRu?.trim() || null, en = offer.notesEn?.trim() || null;
  return language === "ru" ? ru ?? en : en ?? ru;
}

/** Download progress 0..100 (null before the size is known). */
export function updateProgress(view: UpdateView | null): number | null {
  if (!view || view.total <= 0) return null;
  return Math.max(0, Math.min(100, Math.floor((view.received / view.total) * 100)));
}

/** "1.4" for 1.4 GiB, "650" for 650 MiB: the number part of a size; the caller adds the translated unit (gb = true: GB). */
export function updateSize(bytes: number): { value: string; gb: boolean } {
  const gib = bytes / 1073741824;
  if (gib >= 1) return { value: gib.toFixed(1), gb: true };
  return { value: String(Math.max(1, Math.round(bytes / 1048576))), gb: false };
}
