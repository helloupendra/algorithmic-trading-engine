import { describe, expect, it } from 'vitest'

import type { NavPoint } from './fundCalc'
import {
  DEBTS,
  EMERGENCIES,
  HORIZONS,
  NO_ANSWERS,
  REACTIONS,
  answersFromState,
  asksReaction,
  digitsBefore,
  emergencyContext,
  emergencyFor,
  fillsPastGoal,
  explorerAddress,
  firstMissing,
  fundTypeFor,
  groupDigits,
  growthRate,
  lowestOfLakh,
  monthStartBefore,
  openingScreen,
  planFor,
  planGrowth,
  planInputOf,
  planPath,
  planSoFar,
  questionsFor,
  replayPlan,
  roundTo100,
  screenAfter,
  startHereState,
  screenBefore,
  sipGrowth,
  stopsAfterSpending,
  type Answers,
  type Debt,
  type Emergency,
  type Horizon,
  type Plan,
  type PlanInput,
  type Reaction,
  type StartTypeId,
} from './startHere'

/** The worked example: ₹50,000 in, ₹35,000 out, no costly loan, no emergency money, 5+ years, wait. */
function input(over: Partial<PlanInput> = {}): PlanInput {
  return { income: 50_000, spending: 35_000, debt: 'no', emergency: 'none', kept: null, horizon: '5y-plus', reaction: 'wait', ...over }
}

function plan(over: Partial<PlanInput> = {}): Plan {
  const p = planFor(input(over))
  if (p.kind !== 'plan') throw new Error(`expected a plan, got ${JSON.stringify(p)}`)
  return p
}

function answers(over: Partial<Answers> = {}): Answers {
  return { ...NO_ANSWERS, ...over }
}

