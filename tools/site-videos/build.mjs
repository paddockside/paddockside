// Films the site's videos from the real app with made-up data (mock.js). Needs Chrome, the internet for the headline font, and
// the app as last published (artifacts/publish, made by the deploy). Nothing is signed in to and no server is asked.
//   node tools/site-videos/build.mjs                     every video, to src/Paddockside.Api/site/video (the upright promo to docs/social)
//   node tools/site-videos/build.mjs promo --check       a few stills of one, to artifacts/site-videos, to look at
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { readFileSync, existsSync, writeFileSync, mkdirSync, mkdtempSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, extname, normalize } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url)), here = fileURLToPath(new URL('./', import.meta.url));
const app = join(root, 'artifacts/publish/wwwroot'), chrome = 'C:/Program Files/Google/Chrome/Application/chrome.exe';
const ALL = ['send-an-update', 'answer-replies', 'what-owners-see', 'the-stable-lunch', 'promo', 'promo-upright'];
const args = process.argv.slice(2), check = args.includes('--check'), chosen = args.filter(a => !a.startsWith('--'));
const names = chosen.length ? chosen : ALL;
const out = check ? join(root, 'artifacts/site-videos') : join(root, 'src/Paddockside.Api/site/video');
// The upright promo is for social media, so it doesn't go out with the website.
const placeFor = name => !check && name === 'promo-upright' ? join(root, 'docs/social') : out;
mkdirSync(out, { recursive: true });
if (!existsSync(app)) throw new Error('No published app: run the deploy, or dotnet publish to artifacts/publish.');

// ---- one small server: the stage, the app, and the frames on their way to being a video ----------------------------------
const TYPES = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.css': 'text/css', '.json': 'application/json', '.wasm': 'application/wasm', '.svg': 'image/svg+xml', '.png': 'image/png', '.jpg': 'image/jpeg', '.woff2': 'font/woff2', '.ico': 'image/x-icon' };
const shots = new Map(), made = new Map();
// The app's calls go to the stage instead of a server; its service worker stays out of it.
const HOOK = `<script>(() => {
  document.documentElement.dataset.theme = 'light';
  // Thursday morning, whenever it's filmed: the app greets people by the clock.
  const now = Date.now.bind(Date), ahead = Date.UTC(2027, 0, 13, 22, 41) - now();
  Date.now = () => now() + ahead;
  const real = window.fetch;
  window.fetch = async (input, init = {}) => {
    const url = new URL(input.url ?? input, location.origin);
    if (url.pathname === '/version.json') return new Response('{}', { status: 404 });
    if (!url.pathname.startsWith('/api/')) return real(input, init);
    const text = init.body ? await new Response(init.body).text() : '';
    const { status, value } = parent.answer(name, (init.method ?? 'GET').toUpperCase(), url.pathname + url.search, text ? JSON.parse(text) : null);
    return new Response(status === 204 ? null : JSON.stringify(value), { status, headers: { 'Content-Type': 'application/json' } });
  };
})()</script><style>*{scrollbar-width:none}</style>`;
const server = createServer((q, r) => {
    const path = decodeURIComponent(new URL(q.url, 'http://x').pathname);
    const send = (type, body, status = 200) => { r.writeHead(status, { 'Content-Type': type, 'Cache-Control': 'no-store' }); r.end(body); };
    if (path.startsWith('/shot/')) return send('image/jpeg', shots.get(path.slice(6)));
    if (path.startsWith('/made/')) { const parts = []; q.on('data', d => parts.push(d)); q.on('end', () => { made.set(path.slice(6), Buffer.concat(parts)); send('text/plain', 'ok'); }); return; }
    if (path.startsWith('/api/media/')) return send('image/jpeg', readFileSync(join(app, 'img/email-sample.jpg')));
    if (path.startsWith('/api/uploads/')) { q.resume(); q.on('end', () => { r.writeHead(204); r.end(); }); return; }
    if (path === '/encode') return send('text/html', '<title>encode</title><script type="module" src="/stage/encode.js"></script>');
    const newer = join(root, 'src/Paddockside.Web/wwwroot', normalize(path)); // the app's scripts as they are now
    if (path.startsWith('/js/') && existsSync(newer)) return send('text/javascript', readFileSync(newer));
    const [base, rest] = path === '/stage' ? [here, 'stage.html'] : path.startsWith('/stage/') ? [here, path.slice(7)] : [app, path.slice(1)];
    const file = normalize(join(base, rest));
    if (!file.startsWith(normalize(base))) return send('text/plain', 'no', 403);
    if (extname(file) && existsSync(file) && statSync(file).isFile()) return send(TYPES[extname(file)] ?? 'application/octet-stream', readFileSync(file));
    if (extname(file)) return send('text/plain', 'missing', 404);
    send('text/html', readFileSync(join(app, 'index.html'), 'utf8').replace('<head>', '<head>' + HOOK).replace(/<script>navigator\.serviceWorker[^<]*<\/script>/, ''));
});
await new Promise(done => server.listen(0, '127.0.0.1', done));
const site = `http://127.0.0.1:${server.address().port}`;

