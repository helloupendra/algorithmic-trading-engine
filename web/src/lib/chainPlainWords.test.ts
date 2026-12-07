import { describe, expect, it } from 'vitest'
import { plainWords, plainWordsTitle } from './chainPlainWords'
import type { PlainWordsInput } from './chainPlainWords'
import type { StraddleBand } from './chainMetrics'

const band = (over: Partial<StraddleBand> = {}): StraddleBand => ({
  underlying: 'NIFTY',
  date: '2026-12-07',
  expiryDate: '2026-12-08',
  state: 'set',
  reason: null,
  setAtUtc: '2026-12-07T03:59:30Z',
  source: 'dhan',
  spotAtSet: 25721.3,
  spotBasis: 'bar',
  atmStrike: 25700,
  straddle: 239.85,
  sessionsToExpiry: 1,
  expectedMove: 167.86,
  multiple: 1.62,
  upper: 25993.2,
  lower: 25449.4,
  expiryDay: false,
  wideMultiple: null,
  wideUpper: null,
  wideLower: null,
  highSinceSet: 25855.4,
  lowSinceSet: 25690.1,
  barsThroughUtc: '2026-12-07T10:00:00Z',
  breakMultiple: 1.62,
  breakUpper: 25993.2,
  breakLower: 25449.4,
  brokeAboveUtc: null,
  brokeBelowUtc: null,
  ...over,
})

// NIFTY on 7 Dec 2026 at 12:59 IST, the research's worked minute.
const input = (over: Partial<PlainWordsInput> = {}): PlainWordsInput => ({
  underlying: 'NIFTY',
  today: true,
  spot: 25766.1,
  supportStrike: 25700,
  supportOi: 14_300_000,
  resistanceStrike: 26000,
  resistanceOi: 19_400_000,
  move: { points: 189, percent: 0.7335, strike: 25750 },
  expiryDate: '2026-12-08',
  band: band(),
  iv: { now: 16.37, open: 20.94, openUtc: '2026-12-07T03:46:00Z' },
  callOiChange: 8_100_000,
  putOiChange: 12_300_000,
  ...over,
})

describe('plainWords', () => {
  it('says the walls, the straddle, the band, IV and the OI flow, each with the tab that shows it', () => {
    const lines = plainWords(input())

    expect(lines.map((l) => l.view)).toEqual(['levels', 'straddle', 'heatmap', 'vol', 'heatmap'])
    expect(lines[0].text).toBe(
      'NIFTY is at 25,766.10. The most put open interest is at 25,700 (1.43Cr), read as a floor put sellers defend; ' +
        'the most call open interest is at 26,000 (1.94Cr), read as a ceiling.',
    )
    expect(lines[1].text).toBe(
      'The ATM 25,750 straddle costs 189.00: the market prices a move of about ±189 points (0.73%) by the 8 Dec expiry.',
    )
    expect(lines[2].text).toContain("Today's straddle band, set at 09:30, is 25,449–25,993 (±1.62 × E, E = 167.9 points)")
    expect(lines[2].text).toContain('Since 09:30 it has stayed inside (high 25,855.40, low 25,690.10).')
    expect(lines[3].text).toBe(
      'Our ATM IV is 16.4%, down 4.6 points since the session began (20.9% at 09:16): options are pricing in less movement than they were then.',
    )
    expect(lines[4].text).toBe('Since the open, put OI is up 1.23Cr and call OI is up 81.00L: puts are building faster than calls.')
  })

  it('names no trade', () => {
    const text = plainWords(input()).map((l) => l.text).join(' ').toLowerCase()
    for (const word of [' buy', ' sell ', 'should', 'bullish', 'bearish', 'recommend']) expect(text).not.toContain(word)
  })

  it('says "not recorded" for what is missing, and leaves out what is still loading', () => {
    const lines = plainWords(
      input({
        spot: null,
        supportStrike: null,
        resistanceStrike: null,
        move: null,
        band: undefined,
        iv: { now: null, open: null, openUtc: null },
        callOiChange: null,
        putOiChange: null,
      }),
    )

    expect(lines.map((l) => l.view)).toEqual(['levels', 'straddle', 'vol', 'heatmap'])
    expect(lines[0].text).toBe(
      "NIFTY's spot is not recorded. The strike with the most put open interest is not recorded; the strike with the most call open interest is not recorded.",
    )
    expect(lines[1].text).toContain('not recorded')
    expect(lines[2].text).toBe('Our ATM IV is not recorded for this minute.')
    expect(lines[3].text).toBe('The change in open interest since the open is not recorded.')

    expect(plainWords(input({ iv: undefined })).some((l) => l.view === 'vol')).toBe(false)
  })

  it('says why a band is missing, and that it waits for 09:30', () => {
    const missing = plainWords(input({ band: band({ state: 'unavailable', reason: 'The chain was not recorded between 09:25 and 09:30 IST.' }) }))
    expect(missing[2].text).toBe("Today's straddle band is not recorded: The chain was not recorded between 09:25 and 09:30 IST.")

    const early = plainWords(input({ band: band({ state: 'pending' }) }))
    expect(early[2].text).toBe("Today's straddle band is set from the 09:30 IST straddle; it is not 09:30 yet.")
  })

  it('says when the band broke, and on expiry day which band held', () => {
    const broke = plainWords(input({ band: band({ brokeAboveUtc: '2026-12-07T06:12:00Z' }) }))
    expect(broke[2].text).toContain('The index traded above its top at 11:42 IST, breaking the band.')

    const expiry = plainWords(
      input({ band: band({ expiryDay: true, wideMultiple: 1.97, wideUpper: 26051.6, wideLower: 25391.0, brokeBelowUtc: '2026-12-07T08:00:00Z' }) }),
    )
    expect(expiry[2].text).toContain('It is expiry day, when the wider ±1.97 × E band (25,391–26,052) is the one that held.')
    expect(expiry[2].text).toContain('below its bottom at 13:30 IST, breaking the wide band.')
  })

  it('reads IV that barely moved, IV that rose, and OI that unwinds', () => {
    expect(plainWords(input({ iv: { now: 16.42, open: 16.37, openUtc: null } }))[3].text).toBe(
      'Our ATM IV is 16.4%, about where the session began (16.4%).',
    )
    expect(plainWords(input({ iv: { now: 18.1, open: 16.8, openUtc: null } }))[3].text).toContain('up 1.3 points')
    expect(plainWords(input({ callOiChange: -2_100_000, putOiChange: 900_000 }))[4].text).toBe(
      'Since the open, put OI is up 9.00L and call OI is down 21.00L: puts are building while calls unwind.',
    )
    expect(plainWords(input({ callOiChange: 1_000_000, putOiChange: 1_050_000 }))[4].text).toContain('about the same pace')
  })

  it('names a past day by its date', () => {
    expect(plainWords(input({ today: false }))[2].text).toContain("Mon 7 Dec's straddle band")
  })
})

describe('plainWordsTitle', () => {
  it('is today live, and the day and minute in replay', () => {
    expect(plainWordsTitle(true, '2026-12-07', undefined)).toBe('Today in plain words')
    expect(plainWordsTitle(false, '2026-12-04', undefined)).toBe('Fri 4 Dec in plain words')
    expect(plainWordsTitle(false, '2026-12-07', '2026-12-07T07:29:59Z')).toBe('Mon 7 Dec 12:59 in plain words')
  })
})
