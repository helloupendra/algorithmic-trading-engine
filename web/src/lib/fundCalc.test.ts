import { describe, expect, it } from 'vitest'

import {
  addMonths,
  budget,
  byYear,
  checkedNavs,
  goalMonthlySip,
  lumpSumOnNavs,
  navIndexOnOrAfter,
  readAmount,
  sipOnNavs,
  xirr,
  yearsBefore,
} from './fundCalc'
import type { NavPoint } from './fundCalc'

/** Weekday NAVs from `from` to `to`, starting at `start` and moving by `daily` each day. */
function navs(from: string, to: string, start = 100, daily = 0): NavPoint[] {
  const out: NavPoint[] = []
  let nav = start
  for (let t = Date.parse(`${from}T00:00:00Z`); t <= Date.parse(`${to}T00:00:00Z`); t += 86_400_000) {
    const d = new Date(t)
    if (d.getUTCDay() === 0 || d.getUTCDay() === 6) continue
    out.push({ date: d.toISOString().slice(0, 10), nav })
    nav *= 1 + daily
  }
  return out
}

describe('dates', () => {
  it('moves by months, holding the day or the month end', () => {
    expect(addMonths('2026-01-31', 1)).toBe('2026-02-28')
    expect(addMonths('2024-01-31', 1)).toBe('2024-02-29')
    expect(addMonths('2026-11-15', 2)).toBe('2027-01-15')
    expect(yearsBefore('2024-02-29', 1)).toBe('2023-02-28')
  })

  it('finds the first NAV on or after a day, within a week only', () => {
    const series = [
      { date: '2026-01-02', nav: 10 },
      { date: '2026-01-05', nav: 11 },
      { date: '2026-01-20', nav: 12 },
    ]
    expect(navIndexOnOrAfter(series, '2026-01-03')).toBe(1)
    expect(navIndexOnOrAfter(series, '2026-01-05')).toBe(1)
    expect(navIndexOnOrAfter(series, '2026-01-06')).toBe(-1) // the next NAV is 14 days on
    expect(navIndexOnOrAfter(series, '2026-02-01')).toBe(-1)
  })
})

describe('a SIP on real NAVs', () => {
  it('buys once a month at the NAV of the day (or the next NAV day) and values the units at the last NAV', () => {
    const series = navs('2025-01-01', '2025-04-15')
    const r = sipOnNavs(series, '2025-01-04', 1000)! // a Saturday: bought on Monday the 6th
    expect(r.instalments.map((i) => i.date)).toEqual(['2025-01-06', '2025-02-04', '2025-03-04', '2025-04-04'])
    expect(r.invested).toBe(4000)
    expect(r.value).toBe(4000) // a flat NAV
    expect(r.gain).toBe(0)
    expect(r.yearlyPct).toBeNull() // under a year: no yearly rate
    expect(r.points[r.points.length - 1]).toMatchObject({ date: '2025-04-15', invested: 4000, current: 4000 })
  })

  it('earns the NAV growth rate as its XIRR', () => {
    // NAV up 10% a year, compounded daily over weekdays and weekends alike by calendar days.
    const out: NavPoint[] = []
    for (let t = Date.parse('2020-01-01T00:00:00Z'); t <= Date.parse('2024-12-31T00:00:00Z'); t += 86_400_000) {
      const d = new Date(t)
      const days = (t - Date.parse('2020-01-01T00:00:00Z')) / 86_400_000
      out.push({ date: d.toISOString().slice(0, 10), nav: 10 * Math.pow(1.1, days / 365) })
    }
    const sip = sipOnNavs(out, '2020-01-01', 5000)!
    expect(sip.instalments).toHaveLength(60)
    expect(sip.yearlyPct!).toBeCloseTo(10, 4)
    const lump = lumpSumOnNavs(out, '2020-01-01', 200_000)!
    expect(lump.yearlyPct!).toBeCloseTo(10, 4)
    expect(lump.value).toBeCloseTo(200_000 * Math.pow(1.1, (Date.parse('2024-12-31') - Date.parse('2020-01-01')) / 86_400_000 / 365), 0)
  })

  it('skips a month with no NAV within a week and says so', () => {
    const series = [...navs('2025-01-01', '2025-01-31'), ...navs('2025-03-01', '2025-03-31')]
    const r = sipOnNavs(series, '2025-01-10', 1000)!
    expect(r.instalments.map((i) => i.due)).toEqual(['2025-01-10', '2025-03-10'])
    expect(r.skipped).toBe(1)
  })

  it('has nothing to show without a NAV near the start or without an amount', () => {
    expect(lumpSumOnNavs(navs('2025-01-01', '2025-01-31'), '2025-03-01', 1000)).toBeNull()
    expect(sipOnNavs(navs('2025-01-01', '2025-01-31'), '2025-01-01', 0)).toBeNull()
    expect(sipOnNavs([], '2025-01-01', 1000)).toBeNull()
  })
})

