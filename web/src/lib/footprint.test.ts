import { describe, expect, it } from 'vitest'

import {
  FOOTPRINT_LIVE_POLL_MS,
  FOOTPRINT_WAIT_POLL_MS,
  cellOpacity,
  defaultStep,
  diagonalImbalances,
  fallbackSession,
  footprintPath,
  footprintPollMs,
  gapBefore,
  istHm,
  ladderRange,
  percentText,
  readBarMinutes,
  readStep,
  sessionLabel,
  stepChoices,
  stepLabel,
} from './footprint'
import type { Footprint, FootprintBar, FootprintLevel } from './footprint'

const level = (price: number, sell: number, buy: number): FootprintLevel => ({ price, buy, sell, unknown: 0 })

const bar = (startUtc: string, levels: FootprintLevel[]): FootprintBar => ({
  startUtc,
  open: levels[0]?.price ?? 0,
  high: levels[levels.length - 1]?.price ?? 0,
  low: levels[0]?.price ?? 0,
  close: levels[0]?.price ?? 0,
  volume: 0,
  buy: 0,
  sell: 0,
  unknown: 0,
  delta: 0,
  poc: levels[0]?.price ?? 0,
  packets: 0,
  mergedPackets: 0,
  mergedVolume: 0,
  levels,
})

const footprint = (over: Partial<Omit<Footprint, 'recorder'>> & { recorder?: Partial<Footprint['recorder']> } = {}): Footprint => ({
  securityId: 58875,
  symbol: 'NSE:NIFTY26DECFUT',
  session: '2026-12-07',
  fromUtc: '2026-12-06T18:30:00Z',
  toUtc: '2026-12-07T18:30:00Z',
  barMinutes: 5,
  step: 1,
  tick: 0.1,
  asOfUtc: null,
  truncated: false,
  sessions: ['2026-12-07', '2026-12-04'],
  contracts: [],
  totals: {
    volume: 0, placed: 0, placedShare: null, unplaced: 0, unplacedAtStart: 0, buy: 0, sell: 0, unknown: 0, delta: 0,
    byQuote: 0, byTick: 0, auction: 0, undecided: 0, packets: 0, mergedPackets: 0, mergedVolume: 0, mergedShare: null,
    dayVolume: null, firstUtc: null, lastUtc: null,
  },
  bars: [],
  ...over,
  recorder: {
    enabled: true,
    recordingNow: false,
    tradingDay: true,
    legs: [{ symbol: 'NSE:NIFTY26DECFUT', securityId: 58875, fromIst: '09:00', untilIst: '15:47' }],
    ...over.recorder,
  },
})

/** An instant at an IST wall-clock time on 7 Dec 2026. */
const ist = (hm: string) => Date.parse(`2026-12-07T${hm}:00+05:30`)

describe('the address and the API path', () => {
  it('asks for the session, the bar, the row and the contract', () => {
    expect(footprintPath({ date: '2026-12-04', barMinutes: 3, step: 0.5, securityId: 58875 })).toBe(
      '/api/Dhan/trades/footprint?barMinutes=3&step=0.5&date=2026-12-04&securityId=58875',
    )
    expect(footprintPath({ date: null, barMinutes: 5, step: 1, securityId: null })).toBe('/api/Dhan/trades/footprint?barMinutes=5&step=1')
  })

  it('reads only the bar sizes and rows the API builds', () => {
    expect([readBarMinutes('1'), readBarMinutes('15'), readBarMinutes('2'), readBarMinutes(null), readBarMinutes('x')]).toEqual([1, 15, 5, 5, 5])
    expect([readStep('0.5'), readStep('0.05'), readStep('2'), readStep('0.001'), readStep('-1'), readStep('500'), readStep(null)]).toEqual([
      0.5, 0.05, 2, null, null, null, null,
    ])
  })

  it('starts each bar size on the row the API picks', () => {
    expect([1, 3, 5, 15].map(defaultStep)).toEqual([0.5, 1, 1, 2])
  })

  it("offers the contract's tick, then the coarser rows", () => {
    expect(stepChoices(0.1)).toEqual([0.1, 0.5, 1, 2, 5])
    expect(stepChoices(0.05)).toEqual([0.05, 0.5, 1, 2, 5])
    expect(stepChoices(null)).toEqual([0.05, 0.5, 1, 2, 5])
    expect(stepChoices(1)).toEqual([1, 2, 5])
    expect([0.1, 0.05, 0.5, 1, 2].map(stepLabel)).toEqual(['0.1', '0.05', '0.5', '1', '2'])
  })
})

