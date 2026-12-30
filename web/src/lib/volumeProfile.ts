/**
 * The volume profile page's arithmetic: candles from a session's one-minute
 * futures bars, the profile (volume at price) with its POC and value area, and
 * the plain facts of a day against the one before. Pure, so it is tested.
 */

/** One session of the future read (GET /api/OptionChain/volume-profile); every session of a response is of the same contract. */
export interface VpSession {
  date: string
  futureSymbol: string
  /** The future nearest its expiry that day, the one the footprint page followed; around an expiry not the one read here. */
  nearestSymbol?: string | null
  /** Minutes the contract traded that day: 375, or 390 to 15:45. */
  sessionMinutes?: number
  /** The day's highest and lowest trade; the bars' own when the API does not say. */
  dayHigh?: number
  dayLow?: number
  complete: boolean
  basis: number | null
  lastBarUtc: string | null
  /** Minutes from 09:15 IST, one per recorded bar; the arrays below are parallel. */
  minutes: number[]
  open: number[]
  high: number[]
  low: number[]
  close: number[]
  volume: number[]
}

export interface VpResponse {
  underlying: string
  throughDate: string
  serverUtc: string
  live: boolean
  reason: string | null
  sessions: VpSession[]
}

export type VpTimeframe = 1 | 5 | 15
export const VP_TIMEFRAMES: VpTimeframe[] = [1, 5, 15]
export type VpRow = 5 | 10 | 20
export const VP_ROWS: VpRow[] = [5, 10, 20]
export const SESSION_MINUTES = 375
export const minutesOf = (s: VpSession | undefined) => s?.sessionMinutes || SESSION_MINUTES
export const highOf = (s: VpSession) => s.dayHigh ?? Math.max(...s.high)
export const lowOf = (s: VpSession) => s.dayLow ?? Math.min(...s.low)
/** The share of the day's volume the value area holds. */
export const VALUE_AREA = 0.7

export interface VpCandle {
  /** Slot in the session (minute / timeframe). */
  k: number
  m0: number
  o: number
  h: number
  l: number
  c: number
  v: number
}

export function candles(s: VpSession, tf: number): VpCandle[] {
  const out: VpCandle[] = []
  for (let i = 0; i < s.minutes.length; i++) {
    const k = Math.floor(s.minutes[i] / tf)
    let c = out[out.length - 1]
    if (!c || c.k !== k) {
      c = { k, m0: k * tf, o: s.open[i], h: s.high[i], l: s.low[i], c: s.close[i], v: 0 }
      out.push(c)
    }
    c.h = Math.max(c.h, s.high[i])
    c.l = Math.min(c.l, s.low[i])
    c.c = s.close[i]
    c.v += s.volume[i]
  }
  return out
}

export interface Profile {
  row: number
  /** Volume per row; row k covers prices [k·row, (k+1)·row). */
  rows: Map<number, number>
  total: number
  kmin: number
  kmax: number
  poc: number
  /** The value area runs over rows lo..hi. */
  lo: number
  hi: number
  max: number
  pocPrice: number
  vah: number
  val: number
}

/**
 * Each one-minute bar's volume spread evenly over the rows its high–low
 * touches (an estimate: a true profile is built from ticks). The POC is the
 * fullest row (on a tie, the one nearer the middle of the range). The value
 * area grows from the POC, each step taking the next two rows above or the
 * next two below, whichever pair holds more, until it holds 70% of the volume.
 * A row can reach past the last price that traded in it, so the three levels
 * are held inside the high and low of the minutes read.
 */
export function profile(s: VpSession, row: number, m0 = 0, m1 = Infinity): Profile | null {
  const rows = new Map<number, number>()
  let total = 0
  let kmin = Infinity
  let kmax = -Infinity
  let low = Infinity
  let high = -Infinity
  for (let i = 0; i < s.minutes.length; i++) {
    if (s.minutes[i] < m0 || s.minutes[i] >= m1 || s.volume[i] <= 0) continue
    const a = Math.floor(s.low[i] / row)
    const b = Math.floor(s.high[i] / row)
    const n = b - a + 1
    for (let k = a; k <= b; k++) rows.set(k, (rows.get(k) ?? 0) + s.volume[i] / n)
    total += s.volume[i]
    kmin = Math.min(kmin, a)
    kmax = Math.max(kmax, b)
    low = Math.min(low, s.low[i])
    high = Math.max(high, s.high[i])
  }
  if (!total) return null
  const v = (k: number) => rows.get(k) ?? 0
  const mid = (kmin + kmax) / 2
  let poc = kmin
  for (let k = kmin; k <= kmax; k++) if (v(k) > v(poc) || (v(k) === v(poc) && Math.abs(k - mid) < Math.abs(poc - mid))) poc = k
  let lo = poc
  let hi = poc
  let acc = v(poc)
  while (acc < VALUE_AREA * total && (lo > kmin || hi < kmax)) {
    const up = hi < kmax ? v(hi + 1) + (hi + 1 < kmax ? v(hi + 2) : 0) : -1
    const dn = lo > kmin ? v(lo - 1) + (lo - 1 > kmin ? v(lo - 2) : 0) : -1
    if (up >= dn) for (let j = Math.min(2, kmax - hi); j > 0; j--) acc += v(++hi)
    else for (let j = Math.min(2, lo - kmin); j > 0; j--) acc += v(--lo)
  }
  let max = 0
  for (const x of rows.values()) max = Math.max(max, x)
  return { row, rows, total, kmin, kmax, poc, lo, hi, max, pocPrice: Math.min(high, Math.max(low, (poc + 0.5) * row)), vah: Math.min(high, (hi + 1) * row), val: Math.max(low, lo * row) }
}

