/**
 * The Mutual funds calculators (/funds/calculators): a monthly SIP or a lump
 * sum worked out on a scheme's real NAVs from a chosen day, the monthly SIP a
 * goal needs at a rate the reader assumes, and a take-home budget. Arithmetic
 * only: what past NAVs did, or what an assumed rate implies. Nothing here
 * says what to buy or how much to put where.
 *
 * Dates are IST days, "yyyy-mm-dd". A NAV is bought on the first NAV day on or
 * after the day asked for, within a week (as the fund report reads a period's
 * start); a month with no NAV in that week is skipped and counted.
 */

export interface NavPoint {
  date: string
  nav: number
}

/** A jump as the NAV endpoint sends it (lib/mutualFunds.ts NavJump), the fields this needs. */
export interface JumpLike {
  date: string
  kind: string
  factor: number
  note: string
}

export interface CheckedNavs<J extends JumpLike = JumpLike> {
  /** The NAVs to compute on: each face-value change scaled out, from the last unexplained jump on. */
  navs: NavPoint[]
  /** The last unexplained jump, where `navs` starts; null when there is none. */
  cut: J | null
  /** The face-value changes inside `navs`. */
  scaled: J[]
}

/**
 * The NAVs as every return on the desk reads them (the API's NavJumps rule, sent with the NAVs): before each
 * face-value change the NAVs are multiplied by its power of ten, so a holder's value runs on; nothing is computed
 * across a jump no market makes, so the NAVs used start on the last one's day.
 */
export function checkedNavs<J extends JumpLike>(rows: readonly NavPoint[], jumps: readonly J[]): CheckedNavs<J> {
  const units = jumps.filter((j) => j.kind === 'unit-change')
  const cut = [...jumps].reverse().find((j) => j.kind === 'unexplained') ?? null
  const navs: NavPoint[] = []
  for (const r of rows) {
    if (cut && r.date < cut.date) continue
    let factor = 1
    for (const j of units) if (r.date < j.date) factor *= j.factor
    navs.push(factor === 1 ? r : { date: r.date, nav: r.nav * factor })
  }
  return { navs, cut, scaled: units.filter((j) => !cut || j.date > cut.date) }
}

/** A point of the value line, as the portfolio's history chart draws it. */
export interface ValuePoint {
  date: string
  invested: number
  current: number
  pnl: number
}

export interface Instalment {
  /** The day asked for. */
  due: string
  /** The NAV day it was bought on. */
  date: string
  nav: number
  amount: number
  units: number
}

export interface InvestResult {
  kind: 'sip' | 'lumpsum'
  instalments: Instalment[]
  /** Months with no NAV within a week of the day: nothing was bought then. */
  skipped: number
  invested: number
  units: number
  /** The last NAV day used, and its NAV. */
  endDate: string
  endNav: number
  value: number
  gain: number
  /** Gain over the money put in, percent. */
  absolutePct: number
  /** The yearly rate the flows earned (XIRR; for a lump sum, its CAGR), percent; null under a year, where a yearly rate misleads. */
  yearlyPct: number | null
  /** The value on each instalment day and the last day: the line to draw. */
  points: ValuePoint[]
}

/** How far a NAV may be from the day asked for, in calendar days. */
export const NAV_TOLERANCE_DAYS = 7

const DAY_MS = 86_400_000

function toDay(iso: string): number {
  const [y, m, d] = iso.split('-').map(Number)
  return Date.UTC(y, m - 1, d) / DAY_MS
}

/** Days from `a` to `b`. */
export function daysBetween(a: string, b: string): number {
  return toDay(b) - toDay(a)
}

/** The same day of the month `months` later; the 31st becomes the month's last day. */
export function addMonths(iso: string, months: number): string {
  const [y, m, d] = iso.split('-').map(Number)
  const first = new Date(Date.UTC(y, m - 1 + months, 1))
  const last = new Date(Date.UTC(first.getUTCFullYear(), first.getUTCMonth() + 1, 0)).getUTCDate()
  first.setUTCDate(Math.min(d, last))
  return first.toISOString().slice(0, 10)
}

