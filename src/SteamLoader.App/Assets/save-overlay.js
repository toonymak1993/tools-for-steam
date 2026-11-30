// TFS SaveOverlay (SharedJSContext).
//
// Steam opens Big Picture's side menus (STEAM menu = 1, Quick Access = 2) in
// the Big Picture window even when another window is in front. Windows refuses
// Steam's own foreground request in that case (foreground lock), so the menu
// opens invisibly behind the active window. This script watches the menu state
// and the Home / Quick Access button handlers of the Big Picture window and,
// whenever a menu opens while that window has no focus, asks the TFS backend to
// bring Big Picture to the front (POST /api/save-overlay/claim). While the menu
// stays open without focus the request is repeated a few times, in case another
// window takes the foreground back.
//
// The in-game overlay is drawn inside the game itself, so for it the game's
// window has to be in front instead: when Steam activates the overlay (or an
// overlay side menu opens) the game's PID is sent with target=game.
(() => {
  const version = 2;
  const role = window.__tfsSurfaceRole;
  if (role && role !== "shared") return "skipped";

  const previous = window.__tfsSaveOverlay;
  if (previous?.version === version) return "injected";
  try { previous?.destroy?.(); } catch {}

  const apiBaseFallback = "__STEAMLOADER_API_BASE__";
  const pollMs = 100;
  const retryMs = 600;
  const maxRetries = 3;
  const menuNames = { 1: "main", 2: "quick-access" };

  const state = {
    timer: 0,
    destroyed: false,
    lastMenu: 0,
    retries: 0,
    nextRetryAt: 0,
    inFlight: false,
    wrappedInstance: null,
    originals: {},
    claims: 0,
    lastResult: null,
    overlayRegistration: null,
    overlayActive: new Map(),
    overlayMenus: new Map(),
    gameInFlight: new Set(),
  };

  function apiBase() {
    const base = window.__steamLoaderApiBase || apiBaseFallback;
    return base.endsWith("/") ? base : `${base}/`;
  }

  function mainInstance() {
    try {
      const store = window.SteamUIStore?.WindowStore || window.SteamUIStore?.m_WindowStore;
      return store?.GamepadUIMainWindowInstance || null;
    } catch {
      return null;
    }
  }

  function openMenu(instance) {
    try {
      const menuStore = instance?.MenuStore;
      if (!menuStore) return 0;
      const value = typeof menuStore.GetOpenSideMenu === "function"
        ? menuStore.GetOpenSideMenu()
        : menuStore.m_eOpenSideMenu;
      return Number(value) || 0;
    } catch {
      return 0;
    }
  }

  /** True when the Big Picture window is visible and owns keyboard focus. */
  function hasForeground(instance) {
    try {
      const doc = instance?.BrowserWindow?.document;
      if (!doc) return true; // Unknown window: never claim blindly.
      return doc.visibilityState === "visible" && doc.hasFocus();
    } catch {
      return true;
    }
  }

  async function claim(menu, reason) {
    if (state.inFlight || state.destroyed) return;
    state.inFlight = true;
    state.claims += 1;
    try {
      const query = `menu=${encodeURIComponent(menu)}&reason=${encodeURIComponent(reason)}`;
      const response = await fetch(`${apiBase()}api/save-overlay/claim?${query}`, { method: "POST", cache: "no-store" });
      state.lastResult = await response.json().catch(() => null);
    } catch (error) {
      state.lastResult = { success: false, outcome: `fetch-failed:${String(error?.message || error)}` };
    } finally {
      state.inFlight = false;
    }
  }

  async function claimGame(pid, menu, reason) {
    pid = Number(pid) || 0;
    if (!pid || state.destroyed || state.gameInFlight.has(pid)) return;
    state.gameInFlight.add(pid);
    state.claims += 1;
    try {
      const query = `target=game&pid=${pid}&menu=${encodeURIComponent(menu)}&reason=${encodeURIComponent(reason)}`;
      const response = await fetch(`${apiBase()}api/save-overlay/claim?${query}`, { method: "POST", cache: "no-store" });
      state.lastResult = await response.json().catch(() => null);
    } catch (error) {
      state.lastResult = { success: false, outcome: `fetch-failed:${String(error?.message || error)}` };
    } finally {
      state.gameInFlight.delete(pid);
    }
  }

  /** Steam calls this when a game's in-game overlay opens or closes. */
  function onOverlayActivated(pid, appId, active, openMainMenu) {
    pid = Number(pid) || 0;
    if (!pid) return;
    if (!active) {
      state.overlayActive.delete(pid);
      return;
    }
    state.overlayActive.set(pid, Date.now());
    void claimGame(pid, openMainMenu ? "main" : "overlay", "overlay-activated");
    // The game (or a launcher/tool window) can grab focus back right after.
    window.setTimeout(() => {
      if (state.overlayActive.has(pid)) void claimGame(pid, "overlay", "overlay-retry");
    }, 700);
  }

  function registerOverlayHook() {
    if (state.overlayRegistration) return;
    try {
      const register = window.SteamClient?.Overlay?.RegisterForOverlayActivated;
      if (typeof register !== "function") return;
      state.overlayRegistration = register.call(window.SteamClient.Overlay, onOverlayActivated) || { unregister() {} };
    } catch {}
  }

  /** Side menus opened inside a game's overlay (e.g. the TFS shortcuts). */
  function watchOverlayMenus() {
    let entries = [];
    try {
      const store = window.SteamUIStore?.WindowStore || window.SteamUIStore?.m_WindowStore;
      const map = store?.m_mapOverlayPopupByPID;
      entries = map && typeof map.entries === "function" ? Array.from(map.entries()) : [];
    } catch {}
    const seen = new Set();
    for (const [rawPid, instance] of entries) {
      const pid = Number(rawPid) || 0;
      if (!pid) continue;
      seen.add(pid);
      const menu = openMenu(instance);
      const previousMenu = state.overlayMenus.get(pid) || 0;
      if (menu !== 0 && menu !== previousMenu) {
        void claimGame(pid, menuNames[menu] || "unknown", "overlay-menu-open");
      }
      state.overlayMenus.set(pid, menu);
    }
    for (const pid of Array.from(state.overlayMenus.keys())) {
      if (!seen.has(pid)) state.overlayMenus.delete(pid);
    }
  }

  function requestClaim(instance, menuValue, reason) {
    if (hasForeground(instance)) return;
    void claim(menuNames[menuValue] || "unknown", reason);
  }

  /** Button handlers fire before the menu state changes: claim right away. */
  function wrapButtons(instance) {
    if (!instance || state.wrappedInstance === instance) return;
    unwrapButtons();
    const wrap = (name, menuValue, reason) => {
      const original = instance[name];
      if (typeof original !== "function") return;
      state.originals[name] = Object.prototype.hasOwnProperty.call(instance, name) ? original : null;
      const wrapped = function saveOverlayWrapped(...args) {
        try { requestClaim(instance, menuValue, reason); } catch {}
        return original.apply(this, args);
      };
      wrapped.__tfsSaveOverlay = true;
      instance[name] = wrapped;
    };
    wrap("OnHomeButtonPressed", 1, "home-button");
    wrap("OnQuickAccessButtonPressed", 2, "quick-access-button");
    state.wrappedInstance = instance;
  }

  function unwrapButtons() {
    const instance = state.wrappedInstance;
    if (!instance) return;
    for (const [name, original] of Object.entries(state.originals)) {
      try {
        if (instance[name]?.__tfsSaveOverlay) {
          if (original) instance[name] = original;
          else delete instance[name];
        }
      } catch {}
    }
    state.originals = {};
    state.wrappedInstance = null;
  }

  function tick() {
    if (state.destroyed) return;
    try { registerOverlayHook(); watchOverlayMenus(); } catch {}
    try {
      const instance = mainInstance();
      if (instance) {
        wrapButtons(instance);
        const menu = openMenu(instance);
        const now = Date.now();
        if (menu !== 0 && menu !== state.lastMenu) {
          // A side menu just opened (or switched sides).
          state.retries = 0;
          state.nextRetryAt = now + retryMs;
          requestClaim(instance, menu, "menu-open");
        } else if (menu !== 0 && now >= state.nextRetryAt && state.retries < maxRetries && !hasForeground(instance)) {
          // Still open, still behind another window: try again.
          state.retries += 1;
          state.nextRetryAt = now + retryMs;
          requestClaim(instance, menu, `retry-${state.retries}`);
        }
        state.lastMenu = menu;
      }
    } catch {}
    state.timer = window.setTimeout(tick, pollMs);
  }

  function destroy() {
    state.destroyed = true;
    window.clearTimeout(state.timer);
    unwrapButtons();
    try { state.overlayRegistration?.unregister?.(); } catch {}
    state.overlayRegistration = null;
    if (window.__tfsSaveOverlay?.version === version) delete window.__tfsSaveOverlay;
  }

  window.__tfsSaveOverlay = {
    version,
    destroy,
    get claims() { return state.claims; },
    get lastResult() { return state.lastResult; },
    claimNow: (menu = "unknown") => claim(menu, "manual"),
  };

  tick();
  return "injected";
})();
