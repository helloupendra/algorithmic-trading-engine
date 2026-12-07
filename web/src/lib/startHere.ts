/**
 * Mutual funds → Start here (/funds): five questions and a plan for someone
 * new to money. The arithmetic and the fixed tables live here so they can be
 * tested on every combination; the words live in startHereText.ts.
 *
 * Education, never advice: the fund type comes from a fixed table built on
 * AMFI's and SEBI's investor education (below), the amounts from a fixed rule
 * written out on the page, and the funds the page lists from one rule the API
 * applies to every type (MutualFundTypesService.Rule). Nothing is chosen for
 * the reader.
 */

export type Horizon = 'within-1y' | '1-3y' | '3-5y' | '5y-plus'
export type Reaction = 'take-out' | 'wait' | 'put-more'
export type Emergency = 'none' | 'some' | 'enough'

/** The fund types Start here can name: the API's type ids (FundTypes.cs). */
export type StartTypeId = 'liquid' | 'short-duration' | 'conservative-hybrid' | 'balanced-advantage' | 'index-nifty-50'

export const HORIZONS: readonly Horizon[] = ['within-1y', '1-3y', '3-5y', '5y-plus']
export const REACTIONS: readonly Reaction[] = ['take-out', 'wait', 'put-more']
export const EMERGENCIES: readonly Emergency[] = ['none', 'some', 'enough']

/** The years "What this could grow to" works over, one per answer to question 4. */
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

/** The explorer's address words. Until 8 Dec 2026 the explorer was /funds itself. */
const EXPLORER_PARAMS = ['search', 'category', 'plan', 'option', 'sort', 'dir', 'page']

/** An old link to /funds?search=… opens the explorer, now at /funds/explore; null for Start here's own address. */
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

/**
 * Question 5 (what the reader would do after a fall) changes the fund type
 * only for money kept 3 years or more (fundTypeFor), so it is asked only then.
 */
export function asksReaction(horizon: Horizon): boolean {
  return horizon === '3-5y' || horizon === '5y-plus'
}

/** How many questions the reader answers: 4 once question 4's answer makes question 5 moot, else 5. */
export function questionCount(horizon: Horizon | null): 4 | 5 {
  return horizon != null && !asksReaction(horizon) ? 4 : 5
}

/** Rupees to the nearest ₹100. */
export function roundTo100(rupees: number): number {
  return Math.round(rupees / 100) * 100
}

/** Of the money left each month, this share stays in the bank as a spending buffer. */
export const BANK_SHARE = 0.2
/** Emergency money: this many months of spending. */
export const EMERGENCY_MONTHS = 6
/** "Some" emergency money is read as this many months of spending already kept aside. */
export const SOME_EMERGENCY_MONTHS = 3
/** While the emergency money is being built, this share of what is invested goes to it. */
export const EMERGENCY_SHARE = 0.5

/**
 * Emergency money: the target (6 months of spending), what counts as kept
 * aside already ("some" is 3 months), and whether that is enough. Question 4
 * opens with a line that depends on it.
 */
export function emergencyFor(spending: number, emergency: Emergency): { target: number; held: number; met: boolean } {
  const monthly = Math.max(0, spending)
  const target = roundTo100(EMERGENCY_MONTHS * monthly)
  const held = emergency === 'enough' ? target : emergency === 'some' ? roundTo100(SOME_EMERGENCY_MONTHS * monthly) : 0
  return { target, held, met: target - held <= 0 }
}

