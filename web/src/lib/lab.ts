/**
 * The Strategy Lab (docs/modules/strategy_lab.md), as data: the owner writes
 * an option-buying strategy in his own words, the desk reads it into a spec,
 * he changes any rule, picks a period and runs it on years of minute data.
 *
 * This module is the page-free half, so it can be tested:
 *   - the spec (section 2 of the design), the result (section 5) and the
 *     API's bodies (section 4), as types;
 *   - the calls, through the console's one API client;
 *   - the spec as a form: every number a string while it is typed, every
 *     list a set of rows, and back again (specToForm / formToSpec);
 *   - a sanity check the editor runs before it asks the server: required
 *     fields, numbers that are numbers and above zero, times in order;
 *   - the server's errors read into the same field paths, so either kind
 *     shows next to the field it is about;
 *   - the readings the report needs: the period a run may cover, trades per
 *     day, win rate against break-even, filters and pages of the trades;
 *   - the conditions reference (section 3) the editor's side panel searches.
 *
 * The query hooks live beside the pages (pages/lab/useLab.ts): only the lab
 * pages use them, and they load with the lab, not with the console.
 */

import { api, ApiError } from './api'

// ---------- the spec (section 2) -------------------------------------------------

export const LAB_UNDERLYINGS = ['NIFTY', 'BANKNIFTY', 'SENSEX'] as const
export type LabUnderlying = (typeof LAB_UNDERLYINGS)[number]

/** Signal candle sizes in minutes, built from 1-minute bars from 09:15. */
export const LAB_TIMEFRAMES = [1, 2, 3, 5, 10, 15, 30, 60] as const

/** Today's lot sizes, used for every year (section 6: rupees scale, the edge does not). */
export const LAB_LOT_SIZES: Readonly<Record<LabUnderlying, number>> = { NIFTY: 65, BANKNIFTY: 30, SENSEX: 20 }

/** The strike step a blank "round to" means. */
export const LAB_STRIKE_STEPS: Readonly<Record<LabUnderlying, number>> = { NIFTY: 50, BANKNIFTY: 100, SENSEX: 100 }

export const LAB_DEFAULT_CAPITAL = 30_000

/** The first minute of the session, and the last. */
export const SESSION_OPEN = '09:15'
export const SESSION_CLOSE = '15:30'

export type LabOptionType = 'CE' | 'PE'

export interface LabSides<T> {
  long: T
  short: T
}

export interface LabSession {
  first_candle: string
  last_entry: string
  square_off: string
}

export type LabEntryWhen = 'next_open' | 'close' | 'break'

export interface LabEntry {
  when: LabEntryWhen
  /** For `break`: the level each side must trade beyond, fixed when the setup candle closes. */
  level?: LabSides<string>
  /** For `break`: candles the level stays live, or "day" (until the last entry). */
  valid_for?: number | 'day'
}

export interface LabStrike {
  /** Absent or null: the index's own step. */
  round_to?: number | null
  itm_steps: number
}

export interface LabTradeRule {
  long: LabOptionType
  short: LabOptionType
  strike: LabStrike
  lots: number
}

export type LabTarget = { premium_points: number } | { premium_percent: number } | { index_points: number }
export type LabStop = LabTarget | { index_level: LabSides<string> }
export type LabTrail = { index_points: number } | { index_expr: LabSides<string> } | { premium_points: number }

export interface LabExit {
  target: LabTarget | null
  stop: LabStop | null
  trail: LabTrail | null
  exit_when: LabSides<string[]> | null
  max_minutes: number | null
}

export interface LabLimits {
  one_at_a_time: boolean
  max_trades_per_day: number | null
  max_losses_per_day: number | null
  day_loss: number | null
  day_profit: number | null
}

export interface LabCosts {
  charges: boolean
  slippage_percent: number
}

export interface LabSpec {
  version: 1
  name: string
  underlying: LabUnderlying
  timeframe: number
  session: LabSession
  day_filter: string[]
  setup: LabSides<string[]>
  entry: LabEntry
  trade: LabTradeRule
  exit: LabExit
  limits: LabLimits
  capital: number
  costs: LabCosts
}

// ---------- the API (section 4) --------------------------------------------------

/** The latest run of a saved strategy; the list sends what it has, so every field may be absent. */
export interface LabLastRun {
  id?: number | null
  status?: string | null
  net?: number | null
  trades?: number | null
  createdUtc?: string | null
}

export interface LabStrategySummary {
  id: number
  name: string
  updatedUtc: string
  lastRun: LabLastRun | null
}

export interface LabStrategy {
  id: number
  name: string
  text: string
  spec: LabSpec
  createdUtc: string
  updatedUtc: string
}

export interface LabStrategyBody {
  name: string
  text: string
  spec: LabSpec
}

/**
 * An error as the server words it: a sentence, ideally led by the field it is
 * about ("setup.long[0]: unknown name 'emaa'"), or an object naming the field.
 */
export type LabError = string | { field?: string; path?: string; loc?: unknown; message?: string; msg?: string }

/** What the desk assumed where the text said nothing: a sentence, or the field and what it took. */
export type LabAssumption = string | { field?: string; text?: string; message?: string; assumed?: unknown; value?: unknown }

export interface LabParseResponse {
  spec: LabSpec | null
  words: string[] | string
  assumptions: LabAssumption[]
  errors: LabError[]
}

export interface LabCheckResponse {
  ok: boolean
  /** The spec with every default filled in. */
  spec: LabSpec | null
  words: string[] | string
  errors: LabError[]
}

export interface LabCoverage {
  underlying: string
  indexFrom: string | null
  indexTo: string | null
  optionsFrom: string | null
  optionsTo: string | null
  sessions: number | null
}

export interface LabRunBody {
  strategyId?: number | null
  name: string
  spec: LabSpec
  from: string
  to: string
}

export type LabRunStatus = 'Pending' | 'Running' | 'Completed' | 'Failed' | 'Stopped'

export interface LabRunSummary {
  id: number
  name: string
  underlying: string
  from: string
  to: string
  status: LabRunStatus | string
  progress: number | null
  net: number | null
  trades: number | null
  createdUtc: string
}

export interface LabRun {
  id: number
  /** Sent by an API that keeps it; "Edit and run again" then opens the saved strategy. */
  strategyId?: number | null
  name: string
  spec: LabSpec
  from: string
  to: string
  status: LabRunStatus | string
  progress: number | null
  message: string | null
  error: string | null
  result: LabResult | null
  createdUtc: string
  startedUtc: string | null
  completedUtc: string | null
}

// ---------- the result (section 5) -----------------------------------------------

export interface LabSummary {
  trades: number
  net: number
  charges: number
  net_after_charges: number
  win_rate: number
  break_even_win_rate: number
  avg_win: number
  avg_loss: number
  profit_factor: number | null
  max_drawdown: number
  drawdown_from: string | null
  drawdown_to: string | null
  days_traded: number
  days_up: number
  days_down: number
  best_day: [string, number] | null
  worst_day: [string, number] | null
  months_up: number
  months: number
}

export interface LabCannotPay {
  day: string
  time: string
  balance: number
  needed: number
}

export interface LabAccount {
  capital: number
  end: number
  end_after_charges: number
  low: number
  low_day: string | null
  cannot_pay_from: LabCannotPay | null
  zero_on: string | null
}

