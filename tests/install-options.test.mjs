import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

// The OmniLibrary install page (/tfs/install/:appId) asks for location,
// language and DLC before a first Epic or GOG download.
const deepEqual = (actual, expected, message) => assert.deepEqual(JSON.parse(JSON.stringify(actual)), expected, message);
const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const source = read("src/SteamLoader.App/Assets/install-options.js");

function load() {
  const window = { setTimeout: () => 0, clearTimeout: () => {} };
  const context = vm.createContext({ window, URLSearchParams, console, fetch: async () => ({ ok: false, json: async () => null }) });
  vm.runInContext(source, context, { filename: "install-options.js" });
  return window;
}

const record = (game = {}, storeId = "gog-galaxy") => ({
  storeId,
  game: { id: "1207658924", title: "Game", installed: false, cloudPlayable: false, download: { status: "idle" }, ...game },
});

const options = {
  diskBytes: 0,
  dlcCount: 2,
  locations: [
    { path: "C:\\Games\\GOG", label: "C:", freeBytes: 50 * 1024 ** 3, isDefault: true },
    { path: "D:\\Games\\GOG", label: "Data (D:)", freeBytes: 900 * 1024 ** 3, isDefault: false },
  ],
  languages: [
    { code: "de-DE", label: "Deutsch (de-DE)", diskBytes: 60 * 1024 ** 3 },
    { code: "en-US", label: "English (en-US)", diskBytes: 40 * 1024 ** 3 },
  ],
};

test("only fresh Epic and GOG downloads open the install page", () => {
  const { needsInstallPage } = load().__tfsInstallOptionsTestHooks;
  assert.equal(needsInstallPage(record()), true);
  assert.equal(needsInstallPage(record({}, "epic-games")), true);
  assert.equal(needsInstallPage(record({}, "xbox-game-pass")), false);
  assert.equal(needsInstallPage(record({ installed: true, updateAvailable: true })), false);
  assert.equal(needsInstallPage(record({ download: { status: "paused" } })), false);
  assert.equal(needsInstallPage(record({ download: { status: "failed" } })), false);
  assert.equal(needsInstallPage(record({ requiresExternalLauncher: true })), false);
  assert.equal(needsInstallPage(record({ externalAction: "link-account" }, "epic-games")), false);
  assert.equal(needsInstallPage(null), false);
});

test("the space check uses the chosen language and drive", () => {
  const { spaceSummary, requiredBytes } = load().__tfsInstallOptionsTestHooks;
  assert.equal(requiredBytes(options, "de-DE"), 60 * 1024 ** 3);
  deepEqual(spaceSummary(options, "D:\\Games\\GOG", "de-DE"), { text: "60.0 GB needed · 900.0 GB free", fits: true });
  deepEqual(spaceSummary(options, "C:\\Games\\GOG", "de-DE"), { text: "60.0 GB needed · 50.0 GB free", fits: false });
  assert.equal(spaceSummary(options, "C:\\Games\\GOG", "en-US").fits, true);
  assert.equal(spaceSummary({ locations: [] }, "", "").fits, true);
});

test("the install request carries only the options the game offers", () => {
  const { installBody } = load().__tfsInstallOptionsTestHooks;
  deepEqual(installBody(record(), options, { path: "D:\\Games\\GOG", language: "de-DE", includeDlc: false }), {
    storeId: "gog-galaxy", gameId: "1207658924", installPath: "D:\\Games\\GOG", language: "de-DE", includeDlc: false,
  });
  deepEqual(installBody(record({ id: "Fortnite" }, "epic-games"), { locations: [], languages: [], dlcCount: 0 }, { path: "", language: "", includeDlc: true }), {
    storeId: "epic-games", gameId: "Fortnite", installPath: null, language: null, includeDlc: null,
  });
});

test("the download row hands first installs to the page and the shared bundle loads it", () => {
  const downloads = read("src/SteamLoader.App/Assets/download-core.js");
  const host = read("src/SteamLoader.App/Hosting/SteamLoaderBackgroundHost.cs");
  assert.match(downloads, /const version = 3;/);
  assert.match(downloads, /actionId === "install" && window\.__tfsInstallOptions\?\.open\?\.\(appId, record\)/);
  assert.match(host, /Assets\/download-core\.js"\),\s*\/\/ OmniLibrary install page[\s\S]*?Assets\/install-options\.js/);
  assert.match(source, /routes\.add\(pageRoute, createPage\(core\)/);
});

test("the API saves the page's choices and serves the options", () => {
  const api = read("src/SteamLoader.App/Hosting/SteamLoaderApiServer.cs");
  assert.match(api, /"\/api\/unifystore\/games\/install-options"/);
  assert.match(api, /TrySaveUnifyStoreInstallChoice\(payload, out var choiceError\)/);
  assert.match(api, /keeps its folder and\s*\/\/ language/);
});