describe('laying the bars out', () => {
  it("spans the day's highest row to its lowest", () => {
    const bars = [bar('2026-12-07T03:45:00Z', [level(26012, 1, 1), level(26015, 1, 1)]), bar('2026-12-07T03:50:00Z', [level(26009, 1, 1)])]
    expect(ladderRange(bars)).toEqual({ topPaise: 2601500, bottomPaise: 2600900 })
    expect(ladderRange([])).toBeNull()
  })

  it('marks a gap where recording stopped between two bars', () => {
    const bars = [bar('2026-12-07T03:45:00Z', []), bar('2026-12-07T03:50:00Z', []), bar('2026-12-07T04:05:00Z', [])]
    expect([0, 1, 2].map((i) => gapBefore(bars, i, 5))).toEqual([false, false, true])
    expect(gapBefore(bars, 2, 15)).toBe(false)
  })

  it('fills a cell by its share of the bar, never solid and never for nothing', () => {
    expect(cellOpacity(0, 100)).toBe(0)
    expect(cellOpacity(100, 100)).toBeCloseTo(0.58)
    expect(cellOpacity(25, 100)).toBeCloseTo(0.33)
    expect(cellOpacity(10, 0)).toBe(0)
  })

  it('writes the time and the session in IST', () => {
    expect(istHm('2026-12-07T03:45:00Z')).toBe('09:15')
    expect(istHm('2026-12-07T10:15:00Z')).toBe('15:45')
    expect([sessionLabel('2026-12-07'), sessionLabel('2027-01-01'), sessionLabel('bad')]).toEqual(['Mon 7 Dec 2026', 'Fri 1 Jan 2027', 'bad'])
    expect([percentText(0.413), percentText(0.004), percentText(0.00001), percentText(0.99981), percentText(1), percentText(0), percentText(null)]).toEqual([
      '41%', '0.4%', '0.1%', '99.9%', '100%', '0%', '—',
    ])
  })
})

describe('diagonal imbalances', () => {
  // Rows of ₹1, lowest first: sell × buy.
  const levels = [
    level(26010, 40, 10), // the lowest row: no row below for its buying to outweigh
    level(26011, 10, 130), // 130 bought against 40 sold one row below: 3.25 to 1
    level(26012, 300, 20), // 300 sold against 20 bought one row above: 15 to 1
    level(26013, 5, 100), // 100 bought against 300 sold below: none; its selling against 0 above
    level(26014, 0, 0),
  ]

  it('compares buying with the selling one row below, and selling with the buying one row above', () => {
    const marks = diagonalImbalances(levels, 100)
    expect(marks.get(2601100)).toEqual({ buy: true, sell: false })
    expect(marks.get(2601200)).toEqual({ buy: false, sell: true })
    expect(marks.get(2601300)).toEqual({ buy: false, sell: true })
    expect(marks.has(2601000)).toBe(false)
    expect(marks.has(2601400)).toBe(false)
  })

  it('reads the ratio as at least, and takes another', () => {
    expect(diagonalImbalances([level(26010, 40, 0), level(26011, 0, 120)], 100).get(2601100)).toEqual({ buy: true, sell: false })
    expect(diagonalImbalances([level(26010, 40, 0), level(26011, 0, 119)], 100).has(2601100)).toBe(false)
    expect(diagonalImbalances([level(26010, 40, 0), level(26011, 0, 80)], 100, 2).get(2601100)).toEqual({ buy: true, sell: false })
  })

  it('counts a side against an empty row inside the bar, but not past its edges', () => {
    const marks = diagonalImbalances([level(26010, 0, 0), level(26011, 0, 65), level(26012, 0, 0)], 100)
    expect(marks.get(2601100)).toEqual({ buy: true, sell: false })
    expect(diagonalImbalances([level(26011, 50, 65)], 100).size).toBe(0)
    expect(diagonalImbalances([], 100).size).toBe(0)
  })
})

describe('when to ask again', () => {
  it('every few seconds while the recorder runs', () => {
    expect(footprintPollMs(footprint({ recorder: { recordingNow: true } }), ist('11:00'))).toBe(FOOTPRINT_LIVE_POLL_MS)
  })

  it("every half minute on today's trading day until its last leg ends", () => {
    expect(footprintPollMs(footprint(), ist('08:40'))).toBe(FOOTPRINT_WAIT_POLL_MS)
    expect(footprintPollMs(footprint(), ist('15:48'))).toBe(false)
  })

  it('never for a past day that was picked, a day off or a switched-off recorder', () => {
    expect(footprintPollMs(footprint({ session: '2026-12-04', recorder: { tradingDay: null, legs: null } }), ist('11:00'), '2026-12-04')).toBe(false)
    expect(footprintPollMs(footprint({ recorder: { tradingDay: false, legs: null } }), ist('11:00'))).toBe(false)
    expect(footprintPollMs(footprint({ recorder: { enabled: false } }), ist('11:00'))).toBe(false)
  })

  it('asks again after a request that got no answer, and when the day it opened on is over', () => {
    expect(footprintPollMs(undefined, ist('11:00'))).toBe(FOOTPRINT_WAIT_POLL_MS)
    expect(footprintPollMs(footprint({ session: '2026-12-04', recorder: { tradingDay: null, legs: null } }), ist('08:00'))).toBe(FOOTPRINT_WAIT_POLL_MS)
  })
})

describe('the session it opens on', () => {
  it('stays on a day with bars, and on a trading day the recorder has yet to start', () => {
    expect(fallbackSession(footprint({ bars: [bar('2026-12-07T03:45:00Z', [level(26012, 1, 1)])] }))).toBeNull()
    expect(fallbackSession(footprint())).toBeNull()
  })

  it('moves to the newest session with rows on a day off or with the recorder off', () => {
    expect(fallbackSession(footprint({ session: '2026-12-06', recorder: { tradingDay: false, legs: null } }))).toBe('2026-12-07')
    expect(fallbackSession(footprint({ recorder: { enabled: false } }))).toBe('2026-12-04')
    expect(fallbackSession(footprint({ sessions: [], recorder: { tradingDay: false } }))).toBeNull()
  })
})
