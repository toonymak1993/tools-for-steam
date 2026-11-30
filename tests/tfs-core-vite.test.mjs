import assert from "node:assert/strict";
import test from "node:test";

// Steam's beta UI (2026-11) is built with Vite: ES module chunks, no webpackChunksteamui.
// These tests shape module namespaces and the Rolldown CommonJS wrapper like the real build.
const core = await import(new URL("../src/SteamLoader.App/Assets/tfs-core.mjs", import.meta.url));

// Rolldown's __commonJS helper, as in Steam's chunk~f025431ab0.js.
const commonJs = (factory, cache) => () => (cache || (factory((cache = { exports: {} }).exports, cache, cache.exports), factory = null), cache.exports);

test("Rolldown CommonJS wrappers are recognized, other functions are not", () => {
  const wrapper = commonJs((exports) => { exports.value = 1; });
  assert.equal(core.isCommonJsWrapper(wrapper), true);
  assert.equal(wrapper().value, 1);
  assert.equal(core.isCommonJsWrapper(() => 1), false);
  assert.equal(core.isCommonJsWrapper(function Field(props) { return props; }), false);
  assert.equal(core.isCommonJsWrapper({}), false);
});

test("module namespaces become modules, CommonJS libraries (React) are added once", () => {
  let initialized = 0;
  const react = { createElement() {}, useState() {}, useEffect() {}, Component: class {} };
  const requireReact = commonJs((exports, module) => { initialized += 1; module.exports = react; });
  const field = function Field() {};
  const modules = core.collectViteModules([
    { id: "https://steamloopback.host/chunk~3126.js", namespace: { eo: requireReact, $: field } },
    { id: "https://steamloopback.host/chunk~5ad.js", namespace: { q: requireReact } },
    { id: "broken", namespace: null },
  ]);
  assert.deepEqual(modules.map((module) => module.id), [
    "https://steamloopback.host/chunk~3126.js",
    "https://steamloopback.host/chunk~3126.js#eo",
    "https://steamloopback.host/chunk~5ad.js",
  ]);
  assert.equal(modules[1].exports, react);
  assert.equal(initialized, 1);
});

test("only Steam UI chunks of the same origin are imported", () => {
  const target = {
    location: { href: "https://steamloopback.host/index.html" },
    performance: {
      getEntriesByType: () => [
        { name: "https://steamloopback.host/chunk~5ad53110ba.js?contenthash=1ilwDMsN", initiatorType: "script" },
        { name: "https://steamloopback.host/css/chunk~51ff8f3773.css?contenthash=C8ofiqUo", initiatorType: "link" },
        { name: "https://cdn.example.com/chunk~evil.js", initiatorType: "script" },
        { name: "https://steamloopback.host/images/logo.png", initiatorType: "img" },
      ],
    },
    document: {
      querySelectorAll: (selector) => (selector.includes("script")
        ? [{ src: "https://steamloopback.host/library.js?contenthash=CVZWwsCP" }]
        : []),
    },
  };
  assert.deepEqual(core.getLoadedViteChunkUrls(target).sort(), [
    "https://steamloopback.host/chunk~5ad53110ba.js?contenthash=1ilwDMsN",
    "https://steamloopback.host/library.js?contenthash=CVZWwsCP",
  ]);
});

test("Vite is detected from library.js as a module script, webpack wins when present", () => {
  const vite = { document: { querySelector: (selector) => (selector.includes("library.js") ? {} : null) } };
  assert.equal(core.isViteSteamUi(vite), true);
  assert.equal(core.isViteSteamUi({ ...vite, webpackChunksteamui: [] }), false);
  assert.equal(core.isViteSteamUi({ document: { querySelector: () => null } }), false);
});

test("loadViteModules imports each loaded chunk through the importer and keeps failures out", async () => {
  const requireReact = commonJs((exports, module) => { module.exports = { createElement() {}, useState() {}, useEffect() {}, Component: class {} }; });
  const target = {
    location: { href: "https://steamloopback.host/index.html" },
    performance: {
      getEntriesByType: () => [
        { name: "https://steamloopback.host/chunk~a.js?contenthash=1", initiatorType: "script" },
        { name: "https://steamloopback.host/chunk~b.js?contenthash=2", initiatorType: "script" },
      ],
    },
    document: { querySelectorAll: () => [] },
  };
  const imported = [];
  const modules = await core.loadViteModules({
    refresh: true,
    target,
    importer: async (url) => {
      imported.push(url);
      if (url.includes("chunk~b")) throw new Error("not loadable here");
      return { eo: requireReact };
    },
  });
  assert.deepEqual(imported.sort(), ["https://steamloopback.host/chunk~a.js?contenthash=1", "https://steamloopback.host/chunk~b.js?contenthash=2"]);
  assert.equal(modules.length, 2);
  assert.equal(typeof modules[1].exports.useState, "function");
});

test("Route is taken from the route list Steam's router renders", () => {
  function Route() { return "routePath: x.match?.path"; }
  const routerFiber = {
    child: {
      memoizedProps: { children: [{ type: "div", props: {} }, { type: Route, props: { path: "/library" } }] },
    },
  };
  assert.equal(core.findRouteComponentInFiber(routerFiber), Route);
  assert.equal(core.findRouteComponentInFiber(null), null);
});

test("a chunk-local memo component is found in the mounted tree", () => {
  const memo = { $$typeof: Symbol.for("react.memo"), type: function View() { return "QuickAccessMenuBrowserView"; } };
  const root = { child: { elementType: "div", sibling: { elementType: memo } } };
  assert.equal(core.findMountedMemoComponent("QuickAccessMenuBrowserView", root)?.value, memo);
  assert.equal(core.findMountedMemoComponent("Nope", root), null);
});
