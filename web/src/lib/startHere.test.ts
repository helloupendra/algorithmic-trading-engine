import { describe, expect, it } from 'vitest'

import {
  EMERGENCIES,
  asksReaction,
  digitsBefore,
  emergencyFor,
  explorerAddress,
  groupDigits,
  HORIZONS,
  REACTIONS,
  fundTypeFor,
  growthRate,
  lowestOfLakh,
  planFor,
  planGrowth,
  questionCount,
  roundTo100,
  sipGrowth,
  type Emergency,
  type Horizon,
  type PlanInput,
  type PlanResult,
  type Reaction,
  type StartTypeId,
} from './startHere'

type Plan = Extract<PlanResult, { kind: 'plan' }>

function plan(input: PlanInput): Plan {
  const p = planFor(input)
  if (p.kind !== 'plan') throw new Error(`expected a plan, got ${JSON.stringify(p)}`)
  return p
}

describe('fundTypeFor: when the money is needed and what the reader would do after a fall', () => {
  const table: [Horizon, Reaction, StartTypeId][] = [
    ['within-1y', 'take-out', 'liquid'],
    ['within-1y', 'wait', 'liquid'],
    ['within-1y', 'put-more', 'liquid'],
    ['1-3y', 'take-out', 'short-duration'],
    ['1-3y', 'wait', 'short-duration'],
    ['1-3y', 'put-more', 'short-duration'],
    ['3-5y', 'take-out', 'conservative-hybrid'],
    ['3-5y', 'wait', 'balanced-advantage'],
    ['3-5y', 'put-more', 'balanced-advantage'],
    ['5y-plus', 'take-out', 'balanced-advantage'],
    ['5y-plus', 'wait', 'index-nifty-50'],
    ['5y-plus', 'put-more', 'index-nifty-50'],
  ]

  it.each(table)('%s, %s → %s', (horizon, reaction, type) => {
    expect(fundTypeFor(horizon, reaction)).toBe(type)
  })

  it('covers all twelve answers', () => {
    const seen = new Set(table.map(([h, r]) => `${h}/${r}`))
    expect(seen.size).toBe(HORIZONS.length * REACTIONS.length)
    expect(seen.size).toBe(12)
  })
})