/** [day, running total, running total after charges]. */
export type LabEquityRow = [string, number, number]

/** One row of a breakdown (by year, month, exit, side, hour); a report may add columns. */
export interface LabBreakdownRow {
  key: string
  trades: number
  win_rate: number
  net: number
  [column: string]: unknown
}

export interface LabTradeRow {
  n: number
  day: string
  side: string
  strike: number
  entry_time: string
  entry: number
  entry_from: string
  spot: number
  stop: number | null
  exit_time: string
  exit: number
  result: string
  points: number
  pnl: number
  charges: number
}

export interface LabResult {
  spec: LabSpec
  words: string[]
  period: { from: string; to: string; sessions: number }
  summary: LabSummary
  account: LabAccount
  equity: LabEquityRow[]
  by_year: LabBreakdownRow[]
  by_month: LabBreakdownRow[]
  by_exit: LabBreakdownRow[]
  by_side: LabBreakdownRow[]
  by_hour: LabBreakdownRow[]
  trades: LabTradeRow[]
  skipped: { total: number; by_reason: Record<string, number> }
  notes: string[]
}

/** A bar of the trade chart: [time, open, high, low, close]; the time an epoch, an ISO stamp or "09:30". */
export type LabBar = [number | string, number, number, number, number]

export interface LabChartPoint {
  t: number | string
  price: number
}

/** GET runs/{id}/chart?trade=N: the day's index minutes and the traded option's, with the trade's marks. */
export interface LabTradeChart {
  index: LabBar[]
  option: LabBar[]
  entry: LabChartPoint | null
  exit: LabChartPoint | null
  target?: number | null
  stop?: number | null
}

// ---------- calls ----------------------------------------------------------------

const BASE = '/api/Lab'

export const labApi = {
  strategies: () => api.get<LabStrategySummary[]>(`${BASE}/strategies`),
  strategy: (id: number) => api.get<LabStrategy>(`${BASE}/strategies/${id}`),
  createStrategy: (body: LabStrategyBody) => api.post<{ id: number }>(`${BASE}/strategies`, body),
  updateStrategy: (id: number, body: LabStrategyBody) => api.put<unknown>(`${BASE}/strategies/${id}`, body),
  deleteStrategy: (id: number) => api.delete<unknown>(`${BASE}/strategies/${id}`),
  parse: (text: string) => api.post<LabParseResponse>(`${BASE}/parse`, { text }),
  check: (spec: LabSpec) => api.post<LabCheckResponse>(`${BASE}/check`, { spec }),
  coverage: (underlying: string) => api.get<LabCoverage>(`${BASE}/coverage?underlying=${encodeURIComponent(underlying)}`),
  startRun: (body: LabRunBody) => api.post<{ id: number }>(`${BASE}/runs`, body),
  runs: () => api.get<LabRunSummary[]>(`${BASE}/runs`),
  run: (id: number) => api.get<LabRun>(`${BASE}/runs/${id}`),
  stopRun: (id: number) => api.post<unknown>(`${BASE}/runs/${id}/stop`),
  deleteRun: (id: number) => api.delete<unknown>(`${BASE}/runs/${id}`),
  tradeChart: (id: number, trade: number) => api.get<LabTradeChart>(`${BASE}/runs/${id}/chart?trade=${trade}`),
}

/** How often a run is read again: every 2 s while it waits or runs, then never. */
export const LAB_RUN_POLL_MS = 2_000

export function isLabRunActive(status: string | null | undefined): boolean {
  return status === 'Pending' || status === 'Running'
}

// ---------- defaults and reading a spec ----------------------------------------

/** A spec with every default of section 2 and no setup: it trades nothing until conditions are added. */
export function defaultSpec(underlying: LabUnderlying = 'NIFTY'): LabSpec {
  return {
    version: 1,
    name: '',
    underlying,
    timeframe: 5,
    session: { first_candle: SESSION_OPEN, last_entry: '15:10', square_off: '15:15' },
    day_filter: [],
    setup: { long: [], short: [] },
    entry: { when: 'next_open' },
    trade: { long: 'CE', short: 'PE', strike: { itm_steps: 0 }, lots: 1 },
    exit: { target: null, stop: null, trail: null, exit_when: null, max_minutes: null },
    limits: { one_at_a_time: true, max_trades_per_day: null, max_losses_per_day: null, day_loss: null, day_profit: null },
    capital: LAB_DEFAULT_CAPITAL,
    costs: { charges: true, slippage_percent: 0 },
  }
}

type Bag = Record<string, unknown>

const bag = (value: unknown): Bag => (value && typeof value === 'object' && !Array.isArray(value) ? (value as Bag) : {})
const finite = (value: unknown): number | null => (typeof value === 'number' && Number.isFinite(value) ? value : null)
const text = (value: unknown): string => (typeof value === 'string' ? value : '')
const strings = (value: unknown): string[] =>
  Array.isArray(value) ? value.filter((x): x is string => typeof x === 'string') : typeof value === 'string' && value.trim() ? [value] : []
const isTime = (value: unknown): value is string => typeof value === 'string' && /^([01]\d|2[0-3]):[0-5]\d$/.test(value)

function sides(value: unknown): LabSides<string> | null {
  const b = bag(value)
  return typeof b.long === 'string' || typeof b.short === 'string' ? { long: text(b.long), short: text(b.short) } : null
}

function pointsRule<K extends string>(value: unknown, kinds: readonly K[]): { kind: K; value: number } | null {
  const b = bag(value)
  for (const kind of kinds) {
    const n = finite(b[kind])
    if (n != null) return { kind, value: n }
  }
  return null
}

const TARGET_KINDS = ['premium_points', 'premium_percent', 'index_points'] as const
const TRAIL_POINT_KINDS = ['index_points', 'premium_points'] as const

/**
 * Anything the server or the desk's reader sent, as a whole spec: a field that
 * is missing or of the wrong kind takes its default, so a page never trips on
 * a half-read spec. Nothing is invented beyond the defaults section 2 names.
 */