/** The same day `years` earlier; 29 Feb becomes 28 Feb. */
export function yearsBefore(iso: string, years: number): string {
  return addMonths(iso, -12 * years)
}

/** The index of the first NAV on or after `date`, within the tolerance; -1 when there is none. `navs` oldest first. */
export function navIndexOnOrAfter(navs: readonly NavPoint[], date: string, toleranceDays = NAV_TOLERANCE_DAYS): number {
  let lo = 0
  let hi = navs.length
  while (lo < hi) {
    const mid = (lo + hi) >> 1
    if (navs[mid].date < date) lo = mid + 1
    else hi = mid
  }
  if (lo >= navs.length) return -1
  return daysBetween(date, navs[lo].date) <= toleranceDays ? lo : -1
}

function round2(x: number): number {
  return Math.round(x * 100) / 100
}

/** The yearly rate (a fraction) at which the flows' present value is zero; null when there is none to find. */
export function xirr(flows: readonly { date: string; amount: number }[]): number | null {
  if (flows.length < 2 || !flows.some((f) => f.amount < 0) || !flows.some((f) => f.amount > 0)) return null
  const t0 = flows[0].date
  const years = flows.map((f) => daysBetween(t0, f.date) / 365)
  const npv = (r: number) => flows.reduce((s, f, i) => s + f.amount / Math.pow(1 + r, years[i]), 0)

  // Bisection on a bracket wide enough for any fund: −99% to +1000% a year.
  let lo = -0.99
  let hi = 10
  let fLo = npv(lo)
  const fHi = npv(hi)
  if (!Number.isFinite(fLo) || !Number.isFinite(fHi) || fLo * fHi > 0) return null
  for (let i = 0; i < 200; i++) {
    const mid = (lo + hi) / 2
    const fMid = npv(mid)
    if (Math.abs(fMid) < 1e-9 || hi - lo < 1e-12) return mid
    if (fLo * fMid < 0) hi = mid
    else {
      lo = mid
      fLo = fMid
    }
  }
  return (lo + hi) / 2
}

function finish(
  kind: 'sip' | 'lumpsum',
  navs: readonly NavPoint[],
  instalments: Instalment[],
  skipped: number,
  points: ValuePoint[],
): InvestResult | null {
  if (instalments.length === 0) return null
  const last = navs[navs.length - 1]
  const invested = instalments.reduce((s, i) => s + i.amount, 0)
  const units = instalments.reduce((s, i) => s + i.units, 0)
  const value = units * last.nav
  if (points.length === 0 || points[points.length - 1].date !== last.date)
    points.push({ date: last.date, invested, current: value, pnl: value - invested })

  const days = daysBetween(instalments[0].date, last.date)
  let yearly: number | null = null
  if (days >= 365) {
    yearly =
      kind === 'lumpsum'
        ? Math.pow(value / invested, 365 / days) - 1
        : xirr([...instalments.map((i) => ({ date: i.date, amount: -i.amount })), { date: last.date, amount: value }])
  }

  return {
    kind,
    instalments,
    skipped,
    invested,
    units,
    endDate: last.date,
    endNav: last.nav,
    value: round2(value),
    gain: round2(value - invested),
    absolutePct: ((value - invested) / invested) * 100,
    yearlyPct: yearly == null ? null : yearly * 100,
    points,
  }
}

/**
 * A monthly SIP of `amount` from `start` to the last NAV: one instalment a month on the start's day of the month,
 * each bought at the first NAV within a week on or after it. Null when not one instalment could be bought.
 */
