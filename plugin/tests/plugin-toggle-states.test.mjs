import assert from "node:assert/strict";
import test from "node:test";
import {readFileSync} from "node:fs";
import {controlFixture} from "./control-fixture.mjs";

const manifest = JSON.parse(readFileSync(new URL("../com.emaspa.openxlr.sdPlugin/manifest.json", import.meta.url), "utf8"));

// OpenDeck flips a two-state action on every press unless told not to; the
// plugin sets the state from OpenXLR instead (#965).
test("the Toggle action has an off and an on state that OpenDeck does not flip", () => {
  const toggle = manifest.Actions.find(action => action.UUID === "com.emaspa.openxlr.toggle");
  assert.equal(toggle.States.length, 2);
  assert.equal(toggle.DisableAutomaticStates, true);
});

// OpenDeck keeps one image per state, and the plugin's setImage writes the
// same image its icon editor sets. A state the user gave an image of their
// own is never drawn over, and the state follows OpenXLR, including changes
// made elsewhere.
test("a Toggle key's state follows OpenXLR and its own images are left alone", async () => {
  const oldSkin = process.env.OPENXLR_SKIN;
  process.env.OPENXLR_SKIN = "default";
  const previous = globalThis.WebSocket;
  const previousInterval = globalThis.setInterval;
  const intervals = [];
  globalThis.setInterval = (...args) => {
    const interval = previousInterval(...args);
    intervals.push(interval);
    return interval;
  };
  const bridge = controlFixture();
  const sockets = [];
  class Socket {
    static OPEN = 1;
    readyState = 1;
    messages = [];
    constructor(url) { this.url = url; sockets.push(this); }
    send(text) { this.messages.push(JSON.parse(text)); }
    receive(message) { this.onmessage({data: JSON.stringify(message)}); }
  }
  globalThis.WebSocket = Socket;
  const settle = () => new Promise(resolve => setImmediate(resolve));
  try {
    await import("../com.emaspa.openxlr.sdPlugin/plugin.mjs");
    const daemon = bridge.children[0];
    const host = sockets[0];
    daemon.onopen();
    const state = {type: "state", connected: true, profiles: [], devices: [],
      capabilities: {gain: true, gainMaxDb: 75, xlrInputs: 1},
      state: {gainDb: 40, muted: false},
      mixer: {
        channels: [{id: "browser", name: "Browser", levels: {monitor: .5}, mutedIn: []}],
        mixes: [{id: "monitor", name: "Monitor", kind: "monitor", volume: 1}],
        inserts: {}, lowCutHz: 0,
      }};
    const setMuted = async (muted) => {
      state.mixer.channels[0].mutedIn = muted ? ["monitor"] : [];
      daemon.receive(state);
      await settle();
    };
    daemon.receive(state);
    await settle();
    const target = "sendmute:browser:monitor";
    let mark = host.messages.length;
    const since = () => {
      const sent = host.messages.slice(mark).filter(m => m.context === "key" &&
        (m.event === "setImage" || m.event === "setState"));
      mark = host.messages.length;
      return sent.map(m => m.event === "setState" ? `state ${m.payload.state}`
        : m.payload.state === undefined ? "image" : `image ${m.payload.state}`);
    };

    // Both states the plugin's: the image goes to every state, which also
    // reaches a key placed while the action had one state.
    host.receive({event: "willAppear", context: "key", action: "com.emaspa.openxlr.toggle",
      payload: {settings: {target}}});
    assert.deepEqual(since(), ["image", "state 0"]);
    await setMuted(true);
    assert.deepEqual(since(), ["image", "state 1"]);
    // Nothing changed, nothing sent.
    daemon.receive(state);
    await settle();
    assert.deepEqual(since(), []);

    // The on image is the user's: it is not drawn while muted, and the off
    // image goes in before the state switches to it.
    host.receive({event: "didReceiveSettings", context: "key", payload: {settings: {target, onImage: "own"}}});
    assert.deepEqual(since(), ["state 1"]);
    await setMuted(false);
    assert.deepEqual(since(), ["image 0", "state 0"]);
    await setMuted(true);
    assert.deepEqual(since(), ["state 1"]);

    // Both images the user's: only the state is sent.
    host.receive({event: "didReceiveSettings", context: "key", payload: {settings: {target, offImage: "own", onImage: "own"}}});
    await setMuted(false);
    assert.deepEqual(since().filter(s => s.startsWith("image")), []);

    // Handed back to OpenXLR, the image is drawn again even if it looks as
    // it did before, since the user's image replaced it in between.
    host.receive({event: "didReceiveSettings", context: "key", payload: {settings: {target}}});
    assert.deepEqual(since(), ["image", "state 0"]);

    // A target with no on or off, such as undo, stays in the off state.
    host.receive({event: "willAppear", context: "undo", action: "com.emaspa.openxlr.toggle",
      payload: {settings: {target: "undo"}}});
    assert.ok(!host.messages.some(m => m.context === "undo" && m.event === "setState" && m.payload.state !== 0));
  } finally {
    bridge.restore();
    for (const interval of intervals) clearInterval(interval);
    globalThis.setInterval = previousInterval;
    globalThis.WebSocket = previous;
    if (oldSkin === undefined) delete process.env.OPENXLR_SKIN; else process.env.OPENXLR_SKIN = oldSkin;
  }
});
