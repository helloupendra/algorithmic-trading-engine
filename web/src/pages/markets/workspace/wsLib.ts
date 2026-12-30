// @ts-nocheck -- ported as-is from the approved design (plain JS); the page talks to it through the typed WsData / WsHooks / WsController.
/* ==========================================================================
   Chart workspace: the numbers. Ported from the approved design of 16 Dec
   2026 (private notes, chart-workspace-2026-12-16). Everything is computed in
   the browser from the data the page loads (WsData, set with setWsData).
   Times are minutes since the epoch with IST treated as UTC, so the UTC
   getters print IST.
   ========================================================================== */

/** What the page hands the workspace: one symbol's minutes, and what goes with them. */
export interface WsBars { t: number[]; o: number[]; h: number[]; l: number[]; c: number[]; v: number[] }
export interface WsSymbol { key: string; name: string; sub: string; group: string; chain?: string | null }
export interface WsOrder { run: number; strategy: string; strategyName?: string; symbol: string; side: 'BUY' | 'SELL'; lots: number; units: number; price: number; t: number; at: string; ltp?: number | null }
export interface WsSignal { run: number; strategy: string; type: string; t: number; at: string; meta: any }
export interface WsData {
  symbol: WsSymbol
  bars: WsBars
  /** The near-month future's volume by minute, laid on an index's own minutes. */
  vol: Map<number, number> | null
  volLabel: string | null
  /** Why there is no volume, when there is none. */
  volWhy: string | null
  chain: any | null
  chainLabel: string
  chainWhy: string | null
  band: any | null
  flow: any | null
  orders: WsOrder[]
  signals: WsSignal[]
  /** The IST day the runs belong to (dayOf), and whether it is today. */
  runDay: number | null
  today: boolean
  runsWhy: string | null
}
let DATA: WsData = null as any
export function setWsData(d: WsData) { DATA = d }
export function wsData() { return DATA }

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const OPEN_MIN = 555; // 09:15
const pad2 = (n) => String(Math.floor(n)).padStart(2, '0');
const dayOf = (t) => Math.floor(t / 1440);
const modOf = (t) => ((t % 1440) + 1440) % 1440;
const hhmm = (t) => pad2(modOf(t) / 60) + ':' + pad2(modOf(t) % 60);
const dayLabel = (t) => { const d = new Date(t * 60000); return d.getUTCDate() + ' ' + MONTHS[d.getUTCMonth()]; };
const tAt = (day, h, m) => day * 1440 + h * 60 + m;

const num = (v, d) => (v == null || !isFinite(v) ? '–' : v.toLocaleString('en-IN', { minimumFractionDigits: d, maximumFractionDigits: d }));
const f2 = (v) => num(v, 2);
const f1 = (v) => num(v, 1);
const f0 = (v) => num(v, 0);
const sgn = (v, d = 2) => (v == null || !isFinite(v) ? '–' : (v > 0 ? '+' : v < 0 ? '−' : '') + num(Math.abs(v), d));
const rupees = (v) => (v < 0 ? '−' : v > 0 ? '+' : '') + '₹' + f0(Math.abs(v));
const big = (v) => {
  if (v == null || !isFinite(v)) return '–';
  const a = Math.abs(v), s = v < 0 ? '−' : '';
  if (a >= 1e7) return s + (a / 1e7).toFixed(2) + ' Cr';
  if (a >= 1e5) return s + (a / 1e5).toFixed(2) + ' L';
  if (a >= 1e3) return s + (a / 1e3).toFixed(1) + ' K';
  return s + String(Math.round(a));
};

/* ---------- symbols ---------- */
const TIMEFRAMES = [{ k: '1m', m: 1 }, { k: '3m', m: 3 }, { k: '5m', m: 5 }, { k: '15m', m: 15 }, { k: '60m', m: 60 }, { k: '1D', m: 1440 }];

/* ---------- series ---------- */
function series1m(): any {
  const s = DATA.bars;
  if (!s || !s.t.length) return null;
  let v = s.v, volLabel = null;
  const vol = DATA.vol;
  if (vol) {
    v = s.t.map((t) => vol.get(t) || 0);
    volLabel = DATA.volLabel;
  } else if (s.v.some((x) => x > 0)) volLabel = DATA.volLabel || DATA.symbol.name;
  return { t: s.t, o: s.o, h: s.h, l: s.l, c: s.c, v, volLabel };
}

/** Candles of `tf` minutes from the one-minute bars; a session's candles count from 09:15. */
function aggregate(s, tf, maxDay?): any {
  const B: any = { t: [], o: [], h: [], l: [], c: [], v: [], tf, volLabel: s.volLabel };
  let key = null;
  for (let i = 0; i < s.t.length; i++) {
    const d = dayOf(s.t[i]);
    if (maxDay != null && d > maxDay) break;
    const slot = tf >= 1440 ? 0 : Math.floor((modOf(s.t[i]) - OPEN_MIN) / tf);
    const k = d * 10000 + slot;
    if (k !== key) {
      key = k;
      B.t.push(d * 1440 + OPEN_MIN + slot * (tf >= 1440 ? 0 : tf));
      B.o.push(s.o[i]); B.h.push(s.h[i]); B.l.push(s.l[i]); B.c.push(s.c[i]); B.v.push(s.v[i]);
    } else {
      const j = B.t.length - 1;
      if (s.h[i] > B.h[j]) B.h[j] = s.h[i];
      if (s.l[i] < B.l[j]) B.l[j] = s.l[i];
      B.c[j] = s.c[i]; B.v[j] += s.v[i];
    }
  }
  B.n = B.t.length;
  return B;
}

/** Each session's open, high, low, close and its 09:15-09:44 range, from the one-minute bars. */
function dayStats(s): any[] {
  const out: any[] = [];
  let st: any = null;
  for (let i = 0; i < s.t.length; i++) {
    const d = dayOf(s.t[i]);
    if (!st || st.day !== d) {
      st = { day: d, t0: s.t[i], i0: i, open: s.o[i], high: -Infinity, low: Infinity, orHigh: -Infinity, orLow: Infinity, orDone: false, prev: out[out.length - 1] || null };
      out.push(st);
    }
    const m = modOf(s.t[i]);
    st.high = Math.max(st.high, s.h[i]); st.low = Math.min(st.low, s.l[i]); st.close = s.c[i]; st.t1 = s.t[i]; st.i1 = i;
    if (m < OPEN_MIN + 30) { st.orHigh = Math.max(st.orHigh, s.h[i]); st.orLow = Math.min(st.orLow, s.l[i]); }
    if (m >= OPEN_MIN + 29) st.orDone = true;
  }
  return out;
}

/* ---------- indicator maths ---------- */
const blank = (n) => new Array(n).fill(null);

