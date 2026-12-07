/**
 * The chain priced by the platform once a minute (GET /api/OptionChain/
 * volatility, /heatmap, /band, /gaps and /alerts): the shapes the API answers
 * with, and the pure rules the Volatility, OI heat-map and Alerts tabs, the gap
 * banner and the straddle band on the main chart draw from. Kept apart from
 * the components so each rule is pinned by chainMetrics.test.ts.
 *
 * IVs are in percent. Every instant is UTC as the API sends it; what the
 * reader sees is IST.
 */

import { istDate, istTime } from './optionChain'
import { dayLabel } from './straddle'
import { UNDERLYING_SYMBOL } from './analysis'

// --- the API's shapes ------------------------------------------------------------

export interface ChainMinute {
  minuteUtc: string
  capturedUtc: string
  /** "dhan", "fyers", or "history" for a minute filled from Dhan's 1-minute option history. */
  source: string
  spotPrice: number
  forward: number
  /** "parity", "parity-ltp" or "spot". */
  forwardBasis: string
  forwardStrikes: number
  daysToExpiry: number
  atmStrike: number | null
  atmIv: number | null
  atmCallIv: number | null
  atmPutIv: number | null
  vendorAtmIv: number | null
  straddlePrice: number | null
  straddleBasis: string | null
  skew25: number | null
  pcr: number | null
  maxPain: number | null
  callWall: number | null
  putWall: number | null
  strikeCount: number
  pricedStrikeCount: number
}

export interface ChainSmileStrike {
  strike: number
  iv: number | null
  callIv: number | null
  putIv: number | null
  callVendorIv: number | null
  putVendorIv: number | null
  callPrice: number | null
  putPrice: number | null
  callDelta: number | null
  putDelta: number | null
  gamma: number | null
  vega: number | null
  theta: number | null
  callOi: number | null
  putOi: number | null
}

export interface ChainTermPoint {
  expiryDate: string
  minuteUtc: string
  daysToExpiry: number
  forward: number
  forwardBasis: string
  atmStrike: number | null
  atmIv: number | null
  vendorAtmIv: number | null
  straddlePrice: number | null
  skew25: number | null
  source: string
}

export interface ChainVolatility {
  underlying: string
  expiryDate: string | null
  sessionDate: string | null
  serverUtc: string
  lotSize: number | null
  minute: ChainMinute | null
  smile: ChainSmileStrike[]
  term: ChainTermPoint[]
  day: ChainMinute[]
}

export interface ChainHeatmapColumn {
  minuteUtc: string
  source: string
  spotPrice: number
  forward: number
  callOi: (number | null)[]
  putOi: (number | null)[]
  callOiChange: (number | null)[]
  putOiChange: (number | null)[]
}

export interface ChainHeatmap {
  underlying: string
  expiryDate: string | null
  sessionDate: string | null
  serverUtc: string
  lotSize: number | null
  strikes: number[]
  columns: ChainHeatmapColumn[]
}

export interface StraddleBand {
  underlying: string
  date: string
  expiryDate: string | null
  /** "set", "pending" (before 09:30) or "unavailable". */
  state: string
  reason: string | null
  setAtUtc: string | null
  source: string | null
  spotAtSet: number | null
  spotBasis: string | null
  atmStrike: number | null
  straddle: number | null
  sessionsToExpiry: number | null
  expectedMove: number | null
  multiple: number
  upper: number | null
  lower: number | null
  expiryDay: boolean
  wideMultiple: number | null
  wideUpper: number | null
  wideLower: number | null
  highSinceSet: number | null
  lowSinceSet: number | null
  barsThroughUtc: string | null
  breakMultiple?: number | null
  breakUpper?: number | null
  breakLower?: number | null
  brokeAboveUtc?: string | null
  brokeBelowUtc?: string | null
}

export type GapKind = 'missing' | 'thin' | 'stalled' | 'history'