export function normalizeSpec(raw: unknown): LabSpec {
  const r = bag(raw)
  const underlying = (LAB_UNDERLYINGS as readonly string[]).includes(text(r.underlying))
    ? (text(r.underlying) as LabUnderlying)
    : 'NIFTY'
  const spec = defaultSpec(underlying)
  spec.name = text(r.name)
  const timeframe = finite(r.timeframe)
  if (timeframe != null && (LAB_TIMEFRAMES as readonly number[]).includes(timeframe)) spec.timeframe = timeframe

  const session = bag(r.session)
  if (isTime(session.first_candle)) spec.session.first_candle = session.first_candle
  if (isTime(session.last_entry)) spec.session.last_entry = session.last_entry
  if (isTime(session.square_off)) spec.session.square_off = session.square_off

  spec.day_filter = strings(r.day_filter)
  const setup = bag(r.setup)
  spec.setup = { long: strings(setup.long), short: strings(setup.short) }

  const entry = bag(r.entry)
  const when = text(entry.when)
  if (when === 'close' || when === 'next_open') spec.entry = { when }
  if (when === 'break') {
    const validFor = entry.valid_for === 'day' ? 'day' : finite(entry.valid_for) ?? 1
    spec.entry = { when, level: sides(entry.level) ?? { long: '', short: '' }, valid_for: validFor }
  }

  const trade = bag(r.trade)
  const strike = bag(trade.strike)
  const option = (v: unknown, fallback: LabOptionType): LabOptionType => (v === 'CE' || v === 'PE' ? v : fallback)
  spec.trade = {
    long: option(trade.long, 'CE'),
    short: option(trade.short, 'PE'),
    strike: { itm_steps: finite(strike.itm_steps) ?? 0 },
    lots: finite(trade.lots) ?? 1,
  }
  const roundTo = finite(strike.round_to)
  if (roundTo != null) spec.trade.strike = { round_to: roundTo, itm_steps: spec.trade.strike.itm_steps }

  const exit = bag(r.exit)
  const target = pointsRule(exit.target, TARGET_KINDS)
  spec.exit.target = target ? ({ [target.kind]: target.value } as LabTarget) : null
  const stopLevel = sides(bag(exit.stop).index_level)
  const stop = pointsRule(exit.stop, TARGET_KINDS)
  spec.exit.stop = stopLevel ? { index_level: stopLevel } : stop ? ({ [stop.kind]: stop.value } as LabTarget) : null
  const trailExpr = sides(bag(exit.trail).index_expr)
  const trail = pointsRule(exit.trail, TRAIL_POINT_KINDS)
  spec.exit.trail = trailExpr ? { index_expr: trailExpr } : trail ? ({ [trail.kind]: trail.value } as LabTrail) : null
  const exitWhen = bag(exit.exit_when)
  const whenLong = strings(exitWhen.long)
  const whenShort = strings(exitWhen.short)
  spec.exit.exit_when = whenLong.length > 0 || whenShort.length > 0 ? { long: whenLong, short: whenShort } : null
  spec.exit.max_minutes = finite(exit.max_minutes)

  const limits = bag(r.limits)
  spec.limits = {
    one_at_a_time: typeof limits.one_at_a_time === 'boolean' ? limits.one_at_a_time : true,
    max_trades_per_day: finite(limits.max_trades_per_day),
    max_losses_per_day: finite(limits.max_losses_per_day),
    day_loss: finite(limits.day_loss),
    day_profit: finite(limits.day_profit),
  }
  spec.capital = finite(r.capital) ?? LAB_DEFAULT_CAPITAL
  const costs = bag(r.costs)
  spec.costs = {
    charges: typeof costs.charges === 'boolean' ? costs.charges : true,
    slippage_percent: finite(costs.slippage_percent) ?? 0,
  }
  return spec
}

// ---------- the spec as a form ---------------------------------------------------

export type LabTargetKind = 'none' | (typeof TARGET_KINDS)[number]
export type LabStopKind = LabTargetKind | 'index_level'
export type LabTrailKind = 'none' | 'index_points' | 'index_expr' | 'premium_points'

/** What the editor holds: numbers as the text typed, lists as rows (a blank row is dropped on the way out). */
export interface LabForm {
  name: string
  underlying: LabUnderlying
  timeframe: string
  firstCandle: string
  lastEntry: string
  squareOff: string
  dayFilter: string[]
  setupLong: string[]
  setupShort: string[]
  entryWhen: LabEntryWhen
  entryLevelLong: string
  entryLevelShort: string
  /** A whole number of candles, or "day". */
  entryValidFor: string
  tradeLong: LabOptionType
  tradeShort: LabOptionType
  /** Blank: the index's own step. */
  roundTo: string
  itmSteps: string
  lots: string
  targetKind: LabTargetKind
  targetValue: string
  stopKind: LabStopKind
  stopValue: string
  stopLong: string
  stopShort: string
  trailKind: LabTrailKind
  trailValue: string
  trailLong: string
  trailShort: string
  exitWhenLong: string[]
  exitWhenShort: string[]
  maxMinutes: string
  oneAtATime: boolean
  maxTradesPerDay: string
  maxLossesPerDay: string
  dayLoss: string
  dayProfit: string
  capital: string
  charges: boolean
  slippagePercent: string
}

const numText = (value: number | null | undefined): string => (value == null ? '' : String(value))

export function specToForm(spec: LabSpec): LabForm {
  const { exit } = spec
  const target = exit.target ? pointsRule(exit.target, TARGET_KINDS) : null
  const stopLevel = exit.stop && 'index_level' in exit.stop ? exit.stop.index_level : null
  const stop = exit.stop && !stopLevel ? pointsRule(exit.stop, TARGET_KINDS) : null
  const trailExpr = exit.trail && 'index_expr' in exit.trail ? exit.trail.index_expr : null
  const trail = exit.trail && !trailExpr ? pointsRule(exit.trail, TRAIL_POINT_KINDS) : null
  return {
    name: spec.name,
    underlying: spec.underlying,
    timeframe: String(spec.timeframe),
    firstCandle: spec.session.first_candle,
    lastEntry: spec.session.last_entry,
    squareOff: spec.session.square_off,
    dayFilter: [...spec.day_filter],
    setupLong: [...spec.setup.long],
    setupShort: [...spec.setup.short],
    entryWhen: spec.entry.when,
    entryLevelLong: spec.entry.level?.long ?? '',
    entryLevelShort: spec.entry.level?.short ?? '',
    entryValidFor: spec.entry.when === 'break' ? String(spec.entry.valid_for ?? 1) : '1',
    tradeLong: spec.trade.long,
    tradeShort: spec.trade.short,
    roundTo: numText(spec.trade.strike.round_to),
    itmSteps: String(spec.trade.strike.itm_steps),
    lots: String(spec.trade.lots),
    targetKind: target?.kind ?? 'none',
    targetValue: numText(target?.value),
    stopKind: stopLevel ? 'index_level' : (stop?.kind ?? 'none'),
    stopValue: numText(stop?.value),
    stopLong: stopLevel?.long ?? '',
    stopShort: stopLevel?.short ?? '',
    trailKind: trailExpr ? 'index_expr' : (trail?.kind ?? 'none'),
    trailValue: numText(trail?.value),
    trailLong: trailExpr?.long ?? '',
    trailShort: trailExpr?.short ?? '',
    exitWhenLong: [...(exit.exit_when?.long ?? [])],
    exitWhenShort: [...(exit.exit_when?.short ?? [])],
    maxMinutes: numText(exit.max_minutes),
    oneAtATime: spec.limits.one_at_a_time,
    maxTradesPerDay: numText(spec.limits.max_trades_per_day),
    maxLossesPerDay: numText(spec.limits.max_losses_per_day),
    dayLoss: numText(spec.limits.day_loss),
    dayProfit: numText(spec.limits.day_profit),
    capital: String(spec.capital),
    charges: spec.costs.charges,
    slippagePercent: String(spec.costs.slippage_percent),
  }
}

/**
 * A number as typed: "30,000", "₹30000" and " 20 " read as numbers; blank is
 * null (not set); anything else is NaN, which the sanity check names.
 */
export function parseNumber(raw: string): number | null {
  const cleaned = raw.replace(/[₹,\s]/g, '')
  if (cleaned === '') return null
  return /^[-+]?(\d+\.?\d*|\.\d+)$/.test(cleaned) ? Number(cleaned) : Number.NaN
}

