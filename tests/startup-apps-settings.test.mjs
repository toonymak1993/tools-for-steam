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

test("startup apps page belongs to Console Mode and is hidden in eTray and Manual", () => {
  assert.match(popup, /id: "startup-apps",\s*title: "Startup Apps",[\s\S]{0,120}requiresConsoleMode: true/);
  assert.match(popup, /page\?\.requiresConsoleMode !== true \|\| normalizeStartupMode\(state\.generalSettings\.snapshot\?\.startupMode\) === "console"/);
});

test("startup apps page offers switch off all plus one native toggle per app", () => {
  assert.match(popup, /"Switch Off All Startup Apps"/);
  assert.match(popup, /api\/startup-apps\/disable-all/);
  assert.match(popup, /api\/startup-apps\/set/);
  assert.match(popup, /api\/startup-apps\/state/);
  assert.match(popup, /makeSettingToggleSlot\(\s*"startup-apps",\s*entry\.id,/);
});

test("startup apps page tells that TFS and Steam always start", () => {
  assert.match(popup, /Tools for Steam and Steam always start and are not listed\./);
});
