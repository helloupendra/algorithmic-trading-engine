// Runs OpenFNO.js under Node with stand-ins for the objects Scriptable provides,
// against the mock responses in widgets/mock. Scriptable itself only runs on iOS,
// so this checks the script's logic and wording, not how iOS draws it.
//
//   node widgets/ios-scriptable/test/run.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.join(here, '..', 'OpenFNO.js'), 'utf8');
const mock = (name) => fs.readFileSync(path.join(here, '..', '..', 'mock', `${name}.json`), 'utf8');
const AsyncFunction = Object.getPrototypeOf(async () => {}).constructor;

const finite = (...numbers) => {
  for (const n of numbers) if (typeof n !== 'number' || !Number.isFinite(n)) throw new Error(`drawing got ${n}`);
};

// A widget is a tree of stacks, texts, images and spacers; the stand-in only records it.
class Node {
  constructor(kind) { this.kind = kind; this.children = []; }
  add(kind, extra) { const node = Object.assign(new Node(kind), extra); this.children.push(node); return node; }
  addText(text) { if (typeof text !== 'string') throw new Error(`addText got ${text}`); return this.add('text', { text }); }
  addStack() { return this.add('stack'); }
  addImage(image) { if (!image) throw new Error('addImage got nothing'); return this.add('image', { image }); }
  addSpacer(length) { return this.add('spacer', { length }); }
  setPadding(...sides) { finite(...sides); }
  layoutVertically() {} layoutHorizontally() {} centerAlignContent() {} topAlignContent() {} bottomAlignContent() {}
}
const words = (node) => (node.kind === 'text' ? [node.text] : node.children.flatMap(words));
const images = (node) => (node.kind === 'image' ? 1 : 0) + node.children.reduce((n, c) => n + images(c), 0);

