// The stage a video is filmed on: real app screens in phones, words, a fingertip and the running rail. Nothing here runs on
// the clock: the recorder asks for frame after frame, so every video comes out the same each time.
import { api } from './mock.js';
import { films } from './films.js';

const FPS = 30, $ = s => document.querySelector(s);
const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
export const ease = x => { x = clamp(x); return x < .5 ? 4 * x ** 3 : 1 - (-2 * x + 2) ** 3 / 2; };
const out = x => 1 - (1 - clamp(x)) ** 4;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const paint = () => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));

const phones = {}, cues = [], live = [], taps = [], says = [];
let size, end = null, problems = [];
window.problems = problems;

// ---- the app's calls -----------------------------------------------------------------------------------------------
window.answer = (name, method, path, body) => {
    const value = api(phones[name].state, method, path, body);
    if (value === undefined) { problems.push(`${name}: no answer for ${method} ${path}`); return { status: 404, value: { title: 'Not here' } }; }
    return { status: value === null ? 204 : 200, value };
};

// ---- finding things on a phone -------------------------------------------------------------------------------------
const doc = name => phones[name].frame.contentDocument;
function find(name, what) {
    if (typeof what === 'string') return doc(name).querySelector(what);
    const all = [...doc(name).querySelectorAll(what.in ?? 'button,a,label,summary')].filter(e => e.getClientRects().length && e.textContent.replace(/\s+/g, ' ').trim()[what.anywhere ? 'includes' : 'startsWith'](what.text));
    return all[what.nth ?? 0] ?? null;
}
async function wait(name, what, ms = 20000) {
    for (const until = performance.now() + ms; performance.now() < until; await sleep(40)) { const e = find(name, what); if (e) return e; }
    throw new Error(`${name}: ${JSON.stringify(what)} never appeared. On screen: ${doc(name).body.innerText.slice(0, 400)}`);
}
function spot(name, element) {
    const f = phones[name].frame.getBoundingClientRect(), k = f.width / phones[name].w, r = element.getBoundingClientRect();
    return [f.left + (r.left + Math.min(r.width / 2, 150)) * k, f.top + (r.top + r.height / 2) * k];
}

// ---- what a film can say -------------------------------------------------------------------------------------------
export const film = {
    /** A phone showing one page of the app. at(t) says where it is: { x, y, k } or null for off stage. */
    async phone(name, { url, ready, state = {}, w = 390, h = 672, at }) {
        const box = document.createElement('div');
        box.className = 'phone';
        box.innerHTML = `<div><div class="bar">9:41</div><iframe name="${name}" width="${w}" height="${h}"></iframe></div>`;
        phones[name] = { box, w, h, at, state, frame: box.querySelector('iframe') };
        $('#phones').append(box);
        phones[name].frame.src = url;
        await wait(name, ready, 45000);
    },
    words(t0, t1, text, style) { says.push({ t0, t1, text, style }); },
    cue(t, run) { cues.push({ t, run }); },
    /** The fingertip arrives and presses; then waits for what should follow, so no frame catches a half-drawn page. */
    tap(t, name, what, then, act) {
        taps.push({ t, name, what });
        cues.push({ t: t + .15, run: async () => { const e = await wait(name, what, 3000); await (act ? act(e) : e.click()); if (then) await wait(name, then, 6000); } });
    },
    type(t0, seconds, name, what, text) {
        let done = 0;
        live.push(t => {
            const upTo = Math.floor(clamp((t - t0) / seconds) * text.length);
            if (upTo <= done) return;
            const e = find(name, what), piece = text.slice(done, upTo);
            done = upTo;
            if (e.editor) e.editor.insertString(piece);
            else { Object.getOwnPropertyDescriptor(Object.getPrototypeOf(e), 'value').set.call(e, text.slice(0, upTo)); e.dispatchEvent(new Event('input', { bubbles: true })); }
        });
    },
    /** Glides the page so the thing sits "place" of the way down the screen. */
    scroll(t0, seconds, name, what, place = .4) {
        let from = null, to;
        live.push(t => {
            if (t < t0 || t > t0 + seconds + .1) return;
            const view = phones[name].frame.contentWindow;
            if (from === null) {
                const e = what === 0 ? null : find(name, what);
                if (what !== 0 && !e) { problems.push(`${name}: nothing to scroll to: ${JSON.stringify(what)}`); return; }
                from = view.scrollY;
                to = e ? clamp(from + e.getBoundingClientRect().top - place * view.innerHeight, 0, doc(name).documentElement.scrollHeight - view.innerHeight) : 0;
            }
            view.scrollTo({ top: from + (to - from) * ease((t - t0) / seconds), behavior: 'instant' });
        });
    },
    wait, find, state: name => phones[name].state,
    end(t, words) { end = { t, words }; },
    async photo(input) {
        const blob = await (await fetch('/img/email-sample.jpg')).blob(), data = new DataTransfer();
        data.items.add(new File([blob], 'trackwork.jpg', { type: 'image/jpeg' }));
        input.files = data.files;
        input.dispatchEvent(new Event('change', { bubbles: true }));
    }
};

