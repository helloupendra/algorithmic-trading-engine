/**
 * Trade → Live: the owner's switch from paper to the broker (Upstox part 3,
 * the design of 22 Dec 2026). Each script is Off (paper only), Shadow (worked
 * and logged, nothing sent) or Live (real orders at Upstox). The page reads
 * GET /api/LiveTrading/overview and tails GET /api/LiveTrading/log.
 */

export type RouteMode = 'Off' | 'Shadow' | 'Live'

export const ROUTE_MODES: RouteMode[] = ['Off', 'Shadow', 'Live']

export interface LiveScript {
  userId: number
  userName: string
  strategyName: string
  display: string
  mode: RouteMode
  lots: number
  haltReason: string | null
  haltedUtc: string | null
  runsToday: number[]
  updatedUtc: string | null
  updatedBy: string | null
}

export interface LivePosition {
  id: number
  mode: 'SHADOW' | 'LIVE'
  tradingDay: string
  userId: number
  runId: number
  strategyName: string
  display: string
  symbol: string
  lotSize: number
  quantity: number
  boughtQuantity: number
  soldQuantity: number
  entryPrice: number
  exitPrice: number | null
  paperEntryPrice: number | null
  paperExitPrice: number | null
  status: 'Open' | 'Closed'
  exitReason: string | null
  netPnl: number | null
  charges: number | null
  openedUtc: string
  closedUtc: string | null
  /** The SL order resting at the broker for it (in shadow, the one that would); null when there is none. */
  slTrigger: number | null
  slQuantity: number | null
}

export interface LiveTotals {
  mode: 'SHADOW' | 'LIVE'
  trades: number
  open: number
  netPnl: number
}

export interface LiveRules {
  price: string
  fillWaitSeconds: number
  attempts: number
  squareOffIst: string
  maxQuoteAgeSeconds: number
  reconcileMinutes: number
  product: string
  /** How far under the entry the SL order at the broker is, in percent; null when it is switched off. */
  slPercent: number | null
}

export interface LiveOverview {
  today: string
  scripts: LiveScript[]
  positions: LivePosition[]
  totals: LiveTotals[]
  ordersEnabled: boolean
  brokerNotReady: string | null
  killSwitchOn: boolean
  killSwitchEffect: string
  rules: LiveRules
}

export interface LiveEvent {
  id: number
  atUtc: string
  mode: string
  kind: string
  severity: 'info' | 'warn' | 'error'
  userId: number | null
  runId: number | null
  strategyName: string
  display: string
  symbol: string | null
  side: string | null
  lots: number | null
  quantity: number | null
  price: number | null
  bid: number | null
  ask: number | null
  ltp: number | null
  indexPrice: number | null
  attempt: number | null
  orderId: string | null
  tag: string | null
  positionId: number | null
  pnl: number | null
  message: string
  dataJson: string | null
}

export interface LiveLogAnswer {
  day: string
  lines: LiveEvent[]
  limit: number
}

export interface LogFilter {
  day: string
  strategy: string | null
  mode: 'SHADOW' | 'LIVE' | null
}

/** The log's query string; afterId asks only for the lines written since. */
export function logPath(filter: LogFilter, afterId?: number | null): string {
  const q = new URLSearchParams({ day: filter.day })
  if (filter.strategy) q.set('strategy', filter.strategy)
  if (filter.mode) q.set('mode', filter.mode)
  if (afterId != null && afterId > 0) q.set('afterId', String(afterId))
  return `/api/LiveTrading/log?${q.toString()}`
}

export function downloadPath(day: string, format: 'csv' | 'json'): string {
  return `/api/LiveTrading/log/download?${new URLSearchParams({ day, format }).toString()}`
}

/** Adds the lines a tail brought, in id order, without repeats; the newest `cap` are kept. */
export function mergeEvents(current: LiveEvent[], incoming: LiveEvent[], cap = 5000): LiveEvent[] {
  if (incoming.length === 0) return current
  const seen = new Set(current.map((e) => e.id))
  const merged = current.concat(incoming.filter((e) => !seen.has(e.id)))
  merged.sort((a, b) => a.id - b.id)
  return merged.length > cap ? merged.slice(merged.length - cap) : merged
}

export function lastId(events: LiveEvent[]): number | null {
  return events.length === 0 ? null : events[events.length - 1].id
}

