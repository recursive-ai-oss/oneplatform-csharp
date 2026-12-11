// The browser side of the platform layer: one canvas, its size and pixel ratio, pointer, touch, keyboard, text input (including
// input methods) through a hidden text field, the Gamepad API, visibility, and the animation-frame loop.
// Events are queued here and handed to the managed side as one JSON text per frame.
// References: HTML Living Standard (UI events, the Gamepad API through the W3C Gamepad spec, requestAnimationFrame).

let canvas = null, input = null;
const queue = [];
let textActive = false;
let composing = false;
const pads = new Map();      // index -> { id, buttons: [bool], axes: [number] }
let injected = null;         // test hook: replaces navigator.getGamepads

const MODS = (e) => (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0) | (e.getModifierState && e.getModifierState('CapsLock') ? 16 : 0) | (e.getModifierState && e.getModifierState('NumLock') ? 32 : 0);
const push = (o) => { if (queue.length < 20000) queue.push(o); };
// A request for a state supersedes what the page reported about it before the request: the managed side would apply those stale reports after it.
const dropQueued = (t) => { for (let i = queue.length - 1; i >= 0; i--) if (queue[i].t === t) queue.splice(i, 1); };
// What the app last asked for. A grant that lands after the app asked for the opposite is handed straight back.
let wantFullscreen = false, wantLock = false;
// Pointer positions keep their fraction: a device pixel is the unit, not the granularity.
const pixels = (v) => v * (window.devicePixelRatio || 1);
let probe = null;
let lastSize = '', lastSafe = '';

// The canvas is as large as the visible part of the page. 100vw by 100vh is the largest the page can become, which on a phone is taller than
// what shows while the browser's toolbar is out, so the picture would stretch against the drawing surface and touches would land at the wrong height.
function measure() {
  const dpr = window.devicePixelRatio || 1;
  return { w: Math.max(1, Math.round(window.innerWidth * dpr)), h: Math.max(1, Math.round(window.innerHeight * dpr)), s: dpr, sa: safeArea() };
}

// The areas the display's cut-outs and system bars cover, in device pixels (CSS env(safe-area-inset-*), which a page gets with viewport-fit=cover).
function safeArea() {
  if (!probe) {
    probe = document.createElement('div');
    probe.setAttribute('aria-hidden', 'true');
    Object.assign(probe.style, { position: 'fixed', left: '0', top: '0', width: '0', height: '0', visibility: 'hidden', pointerEvents: 'none', boxSizing: 'content-box',
      paddingTop: 'env(safe-area-inset-top, 0px)', paddingRight: 'env(safe-area-inset-right, 0px)', paddingBottom: 'env(safe-area-inset-bottom, 0px)', paddingLeft: 'env(safe-area-inset-left, 0px)' });
    document.body.appendChild(probe);
  }
  const c = getComputedStyle(probe), d = window.devicePixelRatio || 1;
  const px = (v) => Math.max(0, Math.round((parseFloat(v) || 0) * d));
  return { l: px(c.paddingLeft), t: px(c.paddingTop), r: px(c.paddingRight), b: px(c.paddingBottom) };
}

// Fits the canvas to the visible area and reports a changed size or safe area once.
function relayout() {
  canvas.style.width = window.innerWidth + 'px';
  canvas.style.height = window.innerHeight + 'px';
  const n = measure();
  // The drawing surface follows the page: positions are scaled by it, and a surface left at its launch size would put every pointer off.
  if (canvas.width !== n.w) canvas.width = n.w;
  if (canvas.height !== n.h) canvas.height = n.h;
  const size = n.w + 'x' + n.h + '@' + n.s, safe = n.sa.l + ',' + n.sa.t + ',' + n.sa.r + ',' + n.sa.b;
  if (size !== lastSize) { lastSize = size; push({ t: 'rs', w: n.w, h: n.h, s: n.s }); }
  if (safe !== lastSafe) { lastSafe = safe; push({ t: 'sa', l: n.sa.l, tp: n.sa.t, r: n.sa.r, b: n.sa.b }); }
}