// ---- drawing one moment --------------------------------------------------------------------------------------------
function draw(t) {
    const [W, H] = [size.w, size.h];
    for (const p of document.querySelectorAll('.posts')) p.style.transform = `translateX(${-((t * (size.pace ?? 70)) % 220)}px)`;
    for (const p of Object.values(phones)) {
        const a = p.at(t);
        p.box.style.visibility = a ? 'visible' : 'hidden';
        if (a) { p.box.style.transform = `translate(${a.x}px,${a.y}px) scale(${a.k})`; p.box.style.zIndex = a.z ?? 1; p.box.style.opacity = a.o ?? 1; }
    }
    for (const s of says) {
        const shown = t >= s.t0 && t < s.t1;
        if (!s.box) {
            s.box = document.createElement('div');
            s.box.className = 'say';
            Object.assign(s.box.style, s.style);
            for (const line of s.text.split('\n')) { const o = document.createElement('span'), b = document.createElement('b'); b.textContent = line; o.append(b); s.box.append(o); }
            $('#words').append(s.box);
        }
        s.box.style.display = shown ? 'block' : 'none';
        if (shown) [...s.box.querySelectorAll('b')].forEach((b, i) => { b.style.transform = `translateY(${115 * (1 - out((t - s.t0 - i * .09) / .42))}%)`; });
    }
    // The fingertip: it comes from below, presses, and goes.
    const next = taps.find(x => t >= x.t - .55 && t < x.t + .35), finger = $('#finger'), ring = $('#ring');
    finger.style.opacity = ring.style.opacity = 0;
    if (next) {
        const e = t < next.t ? find(next.name, next.what) : null;
        if (e) next.at = spot(next.name, e);
        if (next.at) {
            const a = ease((t - next.t + .55) / .42), [x, y] = next.at, press = t < next.t ? 1 : .8;
            finger.style.opacity = t < next.t ? clamp(a * 2) : 1 - clamp((t - next.t) / .3);
            finger.style.left = `${x + 40 * (1 - a)}px`; finger.style.top = `${y + 90 * (1 - a)}px`;
            finger.style.transform = `scale(${t > next.t - .1 ? press : 1})`;
            if (t >= next.t) { const g = (t - next.t) / .35; ring.style.opacity = 1 - g; ring.style.left = `${x}px`; ring.style.top = `${y}px`; ring.style.transform = `scale(${1 + g * 1.4})`; }
        }
    }
    const card = $('#end');
    window.scrollTo(0, 0);
    card.style.visibility = end && t >= end.t ? 'visible' : 'hidden';
    if (end && t >= end.t) {
        const p = out((t - end.t) / .4);
        card.style.clipPath = `inset(0 0 0 ${100 * (1 - p)}%)`;
    }
}

// ---- for the recorder ----------------------------------------------------------------------------------------------
window.prepare = async name => {
    const f = films[name];
    size = f;
    Object.assign($('#stage').style, { width: `${f.w}px`, height: `${f.h}px` });
    for (const r of document.querySelectorAll('.rail')) r.style.top = `${f.rail}px`;
    await document.fonts.load('700 40px "Barlow Condensed"'); await document.fonts.load('600 20px Figtree');
    if (!document.fonts.check('700 40px "Barlow Condensed"')) throw new Error('The headline font did not load');
    await f.make(film);
    const small = f.w < f.h, mark = $('#end img'), line = $('#end p');
    if (end) {
        const s = small ? { left: 48, top: 300, mark: 96 } : { left: 96, top: 150, mark: 110 };
        Object.assign(mark.style, { left: `${s.left}px`, top: `${s.top}px`, width: `${s.mark}px` });
        Object.assign(line.style, { left: `${s.left}px`, top: `${s.top + s.mark + 28}px`, right: '40px', fontSize: small ? '26px' : '30px' });
        line.innerHTML = `<strong style="font-size:${small ? 62 : 84}px;line-height:.98;white-space:pre-line"></strong>`;
        line.firstChild.textContent = end.words;
        line.append('Book a walkthrough', document.createElement('br'), 'www.paddockside.com.au');
    }
    cues.sort((a, b) => a.t - b.t);
    draw(0);
    await sleep(400);
    return { frames: Math.round(f.seconds * FPS), w: f.w, h: f.h, dpr: f.dpr, poster: Math.round(f.poster * FPS) };
};
window.frame = async n => {
    const t = n / FPS;
    let acted = false;
    draw(t);
    while (cues.length && cues[0].t <= t) { acted = true; const c = cues.shift(); await c.run(); }
    for (const step of live) step(t);
    if (acted) await sleep(160);
    draw(t);
    await paint();
    return true;
};
