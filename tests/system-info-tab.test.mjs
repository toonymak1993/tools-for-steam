import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const source = read("src/SteamLoader.App/Assets/system-info-tab.js");

function load() {
  const window = { __tfsSystemInfoTestHooks: true };
  assert.equal(vm.runInContext(source, vm.createContext({ window, console })), "test");
  return window.__tfsSystemInfoInternals;
}

test("battery line says how fast it charges and when it is full", () => {
  const { batteryDescription, fallbackText } = load();
  const de = fallbackText.german;
  assert.equal(
    batteryDescription({ present: true, percent: 26, pluggedIn: true, charging: true, rateWatts: 14.1, minutesToFull: 105, minutesRemaining: -1 }, de, "german"),
    "Lädt mit 14,1 W · voll in 1 Std. 45 Min.");
  assert.equal(
    batteryDescription({ present: true, percent: 60, pluggedIn: false, charging: false, rateWatts: -12.25, minutesRemaining: 40, minutesToFull: -1 }, fallbackText.english),
    "Using 12.3 W · 40 min left");
  assert.equal(batteryDescription({ present: true, percent: 100, pluggedIn: true, charging: false, rateWatts: 0 }, de), "Voll geladen");
  assert.equal(batteryDescription({ present: false }, de), "");
});

test("an APU reading is labelled as the chip temperature", () => {
  const { temperatureLabel, fallbackText } = load();
  assert.equal(temperatureLabel({ kind: "apu" }, fallbackText.german), "Chip-Temperatur (APU)");
  assert.equal(temperatureLabel({ kind: "gpu" }, fallbackText.german), "GPU-Temperatur");
});

test("networks: A connects saved and open networks, asks a password for new secured ones", () => {
  const { networkAction, networkDescription, signalLevel, fallbackText } = load();
  assert.equal(networkAction({ connected: true }), "menu");
  assert.equal(networkAction({ saved: true, secured: true }), "connect");
  assert.equal(networkAction({ secured: false }), "connect");
  assert.equal(networkAction({ secured: true }), "password");
  const t = fallbackText.german;
  assert.equal(networkDescription({ ssid: "A", connected: true, band: "5 GHz" }, {}, t), "Verbunden · 5 GHz");
  assert.equal(networkDescription({ ssid: "A", secured: true, band: "2.4 GHz" }, { connectingSsid: "A" }, t), "Verbinde… · 2.4 GHz");
  assert.equal(signalLevel(5), 4);
  assert.equal(signalLevel(-1), 0);
  assert.equal(signalLevel(2), 2);
});

test("bluetooth hides nameless nearby devices and summarizes connected ones", () => {
  const { splitBluetoothDevices, bluetoothDescription, fallbackText } = load();
  const devices = [
    { id: "1", name: "Xbox Wireless Controller", isPaired: true, isConnected: true },
    { id: "2", name: "Kopfhörer", isPaired: true, isConnected: false },
    { id: "3", name: "Bluetooth device", isPaired: false },
    { id: "4", name: "DualSense Wireless Controller", isPaired: false },
  ];
  const { paired, nearby } = splitBluetoothDevices(devices);
  assert.deepEqual(paired.map((device) => device.id), ["1", "2"]);
  assert.deepEqual(nearby.map((device) => device.id), ["4"]);
  const t = fallbackText.german;
  assert.equal(bluetoothDescription({ available: true, powered: true, devices }, t), "Verbunden: Xbox Wireless Controller");
  assert.equal(bluetoothDescription({ available: true, powered: false, devices }, t), "Aus");
  assert.equal(bluetoothDescription({ available: true, powered: true, devices: [devices[1]] }, t), "1 gekoppelt");
});

test("system sections are appended to Steam's own panel output", () => {
  const { appendSections } = load();
  const el = (type, props, ...children) => ({ type, props: { ...(props || {}), children } });
  const React = {
    Fragment: "Fragment",
    createElement: el,
    cloneElement: (element, props, ...children) => ({ ...element, props: { ...element.props, ...(props || {}), children } }),
    Children: { toArray: (children) => (Array.isArray(children) ? children : children == null ? [] : [children]).flat().filter((child) => child && typeof child === "object") },
  };
  const steam = el("div", null, el("Section", { title: "Audio" }));
  const result = appendSections(React, steam, [el("Section", { title: "WLAN" }), null]);
  assert.equal(result.type, "div");
  assert.deepEqual(result.props.children.map((child) => child.props.title), ["Audio", "WLAN"]);
  assert.equal(appendSections(React, steam, [null]), steam);
});

test("the Wi-Fi and Bluetooth sections have their own error boundaries", () => {
  assert.match(source, /guard\("tfs-wifi", h\(Section, \{ key: "tfs-wifi"/);
  assert.match(source, /guard\("tfs-bluetooth", h\(Section, \{ key: "tfs-bluetooth"/);
});