function sma(a, n) {
  const out = blank(a.length);
  let sum = 0;
  for (let i = 0; i < a.length; i++) {
    sum += a[i];
    if (i >= n) sum -= a[i - n];
    if (i >= n - 1) out[i] = sum / n;
  }
  return out;
}
/** Seeded with the SMA of its first period, as the strategies compute it. */
function ema(a, n) {
  const out = blank(a.length);
  if (a.length < n) return out;
  const k = 2 / (n + 1);
  let e = 0;
  for (let i = 0; i < n; i++) e += a[i];
  e /= n; out[n - 1] = e;
  for (let i = n; i < a.length; i++) { e = a[i] * k + e * (1 - k); out[i] = e; }
  return out;
}
function bollinger(c, n, k) {
  const mid = sma(c, n), up = blank(c.length), lo = blank(c.length);
  for (let i = n - 1; i < c.length; i++) {
    let s = 0;
    for (let j = i - n + 1; j <= i; j++) s += (c[j] - mid[i]) ** 2;
    const sd = Math.sqrt(s / n);
    up[i] = mid[i] + k * sd; lo[i] = mid[i] - k * sd;
  }
  return { mid, up, lo };
}
function trueRange(B) {
  return B.h.map((h, i) => (i === 0 ? h - B.l[i] : Math.max(h - B.l[i], Math.abs(h - B.c[i - 1]), Math.abs(B.l[i] - B.c[i - 1]))));
}
/** Wilder's smoothing. */
function wilder(a, n) {
  const out = blank(a.length);
  if (a.length < n) return out;
  let s = 0;
  for (let i = 0; i < n; i++) s += a[i];
  let w = s / n; out[n - 1] = w;
  for (let i = n; i < a.length; i++) { w = (w * (n - 1) + a[i]) / n; out[i] = w; }
  return out;
}
const atr = (B, n) => wilder(trueRange(B), n);
function supertrend(B, n, k) {
  const a = atr(B, n), line = blank(B.n), dir = blank(B.n);
  let up = null, dn = null, d = 1;
  for (let i = 0; i < B.n; i++) {
    if (a[i] == null) continue;
    const mid = (B.h[i] + B.l[i]) / 2;
    let bu = mid + k * a[i], bl = mid - k * a[i];
    if (up != null) {
      bu = bu < up || B.c[i - 1] > up ? bu : up;
      bl = bl > dn || B.c[i - 1] < dn ? bl : dn;
      if (d === 1 && B.c[i] < bl) d = -1; else if (d === -1 && B.c[i] > bu) d = 1;
    } else d = B.c[i] >= mid ? 1 : -1;
    up = bu; dn = bl;
    line[i] = d === 1 ? bl : bu; dir[i] = d;
  }
  return { line, dir };
}
function psar(B, step = 0.02, max = 0.2) {
  const out = blank(B.n), dir = blank(B.n);
  if (B.n < 2) return { out, dir };
  let up = B.c[1] >= B.c[0], af = step, ep = up ? B.h[0] : B.l[0], sar = up ? B.l[0] : B.h[0];
  for (let i = 1; i < B.n; i++) {
    sar = sar + af * (ep - sar);
    if (up) {
      sar = Math.min(sar, B.l[i - 1], i > 1 ? B.l[i - 2] : B.l[i - 1]);
      if (B.l[i] < sar) { up = false; sar = ep; ep = B.l[i]; af = step; }
      else if (B.h[i] > ep) { ep = B.h[i]; af = Math.min(max, af + step); }
    } else {
      sar = Math.max(sar, B.h[i - 1], i > 1 ? B.h[i - 2] : B.h[i - 1]);
      if (B.h[i] > sar) { up = true; sar = ep; ep = B.h[i]; af = step; }
      else if (B.l[i] < ep) { ep = B.l[i]; af = Math.min(max, af + step); }
    }
    out[i] = sar; dir[i] = up ? 1 : -1;
  }
  return { out, dir };
}
function donchian(B, n) {
  const up = blank(B.n), lo = blank(B.n), mid = blank(B.n);
  for (let i = n - 1; i < B.n; i++) {
    let h = -Infinity, l = Infinity;
    for (let j = i - n + 1; j <= i; j++) { h = Math.max(h, B.h[j]); l = Math.min(l, B.l[j]); }
    up[i] = h; lo[i] = l; mid[i] = (h + l) / 2;
  }
  return { up, lo, mid };
}
function heikin(B) {
  const o = [], h = [], l = [], c = [];
  for (let i = 0; i < B.n; i++) {
    c[i] = (B.o[i] + B.h[i] + B.l[i] + B.c[i]) / 4;
    o[i] = i === 0 ? (B.o[i] + B.c[i]) / 2 : (o[i - 1] + c[i - 1]) / 2;
    h[i] = Math.max(B.h[i], o[i], c[i]); l[i] = Math.min(B.l[i], o[i], c[i]);
  }
  return { o, h, l, c };
}
function rsi(c, n) {
  const out = blank(c.length);
  if (c.length <= n) return out;
  let g = 0, l = 0;
  for (let i = 1; i <= n; i++) { const d = c[i] - c[i - 1]; if (d > 0) g += d; else l -= d; }
  g /= n; l /= n; out[n] = l === 0 ? 100 : 100 - 100 / (1 + g / l);
  for (let i = n + 1; i < c.length; i++) {
    const d = c[i] - c[i - 1];
    g = (g * (n - 1) + Math.max(d, 0)) / n; l = (l * (n - 1) + Math.max(-d, 0)) / n;
    out[i] = l === 0 ? 100 : 100 - 100 / (1 + g / l);
  }
  return out;
}
function macd(c, a = 12, b = 26, s = 9) {
  const ea = ema(c, a), eb = ema(c, b);
  const line = c.map((_, i) => (ea[i] != null && eb[i] != null ? ea[i] - eb[i] : null));
  const first = line.findIndex((x) => x != null);
  const signal = blank(c.length);
  if (first >= 0) { const sg = ema(line.slice(first), s); for (let i = 0; i < sg.length; i++) signal[first + i] = sg[i]; }
  const hist = line.map((x, i) => (x != null && signal[i] != null ? x - signal[i] : null));
  return { line, signal, hist };
}
function adx(B, n = 14) {
  const tr = trueRange(B), pdm = [0], mdm = [0];
  for (let i = 1; i < B.n; i++) {
    const up = B.h[i] - B.h[i - 1], dn = B.l[i - 1] - B.l[i];
    pdm.push(up > dn && up > 0 ? up : 0); mdm.push(dn > up && dn > 0 ? dn : 0);
  }
  const st = wilder(tr, n), sp = wilder(pdm, n), sm = wilder(mdm, n);
  const pdi = blank(B.n), mdi = blank(B.n), dx = [];
  let first = -1;
  for (let i = 0; i < B.n; i++) {
    if (st[i] == null || st[i] === 0) continue;
    pdi[i] = (100 * sp[i]) / st[i]; mdi[i] = (100 * sm[i]) / st[i];
    if (first < 0) first = i;
    dx.push(pdi[i] + mdi[i] === 0 ? 0 : (100 * Math.abs(pdi[i] - mdi[i])) / (pdi[i] + mdi[i]));
  }
  const out = blank(B.n);
  if (first >= 0) { const w = wilder(dx, n); for (let i = 0; i < w.length; i++) out[first + i] = w[i]; }
  return { adx: out, pdi, mdi };
}
/** Session VWAP of the typical price; it starts again each session. */
function vwap(B) {
  const out = blank(B.n);
  let d = null, pv = 0, vv = 0;
  for (let i = 0; i < B.n; i++) {
    if (dayOf(B.t[i]) !== d) { d = dayOf(B.t[i]); pv = 0; vv = 0; }
    pv += ((B.h[i] + B.l[i] + B.c[i]) / 3) * B.v[i]; vv += B.v[i];
    if (vv > 0) out[i] = pv / vv;
  }
  return out;
}
function zscore(a, n) {
  const out = blank(a.length);
  for (let i = n; i < a.length; i++) {
    let m = 0;
    for (let j = i - n; j < i; j++) m += a[j];
    m /= n;
    let s = 0;
    for (let j = i - n; j < i; j++) s += (a[j] - m) ** 2;
    const sd = Math.sqrt(s / n);
    out[i] = sd > 0 ? (a[i] - m) / sd : 0;
  }
  return out;
}

/* ---------- volume profile and sweeps (the rules of lib/volumeProfile.ts) ---------- */
/** One-minute volume spread evenly over the rows a bar's high-low touches; value area 70%, grown two rows at a time from the POC. */
function profile(s, i0, i1, row) {
  const rows = new Map();
  let total = 0, kmin = Infinity, kmax = -Infinity, low = Infinity, high = -Infinity;
  for (let i = i0; i <= i1; i++) {
    if (s.v[i] <= 0) continue;
    const a = Math.floor(s.l[i] / row), b = Math.floor(s.h[i] / row), n = b - a + 1;
    for (let k = a; k <= b; k++) rows.set(k, (rows.get(k) || 0) + s.v[i] / n);
    total += s.v[i]; kmin = Math.min(kmin, a); kmax = Math.max(kmax, b); low = Math.min(low, s.l[i]); high = Math.max(high, s.h[i]);
  }
  if (!total) return null;
  const v = (k) => rows.get(k) || 0;
  const mid = (kmin + kmax) / 2;
  let poc = kmin;
  for (let k = kmin; k <= kmax; k++) if (v(k) > v(poc) || (v(k) === v(poc) && Math.abs(k - mid) < Math.abs(poc - mid))) poc = k;
  let lo = poc, hi = poc, acc = v(poc);
  while (acc < 0.7 * total && (lo > kmin || hi < kmax)) {
    const up = hi < kmax ? v(hi + 1) + (hi + 1 < kmax ? v(hi + 2) : 0) : -1;
    const dn = lo > kmin ? v(lo - 1) + (lo - 1 > kmin ? v(lo - 2) : 0) : -1;
    if (up >= dn) for (let j = Math.min(2, kmax - hi); j > 0; j--) acc += v(++hi);
    else for (let j = Math.min(2, lo - kmin); j > 0; j--) acc += v(--lo);
  }
  let max = 0;
  for (const x of rows.values()) max = Math.max(max, x);
  return { row, rows, total, kmin, kmax, poc, lo, hi, max, pocPrice: Math.min(high, Math.max(low, (poc + 0.5) * row)), vah: Math.min(high, (hi + 1) * row), val: Math.max(low, lo * row) };
}
const sideOf = (p, pr) => (p > pr.vah ? 'above' : p < pr.val ? 'below' : 'inside');

/**
 * Sweeps of the previous day's high, low, VAH and VAL: the candle before was on
 * one side, price went past the level and closed back on that side in the same
 * candle or the next. Back-to-back ones are one sweep. Then 30 minutes of facts.
 */