const numOrNull = (raw: string): number | null => {
  const n = parseNumber(raw)
  return n == null || Number.isNaN(n) ? null : n
}

const rows = (list: readonly string[]): string[] => list.map((x) => x.trim()).filter(Boolean)

/**
 * The form as the spec the server checks and runs. A value that does not read
 * as a number is left out (its default stands) rather than sent as garbage;
 * the sanity check has already named it, and Run waits for it.
 */
export function formToSpec(form: LabForm): LabSpec {
  const spec = defaultSpec(form.underlying)
  spec.name = form.name.trim()
  const timeframe = numOrNull(form.timeframe)
  if (timeframe != null) spec.timeframe = timeframe
  spec.session = { first_candle: form.firstCandle, last_entry: form.lastEntry, square_off: form.squareOff }
  spec.day_filter = rows(form.dayFilter)
  spec.setup = { long: rows(form.setupLong), short: rows(form.setupShort) }

  if (form.entryWhen === 'break') {
    const validFor = form.entryValidFor.trim().toLowerCase() === 'day' ? 'day' : (numOrNull(form.entryValidFor) ?? 1)
    spec.entry = {
      when: 'break',
      level: { long: form.entryLevelLong.trim(), short: form.entryLevelShort.trim() },
      valid_for: validFor,
    }
  } else {
    spec.entry = { when: form.entryWhen }
  }

  const roundTo = numOrNull(form.roundTo)
  spec.trade = {
    long: form.tradeLong,
    short: form.tradeShort,
    strike: roundTo != null ? { round_to: roundTo, itm_steps: numOrNull(form.itmSteps) ?? 0 } : { itm_steps: numOrNull(form.itmSteps) ?? 0 },
    lots: numOrNull(form.lots) ?? 1,
  }

  const targetValue = numOrNull(form.targetValue)
  spec.exit.target = form.targetKind !== 'none' && targetValue != null ? ({ [form.targetKind]: targetValue } as LabTarget) : null

  const stopValue = numOrNull(form.stopValue)
  spec.exit.stop =
    form.stopKind === 'index_level'
      ? { index_level: { long: form.stopLong.trim(), short: form.stopShort.trim() } }
      : form.stopKind !== 'none' && stopValue != null
        ? ({ [form.stopKind]: stopValue } as LabTarget)
        : null

  const trailValue = numOrNull(form.trailValue)
  spec.exit.trail =
    form.trailKind === 'index_expr'
      ? { index_expr: { long: form.trailLong.trim(), short: form.trailShort.trim() } }
      : form.trailKind !== 'none' && trailValue != null
        ? ({ [form.trailKind]: trailValue } as LabTrail)
        : null

  const whenLong = rows(form.exitWhenLong)
  const whenShort = rows(form.exitWhenShort)
  spec.exit.exit_when = whenLong.length > 0 || whenShort.length > 0 ? { long: whenLong, short: whenShort } : null
  spec.exit.max_minutes = numOrNull(form.maxMinutes)

  spec.limits = {
    one_at_a_time: form.oneAtATime,
    max_trades_per_day: numOrNull(form.maxTradesPerDay),
    max_losses_per_day: numOrNull(form.maxLossesPerDay),
    day_loss: numOrNull(form.dayLoss),
    day_profit: numOrNull(form.dayProfit),
  }
  spec.capital = numOrNull(form.capital) ?? LAB_DEFAULT_CAPITAL
  spec.costs = { charges: form.charges, slippage_percent: numOrNull(form.slippagePercent) ?? 0 }
  return spec
}

// ---------- the sanity check ------------------------------------------------------

/**
 * One thing wrong, at a spec path ("trade.lots", "setup.long[1]"), or at null
 * when it is about no one field. `blocksSave`: the value would be lost if
 * saved now (a number that is not one); every issue blocks a run.
 */
export interface LabIssue {
  field: string | null
  message: string
  blocksSave?: boolean
}

/** Whether brackets and quotes in an expression are closed. */
export function balanced(expr: string): boolean {
  let depth = 0
  let quote: string | null = null
  for (const ch of expr) {
    if (quote) {
      if (ch === quote) quote = null
    } else if (ch === '"' || ch === "'") quote = ch
    else if (ch === '(') depth++
    else if (ch === ')' && --depth < 0) return false
  }
  return depth === 0 && quote === null
}

/**
 * What the editor can tell before asking the server: required fields, numbers
 * that read as numbers and sit in range, times in order, and conditions with
 * their brackets closed. Whether a name like `emaa` exists is the server's
 * check, not this one.
 */
