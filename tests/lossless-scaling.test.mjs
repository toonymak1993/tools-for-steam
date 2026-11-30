import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

// Lossless Scaling rows in Steam's Performance tab (perf-tab.js).
const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const source = read("src/SteamLoader.App/Assets/perf-tab.js");

function load() {
  const window = { __tfsPerfTabTestHooks: true };
  assert.equal(vm.runInContext(source, vm.createContext({ window, console })), "test");
  return window.__tfsPerfTabInternals;
}

test("the frame generation slider shows Lossless Scaling's current mode", () => {
  const { losslessFrameIndex, losslessFrameChoices } = load();
  assert.equal(losslessFrameIndex({ frameGeneration: "Off", multiplier: 3 }), 0);
  assert.equal(losslessFrameIndex({ frameGeneration: "LSFG3", multiplier: 2 }), 1);
  assert.equal(losslessFrameIndex({ frameGeneration: "LSFG3", multiplier: 4 }), 3);
  assert.equal(losslessFrameIndex({ frameGeneration: "LSFG3", multiplier: 9 }), 3);
  assert.equal(losslessFrameIndex({ frameGeneration: "LSFG3Adaptive" }), 4);
  assert.equal(losslessFrameIndex({ frameGeneration: "LSFG2" }), 0);
  assert.deepEqual(JSON.parse(JSON.stringify(losslessFrameChoices[2].update)), { frameGeneration: "LSFG3", multiplier: 3 });
});

test("the section only appears with Lossless Scaling installed and is wired to the API", () => {
  const host = read("src/SteamLoader.App/Hosting/SteamLoaderBackgroundHost.cs");
  const api = read("src/SteamLoader.App/Hosting/SteamLoaderApiServer.cs");
  assert.match(source, /const version = 18;/);
  assert.match(source, /if \(!state\?\.installed\) return null;/);
  assert.match(source, /run\("\/api\/lossless\/scale", \{\}\)/);
  assert.match(host, /LosslessScaling = new Infrastructure\.PerfTab\.LosslessScalingService\(\)/);
  assert.match(api, /LosslessScalingApiEndpoints\.TryHandleAsync\(request, response, LosslessScaling, cancellationToken\)/);
});
