// @ts-nocheck -- ported as-is from the approved design (plain JS); the page talks to it through the typed WsData / WsHooks / WsController.
/* ==========================================================================
   The page: top bar, values strip, menus, the strategy layer and the scene.
   Ported from the approved design of 16 Dec 2026; mountWorkspace runs it in
   a root element the React page renders, on the data the page loads.
   ========================================================================== */
import {
  GROUPS, INDICATORS, IND_BY_ID, STRATEGIES, STRAT_BY_ID, TAGS, TIMEFRAMES, aggregate, atr, big, buildTrades, chainAt, dayLabel, dayOf,
  dayStats, f0, f1, f2, hhmm, modOf, num, profile, rupees, series1m, sgn, sideOf, stopPath, structure, sweeps, tAt, wsData,
} from './wsLib'
import { createChart } from './wsChart'
import { withOwnNames } from '../../../lib/strategyNames'

export interface WsSymbolOption { key: string; name: string; sub: string; group: string }
export interface WsHooks {
  /** The symbols the menu offers, grouped. */
  symbols: () => WsSymbolOption[]
  onSymbol: (key: string) => void
  /** Load another IST day (yyyy-MM-dd), or today (null). */
  onDay: (day: string | null) => void
  onTf: (tf: number) => void
  initial: { tf: number; strat: string; on?: Record<string, boolean>; params?: Record<string, any> }
  /** Remember the reader's indicator choice. */
  save: (state: { tf: number; strat: string; on: Record<string, boolean>; params: Record<string, any> }) => void
}
export interface WsController {
  setData: (opt?: { fit?: boolean }) => void
  setStatus: (text: string | null) => void
  theme: () => void
  destroy: () => void
}