function sweeps(B, s, day, levels) {
  const out = [];
  const idx = [];
  for (let i = 0; i < B.n; i++) if (dayOf(B.t[i]) === day.day) idx.push(i);
  for (let q = 0; q < idx.length; q++) {
    const j = idx[q], ref = q > 0 ? B.c[idx[q - 1]] : B.o[j];
    for (const [name, L] of levels) {
      const dir = ref < L && B.h[j] > L ? 'up' : ref > L && B.l[j] < L ? 'down' : null;
      if (!dir) continue;
      const back = (i) => i != null && (dir === 'up' ? B.c[i] < L : B.c[i] > L);
      const upto = back(j) ? q : back(idx[q + 1]) ? q + 1 : -1;
      if (upto < 0) continue;
      let ix = j, extreme = dir === 'up' ? B.h[j] : B.l[j];
      for (let p = q + 1; p <= upto; p++) {
        const e = dir === 'up' ? B.h[idx[p]] : B.l[idx[p]];
        if (dir === 'up' ? e > extreme : e < extreme) { extreme = e; ix = idx[p]; }
      }
      let last = null;
      for (const w of out) if (w.level === name && w.dir === dir) last = w;
      if (last && q <= last.q1 + 1) {
        last.q1 = Math.max(last.q1, upto);
        if (dir === 'up' ? extreme > last.extreme : extreme < last.extreme) { last.extreme = extreme; last.ix = ix; }
        last.past = Math.abs(last.extreme - L);
        continue;
      }
      out.push({ level: name, price: L, dir, q0: q, q1: upto, ix, i0: j, extreme, past: Math.abs(extreme - L), back: null, further: null });
    }
  }
  for (const w of out) {
    w.t0 = B.t[w.i0];
    w.end = B.t[idx[w.q1]] + B.tf;
    let hi = -Infinity, lo = Infinity;
    for (let i = day.i0; i <= day.i1; i++) {
      if (s.t[i] < w.end || s.t[i] >= w.end + 30) continue;
      hi = Math.max(hi, s.h[i]); lo = Math.min(lo, s.l[i]);
    }
    if (isFinite(hi)) {
      w.back = Math.max(0, w.dir === 'up' ? w.price - lo : hi - w.price);
      w.further = Math.max(0, w.dir === 'up' ? hi - w.extreme : w.extreme - lo);
    }
    w.partial = day.t1 + 1 < w.end + 30;
  }
  return out;
}

/* ---------- SMC, simplified for the design (the build reads /api/Smc/structure) ---------- */
function structure(B, L = 3) {
  const swings = [], events = [], blocks = [];
  let lastH = null, lastL = null, prevH = null, prevL = null, trend = 0;
  const state = blank(B.n);
  for (let i = 0; i < B.n; i++) {
    const p = i - L;
    if (p >= L) {
      let isH = true, isL = true;
      for (let j = p - L; j <= p + L; j++) {
        if (j === p) continue;
        if (B.h[j] >= B.h[p]) isH = false;
        if (B.l[j] <= B.l[p]) isL = false;
      }
      if (isH) { const kind = prevH == null ? 'H' : B.h[p] > prevH ? 'HH' : 'LH'; prevH = B.h[p]; lastH = { i: p, y: B.h[p] }; swings.push({ i: p, y: B.h[p], kind, high: true }); }
      if (isL) { const kind = prevL == null ? 'L' : B.l[p] < prevL ? 'LL' : 'HL'; prevL = B.l[p]; lastL = { i: p, y: B.l[p] }; swings.push({ i: p, y: B.l[p], kind, high: false }); }
    }
    if (lastH && B.c[i] > lastH.y) {
      events.push({ type: trend === -1 ? 'CHoCH' : 'BOS', dir: 1, i0: lastH.i, i1: i, y: lastH.y });
      for (let j = i - 1; j >= Math.max(0, lastH.i - L * 2); j--) if (B.c[j] < B.o[j]) { blocks.push({ dir: 1, i0: j, y0: B.l[j], y1: B.h[j], born: i }); break; }
      trend = 1; lastH = null;
    } else if (lastL && B.c[i] < lastL.y) {
      events.push({ type: trend === 1 ? 'CHoCH' : 'BOS', dir: -1, i0: lastL.i, i1: i, y: lastL.y });
      for (let j = i - 1; j >= Math.max(0, lastL.i - L * 2); j--) if (B.c[j] > B.o[j]) { blocks.push({ dir: -1, i0: j, y0: B.l[j], y1: B.h[j], born: i }); break; }
      trend = -1; lastL = null;
    }
    state[i] = events.length ? events.length - 1 : null;
  }
  // A block lives until price trades back through its far side.
  for (const b of blocks) {
    b.i1 = B.n - 1; b.open = true;
    for (let i = b.born + 1; i < B.n; i++) if (b.dir === 1 ? B.l[i] < b.y0 : B.h[i] > b.y1) { b.i1 = i; b.open = false; break; }
  }
  return { swings, events, blocks, state };
}
function fairValueGaps(B) {
  const out = [];
  for (let i = 2; i < B.n; i++) {
    if (dayOf(B.t[i]) !== dayOf(B.t[i - 2])) continue;
    const min = B.c[i] * 0.0002;
    let g = null;
    if (B.l[i] - B.h[i - 2] > min) g = { dir: 1, y0: B.h[i - 2], y1: B.l[i] };
    else if (B.l[i - 2] - B.h[i] > min) g = { dir: -1, y0: B.h[i], y1: B.l[i - 2] };
    if (!g) continue;
    g.i0 = i - 1; g.i1 = B.n - 1; g.open = true;
    for (let j = i + 1; j < B.n; j++) if (g.dir === 1 ? B.l[j] <= g.y0 : B.h[j] >= g.y1) { g.i1 = j; g.open = false; break; }
    out.push(g);
  }
  return out;
}
function candlePatterns(B) {
  const out = [];
  for (let i = 1; i < B.n; i++) {
    const o = B.o[i], h = B.h[i], l = B.l[i], c = B.c[i], body = Math.abs(c - o), range = h - l;
    if (range <= 0) continue;
    const po = B.o[i - 1], pc = B.c[i - 1], up = Math.min(o, c) - l, top = h - Math.max(o, c);
    if (pc < po && c > o && c >= po && o <= pc && body > Math.abs(pc - po)) out.push({ i, name: 'Bullish engulfing', short: 'E', bull: true });
    else if (pc > po && c < o && c <= po && o >= pc && body > Math.abs(pc - po)) out.push({ i, name: 'Bearish engulfing', short: 'E', bull: false });
    else if (body <= range * 0.3 && up >= body * 2 && top <= body * 0.6 && body > 0) out.push({ i, name: 'Hammer', short: 'H', bull: true });
    else if (body <= range * 0.3 && top >= body * 2 && up <= body * 0.6 && body > 0) out.push({ i, name: 'Shooting star', short: 'S', bull: false });
    else if (body <= range * 0.08) out.push({ i, name: 'Doji', short: 'D', bull: null });
    else if (h < B.h[i - 1] && l > B.l[i - 1]) out.push({ i, name: 'Inside bar', short: 'I', bull: null });
  }
  return out;
}

/* ---------- option chain helpers ---------- */
/** The chain row at or before minute t (null outside the recorded minutes). */
function chainAt(t) {
  const c = DATA.chain;
  if (!c || !c.t.length || t < c.t[0]) return null;
  let lo = 0, hi = c.t.length - 1;
  while (lo < hi) { const m = (lo + hi + 1) >> 1; if (c.t[m] <= t) lo = m; else hi = m - 1; }
  return t - c.t[lo] > 30 ? null : lo;
}
/** A chain column sampled at each candle's last minute. */
function chainSeries(B, key) {
  return B.t.map((t) => { const i = chainAt(t + Math.min(B.tf, 375) - 1); return i == null || DATA.chain.t[i] < t ? null : DATA.chain[key][i]; });
}

/* ==========================================================================
   The indicator list. One entry per item of INVENTORY.md sections 1-3.
   calc(ctx) returns what to draw:
     lines   [{a, c, dash, w, step, name}]      bands [{up, lo, c}]
     dots    [{a, c}]                           levels [{y, label, t0, t1, dash, c, w}]
     boxes   [{t0, t1, y0, y1, fill, edge, label}]
     marks   [{t, y, shape, label, pos}]        candles {o,h,l,c}
     profile {...}                              caption 'text'
     pane    {title, fixed, refs, hist}         vals(i) -> [{k, v, sw}]
   ========================================================================== */
const GROUPS = [
  { id: 'price', name: 'On the price' },
  { id: 'levels', name: 'Levels and volume profile' },
  { id: 'smc', name: 'SMC and candle patterns' },
  { id: 'trade', name: 'Trade lines (need a strategy entry)' },
  { id: 'panes', name: 'Panes under the chart' },
  { id: 'chain', name: 'Option chain' },
];
const TAGS = {
  vol: 'Needs futures volume',
  chain: 'Needs option chain',
  admin: 'Admin only',
  fresh: 'New on a chart',
  research: 'Research',
  simple: 'Simplified in this design',
  entry: 'Needs an entry',
};
const NOT_IN_SAMPLE = 'Not on this page yet. ';
const needFlow = (x) => (!DATA.flow ? DATA.chainWhy || 'Needs the flow read of the chain (admin), on NIFTY' : DATA.flow.tf !== x.B.tf ? 'On 1m, 5m and 15m charts' : x.dayStat.day !== DATA.flow.day ? 'Loaded for the latest day only' : null);
/** A flow column per candle (the flow endpoint answers in the chart's own timeframe). */
function flowSeries(B, key) {
  const f = DATA.flow;
  if (!f || f.tf !== B.tf) return B.t.map(() => null);
  return B.t.map((t) => { const r = f.byT.get(t); return r == null || r[key] == null ? null : r[key]; });
}
const levelVals = (pairs) => () => pairs.map(([k, v]) => ({ k, v: f2(v), sw: { c: 'n3', kind: 'dash' } }));
const needPrev = (x) => (x.prev ? null : 'Needs the previous session, and the candles loaded start on this day');
const needVol = (x) => (x.B.volLabel ? null : DATA.volWhy || 'No volume here: an index has none');
const needChain = (x) => (!DATA.chain || !DATA.chain.t.length ? DATA.chainWhy || 'No option chain is recorded for ' + x.sym.name : x.dayStat && dayOf(DATA.chain.t[0]) === x.dayStat.day ? null : 'The option chain is loaded for ' + dayLabel(DATA.chain.t[0] * 1) + ' only; pick that day');

