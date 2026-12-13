// Visual viewport sizing and composer focus behavior in chat.js, tested with a small DOM stub.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";
import vm from "node:vm";

const chatJs = readFileSync(
  join(dirname(fileURLToPath(import.meta.url)), "..", "..", "..", "ProjectBeacon.Web", "wwwroot", "chat.js"),
  "utf8",
);

function createRuntime({ visualViewportHeight = 844, hasVisualViewport = true } = {}) {
  const documentHandlers = new Map();
  const windowHandlers = new Map();
  const styles = new Map();
  const animationFrames = [];
  const scrollCalls = [];
  const visualViewport = hasVisualViewport ? new EventTarget() : undefined;
  if (visualViewport)
    visualViewport.height = visualViewportHeight;

  const addHandler = (collection, name, callback) => {
    const callbacks = collection.get(name) || [];
    callbacks.push(callback);
    collection.set(name, callbacks);
  };

  const window = {
    innerHeight: visualViewportHeight,
    visualViewport,
    addEventListener: (name, callback) => addHandler(windowHandlers, name, callback),
    scrollTo: (...args) => scrollCalls.push(args),
  };
  const document = {
    documentElement: {
      style: { setProperty: (name, value) => styles.set(name, value) },
    },
    addEventListener: (name, callback) => addHandler(documentHandlers, name, callback),
  };
  const context = {
    window,
    document,
    navigator: {},
    requestAnimationFrame: callback => animationFrames.push(callback),
    setTimeout,
  };

  vm.createContext(context);
  vm.runInContext(chatJs, context);

  return {
    animationFrames,
    documentHandlers,
    scrollCalls,
    styles,
    visualViewport,
    window,
    windowHandlers,
  };
}

// The real visualViewport resize event updates the CSS variable used by the mobile chat layout.
{
  const runtime = createRuntime();
  assert.equal(runtime.styles.get("--beacon-visual-viewport-height"), "844px");

  runtime.visualViewport.height = 430;
  runtime.visualViewport.dispatchEvent(new Event("resize"));
  assert.equal(runtime.styles.get("--beacon-visual-viewport-height"), "430px");
}

// Browsers without visualViewport still follow layout viewport resize/orientation changes.
{
  const runtime = createRuntime({ visualViewportHeight: 844, hasVisualViewport: false });
  assert.equal(runtime.styles.get("--beacon-visual-viewport-height"), "844px");

  runtime.window.innerHeight = 390;
  for (const callback of runtime.windowHandlers.get("orientationchange") || [])
    callback();
  assert.equal(runtime.styles.get("--beacon-visual-viewport-height"), "390px");

  runtime.window.innerHeight = 844;
  for (const callback of runtime.windowHandlers.get("resize") || [])
    callback();
  assert.equal(runtime.styles.get("--beacon-visual-viewport-height"), "844px");
}

// Focusing the Chat composer schedules a document-top reset; it does not call scrollIntoView.
{
  const runtime = createRuntime();
  const chatPage = {};
  const input = {
    closest: selector => selector === ".beacon-chat-page" ? chatPage : null,
    scrollIntoView: () => { throw new Error("composer must not scroll the document"); },
  };
  const target = {
    closest: selector => selector === ".beacon-chat-message-input textarea" ? input : null,
  };

  runtime.documentHandlers.get("focusin")[0]({ target });
  assert.equal(runtime.animationFrames.length, 1);
  assert.deepEqual(runtime.scrollCalls, []);

  runtime.animationFrames.shift()();
  assert.deepEqual(runtime.scrollCalls, [[0, 0]]);
}

console.log("chat visual viewport tests passed");