describe('planFor: the amount rule', () => {
  it('stops kindly when nothing is left', () => {
    expect(planFor({ income: 30_000, spending: 30_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' })).toEqual({
      kind: 'stop',
      reason: 'nothing-left',
      surplus: 0,
    })
    expect(planFor({ income: 30_000, spending: 42_000, emergency: 'some', horizon: '1-3y', reaction: 'wait' })).toEqual({
      kind: 'stop',
      reason: 'nothing-left',
      surplus: -12_000,
    })
  })

  it('stops when too little is left to split', () => {
    // ₹100 left: 80% is ₹80, which rounds to ₹100.
    expect(planFor({ income: 30_100, spending: 30_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' }).kind).toBe('plan')
    // ₹50 left: 80% is ₹40, which rounds to ₹0.
    expect(planFor({ income: 30_050, spending: 30_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' })).toEqual({
      kind: 'stop',
      reason: 'too-little',
      surplus: 50,
    })
  })

  it('works the example through: ₹50,000 in, ₹35,000 out, no emergency money, 5+ years, wait', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' })
    expect(p.saved).toBe(15_000)
    expect(p.investable).toBe(12_000)
    expect(p.bank).toBe(3_000)
    expect(p.emergencyTarget).toBe(210_000)
    expect(p.emergencyHeld).toBe(0)
    expect(p.emergencyMet).toBe(false)
    expect(p.goalType).toBe('index-nifty-50')
    expect(p.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 6_000, target: 210_000, months: 35 },
      { kind: 'goal', typeId: 'index-nifty-50', monthly: 6_000 },
    ])
    expect(p.afterTarget).toEqual({ monthly: 12_000, typeId: 'index-nifty-50' })
  })

  it('counts "some" emergency money as 3 months of spending', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'some', horizon: '3-5y', reaction: 'take-out' })
    expect(p.emergencyHeld).toBe(105_000)
    expect(p.buckets[0]).toEqual({ kind: 'emergency', typeId: 'liquid', monthly: 6_000, target: 105_000, months: 18 })
    expect(p.buckets[1]).toEqual({ kind: 'goal', typeId: 'conservative-hybrid', monthly: 6_000 })
  })

  it('puts everything in the goal type once 6 months are kept aside', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'enough', horizon: '1-3y', reaction: 'put-more' })
    expect(p.emergencyMet).toBe(true)
    expect(p.buckets).toEqual([{ kind: 'goal', typeId: 'short-duration', monthly: 12_000 }])
    expect(p.afterTarget).toBeNull()
  })

  it('puts a goal within a year in one liquid line', () => {
    const notMet = plan({ income: 50_000, spending: 35_000, emergency: 'none', horizon: 'within-1y', reaction: 'take-out' })
    expect(notMet.buckets).toEqual([{ kind: 'both', typeId: 'liquid', monthly: 12_000 }])
    expect(notMet.afterTarget).toBeNull()
    const met = plan({ income: 50_000, spending: 35_000, emergency: 'enough', horizon: 'within-1y', reaction: 'take-out' })
    expect(met.buckets).toEqual([{ kind: 'goal', typeId: 'liquid', monthly: 12_000 }])
  })

  it('rounds every amount to ₹100', () => {
    const p = plan({ income: 47_349, spending: 31_210, emergency: 'some', horizon: '5y-plus', reaction: 'take-out' })
    // left ₹16,139 → saved ₹16,100; 80% is ₹12,911.2 → ₹12,900; half ₹6,450 → ₹6,500 (Math.round rounds .5 up).
    expect(p.saved).toBe(16_100)
    expect(p.investable).toBe(12_900)
    expect(p.bank).toBe(3_200)
    expect(p.emergencyTarget).toBe(187_300) // 6 × 31,210 = 1,87,260
    expect(p.emergencyHeld).toBe(93_600) // 3 × 31,210 = 93,630
    expect(p.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 6_500, target: 93_700, months: 15 },
      { kind: 'goal', typeId: 'balanced-advantage', monthly: 6_400 },
    ])
    for (const v of [p.saved, p.investable, p.bank, p.emergencyTarget, p.emergencyHeld, ...p.buckets.map((b) => b.monthly)]) {
      expect(v % 100).toBe(0)
    }
  })

  it('leaves only the emergency line when the investable amount is ₹100', () => {
    const p = plan({ income: 30_130, spending: 30_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' })
    expect(p.investable).toBe(100)
    expect(p.buckets).toEqual([{ kind: 'emergency', typeId: 'liquid', monthly: 100, target: 180_000, months: 1_800 }])
    expect(p.afterTarget).toEqual({ monthly: 100, typeId: 'index-nifty-50' })
  })

  it('needs no emergency money when nothing is spent', () => {
    const p = plan({ income: 20_000, spending: 0, emergency: 'none', horizon: '3-5y', reaction: 'wait' })
    expect(p.emergencyTarget).toBe(0)
    expect(p.emergencyMet).toBe(true)
    expect(p.buckets).toEqual([{ kind: 'goal', typeId: 'balanced-advantage', monthly: 16_000 }])
  })

  describe('every one of the 36 answers', () => {
    const all: [Emergency, Horizon, Reaction][] = EMERGENCIES.flatMap((e) =>
      HORIZONS.flatMap((h) => REACTIONS.map((r) => [e, h, r] as [Emergency, Horizon, Reaction])),
    )

    it('has 36 combinations', () => expect(all).toHaveLength(36))

    it.each(all)('%s, %s, %s', (emergency, horizon, reaction) => {
      const p = plan({ income: 60_000, spending: 40_000, emergency, horizon, reaction })
      // The lines add up to what is invested, and with the bank line to what is left.
      expect(p.buckets.reduce((a, b) => a + b.monthly, 0)).toBe(p.investable)
      expect(p.investable + p.bank).toBe(p.saved)
      expect(p.saved).toBe(20_000)
      expect(p.investable).toBe(16_000)
      expect(p.goalType).toBe(fundTypeFor(horizon, reaction))
      expect(p.emergencyTarget).toBe(240_000)

      if (horizon === 'within-1y') {
        expect(p.buckets).toEqual([{ kind: emergency === 'enough' ? 'goal' : 'both', typeId: 'liquid', monthly: 16_000 }])
        expect(p.afterTarget).toBeNull()
      } else if (emergency === 'enough') {
        expect(p.buckets).toEqual([{ kind: 'goal', typeId: p.goalType, monthly: 16_000 }])
        expect(p.afterTarget).toBeNull()
      } else {
        const target = emergency === 'none' ? 240_000 : 120_000
        expect(p.buckets).toEqual([
          { kind: 'emergency', typeId: 'liquid', monthly: 8_000, target, months: target / 8_000 },
          { kind: 'goal', typeId: p.goalType, monthly: 8_000 },
        ])
        expect(p.afterTarget).toEqual({ monthly: 16_000, typeId: p.goalType })
      }
    })
  })
})