const INDICATORS = [
  /* ---- on the price ---- */
  { id: 'sma', group: 'price', name: 'SMA', desc: 'Simple moving average of the closes', params: [{ k: 'n', label: 'Period', def: 20, min: 2, max: 400 }],
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const a = sma(x.B.c, x.p.n); return { lines: [{ a, c: 's1', w: 1.6 }], vals: (i) => [{ k: 'SMA ' + x.p.n, v: f2(a[i]), sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'ema', group: 'price', name: 'EMA', desc: 'Exponential moving average, seeded with the SMA of its first period', params: [{ k: 'n', label: 'Period', def: 21, min: 2, max: 400 }],
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const a = ema(x.B.c, x.p.n); return { lines: [{ a, c: 's2', w: 1.6 }], vals: (i) => [{ k: 'EMA ' + x.p.n, v: f2(a[i]), sw: { c: 's2', kind: 'line' } }] }; } },
  { id: 'vwap', group: 'price', name: 'VWAP', numbers: 'session', desc: 'Volume-weighted average of (high + low + close) / 3 from the session open', tags: ['vol'],
    src: 'indicators.py · lib/indicators.ts · IndicatorMath.cs',
    avail: (x) => needVol(x) || (x.B.tf >= 1440 ? 'Intraday charts only' : null),
    calc: (x) => { const a = vwap(x.B); return { lines: [{ a, c: 's3', w: 1.6, gapDays: true }], vals: (i) => [{ k: 'VWAP', v: f2(a[i]), sw: { c: 's3', kind: 'line' } }] }; } },
  { id: 'bb', group: 'price', name: 'Bollinger Bands', numbers: '20, 2', desc: 'The 20-candle SMA and two standard deviations either side',
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const b = bollinger(x.B.c, 20, 2); return { bands: [{ up: b.up, lo: b.lo, c: 'n3' }], lines: [{ a: b.up, c: 'n2', w: 1 }, { a: b.lo, c: 'n2', w: 1 }, { a: b.mid, c: 'n3', w: 1, dash: [2, 3] }],
      vals: (i) => [{ k: 'BB', v: f2(b.lo[i]) + ' / ' + f2(b.mid[i]) + ' / ' + f2(b.up[i]), sw: { c: 'n2', kind: 'band' } }] }; } },
  { id: 'st', group: 'price', name: 'Supertrend', numbers: '10, 3', desc: "Three ATRs (Wilder's, 10 candles) from the median price; a close through the line turns it",
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const s = supertrend(x.B, 10, 3); const up = s.line.map((v, i) => (s.dir[i] === 1 ? v : null)), dn = s.line.map((v, i) => (s.dir[i] === -1 ? v : null));
      return { lines: [{ a: up, c: 'pos', w: 2, step: true }, { a: dn, c: 'neg', w: 2, step: true }],
        vals: (i) => [{ k: 'Supertrend', v: f2(s.line[i]) + (s.dir[i] == null ? '' : s.dir[i] === 1 ? ' ▲ up' : ' ▼ down'), sw: { c: s.dir[i] === -1 ? 'neg' : 'pos', kind: 'line' } }] }; } },
  { id: 'psar', group: 'price', name: 'Parabolic SAR', numbers: '0.02, 0.2', desc: 'Stop-and-reverse dots: under the candles in a rise, over them in a fall', tags: ['fresh'],
    src: 'indicators.py',
    calc: (x) => { const s = psar(x.B); return { dots: [{ a: s.out, c: 'n2' }], vals: (i) => [{ k: 'PSAR', v: f2(s.out[i]) + (s.dir[i] == null ? '' : s.dir[i] === 1 ? ' ▲ under' : ' ▼ over'), sw: { c: 'n2', kind: 'dot' } }] }; } },
  { id: 'donchian', group: 'price', name: 'Donchian channel', desc: 'The highest high, lowest low and their middle over N candles', tags: ['fresh'], params: [{ k: 'n', label: 'Period', def: 20, min: 2, max: 200 }],
    src: 'indicators.py',
    calc: (x) => { const d = donchian(x.B, x.p.n); return { lines: [{ a: d.up, c: 'n2', w: 1.2, step: true, dash: [5, 3] }, { a: d.lo, c: 'n2', w: 1.2, step: true, dash: [5, 3] }, { a: d.mid, c: 'n3', w: 1, step: true, dash: [1, 3] }],
      vals: (i) => [{ k: 'Donchian ' + x.p.n, v: f2(d.lo[i]) + ' / ' + f2(d.up[i]), sw: { c: 'n2', kind: 'dash' } }] }; } },
  { id: 'ha', group: 'price', name: 'Heikin-Ashi candles', desc: 'Averaged candles; the values strip still shows the real OHLC', tags: ['fresh'], style: true,
    src: 'indicators.py',
    calc: (x) => { const k = heikin(x.B); return { candles: k, vals: (i) => [{ k: 'HA', v: f2(k.o[i]) + ' → ' + f2(k.c[i]), sw: { c: 'n1', kind: 'box' } }] }; } },
  { id: 'regime', group: 'price', name: 'Regime shading', desc: 'TREND UP / DOWN, RANGE or CHOP behind each candle', tags: ['research'],
    src: 'research/regime.py', off: NOT_IN_SAMPLE + 'A research script computes it; no endpoint serves it yet.' },

  /* ---- levels and volume profile ---- */
  { id: 'or', group: 'levels', name: 'Opening range', numbers: '09:15–09:44', desc: "The first 30 minutes' high and low: Opener's box",
    src: 'indicators.py · trend_rider.py',
    avail: (x) => (x.B.tf >= 1440 ? 'Intraday charts only' : null),
    calc: (x) => { const d = x.dayStat; return { boxes: [{ t0: d.t0, t1: d.t0 + 29, y0: d.orLow, y1: d.orHigh, fill: 'boxFill', edge: 'n3' }],
      levels: [{ y: d.orHigh, label: 'OR high', t0: d.t0, dash: [6, 3], c: 'n2' }, { y: d.orLow, label: 'OR low', t0: d.t0, dash: [6, 3], c: 'n2' }],
      vals: levelVals([['OR high', d.orHigh], ['OR low', d.orLow]]) }; } },
  { id: 'dayopen', group: 'levels', name: 'Day open, gap and move from open', desc: "The session's first price, the gap from yesterday's close and the move since",
    src: 'indicators.py',
    calc: (x) => { const d = x.dayStat, gap = d.prev ? ((d.open - d.prev.close) / d.prev.close) * 100 : null;
      return { levels: [{ y: d.open, label: 'Day open', t0: d.t0, dash: [2, 3], c: 'n1' }],
        vals: (i) => [{ k: 'Day open', v: f2(d.open), sw: { c: 'n1', kind: 'dash' } }, { k: 'Gap', v: gap == null ? '–' : sgn(gap) + '%' }, { k: 'From open', v: sgn(x.B.c[i] - d.open) + ' (' + sgn(((x.B.c[i] - d.open) / d.open) * 100) + '%)' }] }; } },
  { id: 'pd', group: 'levels', name: "Yesterday's high, low and close", numbers: 'PDH · PDL · PDC', desc: "The previous session's levels: Breaker, Guard and Sniper trade them",
    src: 'levels.py (research)', avail: needPrev,
    calc: (x) => { const p = x.prev, t0 = x.dayStat.t0; return { levels: [{ y: p.high, label: 'PDH', t0, dash: [8, 4], c: 'n2' }, { y: p.low, label: 'PDL', t0, dash: [8, 4], c: 'n2' }, { y: p.close, label: 'PDC', t0, dash: [1, 4], c: 'n3' }],
      vals: levelVals([['PDH', p.high], ['PDL', p.low], ['PDC', p.close]]) }; } },
  { id: 'cpr', group: 'levels', name: 'CPR', numbers: 'P · TC · BC', desc: "Central pivot range from yesterday's high, low and close", tags: ['fresh'],
    src: 'indicators.py', avail: needPrev,
    calc: (x) => { const p = x.prev, P = (p.high + p.low + p.close) / 3, bc0 = (p.high + p.low) / 2, tc0 = 2 * P - bc0, tc = Math.max(tc0, bc0), bc = Math.min(tc0, bc0), t0 = x.dayStat.t0;
      return { boxes: [{ t0, y0: bc, y1: tc, fill: 'boxFill', edge: null }], levels: [{ y: tc, label: 'CPR top', t0, c: 'n2' }, { y: P, label: 'CPR pivot', t0, c: 'n2', dash: [2, 3] }, { y: bc, label: 'CPR bottom', t0, c: 'n2' }],
        vals: () => [{ k: 'CPR', v: f2(bc) + ' / ' + f2(P) + ' / ' + f2(tc), sw: { c: 'n2', kind: 'band' } }, { k: 'CPR width', v: f2(tc - bc) + ' (' + num(((tc - bc) / P) * 100, 3) + '%)' }] }; } },
  { id: 'pivots', group: 'levels', name: 'Pivots', numbers: 'P · R1 · S1 · R2 · S2', desc: "Classic floor pivots from yesterday's high, low and close", tags: ['fresh'],
    src: 'levels.py (research)', avail: needPrev,
    calc: (x) => { const p = x.prev, P = (p.high + p.low + p.close) / 3, R = p.high - p.low, t0 = x.dayStat.t0;
      const L = [['R2', P + R], ['R1', 2 * P - p.low], ['P', P], ['S1', 2 * P - p.high], ['S2', P - R]];
      return { levels: L.map(([label, y]) => ({ y, label, t0, c: 'n3', dash: [3, 3] })), vals: levelVals(L) }; } },
  { id: 'pw', group: 'levels', name: "Last week's high and low", numbers: 'PWH · PWL', desc: "The previous week's range", tags: ['research'],
    src: 'levels.py (research)', off: NOT_IN_SAMPLE + 'It needs last week’s candles; the sample has two days.' },
  { id: 'band', group: 'levels', name: 'Straddle band', numbers: '09:30 ± 1.62 × E', desc: "The range the 09:30 straddle implies for the rest of the day (1.97 × on expiry day)", tags: ['chain'],
    src: 'ChainMetrics/StraddleBand.cs · /api/OptionChain/band',
    avail: (x) => needChain(x) || (x.B.tf >= 1440 ? 'Intraday charts only' : null),
    calc: (x) => { const b = DATA.band, d = x.dayStat, t = tAt(d.day, 9, 30);
      if (!b || b.state !== 'set' || b.upper == null || b.lower == null) return { vals: () => [{ k: 'Straddle band', v: b && b.state === 'pending' ? 'set at 09:30' : (b && b.reason) || 'none today' }] };
      const levels: any[] = [{ y: b.upper, label: 'Band top', t0: t, c: 'n2', dash: [10, 3, 2, 3] }, { y: b.lower, label: 'Band bottom', t0: t, c: 'n2', dash: [10, 3, 2, 3] }];
      if (b.wideUpper != null && b.wideLower != null) levels.push({ y: b.wideUpper, label: 'Wide top', t0: t, c: 'n3', dash: [10, 3, 2, 3] }, { y: b.wideLower, label: 'Wide bottom', t0: t, c: 'n3', dash: [10, 3, 2, 3] });
      return { levels,
        vals: () => [{ k: 'Straddle band', v: f0(b.lower) + '–' + f0(b.upper) + ' (09:30 ' + f0(b.spotAtSet) + ' ± ' + b.multiple + ' × E ' + f1(b.expectedMove) + ')', sw: { c: 'n2', kind: 'dash' } }] }; } },
  { id: 'vp', group: 'levels', name: 'Volume profile', numbers: 'POC · VAH · VAL', desc: "Today's traded volume by price: the fullest row (POC) and the 70% value area", tags: ['vol', 'admin'],
    params: [{ k: 'row', label: 'Row size', def: 10, opts: [5, 10, 20] }],
    src: 'lib/volumeProfile.ts · /api/OptionChain/volume-profile', avail: needVol,
    calc: (x) => { const d = x.dayStat, p = profile(x.S, d.i0, d.i1, x.p.row);
      if (!p) return { vals: () => [] };
      return { profile: p, levels: [{ y: p.pocPrice, label: 'POC', t0: d.t0, c: 'n1', w: 1.6 }, { y: p.vah, label: 'VAH', t0: d.t0, c: 'n2', dash: [4, 3] }, { y: p.val, label: 'VAL', t0: d.t0, c: 'n2', dash: [4, 3] }],
        vals: (i) => [{ k: 'POC', v: f0(p.pocPrice), sw: { c: 'n1', kind: 'line' } }, { k: 'Value area', v: f0(p.val) + '–' + f0(p.vah), sw: { c: 'n2', kind: 'box' } }, { k: 'Price is', v: sideOf(x.B.c[i], p) + ' value' }] }; } },
  { id: 'pvp', group: 'levels', name: "Yesterday's value area", numbers: 'pPOC · pVAH · pVAL', desc: "Yesterday's volume profile levels carried into today", tags: ['vol', 'admin'],
    src: 'lib/volumeProfile.ts', avail: (x) => needVol(x) || needPrev(x),
    calc: (x) => { const p = x.prevProfile, t0 = x.dayStat.t0;
      if (!p) return { vals: () => [] };
      return { levels: [{ y: p.pocPrice, label: 'pPOC', t0, c: 'n3', w: 1.4, dash: [1, 3] }, { y: p.vah, label: 'pVAH', t0, c: 'n3', dash: [5, 4] }, { y: p.val, label: 'pVAL', t0, c: 'n3', dash: [5, 4] }],
        vals: (i) => [{ k: "Yesterday's value", v: f0(p.val) + '–' + f0(p.vah) + ', POC ' + f0(p.pocPrice), sw: { c: 'n3', kind: 'dash' } }, { k: 'Price is', v: sideOf(x.B.c[i], p) + " yesterday's value" }] }; } },
  { id: 'sweeps', group: 'levels', name: 'Sweeps', numbers: 'PDH · PDL · pVAH · pVAL', desc: 'A wick past a level and a close back inside, with what happened in the next 30 minutes', tags: ['vol', 'admin'],
    src: 'lib/volumeProfile.ts', avail: (x) => needPrev(x) || (x.B.tf > 15 ? 'On 1m to 15m charts' : null),
    calc: (x) => { const sw = x.sweeps || [];
      const text = (w) => 'Sweep of ' + w.level + ' ' + (w.dir === 'up' ? '▲' : '▼') + ' ' + f1(w.past) + ' pts past' + (w.back == null ? '' : '; next 30 min: back ' + f0(w.back) + ', further ' + f0(w.further) + (w.partial ? ' (so far)' : ''));
      return { marks: sw.map((w) => ({ t: x.B.t[w.ix], y: w.extreme, shape: 'diamond', label: w.level, pos: w.dir === 'up' ? 'above' : 'below' })),
        vals: (i) => { const w = sw.find((q) => x.B.t[i] >= q.t0 && x.B.t[i] < q.end); return [{ k: 'Sweeps today', v: String(sw.length), sw: { c: 'n1', kind: 'diamond' } }].concat(w ? [{ k: 'This candle', v: text(w) }] : []); } }; } },
  { id: 'dayread', group: 'levels', name: 'Day read', desc: "Where today opened against yesterday's value, and where it is now, in words", tags: ['vol', 'admin'],
    src: 'lib/volumeProfile.ts', avail: (x) => needVol(x) || needPrev(x),
    calc: (x) => { const p = x.prevProfile, d = x.dayStat, now = x.todayProfile;
      if (!p) return { vals: () => [] };
      const where = sideOf(d.open, p), parts = ['Opened ' + f2(d.open) + ', ' + where + " yesterday's value (" + f0(p.val) + '–' + f0(p.vah) + ')'];
      if (where !== 'inside') { let back = -1; for (let i = d.i0; i <= d.i1; i++) if (where === 'above' ? x.S.l[i] <= p.vah : x.S.h[i] >= p.val) { back = i; break; }
        parts.push(back < 0 ? 'stayed ' + where + ' it so far' : 'came back into it at ' + hhmm(x.S.t[back])); }
      if (now) parts.push("today's POC " + f0(now.pocPrice) + ' is ' + (now.pocPrice > p.pocPrice ? 'higher than' : now.pocPrice < p.pocPrice ? 'lower than' : 'the same as') + " yesterday's " + f0(p.pocPrice));
      parts.push('last ' + f2(d.close) + ', ' + sideOf(d.close, p) + " yesterday's value");
      return { caption: 'Day read: ' + parts.join('; ') + '.', vals: () => [] }; } },

  /* ---- SMC ---- */
  { id: 'smc', group: 'smc', name: 'Structure: swings, BOS and CHoCH', desc: 'Swing highs and lows, and each close through one: a break of structure, or a change of character', tags: ['simple'],
    src: 'Smc/MarketStructure.cs · market_structure.py · /api/Smc/structure',
    calc: (x) => { const s = x.smc;
      return { swingLabels: s.swings, breaks: s.events,
        vals: (i) => { const k = s.state[i]; if (k == null) return [{ k: 'Structure', v: 'no break yet' }]; const e = s.events[k]; return [{ k: 'Structure', v: e.type + ' ' + (e.dir === 1 ? '▲ up' : '▼ down') + ' at ' + hhmm(x.B.t[e.i1]) + ' (' + f2(e.y) + ')' }]; } }; } },
  { id: 'induce', group: 'smc', name: 'Inducement', desc: 'The minor swing taken out before a break counts', src: 'Smc/MarketStructure.cs',
    off: NOT_IN_SAMPLE + 'It comes with the structure from /api/Smc/structure.' },
  { id: 'ob', group: 'smc', name: 'Order blocks', desc: 'The last opposite candle before a break; the box ends when price trades through it', tags: ['simple'],
    src: 'Smc/MarketStructure.cs (C# only)',
    calc: (x) => { const bs = x.smc.blocks.filter((b) => dayOf(x.B.t[b.i0]) === x.dayStat.day).slice(-8);
      return { boxes: bs.map((b) => ({ t0: x.B.t[b.i0], t1: x.B.t[b.i1], y0: b.y0, y1: b.y1, fill: b.dir === 1 ? 'obBull' : 'obBear', edge: b.dir === 1 ? 'obBullEdge' : 'obBearEdge', label: 'OB' + (b.dir === 1 ? ' ▲' : ' ▼') })),
        vals: () => [{ k: 'Order blocks', v: bs.filter((b) => b.open).length + ' open of ' + bs.length, sw: { c: 'n2', kind: 'box' } }] }; } },
  { id: 'fvg', group: 'smc', name: 'Fair value gaps', desc: 'A three-candle gap; the box ends when price fills it', src: 'Smc/MarketStructure.cs (C# only)',
    calc: (x) => { const gs = fairValueGaps(x.B).filter((g) => dayOf(x.B.t[g.i0]) === x.dayStat.day).slice(-8);
      return { boxes: gs.map((g) => ({ t0: x.B.t[g.i0], t1: x.B.t[g.i1], y0: g.y0, y1: g.y1, fill: g.dir === 1 ? 'fvgBull' : 'fvgBear', edge: g.dir === 1 ? 'fvgBullEdge' : 'fvgBearEdge', label: 'FVG' + (g.dir === 1 ? ' ▲' : ' ▼'), dashed: true })),
        vals: () => [{ k: 'Fair value gaps', v: gs.filter((g) => g.open).length + ' open of ' + gs.length, sw: { c: 'n2', kind: 'box' } }] }; } },
  { id: 'ranges', group: 'smc', name: 'Trading ranges', desc: 'Accumulation and distribution boxes, with springs and upthrusts', src: 'Smc/TradingRanges.cs',
    off: NOT_IN_SAMPLE + 'Computed in C# only; it comes from /api/Smc/structure.' },
  { id: 'patterns', group: 'smc', name: 'Candle patterns', numbers: '13 in the build', desc: 'Doji, hammer, shooting star, engulfing, inside bar: a letter on the candle, the name in the values strip', tags: ['simple'],
    src: 'Patterns/CandlePatternDetector.cs · indicators.py',
    calc: (x) => { const ps = candlePatterns(x.B), by = new Map(ps.map((p) => [p.i, p]));
      return { letters: ps, vals: (i) => [{ k: 'Pattern', v: by.has(i) ? by.get(i).name : 'none on this candle' }] }; } },

  /* ---- trade lines ---- */
  { id: 'stops', group: 'trade', name: 'ADR stop, trail and breakeven', desc: "The picked strategy's stop from its entry, stepping as breakeven and the trail arm", tags: ['entry', 'fresh'],
    src: 'index_exits.py', avail: (x) => (x.trades && x.trades.length ? null : 'Pick a strategy that has an entry today'),
    calc: () => ({ tradeLines: 'stops', vals: () => [] }) },
  { id: 'chandelier', group: 'trade', name: 'Chandelier exit', numbers: '3 × ATR14', desc: 'The best close since the entry, less three ATRs (plus, for a put)', tags: ['entry', 'fresh'],
    src: 'index_exits.py', avail: (x) => (x.trades && x.trades.length ? null : 'Pick a strategy that has an entry today'),
    calc: () => ({ tradeLines: 'chandelier', vals: () => [] }) },
  { id: 'ghost', group: 'trade', name: 'Ghost tangent line', desc: 'ZigZag pivots and the tangent whose crossing is the Ghost V2 trigger', src: 'ghost_tangent_crossings.py',
    off: NOT_IN_SAMPLE + 'Ghost V2 has no run on 16 Dec; the line comes from its signal metadata (a, b, tangent, slope).' },

  /* ---- panes ---- */
  { id: 'volume', group: 'panes', name: 'Volume', desc: "Traded volume per candle; for an index, its near-month future's", tags: ['vol'], pane: true,
    src: 'bars', avail: needVol,
    calc: (x) => ({ pane: { title: 'Volume · ' + x.B.volLabel, zero: true, hist: [{ a: x.B.v, updown: true }], fmt: big }, vals: (i) => [{ k: 'Volume', v: big(x.B.v[i]) }] }) },
  { id: 'rsi', group: 'panes', name: 'RSI', desc: "Wilder's relative strength index of the closes, with 70 and 30 marked", pane: true, params: [{ k: 'n', label: 'Period', def: 14, min: 2, max: 100 }],
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const a = rsi(x.B.c, x.p.n); return { pane: { title: 'RSI ' + x.p.n, fixed: [0, 100], refs: [{ y: 70 }, { y: 30 }], fmt: f1 }, lines: [{ a, c: 's1', w: 1.6 }], vals: (i) => [{ k: 'RSI ' + x.p.n, v: f1(a[i]), sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'macd', group: 'panes', name: 'MACD', numbers: '12, 26, 9', desc: 'The 12-candle EMA less the 26, its 9-candle signal, and the gap between them as bars', pane: true,
    src: 'indicators.py · lib/indicators.ts',
    calc: (x) => { const m = macd(x.B.c); return { pane: { title: 'MACD 12, 26, 9', zero: true, hist: [{ a: m.hist, c: 'n3' }], fmt: f1 }, lines: [{ a: m.line, c: 's1', w: 1.6, name: 'MACD' }, { a: m.signal, c: 's2', w: 1.6, name: 'Signal' }],
      vals: (i) => [{ k: 'MACD', v: f2(m.line[i]), sw: { c: 's1', kind: 'line' } }, { k: 'Signal', v: f2(m.signal[i]), sw: { c: 's2', kind: 'line' } }, { k: 'Hist', v: sgn(m.hist[i]), sw: { c: 'n3', kind: 'box' } }] }; } },
  { id: 'adx', group: 'panes', name: 'ADX and ±DI', numbers: '14', desc: 'Trend strength (ADX) and the two directional lines', tags: ['fresh'], pane: true,
    src: 'indicators.py',
    calc: (x) => { const a = adx(x.B, 14); return { pane: { title: 'ADX 14', refs: [{ y: 25 }], fmt: f1 }, lines: [{ a: a.adx, c: 's1', w: 1.8, name: 'ADX' }, { a: a.pdi, c: 's2', w: 1.3, name: '+DI' }, { a: a.mdi, c: 's3', w: 1.3, name: '−DI', dash: [4, 2] }],
      vals: (i) => [{ k: 'ADX', v: f1(a.adx[i]), sw: { c: 's1', kind: 'line' } }, { k: '+DI', v: f1(a.pdi[i]), sw: { c: 's2', kind: 'line' } }, { k: '−DI', v: f1(a.mdi[i]), sw: { c: 's3', kind: 'dash' } }] }; } },
  { id: 'atr', group: 'panes', name: 'ATR and ATR %', numbers: '14', desc: "Wilder's average true range, in points and as a share of the price", tags: ['fresh'], pane: true,
    src: 'indicators.py',
    calc: (x) => { const a = atr(x.B, 14); return { pane: { title: 'ATR 14', fmt: f1 }, lines: [{ a, c: 's1', w: 1.6 }], vals: (i) => [{ k: 'ATR 14', v: f1(a[i]) + (a[i] == null ? '' : ' (' + num((a[i] / x.B.c[i]) * 100, 3) + '%)'), sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'volz', group: 'panes', name: 'Volume z-score', numbers: '20', desc: "How unusual this candle's volume is against the 20 before it", tags: ['vol'], pane: true,
    src: 'indicators.py · OptionFlowMath.cs', avail: needVol,
    calc: (x) => { const a = zscore(x.B.v, 20); return { pane: { title: 'Volume z · ' + x.B.volLabel, zero: true, refs: [{ y: 2 }], hist: [{ a, c: 'n3' }], fmt: f1 }, vals: (i) => [{ k: 'Vol z', v: sgn(a[i], 1), sw: { c: 'n3', kind: 'box' } }] }; } },
  { id: 'footprint', group: 'panes', name: 'Footprint', desc: 'Buy and sell volume at each price, delta and 3× imbalances, from the Dhan trade ticks', tags: ['vol'],
    src: 'Dhan/DhanFootprint.cs · /api/Dhan/trades/footprint', off: 'Stays its own page (/markets/footprint): numbers inside each candle need the whole width. A link from here opens it at the tapped candle.' },
  { id: 'breadth', group: 'panes', name: 'Breadth', desc: 'Advances and declines from the NSE daily file', src: '/api/MarketIntelligence/breadth',
    off: NOT_IN_SAMPLE + 'A daily figure: in the build it is one line in the values strip, not a pane.' },

  /* ---- option chain ---- */
  { id: 'walls', group: 'chain', name: 'Call and put walls', desc: 'The strikes holding the most call and put open interest, minute by minute', tags: ['chain'],
    src: 'ChainMinuteCalculator.cs · /api/OptionChain/series', avail: needChain,
    calc: (x) => { const cw = chainSeries(x.B, 'callWall'), pw = chainSeries(x.B, 'putWall'), co = flowSeries(x.B, 'callWallOi'), po = flowSeries(x.B, 'putWallOi');
      const oi = (a, i) => (a && a[i] != null ? ' (' + big(a[i]) + ')' : '');
      return { lines: [{ a: cw, c: 'n2', w: 1.4, step: true, dash: [9, 3], tag: 'Call wall' }, { a: pw, c: 'n2', w: 1.4, step: true, dash: [9, 3], tag: 'Put wall' }],
        vals: (i) => [{ k: 'Call wall', v: f0(cw[i]) + oi(co, i), sw: { c: 'n2', kind: 'dash' } }, { k: 'Put wall', v: f0(pw[i]) + oi(po, i), sw: { c: 'n2', kind: 'dash' } }] }; } },
  { id: 'maxpain', group: 'chain', name: 'Max pain', desc: 'The strike where option buyers as a whole lose the most at expiry', tags: ['chain'],
    src: 'ChainMinuteCalculator.cs · /api/OptionChain/series', avail: needChain,
    calc: (x) => { const a = chainSeries(x.B, 'maxPain'); return { lines: [{ a, c: 'n1', w: 1.2, step: true, dash: [2, 4], tag: 'Max pain' }], vals: (i) => [{ k: 'Max pain', v: f0(a[i]), sw: { c: 'n1', kind: 'dash' } }] }; } },
  { id: 'pcr', group: 'chain', name: 'PCR', numbers: 'by OI', desc: 'Put-call ratio by open interest, with 1.0 marked', tags: ['chain'], pane: true,
    src: 'ChainMinuteCalculator.cs · /api/OptionChain/series', avail: needChain,
    calc: (x) => { const a = chainSeries(x.B, 'pcr'); return { pane: { title: 'PCR (OI) · ' + DATA.chainLabel, refs: [{ y: 1 }], fmt: (v) => num(v, 2) }, lines: [{ a, c: 's1', w: 1.6, name: 'OI' }],
      vals: (i) => [{ k: 'PCR OI', v: num(a[i], 2), sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'iv', group: 'chain', name: 'ATM IV', desc: 'Implied volatility of the at-the-money strike', tags: ['chain'], pane: true,
    src: 'ChainMinuteCalculator.cs · Black76.cs · /api/Straddle/iv-history', avail: needChain,
    calc: (x) => { const a = chainSeries(x.B, 'iv'); return { pane: { title: 'ATM IV % · ' + DATA.chainLabel, fmt: (v) => num(v, 2) }, lines: [{ a, c: 's1', w: 1.6 }], vals: (i) => [{ k: 'ATM IV', v: num(a[i], 2) + '%', sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'straddle', group: 'chain', name: 'ATM straddle', desc: 'The at-the-money call plus put, in rupees', tags: ['chain'], pane: true,
    src: 'Services/AtmStraddle.cs · /api/Straddle', avail: needChain,
    calc: (x) => { const a = chainSeries(x.B, 'straddle'), k = chainSeries(x.B, 'atm'); return { pane: { title: 'ATM straddle ₹ · ' + DATA.chainLabel, fmt: f0 }, lines: [{ a, c: 's1', w: 1.6 }], vals: (i) => [{ k: 'Straddle', v: '₹' + f2(a[i]) + ' (ATM ' + f0(k[i]) + ')', sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'oichg', group: 'chain', name: 'OI change since open', numbers: 'calls and puts', desc: 'Total call and put open interest added since the first capture of the session', tags: ['chain'], pane: true,
    src: 'OptionFlowMath.cs · /api/OptionChain/flow', avail: needChain,
    calc: (x) => { const a = chainSeries(x.B, 'callOiChg'), b = chainSeries(x.B, 'putOiChg'); return { pane: { title: 'OI change since open · ' + DATA.chainLabel, zero: true, fmt: big }, lines: [{ a, c: 's2', w: 1.6, name: 'Calls' }, { a: b, c: 's1', w: 1.6, name: 'Puts' }],
      vals: (i) => [{ k: 'Call OI chg', v: big(a[i]), sw: { c: 's2', kind: 'line' } }, { k: 'Put OI chg', v: big(b[i]), sw: { c: 's1', kind: 'line' } }] }; } },
  { id: 'flowdelta', group: 'chain', name: 'OI × Δ and Vol × Δ', desc: "The chain's open interest since 09:15 and this candle's volume, each weighted by delta: above zero leans to calls (CE), below to puts (PE)", tags: ['chain', 'admin'], pane: true,
    src: 'OptionFlowMath.cs · /api/OptionChain/flow', avail: needFlow,
    calc: (x) => { const a = flowSeries(x.B, 'oiDelta'), b = flowSeries(x.B, 'volumeDelta'); return { pane: { title: 'OI × Δ and Vol × Δ · ' + DATA.chainLabel, zero: true, hist: [{ a: b, c: 'n3' }], fmt: big }, lines: [{ a, c: 's1', w: 1.6, name: 'OI × Δ' }],
      vals: (i) => [{ k: 'OI × Δ', v: big(a[i]), sw: { c: 's1', kind: 'line' } }, { k: 'Vol × Δ', v: big(b[i]), sw: { c: 'n3', kind: 'box' } }] }; } },
  { id: 'flowscore', group: 'chain', name: 'Flow score', numbers: '0–4 a side', desc: 'The four-point sample score per candle: futures volume, fresh money, OI × Δ, Vol × Δ. Calls up, puts down. Not tested as a signal', tags: ['chain', 'admin'], pane: true,
    src: 'OptionFlowMath.cs · /api/OptionChain/flow', avail: needFlow,
    calc: (x) => { const ce = flowSeries(x.B, 'ce'), pe = flowSeries(x.B, 'pe'), net = ce.map((v, i) => (v == null ? null : v - (pe[i] || 0)));
      return { pane: { title: 'Flow score · calls minus puts', zero: true, fixed: [-4, 4], refs: [{ y: 3 }, { y: -3 }], hist: [{ a: net, sign: true }], fmt: f0 },
        vals: (i) => [{ k: 'Flow score', v: ce[i] == null ? '–' : 'CE ' + ce[i] + ' · PE ' + pe[i], sw: { c: 'n3', kind: 'box' } }] }; } },
  { id: 'heatmap', group: 'chain', name: 'OI heatmap behind the price', desc: 'Open interest by strike and minute as a one-hue heatmap under the candles', tags: ['chain'],
    src: 'ChainMetricsReader · /api/OptionChain/heatmap', off: NOT_IN_SAMPLE + 'It needs per-strike OI.' },
  { id: 'buildup', group: 'chain', name: 'Build-up and heaviest strike', desc: 'Long or short build-up class, and the strike with the most activity', tags: ['chain'],
    src: 'Services/OptionChainAnalytics.cs · /api/OptionChain/view', off: NOT_IN_SAMPLE + 'It needs per-strike OI and price change.' },
  { id: 'cfb', group: 'chain', name: 'ChainFlowBuy OI flow %', desc: "The OI flow figure ChainFlowBuy's entry reads", tags: ['chain'],
    src: 'directional/chain_flow_buy.py', off: NOT_IN_SAMPLE + 'Computed in Python only; no endpoint serves it yet.' },
];
const IND_BY_ID = Object.fromEntries(INDICATORS.map((d) => [d.id, d]));

/* ==========================================================================
   Strategies: the day's runs, read from their signals and fills.
   ========================================================================== */
const STRATEGIES: any[] = [
  { id: 'opener', name: 'Opener', code: 'TrendRider', letter: 'O', rule: 'A 5-minute close beyond the 09:15–09:44 range and the day open',
    levels: 'The opening-range box and the day open',
    exits: [['own', "Opener's own rule", 'a close back across the day open'], ['stop', 'Index stop', '0.5 × ADR against the entry'], ['trail', 'Trail', 'arms at 0.5 × ADR, gives back 0.35 × ADR'], ['daystop', "The run's ₹ day stop", '−₹4,000 for the run'], ['time', 'Time', '15:15']] },
  { id: 'breaker', name: 'Breaker', code: 'TrendRiderV2', letter: 'B', rule: "A close beyond yesterday's high or low and the day open",
    levels: "Yesterday's high and low, and the day open",
    exits: [['own', 'Day open', 'a close back across the day open'], ['stop', 'Index stop', '0.5 × ADR against the entry'], ['trail', 'Trail', 'arms at 0.5 × ADR, gives back 0.35 × ADR'], ['daystop', "The run's ₹ day stop", ''], ['time', 'Time', '15:15']] },
  { id: 'guard', name: 'Guard', code: 'TrendRiderV2BE', letter: 'G', rule: 'As Breaker, with a breakeven step',
    levels: "Yesterday's high and low, and the day open",
    exits: [['own', 'Day open', 'a close back across the day open'], ['stop', 'Index stop', '0.5 × ADR against the entry'], ['breakeven', 'Breakeven step', 'back at the entry after 0.25 × ADR in favour'], ['trail', 'Trail', 'arms at 0.5 × ADR, gives back 0.35 × ADR'], ['daystop', "The run's ₹ day stop", ''], ['time', 'Time', '15:15']] },
  { id: 'sniper', name: 'Sniper', code: 'TrendRiderV2OB', letter: 'S', rule: 'As Guard, with the stop at the order block',
    levels: "Yesterday's high and low, the day open, and the order-block stop",
    exits: [['own', 'Day open', 'a close back across the day open'], ['stop', 'Order-block stop', 'the last opposite candle, 0.15–0.5 × ADR away'], ['breakeven', 'Breakeven step', 'back at the entry after 0.25 × ADR in favour'], ['trail', 'Trail', 'arms at 0.5 × ADR, gives back 0.35 × ADR'], ['daystop', "The run's ₹ day stop", ''], ['time', 'Time', '15:15']] },
  { id: 'spark', name: 'Spark', letter: 'K', rule: 'The 09:20–09:30 range ± 0.15 × ADR10, after a narrow day', levels: 'Its 09:20–09:30 range', code: 'Spark', none: 'Its range box is drawn; the entry lines need ADR10 from its signal.' },
  { id: 'ghost', name: 'Ghost V2 (1h)', letter: 'H', rule: 'A close through the tangent line', levels: 'The tangent line and its pivots', code: 'GhostTangentCrossingsV2', none: 'Its tangent and pivots are not drawn yet; buys and exits are.' },
  { id: 'smcbreak', name: 'SMC break', letter: 'M', rule: 'A break of structure after the inducement is taken', levels: 'The broken level and the inducement', code: 'SmcStructureBreak', none: null },
  { id: 'cfb', name: 'ChainFlowBuy', letter: 'C', rule: 'A 5-minute close over EMA9 over EMA21 and the open, plus OI flow, ATM volume, build-up and IV', levels: 'EMA 9 and EMA 21', code: 'ChainFlowBuy', none: null },
  { id: 'all', name: 'All runs today', letter: '', rule: "Every run's buys and exits together", levels: 'Markers only; each carries its strategy letter' },
];
const STRAT_BY_ID: Record<string, any> = Object.fromEntries(STRATEGIES.map((s) => [s.id, s]));
const STRAT_BY_CODE: Record<string, any> = Object.fromEntries(STRATEGIES.filter((s) => s.code).map((s) => [s.code, s]));
/** A run of a strategy the list does not know: listed under its own name, with the trend family's exits as a guess left out. */
function stratOf(code: string, name: string) {
  if (STRAT_BY_CODE[code]) return STRAT_BY_CODE[code];
  const id = 'x-' + code;
  const st = { id, name, code, letter: (name || code || '?')[0].toUpperCase(), rule: 'Its own rules (' + code + ')', levels: 'Buys and exits only', exits: [['own', 'Its own exit', ''], ['daystop', "The run's ₹ day stop", ''], ['time', 'Time', 'the close']] };
  STRATEGIES.splice(STRATEGIES.length - 1, 0, st); STRAT_BY_ID[id] = st; STRAT_BY_CODE[code] = st;
  return st;
}

/** NSE:NIFTY26D2225850PE -> NIFTY 22 Dec 25850 PE; NSE:NIFTY26DEC25800PE -> NIFTY Dec 25800 PE */
function contractName(sym) {
  const w = /^[A-Z]+:([A-Z]+)(\d\d)([1-9OND])(\d\d)(\d+)(CE|PE)$/.exec(sym);
  if (w) return w[1] + ' ' + w[4] + ' ' + MONTHS[('123456789OND'.indexOf(w[3]))] + ' ' + w[5] + ' ' + w[6];
  const m = /^[A-Z]+:([A-Z]+)(\d\d)([A-Z]{3})(\d+)(CE|PE)$/.exec(sym);
  if (m) return m[1] + ' ' + m[3][0] + m[3].slice(1).toLowerCase() + ' ' + m[4] + ' ' + m[5];
  return sym.replace(/^[A-Z]+:/, '');
}
function exitKind(reason) {
  if (/Stop loss hit: P&L/.test(reason)) return 'daystop';
  if (/breakeven stop/.test(reason)) return 'breakeven';
  if (/trail/i.test(reason)) return 'trail';
  if (/15:15|time/i.test(reason)) return 'time';
  if (/stop/i.test(reason)) return 'stop';
  return 'own';
}

/** Every trade of the day: a BUY fill, the signal that asked for it, and its SELL if there is one. */
function buildTrades(): any[] {
  const trades: any[] = [];
  const runs = [...new Set(DATA.orders.map((o) => o.run))].sort((a, b) => a - b);
  for (const run of runs) {
    const fills = DATA.orders.filter((o) => o.run === run).sort((a, b) => a.t - b.t || a.at.localeCompare(b.at));
    const sigs = DATA.signals.filter((s) => s.run === run);
    let open = null;
    for (const f of fills) {
      if (f.side === 'BUY') {
        const sig = sigs.filter((s) => s.type === 'OPEN_GROUP' && s.t <= f.t + 1).pop();
        const tr = (sig && (sig.meta.trend_rider || sig.meta)) || {};
        const m = sig && /(?:NIFTY|BANKNIFTY|SENSEX|spot) ([\d.]+) closed/.exec(sig.meta.reason || '');
        open = { run, strat: stratOf(f.strategy, f.strategyName || f.strategy), symbol: f.symbol, contract: contractName(f.symbol), lots: f.lots, units: f.units,
          entry: { t: f.t, at: f.at, price: f.price }, sig, meta: tr, reason: sig ? sig.meta.reason : '', entrySpot: tr.entry_spot || (m ? Number(m[1]) : null), exit: null, ltp: f.ltp };
        trades.push(open);
      } else if (open) {
        const sig = sigs.filter((s) => s.type === 'CLOSE_GROUP' && s.t <= f.t + 1).pop();
        open.exit = { t: f.t, at: f.at, price: f.price, reason: sig ? sig.meta.reason : '', kind: exitKind(sig ? sig.meta.reason : '') };
        open.pnl = (f.price - open.entry.price) * open.units;
        open = null;
      }
    }
  }
  return trades.sort((a, b) => a.entry.t - b.entry.t || a.run - b.run);
}

/**
 * The index stop of one trade, minute by minute from the entry to the exit:
 * the fixed stop (or the order block), then the entry once breakeven arms,
 * then the trail once that arms. The run's own numbers where the signal
 * carries them; Opener's signal does not, so its rule's (0.5 / 0.5 / 0.35).
 */
function stopPath(tr, s, lastT) {
  const m = tr.meta, ex = m.index_exits || { stop_adr: 0.5, trail_arm_adr: 0.5, trail_giveback_adr: 0.35 };
  const adr = m.adr, e = tr.entrySpot, put = /PE$/.test(tr.symbol), k = put ? 1 : -1;
  if (!adr || !e) return null;
  const stop0 = m.ob_stop != null ? m.ob_stop : e + k * ex.stop_adr * adr;
  const beAt = ex.breakeven_adr ? e - k * ex.breakeven_adr * adr : null, armAt = e - k * ex.trail_arm_adr * adr;
  const t1 = tr.exit ? tr.exit.t : lastT, pts = [];
  let stop = stop0, best = e, be = false, armed = false, beT = null, armT = null;
  for (let i = 0; i < s.t.length; i++) {
    if (s.t[i] < tr.entry.t || s.t[i] > t1) continue;
    const fav = put ? s.l[i] : s.h[i];
    if (put ? fav < best : fav > best) best = fav;
    if (beAt != null && !be && (put ? fav <= beAt : fav >= beAt)) { be = true; beT = s.t[i]; stop = put ? Math.min(stop, e) : Math.max(stop, e); }
    if (!armed && (put ? fav <= armAt : fav >= armAt)) { armed = true; armT = s.t[i]; }
    if (armed) { const tl = best + k * ex.trail_giveback_adr * adr; stop = put ? Math.min(stop, tl) : Math.max(stop, tl); }
    pts.push({ t: s.t[i], y: stop });
  }
  return { pts, stop0, beAt, armAt, beT, armT, best, adr, ex, put, fromRule: !m.index_exits, ob: m.ob_stop != null, t0: tr.entry.t, t1 };
}

export {
  GROUPS, INDICATORS, IND_BY_ID, STRATEGIES, STRAT_BY_ID, TAGS, TIMEFRAMES, aggregate, atr, big, buildTrades, chainAt, contractName, dayLabel, dayOf,
  dayStats, f0, f1, f2, hhmm, modOf, num, profile, rupees, series1m, sgn, sideOf, stopPath, structure, sweeps, tAt,
}
