import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

// vm realms: compare plain copies.
const deepEqual = (actual, expected, message) => assert.deepEqual(JSON.parse(JSON.stringify(actual)), expected, message);
const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const librarySource = read("src/SteamLoader.App/Assets/library-tabs-core.js");
const omniSource = read("src/SteamLoader.App/Assets/omnilibrary-tabs-core.js");
const popupSource = read("src/SteamLoader.App/Assets/quickaccess-popup.js");

const nowSeconds = Math.floor(Date.now() / 1000);
function app(appid, extra = {}) {
  return {
    appid,
    display_name: `Game ${appid}`,
    app_type: 1,
    installed: false,
    minutes_playtime_forever: 0,
    rt_last_time_played: 0,
    rt_purchased_time: 0,
    store_category: [],
    BIsModOrShortcut: () => false,
    BIsDemo: () => false,
    BIsUnreleased: () => false,
    GetCanonicalReleaseDate: () => 0,
    ...extra,
  };
}

const games = [
  app(1, { display_name: "Zelda Clone", installed: true, minutes_playtime_forever: 600, store_category: [28, 2], steam_deck_compat_category: 3, size_on_disk: "60000000000" }),
  app(2, { display_name: "Racing", minutes_playtime_forever: 0, rt_purchased_time: nowSeconds - 3 * 86400, store_category: [9] }),
  app(3, { display_name: "Old Shooter", installed: true, rt_last_time_played: nowSeconds - 2 * 86400, GetCanonicalReleaseDate: () => Date.UTC(2004, 5, 1) / 1000, review_percentage_with_bombs: 91 }),
  app(4, { display_name: "Shortcut Game", app_type: 1073741824, BIsModOrShortcut: () => true, installed: true }),
  app(5, { display_name: "Hidden Thing", installed: true }),
  app(6, { display_name: "Demo Game", BIsDemo: () => true }),
];
const software = [app(50, { display_name: "Editor", app_type: 2 })];

function load({ omni = false, collections = {} } = {}) {
  const storage = new Map();
  const window = {
    setTimeout: () => 0,
    clearTimeout: () => {},
    localStorage: {
      getItem: (key) => (storage.has(key) ? storage.get(key) : null),
      setItem: (key, value) => storage.set(key, String(value)),
      removeItem: (key) => storage.delete(key),
    },
    collectionStore: {
      GetCollection: (id) => ({ allApps: { "type-games": games, "type-software": software, favorite: [games[1]], ...collections }[id] || [] }),
      BIsHidden: (appId) => appId === 5,
      userCollections: [{ id: "favorite", displayName: "Favorites" }, { id: "uc-1", displayName: "RPGs" }],
    },
    LocalizationManager: { LocalizeString: (token) => ({ "#LibraryTab_AllGames": "All Games", "#LibraryTab_Installed": "Installed" })[token] || token },
  };
  const context = vm.createContext({ window, console, fetch: async () => { throw new Error("offline"); } });
  assert.equal(vm.runInContext(librarySource, context, { filename: "library-tabs-core.js" }), "injected");
  return { window, storage, api: window.__tfsLibraryTabs, internals: window.__tfsLibraryTabs.internals };
}

function select(internals, window, tab) {
  const env = {
    now: Date.now(),
    sourceApps: (id) => window.collectionStore.GetCollection(id).allApps,
    isHidden: (appId) => window.collectionStore.BIsHidden(appId),
    collectionMembers: (id) => new Set(window.collectionStore.GetCollection(id).allApps.map((entry) => entry.appid)),
    storeMembers: () => new Set([4]),
  };
  return internals.selectApps(internals.normalizeConfig({ tabs: [tab] }).tabs[0], env).map((entry) => entry.appid);
}