export function checkForm(form: LabForm): LabIssue[] {
  const issues: LabIssue[] = []
  const add = (field: string | null, message: string, blocksSave = false) => issues.push({ field, message, blocksSave })

  /** A number the field holds: required or optional, whole or not, the least it may be. */
  const number = (
    field: string,
    raw: string,
    label: string,
    opts: { required?: boolean; whole?: boolean; min?: number; above?: number; max?: number } = {},
  ) => {
    const n = parseNumber(raw)
    if (n == null) {
      if (opts.required) add(field, `${label} is needed.`)
      return
    }
    if (Number.isNaN(n)) return add(field, `${label} must be a number.`, true)
    if (opts.whole && !Number.isInteger(n)) return add(field, `${label} must be a whole number.`, true)
    if (opts.above != null && n <= opts.above) return add(field, `${label} must be more than ${opts.above}.`)
    if (opts.min != null && n < opts.min) return add(field, `${label} must be at least ${opts.min}.`)
    if (opts.max != null && n > opts.max) return add(field, `${label} must be at most ${opts.max}.`)
  }

  const conditions = (path: string, list: readonly string[]) =>
    list.forEach((row, i) => {
      if (row.trim() && !balanced(row)) add(`${path}[${i}]`, 'A bracket or a quote is not closed.')
    })

  const expression = (field: string, value: string, label: string, needed: boolean) => {
    if (!value.trim()) {
      if (needed) add(field, `${label} is needed.`)
    } else if (!balanced(value)) add(field, `${label}: a bracket or a quote is not closed.`)
  }

  if (!form.name.trim()) add('name', 'Give the strategy a name.', true)
  if (!(LAB_TIMEFRAMES as readonly number[]).includes(Number(form.timeframe))) add('timeframe', 'Pick a candle size.', true)

  const times: Array<[string, string, string]> = [
    ['session.first_candle', form.firstCandle, 'First candle'],
    ['session.last_entry', form.lastEntry, 'Last new trade'],
    ['session.square_off', form.squareOff, 'Square off'],
  ]
  let timesOk = true
  for (const [field, value, label] of times) {
    if (!isTime(value)) {
      add(field, `${label} must be a time like 09:20.`, true)
      timesOk = false
    } else if (value < SESSION_OPEN || value > SESSION_CLOSE) {
      add(field, `${label} must be within the session, ${SESSION_OPEN} to ${SESSION_CLOSE}.`)
      timesOk = false
    }
  }
  if (timesOk) {
    if (form.firstCandle >= form.lastEntry) add('session.last_entry', 'The last new trade must come after the first candle.')
    if (form.lastEntry > form.squareOff) add('session.square_off', 'Square off cannot come before the last new trade.')
  }

  conditions('day_filter', form.dayFilter)
  const longs = rows(form.setupLong).length > 0
  const shorts = rows(form.setupShort).length > 0
  if (!longs && !shorts) add('setup', 'Write at least one condition for the long side or the short side, or nothing ever trades.')
  conditions('setup.long', form.setupLong)
  conditions('setup.short', form.setupShort)

  if (form.entryWhen === 'break') {
    expression('entry.level.long', form.entryLevelLong, 'The long break level', longs)
    expression('entry.level.short', form.entryLevelShort, 'The short break level', shorts)
    if (form.entryValidFor.trim().toLowerCase() !== 'day') {
      number('entry.valid_for', form.entryValidFor, 'Valid for', { required: true, whole: true, above: 0 })
    }
  }

  number('trade.strike.round_to', form.roundTo, 'Round strike to', { above: 0 })
  number('trade.strike.itm_steps', form.itmSteps, 'Steps into the money', { whole: true })
  number('trade.lots', form.lots, 'Lots', { required: true, whole: true, above: 0 })

  if (form.targetKind !== 'none') number('exit.target', form.targetValue, 'Target', { required: true, above: 0 })
  if (form.stopKind === 'index_level') {
    expression('exit.stop.index_level.long', form.stopLong, 'The long stop level', longs)
    expression('exit.stop.index_level.short', form.stopShort, 'The short stop level', shorts)
  } else if (form.stopKind !== 'none') {
    number('exit.stop', form.stopValue, 'Stop', { required: true, above: 0, ...(form.stopKind === 'premium_percent' ? { max: 100 } : {}) })
  }
  if (form.trailKind === 'index_expr') {
    expression('exit.trail.index_expr.long', form.trailLong, 'The long trail distance', longs)
    expression('exit.trail.index_expr.short', form.trailShort, 'The short trail distance', shorts)
  } else if (form.trailKind !== 'none') {
    number('exit.trail', form.trailValue, 'Trail', { required: true, above: 0 })
  }
  conditions('exit.exit_when.long', form.exitWhenLong)
  conditions('exit.exit_when.short', form.exitWhenShort)
  number('exit.max_minutes', form.maxMinutes, 'Most minutes in a trade', { whole: true, above: 0 })

  number('limits.max_trades_per_day', form.maxTradesPerDay, 'Trades a day', { whole: true, above: 0 })
  number('limits.max_losses_per_day', form.maxLossesPerDay, 'Losing trades a day', { whole: true, above: 0 })
  number('limits.day_loss', form.dayLoss, 'Day loss limit', { above: 0 })
  number('limits.day_profit', form.dayProfit, 'Day profit target', { above: 0 })

  number('capital', form.capital, 'Starting capital', { required: true, above: 0 })
  number('costs.slippage_percent', form.slippagePercent, 'Slippage', { min: 0, max: 50 })
  return issues
}

/** The issues at a path: the path itself and, unless `exact`, everything under it. */
export function issuesAt(issues: readonly LabIssue[], path: string, exact = false): LabIssue[] {
  return issues.filter(
    (i) => i.field != null && (i.field === path || (!exact && (i.field.startsWith(`${path}.`) || i.field.startsWith(`${path}[`)))),
  )
}

// ---------- the server's words ---------------------------------------------------

const SPEC_ROOTS = new Set([
  'version', 'name', 'underlying', 'timeframe', 'session', 'day_filter', 'setup', 'entry', 'trade', 'exit', 'limits', 'capital', 'costs',
])

/** "setup.long.0", "setup/long/0" or ['setup', 'long', 0] as "setup.long[0]"; null when it is not a spec path. */
export function normalizePath(raw: unknown): string | null {
  const parts = Array.isArray(raw)
    ? raw.map((p) => String(p))
    : typeof raw === 'string'
      ? raw.trim().replace(/^spec[./]/, '').replace(/\[(\d+)\]/g, '.$1').split(/[./]/)
      : []
  if (parts.length === 0 || !SPEC_ROOTS.has(parts[0])) return null
  return parts.reduce((path, part, i) => (i === 0 ? part : /^\d+$/.test(part) ? `${path}[${part}]` : `${path}.${part}`), '')
}

function readError(error: unknown): LabIssue {
  if (typeof error === 'string') {
    const m = /^\s*([A-Za-z_][\w.[\]/]*)\s*:\s*(.+)$/s.exec(error)
    const field = m ? normalizePath(m[1]) : null
    return field ? { field, message: m![2].trim() } : { field: null, message: error.trim() }
  }
  const b = bag(error)
  const message = text(b.message) || text(b.msg) || text(b.error) || JSON.stringify(error)
  return { field: normalizePath(b.field ?? b.path ?? b.loc), message }
}

/** The server's errors, each at the field it names when it names one. */
export function readLabErrors(errors: unknown): LabIssue[] {
  if (Array.isArray(errors)) return errors.map(readError)
  if (typeof errors === 'string' && errors.trim()) return [readError(errors)]
  // ASP.NET's validation answer: { "field": ["message", …] }.
  const b = bag(errors)
  return Object.entries(b).flatMap(([field, messages]) =>
    strings(messages).map((message) => ({ field: normalizePath(field), message })),
  )
}

/** What a failed call said, read for fields: a body's `errors` when it has them, else its message. */
export function issuesFromFailure(error: unknown): LabIssue[] {
  if (error instanceof ApiError) {
    const body = bag(error.body)
    if (body.errors != null) {
      const read = readLabErrors(body.errors)
      if (read.length > 0) return read
    }
  }
  return [{ field: null, message: error instanceof Error ? error.message : 'Something went wrong.' }]
}

/** The desk's words for a spec, as a list, whether it sent a list or one block of lines. */
export function wordsList(words: unknown): string[] {
  if (Array.isArray(words)) return words.filter((w): w is string => typeof w === 'string' && w.trim() !== '')
  if (typeof words === 'string') return words.split('\n').map((w) => w.trim()).filter(Boolean)
  return []
}

/** One assumption as a sentence. */
export function assumptionText(a: LabAssumption): string {
  if (typeof a === 'string') return a
  const b = bag(a)
  const said = text(b.text) || text(b.message)
  if (said) return b.field ? `${text(b.field)}: ${said}` : said
  const value = b.assumed ?? b.value
  return `${text(b.field) || 'A field'} was taken as ${typeof value === 'string' ? value : JSON.stringify(value)}`
}

// ---------- the period -----------------------------------------------------------

export interface LabRange {
  from: string
  to: string
}

/**
 * The dates a run may cover: where the index minutes and the option minutes
 * both exist. Null while either is unknown or the two do not overlap.
 */
export function runnableRange(cov: LabCoverage | null | undefined): LabRange | null {
  if (!cov?.indexFrom || !cov.indexTo || !cov.optionsFrom || !cov.optionsTo) return null
  const from = cov.indexFrom > cov.optionsFrom ? cov.indexFrom : cov.optionsFrom
  const to = cov.indexTo < cov.optionsTo ? cov.indexTo : cov.optionsTo
  return from <= to ? { from: from.slice(0, 10), to: to.slice(0, 10) } : null
}

export function addDays(ymd: string, days: number): string {
  return new Date(Date.parse(`${ymd}T00:00:00Z`) + days * 86_400_000).toISOString().slice(0, 10)
}

