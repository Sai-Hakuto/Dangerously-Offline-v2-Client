import { test } from "node:test";
import assert from "node:assert/strict";
import { balances, draftOf, fillGroup, pilotChanges, validCommander, validCount, type PilotSnapshot } from "./testPilot.ts";

const pilot: PilotSnapshot = {
  ok: true, name: "TestPilot-a13", version: "v1",
  resources: { credits: 12, arx: 3, mercCoins: 18, materials: [
    { group: "raw", id: "1", name: "Iron", count: 20, max: 300 },
    { group: "raw", id: "2", name: "Antimony", count: 2, max: 100 },
    { group: "assets", id: "3", name: "A", count: 700, max: 999 },
    { group: "assets", id: "4", name: "B", count: 1, max: 999 },
    { group: "assets", id: "5", name: "C", count: 0, max: 999 },
  ] },
  navigation: { shipId: "11", ships: [{ id: "11", name: "Python" }, { id: "12", name: "Cobra" }],
    systemId: "10", systemName: "Sol", docked: true, stationId: "20", stationName: "Galileo",
    systems: [{ id: "10", name: "Sol", permit: true }] }
};

test("A rename or ship switch does not move the pilot or overwrite resources", () => {
  const draft = draftOf(pilot);
  assert.equal(pilotChanges(pilot, draft).dirty, false);
  draft.name = "Test Pilot";
  draft.shipId = "12";
  assert.deepEqual(pilotChanges(pilot, draft).changes, { name: "Test Pilot", navigation: { shipId: "12" } });
  for (const name of [" A", "имя  пилота", "Bob!", "Pilot-", ".CMDR", "A".repeat(33)]) assert.equal(validCommander(name), false);
  assert.ok(validCommander(draft.name));
});

test("Currency limits include zero and reject blanks, decimals, unsafe numbers and exponential notation", () => {
  for (const max of Object.values(balances)) {
    for (const value of ["", " ", "-1", "1.1", "2e4", "9007199254740992", String(max + 1)]) assert.equal(validCount(value, max), false);
    for (const value of ["0", String(max)]) assert.ok(validCount(value, max));
  }
  const draft = draftOf(pilot);
  draft.money.credits = "0";
  draft.money.arx = "003";
  assert.deepEqual(pilotChanges(pilot, draft).changes, { resources: { credits: 0 } });
});

test("Engineering limits are individual, Odyssey storage is shared and existing quantities are preserved", () => {
  const draft = draftOf(pilot);
  draft.materials = fillGroup(pilot, draft, "raw");
  assert.deepEqual(pilotChanges(pilot, draft).changes.resources?.materials, [{ id: "1", count: 300 }, { id: "2", count: 100 }]);
  draft.materials = fillGroup(pilot, draft, "assets");
  assert.equal(draft.materials.get("3"), "700");
  assert.equal(draft.materials.get("4"), "150");
  assert.equal(draft.materials.get("5"), "149");
  assert.equal(pilotChanges(pilot, draft).invalid.size, 0);
  draft.materials.set("5", "150");
  assert.ok(pilotChanges(pilot, draft).invalid.has("assets"));
  draft.materials.set("1", "301");
  assert.ok(pilotChanges(pilot, draft).invalid.has("materials"));
});

test("Unlock is additive. In-space moves omit stationId and preserve opaque IDs", () => {
  const draft = draftOf(pilot);
  draft.unlock.set("10", "Sol").set("9007199254740993", "Elsewhere");
  draft.stationId = "";
  draft.system = { id: "9007199254740993", name: "Elsewhere", stations: [] };
  assert.deepEqual(pilotChanges(pilot, draft).changes, { navigation: {
    location: { systemId: "9007199254740993", docked: false }, unlockSystems: ["9007199254740993"]
  } });
  draft.system.spaceAvailable = false;
  assert.ok(pilotChanges(pilot, draft).invalid.has("navigation"));
  draft.stationId = "20";
  assert.ok(pilotChanges(pilot, draft).invalid.has("navigation"));
  draft.system.stations.push({ id: "20", name: "Port" });
  assert.equal(pilotChanges(pilot, draft).invalid.size, 0);
  for (let i = 0; i < 32; i++) draft.unlock.set("unlock-" + i, "New");
  assert.ok(pilotChanges(pilot, draft).invalid.has("navigation"));
});