export function init(canvasId) {
  canvas = document.getElementById(canvasId);
  if (!canvas) throw new Error('No canvas element with id "' + canvasId + '".');
  Object.assign(document.body.style, { margin: '0', overflow: 'hidden', background: '#000' });
  Object.assign(canvas.style, { position: 'fixed', left: '0', top: '0', width: window.innerWidth + 'px', height: window.innerHeight + 'px', display: 'block', touchAction: 'none', outline: 'none' });
  canvas.tabIndex = 0;
  const m = measure();
  canvas.width = m.w; canvas.height = m.h;
  lastSize = m.w + 'x' + m.h + '@' + m.s;
  lastSafe = m.sa.l + ',' + m.sa.t + ',' + m.sa.r + ',' + m.sa.b;

  input = document.createElement('input');
  input.type = 'text'; input.autocomplete = 'off'; input.autocapitalize = 'off'; input.spellcheck = false;
  input.setAttribute('aria-hidden', 'true');
  Object.assign(input.style, { position: 'fixed', left: '0', top: '0', width: '1px', height: '1px', opacity: '0', border: '0', padding: '0', pointerEvents: 'none' });
  document.body.appendChild(input);

  window.addEventListener('resize', relayout);
  window.addEventListener('orientationchange', relayout);
  if (window.visualViewport) window.visualViewport.addEventListener('resize', relayout);
  document.addEventListener('visibilitychange', () => push({ t: 'vis', hidden: document.hidden }));
  window.addEventListener('focus', () => push({ t: 'fc', f: true }));
  window.addEventListener('blur', () => push({ t: 'fc', f: false }));
  window.addEventListener('beforeunload', () => push({ t: 'close' }));

  // Position on the drawing surface: the canvas's own scale, so a surface that is a pixel off the CSS size still maps exactly.
  const rel = (e) => {
    const r = canvas.getBoundingClientRect();
    return { x: (e.clientX - r.left) * (canvas.width / (r.width || 1)), y: (e.clientY - r.top) * (canvas.height / (r.height || 1)) };
  };
  // A finger is a small integer (0 to 31) reused after it lifts, as the platform events define; the mouse and pen use the pointer events.
  const fingers = new Map();
  const fingerSlot = (e) => {
    let id = fingers.get(e.pointerId);
    if (id === undefined && e.type === 'pointerdown') {
      const used = new Set(fingers.values());
      id = 0;
      while (used.has(id)) id++;
      fingers.set(e.pointerId, id);
    }
    return id;
  };
  const touch = (kind, e, release) => {
    const id = fingerSlot(e);
    if (id === undefined) return;
    const p = rel(e);
    push({ t: kind, id, x: p.x, y: p.y, p: release ? 0 : (e.pressure > 0 ? e.pressure : 1) });
    if (release) fingers.delete(e.pointerId);
  };
  canvas.addEventListener('pointermove', (e) => {
    if (e.pointerType === 'touch') { touch('xm', e, false); return; }
    const p = rel(e);
    push({ t: 'pm', x: p.x, y: p.y, dx: pixels(e.movementX || 0), dy: pixels(e.movementY || 0), lock: document.pointerLockElement === canvas, m: MODS(e) });
  });
  canvas.addEventListener('pointerdown', (e) => {
    canvas.focus({ preventScroll: true });
    try { canvas.setPointerCapture(e.pointerId); } catch { }
    e.preventDefault();
    if (e.pointerType === 'touch') { touch('xd', e, false); return; }
    const p = rel(e);
    // Under a lock there is no position to report; the button edge still carries one.
    if (document.pointerLockElement !== canvas) push({ t: 'pm', x: p.x, y: p.y, dx: 0, dy: 0, m: MODS(e) });
    push({ t: 'pd', b: e.button, x: p.x, y: p.y, m: MODS(e) });
  });
  canvas.addEventListener('pointerup', (e) => {
    try { canvas.releasePointerCapture(e.pointerId); } catch { }
    if (e.pointerType === 'touch') { touch('xu', e, true); return; }
    const p = rel(e);
    push({ t: 'pu', b: e.button, x: p.x, y: p.y, m: MODS(e) });
  });
  canvas.addEventListener('pointercancel', (e) => {
    if (e.pointerType === 'touch') { touch('xc', e, true); return; }
    const p = rel(e);
    push({ t: 'pu', b: 0, x: p.x, y: p.y, m: MODS(e) });
  });
  canvas.addEventListener('pointerenter', () => push({ t: 'pi', inside: true }));
  canvas.addEventListener('pointerleave', () => push({ t: 'pi', inside: false }));
  canvas.addEventListener('contextmenu', (e) => e.preventDefault());
  // Drops from other pages and programs (HTML Drag and Drop). Files are not offered: a page is never told a dropped file's path.
  canvas.addEventListener('dragenter', (e) => {
    if (!dropAccept) return;
    e.preventDefault();
    const p = rel(e);
    push({ t: 'de', x: p.x, y: p.y, types: Array.from(e.dataTransfer ? e.dataTransfer.types : []), ea: e.dataTransfer ? e.dataTransfer.effectAllowed : 'all', m: MODS(e) });
  });
  canvas.addEventListener('dragover', (e) => {
    if (!dropAccept) return;
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = dropEffect;
    const p = rel(e);
    dropQueued('do');
    push({ t: 'do', x: p.x, y: p.y, m: MODS(e) });
  });
  canvas.addEventListener('dragleave', () => { if (dropAccept) push({ t: 'dl' }); });
  canvas.addEventListener('drop', (e) => {
    if (!dropAccept) return;
    e.preventDefault();
    const p = rel(e);
    const d = e.dataTransfer;
    const get = (t) => { try { return d ? d.getData(t) : ''; } catch { return ''; } };
    push({ t: 'dd', x: p.x, y: p.y, m: MODS(e), uri: get('text/uri-list'), text: get('text/plain'), html: get('text/html') });
  });
  canvas.addEventListener('wheel', (e) => {
    const p = rel(e);
    const k = e.deltaMode === 0 ? 100 : e.deltaMode === 1 ? 1 : 1 / 3;
    push({ t: 'wh', x: p.x, y: p.y, dx: -e.deltaX / k, dy: -e.deltaY / k, m: MODS(e) });
    e.preventDefault();
  }, { passive: false });

  const keyHandler = (down) => (e) => {
    if (e.isComposing || e.key === 'Process' || e.keyCode === 229) return;
    push({ t: down ? 'kd' : 'ku', code: e.code, rep: e.repeat, m: MODS(e) });
    const shortcut = e.ctrlKey || e.metaKey || e.altKey || /^F\d+$/.test(e.code);
    if (down && !shortcut && !textActive && /^(Space|Arrow|Tab|Backspace|Page|Home|End|Enter|Slash|Quote)/.test(e.code)) e.preventDefault();
  };
  window.addEventListener('keydown', keyHandler(true));
  window.addEventListener('keyup', keyHandler(false));

  input.addEventListener('compositionstart', () => { composing = true; });
  input.addEventListener('compositionupdate', (e) => {
    const t = e.data || '';
    push({ t: 'tc', text: t, cs: t.length, ce: t.length });
  });
  input.addEventListener('compositionend', (e) => {
    composing = false;
    push({ t: 'tc', text: '', cs: 0, ce: 0 });
    if (e.data) push({ t: 'ti', text: e.data });
    input.value = '';
  });
  input.addEventListener('input', (e) => {
    if (composing || e.isComposing) return;
    if (e.data) push({ t: 'ti', text: e.data });
    input.value = '';
  });
  window.addEventListener('paste', (e) => {
    const t = e.clipboardData && e.clipboardData.getData('text'); if (t) push({ t: 'cb', text: t });
    // An image on the clipboard becomes PNG bytes for the app: a PNG goes through as is, anything else is decoded and re-encoded.
    const item = e.clipboardData && Array.from(e.clipboardData.items || []).find((i) => i.kind === 'file' && i.type.startsWith('image/'));
    const file = item && item.getAsFile();
    if (file) pastedImage(file).then((png) => push({ t: 'cbi', png }), () => { });
  });

  document.addEventListener('pointerlockchange', () => {
    const held = document.pointerLockElement === canvas;
    if (held && !wantLock) { document.exitPointerLock(); return; }
    push({ t: 'lock', on: held });
  });
  // A refused lock (no user gesture, an iframe without permission) ends the request the same way a release does.
  document.addEventListener('pointerlockerror', () => push({ t: 'lock', on: false }));
  // The user leaves fullscreen with Escape or the browser's own control; the window has to hear about it.
  document.addEventListener('fullscreenchange', () => {
    const on = document.fullscreenElement === canvas;
    if (on && !wantFullscreen) { document.exitFullscreen().catch(() => { }); return; }
    push({ t: 'fs', on });
  });
  document.addEventListener('fullscreenerror', () => push({ t: 'fs', on: false }));
  canvas.focus({ preventScroll: true });
  return JSON.stringify(m);
}

