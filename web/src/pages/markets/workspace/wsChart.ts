// @ts-nocheck -- ported as-is from the approved design (plain JS); the page talks to it through the typed WsData / WsHooks / WsController.
import { dayLabel, dayOf, f0, f1, f2, hhmm, modOf } from './wsLib'
/* ==========================================================================
   The chart: one canvas, the price panel on top and a panel per pane under
   it, each with its own y-axis. A tap shows the crosshair and the values; it
   never starts a drag. A horizontal swipe moves through time; two fingers or
   the buttons zoom.
   ========================================================================== */
export function createChart(host: HTMLElement, hooks: any): any {
  const canvas = host.querySelector('canvas') as HTMLCanvasElement;
  const g = canvas.getContext('2d') as CanvasRenderingContext2D;
  const C: any = { B: null, overlays: [], panes: [], strat: null, view: { n: 60, end: 0 }, sel: null, hover: null, hoverY: null, selMark: null, hits: [], W: 0, H: 0 };
  let K: any = {}, font = 'sans-serif', raf = 0, plot: any = null, paneRects: any[] = [], phone = false, yPrice: any = null;

  function readColors() {
    const themed = (host.closest('.ws') as HTMLElement) || document.documentElement;
    const cs = getComputedStyle(themed), v = (n) => cs.getPropertyValue(n).trim();
    K = { bg: v('--surface'), bg2: v('--surface2'), grid: v('--line-soft'), line: v('--line'), lineStrong: v('--line-strong'), n1: v('--text'), n2: v('--text-2'), n3: v('--text-3'),
      pos: v('--pos'), neg: v('--neg'), onPos: v('--on-pos'), onNeg: v('--on-neg'), s1: v('--s1'), s2: v('--s2'), s3: v('--s3'), brand: v('--brand'), boxFill: v('--box-fill'),
      obBull: v('--zone-ob-bull'), obBullEdge: v('--zone-ob-bull-edge'), obBear: v('--zone-ob-bear'), obBearEdge: v('--zone-ob-bear-edge'),
      fvgBull: v('--zone-fvg-bull'), fvgBullEdge: v('--zone-fvg-bull-edge'), fvgBear: v('--zone-fvg-bear'), fvgBearEdge: v('--zone-fvg-bear-edge') };
    font = cs.fontFamily || getComputedStyle(document.body).fontFamily;
  }
  /** A colour at an opacity. The build's CSS minifier writes #fff and #rrggbbaa, so every hex length is read. */
  const alpha = (hex, a) => {
    if (!hex || hex[0] !== '#') return hex;
    let h = hex.slice(1);
    if (h.length === 3 || h.length === 4) h = h.split('').map((c) => c + c).join('');
    const n = parseInt(h.slice(0, 6), 16);
    const own = h.length === 8 ? parseInt(h.slice(6, 8), 16) / 255 : 1;
    return 'rgba(' + ((n >> 16) & 255) + ',' + ((n >> 8) & 255) + ',' + (n & 255) + ',' + Math.round(a * own * 1000) / 1000 + ')';
  };
  const setFont = (px, weight) => { g.font = (weight || 400) + ' ' + px + 'px ' + font; };

  /* ---------- geometry ---------- */
  const first = () => C.view.end - C.view.n + 1;
  const bw = () => plot.w / C.view.n;
  const X = (i) => plot.x + (i - first() + 0.5) * bw();
  const idxAtX = (x) => Math.round((x - plot.x) / bw() - 0.5 + first());
  /** The candle that holds minute t. */
  function ix(t) {
    const T = C.B.t;
    if (t <= T[0]) return 0;
    let lo = 0, hi = T.length - 1;
    while (lo < hi) { const m = (lo + hi + 1) >> 1; if (T[m] <= t) lo = m; else hi = m - 1; }
    return lo;
  }
  const rightPad = () => Math.max(3, Math.round(C.view.n * (phone ? 0.16 : 0.1)));
  function clampView() {
    const n = C.B.n;
    C.view.n = Math.max(8, Math.min(n + rightPad(), C.view.n));
    C.view.end = Math.max(Math.min(C.view.n - 1, n - 1), Math.min(n - 1 + rightPad(), C.view.end));
  }
  function layout() {
    const r = host.getBoundingClientRect();
    C.W = Math.max(200, Math.floor(r.width)); C.H = Math.max(160, Math.floor(r.height));
    phone = C.W < 640;
    const axisW = phone ? 54 : 68, timeH = 22, paneH = phone ? 76 : 104;
    const priceH = Math.max(140, C.H - timeH - C.panes.length * paneH);
    plot = { x: 0, y: 0, w: C.W - axisW, h: priceH, axisW, timeH };
    paneRects = C.panes.map((_, k) => ({ x: 0, y: priceH + k * paneH, w: plot.w, h: paneH }));
    const dpr = window.devicePixelRatio || 1;
    if (canvas.width !== Math.round(C.W * dpr) || canvas.height !== Math.round(C.H * dpr)) {
      canvas.width = Math.round(C.W * dpr); canvas.height = Math.round(C.H * dpr);
      canvas.style.width = C.W + 'px'; canvas.style.height = C.H + 'px';
    }
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
  }
  const visible = () => [Math.max(0, Math.floor(first())), Math.min(C.B.n - 1, Math.ceil(C.view.end))];

  /* ---------- scales ---------- */
  function allLevels() {
    const out = [];
    const add = (L, soft) => { if (L.y != null && isFinite(L.y)) out.push(Object.assign({ soft }, L)); };
    for (const R of C.overlays) {
      for (const L of R.levels || []) add(L, true);
      for (const ln of R.lines || []) if (ln.tag) { const [i0, i1] = visible(); let y = null; for (let i = Math.min(i1, idxNow()); i >= i0; i--) if (ln.a[i] != null) { y = ln.a[i]; break; } if (y != null) add({ y, label: ln.tag, tagOnly: true }, true); }
    }
    if (C.strat) {
      for (const L of C.strat.levels || []) add(L, true);
      for (const p of C.strat.paths || []) if (p.pts.length) add({ y: p.pts[p.pts.length - 1].y, label: p.label, tagOnly: true, t1: p.pts[p.pts.length - 1].t }, true);
    }
    return out;
  }
  function priceScale() {
    const [i0, i1] = visible(), B = C.B, cd = candleSource();
    let lo = Infinity, hi = -Infinity;
    for (let i = i0; i <= i1; i++) { if (cd.l[i] < lo) lo = cd.l[i]; if (cd.h[i] > hi) hi = cd.h[i]; if (B.l[i] < lo) lo = B.l[i]; if (B.h[i] > hi) hi = B.h[i]; }
    if (!isFinite(lo)) { lo = 0; hi = 1; }
    const R = Math.max(hi - lo, hi * 0.0005), reach = R * 0.6;
    let lo2 = lo, hi2 = hi;
    const take = (v, lim) => { if (v == null || !isFinite(v)) return; if (v > hi && v <= hi + lim) hi2 = Math.max(hi2, v); else if (v < lo && v >= lo - lim) lo2 = Math.min(lo2, v); };
    for (const Rz of C.overlays) {
      for (const ln of Rz.lines || []) if (!ln.tag) for (let i = i0; i <= i1; i++) take(ln.a[i], reach);
      for (const d of Rz.dots || []) for (let i = i0; i <= i1; i++) take(d.a[i], reach);
      for (const b of Rz.bands || []) for (let i = i0; i <= i1; i++) { take(b.up[i], reach); take(b.lo[i], reach); }
    }
    for (const L of allLevels()) if (!L.quiet) take(L.y, R * 0.4);
    const marks = C.strat && C.strat.marks && C.strat.marks.length, padT = marks ? 46 : 26, padB = marks ? 48 : 30, h = Math.max(40, plot.h - padT - padB);
    const Y = (v) => plot.y + padT + ((hi2 - v) / (hi2 - lo2)) * h;
    Y.inv = (y) => hi2 - ((y - plot.y - padT) / h) * (hi2 - lo2);
    Y.lo = Y.inv(plot.y + plot.h); Y.hi = Y.inv(plot.y);
    return Y;
  }
  function niceTicks(lo, hi, count) {
    const span = hi - lo;
    if (!(span > 0)) return [];
    const raw = span / count, mag = Math.pow(10, Math.floor(Math.log10(raw))), f = raw / mag;
    const step = (f < 1.5 ? 1 : f < 3.5 ? 2 : f < 7.5 ? 5 : 10) * mag, out = [];
    for (let v = Math.ceil(lo / step) * step; v <= hi + step * 1e-6; v += step) out.push(v);
    return out;
  }
  const candleSource = () => { for (const R of C.overlays) if (R.candles) return R.candles; return C.B; };
  const idxNow = () => { const i = C.hover != null ? C.hover : C.sel != null ? C.sel : C.B.n - 1; return Math.max(0, Math.min(C.B.n - 1, i)); };

  /* ---------- drawing helpers ---------- */
  function path(arr, y, opt) {
    const [i0, i1] = visible();
    g.beginPath();
    let pen = false, py = 0;
    for (let i = Math.max(0, i0 - 1); i <= Math.min(C.B.n - 1, i1 + 1); i++) {
      const v = arr[i];
      if (v == null) { pen = false; continue; }
      if (opt.gapDays && i > 0 && dayOf(C.B.t[i]) !== dayOf(C.B.t[i - 1])) pen = false;
      const x = X(i), yy = y(v);
      if (!pen) { g.moveTo(opt.step ? x - bw() / 2 : x, yy); if (opt.step) g.lineTo(x + bw() / 2, yy); pen = true; }
      else if (opt.step && opt.tag && yy !== py) { g.lineTo(x - bw() / 2, py); g.moveTo(x - bw() / 2, yy); g.lineTo(x + bw() / 2, yy); }
      else if (opt.step) { g.lineTo(x - bw() / 2, py); g.lineTo(x - bw() / 2, yy); g.lineTo(x + bw() / 2, yy); }
      else g.lineTo(x, yy);
      py = yy;
    }
    g.lineWidth = opt.w || 1.5; g.strokeStyle = K[opt.c] || opt.c; g.setLineDash(opt.dash || []); g.lineJoin = 'round';
    g.stroke(); g.setLineDash([]);
  }
  function pill(text, x, y, opt) {
    opt = opt || {};
    setFont(opt.px || 10.5, opt.weight || 500);
    const w = g.measureText(text).width + 8, h = (opt.px || 10.5) + 5;
    const left = opt.align === 'right' ? x - w : opt.align === 'center' ? x - w / 2 : x;
    g.fillStyle = opt.bg || alpha(K.bg, 0.86);
    g.beginPath(); g.roundRect(left, y - h / 2, w, h, 3); g.fill();
    if (opt.border) { g.strokeStyle = opt.border; g.lineWidth = 1; g.stroke(); }
    g.fillStyle = opt.color || K.n2; g.textAlign = 'left'; g.textBaseline = 'middle';
    g.fillText(text, left + 4, y + 0.5);
    return { x: left, y: y - h / 2, w, h };
  }
  function clip(r, fn) { g.save(); g.beginPath(); g.rect(r.x, r.y, r.w, r.h); g.clip(); fn(); g.restore(); }

  /* ---------- the price panel ---------- */
  function drawPrice() {
    const B = C.B, Y = (yPrice = priceScale()), [i0, i1] = visible(), w = bw();
    // grid and y-axis
    setFont(phone ? 10 : 10.5);
    for (const v of niceTicks(Y.lo, Y.hi, Math.max(3, Math.round(plot.h / 70)))) {
      const y = Math.round(Y(v)) + 0.5;
      if (y < plot.y + 8 || y > plot.y + plot.h - 4) continue;
      g.strokeStyle = K.grid; g.lineWidth = 1; g.beginPath(); g.moveTo(plot.x, y); g.lineTo(plot.x + plot.w, y); g.stroke();
      g.fillStyle = K.n3; g.textAlign = 'left'; g.textBaseline = 'middle'; g.fillText(f0(v), plot.x + plot.w + 6, y);
    }
    clip(plot, () => {
      // session breaks
      for (let i = Math.max(1, i0); i <= i1; i++) if (dayOf(B.t[i]) !== dayOf(B.t[i - 1]) && B.tf < 1440) {
        const x = Math.round(X(i) - w / 2) + 0.5;
        g.strokeStyle = K.lineStrong; g.setLineDash([2, 4]); g.beginPath(); g.moveTo(x, plot.y); g.lineTo(x, plot.y + plot.h); g.stroke(); g.setLineDash([]);
      }
      const xOf = (t, edge) => X(ix(t)) + edge * w / 2;
      // open-position spans
      if (C.strat) for (const s of C.strat.spans || []) {
        const x0 = xOf(s.t0, -1), x1 = xOf(s.t1, 1);
        g.fillStyle = alpha(K.n3, 0.08); g.fillRect(x0, plot.y, x1 - x0, plot.h);
      }
      // boxes (opening range, CPR, order blocks, gaps)
      const boxes = [];
      for (const R of C.overlays) for (const b of R.boxes || []) boxes.push(b);
      if (C.strat) for (const b of C.strat.boxes || []) boxes.push(b);
      for (const b of boxes) {
        const x0 = xOf(b.t0, -1), x1 = b.t1 == null ? plot.x + plot.w : xOf(b.t1, 1), y0 = Y(b.y1), y1 = Y(b.y0);
        g.fillStyle = K[b.fill] || b.fill; g.fillRect(x0, y0, x1 - x0, y1 - y0);
        if (b.edge) { g.strokeStyle = K[b.edge] || b.edge; g.lineWidth = 1; g.setLineDash(b.dashed ? [3, 3] : []); g.strokeRect(Math.round(x0) + 0.5, Math.round(y0) + 0.5, x1 - x0, y1 - y0); g.setLineDash([]); }
        if (b.label && x1 - x0 > 30 && y1 - y0 > 9) { setFont(9.5, 600); g.fillStyle = K.n2; g.textAlign = 'left'; g.textBaseline = 'top'; g.fillText(b.label, x0 + 3, y0 + 2); }
      }
      // volume profile, on the right, behind the candles
      for (const R of C.overlays) if (R.profile) {
        const p = R.profile, maxW = Math.min(plot.w * 0.26, 150);
        for (const [k, v] of p.rows) {
          const yA = Y((k + 1) * p.row), yB = Y(k * p.row), ww = (v / p.max) * maxW;
          g.fillStyle = k === p.poc ? alpha(K.n1, 0.5) : k >= p.lo && k <= p.hi ? alpha(K.n2, 0.3) : alpha(K.n3, 0.17);
          g.fillRect(plot.x + plot.w - ww, yA + 0.5, ww, Math.max(1, yB - yA - 1));
        }
      }
      // bands, then level lines
      for (const R of C.overlays) for (const b of R.bands || []) {
        g.beginPath(); let started = false;
        for (let i = i0; i <= i1; i++) if (b.up[i] != null) { if (!started) { g.moveTo(X(i), Y(b.up[i])); started = true; } else g.lineTo(X(i), Y(b.up[i])); }
        for (let i = i1; i >= i0; i--) if (b.lo[i] != null) g.lineTo(X(i), Y(b.lo[i]));
        if (started) { g.closePath(); g.fillStyle = alpha(K[b.c], 0.09); g.fill(); }
      }
      for (const L of allLevels()) {
        if (L.tagOnly) continue;
        const y = Math.round(Y(L.y)) + 0.5;
        if (y < plot.y - 2 || y > plot.y + plot.h + 2) continue;
        const x0 = L.t0 == null ? plot.x : Math.max(plot.x, xOf(L.t0, -1)), x1 = L.t1 == null ? plot.x + plot.w : xOf(L.t1, 1);
        g.strokeStyle = K[L.c] || K.n3; g.lineWidth = L.w || 1; g.setLineDash(L.dash || []);
        g.beginPath(); g.moveTo(x0, y); g.lineTo(x1, y); g.stroke(); g.setLineDash([]);
      }
      // candles
      const cd = candleSource(), body = Math.max(1, Math.min(w * 0.72, 15));
      for (let i = i0; i <= i1; i++) {
        const x = X(i), up = cd.c[i] >= cd.o[i], col = up ? K.pos : K.neg;
        g.strokeStyle = col; g.fillStyle = col; g.lineWidth = 1;
        const xx = Math.round(x) + 0.5;
        g.beginPath(); g.moveTo(xx, Y(cd.h[i])); g.lineTo(xx, Y(cd.l[i])); g.stroke();
        const yo = Y(cd.o[i]), yc = Y(cd.c[i]);
        g.fillRect(x - body / 2, Math.min(yo, yc), body, Math.max(1, Math.abs(yc - yo)));
      }
      // lines and dots
      for (const R of C.overlays) {
        for (const ln of R.lines || []) path(ln.a, Y, ln);
        for (const d of R.dots || []) { g.fillStyle = K[d.c]; for (let i = i0; i <= i1; i++) if (d.a[i] != null) { g.beginPath(); g.arc(X(i), Y(d.a[i]), Math.max(1.4, Math.min(2.4, w * 0.22)), 0, 6.3); g.fill(); } }
      }
      // structure
      for (const R of C.overlays) {
        for (const e of R.breaks || []) {
          if (e.i1 < i0 || e.i0 > i1) continue;
          const y = Math.round(Y(e.y)) + 0.5;
          g.strokeStyle = K.n2; g.lineWidth = 1; g.setLineDash([3, 2]); g.beginPath(); g.moveTo(X(e.i0), y); g.lineTo(X(e.i1), y); g.stroke(); g.setLineDash([]);
          if (X(e.i1) - X(e.i0) > 26) { setFont(9.5, 650); g.fillStyle = K.n2; g.textAlign = 'center'; g.textBaseline = e.dir === 1 ? 'bottom' : 'top'; g.fillText(e.type, (X(e.i0) + X(e.i1)) / 2, y + (e.dir === 1 ? -2 : 3)); }
        }
        if (w >= 4.5) for (const s of R.swingLabels || []) {
          if (s.i < i0 || s.i > i1) continue;
          setFont(9); g.fillStyle = K.n3; g.textAlign = 'center'; g.textBaseline = s.high ? 'bottom' : 'top';
          g.fillText(s.kind, X(s.i), Y(s.y) + (s.high ? -3 : 3));
        }
        if (w >= 4.5) for (const p of R.letters || []) {
          if (p.i < i0 || p.i > i1) continue;
          setFont(9, 650); g.fillStyle = K.n2; g.textAlign = 'center';
          const top = p.bull === false; g.textBaseline = top ? 'bottom' : 'top';
          g.fillText(p.short, X(p.i), top ? Y(B.h[p.i]) - 3 : Y(B.l[p.i]) + 3);
        }
        for (const m of R.marks || []) {
          const i = ix(m.t); if (i < i0 || i > i1) continue;
          const x = X(i), y = Y(m.y) + (m.pos === 'above' ? -9 : 9);
          g.save(); g.translate(x, y); g.rotate(Math.PI / 4); g.fillStyle = K.n1; g.strokeStyle = K.bg; g.lineWidth = 2; g.fillRect(-4, -4, 8, 8); g.strokeRect(-4, -4, 8, 8); g.restore();
          setFont(9.5, 600); g.fillStyle = K.n2; g.textAlign = 'center'; g.textBaseline = m.pos === 'above' ? 'bottom' : 'top';
          g.fillText(m.label, x, y + (m.pos === 'above' ? -8 : 8));
        }
      }
      // the strategy's stop paths and markers
      C.hits = [];
      if (C.strat) {
        for (const p of C.strat.paths || []) {
          g.beginPath(); let py = null, started = false;
          for (const q of p.pts) {
            const x = X(ix(q.t)), y = Y(q.y);
            if (!started) { g.moveTo(x - w / 2, y); started = true; } else if (y !== py) { g.lineTo(x - w / 2, py); g.lineTo(x - w / 2, y); }
            g.lineTo(x + w / 2, y); py = y;
          }
          g.strokeStyle = K[p.c || 'neg']; g.lineWidth = 1.6; g.setLineDash(p.dash || [6, 3]); g.stroke(); g.setLineDash([]);
        }
      }
    });
    drawLevelLabels(Y);
    clip(plot, () => {
      if (C.strat) {
        for (const m of C.strat.marks || []) {
          const i = ix(m.t); if (i < i0 - 1 || i > i1 + 1) continue;
          const x = X(i), buy = m.kind === 'buy', y = buy ? Y(B.l[i]) + 13 : Y(B.h[i]) - 13, on = C.selMark === m.key;
          if (on) { g.beginPath(); g.arc(x, y, 12, 0, 6.3); g.fillStyle = alpha(K.brand, 0.18); g.fill(); g.strokeStyle = K.brand; g.lineWidth = 2; g.stroke(); }
          g.lineJoin = 'round';
          if (buy) { g.beginPath(); g.moveTo(x, y - 7); g.lineTo(x + 7, y + 6); g.lineTo(x - 7, y + 6); g.closePath(); g.strokeStyle = K.bg; g.lineWidth = 3; g.stroke(); g.fillStyle = K.n1; g.fill(); }
          else { for (const [cw, col] of [[5, K.bg], [2.4, K.n1]]) { g.strokeStyle = col; g.lineWidth = cw; g.lineCap = 'round'; g.beginPath(); g.moveTo(x - 5.5, y - 5.5); g.lineTo(x + 5.5, y + 5.5); g.moveTo(x + 5.5, y - 5.5); g.lineTo(x - 5.5, y + 5.5); g.stroke(); } g.lineCap = 'butt'; }
          setFont(phone ? 10 : 10.5, 650);
          const half = g.measureText(m.label).width / 2 + 5, lx = Math.max(plot.x + half, Math.min(plot.x + plot.w - half, x));
          pill(m.label, lx, buy ? y + 19 : y - 19, { align: 'center', px: phone ? 10 : 10.5, weight: 650, color: K.n1, bg: K.bg2, border: on ? K.brand : K.lineStrong });
          C.hits.push({ x, y: buy ? y + 9 : y - 9, m });
        }
      }
    });
    // last price
    const last = B.n - 1, yl = Y(B.c[last]);
    if (yl > plot.y && yl < plot.y + plot.h) {
      g.strokeStyle = K.n3; g.setLineDash([1, 3]); g.lineWidth = 1; g.beginPath(); g.moveTo(plot.x, Math.round(yl) + 0.5); g.lineTo(plot.x + plot.w, Math.round(yl) + 0.5); g.stroke(); g.setLineDash([]);
      const up = B.c[last] >= B.o[last];
      axisTag(f2(B.c[last]), yl, up ? K.pos : K.neg, up ? K.onPos : K.onNeg);
    }
  }
  function axisTag(text, y, bg, fg) {
    setFont(phone ? 10 : 10.5, 600);
    g.fillStyle = bg; g.beginPath(); g.roundRect(plot.x + plot.w + 1, y - 9, plot.axisW - 2, 18, 3); g.fill();
    g.fillStyle = fg; g.textAlign = 'left'; g.textBaseline = 'middle'; g.fillText(text, plot.x + plot.w + 5, y + 0.5);
  }
  /** Level names at the right edge, pushed apart; the ones off the screen go to a line at the top or bottom. */
  function drawLevelLabels(Y) {
    const by = new Map();
    for (const L of allLevels()) {
      const key = L.y.toFixed(2);
      if (!by.has(key)) by.set(key, { y: L.y, names: [], t1: L.t1, quiet: L.quiet });
      else { if (L.t1 == null) by.get(key).t1 = null; if (!L.quiet) by.get(key).quiet = false; }
      if (L.label && !by.get(key).names.includes(L.label)) by.get(key).names.push(L.label);
    }
    const inside = [], above = [], below = [], ended = [];
    for (const L of by.values()) {
      const y = Y(L.y), text = L.names.join(' · ') + ' ' + (phone ? f0(L.y) : f2(L.y));
      const xEnd = L.t1 == null ? null : X(ix(L.t1)) + bw() / 2;
      if (xEnd != null && xEnd < plot.x + plot.w - (phone ? 96 : 150)) { if (y > plot.y + 8 && y < plot.y + plot.h - 8 && xEnd > plot.x) ended.push({ x: xEnd + 5, y, text }); continue; }
      if (y < plot.y + 14) { if (!L.quiet) above.push({ d: L.y, text }); } else if (y > plot.y + plot.h - 8) { if (!L.quiet) below.push({ d: L.y, text }); } else inside.push({ y, text });
    }
    for (const L of ended) pill(L.text, L.x, L.y, { px: phone ? 9.5 : 10.5 });
    inside.sort((a, b) => a.y - b.y);
    const gap = 14;
    for (let i = 1; i < inside.length; i++) if (inside[i].y - inside[i - 1].y < gap) inside[i].y = inside[i - 1].y + gap;
    for (let i = inside.length - 1; i >= 0; i--) { const max = plot.y + plot.h - 10 - (inside.length - 1 - i) * gap; if (inside[i].y > max) inside[i].y = max; }
    for (const L of inside) pill(L.text, plot.x + plot.w - 4, L.y, { align: 'right', px: phone ? 9.5 : 10.5 });
    const edge = (list, y, arrow) => {
      if (!list.length) return;
      setFont(phone ? 9.5 : 10.5);
      let text = arrow + ' ' + list.map((q) => q.text).join('  ·  ');
      while (g.measureText(text).width > plot.w - 16 && text.length > 12) text = text.slice(0, -4) + '…';
      pill(text, plot.x + plot.w - 4, y, { align: 'right', px: phone ? 9.5 : 10.5, color: K.n3 });
    };
    above.sort((a, b) => a.d - b.d); below.sort((a, b) => b.d - a.d);
    edge(above, plot.y + 10, '↑ above');
    edge(below, plot.y + plot.h - 10, '↓ below');
  }

  /* ---------- panes ---------- */
  function drawPane(R, r) {
    const [i0, i1] = visible(), P = R.pane, w = bw();
    let lo = Infinity, hi = -Infinity;
    const see = (a) => { for (let i = i0; i <= i1; i++) if (a[i] != null) { if (a[i] < lo) lo = a[i]; if (a[i] > hi) hi = a[i]; } };
    for (const ln of R.lines || []) see(ln.a);
    for (const h of P.hist || []) see(h.a);
    if (P.zero) { lo = Math.min(lo, 0); hi = Math.max(hi, 0); }
    for (const rf of P.refs || []) { lo = Math.min(lo, rf.y); hi = Math.max(hi, rf.y); }
    if (P.fixed) { lo = P.fixed[0]; hi = P.fixed[1]; }
    if (!isFinite(lo)) { lo = 0; hi = 1; }
    if (hi === lo) { hi += 1; lo -= 1; }
    const padT = 20, padB = 6, h = r.h - padT - padB, Y = (v) => r.y + padT + ((hi - v) / (hi - lo)) * h;
    g.strokeStyle = K.line; g.lineWidth = 1; g.beginPath(); g.moveTo(0, r.y + 0.5); g.lineTo(C.W, r.y + 0.5); g.stroke();
    setFont(phone ? 9.5 : 10);
    const ticks = P.refs && P.refs.length ? P.refs.map((q) => q.y).concat(P.zero ? [0] : []) : niceTicks(lo, hi, 2);
    for (const v of ticks) {
      const y = Math.round(Y(v)) + 0.5;
      if (y < r.y + 14 || y > r.y + r.h - 2) continue;
      g.strokeStyle = K.grid; g.setLineDash(P.refs ? [3, 3] : []); g.beginPath(); g.moveTo(r.x, y); g.lineTo(r.x + r.w, y); g.stroke(); g.setLineDash([]);
      g.fillStyle = K.n3; g.textAlign = 'left'; g.textBaseline = 'middle'; g.fillText(P.fmt ? P.fmt(v) : f1(v), r.x + r.w + 6, y);
    }
    clip(r, () => {
      const base = Y(Math.max(lo, Math.min(hi, 0)));
      for (const hst of P.hist || []) for (let i = i0; i <= i1; i++) {
        const v = hst.a[i]; if (v == null) continue;
        g.fillStyle = hst.sign ? alpha(hst.a[i] >= 0 ? K.pos : K.neg, 0.6) : hst.updown ? alpha(C.B.c[i] >= C.B.o[i] ? K.pos : K.neg, 0.6) : alpha(K[hst.c], 0.65);
        const y = Y(v), bwid = Math.max(1, w * 0.62);
        g.fillRect(X(i) - bwid / 2, Math.min(y, base), bwid, Math.max(1, Math.abs(base - y)));
      }
      for (const ln of R.lines || []) path(ln.a, Y, ln);
    });
    // names at the line ends, when a pane has more than one line
    const named = (R.lines || []).filter((l) => l.name);
    if (named.length > 1) {
      const ends = [];
      for (const ln of named) for (let i = Math.min(i1, C.B.n - 1); i >= i0; i--) if (ln.a[i] != null) { ends.push({ x: X(i) + 6, y: Y(ln.a[i]), name: ln.name }); break; }
      ends.sort((a, b) => a.y - b.y);
      for (let i = 1; i < ends.length; i++) if (ends[i].y - ends[i - 1].y < 11) ends[i].y = ends[i - 1].y + 11;
      setFont(9.5, 600); g.fillStyle = K.n2; g.textAlign = 'left'; g.textBaseline = 'middle';
      for (const e of ends) if (e.x + g.measureText(e.name).width < r.x + r.w - 2) g.fillText(e.name, e.x, Math.max(r.y + 24, Math.min(r.y + r.h - 6, e.y)));
    }
    // title and the values at the crosshair candle
    let x = r.x + 8; const y = r.y + 11;
    setFont(phone ? 10 : 10.5, 600); g.fillStyle = K.n3; g.textAlign = 'left'; g.textBaseline = 'middle';
    g.fillText(P.title, x, y); x += g.measureText(P.title).width + 10;
    for (const v of R.vals(idxNow())) {
      if (v.sw && v.sw.kind !== 'box') { g.strokeStyle = K[v.sw.c]; g.lineWidth = 2; g.setLineDash(v.sw.kind === 'dash' ? [4, 2] : []); g.beginPath(); g.moveTo(x, y); g.lineTo(x + 10, y); g.stroke(); g.setLineDash([]); x += 14; }
      const text = (named.length > 1 || (P.hist && R.lines) ? v.k + ' ' : '') + v.v;
      setFont(phone ? 10 : 10.5, 600); g.fillStyle = K.n1;
      if (x + g.measureText(text).width > r.x + r.w - 4) break;
      g.fillText(text, x, y); x += g.measureText(text).width + 10;
    }
    return { Y, lo, hi, P };
  }

  /* ---------- time axis and crosshair ---------- */
  function drawTime() {
    const B = C.B, [i0, i1] = visible(), w = bw(), y = C.H - plot.timeH;
    g.strokeStyle = K.line; g.lineWidth = 1; g.beginPath(); g.moveTo(0, y + 0.5); g.lineTo(C.W, y + 0.5); g.stroke();
    setFont(phone ? 10 : 10.5); g.textBaseline = 'middle'; g.textAlign = 'center';
    const need = Math.ceil(62 / w) * B.tf, step = [5, 10, 15, 30, 60, 120, 180].find((s) => s >= need) || 375;
    let lastX = -1e9;
    for (let i = i0; i <= i1; i++) {
      const newDay = i === 0 || dayOf(B.t[i]) !== dayOf(B.t[i - 1]);
      let text = null;
      if (newDay || B.tf >= 1440) text = dayLabel(B.t[i]);
      else if (B.tf >= 60 ? (i - i0) % Math.max(1, Math.ceil(62 / w)) === 0 : modOf(B.t[i]) % step === 0) text = hhmm(B.t[i]);
      if (!text) continue;
      const x = X(i);
      if (x - lastX < 46 && !newDay) continue;
      if (x < 16 || x > plot.w - 10) continue;
      g.fillStyle = newDay ? K.n1 : K.n3; setFont(phone ? 10 : 10.5, newDay ? 650 : 400);
      g.fillText(text, x, y + 11); lastX = x;
    }
  }
  function drawCross(scales) {
    const i = C.hover != null ? C.hover : C.sel;
    if (i == null || i < 0 || i >= C.B.n) return;
    const x = Math.round(X(i)) + 0.5;
    if (x < plot.x || x > plot.x + plot.w) return;
    g.strokeStyle = K.n3; g.lineWidth = 1; g.setLineDash([3, 3]);
    g.beginPath(); g.moveTo(x, 0); g.lineTo(x, C.H - plot.timeH); g.stroke();
    let y = C.hover != null && C.hoverY != null ? C.hoverY : yPrice(C.B.c[i]);
    if (y < C.H - plot.timeH) {
      g.beginPath(); g.moveTo(0, Math.round(y) + 0.5); g.lineTo(plot.w, Math.round(y) + 0.5); g.stroke(); g.setLineDash([]);
      if (y <= plot.h) axisTag(f2(yPrice.inv(y)), y, K.n1, K.bg);
      else for (let k = 0; k < paneRects.length; k++) { const r = paneRects[k], s = scales[k]; if (y >= r.y && y < r.y + r.h) { const v = s.hi - ((y - r.y - 20) / (r.h - 26)) * (s.hi - s.lo); axisTag(s.P.fmt ? s.P.fmt(v) : f1(v), y, K.n1, K.bg); } }
    }
    g.setLineDash([]);
    const text = (C.B.tf >= 1440 ? '' : hhmm(C.B.t[i]) + ' · ') + dayLabel(C.B.t[i]);
    setFont(phone ? 10 : 10.5, 600);
    const tw = g.measureText(text).width + 10, tx = Math.max(0, Math.min(plot.w - tw, x - tw / 2)), ty = C.H - plot.timeH + 2;
    g.fillStyle = K.n1; g.beginPath(); g.roundRect(tx, ty, tw, 18, 3); g.fill();
    g.fillStyle = K.bg; g.textAlign = 'left'; g.textBaseline = 'middle'; g.fillText(text, tx + 5, ty + 9.5);
  }

  function draw() {
    raf = 0;
    if (!C.B || !C.B.n) { g.setTransform(1, 0, 0, 1, 0, 0); g.clearRect(0, 0, canvas.width, canvas.height); return; }
    layout(); clampView();
    g.clearRect(0, 0, C.W, C.H);
    g.fillStyle = K.bg; g.fillRect(0, 0, C.W, C.H);
    drawPrice();
    const scales = C.panes.map((R, k) => drawPane(R, paneRects[k]));
    g.strokeStyle = K.line; g.lineWidth = 1; g.beginPath(); g.moveTo(plot.w + 0.5, 0); g.lineTo(plot.w + 0.5, C.H - plot.timeH); g.stroke();
    drawTime();
    drawCross(scales);
  }
  const redraw = () => { if (!raf) raf = requestAnimationFrame(draw); };

  /* ---------- pointer, wheel and keys ---------- */
  const ptrs = new Map();
  let drag = null, pinch = null;
  const local = (e) => { const r = canvas.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; };
  const tell = () => hooks.onIndex?.(idxNow(), C.hover != null || C.sel != null);
  function zoomAt(f, x) {
    const anchor = (x - plot.x) / bw() + first(), frac = (x - plot.x) / plot.w;
    C.view.n = Math.max(8, Math.min(C.B.n + rightPad(), C.view.n * f));
    C.view.end = anchor - frac * C.view.n + C.view.n - 1;
    clampView(); redraw();
  }
  canvas.addEventListener('pointerdown', (e) => {
    const p = local(e);
    canvas.setPointerCapture(e.pointerId);
    ptrs.set(e.pointerId, p);
    if (ptrs.size === 2) { const [a, b] = [...ptrs.values()]; pinch = { d: Math.abs(a.x - b.x) || 1, n: C.view.n, x: (a.x + b.x) / 2 }; drag = null; }
    else drag = { x: p.x, y: p.y, end: C.view.end, moved: false, touch: e.pointerType !== 'mouse' };
  });
  canvas.addEventListener('pointermove', (e) => {
    const p = local(e);
    if (ptrs.has(e.pointerId)) ptrs.set(e.pointerId, p);
    if (pinch && ptrs.size === 2) {
      const [a, b] = [...ptrs.values()], d = Math.abs(a.x - b.x) || 1;
      const target = Math.max(8, Math.min(C.B.n + rightPad(), (pinch.n * pinch.d) / d));
      zoomAt(target / C.view.n, pinch.x);
      return;
    }
    if (drag) {
      const dx = p.x - drag.x;
      if (!drag.moved && Math.abs(dx) > (drag.touch ? 10 : 4) && Math.abs(dx) > Math.abs(p.y - drag.y)) drag.moved = true;
      if (drag.moved) { C.view.end = drag.end - dx / bw(); clampView(); if (!drag.touch) { C.hover = null; } redraw(); }
      return;
    }
    if (e.pointerType === 'mouse') {
      const i = idxAtX(p.x);
      C.hover = i >= 0 && i < C.B.n && p.x <= plot.w ? i : null; C.hoverY = p.y;
      canvas.style.cursor = hit(p) ? 'pointer' : 'crosshair';
      tell(); redraw();
    }
  });
  function hit(p) {
    let best = null, bd = 26;
    for (const h of C.hits) { const d = Math.hypot(h.x - p.x, h.y - p.y); if (d < bd) { bd = d; best = h; } }
    return best;
  }
  function up(e) {
    const p = local(e), was = drag;
    ptrs.delete(e.pointerId);
    if (ptrs.size < 2) pinch = null;
    drag = null;
    if (!was || was.moved || e.type === 'pointercancel') return;
    const h = hit(p);
    if (h) { hooks.onMark?.(h.m); return; }
    const i = idxAtX(p.x);
    if (i < 0 || i >= C.B.n) return;
    C.sel = C.sel === i && was.touch ? null : i;
    tell(); redraw();
  }
  canvas.addEventListener('pointerup', up);
  canvas.addEventListener('pointercancel', up);
  canvas.addEventListener('pointerleave', (e) => { if (e.pointerType === 'mouse') { C.hover = null; tell(); redraw(); } });
  canvas.addEventListener('wheel', (e) => { e.preventDefault(); zoomAt(e.deltaY > 0 ? 1.15 : 1 / 1.15, local(e).x); }, { passive: false });
  canvas.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowLeft') api.step(-1); else if (e.key === 'ArrowRight') api.step(1);
    else if (e.key === '+' || e.key === '=') api.zoom(1 / 1.3); else if (e.key === '-') api.zoom(1.3);
    else if (e.key === 'Escape') { C.sel = null; tell(); redraw(); } else return;
    e.preventDefault();
  });
  const ro = new ResizeObserver(redraw);
  ro.observe(host);

  const api = {
    C,
    set(d) { Object.assign(C, d); C.sel = C.sel != null && C.sel < C.B.n ? C.sel : null; C.hover = null; redraw(); },
    theme() { readColors(); redraw(); },
    /** Show one session, with room on the right for the labels. */
    fit(t0, t1) {
      layout();
      const a = ix(t0), b = ix(t1), pad = Math.max(3, Math.round((b - a + 1) * (phone ? 0.2 : 0.12)));
      C.view.n = b - a + 2 + pad; C.view.end = b + pad; clampView(); redraw();
    },
    zoom(f) { layout(); zoomAt(f, plot.x + plot.w * 0.6); },
    step(d) { const i = Math.max(0, Math.min(C.B.n - 1, (C.sel != null ? C.sel : C.B.n - 1) + d)); C.sel = i; api.show(i); tell(); redraw(); },
    show(i) { layout(); if (i < first() + 1) C.view.end = i + C.view.n - 3; else if (i > C.view.end - 1) C.view.end = i + 2; clampView(); },
    latest() { layout(); C.view.end = C.B.n - 1 + rightPad(); C.sel = null; clampView(); tell(); redraw(); },
    /** Keep the newest candle in view as candles arrive, without touching the zoom or a picked candle. */
    follow() { if (!C.B || !C.B.n) return; layout(); C.view.end = C.B.n - 1 + rightPad(); clampView(); redraw(); },
    destroy() { ro.disconnect(); if (raf) cancelAnimationFrame(raf); raf = 0; },
    select(t) { const i = ix(t); C.sel = i; api.show(i); tell(); redraw(); },
    mark(key) { C.selMark = key; redraw(); },
    idx: idxNow, ix, redraw,
  };
  readColors();
  return api;
}