describe('NAV jumps, as the API sends them', () => {
  // ₹10 units turned into ₹1,000 units on 3 Jul 2017: the NAV jumps ×100.
  const rows = [
    { date: '2017-06-30', nav: 21.24 },
    { date: '2017-07-01', nav: 21.25 },
    { date: '2017-07-03', nav: 2125.6 },
    { date: '2017-07-04', nav: 2126 },
  ]
  const unit = { date: '2017-07-03', kind: 'unit-change', factor: 100, note: 'face value changed' }

  it('scales the NAVs before a face-value change, so the value held runs on', () => {
    const c = checkedNavs(rows, [unit])
    expect(c.navs.map((n) => n.nav)).toEqual([2124, 2125, 2125.6, 2126])
    expect(c.cut).toBeNull()
    expect(c.scaled).toEqual([unit])
    // Money put in across it earns the fund's few paise, not ×100.
    expect(lumpSumOnNavs(c.navs, '2017-06-30', 100_000)!.value).toBeCloseTo(100_000 * (2126 / 2124), 1)
  })

  it('starts the NAVs used at an unexplained jump, so nothing is computed across it', () => {
    const odd = { date: '2017-07-04', kind: 'unexplained', factor: 1, note: 'not a market move' }
    const c = checkedNavs(rows, [unit, odd])
    expect(c.navs).toEqual([{ date: '2017-07-04', nav: 2126 }])
    expect(c.cut).toBe(odd)
    expect(c.scaled).toEqual([])
    expect(checkedNavs(rows, []).navs).toEqual(rows)
  })
})

describe('the value line as a table', () => {
  it('keeps the last point of each calendar year and the very last point', () => {
    const p = (date: string, current: number) => ({ date, invested: 0, current, pnl: 0 })
    expect(byYear([p('2024-11-04', 1), p('2024-12-04', 2), p('2025-01-06', 3), p('2025-12-04', 4), p('2026-03-02', 5)]).map((x) => x.current)).toEqual([2, 4, 5])
    expect(byYear([])).toEqual([])
  })
})

describe('xirr', () => {
  it('solves a one-year doubling and refuses flows with no sign change', () => {
    expect(xirr([
      { date: '2025-01-01', amount: -100 },
      { date: '2026-01-01', amount: 200 },
    ])!).toBeCloseTo(1, 6)
    expect(xirr([{ date: '2025-01-01', amount: 100 }])).toBeNull()
    expect(xirr([
      { date: '2025-01-01', amount: 100 },
      { date: '2026-01-01', amount: 200 },
    ])).toBeNull()
  })
})

describe('the goal calculator', () => {
  it('gives the monthly SIP that grows to the target at the assumed rate', () => {
    const g = goalMonthlySip(1_000_000, 10, 12)!
    expect(g.months).toBe(120)
    // Grow the answer forward month by month: it lands on the target.
    const r = Math.pow(1.12, 1 / 12) - 1
    let pot = 0
    for (let m = 0; m < 120; m++) pot = (pot + g.monthly) * (1 + r)
    expect(pot).toBeCloseTo(1_000_000, 4)
    expect(g.invested + g.growth).toBeCloseTo(1_000_000, 6)
  })

  it('divides evenly at a zero rate and refuses what cannot be worked out', () => {
    expect(goalMonthlySip(120_000, 1, 0)!.monthly).toBeCloseTo(10_000, 9)
    expect(goalMonthlySip(0, 10, 8)).toBeNull()
    expect(goalMonthlySip(100_000, 0, 8)).toBeNull()
  })
})

describe('the budget helper', () => {
  it('subtracts the month from take-home pay, ignoring blank lines', () => {
    expect(budget(80_000, [
      { label: 'Rent', amount: 25_000 },
      { label: 'Food', amount: 12_000 },
      { label: '', amount: Number.NaN },
    ])).toEqual({ spent: 37_000, left: 43_000, leftPct: 53.75 })
    expect(budget(0, [{ label: 'Rent', amount: 1 }]).leftPct).toBeNull()
  })

  it('reads amounts typed with commas or a rupee sign', () => {
    expect(readAmount('₹1,20,000')).toBe(120000)
    expect(readAmount(' 2500.50 ')).toBe(2500.5)
    expect(readAmount('12a')).toBeNull()
    expect(readAmount('')).toBeNull()
  })
})