test("filters pick the matching games", () => {
  const { internals, window } = load();
  const pick = (filters, extra = {}) => select(internals, window, { id: "x", title: "X", filters, ...extra });
  deepEqual(pick([]), [1, 2, 3, 4, 6], "no filter: every visible game, hidden games left out");
  deepEqual(pick([], { include: { games: true, hidden: true } }), [1, 2, 3, 4, 5, 6]);
  deepEqual(pick([], { include: { software: true } }), [50]);
  deepEqual(pick([{ type: "installed" }]), [1, 3, 4]);
  deepEqual(pick([{ type: "installed", invert: true }]), [2, 6]);
  deepEqual(pick([{ type: "platform", platform: "non-steam" }]), [4]);
  deepEqual(pick([{ type: "store", store: "xbox-game-pass" }]), [4]);
  deepEqual(pick([{ type: "collection", collection: "favorite" }]), [2]);
  deepEqual(pick([{ type: "title", text: "zelda" }]), [1]);
  deepEqual(pick([{ type: "title", text: "/^(racing|old)/" }]), [2, 3]);
  deepEqual(pick([{ type: "title", text: "/[/" }]), [], "a broken regular expression matches nothing");
  deepEqual(pick([{ type: "deck", level: 3 }]), [1]);
  deepEqual(pick([{ type: "feature", feature: 28 }]), [1]);
  deepEqual(pick([{ type: "playtime", hours: 0, compare: "atMost" }]), [2, 3, 4, 6]);
  deepEqual(pick([{ type: "playtime", hours: 5, compare: "atLeast" }]), [1]);
  deepEqual(pick([{ type: "lastPlayed", days: 7, compare: "within" }]), [3]);
  deepEqual(pick([{ type: "purchased", days: 7, compare: "within" }]), [2]);
  deepEqual(pick([{ type: "release", year: 2010, compare: "before" }]), [3]);
  deepEqual(pick([{ type: "review", score: 90, compare: "atLeast", source: "steam" }]), [3]);
  deepEqual(pick([{ type: "size", gb: 50, compare: "atLeast" }]), [1]);
  deepEqual(pick([{ type: "demo" }]), [6]);
  deepEqual(pick([{ type: "installed" }, { type: "platform", platform: "steam" }]), [1, 3], "every filter");
  deepEqual(pick([{ type: "demo" }, { type: "deck", level: 3 }], { match: "any" }), [1, 6], "any filter");
});

test("OmniLibrary games count as installed only when they are on disk", () => {
  const { internals, window } = load();
  const tab = internals.normalizeConfig({ tabs: [{ id: "i", filters: [{ type: "installed" }] }] }).tabs[0];
  const env = {
    now: Date.now(),
    sourceApps: (id) => window.collectionStore.GetCollection(id).allApps,
    isHidden: () => false,
    installedOverride: (appId) => (appId === 4 ? false : appId === 2 ? true : undefined),
  };
  deepEqual(internals.selectApps(tab, env).map((entry) => entry.appid), [1, 2, 3, 5]);
});

test("config is normalized and unknown filters are dropped", () => {
  const { internals } = load();
  const config = internals.normalizeConfig({
    order: ["AllGames", "AllGames", "", 5],
    hidden: ["Installed"],
    tabs: [
      { id: "a b!", title: "  ", include: {}, filters: [{ type: "nope" }, { type: "deck", level: 9 }, { type: "review", score: 300 }] },
      { id: "ab", title: "Dup" },
    ],
  });
  deepEqual(config.order, ["AllGames", "5"]);
  assert.equal(config.tabs.length, 1, "duplicate ids are dropped");
  assert.equal(config.tabs[0].id, "ab");
  assert.equal(config.tabs[0].title, "New Tab");
  assert.equal(config.tabs[0].include.games, true, "a tab always starts from something");
  deepEqual(config.tabs[0].filters.map((filter) => [filter.type, filter.level ?? filter.score]), [["deck", 3], ["review", 100]]);
  assert.equal(internals.normalizeConfig(null), null);
});

test("order keeps new tabs next to the tab they follow", () => {
  const { internals } = load();
  deepEqual(internals.orderIds(["A", "B", "C", "D"], []), ["A", "B", "C", "D"]);
  deepEqual(internals.orderIds(["A", "B", "C", "D"], ["D", "C", "B", "A"]), ["D", "C", "B", "A"]);
  deepEqual(internals.orderIds(["A", "B", "N", "C"], ["C", "A", "B"]), ["C", "A", "B", "N"], "N follows B");
  deepEqual(internals.orderIds(["N", "A", "B"], ["B", "A"]), ["N", "B", "A"], "a new first tab stays first");
  deepEqual(internals.orderIds(["A", "B"], ["Gone", "B", "A"]), ["B", "A"], "removed tabs are skipped");
  deepEqual(internals.withCustomDefaults(["AllGames", "Soundtracks"], ["tfs-native-tab-x"]), ["AllGames", "tfs-native-tab-x", "Soundtracks"]);
});

