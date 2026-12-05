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
const kinds = { Text: ['text', 'text'], Email: ['email', 'email'], Number: ['decimal', 'text'], Phone: ['tel', 'tel'], Url: ['url', 'url'], Password: ['text', 'password'] };
for (const [k, [mode, type]] of Object.entries(kinds)) {
  await ev(`probe.run('text ${k} Default 0')`); const f = await ev(field);
  check(`keyboard ${k} sets inputmode ${mode} and type ${type}`, f.inputmode === mode && f.type === type, JSON.stringify(f));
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
await ev(`probe.run('lock')`);
let s = await step(); await sleep(300); s = await step();
check('a refused pointer lock leaves the cursor unlocked and visible', !s.locked && !s.hidden, JSON.stringify({ locked: s.locked, hidden: s.hidden }));

await ev(`probe.run('fullscreen on')`, true);
await sleep(500); s = await step();
const isFull = await ev('document.fullscreenElement !== null');
check('fullscreen state matches the page after a request', s.fullscreen === isFull, `page ${isFull}, window ${s.fullscreen}`);
if (isFull) {
  await ev('document.exitFullscreen()', true); await sleep(500); s = await step();
  check('leaving fullscreen from the page is seen by the window', !s.fullscreen, JSON.stringify({ fullscreen: s.fullscreen }));
} else console.log('NOTE  headless Chrome refused fullscreen, so only the refusal path ran');

// Headless Chrome refuses pointer lock even after a click, so the lock is stood in for: the page says the canvas holds it, as it does when a lock is granted.
await ev(`Object.defineProperty(document, 'pointerLockElement', { configurable: true, get: () => document.getElementById('oneplatform-canvas') }); document.dispatchEvent(new Event('pointerlockchange'))`);
s = await step();
check('the window hears that the lock was granted', s.locked, JSON.stringify({ locked: s.locked }));
await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 100, y: 100 });
await cdp('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 110, y: 105 });
s = await step();
check('a locked cursor reports motion and no positions', s.events.some((e) => e.startsWith('PointerRelativeMotion')) && !s.events.some((e) => e.startsWith('PointerMoved')), JSON.stringify(s.events));

check('no console errors or exceptions', problems.length === 0, problems.join(' | '));
console.log(failed === 0 ? 'ALL PASS' : failed + ' FAILED');
done(failed === 0 ? 0 : 1);
