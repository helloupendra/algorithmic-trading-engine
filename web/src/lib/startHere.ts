/**
 * Mutual funds → Start here (/funds): a few questions and a plan for someone
 * new to money. The arithmetic, the fixed tables and the order of the
 * questions live here so they can be tested on every branch; the words live
 * in startHereText.ts.
 *
 * Education, never advice: the fund type comes from a fixed table built on
 * AMFI's and SEBI's investor education (below), the amounts from a fixed rule
 * written out on the page, and the funds the page lists from one rule the API
 * applies to every type (MutualFundTypesService.Rule). Nothing is chosen for
 * the reader.
 */

import { addMonths, navIndexOnOrAfter, type NavPoint } from './fundCalc'

export type Horizon = 'within-1y' | '1-3y' | '3-5y' | '5y-plus'
export type Reaction = 'take-out' | 'wait' | 'put-more'
export type Emergency = 'none' | 'some' | 'enough'
export type Debt = 'yes' | 'no'

/** The fund types Start here can name: the API's type ids (FundTypes.cs). */
export type StartTypeId = 'liquid' | 'short-duration' | 'conservative-hybrid' | 'balanced-advantage' | 'index-nifty-50'

export const HORIZONS: readonly Horizon[] = ['within-1y', '1-3y', '3-5y', '5y-plus']
export const REACTIONS: readonly Reaction[] = ['take-out', 'wait', 'put-more']
export const EMERGENCIES: readonly Emergency[] = ['none', 'some', 'enough']
export const DEBTS: readonly Debt[] = ['yes', 'no']

/** The years "What this could grow to" starts on, one per answer to the "when" question. */
export const HORIZON_YEARS: Record<Horizon, number> = {
  'within-1y': 1,
  '1-3y': 2,
  '3-5y': 4,
  '5y-plus': 10,
}

/**
 * When the money is needed, and what the reader would do after a 30% fall,
 * to a fund type. A fixed table, the same for every reader.
 *
 * Built on AMFI's investor education (mutualfundssahihai.com, "Long Term and
 * Short Term Investment Plans for your choice"): liquid funds for the very
 * short term, less than a year; short-term bond funds for 1 to 3 years;
 * equity-oriented funds for 5 years and more. AMFI's "Which Mutual Fund should
 * I choose for mid-term investment?" puts hybrid funds that hold mostly debt
 * with some equity (SEBI's conservative hybrid category) in the 3 to 5 years.
 * SEBI's categorisation circular (SEBI/HO/IMD/DF3/CIR/P/2017/114, 6 Oct 2017)
 * defines the categories: liquid (up to 91 days), short duration (Macaulay
 * duration 1 to 3 years), conservative hybrid (10-25% equity), balanced
 * advantage / dynamic asset allocation (equity and debt managed dynamically),
 * index funds (replicate an index). A reader who would take the money out
 * after a fall is given the type that falls less over the same time.
 */
export function fundTypeFor(horizon: Horizon, reaction: Reaction): StartTypeId {
  switch (horizon) {
    case 'within-1y':
      return 'liquid'
    case '1-3y':
      return 'short-duration'
    case '3-5y':
      return reaction === 'take-out' ? 'conservative-hybrid' : 'balanced-advantage'
    case '5y-plus':
      return reaction === 'take-out' ? 'balanced-advantage' : 'index-nifty-50'
  }
}

/**
 * The "after a fall" question changes the fund type only for money kept 3
 * years or more (fundTypeFor), so it is asked only then.
 */
export function asksReaction(horizon: Horizon): boolean {
  return horizon === '3-5y' || horizon === '5y-plus'
}

// ---------- the questions, in the order this reader gets them ----------

/** Every answer, null until given. `kept` is the rupees kept aside, asked only when `emergency` is "some". */
export interface Answers {
  income: number | null
  spending: number | null
  debt: Debt | null
  emergency: Emergency | null
  kept: number | null
  horizon: Horizon | null
  reaction: Reaction | null
}

export type Question = keyof Answers
export type Screen = Question | 'plan' | 'stop'

export const NO_ANSWERS: Answers = { income: null, spending: null, debt: null, emergency: null, kept: null, horizon: null, reaction: null }

/** The smallest monthly SIP most funds take. */
export const MIN_SIP = 500

