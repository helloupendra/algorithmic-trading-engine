/**
 * The flow chart (/markets/flow): the index candle by candle with the option
 * chain and the near-month future under each candle, from GET /api/OptionChain/flow.
 * The server does the arithmetic (OptionFlowMath.cs); this file names the
 * points, picks the strike and turns a run's legs into BUY / exit marks.
 * The score is a sample reading the owner asked to see, not a tested rule.
 */

import type { UTCTimestamp } from 'lightweight-charts'
import type { LivePosition, MarketSessionInfo, OptionChain } from './types'

/** A UTC instant as the chart's time: shifted to IST so the axis reads Indian time, as the other charts do. */
export const chartTime = (utc: string) => (Math.floor(new Date(utc).getTime() / 1000) + 19_800) as UTCTimestamp

/** The chart's panes, top to bottom. */
export const FLOW_PANES = ['price', 'volume', 'oiDelta', 'volDelta', 'score'] as const
export type FlowPane = (typeof FLOW_PANES)[number]

export type FlowTimeframe = 1 | 5 | 15
export const FLOW_TIMEFRAMES: readonly FlowTimeframe[] = [1, 5, 15]

/** "volume" | "fresh" | "oiDelta" | "volDelta" */
export type FlowPoint = 'volume' | 'fresh' | 'oiDelta' | 'volDelta'
export const FLOW_POINTS: readonly FlowPoint[] = ['volume', 'fresh', 'oiDelta', 'volDelta']

export interface FlowCandle {
  startUtc: string
  complete: boolean
  open: number
  high: number
  low: number
  close: number
  futureVolume: number | null
  volumeZ: number | null
  /** Units of OI times delta since the session's first capture; above zero favours calls. */
  oiDelta: number | null
  /** Units traded times delta in the candle; above zero favours calls. */
  volumeDelta: number | null
  oiChange: number | null
  callWall: number | null
  callWallOi: number | null
  putWall: number | null
  putWallOi: number | null
  pcr: number | null
  spot: number | null
  chainAtUtc: string | null
  call: FlowPoint[]
  put: FlowPoint[]
}

export interface FlowSession {
  underlying: string
  sessionDate: string
  expiryDate: string | null
  timeframe: FlowTimeframe
  serverUtc: string
  live: boolean
  indexSymbol: string | null
  futureSymbol: string | null
  lastCaptureUtc: string | null
  lastBarUtc: string | null
  dayOpen: number | null
  openingRangeHigh: number | null
  openingRangeLow: number | null
  strikeWindow: number
  reason: string | null
  candles: FlowCandle[]
}

/** Three or four points on one side: the sample's "strong" reading. */
export const STRONG_SCORE = 3
export const STRONG_VOLUME_Z = 0.5

/** The four questions. */
export const POINT_TEXT: Record<FlowPoint, { title: string; why: string }> = {
  volume: { title: 'Futures volume high?', why: "z ≥ 0.5 gives a point to the candle's direction" },
  fresh: { title: 'Fresh money in?', why: "the chain's OI rose and volume is not below normal" },
  oiDelta: { title: 'OI × Δ (since 09:15)', why: 'more puts written = support = CE' },
  volDelta: { title: 'Vol × Δ (this candle)', why: 'more call-side trading = CE' },
}

export function sideOf(candle: FlowCandle, point: FlowPoint): 'CE' | 'PE' | null {
  if (candle.call.includes(point)) return 'CE'
  if (candle.put.includes(point)) return 'PE'
  return null
}

/** The side with three or more points, if one has. */
export function strongSide(candle: FlowCandle): 'CE' | 'PE' | null {
  if (candle.call.length >= STRONG_SCORE) return 'CE'
  if (candle.put.length >= STRONG_SCORE) return 'PE'
  return null
}

/** Lakh (1e5) with one decimal and a sign: "+57.6 L". */
export function lakh(units: number | null | undefined, digits = 1): string {
  if (units == null || !Number.isFinite(units)) return '–'
  const v = units / 1e5
  const s = Math.abs(v).toLocaleString('en-IN', { minimumFractionDigits: digits, maximumFractionDigits: digits })
  return `${v > 0 ? '+' : v < 0 ? '−' : ''}${s} L`
}

/** Futures volume, short: "45.8K", "2.98 L". */
export function shortVolume(v: number | null | undefined): string {
  if (v == null) return '–'
  return v >= 1e5 ? `${(v / 1e5).toFixed(2)} L` : `${(v / 1e3).toFixed(1)}K`
}

export function signed(v: number | null | undefined, digits = 2): string {
  if (v == null || !Number.isFinite(v)) return '–'
  const s = Math.abs(v).toLocaleString('en-IN', { minimumFractionDigits: digits, maximumFractionDigits: digits })
  return `${v > 0 ? '+' : v < 0 ? '−' : ''}${s}`
}

export function rupees(v: number): string {
  // To the paisa first: (158.05 − 189.70) × 130 is −4,114.4999… in floating point, and the owner's figure is −₹4,115.
  return `${v < 0 ? '−' : '+'}₹${Math.round(Number(Math.abs(v).toFixed(2))).toLocaleString('en-IN')}`
}

/** "09:15" for a UTC instant, in IST. */
export function istClock(utc: string): string {
  const d = new Date(new Date(utc).getTime() + 19_800_000)
  return `${String(d.getUTCHours()).padStart(2, '0')}:${String(d.getUTCMinutes()).padStart(2, '0')}`
}

/**
 * What an empty chart says. `day` is the earlier day picked, null for today; `session` is the exchange's answer for
 * today, undefined until it is here. `waiting` is true while today's candles can still come, when "none were recorded"
 * would be false.
 */