test("arrange adds custom tabs, hides and orders, and publishes the row", () => {
  const { internals, api, storage } = load();
  const steamRow = [
    { id: "AllGames", title: "#LibraryTab_AllGames" },
    { id: "Installed", title: "#LibraryTab_Installed" },
    { id: "tfs-native-xbox", title: "Xbox" },
    { id: "Soundtracks", title: "#LibraryTab_Soundtracks" },
  ];
  const made = [];
  const ctx = {
    makeTab: ({ id, title, apps }) => {
      made.push({ id, count: apps.length });
      return { id, title };
    },
  };

  internals.setConfig(null);
  assert.equal(api.active(), false);
  assert.equal(api.arrange(steamRow, ctx), steamRow, "off: Steam's row untouched");

  internals.setConfig({
    order: ["Installed", "tfs-native-tab-inst", "AllGames", "tfs-native-xbox", "tfs-native-tab-empty", "Soundtracks"],
    hidden: ["tfs-native-xbox"],
    tabs: [
      { id: "inst", title: "Mine", filters: [{ type: "installed" }] },
      { id: "empty", title: "Empty", autoHide: true, filters: [{ type: "title", text: "nothing matches" }] },
    ],
  });
  assert.equal(api.active(), true);
  const row = api.arrange(steamRow, ctx);
  deepEqual(row.map((tab) => tab.id), ["Installed", "tfs-native-tab-inst", "AllGames", "Soundtracks"]);
  deepEqual(made, [{ id: "tfs-native-tab-inst", count: 3 }, { id: "tfs-native-tab-empty", count: 0 }]);

  const known = JSON.parse(storage.get(internals.knownKey));
  deepEqual(known.tabs.map((tab) => [tab.id, tab.title, tab.kind]), [
    ["AllGames", "All Games", "steam"],
    ["Installed", "Installed", "steam"],
    ["tfs-native-xbox", "Xbox", "store"],
    ["tfs-native-tab-inst", "Mine", "custom"],
    ["tfs-native-tab-empty", "Empty", "custom"],
    ["Soundtracks", "Soundtracks", "steam"],
  ]);
  assert.equal(known.tabs[3].count, 3);
  deepEqual(known.collections.map((entry) => entry.name), ["Favorites", "RPGs"]);

  internals.setConfig({ hidden: ["AllGames", "Installed", "tfs-native-xbox", "Soundtracks"] });
  deepEqual(api.arrange(steamRow, ctx).map((tab) => tab.id), ["AllGames"], "never an empty row");
});

test("preview counts the games of a draft tab", () => {
  const { api } = load();
  const preview = api.preview({ id: "p", title: "P", filters: [{ type: "installed" }] });
  assert.equal(preview.count, 3);
  deepEqual(preview.sample, ["Zelda Clone", "Old Shooter", "Shortcut Game"]);
});

test("the OmniLibrary splice hands its row to Library Tabs", () => {
  const fakeReact = {
    createElement(type, props, ...children) {
      return { type, key: props?.key ?? null, props: { ...(props || {}), ...(children.length ? { children: children.length === 1 ? children[0] : children } : {}) } };
    },
    cloneElement(element, props, ...children) {
      return { ...element, props: { ...element.props, ...(props || {}), ...(children.length ? { children: children.length === 1 ? children[0] : children } : {}) } };
    },
  };
  const dispatcher = { current: { useMemo: (factory) => factory(), useEffect() {} } };
  const React = { ...fakeReact, __SECRET_INTERNALS_DO_NOT_USE_OR_YOU_WILL_BE_FIRED: { ReactCurrentDispatcher: dispatcher } };
  const { window } = load();
  window.__tfs = { React, webpack: { findModule: () => ({ TabCount: "count_x", TabTitle: "title_x" }) } };
  window.appStore = { GetAppOverviewByAppID: () => null };
  const context = vm.createContext({ window, console, fetch: async () => ({ ok: false, status: 500, json: async () => null }) });
  assert.equal(vm.runInContext(omniSource, context, { filename: "omnilibrary-tabs-core.js" }), "injected");
  const omni = window.__tfsOmniTabs.internals;
  omni.setSummary({ pluginEnabled: false, stores: [] });

  function Grid() {}
  Grid.toString = () => "function Grid(){ Library_FilteredByHeader }";
  const allGames = { id: "AllGames", title: "#LibraryTab_AllGames", footer: { onOptionsButton() {} }, content: fakeReact.createElement(Grid, { collection: { visibleApps: [] } }) };
  const steamRow = [allGames, { id: "Installed", title: "#LibraryTab_Installed", content: fakeReact.createElement("div", {}) }];

  window.__tfsLibraryTabs.internals.setConfig({ tabs: [{ id: "mine", title: "Mine", filters: [{ type: "installed" }] }], order: ["tfs-native-tab-mine", "AllGames", "Installed"] });
  const row = omni.spliceTabs(steamRow, []);
  deepEqual(row.map((tab) => tab.id), ["tfs-native-tab-mine", "AllGames", "Installed"]);
  const custom = row[0];
  assert.equal(custom.title, "Mine");
  assert.equal(custom.content.type, Grid, "Steam's own grid renders the custom tab");
  deepEqual(custom.content.props.collection.allApps.map((entry) => entry.appid), [1, 3, 4]);
  assert.equal(typeof custom.renderTabAddon, "function");

  window.__tfsLibraryTabs.internals.setConfig(null);
  assert.equal(omni.spliceTabs(steamRow, []), steamRow, "nothing to do: Steam's own list");
});