export interface ChainGapWindow {
  kind: GapKind | string
  fromUtc: string
  toUtc: string
  minutes: number
  strikes: number | null
}

export interface ChainGaps {
  underlying: string
  date: string
  expiryDate: string | null
  serverUtc: string
  isTradingDay: boolean
  marketOpen: boolean
  sessionOpenUtc: string | null
  sessionCloseUtc: string | null
  captures: number
  expectedMinutes: number
  recordedMinutes: number
  missingMinutes: number
  typicalStrikes: number | null
  lastCaptureUtc: string | null
  stalledSinceUtc: string | null
  stalled: boolean
  windows: ChainGapWindow[]
  historyMinutes: number
  historyWindows: ChainGapWindow[]
}

export interface ChainAlertSettings {
  bandBreak: boolean
  ivJump: boolean
  ivJumpPoints: number
  ivJumpMinutes: number
  oiSurge: boolean
  oiSurgePercent: number
  oiSurgeSidePercent: number
  oiSurgeMinutes: number
  oiSurgeStrikes: number
  recorderStall: boolean
  recorderStallMinutes: number
  telegram: boolean
  underlyings: string[]
}

export interface ChainAlertEvent {
  id: number
  occurredUtc: string
  underlying: string
  /** "band-break", "iv-jump", "oi-surge" or "recorder-stall". */
  kind: string
  severity: string
  title: string
  message: string
  deliveredToTelegram: boolean
  detail: Record<string, unknown> | null
}

export interface ChainAlerts {
  settings: ChainAlertSettings
  settingsProblem: string | null
  canEdit: boolean
  serviceEnabled: boolean
  lastScanUtc: string | null
  lastError: string | null
  lastErrorUtc: string | null
  telegramConfigured: boolean
  /** "trades" or "system". */
  marketChannel: string
  maxMessages: number
  messageWindowMinutes: number
  telegramSent: number
  telegramSuppressed: number
  lastTelegramProblem: string | null
  events: ChainAlertEvent[]
}

// --- instants --------------------------------------------------------------------

/**
 * An instant from the API as milliseconds. A stamp without a zone is UTC (a
 * .NET DateTime that lost its kind on the way), never the browser's local
 * time, which would move it by five and a half hours on an Indian desk.
 */
export function utcMs(iso: string | null | undefined): number {
  if (!iso) return Number.NaN
  const zoned = /([zZ]|[+-]\d{2}:?\d{2})$/.test(iso) ? iso : `${iso}Z`
  return Date.parse(zoned)
}

/** The same instant as an ISO string with its zone, for the helpers that take one. */
export function utcIso(iso: string | null | undefined): string | null {
  const ms = utcMs(iso)
  return Number.isNaN(ms) ? null : new Date(ms).toISOString()
}

/** "10:42" IST. */
export function istHm(iso: string | null | undefined): string {
  return istTime(utcIso(iso))
}

// --- the gap banner --------------------------------------------------------------

const KIND_WORD: Record<string, string> = {
  missing: 'missing',
  thin: 'thin',
  stalled: 'stalled',
  history: 'from the option history',
}

/**
 * One window as the banner lists it: "10:42–11:15 IST · 34 min missing", a
 * single minute as "10:42 IST · 1 min missing", a thin stretch with the fewest
 * strikes it carried, and a stalled one as open-ended.
 */
export function gapWindowText(w: ChainGapWindow, typicalStrikes?: number | null): string {
  const from = istHm(w.fromUtc)
  const to = istHm(w.toUtc)
  const span = from === to ? `${from} IST` : `${from}–${to} IST`
  const word = KIND_WORD[w.kind] ?? w.kind
  if (w.kind === 'stalled') return `${from} IST on · ${w.minutes} min with no capture, still quiet`
  if (w.kind === 'thin') {
    const strikes = w.strikes != null ? ` (${w.strikes}${typicalStrikes ? ` of usually ${typicalStrikes}` : ''} strikes)` : ''
    return `${span} · ${w.minutes} min thin${strikes}`
  }
  return `${span} · ${w.minutes} min ${word}`
}