/** Income less spending; null until both are known. */
export function leftOf(a: Pick<Answers, 'income' | 'spending'>): number | null {
  return a.income == null || a.spending == null ? null : a.income - a.spending
}

/** Too little is left for a plan: nothing, or under the smallest SIP. */
export function stopsAfterSpending(a: Pick<Answers, 'income' | 'spending'>): boolean {
  const left = leftOf(a)
  return left != null && left < MIN_SIP
}

/**
 * The questions this reader is asked, in order, given the answers so far: the
 * kind stop after spending when too little is left; "how much is kept aside"
 * only after "some"; "after a fall" only for money kept 3 years or more (and
 * while the "when" question is unanswered, since it may come).
 */
export function questionsFor(a: Answers): Question[] {
  if (stopsAfterSpending(a)) return ['income', 'spending']
  const q: Question[] = ['income', 'spending', 'debt', 'emergency']
  if (a.emergency === 'some') q.push('kept')
  q.push('horizon')
  if (a.horizon == null || asksReaction(a.horizon)) q.push('reaction')
  return q
}

/** The first question still to answer; null when every one this reader gets is answered. */
export function firstMissing(a: Answers): Question | null {
  return questionsFor(a).find((q) => a[q] == null) ?? null
}

/** Where "Next" goes after question `q`: the next question in order, the plan, or the stop screen. */
export function screenAfter(a: Answers, q: Question): Screen {
  if (q === 'spending' && stopsAfterSpending(a)) return 'stop'
  const list = questionsFor(a)
  const next = list[list.indexOf(q) + 1]
  return next ?? firstMissing(a) ?? 'plan'
}

/** Where "Back" goes from a screen; null on the first question. */
export function screenBefore(a: Answers, s: Screen): Question | null {
  if (s === 'stop') return 'spending'
  const list = questionsFor(a)
  if (s === 'plan') return list[list.length - 1]
  const i = list.indexOf(s)
  return i > 0 ? list[i - 1] : null
}

/** The plan's input once every question this reader gets is answered; null before. */
export function planInputOf(a: Answers): PlanInput | null {
  if (firstMissing(a) != null || stopsAfterSpending(a)) return null
  return {
    income: a.income!,
    spending: a.spending!,
    debt: a.debt!,
    emergency: a.emergency!,
    kept: a.kept,
    horizon: a.horizon!,
    reaction: a.reaction ?? 'wait',
  }
}

// ---------- answers handed over by a link ----------

/** Questions 1 and 2, in whole rupees a month, as the budget helper hands them to Start here. */
export type StartHereCarry = { startHere: { income: number; spending: number } }

/**
 * The link state for Start here with questions 1 and 2 already answered: the
 * budget helper's "Plan this" link. It rides in the browser's history entry,
 * not the address, so the amounts reach no server, log or shared link; Start
 * here stores nothing.
 */
export function startHereState(income: number, spending: number): StartHereCarry {
  return { startHere: { income: Math.round(income), spending: Math.max(0, Math.round(spending)) } }
}

const LARGEST_AMOUNT = 1e12

/** The answers a link's state carries: income above 0 and, with it, spending of 0 or more, in whole rupees; none otherwise. */
export function answersFromState(state: unknown): Answers {
  const carried = (state as Partial<StartHereCarry> | null)?.startHere
  const read = (v: unknown): number | null =>
    typeof v === 'number' && Number.isFinite(v) && v >= 0 && v < LARGEST_AMOUNT ? Math.round(v) : null
  const income = read(carried?.income)
  if (income == null || income <= 0) return NO_ANSWERS
  return { ...NO_ANSWERS, income, spending: read(carried?.spending) }
}

/** The screen Start here opens on: the first question still to answer, or the stop screen when nothing is left after spending. */
export function openingScreen(a: Answers): Screen {
  if (a.income == null) return 'income'
  if (a.spending == null) return 'spending'
  return screenAfter(a, 'spending')
}

// ---------- the amount rule ----------

/** An old link to /funds?search=… opens the explorer, now at /funds/explore; null for Start here's own address. */
const EXPLORER_PARAMS = ['search', 'category', 'plan', 'option', 'sort', 'dir', 'page']

export function explorerAddress(search: string): string | null {
  const params = new URLSearchParams(search)
  return EXPLORER_PARAMS.some((k) => params.has(k)) ? `/funds/explore${search.startsWith('?') ? search : `?${search}`}` : null
}

