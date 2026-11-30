import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const read = (...parts) => fs.readFileSync(path.join(root, ...parts), "utf8");
const popup = read("src", "SteamLoader.App", "Assets", "quickaccess-popup.js");
const manifest = read("src", "ToolsForSteam.GamingHome", "AppxManifest.xml");
const launcher = read("src", "ToolsForSteam.GamingHome", "ToolsForSteamGamingHome.cs");
const installer = read("installer", "ToolsForSteam.iss");
const publish = read("scripts", "publish-installer.ps1");

test("the Xbox full screen experience option only appears where Windows offers it", () => {
  assert.match(popup, /const gamingHomeAvailable = gamingHome\?\.available === true;/);
  assert.match(popup, /const gamingHomeSlots = gamingHomeAvailable\s*\?/);
  assert.match(popup, /\.\.\.\(gamingHomeAvailable\s*\?/);
  assert.match(popup, /\.\.\.gamingHomeSlots,/);
  assert.match(popup, /api\/settings\/xbox-gaming-home"/);
  assert.match(popup, /api\/settings\/xbox-gaming-home\/windows-settings/);
});

test("the home app package registers with Windows like ORBIT's Gaming Home", () => {
  assert.match(manifest, /Name="ToolsForSteam\.GamingHome"/);
  assert.match(manifest, /<uap3:AppExtension\s+Name="windows\.gamingApp"/);
  assert.match(manifest, /Microsoft\.appCategory\.gamingHome_8wekyb3d8bbwe/);
  assert.match(manifest, /Version="__VERSION__"/);
  // Must never reuse the retired package, which LegacyXboxModeCleanup removes.
  assert.doesNotMatch(manifest, /GCM\.ToolsForSteam\.XboxHost/);
  assert.match(launcher, /XboxModeArgument = "--xbox-mode"/);
  assert.match(launcher, /MainExecutableName, StringComparison\.OrdinalIgnoreCase/);
});

test("the installer ships the package outside the retired XboxMode folder", () => {
  assert.match(installer, /GamingHome\\ToolsForSteam\.GamingHome\.msix"; DestDir: "\{app\}\\GamingHome"/);
  assert.match(publish, /build-gaming-home-package\.ps1/);
});