export interface GapBannerContent {
  tone: 'warn' | 'stalled'
  headline: string
  windows: string[]
  /** The stretches shown from the option history, already worded; empty when none. */
  history: string[]
}

/**
 * What the banner says about a day, or null when there is nothing to say: the
 * day is complete, not a trading day, or not begun. A day with no capture at all
 * says so plainly rather than listing one window from the open to the close.
 */
export function gapBanner(gaps: ChainGaps | undefined): GapBannerContent | null {
  if (!gaps || !gaps.isTradingDay || gaps.expectedMinutes <= 0) return null
  const problems = gaps.windows.filter((w) => w.kind !== 'history')
  if (problems.length === 0 && !gaps.stalled) return null

  const day = dayLabel(gaps.date)
  const history = gaps.historyWindows.map((w) => `${istHm(w.fromUtc) === istHm(w.toUtc) ? istHm(w.fromUtc) : `${istHm(w.fromUtc)}–${istHm(w.toUtc)}`} IST (${w.minutes} min)`)
  const stalledLine =
    gaps.stalled && gaps.marketOpen
      ? `the recorder has written nothing ${gaps.stalledSinceUtc ? `since ${istHm(gaps.stalledSinceUtc)} IST` : 'since the open'}`
      : null

  if (gaps.captures === 0) {
    return {
      tone: stalledLine ? 'stalled' : 'warn',
      headline: `No ${gaps.underlying} chain was recorded on ${day}${gaps.marketOpen ? ' so far' : ''}.`,
      windows: [],
      history,
    }
  }

  const parts: string[] = []
  if (gaps.missingMinutes > 0) parts.push(`${gaps.missingMinutes} of ${gaps.expectedMinutes} minutes missing`)
  const thin = problems.filter((w) => w.kind === 'thin').reduce((s, w) => s + w.minutes, 0)
  if (thin > 0) parts.push(`${thin} min thin`)
  if (stalledLine) parts.push(stalledLine)
  return {
    tone: stalledLine ? 'stalled' : 'warn',
    headline: `${gaps.underlying} chain on ${day}: ${parts.join(' · ')}.`,
    windows: problems.map((w) => gapWindowText(w, gaps.typicalStrikes)),
    history,
  }
}

/**
 * The day the banner reads: the day the URL names (the replay clock's, or the
 * Straddle tab's), else the newest recorded session, else today.
 */
export function bannerDay(urlDay: string | null | undefined, newestDay: string | null | undefined, nowMs: number): string {
  return urlDay || newestDay || istDate(nowMs)
}

// --- the smile and the term structure ----------------------------------------------

export interface SmileRow {
  strike: number
  ours: number | null
  vendorCall: number | null
  vendorPut: number | null
}

/** The strikes with any IV, ascending: ours, and the vendor's call and put beside it. */
export function smileRows(smile: readonly ChainSmileStrike[]): SmileRow[] {
  return smile
    .map((s) => ({
      strike: s.strike,
      ours: finite(s.iv),
      vendorCall: finite(s.callVendorIv),
      vendorPut: finite(s.putVendorIv),
    }))
    .filter((r) => r.ours != null || r.vendorCall != null || r.vendorPut != null)
    .sort((a, b) => a.strike - b.strike)
}

/**
 * How far apart the vendor's call and put IV are at the strikes around the
 * money (within `reach` strikes of ATM), the widest of them, and ours at the
 * same strikes: the number the Volatility tab puts beside the smile.
 */