/** One run of the script. Returns what it built and what it touched. */
async function run({ state, family = 'medium', inApp = false, key = 'test-key', answer, cache, choices = [], typed = '', parameter = null, dark = false }) {
  const seen = { widget: null, requests: [], shown: [], keychain: new Map(key ? [['openfno.widget.key', key]] : []), files: new Map(cache ? [['/cache/openfno-widget.json', cache]] : []) };
  const queue = [...choices];

  class ListWidget extends Node {
    constructor() { super('widget'); }
    async presentSmall() { seen.shown.push('small'); }
    async presentMedium() { seen.shown.push('medium'); }
    async presentAccessoryRectangular() { seen.shown.push('accessoryRectangular'); }
  }
  class Color { constructor(hex, alpha = 1) { if (!/^#[0-9a-f]{6}$/i.test(hex)) throw new Error(`colour ${hex}`); this.hex = hex; this.alpha = alpha; } static dynamic(light, dark) { return { light, dark }; } }
  class Size { constructor(w, h) { finite(w, h); this.width = w; this.height = h; } }
  class Point { constructor(x, y) { finite(x, y); this.x = x; this.y = y; } }
  class Rect { constructor(x, y, w, h) { finite(x, y, w, h); } }
  class Path { move() {} addLine() {} addCurve() {} addRoundedRect() {} closeSubpath() {} }
  class DrawContext { setFillColor() {} setStrokeColor() {} setLineWidth(w) { finite(w); } addPath() {} fillPath() {} strokePath() {} fillRect() {} fillEllipse() {} getImage() { return { drawn: true }; } }
  const Font = { systemFont: (size) => ({ size }), mediumSystemFont: (size) => ({ size }), semiboldSystemFont: (size) => ({ size }) };
  class Request {
    constructor(url) { this.url = url; }
    async loadString() {
      seen.requests.push({ url: this.url, headers: this.headers });
      const reply = answer ?? { status: 200, body: mock(state) };
      if (reply instanceof Error) throw reply;
      this.response = { statusCode: reply.status };
      return reply.body;
    }
  }
  class Alert {
    addAction() {} addCancelAction() {} addSecureTextField() {}
    async presentSheet() { return queue.shift() ?? -1; }
    async presentAlert() { return queue.shift() ?? -1; }
    textFieldValue() { return typed; }
  }
  const scope = {
    ListWidget, Color, Size, Point, Rect, Path, DrawContext, Font, Request, Alert,
    Device: { isUsingDarkAppearance: () => dark },
    Keychain: { contains: (k) => seen.keychain.has(k), get: (k) => seen.keychain.get(k), set: (k, v) => seen.keychain.set(k, v) },
    FileManager: { local: () => ({ cacheDirectory: () => '/cache', joinPath: (a, b) => `${a}/${b}`, fileExists: (p) => seen.files.has(p), readString: (p) => seen.files.get(p), writeString: (p, text) => seen.files.set(p, text) }) },
    config: { runsInApp: inApp, runsInWidget: !inApp, widgetFamily: inApp ? null : family },
    args: { widgetParameter: parameter },
    Script: { setWidget: (widget) => { seen.widget = widget; }, complete: () => {} },
  };
  await new AsyncFunction(...Object.keys(scope), source)(...Object.values(scope));
  seen.text = seen.widget ? words(seen.widget) : [];
  seen.images = seen.widget ? images(seen.widget) : 0;
  seen.minutes = seen.widget ? Math.round((seen.widget.refreshAfterDate - Date.now()) / 60000) : null;
  return seen;
}

let failures = 0;
const check = (ok, what, detail = '') => { if (ok) console.log(`  ok   ${what}`); else { failures++; console.log(`  FAIL ${what} ${detail}`); } };
const has = (seen, ...wanted) => wanted.every((w) => seen.text.includes(w));

// ---- home screen, medium
let w = await run({ state: 'open', family: 'medium' });
check(has(w, 'OpenFNO', 'NSE open · as of 11:42 IST', 'NIFTY 50', '25,714.75', '+0.42%', '63,425.45', '+0.61%', '83,189.25', '−0.18%'), 'medium, open: three prices, the day\'s change and a time', JSON.stringify(w.text));
check(w.images === 4 && w.minutes === 5, 'medium, open: the mark and three lines, next refresh in 5 minutes', `${w.images} images, ${w.minutes} min`);
check(w.requests.length === 1 && w.requests[0].url === 'https://openfno.com/api/widget/quotes' && w.requests[0].headers['X-Widget-Key'] === 'test-key', 'the request goes to the endpoint with the key header');
check(w.widget.url === 'https://openfno.com', 'a tap opens openfno.com');

w = await run({ state: 'evening', family: 'medium' });
check(has(w, 'Fri close', '25,607.20', '−1.07%', 'GIFT Nifty', '25,684.50', '+0.31%', 'as of 20:14 IST'), 'medium, evening: chip Fri close and the GIFT Nifty line with its time', JSON.stringify(w.text));
check(w.images === 1 && w.minutes === 30, 'medium, evening: GIFT takes the place of the lines, next refresh in 30 minutes', `${w.images} images, ${w.minutes} min`);

w = await run({ state: 'weekend', family: 'medium' });
check(has(w, 'Fri close', 'Week', '▼ 0.75%', '▼ 2.47%', '▼ 0.69%') && !w.text.includes('−1.07%'), 'medium, weekend: the week, not the day', JSON.stringify(w.text));

w = await run({ state: 'holiday', family: 'medium' });
check(has(w, 'Guru Nanak Jayanti', '25,366.40', '▼ 1.68%'), 'medium, holiday: the chip carries the holiday\'s name', JSON.stringify(w.text));

// ---- home screen, small
w = await run({ state: 'open', family: 'small' });
check(has(w, 'NIFTY 50', '11:42', '25,714.75', '▲ 0.42%', 'BANK NIFTY', '+0.61%', 'SENSEX', '−0.18%'), 'small, open: NIFTY large, the other two below', JSON.stringify(w.text));
w = await run({ state: 'evening', family: 'small' });
check(has(w, 'Fri close', '25,607.20', '▼ 1.07%', 'GIFT · 20:14', '+0.31%'), 'small, evening: a GIFT line', JSON.stringify(w.text));
w = await run({ state: 'weekend', family: 'small' });
check(has(w, 'Fri close', 'This week', '▼ 0.75%', '−2.47%', '−0.69%'), 'small, weekend: this week', JSON.stringify(w.text));
w = await run({ state: 'holiday', family: 'small' });
check(has(w, 'Holiday') && !w.text.includes('Guru Nanak Jayanti'), 'small, holiday: the chip says Holiday, the name would not fit', JSON.stringify(w.text));
w = await run({ state: 'open', family: 'small', parameter: 'bank nifty' });
check(w.text[0] === 'BANK NIFTY' && has(w, '63,425.45', 'NIFTY 50'), 'small: the widget parameter picks the large index', JSON.stringify(w.text));

// ---- Lock Screen
w = await run({ state: 'weekend', family: 'accessoryRectangular' });
check(JSON.stringify(w.text) === JSON.stringify(['NIFTY', '25,607', '▼1.07%', 'BANK', '63,041', '▼0.78%', 'SENSEX', '83,339', '▼1.17%']), 'Lock Screen rectangular: three lines, arrows carry the direction', JSON.stringify(w.text));
check(w.widget.backgroundColor === undefined, 'Lock Screen widgets set no background of their own');
w = await run({ state: 'open', family: 'accessoryInline' });
check(JSON.stringify(w.text) === JSON.stringify(['NIFTY 25,715 ▲0.42%']), 'Lock Screen inline: one line', JSON.stringify(w.text));
w = await run({ state: 'open', family: 'accessoryInline', parameter: 'SENSEX' });
check(w.text[0] === 'SENSEX 83,189 ▼0.18%', 'Lock Screen inline: the widget parameter picks the index', JSON.stringify(w.text));

// ---- no state says "closed", and nothing leaks out as undefined or NaN
let everything = [];
for (const state of ['open', 'evening', 'weekend', 'holiday']) {
  for (const family of ['small', 'medium', 'accessoryRectangular', 'accessoryInline']) {
    for (const dark of [false, true]) everything = everything.concat((await run({ state, family, dark })).text);
  }
}
check(!everything.some((t) => /closed/i.test(t)), 'no widget in any state says the market is closed');
check(!everything.some((t) => /undefined|NaN|null/.test(t)), 'no undefined, NaN or null reaches the screen');

// ---- trouble
w = await run({ state: 'open', key: null });
check(w.requests.length === 0 && /add your widget key/.test(w.text.join(' ')), 'no key: nothing is requested and the widget says how to add one', JSON.stringify(w.text));
w = await run({ state: 'open', answer: { status: 401, body: '' } });
check(/key not accepted/i.test(w.text.join(' ')), 'a rejected key is said plainly', JSON.stringify(w.text));
w = await run({ state: 'open', answer: new Error('offline'), cache: mock('weekend') });
check(has(w, 'Fri close', '25,607.20'), 'offline: the last good answer is shown', JSON.stringify(w.text));
w = await run({ state: 'open', answer: new Error('offline') });
check(has(w, 'Cannot reach OpenFNO') && w.minutes === 30, 'offline with nothing saved: a plain message', JSON.stringify(w.text));
w = await run({ state: 'open', answer: { status: 200, body: '{ "state": "open", "indices": [' } });
check(has(w, 'Cannot reach OpenFNO'), 'broken JSON does not stop the script', JSON.stringify(w.text));
w = await run({ state: 'open', answer: { status: 200, body: JSON.stringify({ state: 'lunch', chip: null, indices: [{ key: 'NIFTY', name: 'NIFTY 50', price: null }] }) } });
check(has(w, 'NIFTY 50', '—'), 'a missing price shows a dash', JSON.stringify(w.text));
w = await run({ state: 'open' });
check([...w.files.keys()].join() === '/cache/openfno-widget.json', 'a good answer is kept for the next time the network is down');

// ---- run from inside Scriptable
w = await run({ state: 'open', inApp: true, key: null, choices: [0, 0], typed: '  my-phone-key  ' });
check(w.keychain.get('openfno.widget.key') === 'my-phone-key' && w.shown.join() === 'medium' && w.requests[0].headers['X-Widget-Key'] === 'my-phone-key', 'in the app: the key is asked for once, trimmed, kept in the Keychain and used');
w = await run({ state: 'open', inApp: true, choices: [2] });
check(w.shown.join() === 'small' && w.widget === null, 'in the app: a widget can be previewed');
w = await run({ state: 'open', inApp: true, choices: [] });
check(w.requests.length === 0 && w.shown.length === 0, 'in the app: closing the menu does nothing');

console.log(failures ? `\n${failures} check(s) failed` : '\nAll checks passed');
process.exit(failures ? 1 : 0);
