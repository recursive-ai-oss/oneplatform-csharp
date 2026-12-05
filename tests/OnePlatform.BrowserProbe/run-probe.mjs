// Drives the published probe page in headless Chrome and checks what the browser window reports. A test tool: nothing here ships.
//   node run-probe.mjs <publish wwwroot folder>
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';

const root = path.resolve(process.argv[2]);
const types = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.wasm': 'application/wasm', '.json': 'application/json', '.dat': 'application/octet-stream' };
const server = http.createServer((req, res) => {
  const file = path.join(root, decodeURIComponent(new URL(req.url, 'http://x').pathname));
  if (!file.startsWith(root) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404).end(); return; }
  res.writeHead(200, { 'content-type': types[path.extname(file)] || 'application/octet-stream', 'cache-control': 'no-store' });
  fs.createReadStream(file).pipe(res);
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const url = `http://127.0.0.1:${server.address().port}/index.html`;

const profile = fs.mkdtempSync(path.join(process.env.TMPDIR || os.tmpdir(), 'probe-chrome-'));
const chrome = spawn(process.env.CHROME || 'google-chrome', ['--headless=new', '--no-sandbox', '--password-store=basic', '--remote-debugging-port=0', '--user-data-dir=' + profile, '--window-size=1280,800', 'about:blank'], { stdio: 'ignore', detached: true });
let ws;
for (let i = 0; i < 300 && !ws; i++) {
  await new Promise((r) => setTimeout(r, 200));
  try {
    const port = Number(fs.readFileSync(path.join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0]);
    ws = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find((t) => t.type === 'page')?.webSocketDebuggerUrl;
  } catch { }
}
if (!ws) { console.error('chrome did not start'); process.exit(2); }
const sock = new WebSocket(ws);
await new Promise((r) => (sock.onopen = r));
let seq = 0; const waiting = new Map(); const problems = [];
sock.onmessage = (m) => {
  const d = JSON.parse(m.data);
  if (d.id && waiting.has(d.id)) waiting.get(d.id)(d);
  else if (d.method === 'Runtime.exceptionThrown') problems.push('exception: ' + (d.params.exceptionDetails.exception?.description || d.params.exceptionDetails.text));
  else if (d.method === 'Runtime.consoleAPICalled' && d.params.type === 'error') problems.push('console.error: ' + d.params.args.map((a) => a.value ?? a.description).join(' '));
};
const cdp = (method, params = {}) => new Promise((r) => { const id = ++seq; waiting.set(id, r); sock.send(JSON.stringify({ id, method, params })); });
const ev = async (expression, userGesture = false) => {
  const r = await cdp('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture });
  if (r.result.exceptionDetails) throw new Error(r.result.exceptionDetails.exception?.description || 'evaluate failed: ' + expression);
  return r.result.result.value;
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const step = async () => { await sleep(150); return ev('probe.step()'); };   // the page's frame loop is the app's here: stepping pumps the backend

let failed = 0;
const check = (name, ok, detail = '') => { console.log((ok ? 'PASS ' : 'FAIL ') + name + (detail ? '  (' + detail + ')' : '')); if (!ok) failed++; };
const done = (code) => { try { process.kill(-chrome.pid, 'SIGKILL'); } catch { } server.close(); fs.rmSync(profile, { recursive: true, force: true }); process.exit(code); };

await cdp('Runtime.enable'); await cdp('Page.enable');
await cdp('Page.navigate', { url });
for (let i = 0; i < 200 && !(await ev('window.__ready === true').catch(() => false)); i++) await sleep(250);
check('page and runtime start', await ev('window.__ready === true'));
await step();

// ---- the canvas follows the page, and positions follow the canvas ----
for (const [w, h, dpr] of [[1000, 500, 1], [600, 400, 2]]) {
  await cdp('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: dpr, mobile: false });
  await sleep(300);
  await step();
  const c = await ev('({ w: document.getElementById("oneplatform-canvas").width, h: document.getElementById("oneplatform-canvas").height })');
  const s = await step();
  check(`canvas backing store follows the page at ${w}x${h} @${dpr}`, c.w === w * dpr && c.h === h * dpr, `canvas ${c.w}x${c.h}, window ${s.width}x${s.height}`);
  const px = Math.round(w * 0.3), py = Math.round(h * 0.4);
  await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: px, y: py });
  const s2 = await step();
  const want = `PointerMoved ${px * dpr} ${py * dpr}`;
  check(`pointer position is in window pixels at ${w}x${h} @${dpr}`, s2.events.includes(want), `want "${want}", got ${JSON.stringify(s2.events.filter((e) => e.startsWith('PointerMoved')))}`);
}
await cdp('Emulation.clearDeviceMetricsOverride');

// ---- gamepads ----
const pad = (index, mapping) => `({ index: ${index}, id: 'probe pad', connected: true, mapping: '${mapping}', buttons: Array.from({ length: 17 }, () => ({ pressed: false, value: 0 })), axes: [0, 0, 0, 0] })`;
await ev(`probe.platform.injectGamepads(() => [${pad(0, 'standard')}, ${pad(1, '')}])`);
const g1 = await step(), g2 = await step(), g = { events: [...g1.events, ...g2.events], pads: g2.pads };
check('a pad that connects with nothing pressed reports no button release', !g.events.some((e) => e.startsWith('GamepadButtonUp')), JSON.stringify(g.events.filter((e) => e.startsWith('Gamepad')).slice(0, 3)));
check('a pad with the standard mapping is mapped, one without it is not', g.pads[0] === 'mapped' && g.pads[1] === 'unmapped', JSON.stringify(g.pads));
await ev(`probe.platform.injectGamepads(() => [])`); await step();

// ---- the soft keyboard's attributes on the page's hidden field ----
const field = `(() => { const i = document.querySelector('input[aria-hidden]'); return { type: i.type, inputmode: i.getAttribute('inputmode'), enterkeyhint: i.getAttribute('enterkeyhint'), autocorrect: i.getAttribute('autocorrect') }; })()`;
const kinds = { Text: [null, 'text'], Email: ['email', 'email'], Number: ['decimal', 'text'], Phone: ['tel', 'tel'], Url: ['url', 'url'], Password: [null, 'password'] };
for (const [k, [mode, type]] of Object.entries(kinds)) {
  await ev(`probe.run('text ${k} Default 0')`); const f = await ev(field);
  check(`keyboard ${k} sets ${mode === null ? 'no inputmode' : 'inputmode ' + mode} and type ${type}`, f.inputmode === mode && f.type === type, JSON.stringify(f));
}
for (const [r, hint] of Object.entries({ Done: 'done', Go: 'go', Next: 'next', Search: 'search', Send: 'send', NewLine: 'enter' })) {
  await ev(`probe.run('text Text ${r} 0')`); const f = await ev(field);
  check(`return key ${r} sets enterkeyhint ${hint}`, f.enterkeyhint === hint, JSON.stringify(f));
}
await ev(`probe.run('text Text Default 0')`);
check('the default return key leaves no enterkeyhint', (await ev(field)).enterkeyhint === null);
await ev(`probe.run('text Text Default 1')`);
check('autocorrect on is set on the field', (await ev(field)).autocorrect === 'on');
await ev(`probe.run('text Text Default 0')`);
check('autocorrect off is set on the field', (await ev(field)).autocorrect === 'off');
await ev(`probe.run('textoff')`);

// ---- refusals and exits ----
// Real input, as a person's click: Chrome counts it as a user gesture, and headless Chrome still refuses the lock.
const click = async (x, y) => {
  await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
  await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1, buttons: 1 });
  await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1, buttons: 0 });
};
await click(50, 50); await step();
await ev(`probe.run('lock')`);
let s = await step(); await sleep(300); s = await step();
check('a refused pointer lock leaves the cursor unlocked and visible', !s.locked && !s.hidden, JSON.stringify({ locked: s.locked, hidden: s.hidden }));
const refusal = problems.filter((p) => p.includes('refused the pointer lock'));
check('a refused pointer lock is named in the console', refusal.length > 0, JSON.stringify(problems));
for (const r of refusal) problems.splice(problems.indexOf(r), 1);   // expected, so the final console check ignores it