export function sideDisagreement(
  smile: readonly ChainSmileStrike[],
  atmStrike: number | null,
  reach = 2,
): { vendor: number | null; ours: number | null } {
  if (atmStrike == null || smile.length === 0) return { vendor: null, ours: null }
  const sorted = [...smile].sort((a, b) => a.strike - b.strike)
  const at = sorted.reduce((best, s, i) => (Math.abs(s.strike - atmStrike) < Math.abs(sorted[best].strike - atmStrike) ? i : best), 0)
  const near = sorted.slice(Math.max(0, at - reach), at + reach + 1)
  const widest = (pairs: [number | null, number | null][]) => {
    const gaps = pairs.filter((p): p is [number, number] => p[0] != null && p[1] != null).map(([a, b]) => Math.abs(a - b))
    return gaps.length ? Math.max(...gaps) : null
  }
  return {
    vendor: widest(near.map((s) => [finite(s.callVendorIv), finite(s.putVendorIv)])),
    ours: widest(near.map((s) => [finite(s.callIv), finite(s.putIv)])),
  }
}

/** The term structure's points with an IV, nearest expiry first. */
export function termRows(term: readonly ChainTermPoint[]): ChainTermPoint[] {
  return term.filter((t) => finite(t.atmIv) != null).sort((a, b) => a.daysToExpiry - b.daysToExpiry)
}

/** "parity", "parity-ltp" and "spot", as the tile says them. */
export function forwardBasisLabel(basis: string | null | undefined, strikes?: number): string {
  if (basis === 'parity') return `put-call parity on mids${strikes ? `, ${strikes} strikes` : ''}`
  if (basis === 'parity-ltp') return `put-call parity on last trades${strikes ? `, ${strikes} strikes` : ''}`
  if (basis === 'spot') return 'the spot (no pair to read)'
  return basis || '—'
}

// --- the heat-map ------------------------------------------------------------------

export type HeatSide = 'calls' | 'puts'
export type HeatMeasure = 'change' | 'oi'

/** A column's values for the side and measure shown, aligned with the strikes. */
export function heatValues(column: ChainHeatmapColumn, side: HeatSide, measure: HeatMeasure): (number | null)[] {
  if (measure === 'oi') return side === 'calls' ? column.callOi : column.putOi
  return side === 'calls' ? column.callOiChange : column.putOiChange
}

/**
 * The value the colour scale saturates at: the 98th percentile of the
 * absolute values, so one strike's opening print does not wash every other
 * cell out to nothing. Never below 1.
 */
export function heatScaleMax(columns: readonly ChainHeatmapColumn[], side: HeatSide, measure: HeatMeasure): number {
  const all: number[] = []
  for (const c of columns) for (const v of heatValues(c, side, measure)) if (v != null && Number.isFinite(v)) all.push(Math.abs(v))
  if (all.length === 0) return 1
  all.sort((a, b) => a - b)
  return Math.max(1, all[Math.min(all.length - 1, Math.floor(0.98 * (all.length - 1)))])
}

/**
 * A cell's colour as a pole and a strength: OI change is diverging (build-up
 * one hue, unwinding the other, nothing at zero, so the midpoint is the
 * panel itself); OI is sequential, one hue from faint to full. Strength is
 * 0 to 1 on a square-root scale, so mid-sized changes stay visible beside
 * the largest. Null for a cell with no reading.
 */
export function heatCell(value: number | null, max: number, measure: HeatMeasure): { pole: 'build' | 'unwind' | 'oi'; strength: number } | null {
  if (value == null || !Number.isFinite(value)) return null
  const strength = Math.min(1, Math.sqrt(Math.abs(value) / (max > 0 ? max : 1)))
  if (measure === 'oi') return { pole: 'oi', strength }
  return { pole: value < 0 ? 'unwind' : 'build', strength: value === 0 ? 0 : strength }
}

/** The fill opacity a strength draws at: never fully opaque, so the grid lines and the spot path stay readable. */
export function heatOpacity(strength: number): number {
  return strength <= 0 ? 0 : 0.06 + 0.84 * strength
}

/**
 * The column the replay clock stands on: the last minute at or before it, or
 * the newest column when the page is live. -1 with no columns.
 */