describe('what the money could grow to', () => {
  it('₹5,000 a month for 10 years at 6.1% is about ₹8.21 lakh', () => {
    const g = sipGrowth(5_000, 10, 6.1)
    expect(g.months).toBe(120)
    expect(g.invested).toBe(600_000)
    expect(g.value).toBeGreaterThan(820_000)
    expect(g.value).toBeLessThan(822_000)
  })

  it('₹5,000 a month for 5 years at 6.5% is about ₹3.54 lakh', () => {
    const g = sipGrowth(5_000, 5, 6.5)
    expect(Math.round(g.value / 1000) * 1000).toBe(354_000)
  })

  it('is what was put in at 0%', () => {
    expect(sipGrowth(1_000, 2, 0).value).toBe(24_000)
  })

  it('uses the 10-year rate for 10 years and the 5-year rate for less', () => {
    expect(growthRate(10, 9.5, 13.2)).toEqual({ pct: 13.2, overYears: 10 })
    expect(growthRate(4, 9.5, 13.2)).toEqual({ pct: 9.5, overYears: 5 })
    expect(growthRate(1, 6.5, 6.1)).toEqual({ pct: 6.5, overYears: 5 })
    expect(growthRate(10, 9.5, null)).toEqual({ pct: 9.5, overYears: 5 })
    expect(growthRate(2, null, 7)).toEqual({ pct: 7, overYears: 10 })
    expect(growthRate(2, null, null)).toBeNull()
  })

  it('is one steady amount when the goal line never changes', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'enough', horizon: '5y-plus', reaction: 'wait' })
    const g = planGrowth(p, 10, 13.2)
    expect(g.first).toEqual({ monthly: 12_000, months: 120 })
    expect(g.then).toBeNull()
    expect(g.value).toBeCloseTo(sipGrowth(12_000, 10, 13.2).value, 6)
  })

  it('switches to the full amount once the emergency money is there', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'none', horizon: '5y-plus', reaction: 'wait' })
    const g = planGrowth(p, 10, 13.2)
    expect(g.first).toEqual({ monthly: 6_000, months: 35 })
    expect(g.then).toEqual({ monthly: 12_000, months: 85 })
    expect(g.invested).toBe(35 * 6_000 + 85 * 12_000)
    // The first 35 payments grow for 120..86 months, the rest for 85..1.
    const m = Math.pow(1.132, 1 / 12) - 1
    const expected = sipGrowth(6_000, 35 / 12, 13.2).value * Math.pow(1 + m, 85) + sipGrowth(12_000, 85 / 12, 13.2).value
    expect(g.value).toBeCloseTo(expected, 4)
  })

  it('never switches when the emergency money takes longer than the goal', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'none', horizon: '1-3y', reaction: 'wait' })
    const g = planGrowth(p, 2, 7)
    expect(g.first).toEqual({ monthly: 6_000, months: 24 })
    expect(g.then).toBeNull()
    expect(g.invested).toBe(144_000)
  })

  it('grows the whole liquid line for a goal within a year', () => {
    const p = plan({ income: 50_000, spending: 35_000, emergency: 'none', horizon: 'within-1y', reaction: 'wait' })
    const g = planGrowth(p, 1, 6.5)
    expect(g.first).toEqual({ monthly: 12_000, months: 12 })
    expect(g.invested).toBe(144_000)
  })
})

