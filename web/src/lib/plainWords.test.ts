import { describe, expect, it } from 'vitest'
import { waitedText } from './format'
import { feedChip, settingsInWords, sourceInWords, withoutServerNames } from './plainWords'
import type { IngestorStatus } from './types'

describe('plain words', () => {
  it('names a setting as a person would', () => {
    expect(settingsInWords(['DHAN_PIN', 'DHAN_TOTP_SECRET'])).toBe('PIN and TOTP secret')
    expect(settingsInWords(['ANGEL_API_KEY', 'ANGEL_CLIENT_CODE', 'ANGEL_PIN'])).toBe('API key, client code and PIN')
    expect(settingsInWords([])).toBe('')
  })

  it('takes server names out of a sentence and leaves the rest', () => {
    expect(withoutServerNames('Upstox orders are switched off (UPSTOX_ORDERS_ENABLED).')).toBe('Upstox orders are switched off.')
    expect(withoutServerNames("Saved (from the server's .env). F&O (NFO) is on.")).toBe('Saved (on the server). F&O (NFO) is on.')
  })

  it('calls a feed by its name, and a long-silent one stopped, not stale', () => {
    expect(sourceInWords('python-truedata-recap')).toBe('TrueData replay')
    expect(sourceInWords('python-live-ingestor')).toBe('FYERS')
    const row = { sourceName: 'python-truedata-recap', status: 'Disconnected', isHealthy: false, lastHeartbeatUtc: '2026-09-14T09:00:55Z', lastError: null } as unknown as IngestorStatus
    const chip = feedChip(row, Date.parse('2026-12-30T08:00:00Z'))
    expect(chip.view.tone).toBe('neutral')
    expect(chip.view.label).toMatch(/^Stopped · last seen 14 Sep/)
    expect(feedChip({ ...row, isHealthy: true, status: 'Running' }, 0).view.label).toBe('Working')
  })

  it('a wait that ran out says since when', () => {
    expect(waitedText('2026-12-30T08:35:10Z')).toBe('Not available — last checked 14:05 IST, still trying')
  })
})