export function columnAt(columns: readonly Pick<ChainHeatmapColumn, 'minuteUtc'>[], asOfUtc: string | null | undefined): number {
  if (columns.length === 0) return -1
  if (!asOfUtc) return columns.length - 1
  const clock = utcMs(asOfUtc)
  let found = 0
  for (let i = 0; i < columns.length; i++) {
    if (utcMs(columns[i].minuteUtc) <= clock) found = i
    else break
  }
  return found
}

/** The strike step of a sorted ladder: the most common gap. */
export function strikeStep(strikes: readonly number[]): number {
  const counts = new Map<number, number>()
  for (let i = 1; i < strikes.length; i++) {
    const gap = Math.round((strikes[i] - strikes[i - 1]) * 100) / 100
    if (gap > 0) counts.set(gap, (counts.get(gap) ?? 0) + 1)
  }
  let best = 0
  let bestCount = 0
  for (const [gap, count] of counts) if (count > bestCount || (count === bestCount && gap < best)) [best, bestCount] = [gap, count]
  return best
}

export interface MinuteMover {
  strike: number
  value: number
}

/** A column's largest build-ups and unwinds on one side: what the scrubber's readout names. */
export function minuteMovers(strikes: readonly number[], values: readonly (number | null)[], count = 3): { build: MinuteMover[]; unwind: MinuteMover[] } {
  const rows = strikes.map((strike, i) => ({ strike, value: values[i] })).filter((r): r is MinuteMover => r.value != null && r.value !== 0)
  return {
    build: rows.filter((r) => r.value > 0).sort((a, b) => b.value - a.value).slice(0, count),
    unwind: rows.filter((r) => r.value < 0).sort((a, b) => a.value - b.value).slice(0, count),
  }
}

// --- the straddle band ---------------------------------------------------------------

/** The chain underlying a chart symbol is the index of: NSE:NIFTY50-INDEX → NIFTY. Null for anything else. */
export function bandUnderlyingOf(symbol: string | null | undefined): string | null {
  const wanted = (symbol ?? '').trim().toUpperCase()
  for (const [underlying, s] of Object.entries(UNDERLYING_SYMBOL)) if (s === wanted) return underlying
  return null
}

export interface BandPoint {
  timeUtc: string
  value: number
}

export interface BandLines {
  upper: BandPoint[]
  lower: BandPoint[]
  wideUpper: BandPoint[]
  wideLower: BandPoint[]
}

/** The IST day of the newest bar: the session whose band the chart draws. */
export function bandDayFor(candles: readonly { timeUtc: string }[]): string | null {
  let newest = Number.NaN
  for (const c of candles) {
    const ms = utcMs(c.timeUtc)
    if (!Number.isNaN(ms) && !(ms <= newest)) newest = ms
  }
  return Number.isNaN(newest) ? null : istDate(newest)
}

/** 09:30 and 15:30 IST as minutes of the day: the band holds from its set to the index's close. */
const BAND_FROM = 9 * 60 + 30
const BAND_TO = 15 * 60 + 30

function istMinuteOfDay(ms: number): number {
  const d = new Date(ms + 330 * 60_000)
  return d.getUTCHours() * 60 + d.getUTCMinutes()
}

/**
 * The band as lines over the chart's own bars: a point on every bar of the
 * band's day that starts from 09:30 to before 15:30 IST, so the lines run
 * exactly under the candles they bound. Empty unless the band is set.
 */
