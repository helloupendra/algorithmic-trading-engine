/**
 * The flow chart (/markets/flow): the index candle by candle with the option
 * chain and the near-month future under each candle, from GET /api/OptionChain/flow.
 * The server does the arithmetic (OptionFlowMath.cs); this file names the
 * points, picks the strike and turns a run's legs into BUY / exit marks.
 * The score is a sample reading the owner asked to see, not a tested rule.
 */

import type { UTCTimestamp } from 'lightweight-charts'
import type { LivePosition, OptionChain } from './types'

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

/** The four questions, in the owner's words. */
export const POINT_TEXT: Record<FlowPoint, { title: string; why: string }> = {
  volume: { title: 'Futures volume tez?', why: 'z ≥ 0.5 ho to candle ki disha ko point' },
  fresh: { title: 'Naya paisa aaya?', why: 'chain ka OI badha aur volume normal se kam nahi' },
  oiDelta: { title: 'OI × Δ (09:15 se)', why: 'puts zyada likhe = support = CE' },
  volDelta: { title: 'Vol × Δ (is candle)', why: 'call side ki trading zyada = CE' },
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

export interface StrikePick {
  strike: number
  ltp: number | null
  delta: number
  iv: number | null
}

/**
 * The strike whose delta is nearest 0.6 on each side (about one strike in the
 * money): its premium moves about six rupees for every ten points of the index.
 */
export function pickStrikes(chain: OptionChain | null | undefined, target = 0.6): { call: StrikePick | null; put: StrikePick | null } {
  let call: StrikePick | null = null
  let put: StrikePick | null = null
  for (const s of chain?.strikes ?? []) {
    const c = s.call
    if (c?.delta != null && (call == null || Math.abs(Math.abs(c.delta) - target) < Math.abs(Math.abs(call.delta) - target)))
      call = { strike: s.strikePrice, ltp: c.lastTradedPrice, delta: c.delta, iv: c.impliedVolatility }
    const p = s.put
    if (p?.delta != null && (put == null || Math.abs(Math.abs(p.delta) - target) < Math.abs(Math.abs(put.delta) - target)))
      put = { strike: s.strikePrice, ltp: p.lastTradedPrice, delta: p.delta, iv: p.impliedVolatility }
  }
  return { call, put }
}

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
