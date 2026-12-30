/**
 * Which side is stronger in NIFTY's future now, read from what the desk
 * already records: five yes/no questions, each a vote for the buying side
 * (+1), the selling side (-1) or neither (0). Three votes one way is a strong
 * side. Pure and replayable: a reading uses only what had closed by its
 * minute, so the page can show the whole day's readings and what came after
 * each. It describes the market up to that minute; how often it said what came
 * next is in SIDE_RECORD, measured with this file's own code.
 */

import type { OptionChain, OptionChainLeg } from './types'
import { price0, type VpSession } from './volumeProfile'

export type SideVote = -1 | 0 | 1
export type SideKey = 'now' | 'day' | 'average' | 'value' | 'oi'
export const SIDE_KEYS: readonly SideKey[] = ['now', 'day', 'average', 'value', 'oi']

/** Five minutes of the future's volume by the side that started it. */
export interface DeltaBar {
  /** Minutes from 09:15 IST. */
  m0: number
  buy: number
  sell: number
}

/** The chain's OI × delta since 09:15, known at the end of a candle. */
export interface OiPoint {
  m1: number
  oiDelta: number
}

export interface ValueArea {
  vah: number
  val: number
}

export interface SideReading {
  /** Minutes from 09:15 IST; every bar before it has closed. */
  minute: number
  price: number
  /** null: not recorded, so no vote. */
  votes: Record<SideKey, SideVote | null>
  score: number
  side: 'buy' | 'sell' | null
  strong: boolean
  /** (buying − selling) ÷ both, over the last 15 minutes and since the open. */
  nowShare: number | null
  dayShare: number | null
  /** The future's move over the last 15 minutes. */
  move: number
  /** The day's average traded price, by volume. */
  average: number
  high: number
  low: number
  open: number
  /** How many times price crossed the day's average since 09:20. */
  crosses: number
  oiDelta: number | null
}

export const READ_EVERY = 5
export const LOOKBACK = 15
export const STRONG_VOTES = 3
export const NOW_SHARE = 0.1
export const DAY_SHARE = 0.05
/** Within this part of the day's range of the average price is at the average. */
export const AVERAGE_BAND = 0.1

const vote = (v: number | null, band: number): SideVote | null => (v == null ? null : v > band ? 1 : v < -band ? -1 : 0)

function share(bars: readonly DeltaBar[], from: number, to: number): number | null {
  let buy = 0
  let sell = 0
  for (const b of bars)
    if (b.m0 >= from && b.m0 < to) {
      buy += b.buy
      sell += b.sell
    }
  return buy + sell > 0 ? (buy - sell) / (buy + sell) : null
}

/** The readings at every fifth minute from 09:30, oldest first, up to the last minute recorded. */
export function sideReadings(s: VpSession, previous: ValueArea | null, delta: readonly DeltaBar[], oi: readonly OiPoint[]): SideReading[] {
  const out: SideReading[] = []
  const n = s.minutes.length
  if (!n) return out
  const last = s.minutes[n - 1] + 1
  let i = 0
  let traded = 0
  let paid = 0
  let high = -Infinity
  let low = Infinity
  let crosses = 0
  let above: boolean | null = null
  const closes: { m: number; c: number }[] = []
  for (let minute = LOOKBACK; minute <= last; minute += READ_EVERY) {
    for (; i < n && s.minutes[i] < minute; i++) {
      high = Math.max(high, s.high[i])
      low = Math.min(low, s.low[i])
      traded += s.volume[i]
      paid += s.volume[i] * ((s.high[i] + s.low[i] + s.close[i]) / 3)
      closes.push({ m: s.minutes[i], c: s.close[i] })
      if (s.minutes[i] >= 5 && traded > 0) {
        const now = s.close[i] > paid / traded
        if (above != null && now !== above) crosses++
        above = now
      }
    }
    if (!closes.length || traded <= 0) continue
    const price = closes[closes.length - 1].c
    const before = closes.findLast((x) => x.m < minute - LOOKBACK)?.c ?? s.open[0]
    const average = paid / traded
    const nowShare = share(delta, minute - LOOKBACK, minute)
    const dayShare = share(delta, 0, minute)
    const oiDelta = oi.findLast((p) => p.m1 <= minute && p.m1 > minute - LOOKBACK)?.oiDelta ?? null
    const votes: SideReading['votes'] = {
      now: vote(nowShare, NOW_SHARE),
      day: vote(dayShare, DAY_SHARE),
      average: vote(price - average, AVERAGE_BAND * (high - low)),
      value: previous ? (price > previous.vah ? 1 : price < previous.val ? -1 : 0) : null,
      oi: vote(oiDelta, 0),
    }
    const score = SIDE_KEYS.reduce((a, k) => a + (votes[k] ?? 0), 0)
    out.push({
      minute,
      price,
      votes,
      score,
      side: score >= 2 ? 'buy' : score <= -2 ? 'sell' : null,
      strong: Math.abs(score) >= STRONG_VOTES,
      nowShare,
      dayShare,
      move: price - before,
      average,
      high,
      low,
      open: s.open[0],
      crosses,
      oiDelta,
    })
  }
  return out
}

