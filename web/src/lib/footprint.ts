/**
 * Markets → Footprint: the shapes GET /api/Dhan/trades/footprint answers with,
 * and the small rules the page draws by.
 *
 * The server builds the bars from the trades recorder's rows
 * (DhanFootprint.cs): for each bar its OHLC, and at each price row the volume
 * buyers started and the volume sellers started, read from the quote the trade
 * met and, failing that, the last price move. This side only lays the rows out,
 * marks the diagonal imbalances and decides how often to ask again.
 */

import { istDayOf, minutesOf } from './marketHours'

/** The bar sizes the API builds, in minutes. */
export const FOOTPRINT_BAR_SIZES = [1, 3, 5, 15] as const

/** The price rows offered past the finest one (the contract's tick), in rupees. */
export const FOOTPRINT_STEPS = [0.5, 1, 2, 5] as const

/** The finest row when the day has no prices to read the tick from. */
const FALLBACK_TICK = 0.05

/** A diagonal imbalance: one side at least this many times the other side one row across. */
export const IMBALANCE_RATIO = 3

/** How often the page asks while the recorder runs. */
export const FOOTPRINT_LIVE_POLL_MS = 5_000

/** How often it asks on a trading day before the recorder has started. */
export const FOOTPRINT_WAIT_POLL_MS = 30_000

export interface FootprintLevel {
  /** The row's lowest price, rupees: it holds [price, price + step). */
  price: number
  buy: number
  sell: number
  /** Placed at this price with no side: the pre-open auction, or neither rule could tell. */
  unknown: number
}

export interface FootprintBar {
  startUtc: string
  open: number
  high: number
  low: number
  close: number
  volume: number
  buy: number
  sell: number
  unknown: number
  delta: number
  /** The point of control: the row with the most volume (the lowest of a tie). */
  poc: number
  packets: number
  mergedPackets: number
  mergedVolume: number
  /** Lowest price first; rows with no volume are left out. */
  levels: FootprintLevel[]
}

export interface FootprintTotals {
  /** Placed plus unplaced: what Dhan's day counter added over the window. */
  volume: number
  placed: number
  placedShare: number | null
  /** Counted by Dhan but never at a price: before the first packet, across a reconnect, a restarted count. */
  unplaced: number
  unplacedAtStart: number
  buy: number
  sell: number
  unknown: number
  delta: number
  byQuote: number
  byTick: number
  auction: number
  undecided: number
  packets: number
  mergedPackets: number
  mergedVolume: number
  mergedShare: number | null
  dayVolume: number | null
  firstUtc: string | null
  lastUtc: string | null
}

export interface FootprintLeg {
  symbol: string
  securityId: number
  fromIst: string
  untilIst: string
}

export interface FootprintRecorder {
  enabled: boolean
  recordingNow: boolean
  /** Only said for today: whether the derivatives trade, so the recorder has a plan. */
  tradingDay: boolean | null
  legs: FootprintLeg[] | null
}

export interface FootprintContract {
  securityId: number
  symbol: string
  firstUtc: string
  lastUtc: string
  rows: number
}

export interface Footprint {
  securityId: number | null
  symbol: string | null
  /** The IST session, "yyyy-mm-dd". */
  session: string
  fromUtc: string
  toUtc: string
  barMinutes: number
  step: number
  /** The finest step the day's prices move by; null with no trades. */
  tick: number | null
  asOfUtc: string | null
  truncated: boolean
  recorder: FootprintRecorder
  /** Sessions with recorded rows, newest first. */
  sessions: string[]
  /** The instruments recorded on the session, the latest first. */
  contracts: FootprintContract[]
  totals: FootprintTotals
  bars: FootprintBar[]
}

export interface FootprintQuery {
  /** "yyyy-mm-dd"; the API's today when null. */
  date: string | null
  barMinutes: number
  step: number
  securityId: number | null
}

export function footprintPath(q: FootprintQuery): string {
  const params = new URLSearchParams({ barMinutes: String(q.barMinutes), step: String(q.step) })
  if (q.date) params.set('date', q.date)
  if (q.securityId != null) params.set('securityId', String(q.securityId))
  return `/api/Dhan/trades/footprint?${params}`
}

/** The row a bar size starts with, as the API picks it: about twenty rows in a typical bar. */
export function defaultStep(barMinutes: number): number {
  return barMinutes <= 1 ? 0.5 : barMinutes <= 5 ? 1 : 2
}

/** A bar size from the address, or the default five minutes. */
export function readBarMinutes(text: string | null): number {
  const n = Number(text)
  return (FOOTPRINT_BAR_SIZES as readonly number[]).includes(n) ? n : 5
}

/** A price row from the address: a positive price in whole paise, up to ₹100; null otherwise. */
export function readStep(text: string | null): number | null {
  if (!text) return null
  const n = Number(text)
  if (!Number.isFinite(n) || n <= 0 || n > 100) return null
  const paise = Math.round(n * 100)
  return Math.abs(paise - n * 100) < 1e-6 ? paise / 100 : null
}

/** The rows offered: the contract's tick, then the coarser groupings. */
export function stepChoices(tick: number | null): number[] {
  const finest = tick && tick > 0 ? tick : FALLBACK_TICK
  return [finest, ...FOOTPRINT_STEPS.filter((s) => s > finest + 1e-9)]
}

/** Rupees to whole paise: the page lays rows out in integers so no row is lost to a rounding. */
export function toPaise(rupees: number): number {
  return Math.round(rupees * 100)
}

