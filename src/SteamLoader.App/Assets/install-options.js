// OmniLibrary install page (SharedJSContext).
//
// A real Big Picture route (/tfs/install/:appId) built from Steam's own
// components (window.__tfs.ui), opened by the download row's Install action
// for Epic and GOG games before their first download:
//  - install location: the store's default folder or a Games folder on any
//    other local drive, each with its free space;
//  - game language (GOG builds per language), preset to Windows' language;
//  - owned DLC on or off;
//  - the size of the download against the free space of the chosen drive.
// Xbox games are placed by Windows and start right away, like before.
(() => {
  const version = 1;
  const apiBaseFallback = "__STEAMLOADER_API_BASE__";
  const pageRoute = "/tfs/install/:appId";
  const storeChannelName = "ToolsForSteamOmniLibraryStores";
  const optionStores = ["epic-games", "gog-galaxy"];

  const previous = window.__tfsInstallOptions;
  if (previous?.version === version) return;
  try { previous?.destroy?.(); } catch {}

  const state = {
    routeRemover: null,
    routeTimer: 0,
    destroyed: false,
  };

  // -----------------------------------------------------------------------
  // Pure helpers (tests reach them through window.__tfsInstallOptionsTestHooks)
  // -----------------------------------------------------------------------

  function formatBytes(value) {
    const bytes = Math.max(0, Number(value) || 0);
    if (bytes >= 1024 ** 4) return `${(bytes / 1024 ** 4).toFixed(2)} TB`;
    if (bytes >= 1024 ** 3) return `${(bytes / 1024 ** 3).toFixed(1)} GB`;
    if (bytes >= 1024 ** 2) return `${(bytes / 1024 ** 2).toFixed(0)} MB`;
    return bytes > 0 ? `${Math.max(1, Math.round(bytes / 1024))} KB` : "unknown";
  }

  /** True when the install page should come before this game's download. */
  function needsInstallPage(record) {
    const game = record?.game;
    if (!game || !optionStores.includes(record.storeId)) return false;
    if (game.installed || game.cloudPlayable || game.isPreloaded) return false;
    if (game.requiresExternalLauncher === true || game.externalAction) return false;
    const status = String(game.download?.status || "idle").toLowerCase();
    return status === "idle" || status === "canceled" || status === "completed";
  }

  /** Disk size of the chosen language (GOG), else the game's size. */
  function requiredBytes(options, language) {
    const match = (options?.languages || []).find((entry) => entry.code === language);
    return Math.max(0, Number(match?.diskBytes ?? options?.diskBytes) || 0);
  }

  /** "38.2 GB needed · 120.5 GB free" plus a warning when it does not fit. */
  function spaceSummary(options, path, language) {
    const location = (options?.locations || []).find((entry) => entry.path === path);
    const needed = requiredBytes(options, language);
    const free = Math.max(0, Number(location?.freeBytes) || 0);
    const parts = [];
    if (needed > 0) parts.push(`${formatBytes(needed)} needed`);
    if (free > 0) parts.push(`${formatBytes(free)} free`);
    return {
      text: parts.join(" · "),
      fits: !(needed > 0 && free > 0 && needed > free),
    };
  }

  function installBody(record, options, choice) {
    return {
      storeId: record.storeId,
      gameId: record.game.id,
      installPath: choice.path || null,
      language: (options?.languages || []).length ? choice.language || null : null,
      includeDlc: Number(options?.dlcCount) > 0 ? choice.includeDlc !== false : null,
    };
  }

  window.__tfsInstallOptionsTestHooks = { formatBytes, needsInstallPage, requiredBytes, spaceSummary, installBody };

  // -----------------------------------------------------------------------
  // Backend
  // -----------------------------------------------------------------------

  function apiBase() {
    const base = window.__steamLoaderApiBase || apiBaseFallback;
    return base.endsWith("/") ? base : `${base}/`;
  }

  async function api(path, method = "GET", body = undefined) {
    const init = { method, cache: "no-store" };
    if (body !== undefined) {
      init.headers = { "Content-Type": "application/json" };
      init.body = JSON.stringify(body);
    }
    const response = await fetch(`${apiBase()}${String(path).replace(/^\//, "")}`, init);
    const payload = await response.json().catch(() => null);
    return { ok: response.ok, status: response.status, payload };
  }

  function announce(appId, status) {
    if (typeof window.BroadcastChannel !== "function") return;
    try {
      const channel = new window.BroadcastChannel(storeChannelName);
      channel.postMessage({ type: "download-status-changed", appId, status });
      channel.close();
    } catch {}
  }

  // -----------------------------------------------------------------------
  // Page
  // -----------------------------------------------------------------------

  /** Steam's labelled dropdown field (see metadata-editor.js). */
  function resolveDropdownItem(core) {
    const webpack = core.webpack;
    const dropdown = core.ui?.Dropdown;
    const isField = (value) => {
      const source = typeof value === "function" ? webpack?.getSourceText?.(value) || "" : "";
      return source.includes("dropDownControlRef") && source.includes("explainerTitle");
    };
    try {
      for (const module of webpack?.getModules?.() || []) {
        const exportsObject = module?.exports ?? module;
        if (!exportsObject || typeof exportsObject !== "object") continue;
        const values = Object.values(exportsObject);
        if (dropdown && !values.includes(dropdown)) continue;
        const match = values.find(isField);
        if (match) return match;
      }
    } catch {}
    const fallback = core.ui?.DropdownItem;
    return fallback && isField(fallback) ? fallback : null;
  }

  function createPage(core) {
    const React = core.React;
    const h = React.createElement;
    const ui = core.ui || {};
    const DropdownItem = resolveDropdownItem(core);

    function Row({ children }) {
      return h("div", { className: "tfs-install-row", style: { minWidth: 0 } }, children);
    }

    function Button({ onClick, children, disabled }) {
      if (ui.DialogButton) {
        return h(ui.DialogButton, { onClick, disabled, style: { width: "auto", minWidth: "160px", marginTop: "6px" } }, children);
      }
      return h("button", { type: "button", className: "DialogButton gpfocus Focusable", onClick, disabled, tabIndex: 0 }, children);
    }

    function Note({ children, tone }) {
      return h("div", {
        style: {
          fontSize: "14px",
          lineHeight: 1.4,
          margin: "4px 0 10px",
          color: tone === "warning" ? "#ffc82c" : "rgba(255,255,255,.65)",
        },
      }, children);
    }

    function Choice({ label, description, value, options, onChange }) {
      const rgOptions = options.map((option, index) => ({ data: index, label: option.label }));
      const selected = Math.max(0, options.findIndex((option) => option.value === value));
      const select = (option) => onChange(options[Number(option?.data ?? 0)]?.value);
      if (DropdownItem) {
        return h(Row, null, h(DropdownItem, {
          label, description, rgOptions, selectedOption: selected, onChange: select, menuLabel: label,
          layout: "below", childrenContainerWidth: "max", contextMenuPositionOptions: { bMatchWidth: false },
        }));
      }
      return h(Row, null, h(Button, { onClick: () => select({ data: (selected + 1) % options.length }) },
        `${label}: ${options[selected]?.label || ""}`));
    }

    function Toggle({ label, description, checked, onChange }) {
      if (ui.ToggleField) {
        return h(Row, null, h(ui.ToggleField, { label, description, checked, onChange: (value) => onChange(Boolean(value)) }));
      }
      return h(Row, null, h(Button, { onClick: () => onChange(!checked) }, `${label}: ${checked ? "On" : "Off"}`));
    }

    return function TfsOmniLibraryInstallPage(props) {
      const appId = Number(props?.match?.params?.appId || 0) || 0;
      const [record, setRecord] = React.useState(null);
      const [options, setOptions] = React.useState(null);
      const [choice, setChoice] = React.useState(null);
      const [error, setError] = React.useState("");
      const [busy, setBusy] = React.useState(false);

      React.useEffect(() => {
        let alive = true;
        (async () => {
          const gameResult = await api(`api/unifystore/games/${encodeURIComponent(appId)}`).catch(() => ({ ok: false }));
          const storeId = String(gameResult.payload?.storeId || "");
          const game = gameResult.payload?.game || null;
          if (!alive) return;
          if (!gameResult.ok || !game || !optionStores.includes(storeId)) {
            setError("This game has no install options.");
            return;
          }
          const loaded = { storeId, game };
          setRecord(loaded);
          const query = new URLSearchParams({ storeId, gameId: String(game.id) });
          const optionsResult = await api(`api/unifystore/games/install-options?${query}`).catch(() => ({ ok: false }));
          if (!alive) return;
          if (!optionsResult.ok || !optionsResult.payload) {
            setError(optionsResult.payload?.message || "The store did not answer. Try again in a moment.");
            return;
          }
          const payload = optionsResult.payload;
          setOptions(payload);
          setChoice({
            path: String(payload.selectedPath || payload.locations?.[0]?.path || ""),
            language: String(payload.selectedLanguage || ""),
            includeDlc: payload.includeDlc !== false,
          });
        })();
        return () => { alive = false; };
      }, [appId]);

      const back = () => {
        if (!core.routes?.back?.()) {
          try { window.history.back(); } catch {}
        }
      };

      const install = async () => {
        if (!record || !options || !choice) return;
        setBusy(true);
        setError("");
        const result = await api("api/unifystore/games/install", "POST", installBody(record, options, choice))
          .catch(() => ({ ok: false }));
        setBusy(false);
        if (result.ok) {
          announce(appId, "preparing");
          back();
        } else {
          setError(result.payload?.message || "The download could not be started.");
        }
      };

      const page = { padding: "56px 36px 40px", height: "100%", boxSizing: "border-box", overflowY: "auto", color: "#fff" };
      const title = String(record?.game?.title || window.appStore?.GetAppOverviewByAppID?.(appId)?.display_name || "").trim();
      const header = h("div", { style: { display: "flex", alignItems: "baseline", gap: "14px", marginBottom: "10px" } },
        h("h2", { style: { margin: 0, fontSize: "26px" } }, "Install"),
        title ? h("div", { style: { opacity: 0.6, fontSize: "16px" } }, title) : null);
      if (error && !options) {
        return h("div", { style: page }, header, h(Note, { tone: "warning" }, error), h(Button, { onClick: back }, "Back"));
      }
      if (!options || !choice) {
        return h("div", { style: page }, header, h(Note, null, "Asking the store for sizes and languages…"));
      }

      const space = spaceSummary(options, choice.path, choice.language);
      const Focusable = ui.Focusable;
      const rows = [
        h(Choice, {
          key: "location",
          label: "Install location",
          description: "The game gets its own folder inside.",
          value: choice.path,
          options: (options.locations || []).map((location) => ({
            value: location.path,
            label: `${location.label}${Number(location.freeBytes) > 0 ? ` · ${formatBytes(location.freeBytes)} free` : ""}`,
          })),
          onChange: (path) => setChoice((current) => ({ ...current, path })),
        }),
        (options.languages || []).length
          ? h(Choice, {
            key: "language",
            label: "Game language",
            value: choice.language,
            options: options.languages.map((language) => ({ value: language.code, label: language.label })),
            onChange: (language) => setChoice((current) => ({ ...current, language })),
          })
          : null,
        Number(options.dlcCount) > 0
          ? h(Toggle, {
            key: "dlc",
            label: `Install owned DLC (${options.dlcCount})`,
            description: "DLC goes into the game's folder, like in the store's own launcher.",
            checked: choice.includeDlc,
            onChange: (includeDlc) => setChoice((current) => ({ ...current, includeDlc })),
          })
          : null,
        space.text ? h(Note, { key: "space", tone: space.fits ? "" : "warning" },
          space.fits ? space.text : `${space.text}. Not enough space on this drive.`) : null,
        options.warning ? h(Note, { key: "warning", tone: "warning" }, options.warning) : null,
        error ? h(Note, { key: "error", tone: "warning" }, error) : null,
        h(Row, { key: "actions" }, h("div", { style: { display: "flex", gap: "12px", flexWrap: "wrap" } },
          h(Button, { onClick: install, disabled: busy || !space.fits }, busy ? "Starting…" : "Install"),
          h(Button, { onClick: back, disabled: busy }, "Cancel"))),
      ].filter(Boolean);

      return h("div", { style: page },
        header,
        h(Focusable || "div", {
          ...(Focusable ? { "flow-children": "column" } : {}),
          style: { maxWidth: "860px", minWidth: 0 },
        }, ...rows));
    };
  }

  async function registerRoute() {
    window.clearTimeout(state.routeTimer);
    if (state.destroyed || state.routeRemover) return;
    const core = window.__tfs;
    if (!core?.routes?.add) {
      state.routeTimer = window.setTimeout(registerRoute, 2000);
      return;
    }
    try {
      await core.whenReady;
      if (state.destroyed || state.routeRemover || !core.React) return;
      if (core.routes.has?.(pageRoute)) core.routes.remove(pageRoute);
      state.routeRemover = core.routes.add(pageRoute, createPage(core), { name: "OmniLibrary Install", exact: true });
    } catch (error) {
      console.warn("[TFS Install] route failed", error);
      state.routeTimer = window.setTimeout(registerRoute, 10000);
    }
  }

  /** Opens the install page; false when it is not available (the caller installs directly). */
  function open(appId, record) {
    const id = Number(appId) || 0;
    const routes = window.__tfs?.routes;
    if (!id || !routes?.navigate || !state.routeRemover) return false;
    if (record && !needsInstallPage(record)) return false;
    routes.navigate(`/tfs/install/${id}`);
    return true;
  }

  function destroy() {
    state.destroyed = true;
    window.clearTimeout(state.routeTimer);
    try { state.routeRemover?.(); } catch {}
    state.routeRemover = null;
    if (window.__tfsInstallOptions?.version === version) delete window.__tfsInstallOptions;
  }

  window.__tfsInstallOptions = { version, destroy, open, needsInstallPage };
  void registerRoute();
})();