/**
 * How the strong readings did, by this file's own code at every quarter hour
 * from 09:45 to 14:45 (study of 31 Dec 2026). The two years have no recorded
 * buyer and seller split and no chain: a minute that closed higher counted as
 * buying, and the OI vote was missing. The recorded days have all five votes.
 */
export const SIDE_RECORD = {
  days: 492,
  from: '24 Dec 2024',
  to: '23 Dec 2026',
  readings: 4285,
  right: 49.8,
  points: 0.2,
  recorded: { days: 16, from: '8', to: '30 Dec 2026', readings: 194, right: 53.1, points: 2.3 },
} as const

export const SIDE_TEXT: Record<SideKey, { title: string; how: string }> = {
  now: { title: 'Last 15 minutes', how: 'Who started more of the volume, buyers or sellers, past 10%' },
  day: { title: 'Since the open', how: 'The same for the whole day so far, past 5%' },
  average: { title: "The day's average price", how: 'Above it buyers are ahead, below it sellers' },
  value: { title: "Yesterday's value area", how: 'Above its top buyers are ahead, under its bottom sellers' },
  oi: { title: 'Option chain', how: 'More puts written since 09:15 holds price up, more calls holds it down' },
}

/** "Selling side is strong", for a reading. */
export function sideTitle(r: SideReading): string {
  if (!r.side) return 'No side is ahead'
  return `${r.side === 'buy' ? 'Buying' : 'Selling'} side is ${r.strong ? 'strong' : 'slightly ahead'}`
}

/** "4 of 5 checks say selling", with what the others say. */
export function voteCount(r: SideReading): string {
  const known = SIDE_KEYS.filter((k) => r.votes[k] != null)
  const buy = known.filter((k) => r.votes[k] === 1).length
  const sell = known.filter((k) => r.votes[k] === -1).length
  const missing = SIDE_KEYS.length - known.length
  return `${buy} buying, ${sell} selling, ${known.length - buy - sell} neither${missing ? `, ${missing} not recorded` : ''}`
}

/** Past this share, volume pushing one way while price went the other is worth saying. */
export const PUSH_SHARE = 0.15
/** Still within this part of the day's range of the open, from this minute on: choppy so far. */
export const CHOP_DISTANCE = 0.3
export const CHOP_FROM = 120

const points = (v: number) => `${price0(Math.abs(v))} point${Math.round(Math.abs(v)) === 1 ? '' : 's'}`

/** What is going on at a reading, in plain sentences: only what had happened by then. */
export function sceneOf(r: SideReading): string[] {
  const out: string[] = []
  const moved = Math.round(r.move) === 0 ? 'price stayed where it was' : `price ${r.move > 0 ? 'rose' : 'fell'} ${points(r.move)}`
  if (r.nowShare != null) {
    const buyers = r.nowShare > 0
    const pct = Math.round(50 + Math.abs(r.nowShare) * 50)
    const who = buyers ? 'Buyers' : 'Sellers'
    const against = buyers ? r.move <= 0 : r.move >= 0
    if (Math.abs(r.nowShare) < NOW_SHARE) out.push(`Buyers and sellers were about even in the last 15 minutes, and ${moved}.`)
    else if (Math.abs(r.nowShare) >= PUSH_SHARE && against)
      out.push(`${who} started ${pct}% of the last 15 minutes' volume, yet ${moved}: ${buyers ? 'someone is selling into it' : 'someone is buying it up'}.`)
    else out.push(`${who} started ${pct}% of the last 15 minutes' volume, and ${moved}.`)
  } else out.push(`In the last 15 minutes ${moved}.`)
  const range = r.high - r.low
  const fromOpen = r.price - r.open
  if (r.minute >= CHOP_FROM && range > 0 && Math.abs(fromOpen) <= CHOP_DISTANCE * range)
    out.push(`Choppy so far: the day has covered ${points(range)}, but price is only ${points(fromOpen)} from the open and has crossed the day's average ${r.crosses} time${r.crosses === 1 ? '' : 's'}.`)
  else if (range > 0) out.push(`Price is ${points(fromOpen)} ${fromOpen >= 0 ? 'above' : 'below'} the open, in a day of ${points(range)}.`)
  return out
}

export type Movement = 'up' | 'down' | 'sideways'

/** Where the day has gone by a reading: away from its open and beyond its average price the same way, or neither. */
export function movementOf(r: SideReading): Movement {
  const range = r.high - r.low
  const fromOpen = r.price - r.open
  if (range <= 0 || Math.abs(fromOpen) <= CHOP_DISTANCE * range) return 'sideways'
  if (fromOpen > 0) return r.price > r.average ? 'up' : 'sideways'
  return r.price < r.average ? 'down' : 'sideways'
}

export type TradeSide = 'CE' | 'PE'
/** The option a side buys: calls with the buyers, puts with the sellers. */
export const optionOf = (side: 'buy' | 'sell'): TradeSide => (side === 'buy' ? 'CE' : 'PE')

