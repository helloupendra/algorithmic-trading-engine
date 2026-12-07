/**
 * "Today in plain words": the chain page's numbers said as three to five
 * sentences, each pointing at the tab that shows it in detail.
 *
 * Facts only. No sentence says what to trade. A number the page does not have
 * is said to be "not recorded", and a reading still loading is left out rather
 * than guessed at.
 */

import type { ChainViewKey } from './optionChain'
import { compactIndian, istTime } from './optionChain'
import { dayLabel } from './straddle'
import type { StraddleBand } from './chainMetrics'

export interface PlainWordsInput {
  underlying: string
  /** Whether the chain on screen is today's (live, or today's last capture). */
  today: boolean
  spot: number | null
  supportStrike: number | null
  supportOi: number | null
  resistanceStrike: number | null
  resistanceOi: number | null
  /** The ATM straddle at its last trades, as the Levels tab prints it. */
  move: { points: number; percent: number; strike: number } | null
  /** "yyyy-mm-dd". */
  expiryDate: string | null
  /** Undefined while it loads: the sentence is left out. */
  band: StraddleBand | undefined
  /** Our ATM IV now and at the session's first priced minute; undefined while it loads. */
  iv: { now: number | null; open: number | null; openUtc: string | null } | undefined
  callOiChange: number | null
  putOiChange: number | null
}

export interface PlainSentence {
  text: string
  /** The tab that shows the detail. */
  view: ChainViewKey
}

function price(value: number, digits = 0): string {
  return value.toLocaleString('en-IN', { minimumFractionDigits: digits, maximumFractionDigits: digits })
}

function oi(value: number): string {
  return compactIndian(Math.abs(value))
}

function expiryName(iso: string): string {
  const [, m, d] = iso.split('-').map(Number)
  const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
  return `${d} ${months[m - 1]}`
}

/** The walls: where the most puts and calls are written. */
function levels(i: PlainWordsInput): string {
  const head = i.spot != null && i.spot > 0 ? `${i.underlying} is at ${price(i.spot, 2)}.` : `${i.underlying}'s spot is not recorded.`
  const put =
    i.supportStrike != null
      ? `the most put open interest is at ${price(i.supportStrike)}${i.supportOi != null ? ` (${oi(i.supportOi)})` : ''}, read as a floor put sellers defend`
      : 'the strike with the most put open interest is not recorded'
  const call =
    i.resistanceStrike != null
      ? `the most call open interest is at ${price(i.resistanceStrike)}${i.resistanceOi != null ? ` (${oi(i.resistanceOi)})` : ''}, read as a ceiling`
      : 'the strike with the most call open interest is not recorded'
  return `${head} ${put[0].toUpperCase()}${put.slice(1)}; ${call}.`
}

/** The move the ATM straddle prices to expiry. */
function straddle(i: PlainWordsInput): string {
  if (!i.move) return 'The ATM straddle is not recorded in this capture: one of its two sides has no last trade.'
  const by = i.expiryDate ? ` by the ${expiryName(i.expiryDate)} expiry` : ' by expiry'
  return (
    `The ATM ${price(i.move.strike)} straddle costs ${price(i.move.points, 2)}: the market prices a move of about ` +
    `±${price(Math.round(i.move.points))} points (${i.move.percent.toFixed(2)}%)${by}.`
  )
}