describe('the worst fall in rupees', () => {
  it.each([
    [-37.9, 62_100],
    [-0.2, 99_800],
    [-22.8, 77_200],
    [-11.9, 88_100],
    [-2.4, 97_600],
  ])('%s%% of ₹1,00,000 leaves ₹%s', (fall, rupees) => {
    expect(lowestOfLakh(fall)).toBe(rupees)
  })

  it('rounds to ₹100', () => {
    expect(roundTo100(62_149)).toBe(62_100)
    expect(roundTo100(62_150)).toBe(62_200)
  })
})

describe('an old explorer address under /funds', () => {
  it('opens the explorer with the same words', () => {
    expect(explorerAddress('?search=nifty&plan=direct')).toBe('/funds/explore?search=nifty&plan=direct')
    expect(explorerAddress('?category=equity%7Clarge+cap+fund')).toBe('/funds/explore?category=equity%7Clarge+cap+fund')
    expect(explorerAddress('?page=2')).toBe('/funds/explore?page=2')
  })

  it("leaves Start here's own address alone", () => {
    expect(explorerAddress('')).toBeNull()
    expect(explorerAddress('?utm_source=x')).toBeNull()
  })
})

describe('an amount box groups its digits as they are typed', () => {
  it.each([
    ['', ''],
    ['3', '3'],
    ['35000', '35,000'],
    ['150000', '1,50,000'],
    ['1,50,0000', '15,00,000'],
    ['₹ 50,000', '50,000'],
    ['0', '0'],
    ['007', '7'],
    ['12.5', '125'],
    ['abc', ''],
    ['1234567890123456', '1,23,45,67,89,012'],
  ])('%j → %j', (typed, shown) => {
    expect(groupDigits(typed)).toBe(shown)
  })

  it('keeps the caret after the same digit', () => {
    // "35,0|00" with a digit typed: 4 digits before the caret.
    expect(digitsBefore('35,09|00'.replace('|', ''), 5)).toBe(4)
    expect(digitsBefore('1,50,000', null)).toBe(6)
    expect(digitsBefore('', 0)).toBe(0)
  })
})

describe('question 5 is asked only when it changes the type', () => {
  it.each([
    ['within-1y', false, 4],
    ['1-3y', false, 4],
    ['3-5y', true, 5],
    ['5y-plus', true, 5],
  ] as const)('%s: asked %s, %s questions', (horizon, asked, count) => {
    expect(asksReaction(horizon)).toBe(asked)
    expect(questionCount(horizon)).toBe(count)
    // Where it is not asked, every answer gives the same type.
    if (!asked) expect(new Set(REACTIONS.map((r) => fundTypeFor(horizon, r))).size).toBe(1)
    else expect(new Set(REACTIONS.map((r) => fundTypeFor(horizon, r))).size).toBe(2)
  })

  it('counts 5 before question 4 is answered', () => {
    expect(questionCount(null)).toBe(5)
  })
})

describe('the line that opens question 4 follows the emergency money', () => {
  it('is "not ready" for none and some, "ready" for 6 months or more', () => {
    expect(emergencyFor(35_000, 'none')).toEqual({ target: 210_000, held: 0, met: false })
    expect(emergencyFor(35_000, 'some')).toEqual({ target: 210_000, held: 105_000, met: false })
    expect(emergencyFor(35_000, 'enough')).toEqual({ target: 210_000, held: 210_000, met: true })
  })

  it('is "ready" when nothing is spent, so nothing needs keeping aside', () => {
    expect(emergencyFor(0, 'none').met).toBe(true)
  })

  it('agrees with the plan', () => {
    for (const e of EMERGENCIES) {
      const p = plan({ income: 50_000, spending: 35_000, emergency: e, horizon: '5y-plus', reaction: 'wait' })
      expect(p.emergencyMet).toBe(emergencyFor(35_000, e).met)
    }
  })
})
