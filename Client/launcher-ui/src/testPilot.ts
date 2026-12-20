/** Versioned edits of a single local save. All IDs are opaque strings, including system IDs above 2^53. */
export const balances = { credits: 9_000_000_000_000, arx: 1_000_000_000, mercCoins: 1_000_000_000 };
export type Balance = keyof typeof balances;
export type MaterialGroup = "raw" | "manufactured" | "encoded" | "goods" | "assets" | "data";
export interface NamedItem { id: string; name: string }
export interface PilotSystem extends NamedItem { stations: NamedItem[]; spaceAvailable?: boolean }
export interface PilotSnapshot {
  ok: true;
  version: string;
  name: string;
  resources: Record<Balance, number> & {
    materials: (NamedItem & { group: MaterialGroup; count: number; max: number })[];
  };
  navigation: {
    shipId: string; ships: NamedItem[]; systemId: string; systemName: string;
    docked: boolean; stationId: string; stationName: string; systems: (NamedItem & { permit: boolean })[];
  };
}
export interface PilotChanges {
  name?: string;
  resources?: Partial<Record<Balance, number>> & { materials?: { id: string; count: number }[] };
  navigation?: { shipId?: string; location?: { systemId: string; docked: boolean; stationId?: string }; unlockSystems?: string[] };
}
export type PilotRequest = { action: "read" } | { action: "search"; query: string } | { action: "save"; version: string; changes: PilotChanges };
export type PilotReply = PilotSnapshot | { ok: true; results: PilotSystem[] } | { ok: false; message?: string; error?: string; code?: string };
export interface PilotDraft {
  name: string;
  money: Record<Balance, string>;
  materials: Map<string, string>;
  shipId: string;
  system: PilotSystem;
  stationId: string;
  unlock: Map<string, string>;
}

export function draftOf(s: PilotSnapshot): PilotDraft {
  const nav = s.navigation;
  const stationId = nav.docked ? nav.stationId : "";
  return {
    name: s.name, shipId: nav.shipId, stationId,
    system: { id: nav.systemId, name: nav.systemName, stations: stationId ? [{ id: stationId, name: nav.stationName }] : [] },
    money: { credits: String(s.resources.credits), arx: String(s.resources.arx), mercCoins: String(s.resources.mercCoins) },
    materials: new Map(), unlock: new Map(),
  };
}

export function validCount(raw: string, max: number): boolean {
  return /^\d+$/.test(raw) && Number.isSafeInteger(Number(raw)) && Number(raw) <= max;
}

export function groupCapacity(s: PilotSnapshot, d: PilotDraft, group: MaterialGroup) {
  const items = s.resources.materials.filter(item => item.group === group);
  const shared = group === "goods" || group === "assets" || group === "data";
  const max = shared ? items[0]?.max ?? 0 : items.reduce((n, m) => n + m.max, 0);
  const used = items.reduce((n, m) => n + Number(d.materials.get(m.id) ?? m.count), 0);
  return { shared, used, max, items };
}

/** Top up only the chosen category. Odyssey categories share storage. Never lower an existing count. */
export function fillGroup(s: PilotSnapshot, d: PilotDraft, group: MaterialGroup) {
  const { shared, used, max, items } = groupCapacity(s, d, group);
  const values = new Map(d.materials);
  if (!items.length || used >= max || items.some(m => !validCount(values.get(m.id) ?? String(m.count), m.max))) return values;
  if (!shared) {
    for (const item of items) values.set(item.id, String(item.max));
    return values;
  }
  const counts = items.map(item => ({ id: item.id, count: Number(values.get(item.id) ?? item.count) }));
  let free = max - used;
  while (free > 0) {
    const lowest = Math.min(...counts.map(item => item.count));
    for (const item of counts) if (item.count === lowest && free > 0) { item.count++; free--; }
  }
  for (const item of counts) values.set(item.id, String(item.count));
  return values;
}

export function validCommander(name: string): boolean {
  return name.length >= 3 && name.length <= 32 && !name.includes("  ")
    && /^[\p{L}\p{N}][\p{L}\p{N} ._'-]*[\p{L}\p{N}]$/u.test(name);
}

/** A failed validation blocks the entire request. Never silently drop an invalid field from a save. */
export function pilotChanges(s: PilotSnapshot, d: PilotDraft) {
  const changes: PilotChanges = {};
  const resources: NonNullable<PilotChanges["resources"]> = {};
  const navigation: NonNullable<PilotChanges["navigation"]> = {};
  const invalid = new Set<"name" | "money" | "materials" | "limit" | "navigation" | MaterialGroup>();
  const nav = s.navigation;
  if (d.name !== s.name) {
    if (!validCommander(d.name)) invalid.add("name");
    else changes.name = d.name;
  }
  for (const key of Object.keys(balances) as Balance[]) {
    if (d.money[key] === String(s.resources[key])) continue;
    if (!validCount(d.money[key], balances[key])) invalid.add("money");
    else if (Number(d.money[key]) !== s.resources[key]) resources[key] = Number(d.money[key]);
  }
  for (const item of s.resources.materials) {
    const raw = d.materials.get(item.id);
    if (raw === undefined || raw === String(item.count)) continue;
    if (!validCount(raw, item.max)) invalid.add("materials");
    else if (Number(raw) !== item.count) (resources.materials ??= []).push({ id: item.id, count: Number(raw) });
  }
  if ((resources.materials?.length ?? 0) > 512) invalid.add("limit");
  for (const group of ["goods", "assets", "data"] as const) {
    if (!s.resources.materials.some(m => m.group === group && d.materials.has(m.id))) continue;
    const { used, max } = groupCapacity(s, d, group);
    if (used > max) invalid.add(group);
  }
  if (Object.keys(resources).length) changes.resources = resources;
  if (d.shipId !== nav.shipId) {
    if (!nav.ships.some(ship => ship.id === d.shipId)) invalid.add("navigation");
    else navigation.shipId = d.shipId;
  }
  if (d.system.id !== nav.systemId || d.stationId !== (nav.docked ? nav.stationId : "")) {
    if (!d.system.id || (!d.stationId && d.system.spaceAvailable === false)
      || (d.stationId && !d.system.stations.some(station => station.id === d.stationId))) invalid.add("navigation");
    else navigation.location = d.stationId ? { systemId: d.system.id, docked: true, stationId: d.stationId }
      : { systemId: d.system.id, docked: false };
  }
  const permitted = new Set(nav.systems.filter(system => system.permit).map(system => system.id));
  const unlock = [...d.unlock.keys()].filter(id => !permitted.has(id));
  if (unlock.length > 32) invalid.add("navigation");
  if (unlock.length) navigation.unlockSystems = unlock;
  if (Object.keys(navigation).length) changes.navigation = navigation;
  return { changes, invalid, dirty: invalid.size > 0 || !!Object.keys(changes).length };
}