const GROUPING = new Intl.NumberFormat('en-IN', { maximumFractionDigits: 0 })

/**
 * An amount box's text with the digits grouped the Indian way as they are
 * typed: "35000" → "35,000", "150000" → "1,50,000". Anything but digits is
 * dropped (rupees here are whole), leading zeros too, and at most 12 digits
 * are kept. "" stays "".
 */
export function groupDigits(text: string): string {
  const digits = text
    .replace(/\D/g, '')
    .replace(/^0+(?=\d)/, '')
    .slice(0, 12)
  return digits === '' ? '' : GROUPING.format(Number(digits))
}

/** How many digits come before the caret, so it can be put back after the same digit once the text is regrouped. */
export function digitsBefore(text: string, caret: number | null): number {
  return (text.slice(0, caret ?? text.length).match(/\d/g) ?? []).length
}

/** Rupees to the nearest ₹100. */
export function roundTo100(rupees: number): number {
  return Math.round(rupees / 100) * 100
}

/** Of the money left each month, this share stays in the bank as a spending buffer. */
export const BANK_SHARE = 0.2
/** Emergency money: this many months of spending. */
export const EMERGENCY_MONTHS = 6
/** While the emergency money is being built, this share of what is invested goes to it. */
export const EMERGENCY_SHARE = 0.5
/** While a costly loan is paid off, this share of what could be invested goes to it. */
export const LOAN_SHARE = 0.8
/** Emergency money that fills in fewer months than this is called quick. */
export const QUICK_MONTHS = 3

/**
 * Emergency money: the target (6 months of spending), what is kept aside
 * already (the amount the reader gave after "some"), and whether that is
 * enough. The "when" question opens with a line that depends on it.
 */
export function emergencyFor(spending: number, emergency: Emergency, kept: number | null = null): { target: number; held: number; met: boolean } {
  const target = roundTo100(EMERGENCY_MONTHS * Math.max(0, spending))
  const held = emergency === 'enough' ? target : emergency === 'some' ? Math.min(target, roundTo100(Math.max(0, kept ?? 0))) : 0
  return { target, held, met: target - held <= 0 }
}

export interface PlanInput {
  income: number
  spending: number
  debt: Debt
  emergency: Emergency
  /** Rupees kept aside, when `emergency` is "some". */
  kept: number | null
  horizon: Horizon
  reaction: Reaction
}

/** One monthly amount and where it goes. */
export type Bucket =
  | {
      /** Emergency money in a liquid fund, until `target` is reached. */
      kind: 'emergency'
      typeId: 'liquid'
      monthly: number
      /** What the fund has to reach: six months of spending, less what is kept aside already. */
      target: number
      /** Months until it gets there, rounded up. */
      months: number
    }
  | {
      /** The goal's money. */
      kind: 'goal'
      typeId: StartTypeId
      monthly: number
    }
  | {
      /** A goal within a year with emergency money still to build: one liquid fund for both. */
      kind: 'both'
      typeId: 'liquid'
      monthly: number
    }

export type StopReason = 'nothing-left' | 'too-little'

export interface Plan {
  kind: 'plan'
  /** Income less spending, to the nearest ₹100. */
  saved: number
  /** What goes into funds (or the loan) each month: 80% of what is left, to the nearest ₹100, at least ₹500. */
  investable: number
  /** 80% of what is left was under ₹500, so the plan starts at ₹500, the smallest SIP most funds take. */
  minimumStart: boolean
  /** What stays in the bank: the rest of `saved`. */
  bank: number
  /** Six months of spending, what is kept aside already, and whether that is enough. */
  emergencyTarget: number
  emergencyHeld: number
  emergencyMet: boolean
  goalType: StartTypeId
  /** While a costly loan is paid off: most of `investable` to it, a small liquid start; null without one. */
  loan: { monthly: number; start: number } | null
  /** The plan proper; with a loan, once the loan is cleared. */
  buckets: Bucket[]
  /** Once the emergency money is there, the whole `investable` goes to the goal type. Null when nothing changes. */
  afterTarget: { monthly: number; typeId: StartTypeId } | null
  /** The emergency money is there in under 3 months. */
  quick: boolean
}

export type PlanResult = { kind: 'stop'; reason: StopReason; surplus: number } | Plan