// Fullscreen on and straight off, as a script would: the grant and the stale report must not leave the window fullscreen.
await ev(`probe.run('fullscreen on')`, true);
s = await step();
check('asking for fullscreen reports it at once', s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
await ev(`probe.run('fullscreen off')`, true);
s = await ev('probe.step()');
check('asking for fullscreen off right after on reports it off at once', !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
for (let i = 0; i < 4; i++) { await sleep(300); s = await step(); }
const stillFull = await ev('document.fullscreenElement !== null');
check('the late grant is handed back: page and window both end not fullscreen', !stillFull && !s.fullscreen, JSON.stringify({ page: stillFull, window: s.fullscreen }));

// On, wait for it, then off from the window.
// The grant has landed in the page, but the app has not pumped its events yet: the report of it is still queued when the app turns fullscreen off.
await ev(`probe.run('fullscreen on'); probe.step()`, true);   // the app pumps in the same turn, before the page reports the grant
await sleep(800);
const granted = await ev('document.fullscreenElement !== null');
s = await ev(`(probe.run('fullscreen off'), probe.step())`, true);   // same turn: the exit's own report has not arrived yet
if (granted) {
  check('fullscreen off answers off although the grant was still queued', !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
  await sleep(500); s = await step();
  check('and stays off once the exit has landed', !s.fullscreen && !(await ev('document.fullscreenElement !== null')), JSON.stringify({ fullscreen: s.fullscreen }));
}

await ev(`probe.run('fullscreen on')`, true); await sleep(800); s = await step();
const isFull = await ev('document.fullscreenElement !== null');
check('fullscreen state matches the page after a request', s.fullscreen === isFull, `page ${isFull}, window ${s.fullscreen}`);
if (isFull) {
  await ev(`probe.run('fullscreen off')`, true); s = await step();
  check('setting fullscreen off reports off in the same step', !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
  await sleep(500); s = await step();
  check('the page left fullscreen too', !(await ev('document.fullscreenElement !== null')) && !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
  await ev(`probe.run('fullscreen on')`, true); await sleep(800); await step();
  await ev('document.exitFullscreen()', true); await sleep(500); s = await step();
  check('leaving fullscreen from the page is seen by the window', !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
} else console.log('NOTE  headless Chrome refused fullscreen, so only the refusal path ran');

// Headless Chrome has no pointer lock, so a stand-in follows the Pointer Lock specification (pointerLockElement, pointerlockchange) behind the
// real requestPointerLock and exitPointerLock calls the backend makes.
await ev(`(() => { let el = null; const fire = () => document.dispatchEvent(new Event('pointerlockchange'));
  Object.defineProperty(document, 'pointerLockElement', { get: () => el, configurable: true });
  Element.prototype.requestPointerLock = function () { el = this; queueMicrotask(fire); };
  document.exitPointerLock = () => { el = null; queueMicrotask(fire); }; })()`);
await ev(`probe.run('lock')`); s = await step(); await sleep(100); s = await step();
check('the window hears that the lock was granted', s.locked && s.hidden, JSON.stringify({ locked: s.locked, hidden: s.hidden }));
await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 300, y: 300 }); await step();
await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 310, y: 305 });
s = await step();
check('a locked cursor reports motion and no positions', s.events.some((e) => e.startsWith('PointerRelativeMotion')) && !s.events.some((e) => e.startsWith('PointerMoved')), JSON.stringify(s.events));
await click(310, 305);
s = await step();
check('a click under a lock reports the button edges and no position', s.events.some((e) => e.startsWith('PointerButtonDown')) && !s.events.some((e) => e.startsWith('PointerMoved')), JSON.stringify(s.events));
await ev(`probe.run('unlock')`); await step(); await sleep(100); s = await step();
check('releasing the lock unlocks the window and shows the cursor', !s.locked && !s.hidden, JSON.stringify({ locked: s.locked, hidden: s.hidden }));
await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 320, y: 310 });
s = await step();
check('positions come back after the lock is released', s.events.some((e) => e.startsWith('PointerMoved')), JSON.stringify(s.events));
await ev(`probe.run('lock')`); await ev(`probe.run('unlock')`); await step(); await sleep(100); s = await step();
check('a lock asked for and released before it lands ends unlocked', !s.locked && !(await ev('document.pointerLockElement !== null')), JSON.stringify({ locked: s.locked }));

check('no console errors or exceptions', problems.length === 0, problems.join(' | '));
console.log(failed === 0 ? 'ALL PASS' : failed + ' FAILED');
done(failed === 0 ? 0 : 1);