/** Every answer of the worked example. */
const FULL: Answers = { income: 50_000, spending: 35_000, debt: 'no', emergency: 'none', kept: null, horizon: '5y-plus', reaction: 'wait' }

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
    expect(planFor(input({ income: 30_000, spending: 30_000 }))).toEqual({ kind: 'stop', reason: 'nothing-left', surplus: 0 })
    expect(planFor(input({ income: 30_000, spending: 42_000, emergency: 'some', horizon: '1-3y' }))).toEqual({
      kind: 'stop',
      reason: 'nothing-left',
      surplus: -12_000,
    })
  })

  it('stops when less than ₹500, the smallest SIP, is left', () => {
    expect(planFor(input({ income: 30_499, spending: 30_000 }))).toEqual({ kind: 'stop', reason: 'too-little', surplus: 499 })
    expect(planFor(input({ income: 30_100, spending: 30_000 }))).toEqual({ kind: 'stop', reason: 'too-little', surplus: 100 })
    expect(planFor(input({ income: 30_500, spending: 30_000 })).kind).toBe('plan')
  })

  it('starts at ₹500 when 80% of what is left is under ₹500', () => {
    // ₹500 left: 80% is ₹400, so the plan starts at ₹500 and nothing stays in the bank.
    const p = plan({ income: 30_500, spending: 30_000 })
    expect(p.minimumStart).toBe(true)
    expect(p.saved).toBe(500)
    expect(p.investable).toBe(500)
    expect(p.bank).toBe(0)
    // Half of ₹500 is under ₹500, so all of it builds the emergency money first.
    expect(p.buckets).toEqual([{ kind: 'emergency', typeId: 'liquid', monthly: 500, target: 180_000, months: 360 }])
    expect(p.afterTarget).toEqual({ monthly: 500, typeId: 'index-nifty-50' })
    // ₹600 left: 80% is ₹480, ₹500 to the nearest ₹100, so no lift is needed.
    const q = plan({ income: 30_600, spending: 30_000 })
    expect(q.minimumStart).toBe(false)
    expect(q.investable).toBe(500)
    expect(q.bank).toBe(100)
  })

  it('works the example through: ₹50,000 in, ₹35,000 out, no emergency money, 5+ years, wait', () => {
    const p = plan()
    expect(p.saved).toBe(15_000)
    expect(p.investable).toBe(12_000)
    expect(p.minimumStart).toBe(false)
    expect(p.bank).toBe(3_000)
    expect(p.emergencyTarget).toBe(210_000)
    expect(p.emergencyHeld).toBe(0)
    expect(p.emergencyMet).toBe(false)
    expect(p.goalType).toBe('index-nifty-50')
    expect(p.loan).toBeNull()
    expect(p.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 6_000, target: 210_000, months: 35 },
      { kind: 'goal', typeId: 'index-nifty-50', monthly: 6_000 },
    ])
    expect(p.afterTarget).toEqual({ monthly: 12_000, typeId: 'index-nifty-50' })
    expect(p.quick).toBe(false)
  })

  it('counts "some" emergency money as the amount the reader gave', () => {
    const p = plan({ emergency: 'some', kept: 60_000, horizon: '3-5y', reaction: 'take-out' })
    expect(p.emergencyHeld).toBe(60_000)
    expect(p.buckets[0]).toEqual({ kind: 'emergency', typeId: 'liquid', monthly: 6_000, target: 150_000, months: 25 })
    expect(p.buckets[1]).toEqual({ kind: 'goal', typeId: 'conservative-hybrid', monthly: 6_000 })
  })

  it('treats "some" at or over 6 months of spending as ready', () => {
    const p = plan({ emergency: 'some', kept: 250_000 })
    expect(p.emergencyHeld).toBe(210_000)
    expect(p.emergencyMet).toBe(true)
    expect(p.buckets).toEqual([{ kind: 'goal', typeId: 'index-nifty-50', monthly: 12_000 }])
  })

  it('puts everything in the goal type once 6 months are kept aside', () => {
    const p = plan({ emergency: 'enough', horizon: '1-3y', reaction: 'put-more' })
    expect(p.emergencyMet).toBe(true)
    expect(p.buckets).toEqual([{ kind: 'goal', typeId: 'short-duration', monthly: 12_000 }])
    expect(p.afterTarget).toBeNull()
  })

  it('puts a goal within a year in one liquid line', () => {
    const notMet = plan({ horizon: 'within-1y', reaction: 'take-out' })
    expect(notMet.buckets).toEqual([{ kind: 'both', typeId: 'liquid', monthly: 12_000 }])
    expect(notMet.afterTarget).toBeNull()
    const met = plan({ emergency: 'enough', horizon: 'within-1y', reaction: 'take-out' })
    expect(met.buckets).toEqual([{ kind: 'goal', typeId: 'liquid', monthly: 12_000 }])
  })

  it('rounds every amount to ₹100', () => {
    const p = plan({ income: 47_349, spending: 31_210, emergency: 'some', kept: 93_630, reaction: 'take-out' })
    // left ₹16,139 → saved ₹16,100; 80% is ₹12,911.2 → ₹12,900; half ₹6,450 → ₹6,500 (Math.round rounds .5 up).
    expect(p.saved).toBe(16_100)
    expect(p.investable).toBe(12_900)
    expect(p.bank).toBe(3_200)
    expect(p.emergencyTarget).toBe(187_300) // 6 × 31,210 = 1,87,260
    expect(p.emergencyHeld).toBe(93_600) // ₹93,630 kept aside
    expect(p.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 6_500, target: 93_700, months: 15 },
      { kind: 'goal', typeId: 'balanced-advantage', monthly: 6_400 },
    ])
    for (const v of [p.saved, p.investable, p.bank, p.emergencyTarget, p.emergencyHeld, ...p.buckets.map((b) => b.monthly)]) {
      expect(v % 100).toBe(0)
    }
  })

  it('splits only when both halves are ₹500 or more', () => {
    // ₹1,250 left: ₹1,000 invested, two halves of ₹500.
    const split = plan({ income: 31_250, spending: 30_000 })
    expect(split.investable).toBe(1_000)
    expect(split.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 500, target: 180_000, months: 360 },
      { kind: 'goal', typeId: 'index-nifty-50', monthly: 500 },
    ])
    // ₹1,125 left: ₹900 invested; the halves would be ₹500 and ₹400, so all of it builds the emergency money first.
    const whole = plan({ income: 31_125, spending: 30_000 })
    expect(whole.investable).toBe(900)
    expect(whole.buckets).toEqual([{ kind: 'emergency', typeId: 'liquid', monthly: 900, target: 180_000, months: 200 }])
    expect(whole.afterTarget).toEqual({ monthly: 900, typeId: 'index-nifty-50' })
  })

  it('calls emergency money that fills in under 3 months quick', () => {
    // ₹40,000 left, ₹32,000 invested, half (₹16,000) to the emergency money; 6 × ₹10,000 = ₹60,000 is the target.
    const at = (kept: number) => plan({ income: 50_000, spending: 10_000, emergency: 'some', kept })
    expect(at(50_000).buckets[0]).toMatchObject({ target: 10_000, months: 1 })
    expect(at(50_000).quick).toBe(true)
    expect(at(28_000).buckets[0]).toMatchObject({ target: 32_000, months: 2 })
    expect(at(28_000).quick).toBe(true)
    expect(at(20_000).buckets[0]).toMatchObject({ target: 40_000, months: 3 })
    expect(at(20_000).quick).toBe(false)
  })

  it('needs no emergency money when nothing is spent', () => {
    const p = plan({ income: 20_000, spending: 0, horizon: '3-5y' })
    expect(p.emergencyTarget).toBe(0)
    expect(p.emergencyMet).toBe(true)
    expect(p.buckets).toEqual([{ kind: 'goal', typeId: 'balanced-advantage', monthly: 16_000 }])
  })

  describe('a costly loan comes first', () => {
    it('sends 80% of what is invested to the loan and starts the emergency money with the rest', () => {
      const p = plan({ debt: 'yes' })
      expect(p.loan).toEqual({ monthly: 9_600, start: 2_400 })
      // The plan below is the one for once the loan is cleared, the same as without a loan.
      expect(p.buckets).toEqual(plan().buckets)
      expect(p.afterTarget).toEqual(plan().afterTarget)
    })

    it.each([
      // investable, loan, liquid start: a start under ₹500 becomes ₹500 when ₹1,000 or more is invested, else nothing.
      [3_000, 2_400, 600],
      [2_500, 2_000, 500],
      [1_000, 500, 500],
      [900, 900, 0],
      [500, 500, 0],
    ])('₹%s invested: ₹%s to the loan, ₹%s to a liquid fund', (investable, loan, start) => {
      const p = plan({ income: 30_000 + investable / 0.8, spending: 30_000, debt: 'yes' })
      expect(p.investable).toBe(investable)
      expect(p.loan).toEqual({ monthly: loan, start })
      expect(p.loan!.monthly + p.loan!.start).toBe(p.investable)
    })
  })

  describe('every one of the 72 answers', () => {
    const all: [Debt, Emergency, Horizon, Reaction][] = DEBTS.flatMap((d) =>
      EMERGENCIES.flatMap((e) => HORIZONS.flatMap((h) => REACTIONS.map((r) => [d, e, h, r] as [Debt, Emergency, Horizon, Reaction]))),
    )

    it('has 72 combinations', () => expect(all).toHaveLength(72))

    it.each(all)('%s, %s, %s, %s', (debt, emergency, horizon, reaction) => {
      const p = plan({ income: 60_000, spending: 40_000, debt, emergency, kept: emergency === 'some' ? 120_000 : null, horizon, reaction })
      // The lines add up to what is invested, and with the bank line to what is left.
      expect(p.buckets.reduce((a, b) => a + b.monthly, 0)).toBe(p.investable)
      expect(p.investable + p.bank).toBe(p.saved)
      expect(p.saved).toBe(20_000)
      expect(p.investable).toBe(16_000)
      expect(p.goalType).toBe(fundTypeFor(horizon, reaction))
      expect(p.emergencyTarget).toBe(240_000)
      expect(p.loan).toEqual(debt === 'yes' ? { monthly: 12_800, start: 3_200 } : null)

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

describe('fillsPastGoal: emergency money still filling when the goal comes due', () => {
  it('is so when the filling takes as long as the goal or longer', () => {
    // ₹6,000 a month to ₹2,10,000: 35 months, past a 1–3 year goal (2 years) but not a 3–5 year one (4 years).
    const short = plan({ horizon: '1-3y' })
    expect(short.buckets[0]).toMatchObject({ kind: 'emergency', months: 35 })
    expect(fillsPastGoal(short, '1-3y')).toBe(true)
    expect(fillsPastGoal(plan({ horizon: '3-5y' }), '3-5y')).toBe(false)
    expect(fillsPastGoal(plan(), '5y-plus')).toBe(false)
    // ₹10,000 a month to ₹2,40,000: exactly 24 months, so the full amount would start only after the goal.
    expect(fillsPastGoal(plan({ income: 65_000, spending: 40_000, horizon: '1-3y' }), '1-3y')).toBe(true)
  })

  it('is never so without emergency money to build, or for a goal within a year', () => {
    expect(fillsPastGoal(plan({ horizon: '1-3y', emergency: 'enough' }), '1-3y')).toBe(false)
    expect(fillsPastGoal(plan({ horizon: 'within-1y' }), 'within-1y')).toBe(false)
  })
})

describe('emergencyFor: the money kept aside', () => {
  it('counts none as nothing, some as the amount given, 6 months or more as the target', () => {
    expect(emergencyFor(35_000, 'none')).toEqual({ target: 210_000, held: 0, met: false })
    expect(emergencyFor(35_000, 'some', 105_000)).toEqual({ target: 210_000, held: 105_000, met: false })
    expect(emergencyFor(35_000, 'some', 60_049)).toEqual({ target: 210_000, held: 60_000, met: false })
    expect(emergencyFor(35_000, 'some', 300_000)).toEqual({ target: 210_000, held: 210_000, met: true })
    expect(emergencyFor(35_000, 'some')).toEqual({ target: 210_000, held: 0, met: false })
    expect(emergencyFor(35_000, 'enough')).toEqual({ target: 210_000, held: 210_000, met: true })
  })

  it('is met when nothing is spent, so nothing needs keeping aside', () => {
    expect(emergencyFor(0, 'none').met).toBe(true)
  })

  it('agrees with the plan', () => {
    for (const e of EMERGENCIES) expect(plan({ emergency: e, kept: 100_000 }).emergencyMet).toBe(emergencyFor(35_000, e, 100_000).met)
  })
})

describe('which questions come, in what order', () => {
  it('asks six questions before any answer', () => {
    expect(questionsFor(NO_ANSWERS)).toEqual(['income', 'spending', 'debt', 'emergency', 'horizon', 'reaction'])
    expect(firstMissing(NO_ANSWERS)).toBe('income')
  })

  it('stops after spending when less than ₹500 is left', () => {
    const a = answers({ income: 30_000, spending: 29_600 })
    expect(stopsAfterSpending(a)).toBe(true)
    expect(questionsFor(a)).toEqual(['income', 'spending'])
    expect(screenAfter(a, 'spending')).toBe('stop')
    expect(screenBefore(a, 'stop')).toBe('spending')
    expect(firstMissing(a)).toBeNull()
    expect(planInputOf(a)).toBeNull()
    expect(stopsAfterSpending(answers({ income: 30_000, spending: 29_500 }))).toBe(false)
    expect(stopsAfterSpending(answers({ income: 30_000, spending: 40_000 }))).toBe(true)
    expect(stopsAfterSpending(answers({ income: 30_000 }))).toBe(false)
  })

  it('asks how much is kept aside only after "some"', () => {
    expect(questionsFor(answers({ emergency: 'some' }))).toEqual(['income', 'spending', 'debt', 'emergency', 'kept', 'horizon', 'reaction'])
    expect(screenAfter(answers({ emergency: 'some' }), 'emergency')).toBe('kept')
    expect(screenAfter(answers({ emergency: 'none' }), 'emergency')).toBe('horizon')
    expect(screenBefore(answers({ emergency: 'some' }), 'horizon')).toBe('kept')
    expect(screenBefore(answers({ emergency: 'enough' }), 'horizon')).toBe('emergency')
  })

  it.each([
    ['within-1y', false, 5],
    ['1-3y', false, 5],
    ['3-5y', true, 6],
    ['5y-plus', true, 6],
  ] as const)('%s: "after a fall" asked %s, %s questions', (horizon, asked, count) => {
    expect(asksReaction(horizon)).toBe(asked)
    expect(questionsFor(answers({ horizon }))).toHaveLength(count)
    expect(screenAfter({ ...FULL, horizon, reaction: null }, 'horizon')).toBe(asked ? 'reaction' : 'plan')
    expect(screenBefore({ ...FULL, horizon }, 'plan')).toBe(asked ? 'reaction' : 'horizon')
    // Where it is not asked, every answer gives the same type.
    expect(new Set(REACTIONS.map((r) => fundTypeFor(horizon, r))).size).toBe(asked ? 2 : 1)
  })

  it('walks the questions forward and back', () => {
    const order = questionsFor(FULL)
    for (let i = 0; i < order.length - 1; i++) {
      expect(screenAfter(FULL, order[i])).toBe(order[i + 1])
      expect(screenBefore(FULL, order[i + 1])).toBe(order[i])
    }
    expect(screenAfter(FULL, 'reaction')).toBe('plan')
    expect(screenBefore(FULL, 'income')).toBeNull()
  })

  it('goes back to an answer still missing instead of the plan', () => {
    expect(screenAfter({ ...FULL, emergency: 'some', kept: null }, 'reaction')).toBe('kept')
  })

  it('gives the plan its input once every question asked is answered', () => {
    expect(planInputOf({ ...FULL, reaction: null })).toBeNull()
    expect(planInputOf(FULL)).toEqual(input())
    // "After a fall" is not asked for money needed within 3 years.
    expect(planInputOf({ ...FULL, horizon: '1-3y', reaction: null })).toEqual(input({ horizon: '1-3y', reaction: 'wait' }))
    expect(planInputOf({ ...FULL, emergency: 'some', kept: null })).toBeNull()
    expect(planInputOf({ ...FULL, emergency: 'some', kept: 40_000 })).toEqual(input({ emergency: 'some', kept: 40_000 }))
  })
})

describe('"your plan so far" fills in answer by answer', () => {
  it('is empty until income and spending are in', () => {
    expect(planSoFar(NO_ANSWERS)).toEqual([])
  })

  it('shows what comes in as soon as the income is in', () => {
    expect(planSoFar(answers({ income: 50_000 }))).toEqual([{ kind: 'income', amount: 50_000 }])
    expect(planSoFar(answers({ income: 0 }))).toEqual([])
  })

  it('shows what is left, to the nearest ₹100', () => {
    expect(planSoFar(answers({ income: 50_000, spending: 35_049 }))).toEqual([{ kind: 'left', amount: 15_000 }])
  })

  it('says when too little is left, with the exact amount', () => {
    expect(planSoFar(answers({ income: 30_000, spending: 29_540 }))).toEqual([{ kind: 'stop', amount: 460 }])
    expect(planSoFar(answers({ income: 30_000, spending: 30_500 }))).toEqual([{ kind: 'stop', amount: 0 }])
  })

  it('adds the loan once that is answered', () => {
    expect(planSoFar(answers({ income: 50_000, spending: 35_000, debt: 'yes' }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'loan', amount: 9_600, start: 2_400 },
    ])
    expect(planSoFar(answers({ income: 50_000, spending: 35_000, debt: 'no' }))).toEqual([{ kind: 'left', amount: 15_000 }])
  })

  it('adds the emergency money once it is known, the amount kept aside included', () => {
    const base = { income: 50_000, spending: 35_000, debt: 'no' as const }
    expect(planSoFar(answers({ ...base, emergency: 'none' }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'emergency', monthly: 6_000, months: 35 },
    ])
    expect(planSoFar(answers({ ...base, emergency: 'some' }))).toEqual([{ kind: 'left', amount: 15_000 }])
    expect(planSoFar(answers({ ...base, emergency: 'some', kept: 150_000 }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'emergency', monthly: 6_000, months: 10 },
    ])
    expect(planSoFar(answers({ ...base, emergency: 'enough' }))).toEqual([{ kind: 'left', amount: 15_000 }, { kind: 'emergency-ready' }])
  })

  it('adds the goal once its type is known', () => {
    const base = { income: 50_000, spending: 35_000, debt: 'no' as const, emergency: 'none' as const }
    // 5+ years: the type waits for "after a fall".
    expect(planSoFar(answers({ ...base, horizon: '5y-plus' }))).toHaveLength(2)
    expect(planSoFar(answers({ ...base, horizon: '5y-plus', reaction: 'take-out' }))[2]).toEqual({
      kind: 'goal',
      monthly: 6_000,
      typeId: 'balanced-advantage',
    })
    expect(planSoFar(answers({ ...base, horizon: '1-3y' }))[2]).toEqual({ kind: 'goal', monthly: 6_000, typeId: 'short-duration' })
    expect(planSoFar(answers({ ...base, emergency: 'enough', horizon: '5y-plus', reaction: 'wait' }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'emergency-ready' },
      { kind: 'goal', monthly: 12_000, typeId: 'index-nifty-50' },
    ])
  })

  it('shows a goal within a year as one liquid line', () => {
    const base = { income: 50_000, spending: 35_000, debt: 'no' as const, horizon: 'within-1y' as const }
    expect(planSoFar(answers({ ...base, emergency: 'none' }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'both', monthly: 12_000 },
    ])
    expect(planSoFar(answers({ ...base, emergency: 'enough' }))).toEqual([
      { kind: 'left', amount: 15_000 },
      { kind: 'emergency-ready' },
      { kind: 'goal', monthly: 12_000, typeId: 'liquid' },
    ])
  })

  it('agrees with the plan once every answer is in', () => {
    const items = planSoFar(FULL)
    const p = plan()
    expect(items).toEqual([
      { kind: 'left', amount: p.saved },
      { kind: 'emergency', monthly: p.buckets[0].monthly, months: 35 },
      { kind: 'goal', monthly: p.buckets[1].monthly, typeId: p.goalType },
    ])
  })
})

describe('the line that opens the "when" question', () => {
  const base = { income: 50_000, spending: 35_000, debt: 'no' as const }

  it('waits for the emergency answer, and the amount after "some"', () => {
    expect(emergencyContext(answers(base))).toBeNull()
    expect(emergencyContext(answers({ ...base, emergency: 'some' }))).toBeNull()
  })

  it('is "half" while emergency money is still to build, "ready" once it is there', () => {
    expect(emergencyContext(answers({ ...base, emergency: 'none' }))).toBe('half')
    expect(emergencyContext(answers({ ...base, emergency: 'some', kept: 100_000 }))).toBe('half')
    expect(emergencyContext(answers({ ...base, emergency: 'some', kept: 210_000 }))).toBe('ready')
    expect(emergencyContext(answers({ ...base, emergency: 'enough' }))).toBe('ready')
    expect(emergencyContext(answers({ income: 20_000, spending: 0, emergency: 'none' }))).toBe('ready')
  })

  it('is "all" when either half would be under ₹500', () => {
    expect(emergencyContext(answers({ income: 31_125, spending: 30_000, emergency: 'none' }))).toBe('all')
  })

  it('is null when the plan stops', () => {
    expect(emergencyContext(answers({ income: 30_000, spending: 30_000, emergency: 'none' }))).toBeNull()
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
    expect(Math.round(sipGrowth(5_000, 5, 6.5).value / 1000) * 1000).toBe(354_000)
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
    const g = planGrowth(plan({ emergency: 'enough' }), 10, 13.2)
    expect(g.first).toEqual({ monthly: 12_000, months: 120 })
    expect(g.then).toBeNull()
    expect(g.value).toBeCloseTo(sipGrowth(12_000, 10, 13.2).value, 6)
  })

  it('switches to the full amount once the emergency money is there', () => {
    const g = planGrowth(plan(), 10, 13.2)
    expect(g.first).toEqual({ monthly: 6_000, months: 35 })
    expect(g.then).toEqual({ monthly: 12_000, months: 85 })
    expect(g.invested).toBe(35 * 6_000 + 85 * 12_000)
    // The first 35 payments grow for 120..86 months, the rest for 85..1.
    const m = Math.pow(1.132, 1 / 12) - 1
    const expected = sipGrowth(6_000, 35 / 12, 13.2).value * Math.pow(1 + m, 85) + sipGrowth(12_000, 85 / 12, 13.2).value
    expect(g.value).toBeCloseTo(expected, 4)
  })

  it('never switches when the emergency money takes longer than the goal', () => {
    const g = planGrowth(plan({ horizon: '1-3y' }), 2, 7)
    expect(g.first).toEqual({ monthly: 6_000, months: 24 })
    expect(g.then).toBeNull()
    expect(g.invested).toBe(144_000)
  })

  it('grows the whole liquid line for a goal within a year', () => {
    const g = planGrowth(plan({ horizon: 'within-1y' }), 1, 6.5)
    expect(g.first).toEqual({ monthly: 12_000, months: 12 })
    expect(g.invested).toBe(144_000)
  })

  it('puts nothing into the goal while all of it builds the emergency money', () => {
    const p = plan({ income: 31_125, spending: 30_000 }) // ₹900 a month, all to the emergency money for 200 months
    expect(planGrowth(p, 10, 13).invested).toBe(0)
    const later = planGrowth(p, 20, 13)
    expect(later.first).toEqual({ monthly: 0, months: 200 })
    expect(later.then).toEqual({ monthly: 900, months: 40 })
    expect(later.invested).toBe(36_000)
  })

  it('draws the same money month by month that it adds up to', () => {
    const p = plan()
    const path = planPath(p, 10, 13.2)
    expect(path).toHaveLength(121)
    expect(path[0]).toEqual({ month: 0, invested: 0, value: 0 })
    expect(path[120].value).toBeCloseTo(planGrowth(p, 10, 13.2).value, 6)
    expect(path[120].invested).toBe(planGrowth(p, 10, 13.2).invested)
    // A lower rate is never above a higher one: the band sits around the line.
    const low = planPath(p, 10, 9)
    const high = planPath(p, 10, 16)
    for (let i = 1; i <= 120; i++) {
      expect(low[i].value).toBeLessThan(path[i].value)
      expect(high[i].value).toBeGreaterThan(path[i].value)
    }
  })
})

describe('the typical fall in rupees', () => {
  it.each([
    [-37.948, 62_052],
    [-37.9, 62_100],
    [-0.16, 99_840],
    [-22.8, 77_200],
    [-11.89, 88_110],
    [-2.42, 97_580],
  ])('%s%% of ₹1,00,000 leaves ₹%s, to the rupee', (fall, rupees) => {
    expect(lowestOfLakh(fall)).toBe(rupees)
  })

  it('rounds plan amounts to ₹100', () => {
    expect(roundTo100(62_149)).toBe(62_100)
    expect(roundTo100(62_150)).toBe(62_200)
  })
})

/** One NAV a day from `from` to `to` (both included); a day the function gives null for has none. */
function navs(from: string, to: string, nav: (date: string) => number | null): NavPoint[] {
  const out: NavPoint[] = []
  for (let d = new Date(`${from}T00:00:00Z`); d.toISOString().slice(0, 10) <= to; d.setUTCDate(d.getUTCDate() + 1)) {
    const date = d.toISOString().slice(0, 10)
    const v = nav(date)
    if (v != null) out.push({ date, nav: v })
  }
  return out
}

describe('the plan replayed on past NAVs', () => {
  const steadyLiquid = navs('2015-01-01', '2015-12-31', () => 10)

  it('buys each month at that day’s NAV and finds the lowest point', () => {
    // ₹12,000 a month into the goal; its NAV halves on 1 July.
    const goal = navs('2015-01-01', '2015-12-31', (d) => (d < '2015-07-01' ? 10 : 5))
    const r = replayPlan(plan({ emergency: 'enough' }), steadyLiquid, goal, '2015-12-31', 1)
    expect(r).not.toBeNull()
    expect(r!.start).toBe('2015-01-01')
    expect(r!.end).toBe('2015-12-31')
    expect(r!.instalments).toBe(12)
    expect(r!.invested).toBe(144_000)
    // 6 × 1,200 units at ₹10 and 6 × 2,400 at ₹5: 21,600 units at ₹5.
    expect(r!.value).toBeCloseTo(108_000, 6)
    // Furthest below what was put in from the day of the fall: ₹84,000 in, worth ₹48,000.
    expect(r!.lowest).toEqual({ date: '2015-07-01', invested: 84_000, value: 48_000 })
  })

  it('puts the emergency line into the liquid fund, then everything into the goal', () => {
    // ₹32,000 a month: ₹16,000 to each for 2 months (₹30,000 still to build), then ₹32,000 to the goal.
    const p = plan({ income: 50_000, spending: 10_000, emergency: 'some', kept: 30_000 })
    expect(p.buckets).toEqual([
      { kind: 'emergency', typeId: 'liquid', monthly: 16_000, target: 30_000, months: 2 },
      { kind: 'goal', typeId: 'index-nifty-50', monthly: 16_000 },
    ])
    const liquid = navs('2015-01-01', '2015-06-30', (d) => (d < '2015-04-01' ? 10 : 11))
    const goal = navs('2015-01-01', '2015-06-30', () => 20)
    const r = replayPlan(p, liquid, goal, '2015-06-30', 0.5)!
    expect(r.instalments).toBe(6)
    expect(r.invested).toBe(6 * 32_000)
    // Liquid: 2 × 1,600 units at ₹11 = ₹35,200. Goal: (2 × 16,000 + 4 × 32,000) / 20 = 8,000 units at ₹20 = ₹1,60,000.
    expect(r.value).toBeCloseTo(195_200, 6)
    expect(r.lowest).toBeNull()
  })

  it('skips a month with no NAV within 7 days', () => {
    const goal = navs('2015-01-01', '2015-12-31', (d) => (d.startsWith('2015-03') ? null : 10))
    const r = replayPlan(plan({ emergency: 'enough' }), steadyLiquid, goal, '2015-12-31', 1)!
    expect(r.instalments).toBe(11)
    expect(r.invested).toBe(11 * 12_000)
  })

  it('replays a goal within a year on the liquid fund alone', () => {
    const r = replayPlan(plan({ horizon: 'within-1y' }), steadyLiquid, [], '2015-12-31', 1)!
    expect(r.instalments).toBe(12)
    expect(r.invested).toBe(144_000)
    expect(r.value).toBeCloseTo(144_000, 6)
  })

  it('gives nothing when there are no prices from the start', () => {
    expect(
      replayPlan(
        plan({ emergency: 'enough' }),
        steadyLiquid,
        navs('2015-01-01', '2015-12-31', () => 10),
        '2014-12-31',
        1,
      ),
    ).toBeNull()
    expect(replayPlan(plan(), [], steadyLiquid, '2015-12-31', 1)).toBeNull()
  })

  it('counts 12 instalments a year, the last in the month of the figures, like the fund report', () => {
    expect(monthStartBefore('2026-12-07', 119)).toBe('2017-01-01')
    expect(monthStartBefore('2026-12-07', 59)).toBe('2022-01-01')
    expect(monthStartBefore('2026-03-31', 2)).toBe('2026-01-01')
    expect(monthStartBefore('2026-03-31', 3)).toBe('2025-12-01')
    // Weekdays only, so 1 Jan 2017 (a Sunday) has no NAV: the first instalment is on Monday 2 Jan.
    const weekdays = (d: string) => ([0, 6].includes(new Date(`${d}T00:00:00Z`).getUTCDay()) ? null : 10)
    const liquid = navs('2016-12-01', '2026-12-07', weekdays)
    const goal = navs('2016-12-01', '2026-12-07', weekdays)
    const ten = replayPlan(plan({ emergency: 'enough' }), liquid, goal, '2026-12-07', 10)!
    expect(ten.instalments).toBe(120)
    expect(ten.invested).toBe(120 * 12_000)
    expect(ten.start).toBe('2017-01-02')
    expect(ten.end).toBe('2026-12-07')
    const five = replayPlan(plan({ emergency: 'enough' }), liquid, goal, '2026-12-07', 5)!
    expect(five.instalments).toBe(60)
    expect(five.start).toBe('2022-01-03')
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

describe("the budget helper's link into Start here", () => {
  it('hands over questions 1 and 2 in the link state, in whole rupees, never in the address', () => {
    const state = startHereState(80_000.4, 52_499.6)
    expect(state).toEqual({ startHere: { income: 80_000, spending: 52_500 } })
    expect(answersFromState(state)).toEqual({ ...NO_ANSWERS, income: 80_000, spending: 52_500 })
    expect(startHereState(50_000, -10).startHere.spending).toBe(0)
  })

  it('opens Start here on the first question still to answer', () => {
    expect(openingScreen(answersFromState(startHereState(80_000, 50_000)))).toBe('debt')
    expect(openingScreen({ ...NO_ANSWERS, income: 80_000 })).toBe('spending')
    expect(openingScreen(NO_ANSWERS)).toBe('income')
    // Less than the smallest SIP left: the kind stop screen, as when the reader types it.
    expect(openingScreen(answersFromState(startHereState(30_000, 29_800)))).toBe('stop')
  })

  it('ignores a state that is not its own, or amounts that cannot be', () => {
    for (const s of [null, undefined, 'x', {}, { startHere: null }, { startHere: { income: 0, spending: 0 } }, { startHere: { income: -5, spending: 0 } },
      { startHere: { income: '80000', spending: 0 } }, { startHere: { income: Number.NaN, spending: 0 } }, { startHere: { income: 1e13, spending: 0 } }])
      expect(answersFromState(s)).toEqual(NO_ANSWERS)
    expect(answersFromState({ startHere: { income: 80_000, spending: -1 } })).toEqual({ ...NO_ANSWERS, income: 80_000 })
    expect(answersFromState({ startHere: { income: 80_000 } })).toEqual({ ...NO_ANSWERS, income: 80_000 })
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