/**
 * The amount rule, the same for every reader:
 *
 * - left = income − spending; nothing left stops the plan, and so does under
 *   ₹500, the smallest SIP most funds take;
 * - 20% of it stays in the bank as a spending buffer, 80% is invested; under
 *   ₹500 that becomes ₹500;
 * - a credit card bill or personal loan not paid in full each month comes
 *   first: 80% of the invested amount goes to it, the rest (at least ₹500, or
 *   nothing when that is too much) starts the emergency money in a liquid
 *   fund; the plan below then starts once the loan is cleared;
 * - emergency money is 6 months of spending: none kept aside counts as ₹0,
 *   "some" as the amount the reader gave, "6 months or more" as reached;
 * - until it is reached, half of the invested amount goes to a liquid fund
 *   for it and half to the goal's type; once reached, all of it goes to the
 *   goal's type. When either half would be under ₹500, all of it goes to the
 *   emergency money first;
 * - a goal within a year puts everything in a liquid fund, as one line;
 * - every amount is rounded to ₹100.
 */
export function planFor(input: PlanInput): PlanResult {
  const surplus = input.income - input.spending
  if (!(surplus > 0)) return { kind: 'stop', reason: 'nothing-left', surplus }
  if (surplus < MIN_SIP) return { kind: 'stop', reason: 'too-little', surplus }
  const saved = roundTo100(surplus)
  const rounded = roundTo100(surplus * (1 - BANK_SHARE))
  const minimumStart = rounded < MIN_SIP
  const investable = minimumStart ? MIN_SIP : rounded

  const { target: emergencyTarget, held: emergencyHeld, met: emergencyMet } = emergencyFor(input.spending, input.emergency, input.kept)
  const goalType = fundTypeFor(input.horizon, input.reaction)

  let loan: Plan['loan'] = null
  if (input.debt === 'yes') {
    let start = roundTo100(investable * (1 - LOAN_SHARE))
    if (start < MIN_SIP) start = investable >= 2 * MIN_SIP ? MIN_SIP : 0
    loan = { monthly: investable - start, start }
  }

  const base = {
    kind: 'plan' as const,
    saved,
    investable,
    minimumStart,
    bank: Math.max(0, saved - investable),
    emergencyTarget,
    emergencyHeld,
    emergencyMet,
    goalType,
    loan,
  }

  if (input.horizon === 'within-1y') {
    return { ...base, buckets: [{ kind: emergencyMet ? 'goal' : 'both', typeId: 'liquid', monthly: investable }], afterTarget: null, quick: false }
  }
  if (emergencyMet) {
    return { ...base, buckets: [{ kind: 'goal', typeId: goalType, monthly: investable }], afterTarget: null, quick: false }
  }

  const target = emergencyTarget - emergencyHeld
  const half = roundTo100(investable * EMERGENCY_SHARE)
  const split = half >= MIN_SIP && investable - half >= MIN_SIP
  const toEmergency = split ? half : investable
  const months = Math.ceil(target / toEmergency)
  const buckets: Bucket[] = [{ kind: 'emergency', typeId: 'liquid', monthly: toEmergency, target, months }]
  if (split) buckets.push({ kind: 'goal', typeId: goalType, monthly: investable - toEmergency })
  return { ...base, buckets, afterTarget: { monthly: investable, typeId: goalType }, quick: months < QUICK_MONTHS }
}

/**
 * Whether the emergency money is still filling when the goal comes due (at
 * the years the "when" answer stands for, the ones "What this could grow to"
 * starts on): "after that, put the full ₹X in …" would then describe a time
 * after the goal, so the plan says to start a new one instead.
 */
export function fillsPastGoal(plan: Plan, horizon: Horizon): boolean {
  const emergency = plan.buckets.find((b) => b.kind === 'emergency')
  return emergency?.kind === 'emergency' && plan.afterTarget != null && emergency.months >= HORIZON_YEARS[horizon] * 12
}

// ---------- "your plan so far" ----------

export type SoFarItem =
  | { kind: 'income'; amount: number }
  | { kind: 'left'; amount: number }
  | { kind: 'stop'; amount: number }
  | { kind: 'loan'; amount: number; start: number }
  | { kind: 'emergency'; monthly: number; months: number }
  | { kind: 'emergency-ready' }
  | { kind: 'goal'; monthly: number; typeId: StartTypeId }
  | { kind: 'both'; monthly: number }

