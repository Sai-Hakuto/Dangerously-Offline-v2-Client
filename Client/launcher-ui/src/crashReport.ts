// Crash report (docs/release/CRASH-REPORT-SPEC.md): the sidecar's shapes and the pure rules the banner and the dialog render from.
// No i18n import here (node --test cannot load the JSON catalogues): texts are chosen in App.tsx from the codes these functions return.

/** The last game run when it ended in a crash (LauncherState.crash; the sidecar's CrashRunView). Null while a run is active. */
export interface CrashRunView {
  profile: string; at: string; crashed: boolean; exitCode: number | null; gameExitCode: string | null; dumps: number;
  /** "minidump" | "game-exception" | "bootstrapper-exit" */
  reasons: string[];
}

/** One file the report can hold. `id` is all the build request names: paths never leave the sidecar. */
export interface CrashReportItem { id: string; kind: "launcher" | "log" | "dump" | string; name: string; bytes: number; scrubbed: boolean; included: boolean; note: string | null }
export interface CrashReportOmission { name: string; code: string; text: string }
export interface CrashReportPreview { planId: string; folder: string; run: CrashRunView | null; items: CrashReportItem[]; omitted: CrashReportOmission[]; limitBytes: number }
export interface CrashReportFile { name: string; kind: string; bytes: number; scrubbed: boolean }
export interface CrashReportResult { path: string; folder: string; fileName: string; bytes: number; files: CrashReportFile[]; omitted: CrashReportOmission[] }

/** The banner's identity: dismissing it hides this crash only, a later one shows again. */
export function crashKey(crash: CrashRunView): string { return `${crash.profile}\u0000${crash.at}`; }

/** The «Игра аварийно закрылась» banner: a crash of the selected profile, no run active (the sidecar sends null then), not dismissed. */
export function showCrashBanner(crash: CrashRunView | null | undefined, selected: string | null, dismissed: string | null): crash is CrashRunView {
  return !!crash && crash.crashed && crash.profile === selected && crashKey(crash) !== dismissed;
}

/** What the crash banner names as the cause, most telling first: the game's exception code, else the dump, else the loader's code. */
export type CrashCause = { kind: "exception"; code: string } | { kind: "dump"; count: number } | { kind: "exit"; code: number } | { kind: "unknown" };
export function crashCause(crash: CrashRunView): CrashCause {
  if (crash.reasons.includes("game-exception") && crash.gameExitCode) return { kind: "exception", code: crash.gameExitCode };
  if (crash.reasons.includes("minidump") && crash.dumps > 0) return { kind: "dump", count: crash.dumps };
  if (crash.reasons.includes("bootstrapper-exit") && crash.exitCode !== null) return { kind: "exit", code: crash.exitCode };
  return { kind: "unknown" };
}

/** The ticks the dialog opens with: only scrubbed files are eligible for preselection. */
export function initialSelection(items: readonly CrashReportItem[]): Set<string> {
  return new Set(items.filter(i => i.included && i.scrubbed && i.kind !== "dump").map(i => i.id));
}

export function toggleSelection(selection: ReadonlySet<string>, id: string): Set<string> {
  const next = new Set(selection);
  if (!next.delete(id)) next.add(id);
  return next;
}

/** The ids sent to POST /api/crash-report, in the preview's order (only ids the preview listed). */
export function selectedIds(items: readonly CrashReportItem[], selection: ReadonlySet<string>): string[] {
  return items.filter(i => selection.has(i.id)).map(i => i.id);
}

/** The uncompressed size of the ticked files (the zip is smaller: text compresses well). */
export function selectionBytes(items: readonly CrashReportItem[], selection: ReadonlySet<string>): number {
  return items.reduce((sum, i) => sum + (selection.has(i.id) ? i.bytes : 0), 0);
}

/** A size as a number and a unit code (the unit word is translated in App.tsx). */
export type SizeUnit = "B" | "KB" | "MB" | "GB";
export function formatSize(bytes: number): { amount: string; unit: SizeUnit } {
  const n = Math.max(0, Number.isFinite(bytes) ? bytes : 0);
  if (n < 1024) return { amount: String(Math.round(n)), unit: "B" };
  const units: SizeUnit[] = ["KB", "MB", "GB"];
  let value = n / 1024, i = 0;
  while (value >= 1024 && i < units.length - 1) { value /= 1024; i++; }
  return { amount: value >= 100 ? String(Math.round(value)) : value.toFixed(1).replace(/\.0$/, ""), unit: units[i] };
}
