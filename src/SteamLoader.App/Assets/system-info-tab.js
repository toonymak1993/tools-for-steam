// System rows inside Steam's own Quick Access tabs (SharedJSContext), like a Steam Deck:
//  - Performance tab: battery (level, charge/discharge power, time left), chip/GPU
//    temperatures and fan speeds where Windows exposes them.
//  - Quick Settings tab: Wi-Fi (on/off, networks, connect with Steam's keyboard) and
//    Bluetooth (on/off, paired devices, search and pair without Windows' pairing dialog).
// Built from Steam's own Quick Access components through core.qam.patchTab, one column,
// every action reachable with a controller. Backend: /api/system-info/*.
(() => {
  // 1: first version.
  const version = 2;

  // -----------------------------------------------------------------------
  // Pure helpers (tests: window.__tfsSystemInfoTestHooks)
  // -----------------------------------------------------------------------

  const fill = (template, values) => template.replace(/\{(\w+)\}/g, (_, key) => String(values[key] ?? ""));

  /** 95 -> "1 h 35 min", 40 -> "40 min". */
  function formatDuration(minutes, t) {
    const value = Math.round(Number(minutes));
    if (!Number.isFinite(value) || value < 0) return "";
    const hours = Math.floor(value / 60);
    const rest = value % 60;
    if (!hours) return fill(t.minutes, { m: rest });
    return rest ? fill(t.hoursMinutes, { h: hours, m: rest }) : fill(t.hours, { h: hours });
  }

  function formatWatts(value, language) {
    const number = Math.abs(Number(value) || 0);
    return `${number.toLocaleString(language === "german" ? "de-DE" : "en-US", { maximumFractionDigits: 1 })} W`;
  }

  /** "Lädt mit 14,1 W · voll in 1 h 45 min" and friends. */
  function batteryDescription(battery, t, language = "english") {
    if (!battery?.present) return "";
    const parts = [];
    if (battery.charging) {
      parts.push(battery.rateWatts > 0 ? fill(t.chargingAt, { watts: formatWatts(battery.rateWatts, language) }) : t.charging);
      if (battery.minutesToFull > 0) parts.push(fill(t.fullIn, { time: formatDuration(battery.minutesToFull, t) }));
    } else if (battery.pluggedIn) {
      parts.push(battery.percent >= 99 ? t.charged : t.pluggedNotCharging);
    } else {
      parts.push(battery.rateWatts < 0 ? fill(t.dischargingAt, { watts: formatWatts(battery.rateWatts, language) }) : t.onBattery);
      if (battery.minutesRemaining > 0) parts.push(fill(t.timeLeft, { time: formatDuration(battery.minutesRemaining, t) }));
    }
    return parts.join(" · ");
  }

  function temperatureLabel(reading, t) {
    return reading?.kind === "apu" ? t.apuTemperature : t.gpuTemperature;
  }

  /** Normalizes Windows' 0–5 signal bars to 0–4. */
  function signalLevel(bars) {
    const value = Number(bars);
    if (!Number.isFinite(value) || value < 0) return 0;
    return Math.max(0, Math.min(4, Math.round(value >= 5 ? 4 : value)));
  }

  /** "Verbunden · 5 GHz", "Gespeichert · 2.4 GHz", "Gesichert", "Offen". */
  function networkDescription(network, wifi, t) {
    const status = wifi?.connectingSsid === network.ssid
      ? t.connecting
      : network.connected ? t.connected
        : network.saved ? t.saved
          : network.secured ? t.secured : t.open;
    return [status, network.band].filter(Boolean).join(" · ");
  }

  /** What A on a network does: "menu" (connected), "connect" (saved/open), "password" (new secured). */
  function networkAction(network) {
    if (network.connected) return "menu";
    if (network.saved || !network.secured) return "connect";
    return "password";
  }

  function wifiMessage(code, t) {
    return {
      "wrong-password": t.wifiWrongPassword,
      "not-available": t.wifiNotAvailable,
      timeout: t.wifiTimeout,
      unsupported: t.wifiUnsupported,
      "access-denied": t.wifiAccessDenied,
      failed: t.wifiFailed,
    }[code] || "";
  }

  /** Paired devices first (connected on top), then nearby ones with a real name. */
  function splitBluetoothDevices(devices) {
    const list = Array.isArray(devices) ? devices : [];
    const generic = /^(bluetooth device|bluetooth-gerät|unknown|)$/i;
    return {
      paired: list.filter((device) => device.isPaired),
      nearby: list.filter((device) => !device.isPaired && !generic.test(String(device.name || "").trim())).slice(0, 15),
    };
  }

  function bluetoothDescription(bluetooth, t) {
    if (!bluetooth?.available && bluetooth?.radioStateKnown) return t.bluetoothMissing;
    if (!bluetooth?.powered) return t.off;
    const connected = (bluetooth.devices || []).filter((device) => device.isPaired && device.isConnected);
    if (connected.length) return fill(t.connectedTo, { name: connected.map((device) => device.name).join(", ") });
    const paired = (bluetooth.devices || []).filter((device) => device.isPaired).length;
    return paired ? fill(t.pairedCount, { count: paired }) : t.noDevices;
  }

  /** Puts our sections into a Steam panel's output: same element, children appended. */
  function appendSections(React, output, sections) {
    const extra = sections.filter(Boolean);
    if (!extra.length) return output;
    if (output && output.props && typeof output.type !== "undefined") {
      return React.cloneElement(output, undefined, ...React.Children.toArray(output.props.children), ...extra);
    }
    return React.createElement(React.Fragment, null, output, ...extra);
  }

  const fallbackText = {
    english: {
      system: "System",
      battery: "Battery",
      charging: "Charging",
      chargingAt: "Charging at {watts}",
      charged: "Fully charged",
      pluggedNotCharging: "Plugged in, not charging",
      onBattery: "On battery",
      dischargingAt: "Using {watts}",
      fullIn: "full in {time}",
      timeLeft: "{time} left",
      minutes: "{m} min",
      hours: "{h} h",
      hoursMinutes: "{h} h {m} min",
      apuTemperature: "Chip Temperature (APU)",
      gpuTemperature: "GPU Temperature",
      fan: "Fan",
      rpm: "RPM",
      wifi: "Wi-Fi",
      off: "Off",
      on: "On",
      connected: "Connected",
      connectedTo: "Connected: {name}",
      notConnected: "Not connected",
      connecting: "Connecting…",
      saved: "Saved",
      secured: "Secured",
      open: "Open",
      networks: "Networks",
      networksHint: "Show networks in range",
      searching: "Searching…",
      searchAgain: "Search Again",
      noNetworks: "No networks found.",
      password: "Password",
      passwordHint: "Press A to type with Steam's keyboard",
      connect: "Connect",
      disconnect: "Disconnect",
      wifiWrongPassword: "Wrong password.",
      wifiNotAvailable: "The network is out of range.",
      wifiTimeout: "The network did not answer.",
      wifiUnsupported: "This network's security type is not supported.",
      wifiAccessDenied: "Windows denied access to Wi-Fi.",
      wifiFailed: "Could not connect.",
      wifiAccess: "Windows blocks Wi-Fi access for desktop apps (Privacy & security > Location).",
      bluetooth: "Bluetooth",
      bluetoothMissing: "No Bluetooth adapter",
      pairedCount: "{count} paired",
      noDevices: "No paired devices",
      deviceConnected: "Connected",
      deviceNotConnected: "Not connected",
      forget: "Remove Device",
      forgetHint: "Unpairs it from this PC",
      pairNew: "Pair New Device",
      pairNewHint: "Put the device in pairing mode, then press A",
      scanning: "Searching for devices… {seconds} s",
      noNearby: "No devices found yet.",
      pair: "Select to pair",
      pairing: "Pairing…",
      pin: "PIN {pin}",
      unavailable: "Tools for Steam is not reachable.",
    },
    german: {
      system: "System",
      battery: "Akku",
      charging: "Lädt",
      chargingAt: "Lädt mit {watts}",
      charged: "Voll geladen",
      pluggedNotCharging: "Netzteil, lädt nicht",
      onBattery: "Akkubetrieb",
      dischargingAt: "Verbrauch {watts}",
      fullIn: "voll in {time}",
      timeLeft: "noch {time}",
      minutes: "{m} Min.",
      hours: "{h} Std.",
      hoursMinutes: "{h} Std. {m} Min.",
      apuTemperature: "Chip-Temperatur (APU)",
      gpuTemperature: "GPU-Temperatur",
      fan: "Lüfter",
      rpm: "U/min",
      wifi: "WLAN",
      off: "Aus",
      on: "An",
      connected: "Verbunden",
      connectedTo: "Verbunden: {name}",
      notConnected: "Nicht verbunden",
      connecting: "Verbinde…",
      saved: "Gespeichert",
      secured: "Gesichert",
      open: "Offen",
      networks: "Netzwerke",
      networksHint: "Netzwerke in Reichweite anzeigen",
      searching: "Suche läuft…",
      searchAgain: "Erneut suchen",
      noNetworks: "Keine Netzwerke gefunden.",
      password: "Passwort",
      passwordHint: "A drücken, um mit Steams Tastatur zu tippen",
      connect: "Verbinden",
      disconnect: "Trennen",
      wifiWrongPassword: "Falsches Passwort.",
      wifiNotAvailable: "Das Netzwerk ist außer Reichweite.",
      wifiTimeout: "Das Netzwerk hat nicht geantwortet.",
      wifiUnsupported: "Diese Verschlüsselung wird nicht unterstützt.",
      wifiAccessDenied: "Windows hat den WLAN-Zugriff verweigert.",
      wifiFailed: "Verbindung fehlgeschlagen.",
      wifiAccess: "Windows sperrt den WLAN-Zugriff für Desktop-Apps (Datenschutz und Sicherheit > Position).",
      bluetooth: "Bluetooth",
      bluetoothMissing: "Kein Bluetooth-Adapter",
      pairedCount: "{count} gekoppelt",
      noDevices: "Keine gekoppelten Geräte",
      deviceConnected: "Verbunden",
      deviceNotConnected: "Nicht verbunden",
      forget: "Gerät entfernen",
      forgetHint: "Entkoppelt es von diesem PC",
      pairNew: "Neues Gerät koppeln",
      pairNewHint: "Gerät in den Kopplungsmodus versetzen, dann A drücken",
      scanning: "Suche nach Geräten… {seconds} s",
      noNearby: "Noch keine Geräte gefunden.",
      pair: "Auswählen zum Koppeln",
      pairing: "Wird gekoppelt…",
      pin: "PIN {pin}",
      unavailable: "Tools for Steam ist nicht erreichbar.",
    },
  };

  const internals = {
    formatDuration, formatWatts, batteryDescription, temperatureLabel, signalLevel, networkDescription,
    networkAction, wifiMessage, splitBluetoothDevices, bluetoothDescription, appendSections, fallbackText,
  };
  if (window.__tfsSystemInfoTestHooks === true) {
    window.__tfsSystemInfoInternals = internals;
    return "test";
  }

  // -----------------------------------------------------------------------
  // Runtime
  // -----------------------------------------------------------------------

  const role = window.__tfsSurfaceRole;
  if (role && role !== "shared") return "skipped";

  const existing = window.__tfsSystemInfoTab;
  if (existing?.version >= version) {
    existing.refresh?.();
    return "injected";
  }
  try { existing?.destroy?.(); } catch {}

  const apiBaseFallback = "__STEAMLOADER_API_BASE__";
  const perfTabKey = 5; // EQuickAccessTab.Perf
  const settingsTabKey = 4; // EQuickAccessTab.Settings
  const state = { perfRemover: null, settingsRemover: null, timer: 0, destroyed: false, language: "english" };

  function apiBase() {
    const base = window.__steamLoaderApiBase || apiBaseFallback;
    return base.endsWith("/") ? base : `${base}/`;
  }

  async function api(path, body) {
    const response = await fetch(`${apiBase()}${path.replace(/^\//, "")}`, body === undefined
      ? { cache: "no-store" }
      : { method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
    const payload = await response.json().catch(() => null);
    if (!response.ok) throw new Error(payload?.message || `HTTP ${response.status}`);
    return payload;
  }

  function text() {
    return fallbackText[state.language] || fallbackText.english;
  }

  /** Quick Access is on screen (Big Picture side menu); unknown counts as open. */
  function quickAccessOpen() {
    try {
      if (document.visibilityState === "hidden") return false;
      const store = window.SteamUIStore?.WindowStore || window.SteamUIStore?.m_WindowStore;
      const menu = store?.GamepadUIMainWindowInstance?.MenuStore || store?.GamepadUIMainWindowInstance?.m_MenuStore;
      const open = menu?.GetOpenSideMenu?.();
      if (open === 2) return true;
      // The in-game overlay has its own Quick Access; keep refreshing while a game overlay is up.
      if (store?.m_mapOverlayPopupByPID?.size) return true;
      return typeof open !== "number";
    } catch {
      return true;
    }
  }

  /** Polls an endpoint while Quick Access is open; interval may depend on the data. */
  function usePolled(path, intervalFor) {
    const React = window.__tfs.React;
    const [value, setValue] = React.useState(null);
    const [error, setError] = React.useState("");
    const latest = React.useRef(null);
    const load = React.useCallback(() => api(path)
      .then((next) => { latest.current = next; setValue(next); setError(""); })
      .catch((reason) => setError(String(reason?.message || reason))), [path]);
    React.useEffect(() => {
      let alive = true;
      let handle = 0;
      const tick = () => {
        if (!alive) return;
        const run = quickAccessOpen() ? load() : Promise.resolve();
        run.finally(() => {
          if (alive) handle = window.setTimeout(tick, intervalFor(latest.current));
        });
      };
      tick();
      return () => { alive = false; window.clearTimeout(handle); };
    }, [load]);
    const apply = React.useCallback((next) => { if (next && typeof next === "object") { latest.current = next; setValue(next); } }, []);
    return [value, error, load, apply, setError];
  }

  // Steam's own Quick Access section and padded row (same lookup as perf-tab.js).
  let steamRowCache = null;
  let steamSectionCache = null;
  function steamPanelParts(core) {
    if (steamRowCache && steamSectionCache) return { Row: steamRowCache, Section: steamSectionCache };
    try {
      const webpack = core.webpack;
      const module = webpack.findModule((candidate) => candidate && typeof candidate === "object" &&
        typeof candidate.a === "function" && (webpack.getSourceText(candidate.a) || "").includes("PanelSectionTitle") &&
        candidate.k && typeof candidate.k === "object" && typeof candidate.k.render === "function");
      steamRowCache = module?.k || null;
      steamSectionCache = module?.a || null;
    } catch {}
    return { Row: steamRowCache, Section: steamSectionCache };
  }

  function createParts(core) {
    const React = core.React;
    const h = React.createElement;
    const ui = core.ui || {};
    const steam = steamPanelParts(core);
    const Section = steam.Section || ui.PanelSection || (({ title, children }) => h("div", null, title ? h("div", null, title) : null, children));
    const Row = steam.Row || ui.PanelSectionRow || (({ children }) => h("div", null, children));
    const muted = { opacity: 0.6, fontSize: "12px", padding: "4px 0" };

    /** Read-only value row ("Akku ........ 26 %"). */
    function InfoRow({ label, value, description }) {
      if (ui.Field) {
        return h(Row, null, h(ui.Field, { label, description: description || undefined, focusable: false, childrenContainerWidth: "min" },
          h("span", { style: { whiteSpace: "nowrap", opacity: 0.9 } }, value)));
      }
      return h(Row, null, h("div", { style: { display: "flex", justifyContent: "space-between", padding: "8px 0" } },
        h("div", null, h("div", null, label), description ? h("div", { style: muted }, description) : null), h("div", null, value)));
    }

    /** Selectable row: A runs onActivate. */
    function ActionRow({ label, description, glyph = "›", onActivate, indent = 0, disabled = false }) {
      if (!ui.Field) return null;
      return h(Row, null, h(ui.Field, {
        label,
        description: description || undefined,
        focusable: !disabled,
        highlightOnFocus: true,
        onActivate: disabled ? undefined : onActivate,
        onClick: disabled ? undefined : onActivate,
        indentLevel: indent || undefined,
        childrenContainerWidth: "min",
      }, typeof glyph === "string" ? h("span", { style: { fontSize: "18px", opacity: 0.8, whiteSpace: "nowrap" } }, glyph) : glyph));
    }

    function Note({ children }) {
      return h(Row, null, h("div", { style: { ...muted, padding: "4px 0 4px 16px" } }, children));
    }

    function SignalBars({ level, locked }) {
      const bars = [0, 1, 2, 3].map((index) => h("rect", {
        key: index, x: 2 + index * 6, y: 16 - (index + 1) * 3.5, width: 4, height: (index + 1) * 3.5, rx: 1,
        fill: "currentColor", opacity: index < level ? 1 : 0.25,
      }));
      return h("span", { style: { display: "inline-flex", alignItems: "center", gap: "4px" } },
        locked ? h("span", { style: { fontSize: "13px", opacity: 0.7 } }, "🔒") : null,
        h("svg", { width: 26, height: 18, viewBox: "0 0 26 18" }, ...bars));
    }

    /**
     * Password row. Steam's TextField opens Steam's keyboard on A by itself; without it a
     * focusable input asks core.keyboard for Steam's keyboard.
     */
    function PasswordRow({ value, onChange, onSubmit, t }) {
      if (ui.TextField) {
        return h(Row, null, h(ui.TextField, {
          label: t.password,
          description: t.passwordHint,
          value,
          bIsPassword: true,
          bShowClearAction: true,
          onChange: (event) => onChange(String(event?.target?.value ?? "")),
          onKeyDown: (event) => { if (event?.key === "Enter") onSubmit(); },
        }));
      }
      const input = React.useRef(null);
      const openKeyboard = () => {
        try { input.current?.focus(); core.keyboard?.show?.({ element: input.current }); } catch {}
      };
      const Focusable = ui.Focusable || "div";
      return h(Row, null, h(Focusable, {
        ...(ui.Focusable ? { onActivate: openKeyboard, focusable: true } : {}),
        onClick: openKeyboard,
        style: { padding: "8px 0 8px 16px" },
      },
      h("div", { style: { fontSize: "13px", opacity: 0.8, marginBottom: "4px" } }, t.password),
      h("input", {
        ref: input, type: "password", value, autoComplete: "off",
        onChange: (event) => onChange(String(event.target.value)),
        onKeyDown: (event) => { if (event.key === "Enter") onSubmit(); },
        style: { width: "100%", boxSizing: "border-box", padding: "6px 8px", borderRadius: "3px", border: "1px solid rgba(255,255,255,.2)", background: "rgba(0,0,0,.35)", color: "inherit", fontSize: "14px" },
      }),
      h("div", { style: { ...muted, padding: "4px 0 0" } }, t.passwordHint)));
    }

    return { React, h, ui, Section, Row, InfoRow, ActionRow, Note, SignalBars, PasswordRow };
  }

  // -----------------------------------------------------------------------
  // Performance tab: battery, temperatures, fans
  // -----------------------------------------------------------------------

  function createPerfParts(core) {
    const parts = createParts(core);
    const { h, Section, InfoRow } = parts;

    function TfsSystemSensors() {
      const [sensors, error] = usePolled("/api/system-info/sensors", () => 2000);
      const t = text();
      if (!sensors) return error ? h(Section, { title: t.system }, h(parts.Note, null, t.unavailable)) : null;
      const rows = [];
      const battery = sensors.battery;
      if (battery?.present && battery.percent >= 0) {
        rows.push(h(InfoRow, {
          key: "battery",
          label: t.battery,
          value: `${battery.charging ? "⚡ " : ""}${battery.percent} %`,
          description: batteryDescription(battery, t, state.language),
        }));
      }
      for (const [index, reading] of (sensors.temperatures || []).entries()) {
        rows.push(h(InfoRow, {
          key: `temp-${index}`,
          label: temperatureLabel(reading, t),
          value: `${Math.round(reading.celsius)} °C`,
          description: reading.name,
        }));
      }
      for (const [index, fan] of (sensors.fans || []).entries()) {
        rows.push(h(InfoRow, { key: `fan-${index}`, label: t.fan, value: `${fan.rpm} ${t.rpm}`, description: fan.name }));
      }
      return rows.length ? h(Section, { title: t.system }, ...rows) : null;
    }

    const ErrorBoundary = core.ErrorBoundary;
    return function TfsSystemPerfPanel({ original }) {
      return h(parts.React.Fragment, null,
        original,
        ErrorBoundary ? h(ErrorBoundary, { name: "TFS System" }, h(TfsSystemSensors)) : h(TfsSystemSensors));
    };
  }

  // -----------------------------------------------------------------------
  // Quick Settings tab: Wi-Fi and Bluetooth
  // -----------------------------------------------------------------------

  function createSettingsParts(core) {
    const parts = createParts(core);
    const { React, h, ui, Section, Row, ActionRow, Note, SignalBars, PasswordRow } = parts;

    function useWifi() {
      return usePolled("/api/system-info/wifi", (wifi) => (wifi?.scanning || wifi?.connectingSsid ? 1500 : 6000));
    }

    function useBluetooth() {
      return usePolled("/api/system-info/bluetooth", (bt) => (bt?.scanning || bt?.pairingDeviceId ? 1500 : 6000));
    }

    function wifiRows(wifi, ui_, actions) {
      const { t, open, selected, password, busy, error } = ui_;
      const rows = [];
      if (!wifi?.available) return rows;
      if (ui.ToggleField) {
        rows.push(h(Row, { key: "wifi-toggle" }, h(ui.ToggleField, {
          label: t.wifi,
          description: !wifi.enabled ? t.off : wifi.connectedSsid ? fill(t.connectedTo, { name: wifi.connectedSsid }) : t.notConnected,
          checked: Boolean(wifi.enabled),
          disabled: busy === "wifi-toggle",
          onChange: actions.setWifiEnabled,
        })));
      }
      if (wifi.accessDenied) rows.push(h(Note, { key: "wifi-access" }, t.wifiAccess));
      if (!wifi.enabled) return rows;

      rows.push(h(ActionRow, {
        key: "wifi-networks",
        label: t.networks,
        description: wifi.scanning ? t.searching : open ? undefined : t.networksHint,
        glyph: open ? "▾" : "▸",
        onActivate: actions.toggleNetworks,
      }));
      if (!open) return rows;

      const message = wifiMessage(wifi.message, t) || error;
      if (message) rows.push(h(Note, { key: "wifi-message" }, message));
      const networks = wifi.networks || [];
      if (!networks.length && !wifi.scanning) rows.push(h(Note, { key: "wifi-empty" }, t.noNetworks));
      for (const network of networks) {
        const action = networkAction(network);
        rows.push(h(ActionRow, {
          key: `wifi-${network.ssid}`,
          label: network.ssid,
          description: networkDescription(network, wifi, t),
          glyph: h(SignalBars, { level: signalLevel(network.signalBars), locked: network.secured }),
          indent: 1,
          disabled: Boolean(wifi.connectingSsid),
          onActivate: () => actions.selectNetwork(network, action),
        }));
        if (selected === network.ssid && action === "menu") {
          rows.push(h(ActionRow, { key: `wifi-${network.ssid}-disconnect`, label: t.disconnect, indent: 2, onActivate: actions.disconnect }));
        }
        if (selected === network.ssid && action === "password") {
          rows.push(h(PasswordRow, {
            key: `wifi-${network.ssid}-password`,
            value: password,
            onChange: actions.setPassword,
            onSubmit: () => actions.connect(network.ssid, password),
            t,
          }));
          rows.push(h(ActionRow, {
            key: `wifi-${network.ssid}-connect`,
            label: t.connect,
            indent: 2,
            disabled: !password || Boolean(wifi.connectingSsid),
            onActivate: () => actions.connect(network.ssid, password),
          }));
        }
      }
      if (!wifi.scanning) rows.push(h(ActionRow, { key: "wifi-rescan", label: t.searchAgain, glyph: "↻", indent: 1, onActivate: actions.scan }));
      return rows;
    }

    function bluetoothRows(bt, ui_, actions) {
      const { t, selected, pairOpen, busy, error } = ui_;
      const rows = [];
      if (!bt || (bt.radioStateKnown && !bt.available)) return rows;
      if (ui.ToggleField) {
        rows.push(h(Row, { key: "bt-toggle" }, h(ui.ToggleField, {
          label: t.bluetooth,
          description: bluetoothDescription(bt, t),
          checked: Boolean(bt.powered),
          disabled: busy === "bt-toggle",
          onChange: actions.setBluetoothEnabled,
        })));
      }
      if (!bt.powered) return rows;
      if (error) rows.push(h(Note, { key: "bt-error" }, error));

      const { paired, nearby } = splitBluetoothDevices(bt.devices);
      for (const device of paired) {
        rows.push(h(ActionRow, {
          key: `bt-${device.id}`,
          label: device.name,
          description: device.isConnected ? t.deviceConnected : t.deviceNotConnected,
          glyph: selected === device.id ? "▾" : "›",
          indent: 1,
          onActivate: () => actions.selectDevice(device.id),
        }));
        if (selected === device.id) {
          rows.push(h(ActionRow, {
            key: `bt-${device.id}-forget`,
            label: t.forget,
            description: t.forgetHint,
            indent: 2,
            disabled: busy === `forget-${device.id}`,
            onActivate: () => actions.forget(device.id),
          }));
        }
      }

      const seconds = bt.scanEndsAt ? Math.max(0, Math.round((Date.parse(bt.scanEndsAt) - Date.now()) / 1000)) : 0;
      rows.push(h(ActionRow, {
        key: "bt-pair-new",
        label: t.pairNew,
        description: bt.scanning ? fill(t.scanning, { seconds }) : t.pairNewHint,
        glyph: bt.scanning ? "…" : "+",
        onActivate: actions.scanBluetooth,
      }));
      if (pairOpen) {
        if (!nearby.length && !bt.scanning) rows.push(h(Note, { key: "bt-none" }, t.noNearby));
        for (const device of nearby) {
          const pairing = bt.pairingDeviceId === device.id;
          rows.push(h(ActionRow, {
            key: `bt-near-${device.id}`,
            label: device.name,
            description: pairing ? [t.pairing, bt.pairingPin ? fill(t.pin, { pin: bt.pairingPin }) : ""].filter(Boolean).join(" · ") : `${device.transport} · ${t.pair}`,
            glyph: pairing ? "…" : "+",
            indent: 1,
            disabled: Boolean(bt.pairingDeviceId),
            onActivate: () => actions.pair(device.id),
          }));
        }
      }
      return rows;
    }

    function useSystemSettings() {
      const [wifi, wifiError, loadWifi, applyWifi, setWifiError] = useWifi();
      const [bt, btErrorPoll, loadBt, applyBt] = useBluetooth();
      const [networksOpen, setNetworksOpen] = React.useState(false);
      const [selectedNetwork, setSelectedNetwork] = React.useState("");
      const [password, setPassword] = React.useState("");
      const [selectedDevice, setSelectedDevice] = React.useState("");
      const [pairOpen, setPairOpen] = React.useState(false);
      const [busy, setBusy] = React.useState("");
      const [btError, setBtError] = React.useState("");
      void btErrorPoll;

      const run = (key, promise, apply, onError) => {
        setBusy(key);
        return promise
          .then((value) => { apply(value); onError(""); })
          .catch((reason) => onError(String(reason?.message || reason)))
          .finally(() => setBusy((current) => (current === key ? "" : current)));
      };

      const wifiActions = {
        setWifiEnabled: (enabled) => run("wifi-toggle", api("/api/system-info/wifi/enabled", { value: enabled }), applyWifi, setWifiError),
        scan: () => run("wifi-scan", api("/api/system-info/wifi/scan", {}), applyWifi, setWifiError),
        toggleNetworks: () => setNetworksOpen((open) => {
          if (!open) void run("wifi-scan", api("/api/system-info/wifi/scan", {}), applyWifi, setWifiError);
          return !open;
        }),
        selectNetwork: (network, action) => {
          if (action === "connect") {
            setSelectedNetwork("");
            void wifiActions.connect(network.ssid, "");
            return;
          }
          setPassword("");
          setSelectedNetwork((current) => (current === network.ssid ? "" : network.ssid));
        },
        setPassword,
        connect: (ssid, secret) => {
          // Shows "Verbinde…" at once; the request answers when Windows is done.
          applyWifi({ ...(wifi || {}), connectingSsid: ssid, message: "" });
          return run("wifi-connect", api("/api/system-info/wifi/connect", { ssid, password: secret || null }), (value) => {
            applyWifi(value);
            if (!value?.message) { setSelectedNetwork(""); setPassword(""); }
          }, setWifiError).finally(loadWifi);
        },
        disconnect: () => run("wifi-disconnect", api("/api/system-info/wifi/disconnect", {}), (value) => { applyWifi(value); setSelectedNetwork(""); }, setWifiError),
      };

      const btActions = {
        setBluetoothEnabled: (enabled) => run("bt-toggle", api("/api/system-info/bluetooth/enabled", { value: enabled }), applyBt, setBtError),
        selectDevice: (id) => setSelectedDevice((current) => (current === id ? "" : id)),
        forget: (id) => run(`forget-${id}`, api("/api/system-info/bluetooth/unpair", { value: id }), (value) => { applyBt(value); setSelectedDevice(""); }, setBtError),
        scanBluetooth: () => {
          setPairOpen(true);
          if (!bt?.scanning) void run("bt-scan", api("/api/system-info/bluetooth/scan", {}), applyBt, setBtError);
        },
        pair: (id) => {
          // Pairing can take a while (the device may show a PIN); the poll shows progress.
          applyBt({ ...(bt || {}), pairingDeviceId: id });
          void run(`pair-${id}`, api("/api/system-info/bluetooth/pair", { value: id }), applyBt, setBtError).finally(loadBt);
        },
      };

      const t = text();
      return {
        wifi: wifiRows(wifi, { t, open: networksOpen, selected: selectedNetwork, password, busy, error: wifiError }, wifiActions),
        bluetooth: bluetoothRows(bt, { t, selected: selectedDevice, pairOpen: pairOpen || Boolean(bt?.scanning), busy, error: btError }, btActions),
      };
    }

    return { React, h, Section, useSystemSettings };
  }

  const settingsPanelCache = new WeakMap();

  /**
   * Wraps Steam's Quick Settings panel type: renders it (with whatever perf-tab.js added)
   * and appends the Wi-Fi and Bluetooth sections to the same list, so Steam's focus
   * navigation runs through them like through its own rows.
   */
  function wrapSettingsPanel(core, Original) {
    if (settingsPanelCache.has(Original)) return settingsPanelCache.get(Original);
    const { React, h, Section, useSystemSettings } = createSettingsParts(core);
    // A section Steam cannot render must not take Steam's own panel down.
    const ErrorBoundary = core.ErrorBoundary;
    const guard = (key, section) => (ErrorBoundary
      ? h(ErrorBoundary, { key, name: "TFS System" }, section)
      : section);
    const Wrapped = function TfsSystemQuickSettingsPanel(props) {
      const output = Original(props);
      const rows = useSystemSettings();
      const t = text();
      return appendSections(React, output, [
        rows.wifi.length ? guard("tfs-wifi", h(Section, { key: "tfs-wifi", title: t.wifi }, ...rows.wifi)) : null,
        rows.bluetooth.length ? guard("tfs-bluetooth", h(Section, { key: "tfs-bluetooth", title: t.bluetooth }, ...rows.bluetooth)) : null,
      ]);
    };
    settingsPanelCache.set(Original, Wrapped);
    return Wrapped;
  }

  async function install() {
    window.clearTimeout(state.timer);
    if (state.destroyed || state.perfRemover) return;
    const core = window.__tfs;
    if (!core?.qam?.patchTab) {
      state.timer = window.setTimeout(install, 2000);
      return;
    }
    try {
      await core.whenReady;
      if (state.destroyed || state.perfRemover || !core.React) return;
      const SystemPanel = createPerfParts(core);
      // Performance tab: Steam's own rows, then System, then the TFS controls of perf-tab.js
      // (whichever of the two patches runs first).
      state.perfRemover = core.qam.patchTab(perfTabKey, (tab) => {
        const panel = tab?.panel;
        if (panel?.props && "original" in panel.props && panel.type?.name === "TfsPerfTabPanel") {
          return { ...tab, panel: core.React.createElement(panel.type, { ...panel.props, original: core.React.createElement(SystemPanel, { original: panel.props.original }) }) };
        }
        return { ...tab, panel: core.React.createElement(SystemPanel, { original: panel }) };
      }, { id: "tfs-system-info-perf" });
      state.settingsRemover = core.qam.patchTab(settingsTabKey, (tab) => {
        const Original = tab?.panel?.type;
        if (typeof Original !== "function" || Original.prototype?.isReactComponent) return tab;
        return { ...tab, panel: core.React.createElement(wrapSettingsPanel(core, Original), tab.panel.props) };
      }, { id: "tfs-system-info-settings" });
    } catch (error) {
      console.warn("[TFS System] patch failed", error);
      state.timer = window.setTimeout(install, 10000);
    }
  }

  function loadLanguage() {
    try {
      Promise.resolve(window.SteamClient?.Settings?.GetCurrentLanguage?.()).then((language) => {
        if (typeof language === "string" && language) state.language = language.toLowerCase();
      }).catch(() => {});
    } catch {}
  }

  function destroy() {
    state.destroyed = true;
    window.clearTimeout(state.timer);
    try { state.perfRemover?.(); } catch {}
    try { state.settingsRemover?.(); } catch {}
    state.perfRemover = null;
    state.settingsRemover = null;
  }

  window.__tfsSystemInfoTab = {
    version,
    refresh: () => { if (!state.perfRemover) void install(); },
    destroy,
    internals,
  };
  loadLanguage();
  void install();
  return "injected";
})();