/**
 * The plan as far as the answers go, one line per thing known: what comes in
 * once the income is in, then what is left once spending is in too (it says
 * more, and the bar stays short on a phone); the loan's share once that is answered;
 * the emergency money once it is answered (with half going to it, as the
 * rule says, until the "when" answer says otherwise); the goal once the type
 * is known.
 */
export function planSoFar(a: Answers): SoFarItem[] {
  const left = leftOf(a)
  if (left == null) return a.income != null && a.income > 0 ? [{ kind: 'income', amount: a.income }] : []
  // The exact amount: ₹460 rounded to ₹500 would read as enough for a ₹500 SIP.
  if (left < MIN_SIP) return [{ kind: 'stop', amount: Math.max(0, left) }]
  const items: SoFarItem[] = [{ kind: 'left', amount: roundTo100(left) }]
  const draft = planFor({
    income: a.income!,
    spending: a.spending!,
    debt: a.debt ?? 'no',
    emergency: a.emergency ?? 'none',
    kept: a.kept,
    horizon: a.horizon ?? '5y-plus',
    reaction: a.reaction ?? 'wait',
  })
  if (draft.kind !== 'plan') return items
  if (a.debt === 'yes' && draft.loan) items.push({ kind: 'loan', amount: draft.loan.monthly, start: draft.loan.start })

  const emergencyKnown = a.emergency != null && (a.emergency !== 'some' || a.kept != null)
  const typeKnown = a.horizon != null && (!asksReaction(a.horizon) || a.reaction != null)
  if (!emergencyKnown) return items
  if (a.horizon === 'within-1y') {
    const b = draft.buckets[0]
    items.push(b.kind === 'both' ? { kind: 'both', monthly: b.monthly } : { kind: 'emergency-ready' })
    if (b.kind === 'goal') items.push({ kind: 'goal', monthly: b.monthly, typeId: 'liquid' })
    return items
  }
  const em = draft.buckets.find((b) => b.kind === 'emergency')
  items.push(em && em.kind === 'emergency' ? { kind: 'emergency', monthly: em.monthly, months: em.months } : { kind: 'emergency-ready' })
  if (typeKnown) {
    const goal = draft.buckets.find((b) => b.kind === 'goal')
    if (goal) items.push({ kind: 'goal', monthly: goal.monthly, typeId: goal.typeId })
    else if (draft.afterTarget) items.push({ kind: 'goal', monthly: draft.afterTarget.monthly, typeId: draft.afterTarget.typeId })
  }
  return items
}

/**
 * What the "when" question opens with about the emergency money: "ready" (it
 * is there, so everything goes to the goal), "half" (half builds it first, the
 * other half goes to the goal) or "all" (either half would be under ₹500, so
 * all of it builds the emergency money first). Null until the emergency
 * answer, and the amount kept aside after "some", are in.
 */
export function emergencyContext(a: Answers): 'ready' | 'half' | 'all' | null {
  if (a.income == null || a.spending == null || a.emergency == null || (a.emergency === 'some' && a.kept == null)) return null
  const draft = planFor({
    income: a.income,
    spending: a.spending,
    debt: a.debt ?? 'no',
    emergency: a.emergency,
    kept: a.kept,
    horizon: '5y-plus',
    reaction: 'wait',
  })
  if (draft.kind !== 'plan') return null
  if (draft.emergencyMet) return 'ready'
  return draft.buckets.length > 1 ? 'half' : 'all'
}

// ---------- what the money could grow to ----------

export interface Growth {
  months: number
  invested: number
  /** What the payments add up to at the rate, each paid at the start of its month. */
  value: number
  /** The monthly rate the yearly one compounds to, a fraction. */
  monthlyRate: number
}

/** The monthly rate a yearly percent compounds to: (1 + yearly)^(1/12) − 1. */
export function monthlyRateOf(yearlyPct: number): number {
  return Math.pow(1 + yearlyPct / 100, 1 / 12) - 1
}

/**
 * A monthly amount paid at the start of each month for `years`, growing at
 * `yearlyPct` a year: the monthly rate is (1 + yearly)^(1/12) − 1, and the
 * value is amount × ((1 + m)^n − 1) / m × (1 + m). ₹5,000 for 10 years at
 * 6.1% is about ₹8.21 lakh.
 */
