import { describe, expect, it } from 'vitest'
import {
  isMark,
  movementOf,
  readingAt,
  roundTripCharges,
  sceneOf,
  sideReadings,
  sideTitle,
  signalOf,
  signalTurns,
  sinceMinute,
  strikesFor,
  tally,
  usualMove,
  voteCount,
  type DeltaBar,
  type SideReading,
} from './marketSide'
import type { OptionChain, OptionChainLeg } from './types'
import type { VpSession } from './volumeProfile'

const session = (close: (m: number) => number, n = 120): VpSession => {
  const minutes = Array.from({ length: n }, (_, m) => m)
  const c = minutes.map(close)
  return { date: '2026-12-30', futureSymbol: 'NSE:NIFTY27JANFUT', complete: true, basis: 0, lastBarUtc: null, minutes, open: c, high: c.map((x) => x + 1), low: c.map((x) => x - 1), close: c, volume: minutes.map(() => 100) }
}
const split = (buy: number, sell: number, n = 24): DeltaBar[] => Array.from({ length: n }, (_, i) => ({ m0: i * 5, buy, sell }))
const falling = session((m) => 25_400 - m)

describe('sideReadings', () => {
  it('calls the selling side strong when sellers, price and the chain agree', () => {
    const r = sideReadings(falling, { vah: 25_500, val: 25_390 }, split(30, 70), [{ m1: 60, oiDelta: -5 }]).find((x) => x.minute === 60)!
    expect(r.votes).toEqual({ now: -1, day: -1, average: -1, value: -1, oi: -1 })
    expect(r).toMatchObject({ score: -5, side: 'sell', strong: true, move: -15 })
    expect(sideTitle(r)).toBe('Selling side is strong')
  })

  it('reads only what had closed by its minute', () => {
    const whole = sideReadings(falling, null, split(30, 70), [])
    const cut = { ...falling, minutes: falling.minutes.slice(0, 60), close: falling.close.slice(0, 60) }
    const early = sideReadings(cut, null, split(30, 70), [])
    expect(early[early.length - 1].minute).toBe(60)
    expect(whole.slice(0, early.length)).toEqual(early)
  })

  it('gives no vote where nothing was recorded, and says so', () => {
    const r = sideReadings(falling, null, [], [])[0]
    expect(r.votes).toMatchObject({ now: null, day: null, value: null, oi: null })
    expect(r.side).toBeNull()
    expect(voteCount(r)).toBe('0 buying, 1 selling, 0 neither, 4 not recorded')
  })

  it('does not carry an old chain reading past a quarter hour', () => {
    const rs = sideReadings(falling, null, [], [{ m1: 30, oiDelta: 5 }])
    expect(rs.find((r) => r.minute === 40)!.votes.oi).toBe(1)
    expect(rs.find((r) => r.minute === 45)!.votes.oi).toBeNull()
  })

  it('has nothing to say for an empty day', () => expect(sideReadings(session(() => 1, 0), null, [], [])).toEqual([]))
})

describe('sceneOf', () => {
  it('says when selling is being bought up', () => {
    const rising = sideReadings(session((m) => 25_000 + m), null, split(20, 80), [])[3]
    expect(sceneOf(rising)[0]).toBe("Sellers started 80% of the last 15 minutes' volume, yet price rose 15 points: someone is buying it up.")
  })

  it('calls a day near its open choppy, but not before 11:15', () => {
    const rs = sideReadings(session((m) => 25_000 + 60 * Math.sin((m * Math.PI) / 30), 180), null, [], [])
    expect(sceneOf(rs.find((r) => r.minute === 120)!)[1]).toMatch(/^Choppy so far/)
    expect(sceneOf(rs.find((r) => r.minute === 60)!)[1]).not.toMatch(/Choppy/)
  })
})

describe('the day so far', () => {
  const rs = sideReadings(falling, { vah: 25_500, val: 25_390 }, split(30, 70), [])
  it('counts only strong readings whose half hour is over', () => {
    const marks = rs.filter((r) => r.strong && isMark(r.minute) && r.minute + 30 <= 120).length
    expect(marks).toBeGreaterThan(0)
    expect(tally(rs)).toEqual({ strong: marks, right: marks })
  })
  it('averages the half hours up to the reading', () => {
    expect(usualMove(rs, 40)).toBeNull()
    expect(usualMove(rs, 120)).toBeCloseTo(30)
  })
})

