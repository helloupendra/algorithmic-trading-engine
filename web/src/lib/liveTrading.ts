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
  /** Exit − entry of a closed position, before charges. */
  grossPnl: number | null
  /** For an open one: the last price, how old it is, and exit − entry as if sold there. */
  lastPrice: number | null
  lastPriceAgeSeconds: number | null
  openPnl: number | null
}

export interface LiveTotals {
  mode: 'SHADOW' | 'LIVE'
  trades: number
  open: number
  netPnl: number
  /** Exit − entry of the closed trades, before charges. */
  grossPnl: number
  charges: number
  /** The open positions at the last price; null when one has no price. */
  openPnl: number | null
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
  /** Null when the API could not read it. */
  killSwitchOn: boolean | null
  killSwitchEffect: string
  rules: LiveRules
}

/** GET /api/LiveTrading/summary: what of the caller's scripts is real money, or shadow, now. */
export interface LiveSummary {
  routes: { userId: number; strategyName: string; mode: RouteMode; lots: number }[]
  held: { runId: number; symbol: string; mode: 'SHADOW' | 'LIVE'; quantity: number }[]
  livePnl: number | null
  liveTrades: number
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

/** A position's result, exit − entry before charges: final once closed, at the last price while open. */
export function positionPnl(p: Pick<LivePosition, 'status' | 'grossPnl' | 'openPnl' | 'lastPriceAgeSeconds'>, maxAgeSeconds: number): { value: number | null; stale: boolean } {
  if (p.status !== 'Open') return { value: p.grossPnl, stale: false }
  return { value: p.openPnl, stale: p.openPnl != null && (p.lastPriceAgeSeconds ?? 0) > maxAgeSeconds }
}

/** The question before a script trades real money, or trades it with other lots; null when the change needs none. */
export function goLiveQuestion(
  script: Pick<LiveScript, 'display' | 'userName' | 'mode' | 'lots'>,
  mode: RouteMode,
  lots: number,
  ordersEnabled: boolean,
): string | null {
  if (mode !== 'Live') return null
  const from = script.mode === 'Live' ? `${script.lots} lot` : script.mode === 'Off' ? 'paper only' : script.mode
  return (
    `${script.mode === 'Live' ? 'Change the lots of a LIVE script?' : 'Go LIVE with real money?'}\n\n` +
    `Script: ${script.display}\nAccount: ${script.userName}\nLots per trade: ${lots} (now: ${from})\n\n` +
    (ordersEnabled
      ? 'From its next trade, real orders go to Upstox. It stays so every day until it is switched back here.'
      : 'Upstox orders are switched off on the server, so every order is refused until they are switched on. After that, real orders go.')
  )
}

/**
 * What a sell button on a paper page does at the broker, for its question. `symbol` null: the whole run is stopped.
 * With no answer from the API it says so: a real sale must never be the surprise.
 */
export function brokerSaleNote(summary: LiveSummary | undefined, runId: number, symbol: string | null, name: (symbol: string) => string): string {
  if (!summary) return 'Whether this run also holds it at Upstox could not be read. If it does, the real position is sold too.'
  const held = summary.held.filter((h) => h.mode === 'LIVE' && h.runId === runId && (symbol == null || h.symbol === symbol))
  if (held.length === 0) return 'Paper only: this run holds nothing of it at Upstox.'
  return `REAL MONEY: ${held.map((h) => `${h.quantity} units of ${name(h.symbol)}`).join(' and ')} at Upstox are sold too, at the bid.`
}

/** How a script trades for an account, for its Start button: paper always, and the broker when it is Live. */
export function startsAs(summary: LiveSummary | undefined, userId: number | null, strategyName: string): RouteMode | null {
  if (!summary) return null
  return summary.routes.find((r) => r.userId === userId && r.strategyName === strategyName)?.mode ?? 'Off'
}

/** The real-money half of a paper page's mark; null when nothing is Live and nothing real is held or was traded today. */
export function realMoney(summary: LiveSummary | undefined): { scripts: number; open: number; pnl: number | null; trades: number } | null {
  if (!summary) return null
  const scripts = summary.routes.filter((r) => r.mode === 'Live').length
  const open = summary.held.filter((h) => h.mode === 'LIVE').length
  return scripts + open + summary.liveTrades === 0 ? null : { scripts, open, pnl: summary.livePnl, trades: summary.liveTrades }
}

/** The question before a connector's sign-in is thrown away. */
export function disconnectQuestion(provider: { key: string; displayName: string }, summary: LiveSummary | undefined): string {
  const real = provider.key === 'upstox' ? realMoney(summary) : null
  const open = real?.open ?? 0
  return (
    `Disconnect ${provider.displayName}?\n\nIts sign-in is thrown away. Whatever the desk takes from it stops until someone connects again.` +
    (provider.key !== 'upstox'
      ? ''
      : open > 0
        ? `\n\nREAL MONEY: ${open} position${open === 1 ? ' is' : 's are'} open at Upstox. Without the sign-in the desk cannot sell ${open === 1 ? 'it' : 'them'}.`
        : `\n\nNo live order can go, and no real position can be sold by the desk, until Upstox is connected again.${summary ? '' : ' Whether one is open could not be read.'}`)
  )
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
