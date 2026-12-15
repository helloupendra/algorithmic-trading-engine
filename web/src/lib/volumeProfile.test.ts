import { describe, expect, it } from 'vitest'
import { candles, clock, dayLabel, fixedMinutes, profile, readDay, shortDay, volumeText, type VpSession } from './volumeProfile'

function session(bars: [minute: number, o: number, h: number, l: number, c: number, v: number][], complete = true): VpSession {
  return {
    date: '2026-12-14',
    futureSymbol: 'NSE:NIFTY26DECFUT',
    complete,
    basis: 70,
    lastBarUtc: null,
    minutes: bars.map((b) => b[0]),
    open: bars.map((b) => b[1]),
    high: bars.map((b) => b[2]),
    low: bars.map((b) => b[3]),
    close: bars.map((b) => b[4]),
    volume: bars.map((b) => b[5]),
  }
}

// Rows of 10: the first bar's 200 split over rows 100 and 110, the second's 300 all in 110,
// the third's 100 split over 120 and 130. Rows: 100→100, 110→400, 120→50, 130→50; total 600.
const day = session([
  [0, 105, 119, 100, 118, 200],
  [1, 112, 115, 110, 114, 300],
  [2, 125, 139, 120, 138, 100],
])

describe('profile', () => {
  it('spreads each bar over the rows it touches and finds the POC', () => {
    const p = profile(day, 10)!
    expect(p.total).toBe(600)
    expect([...p.rows.entries()].sort((a, b) => a[0] - b[0])).toEqual([
      [10, 100],
      [11, 400],
      [12, 50],
      [13, 50],
    ])
    expect(p.pocPrice).toBe(115)
  })

  it('grows the value area by the fuller pair of rows, upward on a tie, to 70%', () => {
    // From 400: above 50+50 = 100, below 100 — a tie goes up; 500 of 600 is past 70%.
    const p = profile(day, 10)!
    expect([p.val, p.vah]).toEqual([110, 140])
  })

  it('goes down when the rows below hold more', () => {
    const thin = session([
      [0, 105, 119, 100, 118, 200],
      [1, 112, 115, 110, 114, 300],
      [2, 125, 139, 120, 138, 80],
    ])
    // The POC's 400 is short of 70% of 580; above 40+40 = 80, below 100, so it takes the 100 row.
    const p = profile(thin, 10)!
    expect([p.val, p.vah]).toEqual([100, 120])
  })

  it('reads only the minutes of a fixed range, and nothing at all is no profile', () => {
    const p = profile(day, 10, 1, 2)!
    expect(p.total).toBe(300)
    expect([p.val, p.vah, p.pocPrice]).toEqual([110, 120, 115])
    expect(profile(day, 10, 5, 9)).toBeNull()
  })
})

describe('candles', () => {
  it('rolls minutes into candles of the timeframe', () => {
    const s = session([
      [0, 10, 12, 9, 11, 1],
      [1, 11, 15, 10, 14, 2],
      [2, 14, 14, 8, 9, 3],
      [5, 9, 10, 7, 8, 4],
      [6, 8, 20, 8, 19, 5],
    ])
    expect(candles(s, 5)).toEqual([
      { k: 0, m0: 0, o: 10, h: 15, l: 8, c: 9, v: 6 },
      { k: 1, m0: 5, o: 9, h: 20, l: 7, c: 19, v: 9 },
    ])
  })
})

describe('readDay', () => {
  it('says where the day opened against yesterday, when it came back, and whether it reached the far edge', () => {
    const prev = profile(day, 10)! // value area 110–140, POC 115
    const today = session([
      [0, 150, 152, 145, 146, 100],
      [1, 146, 147, 138, 140, 100],
      [2, 140, 141, 105, 130, 100],
    ])
    const lines = readDay(today, profile(today, 10)!, prev)
    expect(lines[0]).toBe("Opened at 150.00, above the previous day's value area (110–140).")
    expect(lines[1]).toBe("Came back into the previous day's value area at 09:16.")
    expect(lines[2]).toBe('Then reached the far edge (previous VAL 110) at 09:17.')
    expect(lines[lines.length - 1]).toMatch(/^Closed at 130\.00, (inside|above|below) the day's value area\.$/)
  })

  it('names the time instead of the close while the day is on', () => {
    const live = session([[0, 100, 101, 99, 100.5, 10]], false)
    expect(readDay(live, profile(live, 10)!, null)).toEqual(["Now (09:15) 100.50, inside the day's value area."])
  })
})

describe('words', () => {
  it('writes volumes and clocks the desk way', () => {
    expect(volumeText(1_849_315)).toBe('18.5 L')
    expect(volumeText(45_700)).toBe('45.7K')
    expect(clock(0)).toBe('09:15')
    expect(clock(374)).toBe('15:29')
  })
  it('names days and turns a dragged range into minutes, either way round', () => {
    expect(dayLabel('2026-12-14')).toBe('Mon 14 Dec')
    expect(shortDay('2026-12-14')).toBe('14 Dec')
    expect(fixedMinutes({ a: 7, b: 3 }, 5)).toEqual({ a: 3, b: 7, m0: 15, m1: 40 })
    expect(fixedMinutes({ a: 20, b: 24 }, 15).m1).toBe(375)
  })
})
