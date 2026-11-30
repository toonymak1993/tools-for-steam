import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

// Non-Steam games without a Steam trailer play their YouTube trailer: video and
// audio arrive as two direct streams, the audio follows the video.
const read = (path) => readFileSync(new URL(`../${path}`, import.meta.url), "utf8");
const source = read("src/SteamLoader.App/Assets/trailer-core.js");

function loadInternals() {
  const window = { __tfsTrailerTestHooks: true };
  const context = vm.createContext({ window, URL, console });
  assert.equal(vm.runInContext(source, context, { filename: "trailer-core.js" }), "test");
  return window.__tfsTrailerInternals;
}

function fakeMedia(tag) {
  const listeners = new Map();
  const element = {
    tag,
    src: "",
    muted: true,
    volume: 1,
    paused: true,
    currentTime: 0,
    duration: 0,
    videoHeight: 0,
    readyState: 0,
    style: {},
    removed: false,
    attributes: new Set(),
    addEventListener(type, handler) { listeners.set(type, [...(listeners.get(type) || []), handler]); },
    removeEventListener(type, handler) { listeners.set(type, (listeners.get(type) || []).filter((item) => item !== handler)); },
    emit(type) { for (const handler of listeners.get(type) || []) handler(); },
    play() { element.paused = false; element.emit("play"); return Promise.resolve(); },
    pause() { element.paused = true; element.emit("pause"); },
    removeAttribute(name) { element.attributes.delete(name); element.src = ""; },
    load() {},
    remove() { element.removed = true; },
    listenerCount() { return [...listeners.values()].reduce((sum, list) => sum + list.length, 0); },
  };
  return element;
}

function setup() {
  const created = [];
  const parent = { children: [], append(child) { parent.children.push(child); } };
  const video = fakeMedia("video");
  video.parentElement = parent;
  video.ownerDocument = { createElement: (tag) => { const element = fakeMedia(tag); created.push(element); return element; } };
  const win = { setInterval: () => 1, clearInterval: () => {}, MediaSource: undefined };
  return { video, parent, created, win };
}

test("only trailers with a Steam manifest or a direct address are playable", () => {
  const { hasPlayableSource } = loadInternals();
  assert.equal(hasPlayableSource({ dashH264: "https://video.steamstatic.com/a.mpd" }), true);
  assert.equal(hasPlayableSource({ videoUrl: "https://rr1.googlevideo.com/v" }), true);
  assert.equal(hasPlayableSource({ hlsH264: "https://x/a.m3u8" }), false);
  assert.equal(hasPlayableSource(null), false);
});

test("a YouTube trailer plays its video directly and the audio follows play, position and mute", async () => {
  const { createTrailerPlayer } = loadInternals();
  const { video, parent, created, win } = setup();
  const errors = [];
  const player = createTrailerPlayer(win, video, {
    videoUrl: "https://rr1.googlevideo.com/video",
    audioUrl: "https://rr1.googlevideo.com/audio",
  }, { trimStart: 5, trimEnd: 5, onError: (message) => errors.push(message) });

  const audio = created[0];
  assert.equal(video.src, "https://rr1.googlevideo.com/video");
  assert.equal(audio.src, "https://rr1.googlevideo.com/audio");
  assert.equal(parent.children[0], audio);

  video.duration = 120;
  video.videoHeight = 1080;
  video.emit("loadedmetadata");
  await Promise.resolve();
  assert.equal(player.ready, true);
  assert.equal(player.hasAudio, true);
  assert.equal(player.height, 1080);
  assert.deepEqual({ ...player.window }, { start: 5, end: 115 });
  assert.equal(video.currentTime, 5);
  assert.equal(video.paused, false);

  // Sound on (X): the audio unmutes, jumps to the video's position and plays.
  video.muted = false;
  video.currentTime = 42;
  video.emit("volumechange");
  assert.equal(audio.muted, false);
  assert.equal(audio.currentTime, 42);
  assert.equal(audio.paused, false);

  // Looping at the trim end takes the audio along.
  video.currentTime = 114.9;
  video.emit("timeupdate");
  assert.equal(video.currentTime, 5);
  assert.equal(audio.currentTime, 5);

  player.pause();
  assert.equal(video.paused, true);
  assert.equal(audio.paused, true);

  player.destroy();
  assert.equal(audio.removed, true);
  assert.equal(video.listenerCount(), 0);
  assert.deepEqual(errors, []);
});

test("a muxed YouTube file needs no separate audio and a load error stops the session", () => {
  const { createTrailerPlayer } = loadInternals();
  const { video, created, win } = setup();
  const errors = [];
  createTrailerPlayer(win, video, { videoUrl: "https://rr1.googlevideo.com/muxed", audioUrl: "" }, { onError: (message) => errors.push(message) });
  assert.equal(created.length, 0);
  video.error = { message: "MEDIA_ERR_SRC_NOT_SUPPORTED" };
  video.emit("error");
  assert.deepEqual(errors, ["MEDIA_ERR_SRC_NOT_SUPPORTED"]);
});

test("the settings page offers the YouTube fallback and the game page uses the shared player", () => {
  assert.match(source, /const version = 9;/);
  assert.match(source, /label: "YouTube trailer when Steam has none"/);
  assert.match(source, /session\.player = createTrailerPlayer\(win, video, movie, \{/);
  assert.doesNotMatch(source, /if \(!movie\?\.dashH264\) return;/);
});
