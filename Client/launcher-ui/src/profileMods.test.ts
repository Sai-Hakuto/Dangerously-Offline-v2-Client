import assert from "node:assert/strict";
import test from "node:test";
import { canToggleMod, modMethod, packageIssue } from "./profileMods.ts";

const item = { id: "sample", version: "1.0" };

test("the profile endpoint distinguishes disable from remove and uses the raw package on import", () => {
  assert.equal(modMethod(), "GET");
  assert.equal(modMethod(new File(["package"], "mod.edomod")), "POST");
  assert.equal(modMethod({ ...item, enabled: true }), "PUT");
  assert.equal(modMethod({ ...item, enabled: false }), "PUT");
  assert.equal(modMethod(item), "DELETE");
});

test("visual packages allow 64 MiB inclusively and keep the smaller legacy limit", () => {
  const name = "Mod.EDOMOD", max = 64 * 1024 * 1024;
  assert.equal(packageIssue({ name, size: max }), null);
  assert.equal(packageIssue({ name, size: max + 1 }), "size");
  assert.equal(packageIssue({ name, size: 0 }), "empty");
  assert.equal(packageIssue({ name: name + ".zip", size: 100 }), "extension");
  assert.equal(packageIssue({ name, size: 256 * 1024 }, true), null);
  assert.equal(packageIssue({ name, size: 256 * 1024 + 1 }, true), "size");
});

test("compatibility and conflict checks block only enabling", () => {
  const mod = { ...item, title: "Sample", enabled: false };
  assert.equal(canToggleMod(mod), true);
  assert.equal(canToggleMod({ ...mod, compatible: true, conflicts: [] }), true);
  for (const issue of [{ compatible: false }, { conflicts: ["Other mod (1.2)"] }]) {
    assert.equal(canToggleMod({ ...mod, ...issue }), false);
    assert.equal(canToggleMod({ ...mod, ...issue, enabled: true }), true);
  }
});