/** The signal of a reading: a side only when it is strong, else wait (and which way it leans, if any). */
export function signalOf(r: SideReading): { trade: TradeSide | null; lean: TradeSide | null } {
  const option = r.side ? optionOf(r.side) : null
  return r.strong ? { trade: option, lean: null } : { trade: null, lean: option }
}

/** The reading standing when a bar that ends at `end` closed; null outside the readings. */
export function readingAt(readings: readonly SideReading[], end: number): SideReading | null {
  return readings.findLast((r) => r.minute <= end && r.minute > end - READ_EVERY) ?? null
}

/** The minutes the signal took a side it was not on last: a pause on "wait" and back to the same side is not a turn. */
export function signalTurns(readings: readonly SideReading[]): { minute: number; trade: TradeSide }[] {
  const out: { minute: number; trade: TradeSide }[] = []
  for (const r of readings) {
    const { trade } = signalOf(r)
    if (trade && trade !== out[out.length - 1]?.trade) out.push({ minute: r.minute, trade })
  }
  return out
}

/** Since when the signal has said what it says at `index`, without a break. */
export function sinceMinute(readings: readonly SideReading[], index: number): number {
  const now = signalOf(readings[index]).trade
  let i = index
  while (i > 0 && signalOf(readings[i - 1]).trade === now) i--
  return readings[i].minute
}

/** The minutes the record is measured at: every quarter hour from 09:45 to 14:45. */
export const isMark = (minute: number) => minute >= 30 && minute <= 330 && minute % 15 === 0
export const AFTER = 30

/** What price did in the half hour after a reading, in the reading's direction; null while it is not over. */
export function afterwards(readings: readonly SideReading[], i: number): number | null {
  const r = readings[i]
  const later = readings.find((q) => q.minute === r.minute + AFTER)
  return later && r.side ? (later.price - r.price) * (r.side === 'buy' ? 1 : -1) : null
}

/** The day's strong readings at the marks whose half hour is over, and how many price followed. */
export function tally(readings: readonly SideReading[]): { strong: number; right: number } {
  let strong = 0
  let right = 0
  readings.forEach((r, i) => {
    if (!r.strong || !isMark(r.minute)) return
    const a = afterwards(readings, i)
    if (a == null) return
    strong++
    if (a > 0) right++
  })
  return { strong, right }
}

/** The average distance price covered in half an hour, up to a reading; null before 10:00. */
export function usualMove(readings: readonly SideReading[], upto: number): number | null {
  const moves: number[] = []
  for (const r of readings) {
    if (r.minute > upto) break
    const before = readings.find((q) => q.minute === r.minute - AFTER)
    if (before) moves.push(Math.abs(r.price - before.price))
  }
  return moves.length ? moves.reduce((a, b) => a + b, 0) / moves.length : null
}

/** The charges of buying and selling one lot at this premium, rupees: the rates of the engine's core/charges.py, without its slippage. */
export function roundTripCharges(premium: number, lotSize: number): number {
  const turnover = premium * lotSize
  const brokerage = 40
  const exchange = (2 * turnover * 0.03503) / 100
  const sebi = (2 * turnover * 0.0001) / 100
  return brokerage + (turnover * 0.15) / 100 + exchange + sebi + (turnover * 0.003) / 100 + (brokerage + exchange + sebi) * 0.18
}

export interface StrikeRow {
  strike: number
  type: 'CE' | 'PE'
  /** One strike in the money, at the money, one strike out. */
  place: 'ITM' | 'ATM' | 'OTM'
  /** What a buyer pays: the ask, or the last price without one. */
  premium: number
  lotCost: number
  delta: number
  /** How far NIFTY must go this way in half an hour to earn back the spread, the charges and the time value; null without a quote. */
  needed: number | null
}

/**
 * The strikes for a side, nearest expiry: the one in the money first, which is
 * what the desk's own strategies buy. Time value is the chain's daily decay
 * spread over the session's half hours.
 */
export function strikesFor(chain: OptionChain | null | undefined, side: 'buy' | 'sell', lotSize: number): StrikeRow[] {
  const sorted = [...(chain?.strikes ?? [])].sort((a, b) => a.strikePrice - b.strikePrice)
  const atm = sorted.findIndex((s) => s.isAtTheMoney)
  if (atm < 0) return []
  const type = side === 'buy' ? 'CE' : 'PE'
  const out: StrikeRow[] = []
  for (const [place, step] of [['ITM', -1], ['ATM', 0], ['OTM', 1]] as const) {
    const s = sorted[atm + (type === 'CE' ? step : -step)]
    const leg: OptionChainLeg | null | undefined = type === 'CE' ? s?.call : s?.put
    const premium = leg?.askPrice || leg?.lastTradedPrice
    if (!s || !leg || !premium || !leg.delta) continue
    const spread = leg.askPrice && leg.bidPrice ? Math.max(0, leg.askPrice - leg.bidPrice) : null
    const cost = spread == null ? null : spread + roundTripCharges(premium, lotSize) / lotSize + Math.abs(leg.theta ?? 0) / 12.5
    out.push({ strike: s.strikePrice, type, place, premium, lotCost: premium * lotSize, delta: Math.abs(leg.delta), needed: cost == null ? null : cost / Math.abs(leg.delta) })
  }
  return out
}
