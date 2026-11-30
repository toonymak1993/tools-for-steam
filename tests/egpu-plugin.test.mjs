import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const popup = fs.readFileSync(
  path.join(root, "src", "SteamLoader.App", "Assets", "quickaccess-popup.js"),
  "utf8",
);
const catalog = fs.readFileSync(
  path.join(root, "src", "SteamLoader.App", "Infrastructure", "Settings", "SteamLoaderPluginCatalog.cs"),
  "utf8",
);
const server = fs.readFileSync(
  path.join(root, "src", "SteamLoader.App", "Hosting", "SteamLoaderApiServer.cs"),
  "utf8",
);

test("eGPU is a built-in TFS tool with its own icon and Check Setup page", () => {
  assert.match(popup, /id: "egpu",\s*title: "eGPU",/);
  assert.match(popup, /id: "checks",\s*title: "Check Setup",/);
  assert.match(popup, /case "egpu":\s*return EgpuPluginIcon;/);
  assert.match(catalog, /new\("egpu", "eGPU",/);
  assert.match(server, /\["\/api\/egpu"\] = "egpu"/);
});

test("eGPU page offers switch, safe disconnect with confirmation, and connect", () => {
  assert.match(popup, /"Switch to eGPU"/);
  assert.match(popup, /"Switch to Handheld Screen"/);
  assert.match(popup, /armOrRunEgpuAction\("disconnect"/);
  assert.match(popup, /api\/egpu\/disconnect/);
  assert.match(popup, /api\/egpu\/connect/);
  assert.match(popup, /api\/egpu\/switch\?target=/);
});

test("eGPU page sets a GPU per game through Windows graphics settings", () => {
  assert.match(popup, /api\/egpu\/game-gpu/);
  assert.match(popup, /\["auto", "Auto"\],\s*\["egpu", "eGPU"\],\s*\["igpu", "Built-in"\]/);
});

test("eGPU page polls only while it is open and visible", () => {
  assert.match(popup, /function updateEgpuPolling\(\)/);
  assert.match(popup, /!state\.panelVisible \|\| state\.route\?\.screen !== "plugin" \|\| state\.route\?\.pluginId !== "egpu"/);
  assert.equal((popup.match(/updateEgpuPolling\(\);/g) || []).length, 2);
});