/** The last `days` of the range, or all of it when it is shorter. */
export function lastDays(range: LabRange, days: number): LabRange {
  const from = addDays(range.to, -(days - 1))
  return { from: from > range.from ? from : range.from, to: range.to }
}

/** A period moved inside the range: each end clamped; the default (the last year) when nothing is left. */
export function clampPeriod(period: Partial<LabRange>, range: LabRange): LabRange {
  const clamp = (d: string | undefined) => (!d ? null : d < range.from ? range.from : d > range.to ? range.to : d)
  const from = clamp(period.from)
  const to = clamp(period.to)
  return from && to && from <= to ? { from, to } : lastDays(range, 365)
}

/** What is wrong with a period, as issues at "period". */
export function checkPeriod(from: string, to: string, range: LabRange | null): LabIssue[] {
  const ymd = /^\d{4}-\d{2}-\d{2}$/
  if (!range) return [{ field: 'period', message: 'The dates with option data are not known yet for this index.' }]
  if (!ymd.test(from) || !ymd.test(to)) return [{ field: 'period', message: 'Pick both dates.' }]
  if (from > to) return [{ field: 'period', message: 'The start date is after the end date.' }]
  if (from < range.from || to > range.to) {
    return [{ field: 'period', message: `Option data covers ${range.from} to ${range.to}; the run must stay inside it.` }]
  }
  return []
}

// ---------- reading a result -----------------------------------------------------

/** "36.7%": a share, unsigned, one decimal. */
export function formatRate(value: number | null | undefined, digits = 1): string {
  if (value == null || !Number.isFinite(value)) return '—'
  return `${value.toFixed(digits)}%`
}

/** "+20.0" / "−12.5": points, signed with a true minus. */
export function formatPoints(value: number | null | undefined, digits = 1): string {
  if (value == null || !Number.isFinite(value)) return '—'
  const fixed = Math.abs(value).toFixed(digits)
  return value > 0 ? `+${fixed}` : value < 0 ? `−${fixed}` : fixed
}

/** Trades per session of the period; null when the period has no sessions. */
export function tradesPerDay(trades: number, sessions: number | null | undefined): number | null {
  return sessions && sessions > 0 ? trades / sessions : null
}

/**
 * The win rate against the rate the average win and loss need to break even:
 * above it the rule made money before costs, below it it lost.
 */
export function winRateReading(summary: Pick<LabSummary, 'win_rate' | 'break_even_win_rate'>): {
  tone: 'pos' | 'neg' | undefined
  words: string
} {
  const { win_rate: rate, break_even_win_rate: needed } = summary
  if (!Number.isFinite(rate) || !Number.isFinite(needed)) return { tone: undefined, words: '' }
  const gap = rate - needed
  if (Math.abs(gap) < 0.05) return { tone: undefined, words: `exactly the ${formatRate(needed)} it needs to break even` }
  return gap > 0
    ? { tone: 'pos', words: `${formatRate(gap)} above the ${formatRate(needed)} it needs to break even` }
    : { tone: 'neg', words: `${formatRate(-gap)} short of the ${formatRate(needed)} it needs to break even` }
}

export interface LabEquityPoint {
  day: string
  total: number
  afterCharges: number
}

/** The equity rows as points, one per day (the last row of a day wins), oldest first. */
export function equityPoints(rows: readonly LabEquityRow[] | null | undefined): LabEquityPoint[] {
  const byDay = new Map<string, LabEquityPoint>()
  for (const row of rows ?? []) {
    if (!Array.isArray(row) || typeof row[0] !== 'string') continue
    const total = finite(row[1])
    if (total == null) continue
    const day = row[0].slice(0, 10)
    byDay.set(day, { day, total, afterCharges: finite(row[2]) ?? total })
  }
  return [...byDay.values()].sort((a, b) => a.day.localeCompare(b.day))
}

/** "2026-01" as "Jan 2026"; anything else as it came. */
export function monthLabel(key: string): string {
  const m = /^(\d{4})-(\d{2})$/.exec(key)
  if (!m) return key
  const names = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
  const month = Number(m[2])
  return month >= 1 && month <= 12 ? `${names[month - 1]} ${m[1]}` : key
}

export type LabColumnKind = 'money' | 'rate' | 'number' | 'text'

export interface LabColumn {
  key: string
  label: string
  kind: LabColumnKind
}

const KNOWN_COLUMNS: Record<string, Omit<LabColumn, 'key'>> = {
  trades: { label: 'Trades', kind: 'number' },
  win_rate: { label: 'Win rate', kind: 'rate' },
  net: { label: 'Net', kind: 'money' },
  net_after_charges: { label: 'After charges', kind: 'money' },
  charges: { label: 'Charges', kind: 'money' },
}

/** "avg_win" as "Avg win". */
export function humanize(key: string): string {
  const words = key.replace(/_/g, ' ').trim()
  return words.charAt(0).toUpperCase() + words.slice(1)
}

/**
 * The columns of a breakdown after its key: the known ones in a fixed order,
 * then any other the report sent, each read as money, a rate or a count from
 * its name, so a column added later still shows.
 */
export function breakdownColumns(rows: readonly LabBreakdownRow[]): LabColumn[] {
  const seen = new Set<string>()
  for (const row of rows) for (const key of Object.keys(row)) if (key !== 'key') seen.add(key)
  const known = Object.keys(KNOWN_COLUMNS).filter((k) => seen.has(k)).map((key) => ({ key, ...KNOWN_COLUMNS[key] }))
  const extra = [...seen]
    .filter((k) => !(k in KNOWN_COLUMNS))
    .map((key): LabColumn => {
      const sample = rows.find((r) => r[key] != null)?.[key]
      const kind: LabColumnKind =
        typeof sample !== 'number'
          ? 'text'
          : /rate|percent|share/.test(key)
            ? 'rate'
            : /net|pnl|charge|avg|win|loss|profit|money|balance/.test(key)
              ? 'money'
              : 'number'
      return { key, label: humanize(key), kind }
    })
  return [...known, ...extra]
}

// ---------- the trades -----------------------------------------------------------

export interface LabTradeFilter {
  side: string
  result: string
  /** "yyyy-MM", or "" for every month. */
  month: string
}

export const ALL_TRADES: LabTradeFilter = { side: '', result: '', month: '' }

export function filterTrades(trades: readonly LabTradeRow[], filter: LabTradeFilter): LabTradeRow[] {
  return trades.filter(
    (t) =>
      (!filter.side || t.side === filter.side) &&
      (!filter.result || t.result === filter.result) &&
      (!filter.month || (t.day ?? '').slice(0, 7) === filter.month),
  )
}

/** The distinct values a filter offers, in order. */
export function tradeChoices(trades: readonly LabTradeRow[]): { sides: string[]; results: string[]; months: string[] } {
  const sides = new Set<string>()
  const results = new Set<string>()
  const months = new Set<string>()
  for (const t of trades) {
    if (t.side) sides.add(t.side)
    if (t.result) results.add(t.result)
    if (t.day) months.add(t.day.slice(0, 7))
  }
  return { sides: [...sides].sort(), results: [...results].sort(), months: [...months].sort() }
}

export const LAB_TRADES_PAGE = 50