/** The day's straddle band, or why there is none. */
function band(i: PlainWordsInput, b: StraddleBand): string | null {
  const whose = i.today ? "Today's" : `${dayLabel(b.date)}'s`
  if (b.state === 'pending') return `${whose} straddle band is set from the 09:30 IST straddle; it is not 09:30 yet.`
  if (b.state !== 'set' || b.upper == null || b.lower == null || b.expectedMove == null) {
    return `${whose} straddle band is not recorded${b.reason ? `: ${b.reason.replace(/\.$/, '')}` : ''}.`
  }

  const parts = [
    `${whose} straddle band, set at 09:30, is ${price(b.lower)}–${price(b.upper)} ` +
      `(±${b.multiple.toFixed(2)} × E, E = ${price(b.expectedMove, 1)} points); in the research the index stayed inside it for the rest of the session on about 80% of days.`,
  ]
  if (b.expiryDay && b.wideLower != null && b.wideUpper != null && b.wideMultiple != null) {
    parts.push(`It is expiry day, when the wider ±${b.wideMultiple.toFixed(2)} × E band (${price(b.wideLower)}–${price(b.wideUpper)}) is the one that held.`)
  }

  const broke = [
    b.brokeAboveUtc ? `above its top at ${istTime(b.brokeAboveUtc)} IST` : null,
    b.brokeBelowUtc ? `below its bottom at ${istTime(b.brokeBelowUtc)} IST` : null,
  ].filter((s): s is string => s != null)
  if (broke.length > 0) {
    const which = b.expiryDay ? 'the wide band' : 'the band'
    parts.push(`The index traded ${broke.join(' and ')}, breaking ${which}.`)
  } else if (b.highSinceSet != null && b.lowSinceSet != null) {
    parts.push(`Since 09:30 it has stayed inside (high ${price(b.highSinceSet, 2)}, low ${price(b.lowSinceSet, 2)}).`)
  }
  return parts.join(' ')
}

/** Our ATM IV against the session's first priced minute. */
function iv(iv: NonNullable<PlainWordsInput['iv']>): string {
  if (iv.now == null) return 'Our ATM IV is not recorded for this minute.'
  const now = `${iv.now.toFixed(1)}%`
  if (iv.open == null) return `Our ATM IV is ${now}.`
  const change = iv.now - iv.open
  const at = iv.openUtc ? ` at ${istTime(iv.openUtc)}` : ''
  if (Math.abs(change) < 0.1) return `Our ATM IV is ${now}, about where the session began (${iv.open.toFixed(1)}%${at}).`
  const way = change < 0 ? 'down' : 'up'
  const meaning = change < 0 ? 'less' : 'more'
  return (
    `Our ATM IV is ${now}, ${way} ${Math.abs(change).toFixed(1)} points since the session began (${iv.open.toFixed(1)}%${at}): ` +
    `options are pricing in ${meaning} movement than they were then.`
  )
}

/** Which side's open interest has moved more since the open. */
function flow(i: PlainWordsInput): string {
  const { callOiChange: calls, putOiChange: puts } = i
  if (calls == null || puts == null) return "The change in open interest since the open is not recorded."
  const side = (name: string, v: number) =>
    v === 0 ? `${name} OI is unchanged` : `${name} OI is ${v > 0 ? 'up' : 'down'} ${oi(v)}`
  const head = `Since the open, ${side('put', puts)} and ${side('call', calls)}`
  if (puts > 0 && calls > 0) {
    const bigger = Math.max(puts, calls)
    const smaller = Math.min(puts, calls)
    if (bigger < smaller * 1.1) return `${head}: both sides are building at about the same pace.`
    return `${head}: ${puts > calls ? 'puts' : 'calls'} are building faster than ${puts > calls ? 'calls' : 'puts'}.`
  }
  if (puts < 0 && calls < 0) return `${head}: both sides are unwinding.`
  if (puts > 0 && calls < 0) return `${head}: puts are building while calls unwind.`
  if (calls > 0 && puts < 0) return `${head}: calls are building while puts unwind.`
  return `${head}.`
}

export function plainWords(i: PlainWordsInput): PlainSentence[] {
  const out: PlainSentence[] = [
    { text: levels(i), view: 'levels' },
    { text: straddle(i), view: 'straddle' },
  ]
  if (i.band) {
    const text = band(i, i.band)
    if (text) out.push({ text, view: 'heatmap' })
  }
  if (i.iv) out.push({ text: iv(i.iv), view: 'vol' })
  out.push({ text: flow(i), view: 'heatmap' })
  return out
}

/** The card's title: today's, or the day and minute it reads. */
export function plainWordsTitle(today: boolean, shownDay: string, asOfUtc: string | null | undefined): string {
  if (today && !asOfUtc) return 'Today in plain words'
  return `${dayLabel(shownDay)}${asOfUtc ? ` ${istTime(asOfUtc)}` : ''} in plain words`
}