export function sipGrowth(monthly: number, years: number, yearlyPct: number): Growth {
  const months = Math.round(years * 12)
  const m = monthlyRateOf(yearlyPct)
  const value = Math.abs(m) < 1e-12 ? monthly * months : monthly * ((Math.pow(1 + m, months) - 1) / m) * (1 + m)
  return { months, invested: monthly * months, value, monthlyRate: m }
}

/**
 * The past yearly rate a projection uses: the type's middle fund over the
 * last 10 years for 10 years or more, over the last 5 years for less (a
 * 1-year figure swings too much to stand for a year ahead). Falls back to
 * the other when one is missing; null when both are.
 */
export function growthRate(years: number, median5yPct: number | null, median10yPct: number | null): { pct: number; overYears: 5 | 10 } | null {
  const ten = median10yPct == null ? null : { pct: median10yPct, overYears: 10 as const }
  const five = median5yPct == null ? null : { pct: median5yPct, overYears: 5 as const }
  return years >= 10 ? (ten ?? five) : (five ?? ten)
}

/** The goal's monthly amount month by month: its line while emergency money is built, then the full amount. */
function goalSchedule(plan: Plan, months: number): { first: { monthly: number; months: number }; then: { monthly: number; months: number } | null } {
  const goal = plan.buckets.find((b) => b.kind !== 'emergency')
  const emergency = plan.buckets.find((b) => b.kind === 'emergency')
  const firstMonthly = goal?.monthly ?? 0
  const firstMonths = emergency && plan.afterTarget ? Math.min(months, emergency.months) : months
  const thenMonthly = plan.afterTarget?.monthly ?? firstMonthly
  const thenMonths = months - firstMonths
  return {
    first: { monthly: firstMonthly, months: firstMonths },
    then: thenMonths > 0 && thenMonthly !== firstMonthly ? { monthly: thenMonthly, months: thenMonths } : null,
  }
}

export interface PathPoint {
  /** Months from the start. */
  month: number
  invested: number
  value: number
}

/**
 * The goal's money month by month at `yearlyPct`: point m is the value at the
 * end of month m of the payments made at the start of months 0 to m − 1 (the
 * goal's line while emergency money is built, then the full amount).
 */
export function planPath(plan: Plan, years: number, yearlyPct: number): PathPoint[] {
  const months = Math.round(years * 12)
  const { first, then } = goalSchedule(plan, months)
  const m = monthlyRateOf(yearlyPct)
  const points: PathPoint[] = [{ month: 0, invested: 0, value: 0 }]
  let value = 0
  let invested = 0
  for (let i = 0; i < months; i++) {
    const payment = i < first.months ? first.monthly : (then?.monthly ?? first.monthly)
    invested += payment
    value = (value + payment) * (1 + m)
    points.push({ month: i + 1, invested, value })
  }
  return points
}

export interface PlanGrowth extends Growth {
  /** The goal's monthly amount while emergency money is being built, and for how many months. */
  first: { monthly: number; months: number }
  /** The amount after that, and for how many months; null when the goal's amount never changes in the time. */
  then: { monthly: number; months: number } | null
}

/** What the money for the goal could grow to in `years` at `yearlyPct`: the end of planPath, with its two amounts. */
export function planGrowth(plan: Plan, years: number, yearlyPct: number): PlanGrowth {
  const path = planPath(plan, years, yearlyPct)
  const end = path[path.length - 1]
  return { months: end.month, invested: end.invested, value: end.value, monthlyRate: monthlyRateOf(yearlyPct), ...goalSchedule(plan, end.month) }
}

/** What ₹1,00,000 showed at a fall's lowest point, from the fall in percent (−37.948 → ₹62,052). */
export function lowestOfLakh(fallPct: number): number {
  return Math.round(100_000 * (1 + fallPct / 100))
}

// ---------- the plan on real past NAVs ----------

export interface Replay {
  /** The first instalment's NAV day and the last NAV day. */
  start: string
  end: string
  instalments: number
  invested: number
  value: number
  /** The day the plan's value was furthest below what had been put in by then; null when it never was. */
  lowest: { date: string; invested: number; value: number } | null
}

/**
 * The first day of the month `months` months before the one `iso` falls in:
 * monthStartBefore('2026-12-07', 119) is '2017-01-01', where a 10-year replay of
 * 120 monthly instalments ending in December 2026 starts.
 */
export function monthStartBefore(iso: string, months: number): string {
  const year = Number(iso.slice(0, 4))
  const month = Number(iso.slice(5, 7)) - 1 - months
  const y = year + Math.floor(month / 12)
  const m = ((month % 12) + 12) % 12
  return `${String(y).padStart(4, '0')}-${String(m + 1).padStart(2, '0')}-01`
}

