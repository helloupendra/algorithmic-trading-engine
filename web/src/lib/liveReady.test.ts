import { describe, expect, it } from 'vitest'
import { atmContracts, beforeLive, contractCheck, typedContract, upstoxChip, upstoxListText, upstoxUsageRow } from './liveReady'
import type { ReadyInput, UpstoxContract } from './liveReady'
import type { OptionChain } from './types'
import type { UpstoxOrderReadiness } from './upstox'

const readiness: UpstoxOrderReadiness = {
  enabled: false,
  signedIn: true,
  product: 'I',
  maxLots: 2,
  maxOrdersPerDay: 40,
  placedToday: 0,
  algoNameSet: false,
  instrumentsReadUtc: '2026-12-30T03:55:00Z',
  instrumentCount: 8632,
  testConfirmation: 'x',
}
const open = { isMarketOpen: true, nextMarketOpenUtc: '2026-12-31T03:45:00Z' }
const base: ReadyInput = { readiness, tokenEndsUtc: '2026-12-30T22:00:00Z', session: open, funds: undefined, squareOffIst: '15:10' }
const row = (i: Partial<ReadyInput>, key: string) => beforeLive({ ...base, ...i }).find((r) => r.key === key)!

describe('upstoxChip', () => {
  it('says both halves: connected, and whether orders can go', () => {
    expect(upstoxChip(false, true)).toEqual({ text: 'Upstox connected — orders OFF', tone: 'warn' })
    expect(upstoxChip(true, true)).toEqual({ text: 'Upstox connected — orders ON', tone: 'live' })
    expect(upstoxChip(true, false)).toEqual({ text: 'Upstox not signed in — orders ON', tone: 'warn' })
  })

  it('claims no connection it has not read', () => {
    expect(upstoxChip(false, null).text).toBe('Upstox orders OFF')
  })
})

describe('beforeLive', () => {
  it('shows what is left on 30 Dec: orders off, funds not read', () => {
    expect(beforeLive(base).map((r) => [r.label, r.state, r.tone])).toEqual([
      ['Upstox sign-in', 'Signed in', 'pos'],
      ['Orders to Upstox', 'OFF', 'neg'],
      ['Funds at Upstox', 'Not read yet', 'warn'],
      ['Square-off', '15:10 IST', 'pos'],
    ])
    expect(row({}, 'token').detail).toContain('31 Dec, 03:30 IST')
  })

  it('after the close, a token that ends before the next open is not ready', () => {
    const r = row({ session: { ...open, isMarketOpen: false } }, 'token')
    expect(r).toMatchObject({ state: 'Sign in again', tone: 'warn' })
  })

  it('is never green on something it could not read', () => {
    const rows = beforeLive({ readiness: undefined, tokenEndsUtc: null, session: undefined, funds: { available: null, note: null }, squareOffIst: undefined })
    expect(rows.every((r) => r.tone === 'warn')).toBe(true)
  })

  it('no sign-in, no funds and no square-off are red', () => {
    expect(row({ readiness: { ...readiness, signedIn: false } }, 'token').tone).toBe('neg')
    expect(row({ funds: { available: 0, note: null } }, 'funds').tone).toBe('neg')
    expect(row({ squareOffIst: null }, 'squareoff')).toMatchObject({ state: 'Not set', tone: 'neg' })
  })
})

describe("Upstox's contract list", () => {
  it('names the count and when it was read', () => {
    expect(upstoxListText(readiness)).toBe('8,632 options, read 30 Dec, 09:25')
    expect(upstoxListText({ instrumentsReadUtc: null, instrumentCount: null })).toContain('not read yet today')
    expect(upstoxListText(undefined)).toBe('not known')
  })

  it('does not call the table Upstox never uses "Off" above a list that was read', () => {
    const off = { id: 'instruments', label: 'Instruments', badge: { label: 'Off', tone: 'warn' as const }, summary: 'no symbols imported — its names for contracts cannot be translated' }
    const shown = upstoxUsageRow(off, readiness)
    expect(shown.badge.label).toBe('Not used')
    expect(shown.summary).toContain('8,632 options')
    expect(shown.summary).not.toContain('cannot be translated')
    const other = { ...off, id: 'quotes' }
    expect(upstoxUsageRow(other, readiness)).toBe(other)
  })

  it('says whether orders can go, not "Not offered" above the orders panel', () => {
    const orders = { id: 'orders', label: 'Orders', badge: { label: 'Not offered', tone: 'muted' as const }, summary: 'not offered' }
    expect(upstoxUsageRow(orders, readiness).badge.label).toBe('OFF')
    expect(upstoxUsageRow(orders, { ...readiness, enabled: true }).badge.label).toBe('ON')
    expect(upstoxUsageRow(orders, undefined).badge.label).toBe('Not known')
  })
})

describe('contract check', () => {
  // Upstox's own list on 30 Dec 2026.
  const listed: UpstoxContract = { instrumentKey: 'NSE_FO|44014', tradingSymbol: 'NIFTY 25300 CE 05 JAN 27', underlying: 'NIFTY', expiry: '2027-01-05', strike: 25300, optionType: 'CE', lotSize: 65, tickSize: 0.05 }
  const leg = (symbol: string) => ({ symbol }) as OptionChain['strikes'][number]['call']
  const chain = {
    underlying: 'NIFTY',
    expiryDate: '2027-01-05T00:00:00',
    atTheMoneyStrike: 25300,
    strikes: [
      { strikePrice: 25250, isAtTheMoney: false, call: leg('a'), put: leg('b') },
      { strikePrice: 25300, isAtTheMoney: true, call: leg('NSE:NIFTY2710525300CE'), put: leg('NSE:NIFTY2710525300PE') },
    ],
  } as unknown as OptionChain

  it("takes the desk chain's at-the-money CE and PE", () => {
    expect(atmContracts(chain).map((c) => [c.symbol, c.optionType, c.expiry])).toEqual([
      ['NSE:NIFTY2710525300CE', 'CE', '2027-01-05'],
      ['NSE:NIFTY2710525300PE', 'PE', '2027-01-05'],
    ])
    expect(atmContracts({ ...chain, strikes: [] })).toEqual([])
  })

  it('passes only the very contract asked for', () => {
    const wanted = typedContract('NSE:NIFTY2710525300CE')!
    expect(wanted).toMatchObject({ strike: 25300, optionType: 'CE', expiry: '2027-01-05' })
    expect(contractCheck(wanted, listed)).toMatchObject({ ok: true, text: 'NIFTY 25300 CE 05 JAN 27' })
    expect(contractCheck(wanted, { ...listed, optionType: 'PE' })).toMatchObject({ ok: false })
    expect(contractCheck(wanted, { ...listed, expiry: '2027-01-12' }).text).toContain('expiry differs')
    expect(contractCheck(wanted, null)).toMatchObject({ ok: false, contract: null })
  })

  it('a monthly symbol names no day, and a word names nothing', () => {
    expect(typedContract('NSE:NIFTY27JAN25300CE')?.expiry).toBeNull()
    expect(typedContract('NIFTY')).toBeNull()
  })
})