/** One page of a list: page numbers from 1, clamped to the pages there are. */
export function pageOf<T>(list: readonly T[], page: number, size = LAB_TRADES_PAGE): { rows: T[]; page: number; pages: number } {
  const pages = Math.max(1, Math.ceil(list.length / size))
  const p = Math.min(Math.max(1, Math.floor(page) || 1), pages)
  return { rows: list.slice((p - 1) * size, p * size), page: p, pages }
}

// ---------- the trade chart ------------------------------------------------------

const IST_OFFSET_S = 19_800

/**
 * A chart time as seconds whose UTC reading is the IST wall clock, the way
 * the console's charts label their axes: an epoch (seconds or milliseconds)
 * or a zoned ISO stamp is shifted by IST; an unzoned stamp or "09:30" (on
 * `day`) already is IST. Null for anything else.
 */
export function chartSeconds(t: unknown, day: string): number | null {
  if (typeof t === 'number' && Number.isFinite(t)) return Math.floor(t > 1e11 ? t / 1000 : t) + IST_OFFSET_S
  if (typeof t !== 'string' || !t.trim()) return null
  const s = t.trim()
  const hm = /^(\d{1,2}):(\d{2})(?::(\d{2}))?$/.exec(s)
  if (hm) {
    const base = Date.parse(`${day}T00:00:00Z`)
    if (Number.isNaN(base)) return null
    return base / 1000 + Number(hm[1]) * 3600 + Number(hm[2]) * 60 + Number(hm[3] ?? 0)
  }
  const iso = s.replace(' ', 'T')
  const zoned = /(Z|[+-]\d{2}:?\d{2})$/i.test(iso)
  const ms = Date.parse(zoned ? iso : `${iso}Z`)
  if (Number.isNaN(ms)) return null
  return Math.floor(ms / 1000) + (zoned ? IST_OFFSET_S : 0)
}

export interface LabLinePoint {
  time: number
  value: number
}

/** A bar list as a close line, ascending and one point a time; bars that cannot be read are dropped. */
export function barsToLine(bars: unknown, day: string): LabLinePoint[] {
  if (!Array.isArray(bars)) return []
  const byTime = new Map<number, number>()
  for (const bar of bars) {
    if (!Array.isArray(bar) || bar.length < 5) continue
    const time = chartSeconds(bar[0], day)
    const close = finite(bar[4])
    if (time != null && close != null) byTime.set(time, close)
  }
  return [...byTime.entries()].sort((a, b) => a[0] - b[0]).map(([time, value]) => ({ time, value }))
}

/** The time in `times` (ascending) nearest to `t`, so a marker lands on a point the series has. */
export function snapTime(times: readonly number[], t: number): number | null {
  if (times.length === 0) return null
  let best = times[0]
  for (const x of times) if (Math.abs(x - t) < Math.abs(best - t)) best = x
  return best
}

/**
 * Which line a level belongs on: the option's premium or the index. The chart
 * endpoint sends a bare number, and a NIFTY stop of 25,973 and a premium
 * target of 150 are a hundred times apart, so the nearer line (by ratio) wins.
 */
export function levelPane(level: number, option: readonly LabLinePoint[], index: readonly LabLinePoint[]): 'option' | 'index' | null {
  const mid = (line: readonly LabLinePoint[]) => (line.length ? line[Math.floor(line.length / 2)].value : null)
  const o = mid(option)
  const i = mid(index)
  if (!(level > 0)) return null
  const distance = (ref: number | null) => (ref && ref > 0 ? Math.abs(Math.log(level / ref)) : Number.POSITIVE_INFINITY)
  const dO = distance(o)
  const dI = distance(i)
  if (dO === Number.POSITIVE_INFINITY && dI === Number.POSITIVE_INFINITY) return null
  return dO <= dI ? 'option' : 'index'
}

// ---------- the expression boxes -------------------------------------------------

/**
 * `insert` put into `value` over the selection [start, end), with a space
 * either side where it would otherwise run into a word; the caret after it.
 */
export function insertAt(value: string, start: number, end: number, insert: string): { value: string; caret: number } {
  const s = Math.max(0, Math.min(start, value.length))
  const e = Math.max(s, Math.min(end, value.length))
  const before = value.slice(0, s)
  const after = value.slice(e)
  const lead = before && !/[\s(,]$/.test(before) ? ' ' : ''
  const tail = after && !/^[\s),]/.test(after) ? ' ' : ''
  const next = `${before}${lead}${insert}${tail}${after}`
  return { value: next, caret: before.length + lead.length + insert.length }
}

// ---------- the conditions reference (section 3) -------------------------------

export interface LabReference {
  group: string
  /** What is inserted. */
  write: string
  means: string
  /** More words the search matches. */
  tags?: string
}

export const LAB_REFERENCE_GROUPS = ['Candles', 'Indicators', 'Today and yesterday', 'Time and expiry', 'Logic', 'Ready-made'] as const

