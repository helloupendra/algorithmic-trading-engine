/**
 * What stands between the desk and a real order at Upstox, in words: the chip
 * on Trade → Live, the checklist at the top of Today, the square-off line on
 * Risk and the line about Upstox's contract list. Nothing here sends or
 * changes anything; unknown is said as unknown, never as ready.
 */

import { formatInr, formatNumber } from './format'
import { parseOptionSymbol } from './symbols'
import type { OptionChain } from './types'
import type { UsageRow } from './usage'
import type { UpstoxOrderReadiness } from './upstox'

const IST_WHEN = new Intl.DateTimeFormat('en-IN', { timeZone: 'Asia/Kolkata', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })

/** "30 Dec, 09:25". */
export const shortWhen = (iso: string) => IST_WHEN.format(new Date(iso))

export type ReadyTone = 'pos' | 'warn' | 'neg'

/** "Upstox connected — orders OFF": both halves, because either alone stops a real order. `signedIn` null: not read. */
export function upstoxChip(ordersEnabled: boolean, signedIn: boolean | null): { text: string; tone: 'live' | 'warn' } {
  const link = signedIn == null ? 'Upstox' : signedIn ? 'Upstox connected' : 'Upstox not signed in'
  return {
    text: signedIn == null ? `Upstox orders ${ordersEnabled ? 'ON' : 'OFF'}` : `${link} — orders ${ordersEnabled ? 'ON' : 'OFF'}`,
    tone: ordersEnabled && signedIn !== false ? 'live' : 'warn',
  }
}

export interface ReadyRow {
  key: 'token' | 'orders' | 'funds' | 'squareoff'
  label: string
  /** The state in a word or two: "ON", "Not read yet". */
  state: string
  detail: string
  tone: ReadyTone
}

/** Funds as the Upstox account answered them; undefined: nobody has asked yet, so nothing is claimed. */
export interface ReadFunds {
  available: number | null
  note: string | null
}

export interface ReadyInput {
  readiness: UpstoxOrderReadiness | undefined
  /** When today's Upstox token ends, if the connector said. */
  tokenEndsUtc: string | null
  session: { isMarketOpen: boolean; nextMarketOpenUtc: string } | undefined
  funds: ReadFunds | undefined
  /** "15:10"; null: the server says none is set; undefined: not read. */
  squareOffIst: string | null | undefined
}

/** The checklist, in the order it is worked through in the morning. */
export function beforeLive(i: ReadyInput): ReadyRow[] {
  return [tokenRow(i), ordersRow(i.readiness), fundsRow(i.funds), squareOffRow(i.squareOffIst)]
}

function tokenRow({ readiness, tokenEndsUtc, session }: ReadyInput): ReadyRow {
  const row = { key: 'token' as const, label: 'Upstox sign-in' }
  if (!readiness) return { ...row, state: 'Not known', detail: 'It could not be read yet.', tone: 'warn' }
  if (!readiness.signedIn) return { ...row, state: 'Not signed in', detail: 'Sign in on Connectors → Upstox.', tone: 'neg' }
  if (!tokenEndsUtc) return { ...row, state: 'Signed in', detail: 'Every Upstox sign-in ends at 03:30 IST.', tone: 'pos' }
  const ends = `Token ends ${shortWhen(tokenEndsUtc)} IST`
  // Between sessions "signed in" says nothing about the next one: every token ends at 03:30.
  if (session && !session.isMarketOpen && Date.parse(tokenEndsUtc) <= Date.parse(session.nextMarketOpenUtc))
    return { ...row, state: 'Sign in again', detail: `${ends}, before the market next opens (${shortWhen(session.nextMarketOpenUtc)}).`, tone: 'warn' }
  return { ...row, state: 'Signed in', detail: `${ends}. Sign in again each trading morning.`, tone: 'pos' }
}

function ordersRow(readiness: UpstoxOrderReadiness | undefined): ReadyRow {
  const row = { key: 'orders' as const, label: 'Orders to Upstox' }
  if (!readiness) return { ...row, state: 'Not known', detail: 'It could not be read yet.', tone: 'warn' }
  return readiness.enabled
    ? { ...row, state: 'ON', detail: 'Real orders can go, from scripts set to Live.', tone: 'pos' }
    : { ...row, state: 'OFF', detail: 'No real order can go. It is switched on on the server.', tone: 'neg' }
}

function fundsRow(funds: ReadFunds | undefined): ReadyRow {
  const row = { key: 'funds' as const, label: 'Funds at Upstox' }
  if (!funds) return { ...row, state: 'Not read yet', detail: 'Read when you ask: Upstox is called only then.', tone: 'warn' }
  if (funds.available == null) return { ...row, state: 'Not known', detail: funds.note ?? 'Upstox sent no funds.', tone: 'warn' }
  return { ...row, state: formatInr(funds.available), detail: 'Available margin. One lot costs its price × the lot size.', tone: funds.available > 0 ? 'pos' : 'neg' }
}