// ---- a Chrome of its own for each video ----------------------------------------------------------------------------------
async function browser() {
    const profile = mkdtempSync(join(tmpdir(), 'site-videos-'));
    const proc = spawn(chrome, ['--headless=new', '--hide-scrollbars', '--disable-gpu', /* ten times quicker frame by frame */ '--force-color-profile=srgb', '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe'] });
    const port = await new Promise((yes, no) => {
        let said = '';
        proc.stderr.on('data', d => { said += d; const m = said.match(/ws:\/\/127\.0\.0\.1:(\d+)/); if (m) yes(m[1]); });
        setTimeout(() => no(new Error('Chrome did not start')), 20000).unref();
    });
    const page = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find(t => t.type === 'page');
    const ws = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise(yes => { ws.onopen = yes; });
    let n = 0; const waiting = new Map();
    ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id) { waiting.get(m.id)?.(m); waiting.delete(m.id); } };
    const send = async (method, params = {}) => { const m = await new Promise(yes => { waiting.set(++n, yes); ws.send(JSON.stringify({ id: n, method, params })); }); if (m.error) throw new Error(`${method}: ${m.error.message}`); return m.result; };
    const run = async expression => { const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text); return r.result.value; };
    const go = async url => { await send('Page.navigate', { url }); for (let i = 0; i < 200; i++) { await new Promise(y => setTimeout(y, 50)); if (await run(`typeof window.prepare === 'function' || typeof window.encode === 'function'`)) return; } throw new Error(`${url} did not open`); };
    const close = async () => { await send('Browser.close').catch(() => { }); proc.kill(); await new Promise(y => setTimeout(y, 300)); try { rmSync(profile, { recursive: true, force: true }); } catch { /* Windows still has it open; it's in Temp */ } };
    return { send, run, go, close };
}

async function make(name) {
    const b = await browser(), started = Date.now();
    try {
        await b.send('Emulation.setTimezoneOverride', { timezoneId: 'Australia/Sydney' });
        await b.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 960, deviceScaleFactor: 2, mobile: false });
        await b.go(`${site}/stage`);
        const film = await b.run(`window.prepare(${JSON.stringify(name)})`);
        await b.send('Emulation.setDeviceMetricsOverride', { width: film.w, height: film.h, deviceScaleFactor: film.dpr, mobile: false });
        const shoot = async quality => Buffer.from((await b.send('Page.captureScreenshot', { format: 'jpeg', quality })).data, 'base64');
        // Each frame is played, so taps and typing happen; a check only keeps one a second.
        for (let i = 0; i < film.frames; i++) {
            if (check && i % 10 && i !== film.poster) continue;
            await b.run(`window.frame(${i})`);
            if (check) { if (i % 30 === 0) writeFileSync(join(out, `${name}-${String(i / 30).padStart(2, '0')}.jpg`), await shoot(70)); continue; }
            shots.set(`${name}-${i}`, await shoot(96));
            if (i === film.poster) writeFileSync(join(placeFor(name), `${name}.jpg`), await shoot(82));
        }
        const problems = await b.run('window.problems');
        if (problems.length) console.log(`${name}: ${[...new Set(problems)].join('; ')}`);
        if (!check) {
            await b.go(`${site}/encode`);
            await b.run(`window.encode(${JSON.stringify({ name, frames: film.frames, w: film.w * film.dpr, h: film.h * film.dpr })})`);
            writeFileSync(join(placeFor(name), `${name}.mp4`), made.get(name));
            for (let i = 0; i < film.frames; i++) shots.delete(`${name}-${i}`);
        }
        console.log(`${name}: ${film.frames / 30}s${check ? '' : `, ${(made.get(name).length / 1048576).toFixed(1)} MB`}, made in ${Math.round((Date.now() - started) / 1000)}s`);
    } finally { await b.close(); }
}

// Three at a time: quick, without taking the whole computer.
const queue = [...names]; let failed = 0;
await Promise.all([0, 1, 2].map(async () => { for (let n; (n = queue.shift());) await make(n).catch(e => { failed++; console.error(`${n}: ${e.message}`); }); }));
server.close();
process.exit(failed ? 1 : 0);
