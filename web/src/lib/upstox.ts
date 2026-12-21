/**
 * The Upstox connector's own page section: whether the day's sign-in works, and
 * a read-only look at the account (funds, positions, holdings). Nothing here can
 * send an order; the API has no such call for Upstox yet.
 */

export interface UpstoxProfile {
  /** Masked by the API ("••••34"). */
  userId: string
  userType: string
  isActive: boolean
  poa: boolean
  exchanges: string[]
  products: string[]
  orderTypes: string[]
}

export interface UpstoxFailure {
  ok: false
  /** Not signed in, or Upstox no longer accepts the token: Connect again. */
  authFailure: boolean
  errorCode: string | null
  error: string
}

export type UpstoxStatus = { ok: true; expiresUtc: string | null; profile: UpstoxProfile } | UpstoxFailure

export interface UpstoxFunds {
  availableMargin: number | null
  usedMargin: number | null
  payinAmount: number | null
  spanMargin: number | null
  exposureMargin: number | null
  adhocMargin: number | null
  notionalCash: number | null
}

export interface UpstoxPosition {
  instrumentToken: string
  tradingSymbol: string
  exchange: string
  product: string
  quantity: number
  multiplier: number | null
  averagePrice: number | null
  lastPrice: number | null
  pnl: number | null
  realised: number | null
  unrealised: number | null
  dayBuyQuantity: number | null
  daySellQuantity: number | null
}

export interface UpstoxHolding {
  instrumentToken: string
  tradingSymbol: string
  exchange: string
  isin: string
  product: string
  quantity: number
  averagePrice: number | null
  lastPrice: number | null
  closePrice: number | null
  pnl: number | null
}

export type UpstoxAccount =
  | {
      ok: true
      readUtc: string
      profile: UpstoxProfile
      funds: UpstoxFunds | null
      /** Why funds are missing (Upstox serves none 00:00–05:30 IST). */
      fundsNote: string | null
      positions: UpstoxPosition[]
      holdings: UpstoxHolding[]
    }
  | UpstoxFailure

export type UpstoxTone = 'pos' | 'warn' | 'neg' | 'neutral'

export interface UpstoxStatusView {
  tone: UpstoxTone
  label: string
  detail: string
}

/** The one line the panel leads with, and its colour. */
export function upstoxStatusView(status: UpstoxStatus | undefined, connected: boolean): UpstoxStatusView {
  if (!connected) {
    return {
      tone: 'neutral',
      label: 'Not connected',
      detail: 'Press Connect above and sign in on Upstox. The token lasts until 03:30 IST the next morning.',
    }
  }
  if (!status) return { tone: 'neutral', label: 'Checking…', detail: '' }
  if (!status.ok) {
    return status.authFailure
      ? { tone: 'warn', label: 'Sign in again', detail: status.error }
      : { tone: 'neg', label: 'Upstox did not answer', detail: status.error }
  }
  const p = status.profile
  if (!p.isActive) {
    return { tone: 'neg', label: 'Account inactive', detail: `Upstox says account ${p.userId} is not active.` }
  }
  const fo = p.exchanges.includes('NFO')
  return {
    tone: fo ? 'pos' : 'warn',
    label: 'Signed in',
    detail: fo
      ? `Account ${p.userId}, F&O enabled.`
      : `Account ${p.userId}. F&O (NFO) is not among its exchanges, so options cannot be traded from it.`,
  }
}

/** The positions' P&L as Upstox reports it, summed; null when it reported none. */
export function positionsPnl(positions: UpstoxPosition[]): number | null {
  const known = positions.filter((p) => p.pnl != null)
  if (known.length === 0) return null
  return known.reduce((sum, p) => sum + (p.pnl ?? 0), 0)
}

// ---------------------------------------------------------------- Test API

/** The profile in full, as the Test API shows it. The API masks the id and the email. */
export interface UpstoxProfileCard {
  userId: string
  userName: string
  email: string
  broker: string
  userType: string
  isActive: boolean
  poa: boolean
  /** Null when Upstox did not say. */
  ddpi: boolean | null
  exchanges: string[]
  products: string[]
  orderTypes: string[]
}

export interface UpstoxTestStep {
  step: string
  ok: boolean
  detail: string
}

export interface UpstoxTestReport {
  ok: boolean
  steps: UpstoxTestStep[]
  profile: UpstoxProfileCard | null
  expiresUtc: string | null
  milliseconds: number | null
  checkedUtc: string
}

export type UpstoxTokenResult =
  | { ok: true; expiresUtc: string; profile: UpstoxProfileCard }
  | { ok: false; errorCode: string | null; error: string }

/**
 * Whether pasted text can be an access token: the same rule the API applies
 * (a leading "Bearer " is dropped; 20 to 4096 characters; no spaces or line breaks).
 */
export function looksLikeToken(text: string): boolean {
  let t = text.trim()
  if (/^bearer /i.test(t)) t = t.slice(7).trim()
  return t.length >= 20 && t.length <= 4096 && /^[\x21-\x7e]+$/.test(t)
}

/** "Yes" / "No" / "Not given", for the profile's flags. */
export function yesNo(value: boolean | null | undefined): string {
  return value == null ? 'Not given' : value ? 'Yes' : 'No'
}

// ---------------------------------------------------------------- orders

export interface UpstoxOrderReadiness {
  enabled: boolean
  signedIn: boolean
  product: string
  maxLots: number
  maxOrdersPerDay: number
  placedToday: number
  algoNameSet: boolean
  instrumentsReadUtc: string | null
  instrumentCount: number | null
  /** The words a person types to send the test order. */
  testConfirmation: string
}

export interface UpstoxOrder {
  orderId: string
  exchangeOrderId: string
  instrumentToken: string
  tradingSymbol: string
  transactionType: string
  orderType: string
  product: string
  quantity: number
  price: number | null
  averagePrice: number | null
  filledQuantity: number | null
  pendingQuantity: number | null
  status: string
  statusMessage: string
  tag: string
  orderTimestamp: string
  isFinal: boolean
}

export interface UpstoxTrade {
  tradeId: string
  orderId: string
  instrumentToken: string
  tradingSymbol: string
  transactionType: string
  quantity: number
  averagePrice: number | null
  exchangeTimestamp: string
}

export type UpstoxOrderBook = { ok: true; orders: UpstoxOrder[]; trades: UpstoxTrade[] } | UpstoxFailure

export interface UpstoxTestOrderResult {
  ok: boolean
  filled?: boolean
  tag?: string
  finalStatus?: string | null
  error?: string
  steps: string[]
}

/** Whether the test order may be sent: orders on, signed in, a symbol, a price, and the words typed exactly. */
export function canSendTestOrder(
  readiness: UpstoxOrderReadiness | undefined,
  symbol: string,
  price: string,
  confirm: string,
): boolean {
  if (!readiness || !readiness.enabled || !readiness.signedIn) return false
  const value = Number(price)
  return symbol.trim().length > 0 && Number.isFinite(value) && value > 0 && confirm.trim() === readiness.testConfirmation
}
