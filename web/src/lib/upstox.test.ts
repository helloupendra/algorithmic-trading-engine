import { describe, expect, it } from 'vitest'
import { positionsPnl, upstoxStatusView } from './upstox'
import type { UpstoxPosition, UpstoxProfile, UpstoxStatus } from './upstox'

const profile: UpstoxProfile = {
  userId: '••••34',
  userType: 'individual',
  isActive: true,
  poa: true,
  exchanges: ['NSE', 'NFO'],
  products: ['D', 'I'],
  orderTypes: ['LIMIT'],
}

const ok = (p: Partial<UpstoxProfile> = {}): UpstoxStatus => ({
  ok: true,
  expiresUtc: '2026-12-21T22:00:00Z',
  profile: { ...profile, ...p },
})

describe('upstoxStatusView', () => {
  it('asks for Connect when there is no session', () => {
    expect(upstoxStatusView(undefined, false).label).toBe('Not connected')
  })

  it('says signed in, with F&O, for a working account', () => {
    const view = upstoxStatusView(ok(), true)
    expect(view.tone).toBe('pos')
    expect(view.detail).toContain('F&O enabled')
  })

  it('warns when the account cannot trade options', () => {
    const view = upstoxStatusView(ok({ exchanges: ['NSE'] }), true)
    expect(view.tone).toBe('warn')
    expect(view.detail).toContain('NFO')
  })

  it('tells a refused token from an Upstox outage', () => {
    const refused = upstoxStatusView({ ok: false, authFailure: true, errorCode: 'UDAPI100050', error: 'Press Connect.' }, true)
    const down = upstoxStatusView({ ok: false, authFailure: false, errorCode: null, error: 'not reached' }, true)
    expect(refused.label).toBe('Sign in again')
    expect(down.tone).toBe('neg')
  })

  it('flags an inactive account', () => {
    expect(upstoxStatusView(ok({ isActive: false }), true).label).toBe('Account inactive')
  })
})

describe('positionsPnl', () => {
  const pos = (pnl: number | null): UpstoxPosition => ({
    instrumentToken: 'NSE_FO|1',
    tradingSymbol: 'X',
    exchange: 'NFO',
    product: 'I',
    quantity: 0,
    multiplier: 1,
    averagePrice: null,
    lastPrice: null,
    pnl,
    realised: null,
    unrealised: null,
    dayBuyQuantity: null,
    daySellQuantity: null,
  })

  it('sums what Upstox reported', () => {
    expect(positionsPnl([pos(100), pos(-40.5), pos(null)])).toBe(59.5)
  })

  it('is null with nothing reported', () => {
    expect(positionsPnl([])).toBeNull()
    expect(positionsPnl([pos(null)])).toBeNull()
  })
})