export function bandLines(candles: readonly { timeUtc: string }[], band: StraddleBand | null | undefined): BandLines {
  const out: BandLines = { upper: [], lower: [], wideUpper: [], wideLower: [] }
  if (!band || band.state !== 'set' || band.upper == null || band.lower == null) return out
  for (const c of candles) {
    const ms = utcMs(c.timeUtc)
    if (Number.isNaN(ms) || istDate(ms) !== band.date) continue
    const minute = istMinuteOfDay(ms)
    if (minute < BAND_FROM || minute >= BAND_TO) continue
    out.upper.push({ timeUtc: c.timeUtc, value: band.upper })
    out.lower.push({ timeUtc: c.timeUtc, value: band.lower })
    if (band.expiryDay && band.wideUpper != null && band.wideLower != null) {
      out.wideUpper.push({ timeUtc: c.timeUtc, value: band.wideUpper })
      out.wideLower.push({ timeUtc: c.timeUtc, value: band.wideLower })
    }
  }
  return out
}

const whole = (v: number) => Math.round(v).toLocaleString('en-IN')

/** "±1.62E": the label a band line carries on the price axis. */
export function bandLabel(multiple: number | null | undefined, up: boolean): string {
  return `${up ? '+' : '−'}${(multiple ?? 0).toFixed(2)}E`
}

/**
 * The band in a line: "Straddle band 25,449–25,993 (09:30 25,721 ± 1.62 × E 167.9)",
 * with the expiry day's wide band and a break when there is one. Null unless set.
 */
export function bandCaption(band: StraddleBand | null | undefined): string | null {
  if (!band || band.state !== 'set' || band.upper == null || band.lower == null || band.spotAtSet == null || band.expectedMove == null) return null
  let text = `Straddle band ${whole(band.lower)}–${whole(band.upper)} (09:30 ${whole(band.spotAtSet)} ± ${band.multiple.toFixed(2)} × E ${band.expectedMove.toFixed(1)})`
  if (band.expiryDay && band.wideLower != null && band.wideUpper != null && band.wideMultiple != null) {
    text += ` · expiry day, wide band ${whole(band.wideLower)}–${whole(band.wideUpper)} at ${band.wideMultiple.toFixed(2)} × E`
  }
  const breaks: string[] = []
  if (band.brokeAboveUtc) breaks.push(`broke above at ${istHm(band.brokeAboveUtc)}`)
  if (band.brokeBelowUtc) breaks.push(`broke below at ${istHm(band.brokeBelowUtc)}`)
  if (breaks.length) text += ` · ${breaks.join(', ')} IST`
  return text
}

// --- the alerts ----------------------------------------------------------------------

export const ALERT_KINDS: Record<string, string> = {
  'band-break': 'Straddle band',
  'iv-jump': 'ATM IV jump',
  'oi-surge': 'OI surge',
  'recorder-stall': 'Recorder stall',
}

export function alertKindLabel(kind: string): string {
  return ALERT_KINDS[kind] ?? (kind || 'Alert')
}

/** The settings with every number a number again, as the form holds them while they are typed. */
export function settingsFromForm(form: ChainAlertSettings, text: Partial<Record<keyof ChainAlertSettings, string>>): ChainAlertSettings | { error: string } {
  const next: ChainAlertSettings = { ...form }
  const numbers: (keyof ChainAlertSettings)[] = [
    'ivJumpPoints',
    'ivJumpMinutes',
    'oiSurgePercent',
    'oiSurgeSidePercent',
    'oiSurgeMinutes',
    'oiSurgeStrikes',
    'recorderStallMinutes',
  ]
  for (const key of numbers) {
    const raw = text[key]
    if (raw == null) continue
    const value = Number(raw.trim())
    if (raw.trim() === '' || !Number.isFinite(value) || value <= 0) return { error: `${key} must be a number above zero.` }
    ;(next as unknown as Record<string, number>)[key] = value
  }
  const underlyings = text.underlyings
  if (underlyings != null) {
    next.underlyings = [...new Set(underlyings.split(/[\s,]+/).map((u) => u.trim().toUpperCase()).filter(Boolean))]
  }
  return next
}

// --- small helpers -------------------------------------------------------------------

function finite(v: number | null | undefined): number | null {
  return v != null && Number.isFinite(v) ? v : null
}