export function size() { return JSON.stringify(measure()); }

// The title the page set, so the game keeps it; the game's own name is used only for a page without one.
export function pageTitle() { return document.title || ''; }

// ---- gamepads (standard mapping: W3C Gamepad spec, section "Standard Gamepad") ----
const BUTTON_MAP = [0, 1, 2, 3, 4, 5, -1, -1, 6, 7, 9, 10, 11, 12, 13, 14, 8];   // standard button index -> GamepadButton ordinal; 6 and 7 are triggers
function pollGamepads() {
  const list = injected ? injected() : (navigator.getGamepads ? navigator.getGamepads() : []);
  const seen = new Set();
  for (const g of list) {
    if (!g || !g.connected) continue;
    seen.add(g.index);
    let st = pads.get(g.index);
    if (!st) {
      // Nothing is pressed until a button says so: a pad that connects with its buttons up reports no release.
      st = { buttons: BUTTON_MAP.map(() => false), axes: [0, 0, 0, 0, 0, 0] };
      pads.set(g.index, st);
      push({ t: 'gc', id: g.index, name: g.id, std: g.mapping === 'standard' });
    }
    g.buttons.forEach((b, i) => {
      const down = typeof b === 'object' ? b.pressed : !!b;
      const value = typeof b === 'object' ? b.value : (b ? 1 : 0);
      if (i === 6 || i === 7) {
        const axis = i === 6 ? 4 : 5;
        if (Math.abs(st.axes[axis] - value) > 0.01) { st.axes[axis] = value; push({ t: 'ga', id: g.index, axis, v: value }); }
      } else if (i < BUTTON_MAP.length && st.buttons[i] !== down) {
        st.buttons[i] = down;
        push({ t: 'gb', id: g.index, b: BUTTON_MAP[i], down });
      }
    });
    for (let a = 0; a < Math.min(4, g.axes.length); a++) {
      const v = g.axes[a];
      if (Math.abs(st.axes[a] - v) > 0.01) { st.axes[a] = v; push({ t: 'ga', id: g.index, axis: a, v }); }
    }
  }
  for (const idx of [...pads.keys()]) if (!seen.has(idx)) { pads.delete(idx); push({ t: 'gd', id: idx }); }
}