/** The rows from the day's highest row to its lowest, in paise; null with no bars. */
export function ladderRange(bars: readonly FootprintBar[]): { topPaise: number; bottomPaise: number } | null {
  let top = -Infinity
  let bottom = Infinity
  for (const bar of bars) {
    for (const level of bar.levels) {
      const p = toPaise(level.price)
      if (p > top) top = p
      if (p < bottom) bottom = p
    }
  }
  return Number.isFinite(top) ? { topPaise: top, bottomPaise: bottom } : null
}

export interface LevelMarks {
  /** Buying here at least IMBALANCE_RATIO times the selling one row below. */
  buy: boolean
  /** Selling here at least IMBALANCE_RATIO times the buying one row above. */
  sell: boolean
}

/**
 * A bar's diagonal imbalances, by row (paise). Buyers lift the offer, sellers
 * hit the bid, so the buying at a price is compared with the selling one row
 * below it, and the selling with the buying one row above. Only rows inside
 * the bar are compared: a bar's lowest row has no row below it to outweigh. A
 * side against an empty one counts, as any ratio over nothing does.
 */
export function diagonalImbalances(
  levels: readonly FootprintLevel[],
  stepPaise: number,
  ratio = IMBALANCE_RATIO,
): Map<number, LevelMarks> {
  const marks = new Map<number, LevelMarks>()
  if (levels.length === 0) return marks
  const at = new Map(levels.map((l) => [toPaise(l.price), l]))
  const low = Math.min(...at.keys())
  const high = Math.max(...at.keys())
  for (const [p, level] of at) {
    const below = p - stepPaise
    const above = p + stepPaise
    const buy = level.buy > 0 && below >= low && level.buy >= ratio * (at.get(below)?.sell ?? 0)
    const sell = level.sell > 0 && above <= high && level.sell >= ratio * (at.get(above)?.buy ?? 0)
    if (buy || sell) marks.set(p, { buy, sell })
  }
  return marks
}

/** A cell's fill opacity for its volume against the bar's busiest cell: faint to firm, never solid. */
export function cellOpacity(volume: number, max: number): number {
  if (volume <= 0 || max <= 0) return 0
  return 0.08 + 0.5 * Math.sqrt(Math.min(1, volume / max))
}

/** Whether recording stopped between two bars: their starts are more than a bar apart. */
export function gapBefore(bars: readonly FootprintBar[], i: number, barMinutes: number): boolean {
  if (i <= 0 || i >= bars.length) return false
  return Date.parse(bars[i].startUtc) - Date.parse(bars[i - 1].startUtc) > barMinutes * 60_000
}

/**
 * How often to ask again: every few seconds while the recorder runs, every
 * half minute on a trading day before its last leg ends (so the first bars
 * appear on their own), and not at all for a past day that was picked. A page
 * left open on "today" overnight, or whose request failed, asks every half
 * minute and so comes to the new day by itself.
 */
export function footprintPollMs(data: Footprint | undefined, nowMs: number, asked: string | null = null): number | false {
  if (!data) return FOOTPRINT_WAIT_POLL_MS
  if (data.recorder.recordingNow) return FOOTPRINT_LIVE_POLL_MS
  if (asked == null && istDayOf(nowMs) !== data.session) return FOOTPRINT_WAIT_POLL_MS
  if (data.recorder.tradingDay !== true || !data.recorder.enabled || istDayOf(nowMs) !== data.session) return false
  const legs = data.recorder.legs ?? []
  if (legs.length === 0) return false
  const until = Math.max(...legs.map((l) => minutesOf(l.untilIst)))
  return istMinutes(nowMs) < until ? FOOTPRINT_WAIT_POLL_MS : false
}

/**
 * The session to show instead of the one asked for, when the page opened on
 * today and today has nothing to show and never will (not a trading day, or the
 * recorder is off): the newest session with rows. Null to stay.
 */
export function fallbackSession(data: Footprint): string | null {
  if (data.bars.length > 0) return null
  const waiting = data.recorder.enabled && data.recorder.tradingDay === true
  if (waiting) return null
  return data.sessions.find((s) => s !== data.session) ?? null
}

/** "Mon 7 Dec 2026" for a session date "yyyy-mm-dd". */
export function sessionLabel(day: string): string {
  const d = new Date(`${day}T00:00:00Z`)
  if (Number.isNaN(d.getTime())) return day
  return `${WEEKDAYS[d.getUTCDay()]} ${d.getUTCDate()} ${MONTHS[d.getUTCMonth()]} ${d.getUTCFullYear()}`
}

const WEEKDAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

/** "09:15" IST for an instant. */
export function istHm(iso: string): string {
  const m = istMinutes(Date.parse(iso))
  return `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`
}

/** "41%", "0.4%", "—": a share as the page writes it. */
export function percentText(share: number | null | undefined): string {
  if (share == null || !Number.isFinite(share)) return '—'
  const pct = share * 100
  // A sliver at either end keeps its decimal, so "100%" and "0%" only ever mean all and none.
  if (pct > 0 && pct < 1) return `${(Math.ceil(pct * 10) / 10).toFixed(1)}%`
  if (pct > 99 && pct < 100) return `${(Math.floor(pct * 10) / 10).toFixed(1)}%`
  return `${Math.round(pct)}%`
}

/** A part of a whole as a share, null when there is no whole. */
export function shareOf(part: number, whole: number): number | null {
  return whole > 0 ? part / whole : null
}

/** A row step as the controls write it, without trailing zeros: "0.1", "0.05", "1". */
export function stepLabel(step: number): string {
  return Number.isInteger(step) ? String(step) : String(Number(step.toFixed(2)))
}

function istMinutes(ms: number): number {
  const d = new Date(ms + 330 * 60_000)
  return d.getUTCHours() * 60 + d.getUTCMinutes()
}