function squareOffRow(time: string | null | undefined): ReadyRow {
  const row = { key: 'squareoff' as const, label: 'Square-off' }
  if (time === undefined) return { ...row, state: 'Not known', detail: 'It could not be read yet.', tone: 'warn' }
  return time
    ? { ...row, state: `${time} IST`, detail: 'Every script position at Upstox is closed then.', tone: 'pos' }
    : { ...row, state: 'Not set', detail: 'Nothing would close a position before the market does.', tone: 'neg' }
}

/** "8,632 options, read 30 Dec, 09:25". */
export function upstoxListText(r: Pick<UpstoxOrderReadiness, 'instrumentsReadUtc' | 'instrumentCount'> | undefined): string {
  if (!r) return 'not known'
  return r.instrumentsReadUtc ? `${formatNumber(r.instrumentCount)} options, read ${shortWhen(r.instrumentsReadUtc)}` : 'not read yet today (it is read when first needed)'
}

/**
 * The "Instruments" row of what we take from Upstox. The server counts the
 * symbol table that price vendors fill, which Upstox does not use, and so said
 * "Off — its names for contracts cannot be translated" above a list of 8,632
 * contracts read that morning (30 Dec 2026). Orders use that list.
 *
 * Its "Orders" row said "Not offered" above the orders panel: true of the
 * provider bindings, which route nothing here, and false to the owner.
 */
export function upstoxUsageRow(row: UsageRow, readiness: UpstoxOrderReadiness | undefined): UsageRow {
  if (row.id === 'orders') {
    return {
      ...row,
      badge: !readiness ? { label: 'Not known', tone: 'warn' } : readiness.enabled ? { label: 'ON', tone: 'pos' } : { label: 'OFF', tone: 'warn' },
      summary: 'Only from Trade → Live, script by script, and the test order on this page.',
    }
  }
  if (row.id !== 'instruments' || row.badge.label !== 'Off') return row
  return {
    ...row,
    label: 'Contract names for prices',
    badge: { label: 'Not used', tone: 'muted' },
    summary: `Only price vendors need this table. Orders use Upstox's own contract list: ${upstoxListText(readiness)}.`,
  }
}

// ------------------------------------------------------------ one contract, checked

/** GET /api/Upstox/instruments/resolve: the contract an order for a desk symbol would name. */
export interface UpstoxContract {
  instrumentKey: string
  tradingSymbol: string
  underlying: string
  /** "2027-01-05". */
  expiry: string
  strike: number
  optionType: string
  lotSize: number
  tickSize: number
}

export interface ContractWanted {
  symbol: string
  underlying: string
  strike: number
  optionType: string
  /** The exact expiry when the desk knows it (yyyy-MM-dd); null for a monthly symbol typed by hand. */
  expiry: string | null
}

/** The desk's own at-the-money CE and PE: the contracts a script would buy now. */
export function atmContracts(chain: OptionChain): ContractWanted[] {
  const strike = chain.strikes.find((s) => s.isAtTheMoney) ?? chain.strikes.find((s) => s.strikePrice === chain.atTheMoneyStrike)
  if (!strike) return []
  const of = (symbol: string | undefined, optionType: string): ContractWanted[] =>
    symbol ? [{ symbol, underlying: chain.underlying, strike: strike.strikePrice, optionType, expiry: chain.expiryDate.slice(0, 10) }] : []
  return [...of(strike.call?.symbol, 'CE'), ...of(strike.put?.symbol, 'PE')]
}

/** What a symbol typed by hand asks for, or null when it is not an option symbol. */
export function typedContract(symbol: string): ContractWanted | null {
  const p = parseOptionSymbol(symbol)
  if (!p) return null
  const two = (n: number) => String(n).padStart(2, '0')
  const expiry = p.expiry ? `${p.expiry.getFullYear()}-${two(p.expiry.getMonth() + 1)}-${two(p.expiry.getDate())}` : null
  return { symbol: symbol.trim(), underlying: p.underlying, strike: p.strike, optionType: p.optionType, expiry }
}

export interface ContractCheck {
  symbol: string
  ok: boolean
  /** "NIFTY 25300 CE 05 JAN 27", or what is wrong. */
  text: string
  contract: UpstoxContract | null
}

/** Whether the contract Upstox lists is the one asked for: found, and the same index, strike, side and expiry. */
export function contractCheck(wanted: ContractWanted, found: UpstoxContract | null): ContractCheck {
  if (!found) return { symbol: wanted.symbol, ok: false, text: 'Upstox lists no such contract today.', contract: null }
  const wrong = [
    found.underlying !== wanted.underlying && 'index',
    Number(found.strike) !== wanted.strike && 'strike',
    found.optionType !== wanted.optionType && 'CE/PE',
    wanted.expiry != null && found.expiry.slice(0, 10) !== wanted.expiry && 'expiry',
  ].filter(Boolean)
  return wrong.length > 0
    ? { symbol: wanted.symbol, ok: false, text: `Upstox answered another contract (${found.tradingSymbol}): the ${wrong.join(', ')} differs.`, contract: found }
    : { symbol: wanted.symbol, ok: true, text: found.tradingSymbol, contract: found }
}
