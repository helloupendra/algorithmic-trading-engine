import { describe, expect, it } from 'vitest'
import { candles, clock, dayLabel, fixedMinutes, prevLevels, profile, readDay, shortDay, sweeps, volumeText, type VpSession } from './volumeProfile'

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
    // The top row is 130–140, but nothing traded past 139: the VAH stops at the high.
    expect([p.val, p.vah]).toEqual([110, 139])
  })

  it('never puts a level past the high or low that traded', () => {
    // 28 Dec 2026: the January future's high was 25,542 and the row above it ran to 25,550.
    const s = session([
      [0, 25541, 25542, 25541, 25541.5, 900],
      [1, 25533, 25533.5, 25533, 25533, 100],
    ])
    const p = profile(s, 10)!
    expect([p.val, p.pocPrice, p.vah]).toEqual([25540, 25542, 25542])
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
    expect([p.val, p.vah, p.pocPrice]).toEqual([110, 115, 115]) // that minute's high was 115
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
    const prev = profile(day, 10)! // value area 110–139, POC 115
    const today = session([
      [0, 150, 152, 145, 146, 100],
      [1, 146, 147, 138, 140, 100],
      [2, 140, 141, 105, 130, 100],
    ])
    const lines = readDay(today, profile(today, 10)!, prev)
    expect(lines[0]).toBe("Opened at 150.00, above the previous day's value area (110–139).")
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
    expect(fixedMinutes({ a: 70, b: 77 }, 5, 390).m1).toBe(390) // a day that ran to 15:45
  })
})

describe('sweeps', () => {
  // Previous day: high 140, low 100, value area 110–140 (see the profile tests above).
  const lv = { high: 139, low: 100, vah: 140, val: 110 }

  it("marks a candle that went past a level and closed back, and what came after", () => {
    const s = session([
      [0, 120, 121, 115, 116, 10], // inside
      [1, 116, 117, 108, 112, 10], // below VAL 110 and back above: a down sweep, 2 points past
      [2, 112, 125, 111, 124, 10], // the half hour after: up to 130 (20 above the level), never below 108
      [3, 124, 130, 120, 128, 10],
    ])
    const out = sweeps(s, candles(s, 1), lv, 1)
    expect(out).toHaveLength(1)
    expect(out[0]).toMatchObject({ level: 'VAL', dir: 'down', price: 110, k0: 1, kx: 1, start: 1, end: 2, extreme: 108, past: 2, back: 20, further: 0, partial: false })
  })

  it('counts a sweep that closes back on the next candle, as on 15 Dec at VAL', () => {
    const s = session([
      [0, 120, 121, 112, 113, 10],
      [1, 113, 113, 110, 110.5, 10], // down to VAL 110 exactly: not past it
      [2, 109, 118, 108.5, 117, 10], // opens below, 1.5 past, closes back above
      [3, 117, 125, 116, 124, 10],
    ])
    const out = sweeps(s, candles(s, 1), lv, 1)
    expect(out).toHaveLength(1)
    expect(out[0]).toMatchObject({ level: 'VAL', dir: 'down', k0: 2, k1: 2, extreme: 108.5, past: 1.5, back: 15 })

    const two = session([
      [0, 120, 121, 112, 113, 10],
      [1, 113, 113, 107, 108, 10], // closes below VAL...
      [2, 108, 115, 106, 114, 10], // ...and back above on the next candle: one sweep over both, 4 past
    ])
    expect(sweeps(two, candles(two, 1), lv, 1)[0]).toMatchObject({ level: 'VAL', k0: 1, k1: 2, kx: 2, end: 3, extreme: 106, past: 4 })
  })

  it('is not a sweep when price holds beyond for two closes, or came from the far side', () => {
    const hold = session([
      [0, 120, 121, 112, 113, 10],
      [1, 113, 113, 107, 108, 10],
      [2, 108, 109, 105, 106, 10],
      [3, 106, 112, 104, 111, 10], // back above only on the third close: a break that failed later
    ])
    expect(sweeps(hold, candles(hold, 1), lv, 1).filter((w) => w.level === 'VAL')).toEqual([])
    const fromBelow = session([[0, 105, 112, 104, 111, 10]]) // opened below VAL and closed above: a re-entry
    expect(sweeps(fromBelow, candles(fromBelow, 1), lv, 1)).toEqual([])
  })

  it('joins neighbouring candles that sweep the same level, keeping the farthest wick', () => {
    const s = session([
      [0, 135, 142, 134, 138, 10], // up past VAH 140 by 2, and past the high 139 by 3
      [1, 138, 145, 136, 137, 10], // again, farther: 5 past VAH
      [2, 137, 138, 120, 121, 10],
    ])
    const out = sweeps(s, candles(s, 1), lv, 1)
    const vah = out.find((w) => w.level === 'VAH')!
    expect(vah).toMatchObject({ dir: 'up', k0: 0, k1: 1, kx: 1, end: 2, extreme: 145, past: 5, back: 20, further: 0 })
    expect(out.find((w) => w.level === 'PDH')).toMatchObject({ k0: 0, k1: 1, past: 6 })
  })

  it('says when the half hour after it is not over yet', () => {
    const s = session([[0, 115, 116, 109, 113, 10]], false)
    const [w] = sweeps(s, candles(s, 1), lv, 1)
    expect(w).toMatchObject({ level: 'VAL', back: null, further: null, partial: true })
  })

  it("takes the previous day's high and low from its bars, or from the desk when it says", () => {
    expect(prevLevels(day, profile(day, 10)!)).toEqual({ high: 139, low: 100, vah: 139, val: 110 })
    const told = { ...day, dayHigh: 141.5, dayLow: 99 }
    expect(prevLevels(told, profile(told, 10)!)).toMatchObject({ high: 141.5, low: 99 })
  })
})