test("moving a shown tab keeps hidden tabs in place", () => {
  const { internals } = load();
  const defaults = ["A", "B", "H", "C"];
  const visible = ["A", "B", "C"];
  deepEqual(internals.movedOrder(defaults, [], visible, "C", -1), ["A", "C", "B", "H"]);
  deepEqual(internals.movedOrder(defaults, [], visible, "A", 1), ["B", "A", "H", "C"]);
  assert.equal(internals.movedOrder(defaults, [], visible, "A", -1), null, "the first tab cannot go further left");
  assert.equal(internals.movedOrder(defaults, [], visible, "C", 1), null, "the last tab cannot go further right");
  assert.equal(internals.movedOrder(defaults, [], visible, "H", 1), null, "a hidden tab is not moved from the Library");
  deepEqual(internals.movedOrder(defaults, ["C", "A", "B", "H"], ["C", "A", "B"], "B", -1), ["C", "B", "A", "H"], "saved order is the start");
  assert.equal(internals.normalizeConfig({}).holdToMove, true, "on unless switched off");
  assert.equal(internals.normalizeConfig({ holdToMove: false }).holdToMove, false);
});

/** library-tabs-core.js with a hand-driven clock and Steam's catch-all hook. */
function loadWithClock() {
  let now = 1_000_000;
  let nextId = 1;
  const timers = new Map();
  const posts = [];
  const catchAll = [];
  const schedule = (fn, ms, repeat) => {
    const id = nextId++;
    timers.set(id, { at: now + Math.max(0, Number(ms) || 0), fn, ms, repeat });
    return id;
  };
  const window = {
    setTimeout: (fn, ms) => schedule(fn, ms, false),
    clearTimeout: (id) => timers.delete(id),
    setInterval: (fn, ms) => schedule(fn, ms, true),
    clearInterval: (id) => timers.delete(id),
    localStorage: { getItem: () => null, setItem() {}, removeItem() {} },
    FocusNavController: {
      m_rgCatchAllGamepadInput: catchAll,
      SetCatchAllGamepadInput(fn) {
        catchAll.push(fn);
        return { Unregister: () => { const at = catchAll.indexOf(fn); if (at >= 0) catchAll.splice(at, 1); } };
      },
    },
  };
  const FakeDate = class extends Date {};
  FakeDate.now = () => now;
  const fetch = async (url, init) => {
    if (init?.method === "POST") posts.push(JSON.parse(init.body));
    return { ok: true, status: 200, json: async () => ({}) };
  };
  const context = vm.createContext({ window, console, fetch, Date: FakeDate });
  vm.runInContext(librarySource, context, { filename: "library-tabs-core.js" });
  const advance = (ms) => {
    const end = now + ms;
    for (;;) {
      const due = [...timers.entries()].filter(([, timer]) => timer.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!due) break;
      const [id, timer] = due;
      now = timer.at;
      if (timer.repeat) timer.at += timer.ms; else timers.delete(id);
      timer.fn();
    }
    now = end;
  };
  // Steam asks the newest handler first, like FocusNavController.
  const press = (button, down) => {
    for (let index = catchAll.length - 1; index >= 0; index -= 1) if (catchAll[index](button, down, false)) return;
  };
  return { window, api: window.__tfsLibraryTabs, internals: window.__tfsLibraryTabs.internals, advance, press, posts, catchAll };
}