// Tests replace the gamepad source with a function returning Gamepad-shaped objects.
export function injectGamepads(fn) { injected = fn; }

let drains = 0;
export function drain() {
  pollGamepads();
  // Browsers announce no change of the safe area by itself; it follows rotation and resizing, which relayout already sees, and this catches the rest.
  if (++drains % 30 === 0) relayout();
  if (queue.length === 0) return '';
  const out = JSON.stringify(queue);
  queue.length = 0;
  return out;
}

let dropAccept = false, dropEffect = 'none';
export function setAcceptDrops(on) { dropAccept = on; if (!on) dropEffect = 'none'; }
export function setDropEffect(e) { dropEffect = e; }
export function setTitle(t) { document.title = t; }
let cursorHidden = false, cursorShape = 'default';
const applyCursor = () => { canvas.style.cursor = cursorHidden ? 'none' : cursorShape; };
export function setCursorHidden(h) { cursorHidden = h; applyCursor(); }
export function setCursorShape(s) { cursorShape = s; applyCursor(); }
// Browsers refuse these without a user gesture; newer ones answer with a promise that rejects, older ones with an error event. Both end as "not on".
const refused = (kind) => (e) => {
  // An error, not a warning: the app asked for something and did not get it, and a tool watching the console should see why.
  console.error('oneplatform: the browser refused the ' + (kind === 'lock' ? 'pointer lock' : 'fullscreen') + ' request' + (e && e.name ? ' (' + e.name + ')' : ''));
  push({ t: kind, on: false });
};
export function setCursorLocked(l) {
  wantLock = l; dropQueued('lock');
  if (l) { if (canvas.requestPointerLock) { const p = canvas.requestPointerLock(); if (p && p.catch) p.catch(refused('lock')); } else push({ t: 'lock', on: false }); }
  else if (document.pointerLockElement) document.exitPointerLock();
}
export function setFullscreen(f) {
  wantFullscreen = f; dropQueued('fs');
  if (f) { if (canvas.requestFullscreen) { const p = canvas.requestFullscreen(); if (p && p.catch) p.catch(refused('fs')); } else push({ t: 'fs', on: false }); }
  else if (document.fullscreenElement) document.exitFullscreen().catch(() => { });
}
// The keyboard the page's hidden field asks the browser for: HTML's inputmode, type, enterkeyhint and autocorrect attributes. keyboard and
// returnKey are the ordinals of KeyboardType and ReturnKey.
const KEYBOARD = [['text', 'text'], ['email', 'email'], ['decimal', 'text'], ['tel', 'tel'], ['url', 'url'], ['text', 'password']];   // [inputmode, type]
const RETURN_KEY = ['', 'done', 'go', 'next', 'search', 'send', 'enter'];
export function setTextInput(active, x, y, w, h, keyboard, returnKey, autocorrect) {
  textActive = active;
  if (active) {
    const dpr = window.devicePixelRatio || 1;
    Object.assign(input.style, { left: (x / dpr) + 'px', top: (y / dpr) + 'px', width: Math.max(1, w / dpr) + 'px', height: Math.max(1, h / dpr) + 'px' });
    const k = KEYBOARD[keyboard] || KEYBOARD[0], hint = RETURN_KEY[returnKey] || '';
    input.type = k[1];
    // Plain text is the default (and a password field is text by its type): no attribute, as for any other text field.
    if (k[0] === 'text') input.removeAttribute('inputmode'); else input.setAttribute('inputmode', k[0]);
    if (hint) input.setAttribute('enterkeyhint', hint); else input.removeAttribute('enterkeyhint');
    input.setAttribute('autocorrect', autocorrect ? 'on' : 'off');
    input.focus({ preventScroll: true });
  } else {
    input.blur(); input.value = '';
    canvas.focus({ preventScroll: true });
  }
}
// The user's appearance preferences, from the media queries the platform defines for them, as key=value pairs.
const appearanceQueries = [
  '(prefers-color-scheme: dark)', '(prefers-reduced-motion: reduce)', '(prefers-reduced-transparency: reduce)',
  '(prefers-contrast: more)', '(prefers-contrast: less)', '(prefers-contrast: custom)', '(forced-colors: active)',
  '(pointer: coarse)', '(pointer: fine)', '(any-pointer: coarse)', '(any-pointer: fine)', '(hover: hover)', '(any-hover: hover)',
];
let appearanceWatch = [];
export function appearance() {
  const m = (q) => { try { return window.matchMedia(q).matches; } catch { return false; } };
  const contrast = m('(prefers-contrast: custom)') ? 'custom' : m('(prefers-contrast: more)') ? 'more' : m('(prefers-contrast: less)') ? 'less' : 'none';
  const any = [m('(any-pointer: coarse)') ? 'coarse' : '', m('(any-pointer: fine)') ? 'fine' : ''].filter(Boolean).join(',');
  const primary = m('(pointer: fine)') ? 'fine' : m('(pointer: coarse)') ? 'coarse' : 'none';
  // The page's default text size against the usual 16 px.
  const px = parseFloat(getComputedStyle(document.documentElement).fontSize);
  const scale = px > 0 && px < 1000 ? px / 16 : 1;
  return 'scheme=' + (m('(prefers-color-scheme: dark)') ? 'dark' : 'light')
    + ';motion=' + (m('(prefers-reduced-motion: reduce)') ? 'reduce' : 'none')
    + ';transparency=' + (m('(prefers-reduced-transparency: reduce)') ? 'reduce' : 'none')
    + ';contrast=' + contrast + ';forced=' + (m('(forced-colors: active)') ? 'active' : 'none')
    + ';scale=' + scale + ';pointer=' + primary + ';anypointer=' + (any || 'none')
    + ';hover=' + (m('(hover: hover)') ? '1' : '0') + ';anyhover=' + (m('(any-hover: hover)') ? '1' : '0');
}
export function watchAppearance(callback) {
  unwatchAppearance();
  for (const q of appearanceQueries) {
    try { const mq = window.matchMedia(q); mq.addEventListener('change', callback); appearanceWatch.push([mq, callback]); } catch { }
  }
}
export function unwatchAppearance() {
  for (const [mq, cb] of appearanceWatch) mq.removeEventListener('change', cb);
  appearanceWatch = [];
}

