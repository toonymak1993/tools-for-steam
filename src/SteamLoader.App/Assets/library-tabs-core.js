// TFS Library Tabs (SharedJSContext): your own Library tabs with filters,
// and Steam's tabs hidden or put in your order.
//
// Idea and feature set come from TabMaster by Travis Lane (Tormak) and
// Jessebofill (https://github.com/Tormak9970/TabMaster). This is a fresh
// implementation for TFS; no TabMaster code is used.
//
// The tabs are Steam's own Library tabs: omnilibrary-tabs-core.js already
// patches the /library route and splices tabs into the list Steam is about
// to render. It hands that list to arrange() below, which adds the custom
// tabs (Steam's own game grid over a collection of the matching games) and
// applies order and visibility. No DOM is touched.
//
// Settings live in TFS (data\library-tabs.json, /api/library-tabs/config)
// and are edited in the TFS Quick Access tab ("Library Tabs").
//
// Hold LB or RB in the Library to move the current tab: Steam's own bumper
// handler asks for the next tab through the Library's onShowTab, which
// omnilibrary-tabs-core.js routes through showTab() below. A short press
// switches tabs on release as before; a held bumper moves the current tab
// one place per step instead. Button state comes from Steam's catch-all
// gamepad hook, observed only (no input is swallowed).
(() => {
  const version = 3;
  const role = window.__tfsSurfaceRole;
  if (role && role !== "shared") return "skipped";

  const apiBaseFallback = "__STEAMLOADER_API_BASE__";
  const channelName = "ToolsForSteamLibraryTabs";
  const configCacheKey = "ToolsForSteamLibraryTabsConfigV1";
  const knownKey = "ToolsForSteamLibraryTabsKnownV1";
  const customIdPrefix = "tfs-native-tab-";
  const storeIdPrefix = "tfs-native-";
  const maxTabs = 40;
  const maxFilters = 12;
  // Steam's GamepadButton values for the bumpers (BUMPER_LEFT, BUMPER_RIGHT).
  const bumperLeft = 5;
  const bumperRight = 6;
  const holdStartMs = 450;
  const holdRepeatMs = 380;
  const holdMaxMs = 15000;
  const pressWindowMs = 250;
  const saveDelayMs = 700;

  const existing = window.__tfsLibraryTabs;
  if (existing?.version === version && existing.alive?.()) return "injected";
  try { existing?.destroy?.(); } catch {}

  const state = {
    destroyed: false,
    config: null,
    signature: "",
    channel: null,
    fetching: null,
    lastKnown: "",
    retryTimer: 0,
    // Last arrangement: Steam's default row and the ids actually shown.
    lastDefaultIds: [],
    lastVisibleIds: [],
    // Hold-to-move.
    hold: null,
    observer: null,
    observerRegistration: null,
    saveTimer: 0,
    saving: false,
  };

  // -----------------------------------------------------------------------
  // Config
  // -----------------------------------------------------------------------

  const sourceCollections = {
    games: "type-games",
    software: "type-software",
    tools: "type-tools",
    music: "type-music",
    videos: "type-videos",
  };

  const filterDefaults = {
    installed: {},
    platform: { platform: "steam" },
    store: { store: "" },
    collection: { collection: "favorite" },
    title: { text: "" },
    deck: { level: 3 },
    review: { score: 80, compare: "atLeast", source: "steam" },
    playtime: { hours: 1, compare: "atLeast" },
    lastPlayed: { days: 14, compare: "within" },
    purchased: { days: 30, compare: "within" },
    release: { year: new Date().getFullYear() - 1, compare: "from" },
    size: { gb: 10, compare: "atLeast" },
    feature: { feature: 28 },
    demo: {},
    comingSoon: {},
  };

  function clampNumber(value, min, max, fallback) {
    const number = Number(value);
    if (!Number.isFinite(number)) return fallback;
    return Math.min(max, Math.max(min, number));
  }

  function cleanId(value) {
    return String(value ?? "").trim().slice(0, 120);
  }

  function uniqueIds(values) {
    const result = [];
    const seen = new Set();
    for (const value of Array.isArray(values) ? values : []) {
      const id = cleanId(value);
      if (!id || seen.has(id)) continue;
      seen.add(id);
      result.push(id);
      if (result.length >= 300) break;
    }
    return result;
  }

  function normalizeFilter(raw) {
    const type = String(raw?.type || "");
    if (!Object.prototype.hasOwnProperty.call(filterDefaults, type)) return null;
    const filter = { type, invert: raw?.invert === true, ...filterDefaults[type] };
    switch (type) {
      case "platform": filter.platform = raw?.platform === "non-steam" ? "non-steam" : "steam"; break;
      case "store": filter.store = cleanId(raw?.store); break;
      case "collection": filter.collection = cleanId(raw?.collection) || "favorite"; break;
      case "title": filter.text = String(raw?.text ?? "").slice(0, 200); break;
      case "deck": filter.level = clampNumber(raw?.level, 0, 3, 3) | 0; break;
      case "review":
        filter.score = clampNumber(raw?.score, 0, 100, 80);
        filter.compare = raw?.compare === "atMost" ? "atMost" : "atLeast";
        filter.source = raw?.source === "metacritic" ? "metacritic" : "steam";
        break;
      case "playtime":
        filter.hours = clampNumber(raw?.hours, 0, 100000, 1);
        filter.compare = raw?.compare === "atMost" ? "atMost" : "atLeast";
        break;
      case "lastPlayed":
      case "purchased":
        filter.days = clampNumber(raw?.days, 1, 36500, filter.days);
        filter.compare = raw?.compare === "notWithin" ? "notWithin" : "within";
        break;
      case "release":
        filter.year = clampNumber(raw?.year, 1970, 2100, filter.year) | 0;
        filter.compare = raw?.compare === "before" ? "before" : "from";
        break;
      case "size":
        filter.gb = clampNumber(raw?.gb, 0, 100000, 10);
        filter.compare = raw?.compare === "atMost" ? "atMost" : "atLeast";
        break;
      case "feature": filter.feature = clampNumber(raw?.feature, 0, 100000, 28) | 0; break;
      default: break;
    }
    return filter;
  }

  function normalizeTab(raw, index) {
    const id = cleanId(raw?.id).replace(/[^a-z0-9_-]/gi, "").slice(0, 40) || `tab${index + 1}`;
    const include = {};
    for (const key of [...Object.keys(sourceCollections), "hidden"]) include[key] = raw?.include?.[key] === true;
    if (!Object.keys(sourceCollections).some((key) => include[key])) include.games = true;
    return {
      id,
      title: String(raw?.title ?? "").trim().slice(0, 60) || "New Tab",
      include,
      match: raw?.match === "any" ? "any" : "all",
      autoHide: raw?.autoHide === true,
      filters: (Array.isArray(raw?.filters) ? raw.filters : []).map(normalizeFilter).filter(Boolean).slice(0, maxFilters),
    };
  }

  function normalizeConfig(raw) {
    if (!raw || typeof raw !== "object") return null;
    const tabs = [];
    const seen = new Set();
    for (const [index, entry] of (Array.isArray(raw.tabs) ? raw.tabs : []).entries()) {
      const tab = normalizeTab(entry, index);
      if (seen.has(tab.id)) continue;
      seen.add(tab.id);
      tabs.push(tab);
      if (tabs.length >= maxTabs) break;
    }
    return {
      version: 1,
      order: uniqueIds(raw.order),
      hidden: uniqueIds(raw.hidden),
      tabs,
      // Hold LB/RB in the Library to move the current tab (on unless switched off).
      holdToMove: raw.holdToMove !== false,
    };
  }

  function isActive(config = state.config) {
    return Boolean(config && (config.tabs.length || config.order.length || config.hidden.length));
  }

  // -----------------------------------------------------------------------
  // Filters (pure; exposed for tests)
  // -----------------------------------------------------------------------

  const dayMs = 24 * 60 * 60 * 1000;

  function call(app, method) {
    try {
      return typeof app?.[method] === "function" ? app[method]() : undefined;
    } catch {
      return undefined;
    }
  }

  function isShortcut(app) {
    const value = call(app, "BIsModOrShortcut");
    if (typeof value === "boolean") return value;
    return Number(app?.app_type) === 1073741824;
  }

  function releaseTime(app) {
    const canonical = Number(call(app, "GetCanonicalReleaseDate"));
    if (canonical > 0) return canonical;
    return Number(app?.rt_original_release_date) || Number(app?.rt_steam_release_date) || 0;
  }

  function hasNumberIn(values, wanted) {
    if (!values) return false;
    if (typeof values.has === "function") return values.has(wanted);
    if (Array.isArray(values)) return values.includes(wanted);
    return false;
  }

  function compareAtLeast(value, limit, compare) {
    return compare === "atMost" ? value <= limit : value >= limit;
  }

  /** Builds the per-tab test context once (regex, collections, stores). */
  function prepareFilter(filter, env) {
    const prepared = { ...filter };
    if (filter.type === "title") {
      const text = String(filter.text || "").trim();
      prepared.needle = text.toLowerCase();
      // "/pattern/" is a regular expression; anything else is a plain search.
      const regex = /^\/(.+)\/([a-z]*)$/i.exec(text);
      if (regex) {
        try { prepared.regex = new RegExp(regex[1], regex[2].includes("i") ? regex[2] : `${regex[2]}i`); } catch { prepared.regex = null; prepared.invalid = true; }
      }
    } else if (filter.type === "collection") {
      prepared.members = env.collectionMembers?.(filter.collection) || new Set();
    } else if (filter.type === "store") {
      prepared.members = env.storeMembers?.(filter.store) || new Set();
    }
    return prepared;
  }

  function testFilter(app, filter, env) {
    const appId = Number(app?.appid) >>> 0;
    switch (filter.type) {
      case "installed": {
        const override = env.installedOverride?.(appId);
        return typeof override === "boolean" ? override : app?.installed === true;
      }
      case "platform": return filter.platform === "non-steam" ? isShortcut(app) : !isShortcut(app);
      case "store":
      case "collection": return filter.members.has(appId);
      case "title": {
        if (filter.invalid) return false;
        const name = String(app?.display_name || "");
        if (filter.regex) return filter.regex.test(name);
        return !filter.needle || name.toLowerCase().includes(filter.needle);
      }
      case "deck": return (Number(app?.steam_deck_compat_category) || 0) === filter.level;
      case "review": {
        const score = filter.source === "metacritic"
          ? Number(app?.metacritic_score) || 0
          : Number(app?.review_percentage_with_bombs ?? app?.review_percentage) || 0;
        if (!score) return false;
        return compareAtLeast(score, filter.score, filter.compare);
      }
      case "playtime": return compareAtLeast((Number(app?.minutes_playtime_forever) || 0) / 60, filter.hours, filter.compare);
      case "lastPlayed":
      case "purchased": {
        const seconds = filter.type === "lastPlayed" ? Number(app?.rt_last_time_played) || 0 : Number(app?.rt_purchased_time) || 0;
        const within = seconds > 0 && env.now - seconds * 1000 <= filter.days * dayMs;
        return filter.compare === "notWithin" ? !within : within;
      }
      case "release": {
        const seconds = releaseTime(app);
        if (!seconds) return false;
        const year = new Date(seconds * 1000).getFullYear();
        return filter.compare === "before" ? year < filter.year : year >= filter.year;
      }
      case "size": {
        const bytes = Number(app?.size_on_disk) || 0;
        if (!bytes) return false;
        return compareAtLeast(bytes / 1e9, filter.gb, filter.compare);
      }
      case "feature": return hasNumberIn(app?.store_category ?? app?.m_setStoreCategories, filter.feature);
      case "demo": return call(app, "BIsDemo") === true;
      case "comingSoon": return call(app, "BIsUnreleased") === true;
      default: return true;
    }
  }

  /** The apps of one custom tab, in source order. */
  function selectApps(tab, env) {
    const prepared = tab.filters.map((filter) => prepareFilter(filter, env));
    const seen = new Set();
    const result = [];
    for (const [key, collectionId] of Object.entries(sourceCollections)) {
      if (!tab.include[key]) continue;
      for (const app of env.sourceApps?.(collectionId) || []) {
        const appId = Number(app?.appid) >>> 0;
        if (!appId || seen.has(appId)) continue;
        seen.add(appId);
        if (!tab.include.hidden && env.isHidden?.(appId)) continue;
        if (env.isAllowed && !env.isAllowed(app)) continue;
        if (prepared.length) {
          const test = (filter) => {
            let matched = false;
            try { matched = testFilter(app, filter, env); } catch { matched = false; }
            return filter.invert ? !matched : matched;
          };
          if (tab.match === "any" ? !prepared.some(test) : !prepared.every(test)) continue;
        }
        result.push(app);
      }
    }
    return result;
  }

  // -----------------------------------------------------------------------
  // Order and visibility (pure; the Quick Access page uses the same rule)
  // -----------------------------------------------------------------------

  /** Custom tabs join the default row before Soundtracks (else at the end). */
  function withCustomDefaults(steamIds, customIds) {
    const base = steamIds.filter((id) => !id.startsWith(customIdPrefix));
    const soundtracks = base.indexOf("Soundtracks");
    const at = soundtracks >= 0 ? soundtracks : base.length;
    return [...base.slice(0, at), ...customIds, ...base.slice(at)];
  }

  /**
   * Saved order first; a tab the saved order does not know (new Steam tab,
   * new store) goes right after the tab it follows in Steam's default row.
   */
  function orderIds(defaultIds, order) {
    const present = new Set(defaultIds);
    const result = uniqueIds(order).filter((id) => present.has(id));
    const placed = new Set(result);
    defaultIds.forEach((id, index) => {
      if (placed.has(id)) return;
      let at = 0;
      for (let previous = index - 1; previous >= 0; previous -= 1) {
        const position = result.indexOf(defaultIds[previous]);
        if (position >= 0) {
          at = position + 1;
          break;
        }
      }
      result.splice(at, 0, id);
      placed.add(id);
    });
    return result;
  }

  // -----------------------------------------------------------------------
  // Steam lookups
  // -----------------------------------------------------------------------

  function apiBase() {
    const base = window.__steamLoaderApiBase || apiBaseFallback;
    return base.endsWith("/") ? base : `${base}/`;
  }

  function collectionStore() {
    return window.collectionStore || null;
  }

  function steamEnv(isAllowed) {
    const store = collectionStore();
    const memberCache = new Map();
    const storeCache = new Map();
    let installedOverride;
    try { installedOverride = window.__tfsOmniTabs?.installedOverride?.(); } catch {}
    return {
      now: Date.now(),
      isAllowed,
      installedOverride: typeof installedOverride === "function" ? installedOverride : undefined,
      sourceApps(collectionId) {
        try { return store?.GetCollection?.(collectionId)?.allApps || []; } catch { return []; }
      },
      isHidden(appId) {
        try { return store?.BIsHidden?.(appId) === true; } catch { return false; }
      },
      collectionMembers(collectionId) {
        if (!memberCache.has(collectionId)) {
          let ids = new Set();
          try {
            const apps = store?.GetCollection?.(collectionId)?.allApps || [];
            ids = new Set(apps.map((app) => Number(app?.appid) >>> 0));
          } catch {}
          memberCache.set(collectionId, ids);
        }
        return memberCache.get(collectionId);
      },
      storeMembers(storeId) {
        if (!storeCache.has(storeId)) {
          let ids = new Set();
          try {
            const stores = window.__tfsOmniTabs?.stores || [];
            const match = stores.find((entry) => entry.id === storeId);
            ids = new Set(match?.appIds || []);
          } catch {}
          storeCache.set(storeId, ids);
        }
        return storeCache.get(storeId);
      },
    };
  }

  function localize(title) {
    const text = typeof title === "string" ? title : "";
    if (!text.startsWith("#")) return text;
    try {
      const localized = window.LocalizationManager?.LocalizeString?.(text);
      if (typeof localized === "string" && localized && localized !== text) return localized;
    } catch {}
    return text.replace(/^#(LibraryTab_)?/, "").replace(/([a-z])([A-Z])/g, "$1 $2");
  }

  function tabKind(id) {
    if (id.startsWith(customIdPrefix)) return "custom";
    if (id.startsWith(storeIdPrefix)) return "store";
    return "steam";
  }

  function userCollections() {
    try {
      return (collectionStore()?.userCollections || [])
        .filter((collection) => collection?.id && collection.id !== "uncategorized")
        .map((collection) => ({ id: String(collection.id), name: String(collection.displayName || collection.id), dynamic: collection.bIsDynamic === true }))
        .slice(0, 200);
    } catch {
      return [];
    }
  }

  /**
   * What the Quick Access page shows: every tab of Steam's default row (with
   * the custom tabs at their default place) and the user's collections.
   */
  function publishKnown(defaultTabs, counts) {
    try {
      const payload = {
        tabs: defaultTabs.map((tab) => ({
          id: String(tab.id),
          title: localize(tab.title),
          kind: tabKind(String(tab.id)),
          ...(counts.has(tab.id) ? { count: counts.get(tab.id) } : {}),
        })),
        collections: userCollections(),
        stores: (window.__tfsOmniTabs?.stores || []).map((store) => ({ id: store.id, title: store.title })),
      };
      const text = JSON.stringify(payload);
      if (text === state.lastKnown) return;
      state.lastKnown = text;
      window.localStorage?.setItem(knownKey, JSON.stringify({ ...payload, savedAt: Date.now() }));
    } catch {}
  }

  // -----------------------------------------------------------------------
  // The arrangement (called by omnilibrary-tabs-core.js inside Steam's useMemo)
  // -----------------------------------------------------------------------

  /**
   * tabs: Steam's row with the store tabs already in. ctx.makeTab({ id,
   * title, apps }) builds a Steam tab like the store tabs; ctx.isAllowed(app)
   * says whether All Games would show the app. Returns the row to render.
   */
  function arrange(tabs, ctx) {
    const config = state.config;
    if (state.destroyed || !Array.isArray(tabs) || !tabs.length) return tabs;
    const steamTabs = tabs.filter((tab) => !String(tab?.id || "").startsWith(customIdPrefix));
    const counts = new Map();
    const customTabs = [];
    const autoHidden = new Set();
    if (config && typeof ctx?.makeTab === "function") {
      const env = steamEnv(ctx.isAllowed);
      for (const tab of config.tabs) {
        const id = `${customIdPrefix}${tab.id}`;
        let apps = [];
        try { apps = selectApps(tab, env); } catch (error) { console.warn("[TFS Library Tabs] filter failed", tab.title, error); }
        counts.set(id, apps.length);
        if (tab.autoHide && !apps.length) autoHidden.add(id);
        try {
          const built = ctx.makeTab({ id, title: tab.title, apps });
          if (built) customTabs.push(built);
        } catch (error) {
          console.warn("[TFS Library Tabs] tab failed", tab.title, error);
        }
      }
    }

    const byId = new Map([...steamTabs, ...customTabs].map((tab) => [String(tab.id), tab]));
    const defaultIds = withCustomDefaults(steamTabs.map((tab) => String(tab.id)), customTabs.map((tab) => String(tab.id)));
    publishKnown(defaultIds.map((id) => byId.get(id)), counts);
    state.lastDefaultIds = defaultIds;
    if (!config) {
      state.lastVisibleIds = tabs.map((tab) => String(tab?.id || ""));
      return tabs;
    }

    const hidden = new Set(config.hidden);
    const ordered = orderIds(defaultIds, config.order)
      .filter((id) => !hidden.has(id) && !autoHidden.has(id))
      .map((id) => byId.get(id))
      .filter(Boolean);
    // Never an empty row: Steam needs at least one tab.
    const row = ordered.length ? ordered : [byId.get(defaultIds[0])].filter(Boolean);
    state.lastVisibleIds = row.map((tab) => String(tab.id));
    return row;
  }

  // -----------------------------------------------------------------------
  // Moving a tab from the Library (hold LB/RB)
  // -----------------------------------------------------------------------

  /**
   * The saved order after moving `id` one shown tab to the left (-1) or
   * right (+1). Hidden tabs keep their place in the full order. Returns null
   * when the tab cannot move that way.
   */
  function movedOrder(defaultIds, order, visibleIds, id, delta) {
    const full = orderIds(defaultIds, order);
    const present = new Set(full);
    const visible = visibleIds.filter((entry) => present.has(entry));
    const from = visible.indexOf(id);
    const to = from + (delta < 0 ? -1 : 1);
    if (from < 0 || to < 0 || to >= visible.length) return null;
    const neighbour = visible[to];
    const result = full.filter((entry) => entry !== id);
    const at = result.indexOf(neighbour);
    result.splice(delta < 0 ? at : at + 1, 0, id);
    return result;
  }

  function holdToMoveEnabled() {
    return !state.destroyed && Boolean(state.config) && state.config.holdToMove !== false;
  }

  function broadcastConfig(config) {
    try { listen(); state.channel?.postMessage({ type: "config-changed", config, source: "library" }); } catch {}
  }

  async function saveConfigSoon() {
    window.clearTimeout(state.saveTimer);
    state.saveTimer = window.setTimeout(async () => {
      state.saveTimer = 0;
      const config = state.config;
      if (!config || state.destroyed) return;
      if (state.saving) {
        void saveConfigSoon();
        return;
      }
      state.saving = true;
      try {
        const response = await fetch(`${apiBase()}api/library-tabs/config`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(config),
          cache: "no-store",
        });
        if (!response.ok) console.warn(`[TFS Library Tabs] order not saved (${response.status})`);
      } catch (error) {
        console.warn("[TFS Library Tabs] order not saved", error);
      } finally {
        state.saving = false;
      }
    }, saveDelayMs);
  }

  /** Moves a shown Library tab one place; Steam re-renders at once, TFS saves shortly after. */
  function moveTab(id, delta) {
    const config = state.config;
    if (!config || state.destroyed) return false;
    const order = movedOrder(state.lastDefaultIds, config.order, state.lastVisibleIds, String(id || ""), delta);
    if (!order) return false;
    const next = { ...config, order };
    setConfig(next);
    // Keep the row as Steam will draw it, so a held bumper can step again
    // before React has rendered.
    state.lastVisibleIds = movedVisible(state.lastVisibleIds, String(id), delta);
    broadcastConfig(state.config);
    void saveConfigSoon();
    return true;
  }

  function movedVisible(visibleIds, id, delta) {
    const list = [...visibleIds];
    const from = list.indexOf(id);
    const to = from + (delta < 0 ? -1 : 1);
    if (from < 0 || to < 0 || to >= list.length) return list;
    [list[from], list[to]] = [list[to], list[from]];
    return list;
  }

  /** Keeps the moved (still selected) tab in view in Steam's tab row. */
  function revealSelectedTab() {
    try {
      const doc = window.SteamUIStore?.WindowStore?.GamepadUIMainWindowInstance?.BrowserWindow?.document;
      doc?.querySelector?.('[role="tab"][aria-selected="true"]')?.scrollIntoView?.({ block: "nearest", inline: "nearest", behavior: "smooth" });
    } catch {}
  }

  function clearHoldTimers(hold) {
    if (!hold) return;
    window.clearTimeout(hold.timer);
    window.clearInterval(hold.interval);
    hold.timer = 0;
    hold.interval = 0;
  }

  function stepHold(hold) {
    if (state.hold !== hold || hold.released) return;
    if (Date.now() - hold.at > holdMaxMs || !moveTab(hold.activeId, hold.direction)) {
      clearHoldTimers(hold);
      return;
    }
    hold.moved = true;
    window.setTimeout(revealSelectedTab, 60);
  }

  function startMoving(hold) {
    hold.timer = 0;
    if (state.hold !== hold || hold.released || !holdToMoveEnabled()) return;
    const visible = state.lastVisibleIds;
    if (!visible.includes(hold.activeId)) hold.activeId = visible[0] || hold.activeId;
    stepHold(hold);
    if (hold.moved) hold.interval = window.setInterval(() => stepHold(hold), holdRepeatMs);
  }

  /** Ends a held bumper: a short press switches tabs now, a hold only moved. */
  function finishHold(hold) {
    if (!hold) return;
    clearHoldTimers(hold);
    hold.released = true;
    if (state.hold === hold) state.hold = null;
    const deferred = hold.deferred;
    hold.deferred = null;
    if (deferred && !hold.moved) {
      try { deferred.showTab(deferred.targetId); } catch (error) { console.warn("[TFS Library Tabs] tab switch failed", error); }
    }
  }

  /** Steam's catch-all gamepad hook: (button, isDown, isRepeat). Observes only. */
  function observeButton(button, isDown = true, isRepeat = false) {
    try {
      if (button !== bumperLeft && button !== bumperRight) return false;
      if (isDown === false) {
        if (state.hold?.button === button) finishHold(state.hold);
        return false;
      }
      if (isRepeat) return false;
      // A new press: whatever the previous one wanted happens now.
      if (state.hold) finishHold(state.hold);
      state.hold = {
        button,
        direction: button === bumperLeft ? -1 : 1,
        at: Date.now(),
        deferred: null,
        activeId: "",
        moved: false,
        released: false,
        timer: 0,
        interval: 0,
      };
    } catch {}
    return false;
  }

  function attachObserver() {
    const focusNav = window.FocusNavController;
    if (state.destroyed || typeof focusNav?.SetCatchAllGamepadInput !== "function") return;
    detachObserver();
    // Steam asks the newest handler first, so register on every Library
    // mount: another handler that swallows a button cannot hide its release.
    const observer = (button, isDown, isRepeat) => observeButton(button, isDown, isRepeat);
    observer.__tfsLibraryTabsHold = true;
    const handlers = focusNav.m_rgCatchAllGamepadInput;
    if (Array.isArray(handlers)) {
      for (let index = handlers.length - 1; index >= 0; index -= 1) {
        if (handlers[index]?.__tfsLibraryTabsHold) handlers.splice(index, 1);
      }
    }
    state.observer = observer;
    try { state.observerRegistration = focusNav.SetCatchAllGamepadInput(observer) || null; } catch { state.observer = null; }
  }

  function detachObserver() {
    const observer = state.observer;
    state.observer = null;
    try { state.observerRegistration?.Unregister?.(); } catch {}
    state.observerRegistration = null;
    try {
      const handlers = window.FocusNavController?.m_rgCatchAllGamepadInput;
      const index = Array.isArray(handlers) && observer ? handlers.indexOf(observer) : -1;
      if (index >= 0) handlers.splice(index, 1);
    } catch {}
    if (state.hold) finishHold(state.hold);
  }

  /**
   * Called for every tab change Steam's Library asks for. `showTab` is
   * Steam's own onShowTab, `activeId` the tab shown now. A change that comes
   * from a fresh bumper press waits for the release (or turns into a move).
   */
  function showTab(steamShowTab, targetId, activeId) {
    const hold = state.hold;
    if (!holdToMoveEnabled() || !hold || hold.released) return steamShowTab(targetId);
    if (hold.deferred) return undefined; // Steam repeating the held bumper.
    if (Date.now() - hold.at > pressWindowMs) return steamShowTab(targetId);
    hold.deferred = { showTab: steamShowTab, targetId };
    hold.activeId = String(activeId || "");
    hold.timer = window.setTimeout(() => startMoving(hold), holdStartMs);
    return undefined;
  }

  /** Live count for the Quick Access editor (it reaches this window as opener). */
  function preview(rawTab) {
    try {
      const tab = normalizeTab(rawTab, 0);
      let allowed;
      try { allowed = window.__tfsOmniTabs?.allGamesFilter?.(); } catch {}
      const apps = selectApps(tab, steamEnv(typeof allowed === "function" ? allowed : undefined));
      return { count: apps.length, sample: apps.slice(0, 3).map((app) => String(app?.display_name || "")) };
    } catch {
      return null;
    }
  }

  // -----------------------------------------------------------------------
  // Loading and change notifications
  // -----------------------------------------------------------------------

  function configSignature(config) {
    return config ? JSON.stringify(config) : "";
  }

  function setConfig(raw, { persist = true } = {}) {
    const config = normalizeConfig(raw);
    const signature = configSignature(config);
    state.config = config;
    if (persist) {
      try {
        if (config) window.localStorage?.setItem(configCacheKey, signature);
        else window.localStorage?.removeItem(configCacheKey);
      } catch {}
    }
    if (signature === state.signature) return false;
    state.signature = signature;
    try { window.__tfsOmniTabs?.invalidate?.(); } catch {}
    return true;
  }

  function readCachedConfig() {
    try {
      const text = window.localStorage?.getItem(configCacheKey);
      return text ? JSON.parse(text) : null;
    } catch {
      return null;
    }
  }

  async function refresh() {
    if (state.destroyed) return state.config;
    if (state.fetching) return state.fetching;
    window.clearTimeout(state.retryTimer);
    state.fetching = (async () => {
      try {
        const response = await fetch(`${apiBase()}api/library-tabs/config`, { cache: "no-store" });
        if (response.ok) {
          setConfig(await response.json());
        } else if (response.status >= 400 && response.status < 500) {
          // Library Tabs is switched off: Steam's row as Steam builds it.
          setConfig(null);
        }
      } catch {
        // TFS is not answering: keep the last known layout, try again later.
        state.retryTimer = window.setTimeout(() => { void refresh(); }, 15000);
      } finally {
        state.fetching = null;
      }
      return state.config;
    })();
    return state.fetching;
  }

  function listen() {
    try {
      if (state.channel || typeof window.BroadcastChannel !== "function") return;
      state.channel = new window.BroadcastChannel(channelName);
      state.channel.addEventListener("message", (event) => {
        const data = event?.data;
        if (data?.type === "config-changed") {
          if (data.config && typeof data.config === "object") setConfig(data.config);
          else void refresh();
        } else if (data?.type === "disabled") {
          setConfig(null);
        }
      });
    } catch {
      state.channel = null;
    }
  }

  function destroy() {
    detachObserver();
    if (state.saveTimer && state.config) {
      // A move from the Library is still unsaved: save it now.
      window.clearTimeout(state.saveTimer);
      state.saveTimer = 0;
      try {
        void fetch(`${apiBase()}api/library-tabs/config`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(state.config),
          cache: "no-store",
        }).catch(() => {});
      } catch {}
    }
    state.destroyed = true;
    window.clearTimeout(state.retryTimer);
    try { state.channel?.close?.(); } catch {}
    state.channel = null;
    try { window.__tfsOmniTabs?.invalidate?.(); } catch {}
  }

  window.__tfsLibraryTabs = {
    version,
    alive: () => !state.destroyed,
    // On (a config, even an empty one) means arrange() should see every row.
    active: () => !state.destroyed && Boolean(state.config),
    get customized() {
      return isActive();
    },
    arrange,
    preview,
    refresh,
    destroy,
    // Hold LB/RB to move (omnilibrary-tabs-core.js calls these).
    showTab,
    moveTab,
    libraryMounted: attachObserver,
    libraryUnmounted: detachObserver,
    get config() {
      return state.config;
    },
    internals: {
      normalizeConfig,
      normalizeFilter,
      selectApps,
      testFilter,
      prepareFilter,
      orderIds,
      withCustomDefaults,
      arrange,
      movedOrder,
      observeButton,
      setConfig,
      state,
      knownKey,
      configCacheKey,
    },
  };

  setConfig(readCachedConfig(), { persist: false });
  listen();
  // Injected again while the Library is open: watch the bumpers right away.
  try { if (window.__tfsOmniTabs?.internals?.state?.mounted > 0) attachObserver(); } catch {}
  void refresh();
  return "injected";
})();