export const LAB_REFERENCE: readonly LabReference[] = [
  { group: 'Candles', write: 'c0.close', means: 'Close of the candle that just closed. c1 is the one before it, c2 the one before that.', tags: 'candle 1 2 3 last previous' },
  { group: 'Candles', write: 'c0.open', means: 'Open of the candle that just closed.' },
  { group: 'Candles', write: 'c0.high', means: 'High of the candle that just closed.' },
  { group: 'Candles', write: 'c0.low', means: 'Low of the candle that just closed.' },
  { group: 'Candles', write: 'c1.high', means: 'High of the candle before it.', tags: 'previous candle' },
  { group: 'Candles', write: 'c1.low', means: 'Low of the candle before it.', tags: 'previous candle' },
  { group: 'Candles', write: 'c0.body', means: 'Size of the body: close minus open, without sign.' },
  { group: 'Candles', write: 'c0.range', means: 'High minus low.' },
  { group: 'Candles', write: 'c0.mid', means: 'Halfway between high and low.', tags: 'middle' },
  { group: 'Candles', write: 'c0.upper_wick', means: 'From the top of the body to the high.', tags: 'shadow' },
  { group: 'Candles', write: 'c0.lower_wick', means: 'From the low to the bottom of the body.', tags: 'shadow' },
  { group: 'Candles', write: 'c0.green', means: 'True when the candle closed above its open.', tags: 'bullish up' },
  { group: 'Candles', write: 'c0.red', means: 'True when the candle closed below its open.', tags: 'bearish down' },

  { group: 'Indicators', write: 'ema(20)', means: 'Exponential moving average of 20 candles, at the candle that just closed.', tags: 'moving average' },
  { group: 'Indicators', write: 'sma(50)', means: 'Simple moving average of 50 candles.', tags: 'moving average' },
  { group: 'Indicators', write: 'ema(20, ago=1)', means: 'Any indicator one candle back: ago=n for n candles back.', tags: 'previous earlier' },
  { group: 'Indicators', write: 'rsi(14)', means: 'RSI of 14 candles, 0 to 100.', tags: 'momentum overbought oversold' },
  { group: 'Indicators', write: 'atr(14)', means: 'Average true range of 14 candles, in index points.', tags: 'volatility' },
  { group: 'Indicators', write: 'adx(14)', means: 'Trend strength of 14 candles, whichever way it points.', tags: 'trend' },
  { group: 'Indicators', write: 'plus_di(14)', means: 'The up side of ADX.', tags: 'dmi' },
  { group: 'Indicators', write: 'minus_di(14)', means: 'The down side of ADX.', tags: 'dmi' },
  { group: 'Indicators', write: 'supertrend(10, 3)', means: 'The Supertrend line (period 10, multiplier 3).' },
  { group: 'Indicators', write: 'supertrend_dir(10, 3)', means: 'Supertrend direction: 1 up, -1 down.', tags: 'bullish bearish' },
  { group: 'Indicators', write: 'bb_upper(20, 2)', means: 'Upper Bollinger band (20 candles, 2 deviations).', tags: 'bollinger' },
  { group: 'Indicators', write: 'bb_mid(20, 2)', means: 'Middle Bollinger band.', tags: 'bollinger' },
  { group: 'Indicators', write: 'bb_lower(20, 2)', means: 'Lower Bollinger band.', tags: 'bollinger' },
  { group: 'Indicators', write: 'macd(12, 26, 9)', means: 'MACD line.' },
  { group: 'Indicators', write: 'macd_signal(12, 26, 9)', means: 'MACD signal line.' },
  { group: 'Indicators', write: 'macd_hist(12, 26, 9)', means: 'MACD histogram: the line minus the signal.' },
  { group: 'Indicators', write: 'stoch_k(14, 3)', means: 'Stochastic %K.', tags: 'stochastic' },
  { group: 'Indicators', write: 'stoch_d(14, 3)', means: 'Stochastic %D.', tags: 'stochastic' },
  { group: 'Indicators', write: 'highest(10)', means: 'Highest high of the last 10 candles, up to the one that just closed.', tags: 'max swing' },
  { group: 'Indicators', write: 'lowest(10)', means: 'Lowest low of the last 10 candles.', tags: 'min swing' },

  { group: 'Today and yesterday', write: 'day.open', means: "Today's open." },
  { group: 'Today and yesterday', write: 'day.high', means: "Today's high so far." },
  { group: 'Today and yesterday', write: 'day.low', means: "Today's low so far." },
  { group: 'Today and yesterday', write: 'prev_day.high', means: "Yesterday's high. Also .open, .low, .close, .range.", tags: 'previous day pdh' },
  { group: 'Today and yesterday', write: 'prev_day.low', means: "Yesterday's low.", tags: 'previous day pdl' },
  { group: 'Today and yesterday', write: 'prev_day.close', means: "Yesterday's close.", tags: 'previous day' },
  { group: 'Today and yesterday', write: 'prev_day.range', means: "Yesterday's high minus low.", tags: 'previous day' },
  { group: 'Today and yesterday', write: 'adr(10)', means: 'Average daily range (high minus low) of the previous 10 days.' },
  { group: 'Today and yesterday', write: 'gap', means: "Today's open minus yesterday's close, in points." },
  { group: 'Today and yesterday', write: 'gap_percent', means: 'The same gap in percent.' },
  { group: 'Today and yesterday', write: 'orb(15).high', means: 'High of the first 15 minutes from 09:15. Also .low and .range. Not known before 09:30.', tags: 'opening range breakout' },
  { group: 'Today and yesterday', write: 'orb(15).low', means: 'Low of the first 15 minutes from 09:15.', tags: 'opening range breakout' },
  { group: 'Today and yesterday', write: 'window("09:20", "09:30").high', means: 'High of a time window. Also .low and .range. Not known before it ends.', tags: 'range time' },

  { group: 'Time and expiry', write: 'time', means: "The setup candle's close time as a number: 09:30 is 930.", tags: 'clock hour minute' },
  { group: 'Time and expiry', write: 'weekday', means: '0 Monday, 1 Tuesday, 2 Wednesday, 3 Thursday, 4 Friday.', tags: 'day of week' },
  { group: 'Time and expiry', write: 'is_expiry', means: 'True on the nearest weekly expiry day.' },
  { group: 'Time and expiry', write: 'days_to_expiry', means: 'Days to the nearest weekly expiry.' },

  { group: 'Logic', write: 'cross_above(ema(9), ema(21))', means: 'The first crossed above the second on this candle.', tags: 'crossover' },
  { group: 'Logic', write: 'cross_below(ema(9), ema(21))', means: 'The first crossed below the second on this candle.', tags: 'crossunder' },
  { group: 'Logic', write: 'and', means: 'Both sides must hold. Rows of a list are already joined by and.' },
  { group: 'Logic', write: 'or', means: 'Either side may hold.' },
  { group: 'Logic', write: 'not', means: 'Turns true into false: not is_expiry.' },
  { group: 'Logic', write: 'abs(gap)', means: 'Without sign. Also min(a, b) and max(a, b).', tags: 'absolute' },
  { group: 'Logic', write: '20 < rsi(14) < 80', means: 'Comparisons can be chained. + - * / work as usual.', tags: 'between' },

  { group: 'Ready-made', write: 'c0.high > c1.high', means: 'Broke above the candle before (pair with c0.low > c1.low for "only the top side").', tags: 'breakout higher high' },
  { group: 'Ready-made', write: 'c0.low < c1.low', means: 'Broke below the candle before.', tags: 'breakdown lower low' },
  { group: 'Ready-made', write: 'c0.close > ema(20)', means: 'Closed above the 20 EMA.' },
  { group: 'Ready-made', write: 'rsi(14) > 60', means: 'RSI above 60.' },
  { group: 'Ready-made', write: 'supertrend_dir(10, 3) == 1', means: 'Supertrend points up.' },
  { group: 'Ready-made', write: 'c0.close > orb(15).high', means: 'Closed above the opening range.', tags: 'orb breakout' },
  { group: 'Ready-made', write: 'c0.body >= 0.5 * c0.range', means: 'A body at least half the candle.', tags: 'strong candle' },
  { group: 'Ready-made', write: 'prev_day.range <= 0.8 * adr(10)', means: 'Yesterday was a quiet day: a day filter.', tags: 'narrow range day filter' },
  { group: 'Ready-made', write: 'abs(gap_percent) < 0.5', means: 'Today did not gap more than half a percent.', tags: 'day filter' },
  { group: 'Ready-made', write: 'time <= 1430', means: 'Only setups up to 14:30.', tags: 'time filter' },
  { group: 'Ready-made', write: 'not is_expiry', means: 'Skip expiry days.', tags: 'day filter' },
]

/** The reference entries whose words hold every word of the query, in catalogue order. */
export function searchReference(query: string, reference: readonly LabReference[] = LAB_REFERENCE): LabReference[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean)
  if (words.length === 0) return [...reference]
  return reference.filter((r) => {
    const hay = `${r.write} ${r.means} ${r.tags ?? ''} ${r.group}`.toLowerCase()
    return words.every((w) => hay.includes(w))
  })
}

/** Placeholder for the words box: the owner's own example, shortened. */
export const LAB_TEXT_PLACEHOLDER =
  'NIFTY 50 3-Candle Breakout. 5-minute candles from 09:20 (ignore 09:15). Candle 1 = base, Candle 2 must break only one side ' +
  'of Candle 1 without touching the other, buy CE/PE at the open of Candle 3. Strike: nearest 100. 2 lots. Target premium +20. ' +
  'Stop at the opposite extreme of Candle 2. Last trade 15:10, square off 15:15.'
