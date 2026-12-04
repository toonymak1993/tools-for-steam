import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

// Steam's Vite build (beta since 2026-11) exports only what other chunks import.
// The game context menu, the game details sections and the achievement store are
// chunk-local there, so the surfaces find them through tfs-core's element type
// watcher and through MobX instead of the webpack registry.
const core = await import(new URL("../src/SteamLoader.App/Assets/tfs-core.mjs", import.meta.url));
const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");

function fakeJsxRuntime() {
  const created = [];
  const runtime = {
    Fragment: Symbol("fragment"),
    jsx(type, props) {
      created.push(type);
      return { type, props };
    },
    jsxs(type, props) {
      created.push(type);
      return { type, props };
    },
  };
  return { runtime, created };
}

test("the element type watcher reports the first matching type once, then restores jsx", () => {
  const { runtime, created } = fakeJsxRuntime();
  const originalJsx = runtime.jsx;
  class Other { render() {} }
  class LibraryContextMenu { constructor() { this.m_hAppDetails = null; } render() {} }
  const matches = [];
  core.watchElementTypes(
    (type) => type === LibraryContextMenu,
    (type) => matches.push(type),
    { factories: [{ owner: runtime, keys: ["jsx", "jsxs"] }] },
  );
  assert.notEqual(runtime.jsx, originalJsx);

  runtime.jsx("div", {});
  runtime.jsx(Other, {});
  const element = runtime.jsxs(LibraryContextMenu, { navigator: {} });
  runtime.jsx(LibraryContextMenu, {});

  assert.deepEqual(matches, [LibraryContextMenu]);
  assert.equal(element.type, LibraryContextMenu);
  assert.deepEqual(created, ["div", Other, LibraryContextMenu, LibraryContextMenu]);
  assert.equal(runtime.jsx, originalJsx);
  assert.deepEqual(core.getElementTypeWatchState(), { watchers: 0, hooks: 0 });
});

test("a cancelled watch unhooks, a type is checked once per watcher", () => {
  const { runtime } = fakeJsxRuntime();
  const originalJsx = runtime.jsx;
  function View() {}
  let checks = 0;
  const cancel = core.watchElementTypes(
    () => { checks += 1; return false; },
    () => assert.fail("must not match"),
    { factories: [{ owner: runtime, keys: ["jsx"] }] },
  );
  runtime.jsx(View, {});
  runtime.jsx(View, {});
  assert.equal(checks, 1);
  cancel();
  assert.equal(runtime.jsx, originalJsx);
});

test("the core exposes the watcher to the surfaces", () => {
  const source = read("src/SteamLoader.App/Assets/tfs-core.mjs");
  assert.match(source, /watchElementTypes, getElementTypeWatchState,/);
  assert.match(source, /elementTypeWatchers\.clear\(\);\s*releaseElementTypeHooks\(\);/);
});

test("the game menu wrapper signature matches the webpack and the Vite build", () => {
  const surface = read("src/SteamLoader.App/Assets/artwork-surface.js");
  const pattern = new RegExp(surface.match(/libraryContextMenuWrapperPattern = \/(.+)\/;/)[1]);
  const webpackWrapper = "function He(Gt){const Lt=(0,B.br)(),vt=(0,G.$2)();return(0,e.jsx)(Rt,{navigator:Lt,instance:vt,...Gt})}";
  const viteWrapper = "function kG(e){let t=yA(),n=HN();return(0,Y.jsx)(AG,{navigator:t,instance:n,...e})}";
  assert.match(webpackWrapper, pattern);
  assert.match(viteWrapper, pattern);
  assert.doesNotMatch("function x(e){return(0,Y.jsx)(Q,{navigator:t,...e})}", pattern);
});

test("the artwork surface waits for the Vite game menu class instead of rescanning", () => {
  const surface = read("src/SteamLoader.App/Assets/artwork-surface.js");
  assert.match(surface, /const version = 68;/);
  assert.match(surface, /function armViteContextMenuWatch\(\)/);
  assert.match(surface, /core\.webpack\.watchElementTypes\(\s*isLibraryContextMenuClass,/);
  assert.match(surface, /includes\("m_hAppDetails"\)/);
  assert.match(surface, /state\.viteContextMenuWatchCancel\?\.\(\);/);
});

test("the OmniLibrary page finds sections and achievement store on Vite", () => {
  const surface = read("src/SteamLoader.App/Assets/omnilibrary-metadata-surface.js");
  assert.match(surface, /const stateVersion = 32;/);
  assert.match(surface, /watchElementTypes\(\s*isDetailsSectionsClass,/);
  assert.match(surface, /Symbol\(mobx administration\)/);
  assert.match(surface, /getObservablePropValue_ = capture;/);
  assert.match(surface, /key === "m_mapMyAchievements" \|\| key === "m_mapGlobalAchievements"/);
  assert.match(surface, /stopViteDiscovery\(\);/);
});

test("the Quick Access library reads Vite modules through the core", () => {
  const lib = read("src/SteamLoader.App/Assets/st-frontend-lib.js");
  assert.match(lib, /const libVersion = 60;/);
  assert.match(lib, /core\?\.moduleSystem !== "vite"/);
  assert.match(lib, /return refreshLocalRegistryFromModules\(viteModules\);/);
});