export function sipOnNavs(navs: readonly NavPoint[], start: string, amount: number): InvestResult | null {
  if (navs.length === 0 || !(amount > 0)) return null
  const lastDate = navs[navs.length - 1].date
  const instalments: Instalment[] = []
  const points: ValuePoint[] = []
  let skipped = 0
  let units = 0
  for (let k = 0; ; k++) {
    const due = addMonths(start, k)
    if (due > lastDate) break
    const at = navIndexOnOrAfter(navs, due)
    if (at < 0) {
      skipped++
      continue
    }
    const { date, nav } = navs[at]
    const bought = amount / nav
    units += bought
    instalments.push({ due, date, nav, amount, units: bought })
    const invested = instalments.length * amount
    const current = units * nav
    points.push({ date, invested, current, pnl: current - invested })
  }
  return finish('sip', navs, instalments, skipped, points)
}

/** A lump sum of `amount` bought on the first NAV within a week on or after `start`, valued each month after. */
export function lumpSumOnNavs(navs: readonly NavPoint[], start: string, amount: number): InvestResult | null {
  if (navs.length === 0 || !(amount > 0)) return null
  const at = navIndexOnOrAfter(navs, start)
  if (at < 0) return null
  const { date, nav } = navs[at]
  const units = amount / nav
  const instalments: Instalment[] = [{ due: start, date, nav, amount, units }]
  const points: ValuePoint[] = [{ date, invested: amount, current: amount, pnl: 0 }]
  const lastDate = navs[navs.length - 1].date
  for (let k = 1; ; k++) {
    const due = addMonths(date, k)
    if (due > lastDate) break
    const i = navIndexOnOrAfter(navs, due)
    if (i < 0) continue
    const current = units * navs[i].nav
    points.push({ date: navs[i].date, invested: amount, current, pnl: current - amount })
  }
  return finish('lumpsum', navs, instalments, 0, points)
}

/** The last point of each calendar year (and the last point of all): the value line as a table. */
export function byYear(points: readonly ValuePoint[]): ValuePoint[] {
  const out: ValuePoint[] = []
  points.forEach((p, i) => {
    const next = points[i + 1]
    if (!next || next.date.slice(0, 4) !== p.date.slice(0, 4)) out.push(p)
  })
  return out
}

export interface GoalResult {
  /** The monthly SIP that reaches the target at the assumed rate, paid at the start of each month. */
  monthly: number
  months: number
  invested: number
  /** What the assumed rate adds on top of the money put in. */
  growth: number
}

/**
 * The monthly SIP that grows to `target` in `years` at an assumed yearly rate (percent, compounded monthly as
 * (1 + rate)^(1/12)), each instalment at the start of its month. An assumption the reader chooses, not a forecast.
 */
export function goalMonthlySip(target: number, years: number, ratePct: number): GoalResult | null {
  if (!(target > 0) || !(years > 0) || !Number.isFinite(ratePct) || ratePct <= -100) return null
  const months = Math.round(years * 12)
  if (months < 1) return null
  const r = Math.pow(1 + ratePct / 100, 1 / 12) - 1
  const factor = Math.abs(r) < 1e-12 ? months : ((Math.pow(1 + r, months) - 1) / r) * (1 + r)
  const monthly = target / factor
  const invested = monthly * months
  return { monthly, months, invested, growth: target - invested }
}

export interface BudgetLine {
  label: string
  amount: number
}

export interface BudgetResult {
  spent: number
  left: number
  /** What is left as a share of take-home pay, percent; null without pay. */
  leftPct: number | null
}

/** Take-home pay less the month's expenses: arithmetic only. Blank or negative lines count as nothing. */
export function budget(takeHome: number, lines: readonly BudgetLine[]): BudgetResult {
  const pay = Number.isFinite(takeHome) && takeHome > 0 ? takeHome : 0
  const spent = lines.reduce((s, l) => s + (Number.isFinite(l.amount) && l.amount > 0 ? l.amount : 0), 0)
  const left = pay - spent
  return { spent, left, leftPct: pay > 0 ? (left / pay) * 100 : null }
}

/** A rupee amount typed in a box: digits, commas and one point; null for anything else or nothing. */
export function readAmount(text: string): number | null {
  const clean = text.replace(/[,\s₹]/g, '')
  if (!/^\d+(\.\d+)?$/.test(clean)) return null
  const n = Number(clean)
  return Number.isFinite(n) ? n : null
}
