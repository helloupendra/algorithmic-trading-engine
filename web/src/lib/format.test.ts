import { describe, expect, it } from 'vitest'
import { formatTimeOnDay } from './format'

// 12 Dec 2026, 14:00 IST.
const NOW = new Date('2026-12-12T08:30:00Z')

describe('formatTimeOnDay', () => {
  it('shows only the time for a moment earlier today in IST', () => {
    expect(formatTimeOnDay('2026-12-12T05:15:30Z', NOW)).toBe('10:45:30')
  })

  it('names the day for an earlier day, so a run opened on 9 Dec does not read as today', () => {
    expect(formatTimeOnDay('2026-12-09T05:15:30Z', NOW)).toBe('9 Dec 10:45:30')
  })

  it('takes the day in IST, not in UTC: 00:30 IST on 12 Dec is still 11 Dec in UTC', () => {
    expect(formatTimeOnDay('2026-12-11T19:00:00Z', NOW)).toBe('00:30:00')
  })

  it('adds the year for another year', () => {
    expect(formatTimeOnDay('2025-12-30T04:00:00Z', NOW)).toBe('30 Dec 2025 09:30:00')
  })

  it('reads nothing or a bad stamp as a dash', () => {
    expect(formatTimeOnDay(null, NOW)).toBe('—')
    expect(formatTimeOnDay('not a time', NOW)).toBe('—')
  })
})