// ---- words and numbers ----

export const price0 = (v: number) => Math.round(v).toLocaleString('en-IN')
export const price2 = (v: number) => v.toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
export function volumeText(v: number): string {
  if (v >= 1e7) return `${(v / 1e7).toFixed(2)} Cr`
  if (v >= 1e5) return `${(v / 1e5).toFixed(1)} L`
  if (v >= 1e3) return `${(v / 1e3).toFixed(1)}K`
  return String(Math.round(v))
}
/** IST clock of a session minute (0 = 09:15). */
export function clock(minute: number): string {
  const t = 9 * 60 + 15 + minute
  return `${String(Math.floor(t / 60)).padStart(2, '0')}:${String(t % 60).padStart(2, '0')}`
}
/** "Mon 14 Dec" from "2026-12-14". */
export function dayLabel(date: string): string {
  return new Date(`${date}T12:00:00Z`)
    .toLocaleDateString('en-GB', { weekday: 'short', day: '2-digit', month: 'short', timeZone: 'UTC' })
    .replace(',', '')
}
/** "14 Dec" from "2026-12-14". */
export function shortDay(date: string): string {
  return new Date(`${date}T12:00:00Z`).toLocaleDateString('en-GB', { day: '2-digit', month: 'short', timeZone: 'UTC' })
}

/** A dragged range of candle slots at timeframe tf, as session minutes [m0, m1). */
export interface FixedRange {
  a: number
  b: number
}
export function fixedMinutes(r: FixedRange, tf: number, minutes = SESSION_MINUTES): { a: number; b: number; m0: number; m1: number } {
  const a = Math.min(r.a, r.b)
  const b = Math.max(r.a, r.b)
  return { a, b, m0: a * tf, m1: Math.min((b + 1) * tf, minutes) }
}

// ---- sweeps of the previous day's levels ----

/** The previous session's levels a sweep is measured against (futures prices). */
export interface PrevLevels {
  high: number
  low: number
  vah: number
  val: number
}
export type SweepLevel = 'PDH' | 'VAH' | 'VAL' | 'PDL'
export const SWEEP_NAMES: Record<SweepLevel, string> = {
  PDH: "previous day's high",
  VAH: "previous day's VAH",
  VAL: "previous day's VAL",
  PDL: "previous day's low",
}
/** Short labels for the chart: "p" marks the previous day's value area, apart from today's VAH/VAL. */
export const SWEEP_SHORT: Record<SweepLevel, string> = { PDH: 'PDH', VAH: 'pVAH', VAL: 'pVAL', PDL: 'PDL' }
/** How long after a sweep its outcome is measured, in minutes. */
export const SWEEP_AFTER = 30

export function prevLevels(prev: VpSession, p: Profile): PrevLevels {
  return { high: highOf(prev), low: lowOf(prev), vah: p.vah, val: p.val }
}

export interface Sweep {
  level: SweepLevel
  price: number
  /** 'up': went above the level and closed back below it; 'down': went below and closed back above. */
  dir: 'up' | 'down'
  /** First and last candle slot; adjacent candles sweeping the same level the same way are one sweep. */
  k0: number
  k1: number
  /** The slot of the candle with the farthest wick, where the marker goes. */
  kx: number
  /** Session minute the sweep starts, and the minute after its last candle. */
  start: number
  end: number
  /** The farthest wick past the level, and by how many points. */
  extreme: number
  past: number
  /** In the SWEEP_AFTER minutes after it: how far price went back from the level, and how far it went past the extreme (0 = not at all). */
  back: number | null
  further: number | null
  /** Those minutes are not over yet. */
  partial: boolean
}

/**
 * Sweeps of the previous day's high, low, VAH and VAL: the candle before was
 * on one side of a level, price went past it, and closed back on that side in
 * the same candle or the next one (beyond for two closes is a break, not a
 * sweep). The day's first candle counts from its own open. Facts after the
 * event, not a signal.
 */
