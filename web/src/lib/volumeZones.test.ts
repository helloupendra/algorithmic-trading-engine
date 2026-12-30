import { describe, expect, it } from 'vitest'
import { istMinute, istStamp, nearestZones, windowText, zoneFacts, zoneMeaning, type VolumeZone, type VolumeZones } from './volumeZones'

const zone = (label: string, low: number, high: number, strength: number, distance: number): VolumeZone => ({ label, low, high, peak: (low + high) / 2, strength, thickness: high - low, distance, inside: distance === 0 })
// 30 Dec 2026 as the rules read it at 14:45: price near the bottom of the last 360 candles.
const v: VolumeZones = {
  futureSymbol: 'NSE:NIFTY27JANFUT', mode: 'fixed', day: '2026-12-30', timeframeMinutes: 5, candlesAsked: 360, candles: 360, rows: 110, rowSize: 4.87,
  fromUtc: '2026-12-23T05:15:00Z', asOfUtc: '2026-12-30T09:15:00Z', price: 25257, basis: 170, poc: 25471, low: 25205, high: 25741, reason: null,
  zones: [zone('R2', 25453, 25483, 100, 196), zone('R1', 25356, 25380, 91, 99)],
  gaps: [{ low: 25210, high: 25346, distance: 0, inside: true }],
}

describe('zone words', () => {
  it('says what was read and found', () => {
    expect(zoneFacts(v)).toEqual([
      'Read from NIFTY27JANFUT: the last 360 candles of 5 minutes, 23 Dec 10:45 to 30 Dec 14:45.',
      "Price then 25,257. Everything traded between 25,205 and 25,741, most of all at 25,471 (this window's POC).",
      'Read in 110 rows of 4.9 points, so this POC can differ from the one on the chart, which has rows of its own.',
      'Zones above the price: 2. Below: none.',
      'Nearest above: R1 at 25,356–25,380, 99 points away, 91% of the POC.',
    ])
  })

  it('says why a side is empty, and never that price will turn', () => {
    const said = zoneMeaning(v)
    expect(said[0]).toBe('If price rises, the first busy area it meets is 25,356–25,380, 99 points up.')
    expect(said[1]).toMatch(/^No zone below: price is near the bottom of everything that traded/)
    expect(said[2]).toBe('Price is in a thin area now (25,210–25,346): little has traded there.')
    expect(said[3]).toContain('not where price will turn')
    expect(zoneMeaning({ ...v, price: 25500, zones: [zone('R1', 25512, 25536, 94, 12)], gaps: [] })[1]).toBe('No zone below: nothing there holds 45% of what the POC holds.')
  })

  it('knows a price inside a zone, a short history and an empty answer', () => {
    const inside = { ...v, zones: [zone('S1', 25254, 25267, 87, 0)] }
    expect(nearestZones(inside)).toMatchObject({ above: null, below: { label: 'S1' } })
    expect(zoneMeaning(inside)).toContain('Price is inside S1 now: a price area where much has already traded.')
    expect(windowText({ ...v, candles: 214 })).toBe('214 candles of 5 minutes (all there are; 360 asked)')
    expect(windowText({ ...v, mode: 'session', candles: 66 })).toBe('the day alone, 66 candles of 5 minutes')
    expect([zoneFacts({ ...v, price: null }), zoneMeaning({ ...v, price: null })]).toEqual([[], []])
  })

  it('reads instants in IST', () => {
    expect(istStamp('2026-12-30T03:45:00Z')).toBe('30 Dec 09:15')
    expect(istMinute('2026-12-30T05:30:00Z')).toEqual({ day: '2026-12-30', minute: 105 })
  })
})