test("a short bumper press still switches tabs, a held one moves the current tab", async () => {
  const { api, internals, advance, press, posts, catchAll } = loadWithClock();
  internals.setConfig({ order: [], hidden: [], tabs: [] });
  const row = ["AllGames", "Installed", "DesktopApps", "Soundtracks"].map((id) => ({ id, title: id }));
  api.arrange(row, {});
  api.libraryMounted();
  assert.equal(catchAll.length, 1, "the bumpers are watched while the Library is open");

  const switched = [];
  const steamShowTab = (id) => switched.push(id);

  // Not a bumper (a click or focus in the tab row): at once.
  api.showTab(steamShowTab, "Installed", "AllGames");
  deepEqual(switched, ["Installed"]);

  // Short press: Steam's switch waits for the release.
  press(6, true);
  api.showTab(steamShowTab, "DesktopApps", "Installed");
  deepEqual(switched, ["Installed"], "nothing yet while the bumper is down");
  advance(120);
  press(6, false);
  deepEqual(switched, ["Installed", "DesktopApps"]);
  deepEqual(internals.state.config.order, [], "a press does not touch the order");

  // Held: the current tab (DesktopApps) moves left twice, no switch.
  press(5, true);
  api.showTab(steamShowTab, "Installed", "DesktopApps");
  advance(450);
  deepEqual(internals.state.config.order, ["AllGames", "DesktopApps", "Installed", "Soundtracks"]);
  advance(380);
  deepEqual(internals.state.config.order, ["DesktopApps", "AllGames", "Installed", "Soundtracks"]);
  advance(380);
  deepEqual(internals.state.config.order, ["DesktopApps", "AllGames", "Installed", "Soundtracks"], "stops at the edge");
  press(5, false);
  deepEqual(switched, ["Installed", "DesktopApps"], "a hold never switches tabs");
  advance(1000);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(posts.length, 1, "saved once after the move");
  deepEqual(posts[0].order, ["DesktopApps", "AllGames", "Installed", "Soundtracks"]);

  // Switched off: bumpers switch at once again.
  internals.setConfig({ ...internals.state.config, holdToMove: false });
  press(6, true);
  api.showTab(steamShowTab, "AllGames", "DesktopApps");
  deepEqual(switched, ["Installed", "DesktopApps", "AllGames"]);
  press(6, false);

  api.libraryUnmounted();
  assert.equal(catchAll.length, 0, "nothing is watched once the Library closes");
});

test("the OmniLibrary splice routes Steam's onShowTab through Library Tabs", () => {
  const { window } = load();
  window.__tfs = {};
  const context = vm.createContext({ window, console, fetch: async () => ({ ok: false, status: 500, json: async () => null }) });
  vm.runInContext(omniSource, context, { filename: "omnilibrary-tabs-core.js" });
  const calls = [];
  window.__tfsLibraryTabs.showTab = (steamShowTab, id, active) => { calls.push([id, active]); steamShowTab(id); };
  const shown = [];
  const original = (id) => shown.push(id);
  const [props] = window.__tfsOmniTabs.internals.withShowTab([{ tab: "AllGames", onShowTab: original }]);
  assert.notEqual(props.onShowTab, original);
  props.onShowTab("Installed");
  deepEqual(calls, [["Installed", "AllGames"]]);
  deepEqual(shown, ["Installed"]);
  const [again] = window.__tfsOmniTabs.internals.withShowTab([{ tab: "Installed", onShowTab: original }]);
  assert.equal(again.onShowTab, props.onShowTab, "one stable wrapper per Steam callback");
});

test("Library Tabs is a TFS plugin with its own Quick Access page", () => {
  assert.match(popupSource, /id: "library-tabs",\s+title: "Library Tabs"/);
  assert.match(popupSource, /function buildLibraryTabsModel\(/);
  assert.match(popupSource, /api\/library-tabs\/config/);
  const host = read("src/SteamLoader.App/Hosting/SteamLoaderBackgroundHost.cs");
  assert.match(host, /Assets\/library-tabs-core\.js/);
  const catalog = read("src/SteamLoader.App/Infrastructure/Settings/SteamLoaderPluginCatalog.cs");
  assert.match(catalog, /new\("library-tabs", "Library Tabs"/);
  const notice = read("src/SteamLoader.App/ThirdParty/TabMaster/NOTICE.txt");
  assert.match(notice, /github\.com\/Tormak9970\/TabMaster/);
});