/** The contract a script must finish selling before it takes a new entry, or null: an open position whose exit was asked for. */
export function exitOwed(s: Pick<LiveScript, 'userId' | 'strategyName'>, positions: LivePosition[]): LivePosition | null {
  return positions.find((p) => p.status === 'Open' && p.exitReason != null && p.userId === s.userId && p.strategyName === s.strategyName) ?? null
}

/** What an open position's SL order at the broker says beside its status; null when no SL order is wanted. */
export function slNote(p: Pick<LivePosition, 'status' | 'mode' | 'slTrigger' | 'exitReason'>, slPercent: number | null): { text: string; missing: boolean } | null {
  if (p.status !== 'Open') return null
  const where = p.mode === 'LIVE' ? 'at Upstox' : 'would be at Upstox'
  if (p.slTrigger != null) return { text: `SL ₹${p.slTrigger.toFixed(2)} ${where}`, missing: false }
  return slPercent == null || p.exitReason != null ? null : { text: `no SL ${where}`, missing: true }
}

/** A line the owner must read: anything not plain info, and every miss, refusal, error and mismatch. */
export function isProblem(e: LiveEvent): boolean {
  return e.severity !== 'info' || ['Problem', 'Reject', 'Error', 'Miss', 'Reconcile'].includes(e.kind)
}

export function eventTone(e: LiveEvent): 'neg' | 'warn' | 'pos' | null {
  if (e.severity === 'error') return 'neg'
  if (e.severity === 'warn') return 'warn'
  if (e.kind === 'Fill') return 'pos'
  if (e.kind === 'TradeClosed' && e.pnl != null) return e.pnl >= 0 ? 'pos' : 'neg'
  return null
}

const KIND_LABELS: Record<string, string> = {
  OrderSent: 'Order sent',
  TradeClosed: 'Trade closed',
  OwnerAction: 'Owner',
  DayEnd: 'Day end',
  SL: 'SL order',
}

export function kindLabel(kind: string): string {
  return KIND_LABELS[kind] ?? kind
}

export function modeTone(mode: string): 'live' | 'brand' | null {
  if (mode === 'Live' || mode === 'LIVE') return 'live'
  if (mode === 'Shadow' || mode === 'SHADOW') return 'brand'
  return null
}

/** What a switch will do, said before it is saved. */
export function switchText(script: Pick<LiveScript, 'display' | 'userName' | 'mode' | 'lots'>, mode: RouteMode, lots: number, ordersEnabled: boolean): string {
  const who = `${script.display} of ${script.userName}`
  if (mode === 'Off') {
    return script.mode === 'Off'
      ? `${who} trades on paper only.`
      : `${who} goes back to paper only. A position it holds at the broker is still closed by its exit.`
  }
  if (mode === 'Shadow') {
    return `${who}: each paper trade is worked as ${lots} lot and logged as SHADOW. Nothing is sent to Upstox.`
  }
  return ordersEnabled
    ? `${who} goes LIVE: ${lots} lot per trade, real orders at Upstox, at the touch with 3 tries of 10 s.`
    : `${who} goes LIVE, but Upstox orders are switched off on the server: every order is refused and logged until they are switched on.`
}

/** Whether the form differs from what is saved. */
export function changed(script: Pick<LiveScript, 'mode' | 'lots'>, mode: RouteMode, lots: number): boolean {
  return script.mode !== mode || (mode !== 'Off' && script.lots !== lots)
}

/** Lots typed in the box: a whole number of 1 or more, else null. */
export function parseLots(text: string): number | null {
  const t = text.trim()
  if (!/^\d+$/.test(t)) return null
  const n = Number(t)
  return Number.isSafeInteger(n) && n >= 1 ? n : null
}

/** Live and shadow results apart, the live first; a mode with nothing today is left out. */
export function orderTotals(totals: LiveTotals[]): LiveTotals[] {
  return [...totals].sort((a, b) => (a.mode === b.mode ? 0 : a.mode === 'LIVE' ? -1 : 1))
}

/** Entry against paper, per unit: positive is worse than paper (bought dearer). */
export function entrySlip(p: Pick<LivePosition, 'entryPrice' | 'paperEntryPrice'>): number | null {
  return p.paperEntryPrice == null ? null : Math.round((p.entryPrice - p.paperEntryPrice) * 100) / 100
}

export const IST_TIME = (iso: string) =>
  new Date(iso).toLocaleTimeString('en-IN', { timeZone: 'Asia/Kolkata', hour12: false })