describe('strikesFor', () => {
  const leg = (askPrice: number | null, delta: number): OptionChainLeg => ({ askPrice, bidPrice: askPrice && askPrice - 0.5, lastTradedPrice: 150, delta, theta: -12.5 }) as OptionChainLeg
  const chain = { strikes: [25_150, 25_050, 25_100].map((k) => ({ strikePrice: k, isAtTheMoney: k === 25_100, call: leg(160, 0.5), put: k === 25_050 ? leg(null, -0.4) : leg(150, -0.5) })) } as unknown as OptionChain

  it('buys calls under the money for buyers and puts over it for sellers', () => {
    expect(strikesFor(chain, 'buy', 65).map((s) => `${s.place} ${s.strike} ${s.type}`)).toEqual(['ITM 25050 CE', 'ATM 25100 CE', 'OTM 25150 CE'])
    expect(strikesFor(chain, 'sell', 65).map((s) => `${s.place} ${s.strike} ${s.type}`)).toEqual(['ITM 25150 PE', 'ATM 25100 PE', 'OTM 25050 PE'])
  })

  it('turns the spread, the charges and half an hour of decay into index points', () => {
    const atm = strikesFor(chain, 'buy', 65)[1]
    expect(atm.lotCost).toBe(10_400)
    expect(atm.needed).toBeCloseTo((0.5 + roundTripCharges(160, 65) / 65 + 1) / 0.5)
  })

  it('does not guess the points without a quote', () => expect(strikesFor(chain, 'sell', 65)[2]).toMatchObject({ premium: 150, needed: null }))
  it('is empty without an at-the-money strike', () => expect(strikesFor(null, 'buy', 65)).toEqual([]))
})

it('charges as the engine does', () => {
  // core/charges.py: premium 100 bought and sold, 65 units, two orders.
  expect(roundTripCharges(100, 65)).toBeCloseTo(62.53, 1)
})

it('names a thin lead and no lead', () => {
  const r = { side: 'buy', strong: false } as SideReading
  expect(sideTitle(r)).toBe('Buying side is slightly ahead')
  expect(sideTitle({ ...r, side: null })).toBe('No side is ahead')
})

describe('the signal', () => {
  const base = sideReadings(falling, { vah: 25_500, val: 25_390 }, split(30, 70), [])[0]
  /** Readings every five minutes from 09:30 with these scores. */
  const scored = (...scores: number[]): SideReading[] =>
    scores.map((score, i) => ({ ...base, minute: 15 + i * 5, score, side: score >= 2 ? 'buy' : score <= -2 ? 'sell' : null, strong: Math.abs(score) >= 3 }))

  it('takes a side only when three checks agree, and otherwise waits with its lean', () => {
    expect(scored(4, 3, 2, 1, 0, -2, -3).map(signalOf)).toEqual([
      { trade: 'CE', lean: null },
      { trade: 'CE', lean: null },
      { trade: null, lean: 'CE' },
      { trade: null, lean: null },
      { trade: null, lean: null },
      { trade: null, lean: 'PE' },
      { trade: 'PE', lean: null },
    ])
  })

  it('turns when the side changes, not when it pauses and comes back', () => {
    expect(signalTurns(scored(1, 3, 2, 3, 0, -3, -2, -4, 3))).toEqual([
      { minute: 20, trade: 'CE' },
      { minute: 40, trade: 'PE' },
      { minute: 55, trade: 'CE' },
    ])
  })

  it('knows since when it has held', () => {
    const rs = scored(3, 2, 3, 4, 3)
    expect(sinceMinute(rs, 4)).toBe(25)
    expect(sinceMinute(rs, 1)).toBe(20)
    expect(sinceMinute(rs, 0)).toBe(15)
  })

  it('gives a bar the reading that stood at its end', () => {
    const rs = scored(1, 2, 3)
    expect(readingAt(rs, 20)?.minute).toBe(20)
    expect(readingAt(rs, 23)?.minute).toBe(20)
    expect(readingAt(rs, 10)).toBeNull()
    expect(readingAt(rs, 30)).toBeNull()
  })

  it('says which way the day has gone, and sideways near the open', () => {
    const down = sideReadings(falling, null, [], [])
    expect(movementOf(down[down.length - 1])).toBe('down')
    const up = sideReadings(session((m) => 25_000 + m), null, [], [])
    expect(movementOf(up[up.length - 1])).toBe('up')
    const wave = sideReadings(session((m) => 25_000 + 60 * Math.sin((m * Math.PI) / 30), 180), null, [], [])
    expect(movementOf(wave.find((r) => r.minute === 120)!)).toBe('sideways')
  })
})
