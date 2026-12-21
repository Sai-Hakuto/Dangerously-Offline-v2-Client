// Profile-local packages share one endpoint. Omitting enabled is deliberate on DELETE.
export type ModId = { id: string; version: string };
export type ModAction = File | (ModId & ({ enabled: boolean } | { enabled?: never }));
export type ProfileMod = ModId & {
  title: string;
  description?: string | null;
  author?: string | null;
  enabled: boolean;
  compatible?: boolean;
  reason?: string | null;
  conflicts?: string[] | null;
};
export type ModsView = {
  mods: ProfileMod[];
  pending: boolean;
  available?: boolean;
  canRemove?: boolean;
  legacy?: boolean;
  message?: string | null;
  build?: string | null;
};

export function modMethod(action?: ModAction) {
  if (!action) return "GET";
  if (action instanceof File) return "POST";
  return "enabled" in action ? "PUT" : "DELETE";
}

export function packageIssue(file: Pick<File, "name" | "size">, legacy = false) {
  if (!/\.edomod$/i.test(file.name)) return "extension";
  if (file.size === 0) return "empty";
  if (file.size > (legacy ? 256 * 1024 : 64 * 1024 * 1024)) return "size";
  return null;
}

// Even an incompatible or conflicting mod must be possible to turn off.
export function canToggleMod(mod: ProfileMod) {
  return mod.enabled || (mod.compatible !== false && !mod.conflicts?.length);
}