/**
 * The plan as if started `years` years before `asOf`, on the funds' real past
 * NAVs, the way the fund report's worked examples run: `years` × 12 monthly
 * instalments on the first NAV day of each month (within 7 days; a month with
 * none is skipped), the last in the month of `asOf`, so 10 years is 2 Jan 2017
 * to 1 Dec 2026 for figures to 7 Dec 2026. The emergency line goes into
 * `liquid` until its months are done, then everything into `goal`. Valued on
 * every NAV day of the goal fund (the liquid fund at its NAV on or before
 * that day) to the last one both have.
 */
export function replayPlan(plan: Plan, liquid: readonly NavPoint[], goal: readonly NavPoint[], asOf: string, years: number): Replay | null {
  const goalFund = plan.goalType === 'liquid' ? liquid : goal
  if (liquid.length === 0 || goalFund.length === 0) return null
  const lastBoth =
    liquid[liquid.length - 1].date < goalFund[goalFund.length - 1].date ? liquid[liquid.length - 1].date : goalFund[goalFund.length - 1].date
  const end = lastBoth < asOf ? lastBoth : asOf
  const count = Math.round(years * 12)
  const start = monthStartBefore(asOf, count - 1)
  const emergency = plan.buckets.find((b) => b.kind === 'emergency')
  const other = plan.buckets.find((b) => b.kind !== 'emergency')

  // Each month: what goes into the liquid fund and what into the goal's fund.
  const buys: { date: string; toLiquid: number; toGoal: number }[] = []
  for (let k = 0; k < count; k++) {
    const due = addMonths(start, k)
    if (due > end) break
    const building = emergency != null && k < emergency.months
    let toLiquid = 0
    let toGoal = 0
    if (building) {
      toLiquid += emergency.monthly
      if (other) toGoal += other.monthly
    } else if (emergency) toGoal += plan.afterTarget?.monthly ?? emergency.monthly
    else if (other) {
      if (other.typeId === 'liquid') toLiquid += other.monthly
      else toGoal += other.monthly
    }
    if (plan.goalType === 'liquid') {
      toLiquid += toGoal
      toGoal = 0
    }
    buys.push({ date: due, toLiquid, toGoal })
  }
  if (buys.length === 0) return null

  let unitsLiquid = 0
  let unitsGoal = 0
  let invested = 0
  let instalments = 0
  let lowest: Replay['lowest'] = null
  let b = 0
  let l = 0
  let first: string | null = null
  const firstAt = navIndexOnOrAfter(goalFund, buys[0].date)
  if (firstAt < 0) return null
  for (let i = firstAt; i < goalFund.length && goalFund[i].date <= end; i++) {
    const day = goalFund[i]
    while (l + 1 < liquid.length && liquid[l + 1].date <= day.date) l++
    // Buy every instalment due on or before this NAV day (within the 7-day tolerance; later ones are skipped).
    while (b < buys.length && buys[b].date <= day.date) {
      const buy = buys[b++]
      if (navIndexOnOrAfter(goalFund, buy.date) !== i) continue
      if (buy.toLiquid > 0) {
        const at = navIndexOnOrAfter(liquid, buy.date)
        if (at < 0) continue
        unitsLiquid += buy.toLiquid / liquid[at].nav
      }
      if (buy.toGoal > 0) unitsGoal += buy.toGoal / day.nav
      invested += buy.toLiquid + buy.toGoal
      instalments++
      first ??= day.date
    }
    if (invested === 0 || liquid[l].date > day.date) continue
    const value = unitsLiquid * liquid[l].nav + unitsGoal * day.nav
    if (value < invested && (lowest == null || value - invested < lowest.value - lowest.invested)) lowest = { date: day.date, invested, value }
  }
  if (first == null) return null
  const lastGoal =
    goalFund[
      Math.max(
        0,
        goalFund.findLastIndex((p) => p.date <= end),
      )
    ]
  const lastLiquid =
    liquid[
      Math.max(
        0,
        liquid.findLastIndex((p) => p.date <= end),
      )
    ]
  return { start: first, end, instalments, invested, value: unitsLiquid * lastLiquid.nav + unitsGoal * lastGoal.nav, lowest }
}