export interface PlanInput {
  income: number
  spending: number
  emergency: Emergency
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

export type PlanResult =
  | { kind: 'stop'; reason: 'nothing-left' | 'too-little'; surplus: number }
  | {
      kind: 'plan'
      /** Income less spending, to the nearest ₹100. */
      saved: number
      /** What goes into funds each month: 80% of what is left, to the nearest ₹100. */
      investable: number
      /** What stays in the bank: the rest of `saved`. */
      bank: number
      /** Six months of spending, what is kept aside already, and whether that is enough. */
      emergencyTarget: number
      emergencyHeld: number
      emergencyMet: boolean
      goalType: StartTypeId
      buckets: Bucket[]
      /** Once the emergency money is there, the whole `investable` goes to the goal type. Null when nothing changes. */
      afterTarget: { monthly: number; typeId: StartTypeId } | null
    }

/**
 * The amount rule, the same for every reader:
 *
 * - left = income − spending; nothing left (or under ₹100 to invest) stops the plan;
 * - 20% of it stays in the bank as a spending buffer, 80% is invested;
 * - emergency money is 6 months of spending: none kept aside counts as ₹0,
 *   "some" as 3 months, "6 months or more" as reached;
 * - until it is reached, half of the invested amount goes to a liquid fund
 *   for it and half to the goal's type; once reached, all of it goes to the
 *   goal's type;
 * - a goal within a year puts everything in a liquid fund, as one line;
 * - every amount is rounded to ₹100.
 */
export function planFor(input: PlanInput): PlanResult {
  const surplus = input.income - input.spending
  if (!(surplus > 0)) return { kind: 'stop', reason: 'nothing-left', surplus }
  const saved = roundTo100(surplus)
  const investable = roundTo100(surplus * (1 - BANK_SHARE))
  if (investable < 100) return { kind: 'stop', reason: 'too-little', surplus }

  const { target: emergencyTarget, held: emergencyHeld, met: emergencyMet } = emergencyFor(input.spending, input.emergency)
  const goalType = fundTypeFor(input.horizon, input.reaction)
  const base = {
    kind: 'plan' as const,
    saved,
    investable,
    bank: Math.max(0, saved - investable),
    emergencyTarget,
    emergencyHeld,
    emergencyMet,
    goalType,
  }

  if (input.horizon === 'within-1y') {
    return {
      ...base,
      buckets: [
        {
          kind: emergencyMet ? 'goal' : 'both',
          typeId: 'liquid',
          monthly: investable,
        },
      ],
      afterTarget: null,
    }
  }
  if (emergencyMet) {
    return {
      ...base,
      buckets: [{ kind: 'goal', typeId: goalType, monthly: investable }],
      afterTarget: null,
    }
  }

  const toEmergency = roundTo100(investable * EMERGENCY_SHARE)
  const toGoal = investable - toEmergency
  const target = emergencyTarget - emergencyHeld
  const buckets: Bucket[] = [
    {
      kind: 'emergency',
      typeId: 'liquid',
      monthly: toEmergency,
      target,
      months: Math.ceil(target / toEmergency),
    },
  ]
  if (toGoal > 0) buckets.push({ kind: 'goal', typeId: goalType, monthly: toGoal })
  return {
    ...base,
    buckets,
    afterTarget: { monthly: investable, typeId: goalType },
  }
}

export interface Growth {
  months: number
  invested: number
  /** What the payments add up to at the rate, each paid at the start of its month. */
  value: number
  /** The monthly rate the yearly one compounds to, a fraction. */
  monthlyRate: number
}

/**
 * A monthly amount paid at the start of each month for `years`, growing at
 * `yearlyPct` a year: the monthly rate is (1 + yearly)^(1/12) − 1, and the
 * value is amount × ((1 + m)^n − 1) / m × (1 + m). ₹5,000 for 10 years at
 * 6.1% is about ₹8.21 lakh.
 */
export function sipGrowth(monthly: number, years: number, yearlyPct: number): Growth {
  const months = Math.round(years * 12)
  const m = Math.pow(1 + yearlyPct / 100, 1 / 12) - 1
  const value = Math.abs(m) < 1e-12 ? monthly * months : monthly * ((Math.pow(1 + m, months) - 1) / m) * (1 + m)
  return { months, invested: monthly * months, value, monthlyRate: m }
}

/**
 * The past yearly rate "What this could grow to" uses: the type's middle fund
 * over the last 10 years for a 10-year goal, over the last 5 years for a
 * shorter one (a 1-year figure swings too much to stand for a year ahead).
 * Falls back to the other when one is missing; null when both are.
 */
export function growthRate(years: number, median5yPct: number | null, median10yPct: number | null): { pct: number; overYears: 5 | 10 } | null {
  const ten = median10yPct == null ? null : { pct: median10yPct, overYears: 10 as const }
  const five = median5yPct == null ? null : { pct: median5yPct, overYears: 5 as const }
  return years >= 10 ? (ten ?? five) : (five ?? ten)
}

export interface PlanGrowth extends Growth {
  /** The goal's monthly amount while emergency money is being built, and for how many months. */
  first: { monthly: number; months: number }
  /** The amount after that, and for how many months; null when the goal's amount never changes in the time. */
  then: { monthly: number; months: number } | null
}

/**
 * What the money for the goal could grow to in `years` at `yearlyPct`: the
 * goal's line each month while the emergency money is being built, then the
 * full monthly amount (the plan's "after that" line). Each payment is made at
 * the start of its month and grows to the end, as in sipGrowth.
 */
export function planGrowth(plan: Extract<PlanResult, { kind: 'plan' }>, years: number, yearlyPct: number): PlanGrowth {
  const months = Math.round(years * 12)
  const goal = plan.buckets.find((b) => b.kind !== 'emergency')
  const emergency = plan.buckets.find((b) => b.kind === 'emergency')
  const firstMonthly = goal?.monthly ?? 0
  const firstMonths = emergency && plan.afterTarget ? Math.min(months, emergency.months) : months
  const thenMonths = months - firstMonths
  const thenMonthly = plan.afterTarget?.monthly ?? firstMonthly
  const m = Math.pow(1 + yearlyPct / 100, 1 / 12) - 1
  let value = 0
  let invested = 0
  for (let i = 0; i < months; i++) {
    const payment = i < firstMonths ? firstMonthly : thenMonthly
    invested += payment
    value += payment * Math.pow(1 + m, months - i)
  }
  return {
    months,
    invested,
    value,
    monthlyRate: m,
    first: { monthly: firstMonthly, months: firstMonths },
    then: thenMonths > 0 && thenMonthly !== firstMonthly ? { monthly: thenMonthly, months: thenMonths } : null,
  }
}

/** What ₹1,00,000 showed at a type's lowest point, from its worst fall in percent (−37.9 → ₹62,100). */
export function lowestOfLakh(fallPct: number): number {
  return roundTo100(100_000 * (1 + fallPct / 100))
}