export function flowEmpty(day: string | null, session: Pick<MarketSessionInfo, 'isTradingDay' | 'holidayName' | 'sessionOpenUtc' | 'sessionCloseUtc'> | undefined, nowMs: number): { text: string; waiting: boolean } {
  if (day != null) return { text: 'No candles were recorded on this day.', waiting: false }
  if (!session) return { text: 'No candles yet today.', waiting: true }
  if (!session.isTradingDay)
    return { text: `The market is closed today${session.holidayName ? ` (${session.holidayName})` : ''}. Pick an earlier day above.`, waiting: true }
  if (nowMs < Date.parse(session.sessionOpenUtc))
    return { text: `The market opens at ${istClock(session.sessionOpenUtc)}. The first candle appears here by itself; an earlier day can be picked above.`, waiting: true }
  if (nowMs < Date.parse(session.sessionCloseUtc)) return { text: "Waiting for today's first candle. It appears here by itself.", waiting: true }
  return { text: 'No candles were recorded today.', waiting: false }
}

export interface StrikePick {
  strike: number
  ltp: number | null
  /** Null in the money when the price is no more than the option's own worth: it moves point for point with the index. */
  delta: number | null
  iv: number | null
}

/**
 * The strike whose delta is nearest 0.6 on each side (about one strike in the
 * money): its premium moves about six rupees for every ten points of the index.
 *
 * Looked for from the money inwards, up to the first strike at 0.6 or more, and
 * never past it: delta only rises that way, so nothing deeper can be nearer.
 * In the money, a price with no delta counts as delta 1: on an expiry afternoon
 * the time value is gone, and no volatility gives such a price.
 * A strike far in the money that has not traded for hours carries a delta worked
 * out from its old price. On all four expiry days of Dec 2026 one of those was the
 * nearest to 0.6 after lunch, once 1,673 points from the index.
 */
export function pickStrikes(chain: OptionChain | null | undefined, target = 0.6): { call: StrikePick | null; put: StrikePick | null } {
  const sorted = [...(chain?.strikes ?? [])].sort((a, b) => a.strikePrice - b.strikePrice)
  const spot = chain?.spotPrice
  let atm = sorted.findIndex((s) => s.isAtTheMoney)
  if (atm < 0 && spot != null && spot > 0)
    atm = sorted.reduce((best, s, i) => (best < 0 || Math.abs(s.strikePrice - spot) < Math.abs(sorted[best].strikePrice - spot) ? i : best), -1)

  const from = (side: 'call' | 'put'): StrikePick | null => {
    let pick: StrikePick | null = null
    let nearest = Infinity
    for (let i = atm; i >= 0 && i < sorted.length; i += side === 'call' ? -1 : 1) {
      const { strikePrice: strike, [side]: leg } = sorted[i]
      if (!leg) continue
      const inTheMoney = spot != null && (side === 'call' ? strike < spot : strike > spot)
      if (leg.delta == null && !(inTheMoney && leg.lastTradedPrice)) continue
      const size = leg.delta == null ? 1 : Math.abs(leg.delta)
      if (Math.abs(size - target) < nearest) {
        nearest = Math.abs(size - target)
        pick = { strike, ltp: leg.lastTradedPrice, delta: leg.delta, iv: leg.impliedVolatility }
      }
      if (size >= target) break
    }
    return pick
  }
  return { call: from('call'), put: from('put') }
}

/** Whether a pick is near the delta asked for. On an expiry afternoon no strike is: they are all near 0 or 1. */
export const nearDelta = (pick: StrikePick, target = 0.6): boolean =>
  pick.delta != null && Math.abs(Math.abs(pick.delta) - target) <= 0.15

export interface FlowTrade {
  key: string
  label: string
  side: 'CE' | 'PE' | null
  strike: number | null
  entryUtc: string
  entryPrice: number
  exitUtc: string | null
  exitPrice: number | null
  /** Simple P&L: (exit − entry) × quantity for a buy, no charges. Null while open. */
  pnl: number | null
}

/**
 * A run's legs as marks for the chart: one per position, its P&L the plain
 * difference of the two prices times the quantity (the owner's rule: no
 * charges, no slippage).
 */
export function tradesOf(positions: readonly LivePosition[] | undefined): FlowTrade[] {
  return (positions ?? [])
    .filter((p) => p.entryPrice > 0 && p.openedUtc)
    .map((p) => {
      const strike = p.contract?.strike ?? null
      const type = p.contract?.optionType
      const side: FlowTrade['side'] = type === 'CE' || type === 'PE' ? type : null
      const sign = p.side === 'SELL' ? -1 : 1
      const pnl = p.exitPrice != null ? sign * (p.exitPrice - p.entryPrice) * p.quantity : null
      return {
        key: String(p.id),
        label: p.contract?.label ?? p.symbol,
        side,
        strike,
        entryUtc: p.openedUtc,
        entryPrice: p.entryPrice,
        exitUtc: p.closedUtc,
        exitPrice: p.exitPrice,
        pnl,
      }
    })
    .sort((a, b) => a.entryUtc.localeCompare(b.entryUtc))
}

/** The candle a moment falls in, by start time; -1 before the first. */
export function candleIndexAt(candles: readonly FlowCandle[], utc: string): number {
  const t = new Date(utc).getTime()
  let found = -1
  for (let i = 0; i < candles.length; i++) {
    if (new Date(candles[i].startUtc).getTime() <= t) found = i
    else break
  }
  return found
}
