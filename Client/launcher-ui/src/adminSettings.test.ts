import assert from "node:assert/strict";
import test from "node:test";
import { readFileSync } from "node:fs";
import { adminAvailability, baseValue, boolValue, chosenValue, displayValue, invalidDraft, optionLabel, readOnlyHint, settingContext, settingOptions, writeBool } from "./adminSettings.ts";

import type { AdminSetting } from "./adminSettings.ts";

const t = (s: string, ...args: unknown[]) => s.replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)]));
const pricing: AdminSetting = { name: "EDO_ENGINEER_PRICING", kind: "enum", value: "coins", default: "coins", values: ["coins", "credits"],
  group: "engineering", title: "Pricing", description: "", location: "settings", restartRequired: true, required: false, editable: true };
test("mission payouts expose both price models with distinct help", () => {
  const payout = { ...pricing, name: "online.missions.payout", default: "balanced", value: null, values: ["balanced", "vanilla-like"] };
  assert.equal(optionLabel(payout, "balanced", t), "Баланс EDO");
  assert.equal(optionLabel(payout, "vanilla-like", t), "Как в оригинале");
  const help = settingOptions(payout, t);
  assert.deepEqual(help.map(v => v.literal), payout.values);
  assert.match(help[1].effect, /Принятые задания/);
});

const settings: AdminSetting = { ...pricing, name: "EDO_ZONE_FLOW_45", kind: "bool", location: "settings", default: "false", values: ["1"], value: "1" };

test("coin payment is not ARX, states the exact conversion, and leaves the material requirement intact", () => {
  const input = structuredClone(pricing);
  const [a, b] = settingOptions(input, t);
  assert.match(a.effect, /монеты наёмника/);
  assert.match(a.effect, /ARX/);
  assert.match(b.effect, /1 000 000/);
  assert.match(b.effect, /10 000 000/);
  assert.match(settingContext(input, t) ?? "", /материалы/);
  assert.equal(optionLabel(input, "coins", t), "Монеты наёмника");
  assert.equal(displayValue(input, null, t), "Монеты наёмника");
  assert.deepEqual(input, pricing);
});

test("clearing a staged value, current value, and draft are distinct", () => {
  const row = { ...pricing, value: "credits", pending: { value: null } };
  assert.equal(baseValue(row), null);
  assert.equal(chosenValue(row, {}), null);
  assert.equal(chosenValue(row, { [row.name]: "coins" }), "coins");
  assert.equal(chosenValue(pricing, { [row.name]: null }), null);
});

test("switch round trip preserves original representation, including explicit defaults and pending resets", () => {
  const rows: AdminSetting[] = [
    settings, { ...settings, default: "true", values: ["0", "false", "off"], value: "1" },
    { ...settings, default: "true", values: ["0"], value: "off" },
    { ...settings, pending: { value: null } }, { ...settings, value: null },
    { ...settings, location: "server", value: null }, { ...settings, location: "server", value: "false" },
  ];
  for (const row of rows) {
    const before = boolValue(row, baseValue(row));
    const changed = writeBool(row, !before);
    assert.notEqual(changed, undefined);
    assert.equal(boolValue(row, changed ?? null), !before, JSON.stringify(row));
    assert.equal(writeBool(row, before), undefined);
  }
  assert.equal(writeBool({ ...settings, value: null }, true), "1");
  assert.equal(writeBool({ ...settings, default: "true", values: ["0"], value: null }, false), "0");
  assert.equal(writeBool({ ...settings, location: "server", value: "true" }, false), "false");
});

test("number validation is exact to the full unsigned 64-bit director seed", () => {
  const row: AdminSetting = { ...pricing, name: "online.director.seed", kind: "number", min: "0", max: "18446744073709551615" };
  for (const value of [null, "0", "18446744073709551615"]) assert.equal(invalidDraft(row, { [row.name]: value }, new Map(), t), null);
  for (const value of ["12f", "1.2", "1e3", "-1", "18446744073709551616"]) assert.ok(invalidDraft(row, { [row.name]: value }, new Map(), t));
});

test("enforced dependencies use future values while advisory hints do not prevent saving", () => {
  const dep: AdminSetting = { ...settings, location: "server", name: "parent", title: "parent", value: "true", pending: { value: "false" } };
  const child: AdminSetting = { ...dep, name: "child", pending: undefined, needs: [{ setting: dep.name, enforced: true }] };
  const map = new Map<string, AdminSetting>([[dep.name, dep], [child.name, child]]);
  assert.ok(invalidDraft(child, { child: "true" }, map, t));
  assert.ok(invalidDraft(child, { parent: "false" }, map, t));
  assert.equal(invalidDraft(child, { parent: "true", child: "true" }, map, t), null);
  assert.equal(invalidDraft(child, { parent: "false", child: "false" }, map, t), null);
  assert.equal(invalidDraft({ ...child, needs: [{ setting: dep.name, enforced: false }] }, { child: "true" }, map, t), null);
});

test("server diagnostics distinguish missing helper, mismatched contract, active operations and stale changes", () => {
  const view = { helperAvailable: true, contractMatches: true, blocked: null };
  assert.equal(adminAvailability(view), null);
  assert.equal(adminAvailability({ ...view, helperAvailable: false, blocked: "nothing_pending" }), "helper_unavailable");
  assert.equal(adminAvailability({ ...view, contractMatches: false, blocked: "nothing_pending" }), "contract_mismatch");
  for (const reason of ["in_progress", "stale"] as const) assert.equal(adminAvailability({ ...view, blocked: reason, helperAvailable: false }), reason);
  for (const name of ["EDO_HONK_TREE", "EDO_GUARD_LOOKUP_RVA"]) assert.match(readOnlyHint({ ...pricing, name }, t), /клиента/);
});

test("each finite registry choice has one explanation, aliases stay grouped and older servers only show their choices", ctx => {
  const short = { ...pricing, values: ["coins"] };
  assert.deepEqual(settingOptions(short, t).map(r => r.literal), ["coins"]);
  const path = new URL("../../../testing_tools/server-foundation/fixtures/server-settings-contract.json", import.meta.url);
  let source;
  try { source = readFileSync(path, "utf-8"); }
  catch (e) {
    if (!(e instanceof Error) || !("code" in e) || e.code !== "ENOENT") throw e;
    ctx.skip("Source export omits the private server contract fixture");
    return;
  }
  const { serverJson, settingsJson } = JSON.parse(source.replace(/^\uFEFF/, "")).rules;
  const choices = [...settingsJson, ...serverJson].filter(row => row.type !== "bool" && row.values?.length);
  choices.push(...["EDO_RANK_POLICY", "EDO_GALAXY_PACK", "EDO_COMMUNITY_GOALS", "EDO_NPC_CARRIERS"].map(name => ({
    name, type: "path", values: name === "EDO_NPC_CARRIERS" ? ["on", "off"] : name === "EDO_COMMUNITY_GOALS" ? ["off", "0", "false", "disabled"] : ["off", "0", "false"],
  })));
  assert.ok(choices.length >= 21);
  for (const row of choices) {
    const explanations = settingOptions({ ...row, kind: row.type }, t);
    assert.deepEqual(explanations.flatMap(option => option.literal.split(" / ")).sort(), [...row.values].sort(), row.name);
    assert.ok(explanations.every(r => r.effect.length > 5), row.name);
  }
});