export function sweeps(s: VpSession, cs: VpCandle[], lv: PrevLevels, tf: number): Sweep[] {
  const levels: [SweepLevel, number][] = [
    ['PDH', lv.high],
    ['VAH', lv.vah],
    ['VAL', lv.val],
    ['PDL', lv.low],
  ]
  const out: Sweep[] = []
  for (let j = 0; j < cs.length; j++) {
    const c = cs[j]
    const ref = j > 0 ? cs[j - 1].c : c.o
    for (const [level, L] of levels) {
      const dir = ref < L && c.h > L ? 'up' : ref > L && c.l < L ? 'down' : null
      if (!dir) continue
      const back = (q: VpCandle | undefined) => q != null && (dir === 'up' ? q.c < L : q.c > L)
      const upto = back(c) ? j : back(cs[j + 1]) ? j + 1 : -1
      if (upto < 0) continue
      let kx = c.k
      let extreme = dir === 'up' ? c.h : c.l
      for (let i = j + 1; i <= upto; i++) {
        const e = dir === 'up' ? cs[i].h : cs[i].l
        if (dir === 'up' ? e > extreme : e < extreme) {
          extreme = e
          kx = cs[i].k
        }
      }
      let last: Sweep | undefined
      for (const w of out) if (w.level === level && w.dir === dir) last = w
      if (last && c.k <= last.k1 + 1) {
        // Back to back with the one before: one sweep.
        last.k1 = Math.max(last.k1, cs[upto].k)
        last.end = (last.k1 + 1) * tf
        if (dir === 'up' ? extreme > last.extreme : extreme < last.extreme) {
          last.extreme = extreme
          last.kx = kx
        }
        last.past = Math.abs(last.extreme - L)
        continue
      }
      out.push({ level, price: L, dir, k0: c.k, k1: cs[upto].k, kx, start: c.m0, end: (cs[upto].k + 1) * tf, extreme, past: Math.abs(extreme - L), back: null, further: null, partial: false })
    }
  }
  const lastMinute = s.minutes.length ? s.minutes[s.minutes.length - 1] : -1
  for (const w of out) {
    let hi = -Infinity
    let lo = Infinity
    for (let i = 0; i < s.minutes.length; i++) {
      const m = s.minutes[i]
      if (m < w.end || m >= w.end + SWEEP_AFTER) continue
      hi = Math.max(hi, s.high[i])
      lo = Math.min(lo, s.low[i])
    }
    if (Number.isFinite(hi)) {
      w.back = Math.max(0, w.dir === 'up' ? w.price - lo : hi - w.price)
      w.further = Math.max(0, w.dir === 'up' ? hi - w.extreme : w.extreme - lo)
    }
    w.partial = !s.complete && lastMinute + 1 < Math.min(w.end + SWEEP_AFTER, minutesOf(s))
  }
  return out
}

export type Side = 'above' | 'inside' | 'below'
export const sideOf = (p: number, pr: Profile): Side => (p > pr.vah ? 'above' : p < pr.val ? 'below' : 'inside')

/**
 * What happened on a day, against the day before's value area: where it
 * opened, when it came back in, whether it reached the far edge, where the
 * POC moved, and where it closed. Facts only; no rule.
 */
export function readDay(today: VpSession, p: Profile, prev: Profile | null): string[] {
  const out: string[] = []
  const n = today.minutes.length
  if (!n) return out
  const open = today.open[0]
  const last = today.close[n - 1]
  if (prev) {
    const where = sideOf(open, prev)
    out.push(`Opened at ${price2(open)}, ${where} the previous day's value area (${price0(prev.val)}–${price0(prev.vah)}).`)
    if (where !== 'inside') {
      const back = today.minutes.findIndex((_, j) => (where === 'above' ? today.low[j] <= prev.vah : today.high[j] >= prev.val))
      if (back < 0) out.push(`Stayed ${where} the previous day's value area all day.`)
      else {
        out.push(`Came back into the previous day's value area at ${clock(today.minutes[back])}.`)
        let far = -1
        for (let j = back; j < n; j++)
          if (where === 'above' ? today.low[j] <= prev.val : today.high[j] >= prev.vah) {
            far = j
            break
          }
        const edge = where === 'above' ? `VAL ${price0(prev.val)}` : `VAH ${price0(prev.vah)}`
        out.push(far >= 0 ? `Then reached the far edge (previous ${edge}) at ${clock(today.minutes[far])}.` : `Did not reach the far edge (previous ${edge}).`)
      }
    } else {
      const hiOut = Math.max(...today.high) > prev.vah
      const loOut = Math.min(...today.low) < prev.val
      out.push(
        hiOut && loOut
          ? "Went both above the previous VAH and below the previous VAL."
          : hiOut
            ? 'Went above the previous VAH.'
            : loOut
              ? 'Went below the previous VAL.'
              : "Stayed inside the previous day's value area all day.",
      )
    }
    const mv = p.pocPrice - prev.pocPrice
    out.push(
      `POC ${price0(prev.pocPrice)} the previous day, ${price0(p.pocPrice)} now: ${
        Math.abs(mv) < p.row ? 'about the same' : mv > 0 ? `${price0(mv)} points higher` : `${price0(-mv)} points lower`
      }.`,
    )
  }
  out.push(`${today.complete ? 'Closed at' : `Now (${clock(today.minutes[n - 1])})`} ${price2(last)}, ${sideOf(last, p)} the day's value area.`)
  return out
}