export function mountWorkspace(root: HTMLElement, hooks: WsHooks): WsController {
const $ = (s: string, el?: any): any => (el || root).querySelector(s);
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
const isPhone = () => window.innerWidth <= 760;
let TRADES: any[] = [];
let RUN_DAY: number | null = null;
const DATA = () => wsData();

const S: any = { tf: hooks.initial.tf, day: null, on: hooks.initial.on || { ema: true, vwap: true, pd: true, stops: true, volume: true }, params: hooks.initial.params || {}, strat: hooks.initial.strat, scene: null, stripOpen: false, menu: null, q: '', symQ: '', filter: 'all' };
if (!hooks.initial.on && !isPhone()) S.on.rsi = true;
let X: any = null, RES: any[] = [], EVENTS: any[] = [], LAYER: any = null, chart: any = null, status: string | null = 'Loading…';
const save = () => hooks.save({ tf: S.tf, strat: S.strat, on: S.on, params: S.params });

const paramsOf = (d) => { const p = {}; for (const q of d.params || []) p[q.k] = (S.params[d.id] && S.params[d.id][q.k]) || q.def; return p; };
const symbol = () => DATA().symbol;
const stratTrades = (id) => TRADES.filter((t) => id === 'all' || t.strat.id === id);
const runDayLabel = () => (RUN_DAY == null ? 'this day' : dayLabel(RUN_DAY * 1440));

/* ---------- compute everything that is switched on ---------- */
function compute() {
  X = null; RES = [];
  if (!DATA()) return;
  const sym = symbol(), S1 = series1m();
  if (!S1) return;
  TRADES = buildTrades(); RUN_DAY = DATA().runDay;
  const stats = dayStats(S1);
  const dayStat = stats.find((d) => d.day === S.day) || stats[stats.length - 1];
  S.day = dayStat.day;
  const B = aggregate(S1, S.tf, dayStat.day), prev = dayStat.prev, row = paramsOf(IND_BY_ID.vp).row;
  X = { B, S: S1, sym, stats, dayStat, prev, smc: structure(B), trades: dayStat.day === RUN_DAY && S.strat ? stratTrades(S.strat) : [],
    prevProfile: B.volLabel && prev ? profile(S1, prev.i0, prev.i1, row) : null, todayProfile: B.volLabel ? profile(S1, dayStat.i0, dayStat.i1, row) : null };
  if (prev && S.tf <= 15) X.sweeps = sweeps(B, S1, dayStat, sweepLevels(prev, X.prevProfile));
  RES = [];
  for (const d of INDICATORS) {
    if (!S.on[d.id] || d.off) continue;
    const why = d.avail ? d.avail(X) : null;
    if (why) { RES.push({ d, why }); continue; }
    const r = d.calc(Object.assign({}, X, { p: paramsOf(d) }));
    r.d = d; RES.push(r);
  }
}
const sweepLevels = (prev, pp) => [['PDH', prev.high]].concat(pp ? [['pVAH', pp.vah], ['pVAL', pp.val]] : [], [['PDL', prev.low]]);

/* ---------- the strategy layer: levels, markers, open spans, stop lines ---------- */
function stratLayer() {
  const st = STRAT_BY_ID[S.strat];
  if (!st) return { note: null };
  const x = X, d = x.dayStat;
  if (DATA().runsWhy) return { note: st.name + ': ' + DATA().runsWhy };
  if (d.day !== RUN_DAY) return { note: st.name + ': runs are loaded for ' + runDayLabel() + '. Pick this day in the day menu to load its runs.' };
  if (x.B.tf >= 1440) return { note: st.name + ': pick an intraday timeframe to see buys and exits.' };
  const L = { levels: [], boxes: [], marks: [], spans: [], paths: [], events: [], note: st.none || null }, t0 = d.t0;
  const open = { y: d.open, label: 'Day open', t0, dash: [2, 3], c: 'n1' };
  if (st.id === 'opener') {
    L.boxes.push({ t0, t1: t0 + 29, y0: d.orLow, y1: d.orHigh, fill: 'boxFill', edge: 'n3', label: 'Opening range' });
    L.levels.push({ y: d.orHigh, label: 'OR high', t0, dash: [6, 3], c: 'n2' }, { y: d.orLow, label: 'OR low', t0, dash: [6, 3], c: 'n2' }, open);
  } else if (st.id === 'breaker' || st.id === 'guard' || st.id === 'sniper') {
    L.levels.push({ y: x.prev.high, label: 'PDH', t0, dash: [8, 4], c: 'n2' }, { y: x.prev.low, label: 'PDL', t0, dash: [8, 4], c: 'n2' }, open);
  } else if (st.id === 'spark') {
    let hi = -Infinity, lo = Infinity;
    for (let i = d.i0; i <= d.i1; i++) { const m = modOf(x.S.t[i]); if (m >= 560 && m < 570) { hi = Math.max(hi, x.S.h[i]); lo = Math.min(lo, x.S.l[i]); } }
    L.boxes.push({ t0: tAt(d.day, 9, 20), t1: tAt(d.day, 9, 29), y0: lo, y1: hi, fill: 'boxFill', edge: 'n3', label: 'Spark range' });
    L.levels.push({ y: hi, label: 'Spark high', t0: tAt(d.day, 9, 20), dash: [6, 3], c: 'n2' }, { y: lo, label: 'Spark low', t0: tAt(d.day, 9, 20), dash: [6, 3], c: 'n2' });
  } else if (st.id === 'all') L.levels.push(open);

  const barOf = (t) => { let k = 0; for (let i = 0; i < x.B.n; i++) if (x.B.t[i] <= t) k = i; return k; };
  const groups = new Map();
  const add = (t, kind, tr) => { const key = kind + ':' + barOf(t); if (!groups.has(key)) groups.set(key, { key, t, kind, evs: [] }); groups.get(key).evs.push({ tr, kind, key, t }); };
  for (const tr of x.trades) { add(tr.entry.t, 'buy', tr); if (tr.exit) add(tr.exit.t, 'exit', tr); }
  const all = st.id === 'all';
  for (const m of groups.values()) {
    const letters = [...new Set(m.evs.map((e) => e.tr.strat.letter))].join('');
    if (m.kind === 'buy') m.label = 'BUY' + (all ? ' ' + letters : m.evs.length > 1 ? ' ×' + m.evs.length : '');
    else m.label = 'EXIT ' + (all ? letters : sgn(m.evs.reduce((s, e) => s + e.tr.pnl, 0), 0));
    L.marks.push(m);
  }
  L.marks.sort((a, b) => a.t - b.t || (a.kind === 'buy' ? -1 : 1));
  for (const m of L.marks) for (const e of m.evs) L.events.push(e);

  if (!all) {
    const seen = new Set();
    for (const tr of x.trades) {
      const key = tr.entry.t + tr.symbol;
      if (seen.has(key)) continue;
      seen.add(key);
      const t1 = tr.exit ? tr.exit.t : d.t1;
      L.spans.push({ t0: tr.entry.t, t1 });
      if (S.on.stops) {
        const sp = stopPath(tr, x.S, d.t1);
        if (sp) {
          L.paths.push({ pts: sp.pts, label: sp.ob && !sp.beT && !sp.armT ? 'Stop (order block)' : 'Stop', c: 'neg' });
          L.levels.push({ y: tr.entrySpot, label: 'Entry', t0: sp.t0, t1, dash: [1, 2], c: 'n2' });
          if (!sp.armT) L.levels.push({ y: sp.armAt, label: 'Trail arms', t0: sp.t0, t1, dash: [1, 3], c: 'n3', quiet: true });
          if (sp.beAt != null && !sp.beT) L.levels.push({ y: sp.beAt, label: 'Breakeven arms', t0: sp.t0, t1, dash: [1, 3], c: 'n3', quiet: true });
        }
      }
      if (S.on.chandelier) {
        const a = atr(x.B, 14), put = /PE$/.test(tr.symbol), pts = [];
        let best = null;
        for (let i = barOf(tr.entry.t); i <= barOf(t1); i++) {
          best = best == null ? x.B.c[i] : put ? Math.min(best, x.B.c[i]) : Math.max(best, x.B.c[i]);
          if (a[i] != null) pts.push({ t: x.B.t[i], y: put ? best + 3 * a[i] : best - 3 * a[i] });
        }
        if (pts.length) L.paths.push({ pts, label: 'Chandelier', c: 'n1', dash: [2, 3] });
      }
    }
  }
  if (!x.trades.length) L.note = st.name + ': no trade on ' + runDayLabel() + '.' + (st.none ? ' ' + st.none : '');
  return L;
}

/* ---------- what the market showed at one minute ---------- */
const dayCache = {};
function contextAt(t) {
  const x = X, s = x.S, d = x.dayStat, prev = d.prev;
  const key = x.sym.key + d.day;
  if (!dayCache[key]) {
    const B5 = aggregate(s, 5, d.day), pp = s.volLabel && prev ? profile(s, prev.i0, prev.i1, 10) : null;
    dayCache[key] = { B5, pp, smc: structure(B5), sweeps: prev ? sweeps(B5, s, d, sweepLevels(prev, pp)) : [] };
  }
  const k = dayCache[key];
  let i = d.i0;
  for (let j = d.i0; j <= d.i1; j++) if (s.t[j] <= t) i = j;
  const spot = s.c[i], c = { spot, t: s.t[i], open: d.open, fromOpen: spot - d.open, pp: k.pp };
  if (t >= d.t0 + 30) c.or = spot > d.orHigh ? 'above' : spot < d.orLow ? 'below' : 'inside';
  c.today = s.volLabel ? profile(s, d.i0, i, 10) : null;
  const levels = [['Day open', d.open]];
  if (prev) levels.push(['PDH', prev.high], ['PDL', prev.low], ['PDC', prev.close]);
  if (c.or) levels.push(['OR high', d.orHigh], ['OR low', d.orLow]);
  if (k.pp) levels.push(['pVAH', k.pp.vah], ['pPOC', k.pp.pocPrice], ['pVAL', k.pp.val]);
  if (c.today) levels.push(["today's POC", c.today.pocPrice]);
  c.nearest = levels.map(([name, y]) => ({ name, y, d: y - spot })).sort((a, b) => Math.abs(a.d) - Math.abs(b.d))[0];
  c.sweeps = k.sweeps.filter((w) => w.end <= t + 1);
  let ev = null;
  for (const e of k.smc.events) if (k.B5.t[e.i1] + 5 <= t + 1) ev = e;
  c.smc = ev ? { e: ev, t: k.B5.t[ev.i1] } : null;
  const ci = chainAt(t);
  if (ci != null) { const h = DATA().chain; c.chain = { pcr: h.pcr[ci], callWall: h.callWall[ci], putWall: h.putWall[ci], maxPain: h.maxPain[ci], iv: h.iv[ci], straddle: h.straddle[ci], atm: h.atm[ci] }; }
  return c;
}
/** High and low of the index in the n minutes after t (n = Infinity: to the end of the sample). */
function after(t, n) {
  const s = X.S, d = X.dayStat, r = { hi: -Infinity, lo: Infinity, hiT: null, loT: null };
  for (let i = d.i0; i <= d.i1; i++) {
    if (s.t[i] <= t || s.t[i] > t + n) continue;
    if (s.h[i] > r.hi) { r.hi = s.h[i]; r.hiT = s.t[i]; }
    if (s.l[i] < r.lo) { r.lo = s.l[i]; r.loT = s.t[i]; }
  }
  return isFinite(r.hi) ? r : null;
}

/* ---------- the scene panel ---------- */
const row = (k, v, small) => '<tr><th>' + k + '</th><td>' + v + (small ? '<small>' + small + '</small>' : '') + '</td></tr>';
const dd = (k, v, small) => '<dt>' + k + '</dt><dd>' + v + (small ? '<small>' + small + '</small>' : '') + '</dd>';
const sideWord = (side, lo, hi) => (side === 'inside' ? 'inside' : side) + ' (' + f0(lo) + '–' + f0(hi) + ')';

function sceneHTML(i) {
  const ev = EVENTS[i], tr = ev.tr, st = tr.strat, buy = ev.kind === 'buy', t = ev.t, at = buy ? tr.entry.at : tr.exit.at;
  const cx = contextAt(t), d = X.dayStat, sp = stopPath(tr, X.S, d.t1), put = /PE$/.test(tr.symbol), m = tr.meta, endT = hhmm(d.t1);
  const sibs = EVENTS.map((e, k) => ({ e, k })).filter((q) => q.e.key === ev.key);
  let h = '<div class="scene__grip"></div><div class="scene__head">'
    + '<button class="icon-btn" data-scene="prev" aria-label="Previous event" title="Previous event"' + (i === 0 ? ' disabled' : '') + '>‹</button>'
    + '<div class="scene__title"><b>' + esc(st.name) + ' · run ' + tr.run + '</b><span>' + (buy ? '▲ BUY' : '✕ EXIT') + ' · ' + at + ' · event ' + (i + 1) + ' of ' + EVENTS.length + '</span></div>'
    + '<button class="icon-btn" data-scene="next" aria-label="Next event" title="Next event"' + (i === EVENTS.length - 1 ? ' disabled' : '') + '>›</button>'
    + '<button class="icon-btn" data-scene="close" aria-label="Close the scene" title="Close">✕</button></div><div class="scene__body">';
  if (sibs.length > 1) h += '<div class="tabs" role="group" aria-label="Runs on this candle">' + sibs.map((q) => '<button data-go="' + q.k + '" aria-pressed="' + (q.k === i) + '">' + esc(q.e.tr.strat.name) + ' · run ' + q.e.tr.run + ' · ' + q.e.tr.lots + (q.e.tr.lots === 1 ? ' lot' : ' lots') + '</button>').join('') + '</div>';

  // what
  const closed = !!tr.exit, cls = closed ? (tr.pnl > 0 ? 'up' : tr.pnl < 0 ? 'down' : '') : '';
  h += '<div class="what"><div class="what__line">' + (buy ? '▲ Bought ' : '✕ Sold ') + esc(tr.contract) + '</div>'
    + '<div class="what__pnl ' + cls + '">' + (closed ? (tr.pnl > 0 ? '▲ ' : tr.pnl < 0 ? '▼ ' : '') + rupees(tr.pnl) + '<small>(' + f2(tr.exit.price) + ' − ' + f2(tr.entry.price) + ') × ' + tr.units + ' units</small>' : openPnl(tr)) + '</div>'
    + '<dl class="grid">' + dd('Time', at + ' IST') + dd('Price', '₹' + f2(buy ? tr.entry.price : tr.exit.price))
    + dd('Size', tr.lots + (tr.lots === 1 ? ' lot' : ' lots') + ' · ' + tr.units + ' units')
    + dd('View', put ? 'Put bought' : 'Call bought', put ? 'gains when NIFTY falls' : 'gains when NIFTY rises')
    + (buy ? (closed ? dd('Exit', tr.exit.at + ' at ₹' + f2(tr.exit.price)) : dd('Exit', 'none by ' + endT, DATA().today ? 'still open' : 'the candles end there')) : dd('Entry', tr.entry.at + ' at ₹' + f2(tr.entry.price), 'held ' + (tr.exit.t - tr.entry.t) + ' min'))
    + '</dl></div>';

  if (buy) {
    h += '<h3>Why, in ' + esc(st.name) + '’s words</h3><p class="say">' + esc(withOwnNames(tr.reason ?? '')) + '</p><dl class="grid">';
    if (m.or_high != null) h += dd('Opening range', f2(m.or_low) + ' – ' + f2(m.or_high), '09:15–09:44');
    if (m.prev_high != null) h += dd("Yesterday's high / low", f2(m.prev_high) + ' / ' + f2(m.prev_low));
    h += dd('Day open', f2(m.day_open), 'gap ' + sgn(m.gap_pct) + '%') + dd('Entry spot', f2(tr.entrySpot), 'the 5-minute close that triggered it')
      + dd('ADR', f2(m.adr), "yesterday's range " + num(m.prev_range_adr, 2) + ' × ADR · today so far ' + num(m.range_adr, 2) + ' ×');
    if (sp) {
      h += dd(sp.ob ? 'Stop at the order block' : 'Index stop', f2(sp.stop0), f1(Math.abs(sp.stop0 - tr.entrySpot)) + ' pts from the entry' + (sp.ob ? '' : ' (' + sp.ex.stop_adr + ' × ADR)') + (sp.fromRule ? ' · from the rule; the signal does not carry it' : ''));
      if (sp.beAt != null) h += dd('Breakeven arms at', f2(sp.beAt), sp.ex.breakeven_adr + ' × ADR in favour, then the stop is the entry');
      h += dd('Trail arms at', f2(sp.armAt), sp.ex.trail_arm_adr + ' × ADR in favour, then gives back ' + f1(sp.ex.trail_giveback_adr * sp.adr) + ' pts');
    }
    h += dd('Entry of the day', '#' + m.entry_of_day) + dd('Day rules', m.day_filters === false ? 'off' : 'on', m.ruled_out ? 'they would have skipped it: ' + esc(m.ruled_out.replace(/_/g, ' ')) : '') + '</dl>';
  } else {
    h += '<h3>Why it exited, in the run’s words</h3><p class="say">' + esc(withOwnNames(tr.exit.reason ?? '')) + '</p>';
  }

  // how it ended
  h += '<h3>How it ended</h3>';
  if (buy && !closed) {
    h += '<p class="muted" style="margin:0">Still open at ' + endT + '.' + (sp ? ' The index stop is at <b style="color:var(--text)">' + f2(sp.pts[sp.pts.length - 1].y) + '</b>' + (sp.armT ? ' (trail armed at ' + hhmm(sp.armT) + ')' : sp.beT ? ' (breakeven armed at ' + hhmm(sp.beT) + ')' : '') + '.' : '') + '</p>';
  } else if (buy) {
    const hit = st.exits.find((e) => e[0] === tr.exit.kind);
    h += '<p style="margin:0">' + esc(hit ? hit[1] : 'Exit') + ' at ' + tr.exit.at + ', ₹' + f2(tr.exit.price) + ': <b class="' + cls + '">' + rupees(tr.pnl) + '</b>.</p><button class="linkbtn" data-go="' + EVENTS.findIndex((e) => e.tr === tr && e.kind === 'exit') + '">See the exit ›</button>';
  } else {
    h += '<ul class="rules">' + st.exits.map((e) => { const on = e[0] === tr.exit.kind; return '<li class="' + (on ? 'is-hit' : '') + '"><span>' + (on ? '●' : '○') + '</span><b>' + esc(e[1]) + (on ? ' — this one' : '') + '</b>' + (e[2] ? '<small>' + esc(e[2]) + '</small>' : '') + '</li>'; }).join('') + '</ul>';
    const move = put ? tr.entrySpot - cx.spot : cx.spot - tr.entrySpot, a30 = after(t, 30), aEnd = after(t, Infinity);
    h += '<table class="rows" style="margin-top:8px">' + row('NIFTY at the exit', f2(cx.spot), f1(Math.abs(move)) + ' pts ' + (move >= 0 ? 'in favour of' : 'against') + ' the ' + (put ? 'put' : 'call') + ' since the entry (' + f2(tr.entrySpot) + ')');
    if (sp) {
      const stopNow = sp.pts[sp.pts.length - 1].y;
      h += row('Index stop then', f2(stopNow), tr.exit.kind === 'breakeven' ? 'the entry: breakeven armed at ' + hhmm(sp.beT) + ' when NIFTY reached ' + f2(sp.beAt) : f1(Math.abs(stopNow - cx.spot)) + ' pts away, not reached');
      h += row('Trail', sp.armT ? 'armed at ' + hhmm(sp.armT) : 'not armed', sp.armT ? '' : 'needed NIFTY at ' + f2(sp.armAt));
    }
    if (a30) h += row('Next 30 minutes', 'high ' + f2(a30.hi) + ' · low ' + f2(a30.lo));
    if (aEnd) h += row('To ' + endT, 'high ' + f2(aEnd.hi) + ' at ' + hhmm(aEnd.hiT) + ' · low ' + f2(aEnd.lo) + ' at ' + hhmm(aEnd.loT));
    h += '</table>';
  }

  // the market at that moment
  h += '<h3>The market at ' + hhmm(t) + '</h3><table class="rows">'
    + row('NIFTY', f2(cx.spot), sgn(cx.fromOpen) + ' from the open (' + sgn((cx.fromOpen / cx.open) * 100) + '%)')
    + row('Opening range', cx.or ? (cx.or === 'inside' ? 'inside it' : cx.or + ' it, ' + f1(Math.abs(cx.spot - (cx.or === 'above' ? d.orHigh : d.orLow))) + ' pts ' + (cx.or === 'above' ? 'over the high' : 'under the low')) : 'still forming', f2(d.orLow) + ' – ' + f2(d.orHigh));
  if (cx.pp) h += row("Yesterday's value", sideWord(sideOf(cx.spot, cx.pp), cx.pp.val, cx.pp.vah), 'POC ' + f0(cx.pp.pocPrice) + ' · futures volume on index prices');
  if (cx.today) h += row("Today's value so far", sideWord(sideOf(cx.spot, cx.today), cx.today.val, cx.today.vah), 'POC ' + f0(cx.today.pocPrice));
  h += row('Nearest level', esc(cx.nearest.name) + ' ' + f2(cx.nearest.y), f1(Math.abs(cx.nearest.d)) + ' pts ' + (cx.nearest.d >= 0 ? 'above' : 'below') + ' the price');
  h += row('Sweeps before this', cx.sweeps.length ? cx.sweeps.slice(-2).map((w) => w.level + ' ' + (w.dir === 'up' ? '▲' : '▼') + ' at ' + hhmm(w.t0) + ' (' + f1(w.past) + ' pts past)').join('<br>') : 'none yet today', '5-minute candles');
  h += row('Structure', cx.smc ? cx.smc.e.type + ' ' + (cx.smc.e.dir === 1 ? '▲ up' : '▼ down') + ' at ' + hhmm(cx.smc.t) + ' (' + f2(cx.smc.e.y) + ')' : 'no break yet today', '5-minute candles · 3-candle swings, simplified');
  if (cx.chain) {
    const c = cx.chain;
    h += row('PCR', num(c.pcr, 2) + ' by OI · ' + num(c.pcrVol, 2) + ' by volume')
      + row('Walls', 'Call ' + f0(c.callWall) + ' · Put ' + f0(c.putWall), 'OI ' + big(c.callWallOi) + ' · ' + big(c.putWallOi))
      + row('Max pain', f0(c.maxPain), sgn(c.maxPain - cx.spot, 0) + ' pts from the price')
      + row('ATM IV · straddle', num(c.iv, 2) + '% · ₹' + f2(c.straddle), 'ATM ' + f0(c.atm) + ' · ' + esc(DATA().chainLabel));
  }
  const fl = flowAt(t);
  if (fl) h += row('Flow score', 'CE ' + fl.ce + ' · PE ' + fl.pe, 'the candle at ' + hhmm(fl.t) + ' · a sample score, not tested');
  h += '</table><p class="foot">Paper trading. P&amp;L is (exit − entry) × units, with no charges. Index levels are replayed from the 1-minute candles.</p></div>';
  return h;
}
/** An open trade's P&L at the last price the run saw (the run view's mark). */
function openPnl(tr) {
  if (tr.ltp == null) return 'Open<small>no price yet after the entry</small>';
  const p = (tr.ltp - tr.entry.price) * tr.units;
  return '<span class="' + (p > 0 ? 'up' : p < 0 ? 'down' : '') + '">' + (p > 0 ? '▲ ' : p < 0 ? '▼ ' : '') + rupees(p) + '</span><small>open · (' + f2(tr.ltp) + ' − ' + f2(tr.entry.price) + ') × ' + tr.units + ' units, at the last price</small>';
}
/** The flow score of the candle holding minute t, in the chart's timeframe. */
function flowAt(t) {
  const f = DATA().flow;
  if (!f) return null;
  let best = null;
  for (const [k, r] of f.byT) if (k <= t && (!best || k > best.t)) best = { t: k, ce: r.ce, pe: r.pe };
  return best && t - best.t < f.tf ? best : null;
}
function sizeStage() {
  const ph = isPhone(), panes = ph && S.scene != null ? 0 : RES.filter((r) => r.pane && !r.why).length;
  $('#stage').style.minHeight = (ph ? (S.scene != null ? 150 : 250) : 320) + panes * (ph ? 76 : 104) + 22 + 'px';
}
function renderScene() {
  const el = $('#scene');
  if (S.scene == null || !EVENTS[S.scene]) { S.scene = null; el.hidden = true; root.classList.remove('scene-open'); chart.mark(null); sizeStage(); return; }
  el.hidden = false; root.classList.add('scene-open'); sizeStage();
  el.innerHTML = sceneHTML(S.scene);
  el.scrollTop = 0;
  chart.mark(EVENTS[S.scene].key);
}
function openScene(i) { S.scene = i; update({ keepScene: true }); requestAnimationFrame(() => chart.select(EVENTS[i].t)); }

/* ---------- top bar and values strip ---------- */
function stratSummary(id) {
  const ts = stratTrades(id);
  if (!ts.length) return 'no run on ' + runDayLabel();
  const closed = ts.filter((t) => t.exit), open = ts.length - closed.length;
  return [ts.length + (ts.length === 1 ? ' trade' : ' trades'), closed.length ? rupees(closed.reduce((s, t) => s + t.pnl, 0)) : null, open ? open + ' open' : null].filter(Boolean).join(' · ');
}
function renderTop() {
  const sym = symbol(), on = INDICATORS.filter((d) => S.on[d.id] && !d.off).length, st = STRAT_BY_ID[S.strat];
  $('#btn-sym').innerHTML = '<b>' + esc(sym.name) + '</b><span class="pick__sub">' + esc(sym.sub) + '</span><i>▾</i>';
  $('#tf').innerHTML = TIMEFRAMES.map((t) => '<button class="seg__btn" data-tf="' + t.m + '" aria-pressed="' + (S.tf === t.m) + '">' + t.k + '</button>').join('');
  $('#btn-day').innerHTML = '<b>' + dayLabel(X.dayStat.t0) + '</b><span class="pick__sub">' + (DATA().today && X.dayStat.day === RUN_DAY ? 'live · to ' + hhmm(X.dayStat.t1) : 'to ' + hhmm(X.dayStat.t1)) + '</span><i>▾</i>';
  $('#btn-ind').innerHTML = '<b>Indicators</b>' + (on ? '<span class="count">' + on + '</span>' : '') + '<i>▾</i>';
  $('#btn-strat').innerHTML = '<span>Strategy</span><b>' + (st ? esc(st.name) : 'None') + '</b><i>▾</i>';
  $('#btn-strat').classList.toggle('is-on', !!st);
}
const swatch = (sw) => (sw ? '<i class="sw sw--' + sw.kind + '" style="' + (sw.kind === 'line' || sw.kind === 'dash' ? 'border-top-color:var(--' + cssVar(sw.c) + ')' : sw.kind === 'dot' ? 'background:var(--' + cssVar(sw.c) + ')' : '') + '"></i>' : '');
const cssVar = (c) => ({ s1: 's1', s2: 's2', s3: 's3', pos: 'pos', neg: 'neg', n1: 'text', n2: 'text-2', n3: 'text-3' }[c] || 'text-3');
function renderStrip() {
  const B = X.B, i = chart.idx(), d = X.dayStat, pinned = chart.C.hover != null || chart.C.sel != null;
  const chg = i > 0 ? B.c[i] - B.c[i - 1] : B.c[i] - B.o[i], base = dayOf(B.t[i]) === d.day && X.prev ? X.prev.close : null, tfk = TIMEFRAMES.find((t) => t.m === S.tf).k;
  const kv = (k, v, cls) => '<span class="kv"><span>' + k + '</span><b' + (cls ? ' class="' + cls + '"' : '') + '>' + v + '</b></span>';
  const ud = (v) => (v > 0 ? 'up' : v < 0 ? 'down' : ''), arrow = (v) => (v > 0 ? '▲ ' : v < 0 ? '▼ ' : '');
  let h = '<div class="vals__ohlc"><span class="vals__when">' + esc(X.sym.name) + ' · ' + tfk + '<small>' + dayLabel(B.t[i]) + (S.tf >= 1440 ? '' : ' ' + hhmm(B.t[i])) + (pinned ? '' : ' · latest') + '</small></span>'
    + kv('O', f2(B.o[i])) + kv('H', f2(B.h[i])) + kv('L', f2(B.l[i])) + kv('C', f2(B.c[i]))
    + kv('Chg', arrow(chg) + sgn(chg), ud(chg))
    + (base != null ? kv('Day', arrow(B.c[i] - base) + sgn(B.c[i] - base) + ' (' + sgn(((B.c[i] - base) / base) * 100) + '%)', ud(B.c[i] - base)) : '')
    + (B.volLabel ? kv('Vol', big(B.v[i]) + (DATA().vol ? ' <span class="muted" style="font-weight:400">' + esc(B.volLabel) + '</span>' : '')) : kv('Vol', '<span class="muted" style="font-weight:400">none (index)</span>')) + '</div>';
  let chips = '';
  const st = STRAT_BY_ID[S.strat];
  if (st) chips += '<button class="chip chip--strat" data-open="strat"><span>' + esc(st.name) + '</span><b>' + (X.trades.length ? stratSummary(st.id) : X.dayStat.day === RUN_DAY ? 'no trade this day' : 'not on this day') + '</b></button>';
  let caption = '';
  for (const r of RES) {
    if (r.why) { chips += '<button class="chip chip--off" data-open="ind" title="' + esc(r.why) + '"><span>' + esc(r.d.name) + '</span><b>not here</b></button>'; continue; }
    if (r.caption) caption = r.caption;
    for (const v of r.vals(i)) chips += '<button class="chip" data-open="ind">' + swatch(v.sw) + '<span>' + esc(v.k) + '</span><b>' + v.v + '</b></button>';
  }
  if (chips) h += '<div class="vals__chips">' + chips + '<button class="chip chip--more" data-open="strip" aria-expanded="' + S.stripOpen + '">' + (S.stripOpen ? 'Less ▴' : 'All values ▾') + '</button></div>';
  if (caption) h += '<p class="vals__caption">' + esc(caption) + '</p>';
  const el = $('#vals');
  el.classList.toggle('is-open', S.stripOpen);
  el.innerHTML = h;
}

/* ---------- menus ---------- */
function indRow(d) {
  const why = d.off || (d.avail ? d.avail(X) : null), on = !!S.on[d.id] && !d.off, tags = (d.tags || []).map((t) => '<span class="tag tag--' + t + '">' + TAGS[t] + '</span>').join('');
  const params = (d.params || []).map((q) => {
    const v = paramsOf(d)[q.k];
    return q.opts ? '<select class="ind__param" data-param="' + d.id + ':' + q.k + '" aria-label="' + esc(d.name + ' ' + q.label) + '"' + (d.off ? ' disabled' : '') + '>' + q.opts.map((o) => '<option' + (o === v ? ' selected' : '') + '>' + o + '</option>').join('') + '</select>'
      : '<input class="ind__param" type="number" inputmode="numeric" min="' + q.min + '" max="' + q.max + '" value="' + v + '" data-param="' + d.id + ':' + q.k + '" aria-label="' + esc(d.name + ' ' + q.label) + '">';
  }).join('');
  return '<div class="ind' + (d.off ? ' is-off' : '') + '"><div class="ind__main"><label class="ind__sw"><input type="checkbox" data-ind="' + d.id + '"' + (on ? ' checked' : '') + (d.off ? ' disabled' : '') + '>'
    + '<span class="ind__name">' + esc(d.name) + '</span>' + (d.numbers ? '<span class="ind__num">' + esc(d.numbers) + '</span>' : '') + '</label>' + params + '</div>'
    + '<div class="ind__desc">' + esc(d.desc) + '</div>' + (tags ? '<div class="ind__tags">' + tags + '</div>' : '')
    + (why ? '<div class="ind__why">' + (d.off ? '' : 'Not on this chart: ') + esc(why) + '</div>' : '') + '</div>';
}
function indList() {
  const q = S.q.trim().toLowerCase();
  let h = '', n = 0;
  for (const grp of GROUPS) {
    const rows = INDICATORS.filter((d) => d.group === grp.id && (!q || (d.name + ' ' + d.desc + ' ' + (d.numbers || '')).toLowerCase().includes(q))
      && (S.filter === 'all' || (S.filter === 'on' ? S.on[d.id] && !d.off : !d.off && !(d.avail && d.avail(X)))));
    if (!rows.length) continue;
    n += rows.length;
    h += '<div class="group">' + esc(grp.name) + '</div>' + rows.map(indRow).join('');
  }
  return h || '<p class="muted" style="padding:16px 12px;margin:0">Nothing matches.</p>';
}
function menuHTML(name) {
  const head = (title, extra) => '<div class="pop__grip"></div><div class="pop__head"><b>' + title + '</b>' + (extra || '') + '<button class="icon-btn" data-close aria-label="Close">✕</button></div>';
  if (name === 'ind') {
    const on = INDICATORS.filter((d) => S.on[d.id] && !d.off).length, can = INDICATORS.filter((d) => !d.off && !(d.avail && d.avail(X))).length;
    return head('Indicators', '<button class="linkbtn" style="margin:0;min-height:30px;padding:3px 10px" data-clear>Clear all</button>')
      + '<input class="pop__search" type="search" placeholder="Search ' + INDICATORS.length + ' indicators" value="' + esc(S.q) + '" aria-label="Search indicators">'
      + '<div class="pop__filters">' + [['all', 'All ' + INDICATORS.length], ['on', 'On ' + on], ['can', 'Can draw here ' + can]].map(([k, t]) => '<button data-filter="' + k + '" aria-pressed="' + (S.filter === k) + '">' + t + '</button>').join('') + '</div>'
      + '<div class="pop__list" id="ind-list">' + indList() + '</div>'
      + '<p class="pop__foot">Every indicator we have is listed. A greyed one says under it why it cannot draw on this chart. The choice is remembered in this browser.</p>';
  }
  if (name === 'sym') {
    return head('Symbol') + '<input class="pop__search" type="search" data-symq placeholder="Search, or type any symbol (NSE:RELIANCE-EQ)" value="' + esc(S.symQ) + '" aria-label="Search symbols"><div class="pop__list" id="sym-list">' + symList() + '</div>'
      + '<p class="pop__foot">Indices and the near-month future first, then the market pulse and your watchlist. Any symbol the desk has candles for opens: type it and press Enter.</p>';
  }
  if (name === 'day') {
    const cur = X ? X.dayStat.day : null, iso = (day) => new Date(day * 86400000).toISOString().slice(0, 10);
    return head('Day') + '<div class="pop__list"><button class="opt" data-loadday="" aria-pressed="' + !!(DATA() && DATA().today && cur === RUN_DAY) + '"><span class="opt__name">Today<small>Live: the candles, the chain and the runs move as they come</small></span></button>'
      + (X ? X.stats.slice().reverse().map((d) => '<button class="opt" data-loadday="' + iso(d.day) + '" aria-pressed="' + (d.day === cur && !(DATA().today && d.day === RUN_DAY)) + '"><span class="opt__name">' + dayLabel(d.t0) + ' ' + new Date(d.day * 86400000).getUTCFullYear() + '<small>09:15 to ' + hhmm(d.t1) + (d.day === RUN_DAY ? ' · runs and chain loaded' : '') + '</small></span></button>').join('') : '')
      + '<div class="pop__date"><label>Another day <input type="date" data-pickday max="' + new Date().toISOString().slice(0, 10) + '"></label></div>'
      + '</div><p class="pop__foot">Picking a day loads its candles, the nine days before it, its option chain and its runs.</p>';
  }
  let h = head('Strategy') + '<div class="pop__list"><button class="opt" data-strat="" aria-pressed="' + !S.strat + '"><span class="opt__letter">–</span><span class="opt__name">None<small>Just the chart and its indicators</small></span></button>';
  for (const s of STRATEGIES) h += '<button class="opt" data-strat="' + s.id + '" aria-pressed="' + (s.id === S.strat) + '"><span class="opt__letter">' + (s.letter || '∗') + '</span><span class="opt__name">' + esc(s.name) + '<small>' + esc(s.rule) + '</small></span><span class="opt__side">' + stratSummary(s.id).split(' · ').join('<br>') + '</span></button>';
  return h + '</div><p class="pop__foot">Picking one draws its levels, ▲ buys and ✕ exits. Tap a marker for the scene. Runs of ' + runDayLabel() + ' on ' + esc(symbol() ? symbol().name : '') + ', paper trading.</p>';
}
function symList() {
  const q = S.symQ.trim().toUpperCase(), cur = DATA() ? DATA().symbol.key : null;
  let h = '', g = null, n = 0;
  for (const s of hooks.symbols()) {
    if (q && !(s.key + ' ' + s.name).toUpperCase().includes(q)) continue;
    if (s.group !== g) { g = s.group; h += '<div class="group">' + esc(g) + '</div>'; }
    h += '<button class="opt" data-sym="' + esc(s.key) + '" aria-pressed="' + (s.key === cur) + '"><span class="opt__name">' + esc(s.name) + '<small>' + esc(s.sub) + '</small></span><span class="opt__side mono">' + esc(s.key) + '</span></button>';
    n++;
  }
  if (q && /^[A-Z]+:[A-Z0-9&_-]+$/.test(q)) h += '<button class="opt" data-sym="' + esc(q) + '"><span class="opt__name">Open ' + esc(q) + '<small>Any symbol the desk has candles for</small></span></button>';
  else if (!n) h += '<p class="muted" style="padding:16px 12px;margin:0">Nothing matches. Type a full symbol, such as NSE:RELIANCE-EQ.</p>';
  return h;
}
function openMenu(name) {
  const pop = $('#pop'), btn = $('#btn-' + name);
  S.menu = name;
  pop.className = 'pop' + (name === 'ind' ? '' : name === 'strat' || name === 'sym' ? '' : ' pop--narrow');
  pop.setAttribute('aria-label', name);
  pop.innerHTML = menuHTML(name);
  pop.hidden = false; $('#scrim').hidden = false;
  pop.style.cssText = '';
  if (!isPhone()) {
    const r = btn.getBoundingClientRect(), w = pop.offsetWidth;
    pop.style.left = Math.max(8, Math.min(r.left, window.innerWidth - w - 8)) + 'px';
    pop.style.top = r.bottom + 6 + 'px';
    pop.style.maxHeight = Math.max(260, window.innerHeight - r.bottom - 18) + 'px';
  }
}
function closeMenu() { S.menu = null; $('#pop').hidden = true; $('#scrim').hidden = true; }

/* ---------- putting it together ---------- */
function update(opt?: any) {
  opt = opt || {};
  compute();
  const empty = $('#empty');
  if (!X) {
    S.scene = null; LAYER = null; EVENTS = [];
    empty.hidden = false; empty.textContent = status || 'No candles for this symbol and day.';
    $('#note').hidden = true; $('#vals').innerHTML = ''; renderTopEmpty();
    chart.set({ B: { t: [], o: [], h: [], l: [], c: [], v: [], n: 0, tf: S.tf }, overlays: [], panes: [], strat: null });
    return;
  }
  empty.hidden = !status; empty.textContent = status || '';
  LAYER = stratLayer();
  EVENTS = LAYER.events || [];
  // On a phone the scene sheet takes over half the screen: the panes step aside while it is open.
  const panes = isPhone() && S.scene != null ? [] : RES.filter((r) => r.pane && !r.why);
  sizeStage();
  const follow = !opt.fit && chart.C.B && chart.C.B.n && chart.C.view.end >= chart.C.B.n - 1 && chart.C.sel == null;
  chart.set({ B: X.B, overlays: RES.filter((r) => !r.pane && !r.why), panes, strat: LAYER.marks ? LAYER : null });
  if (opt.fit) { if (S.tf >= 1440) chart.fit(X.B.t[0], X.B.t[X.B.n - 1]); else chart.fit(X.dayStat.t0, X.dayStat.t1); }
  else if (follow) chart.follow();
  const note = $('#note');
  note.hidden = !LAYER.note; note.textContent = LAYER.note || '';
  renderTop(); renderStrip();
  if (opt.keepScene && S.scene != null && EVENTS[S.scene]) renderScene(); else { S.scene = null; renderScene(); }
}
function renderTopEmpty() {
  const sym = DATA() ? DATA().symbol : null;
  $('#btn-sym').innerHTML = '<b>' + esc(sym ? sym.name : 'Symbol') + '</b><i>▾</i>';
  $('#tf').innerHTML = TIMEFRAMES.map((t) => '<button class="seg__btn" data-tf="' + t.m + '" aria-pressed="' + (S.tf === t.m) + '">' + t.k + '</button>').join('');
  $('#btn-day').innerHTML = '<b>Day</b><i>▾</i>';
  $('#btn-ind').innerHTML = '<b>Indicators</b><i>▾</i>';
  $('#btn-strat').innerHTML = '<span>Strategy</span><b>' + esc(STRAT_BY_ID[S.strat] ? STRAT_BY_ID[S.strat].name : 'None') + '</b><i>▾</i>';
}
const cleanups: Array<() => void> = [];
const on = (el: any, ev: string, fn: any, o?: any) => { el.addEventListener(ev, fn, o); cleanups.push(() => el.removeEventListener(ev, fn, o)); };

function init() {
  chart = createChart($('#stage'), {
    onIndex: () => { if (X) renderStrip(); },
    onMark: (m) => openScene(EVENTS.indexOf(m.evs[0])),
  });
  cleanups.push(() => chart.destroy());
  renderTopEmpty();
  update({ fit: true });

  on($('#top'), 'click', (e) => {
    const tf = e.target.closest('[data-tf]');
    if (tf) { S.tf = Number(tf.dataset.tf); save(); hooks.onTf(S.tf); update({ fit: true }); return; }
    const b = e.target.closest('.pick');
    if (b && (X || b.id === 'btn-sym' || b.id === 'btn-day')) openMenu(b.id.slice(4));
  });
  on($('#scrim'), 'click', closeMenu);
  on(document, 'keydown', (e) => { if (e.key === 'Escape') { if (S.menu) closeMenu(); else if (S.scene != null) { S.scene = null; update({}); } } });
  const pop = $('#pop');
  on(pop, 'click', (e) => {
    const t = e.target;
    if (t.closest('[data-close]')) return closeMenu();
    if (t.closest('[data-clear]')) { S.on = {}; save(); update({}); pop.innerHTML = menuHTML('ind'); return; }
    const f = t.closest('[data-filter]');
    if (f) { S.filter = f.dataset.filter; pop.innerHTML = menuHTML('ind'); return; }
    const o = t.closest('.opt');
    if (!o || o.disabled) return;
    if (o.dataset.sym) { closeMenu(); S.symQ = ''; S.scene = null; hooks.onSymbol(o.dataset.sym); return; }
    if (o.dataset.loadday != null) { closeMenu(); S.scene = null; S.day = o.dataset.loadday ? dayOf(Date.parse(o.dataset.loadday) / 60000) : null; hooks.onDay(o.dataset.loadday || null); return; }
    if (o.dataset.strat != null) { S.strat = o.dataset.strat; save(); }
    closeMenu(); update({ fit: true });
  });
  on(pop, 'change', (e) => {
    const t = e.target;
    if (t.dataset.pickday != null) { if (t.value) { closeMenu(); S.scene = null; S.day = dayOf(Date.parse(t.value) / 60000); hooks.onDay(t.value); } return; }
    if (t.dataset.ind) S.on[t.dataset.ind] = t.checked;
    else if (t.dataset.param) {
      const [id, k] = t.dataset.param.split(':'), q = IND_BY_ID[id].params.find((p) => p.k === k);
      const v = q.opts ? Number(t.value) : Math.max(q.min, Math.min(q.max, Math.round(Number(t.value)) || q.def));
      (S.params[id] = S.params[id] || {})[k] = v; S.on[id] = true;
    } else return;
    save();
    update({ keepScene: true });
    const list = $('#ind-list'), top = list.scrollTop;
    pop.innerHTML = menuHTML('ind'); $('#ind-list').scrollTop = top;
  });
  on(pop, 'input', (e) => {
    if (e.target.type !== 'search') return;
    if (S.menu === 'ind') { S.q = e.target.value; $('#ind-list').innerHTML = indList(); }
    else if (S.menu === 'sym') { S.symQ = e.target.value; $('#sym-list').innerHTML = symList(); }
  });
  on(pop, 'keydown', (e) => {
    if (e.key !== 'Enter' || S.menu !== 'sym' || e.target.type !== 'search') return;
    const first = $('#sym-list .opt');
    if (first) first.click();
  });
  on($('#vals'), 'click', (e) => {
    const b = e.target.closest('[data-open]');
    if (!b) return;
    if (b.dataset.open === 'strip') { S.stripOpen = !S.stripOpen; renderStrip(); } else openMenu(b.dataset.open);
  });
  on($('#tools'), 'click', (e) => {
    const a = e.target.closest('[data-act]');
    if (!a || !X) return;
    const act = a.dataset.act;
    if (act === 'prev') chart.step(-1); else if (act === 'next') chart.step(1);
    else if (act === 'in') chart.zoom(1 / 1.35); else if (act === 'out') chart.zoom(1.35);
    else if (act === 'fit') chart.fit(X.dayStat.t0, X.dayStat.t1); else chart.latest();
  });
  on($('#scene'), 'click', (e) => {
    const b = e.target.closest('[data-scene]'), go = e.target.closest('[data-go]');
    if (go) return openScene(Number(go.dataset.go));
    if (!b) return;
    if (b.dataset.scene === 'close') { S.scene = null; update({}); chart.C.sel = null; chart.redraw(); renderStrip(); }
    else openScene(Math.max(0, Math.min(EVENTS.length - 1, S.scene + (b.dataset.scene === 'next' ? 1 : -1))));
  });
  let wide = !isPhone();
  on(window, 'resize', () => { if (wide !== !isPhone()) { wide = !isPhone(); closeMenu(); update({ keepScene: true, fit: true }); } });
}
init();

return {
  setData(opt) { update({ keepScene: true, ...(opt || {}) }); },
  setStatus(text) { status = text; if (!X) update({}); else { const el = $('#empty'); el.hidden = !text; el.textContent = text || ''; } },
  theme() { chart.theme(); },
  destroy() { for (const c of cleanups.splice(0)) c(); root.classList.remove('scene-open'); },
};
}
