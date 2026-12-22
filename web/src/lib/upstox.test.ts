import { describe, expect, it } from 'vitest'
import { canSendTestOrder, looksLikeToken, positionsPnl, upstoxStatusView, yesNo } from './upstox'
import type { UpstoxOrderReadiness, UpstoxPosition, UpstoxProfile, UpstoxStatus } from './upstox'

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

describe('canSendTestOrder', () => {
  const ready: UpstoxOrderReadiness = {
    enabled: true,
    signedIn: true,
    product: 'I',
    maxLots: 2,
    maxOrdersPerDay: 40,
    placedToday: 0,
    algoNameSet: false,
    instrumentsReadUtc: null,
    instrumentCount: null,
    testConfirmation: 'SEND A REAL ORDER',
  }

  it('needs the words typed exactly', () => {
    expect(canSendTestOrder(ready, 'NSE:NIFTY26D2226000CE', '5', 'SEND A REAL ORDER')).toBe(true)
    expect(canSendTestOrder(ready, 'NSE:NIFTY26D2226000CE', '5', 'send a real order')).toBe(false)
  })

  it('needs orders on, a sign-in, a symbol and a price above zero', () => {
    const words = 'SEND A REAL ORDER'
    expect(canSendTestOrder({ ...ready, enabled: false }, 'X', '5', words)).toBe(false)
    expect(canSendTestOrder({ ...ready, signedIn: false }, 'X', '5', words)).toBe(false)
    expect(canSendTestOrder(ready, ' ', '5', words)).toBe(false)
    expect(canSendTestOrder(ready, 'X', '0', words)).toBe(false)
    expect(canSendTestOrder(ready, 'X', 'abc', words)).toBe(false)
    expect(canSendTestOrder(undefined, 'X', '5', words)).toBe(false)
  })
})

describe('looksLikeToken', () => {
  it('takes a whole token, with or without "Bearer " and spaces around it', () => {
    expect(looksLikeToken('eyJpasted.fixture-token.0001')).toBe(true)
    expect(looksLikeToken('  Bearer eyJpasted.fixture-token.0001\n')).toBe(true)
  })

  it('refuses text that cannot be a token', () => {
    expect(looksLikeToken('')).toBe(false)
    expect(looksLikeToken('short')).toBe(false)
    expect(looksLikeToken('eyJpasted fixture-token.0001')).toBe(false)
    expect(looksLikeToken('eyJpasted.fixture-\ntoken.0001')).toBe(false)
    expect(looksLikeToken('x'.repeat(4097))).toBe(false)
  })
})

describe('yesNo', () => {
  it('says when Upstox did not say', () => {
    expect(yesNo(true)).toBe('Yes')
    expect(yesNo(false)).toBe('No')
    expect(yesNo(null)).toBe('Not given')
  })
})