const toBase64 = async (blob) => {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let s = '';
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return btoa(s);
};
async function pastedImage(file) {
  if (file.type === 'image/png') return toBase64(file);
  const bitmap = await createImageBitmap(file);
  const c = new OffscreenCanvas(bitmap.width, bitmap.height);
  c.getContext('2d').drawImage(bitmap, 0, 0);
  return toBase64(await c.convertToBlob({ type: 'image/png' }));
}

// Starts writing a PNG to the clipboard; false when the page has no Clipboard API for images. The write itself needs a user gesture and
// finishes later, so a refusal is not reported here.
export function clipboardWriteImage(pngBase64) {
  try {
    if (!navigator.clipboard || !navigator.clipboard.write || typeof ClipboardItem === 'undefined') return false;
    const bin = atob(pngBase64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    navigator.clipboard.write([new ClipboardItem({ 'image/png': new Blob([bytes], { type: 'image/png' }) })]).catch(() => { });
    return true;
  } catch { return false; }
}

export function clipboardWrite(text) { try { navigator.clipboard.writeText(text); } catch { } }

// The animation-frame loop: calls back with the time in milliseconds until stop() is called.
let running = false;
export function startFrames(callback) {
  running = true;
  const tick = (t) => {
    if (!running) return;
    try {
      callback(t);
    } catch (e) {
      // A frame that threw is that frame's problem: the loop goes on, so the page keeps drawing and a tool can still capture it.
      const o = (window.__oneplatform = window.__oneplatform || {});
      o.frameErrors = (o.frameErrors || 0) + 1;
      o.lastFrameError = String((e && e.stack) || e);
      if (o.frameErrors <= 3 || o.frameErrors % 600 === 0) console.error('oneplatform: a frame failed (' + o.frameErrors + '): ' + o.lastFrameError);
    }
    // Page-level counters for tools: how many frames ran and when the first one finished (milliseconds since navigation start).
    const o = (window.__oneplatform = window.__oneplatform || {});
    o.frames = (o.frames || 0) + 1;
    if (o.frames === 1) o.firstFrameMs = performance.now();
    requestAnimationFrame(tick);
  };
  requestAnimationFrame(tick);
}
export function stopFrames() { running = false; }

// ---- WebSocket (binary messages), polled by the managed side ----
const sockets = [];
export function wsOpen(url) {
  const s = { ws: null, inbox: [], state: 0, code: 0 };
  try {
    const ws = new WebSocket(url);
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => { s.state = 1; };
    ws.onmessage = (e) => { if (e.data instanceof ArrayBuffer) s.inbox.push(new Uint8Array(e.data)); };
    ws.onerror = () => { };
    ws.onclose = (e) => { s.state = 3; s.code = e.code; };
    s.ws = ws;
  } catch { s.state = 3; s.code = 1006; }
  sockets.push(s);
  return sockets.length - 1;
}
export function wsState(id) { return sockets[id].state; }
export function wsCode(id) { return sockets[id].code; }
export function wsPending(id) { const q = sockets[id].inbox; return q.length ? q[0].length : -1; }
export function wsReceive(id, dest) { const m = sockets[id].inbox.shift(); dest.set(m); return m.length; }
export function wsSend(id, data) { const s = sockets[id]; if (s.state === 1) s.ws.send(data.slice()); }
export function wsClose(id) { const s = sockets[id]; if (s.ws && s.state < 2) { s.state = 2; s.ws.close(1000); } }

// ---- Files that survive a reload (IndexedDB), read and written synchronously by the managed side ----
// The page loads every file into memory with storageOpen before the program starts (boot script), so reads never wait. A write updates
// memory at once and queues one IndexedDB transaction per file; a transaction either stores the whole file or nothing, so a reload
// during a write finds the old file or the new one. Reference: W3C Indexed Database API 3.0 (transactions are atomic).
const kv = new Map();        // key -> Uint8Array
let kvDb = null, kvKind = 'memory', kvPending = 0, kvFailed = 0, kvWhy = '';
export function storageOpen(name) {
  return new Promise((resolve) => {
    if (!globalThis.indexedDB) { kvWhy = 'indexedDB is not available'; resolve(kvKind); return; }
    let rq;
    try { rq = indexedDB.open(name || 'oneplatform-files', 1); } catch (e) { kvWhy = String(e); resolve(kvKind); return; }
    rq.onupgradeneeded = () => { rq.result.createObjectStore('files'); };
    rq.onerror = () => { kvWhy = String(rq.error); resolve(kvKind); };
    rq.onblocked = () => { kvWhy = 'blocked'; resolve(kvKind); };
    rq.onsuccess = () => {
      const db = rq.result;
      try {
        const tx = db.transaction('files', 'readonly');
        const cur = tx.objectStore('files').openCursor();
        cur.onsuccess = () => {
          const c = cur.result;
          if (c) { if (c.value instanceof Uint8Array || c.value instanceof ArrayBuffer) kv.set(String(c.key), new Uint8Array(c.value)); c.continue(); }
        };
        tx.oncomplete = () => { kvDb = db; kvKind = 'indexeddb'; resolve(kvKind); };
        tx.onerror = tx.onabort = () => { kvWhy = String(tx.error); resolve(kvKind); };
      } catch (e) { kvWhy = String(e); resolve(kvKind); }
    };
  });
}
function kvPersist(work) {
  if (!kvDb) return;
  kvPending++;
  try {
    const tx = kvDb.transaction('files', 'readwrite');
    work(tx.objectStore('files'));
    tx.oncomplete = () => { kvPending--; };
    tx.onerror = tx.onabort = () => { kvPending--; kvFailed++; kvWhy = String(tx.error); };
  } catch (e) { kvPending--; kvFailed++; kvWhy = String(e); }
}
export function kvSize(key) { const v = kv.get(key); return v ? v.length : -1; }
export function kvRead(key, dest) { const v = kv.get(key); if (!v) return -1; dest.set(v); return v.length; }
export function kvWrite(key, data) { const v = data.slice(); kv.set(key, v); kvPersist((s) => s.put(v, key)); }
export function kvDelete(key) { if (kv.delete(key)) kvPersist((s) => s.delete(key)); }
export function kvList(prefix) { return [...kv.keys()].filter((k) => k.startsWith(prefix)).sort().join('\n'); }
// kind: "indexeddb" or "memory"; pending: transactions not yet committed; failed: transactions the browser refused (quota, closed database).
export function kvStatus() { return JSON.stringify({ kind: kvKind, pending: kvPending, failed: kvFailed, why: kvWhy, files: kv.size }); }
