/**
 * The chart workspace's data: one symbol's one-minute candles over the picked
 * day and the nine calendar days before it, and for an index with a recorded
 * chain, what goes with that day: the near-month future's volume, the chain
 * minute by minute, the straddle band and the day's runs with their fills and
 * signals. Everything is read from endpoints the console already has; the
 * workspace (wsLib, wsApp) draws from what this returns.
 *
 * Times become minutes since the epoch with IST treated as UTC (istMinute),
 * the workspace's clock.
 */
import { api, ApiError } from '../../../lib/api'
import { strategyName } from '../../../lib/strategyNames'
import type { CandleDto, LiveBar, LiveRunSummary, StrategyLiveView } from '../../../lib/types'
import type { StraddleBand } from '../../../lib/chainMetrics'
import type { FlowSession } from '../../../lib/optionFlow'
import type { VpResponse } from '../../../lib/volumeProfile'
import type { WsBars, WsData, WsOrder, WsSignal, WsSymbol } from './wsLib'

const IST_MIN = 330
const DAY_MS = 86_400_000

/** UTC → minutes since the epoch, IST read as UTC. */
export const istMinute = (utc: string) => Math.floor(Date.parse(utc) / 60_000) + IST_MIN
/** The IST calendar day of a moment, yyyy-MM-dd. */
export const istDay = (ms: number) => new Date(ms + IST_MIN * 60_000).toISOString().slice(0, 10)
const addDays = (day: string, n: number) => new Date(Date.parse(day + 'T00:00:00Z') + n * DAY_MS).toISOString().slice(0, 10)
const dayNumber = (day: string) => Math.floor(Date.parse(day + 'T00:00:00Z') / DAY_MS)
/** 15:30 IST of a day, in UTC: the end of the session for "as of" reads. */
const sessionEndUtc = (day: string) => new Date(Date.parse(day + 'T10:00:00Z')).toISOString()
const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
const shortDate = (day: string) => `${Number(day.slice(8, 10))} ${MONTHS[Number(day.slice(5, 7)) - 1]}`

/** The near-month future of an underlying, as a symbol of its own: its bars come from the volume-profile read. */
export const FUTURE_PREFIX = 'FUT:'

/** The indices with a recorded chain, the symbols they chart on, and their runs. */
export const CHAIN_INDICES: Record<string, string> = {
  'NSE:NIFTY50-INDEX': 'NIFTY',
  'NSE:NIFTYBANK-INDEX': 'BANKNIFTY',
  'BSE:SENSEX-INDEX': 'SENSEX',
}

export const PRESET_SYMBOLS: WsSymbol[] = [
  { key: 'NSE:NIFTY50-INDEX', name: 'NIFTY', sub: 'NSE index · chain and runs', group: 'Indices', chain: 'NIFTY' },
  { key: 'NSE:NIFTYBANK-INDEX', name: 'BANKNIFTY', sub: 'NSE index · chain', group: 'Indices', chain: 'BANKNIFTY' },
  { key: 'BSE:SENSEX-INDEX', name: 'SENSEX', sub: 'BSE index · chain', group: 'Indices', chain: 'SENSEX' },
  { key: `${FUTURE_PREFIX}NIFTY`, name: 'NIFTY future', sub: 'Near month, has volume', group: 'Futures', chain: 'NIFTY' },
]

export function symbolInfo(key: string, known: readonly WsSymbol[]): WsSymbol {
  const hit = known.find((s) => s.key === key)
  if (hit) return hit
  const bare = key.replace(/^[A-Z]+:/, '').replace(/-(INDEX|EQ)$/, '')
  return { key, name: bare, sub: key, group: 'Other', chain: null }
}

const emptyBars = (): WsBars => ({ t: [], o: [], h: [], l: [], c: [], v: [] })

/** Minute rows into columns, sorted, one row a minute (a later source wins a minute both have). */
function toBars(rows: Map<number, [number, number, number, number, number]>): WsBars {
  const out = emptyBars()
  for (const t of [...rows.keys()].sort((a, b) => a - b)) {
    const [o, h, l, c, v] = rows.get(t)!
    out.t.push(t); out.o.push(o); out.h.push(h); out.l.push(l); out.c.push(c); out.v.push(v)
  }
  return out
}

/** A read that may be refused or missing: its answer, or the reason it gave none. */
async function maybe<T>(read: () => Promise<T>): Promise<{ data: T | null; why: string | null }> {
  try {
    return { data: await read(), why: null }
  } catch (e) {
    if (e instanceof ApiError && e.status === 403) return { data: null, why: 'admin only' }
    if (e instanceof ApiError && e.status === 404) return { data: null, why: 'nothing recorded' }
    return { data: null, why: e instanceof Error ? e.message : String(e) }
  }
}

export interface WsLoadKey {
  symbol: string
  /** The IST day, yyyy-MM-dd; null for today (live). */
  day: string | null
}

export async function loadWorkspace(key: WsLoadKey, known: readonly WsSymbol[], nowMs = Date.now()): Promise<WsData> {
  const today = istDay(nowMs)
  const anchor = key.day ?? today
  const isToday = anchor === today
  const from = addDays(anchor, -9)
  const sym = { ...symbolInfo(key.symbol, known) }
  const future = key.symbol.startsWith(FUTURE_PREFIX)
  const underlying = future ? key.symbol.slice(FUTURE_PREFIX.length) : (CHAIN_INDICES[key.symbol] ?? null)

  // The near-month future's minutes over the window: the future's own candles, or an index's volume.
  const vpRead = underlying
    ? maybe(() => api.get<VpResponse>(`/api/OptionChain/volume-profile?${new URLSearchParams({ underlying, day: anchor, sessions: '10' })}`))
    : Promise.resolve({ data: null, why: null })

  const rows = new Map<number, [number, number, number, number, number]>()
  let vol: Map<number, number> | null = null
  let volLabel: string | null = null
  let volWhy: string | null = null

  const vp = await vpRead
  if (vp.data && vp.data.sessions.length) {
    const map = new Map<number, number>()
    for (const s of vp.data.sessions) {
      const t0 = dayNumber(s.date) * 1440 + 555
      for (let i = 0; i < s.minutes.length; i++) {
        const t = t0 + s.minutes[i]
        map.set(t, s.volume[i])
        if (future) rows.set(t, [s.open[i], s.high[i], s.low[i], s.close[i], s.volume[i]])
      }
    }
    const last = vp.data.sessions[vp.data.sessions.length - 1]
    volLabel = last.futureSymbol.replace(/^[A-Z]+:/, '')
    if (future) {
      sym.name = volLabel
    } else {
      vol = map
    }
  } else if (underlying) {
    volWhy = `No volume here: an index has none, and the near-month future's minutes did not load (${vp.why ?? 'none recorded'})`
  }

  if (!future) {
    const [stored, live] = await Promise.all([
      api.get<CandleDto[]>(`/api/MarketData/history/local?${new URLSearchParams({ symbol: key.symbol, resolution: '1', fromDate: from, toDate: anchor })}`).catch(() => [] as CandleDto[]),
      isToday
        ? api.get<LiveBar[]>(`/api/LiveData/bars?${new URLSearchParams({ symbol: key.symbol, take: '400' })}`).catch(() => [] as LiveBar[])
        : Promise.resolve([] as LiveBar[]),
    ])
    for (const c of stored) rows.set(istMinute(c.timestampUtc), [c.open, c.high, c.low, c.close, c.volume ?? 0])
    for (const b of live) {
      if (b.resolution && b.resolution !== '1m' && b.resolution !== '1') continue
      const t = istMinute(b.barStartUtc)
      if (istDay(Date.parse(b.barStartUtc)) < from) continue
      rows.set(t, [b.open, b.high, b.low, b.close, b.volumeDelta ?? 0])
    }
  }
  // Only the window, and nothing after the picked day.
  const last = (dayNumber(anchor) + 1) * 1440
  for (const t of [...rows.keys()]) if (t >= last) rows.delete(t)
  const bars = toBars(rows)

  // The chain, the band and the runs belong to the picked day.
  let chain: WsData['chain'] = null
  let chainLabel = ''
  let chainWhy: string | null = underlying ? null : `No option chain is recorded for ${sym.name}`
  let band: StraddleBand | null = null
  let orders: WsOrder[] = []
  let signals: WsSignal[] = []
  let runsWhy: string | null = null

  if (underlying) {
    const asOf: Record<string, string> = isToday ? {} : { asOfUtc: sessionEndUtc(anchor) }
    const toUtc: Record<string, string> = isToday ? {} : { toUtc: sessionEndUtc(anchor) }
    const [volat, trend, bandRead, runs] = await Promise.all([
      maybe(() => api.get<VolatilityAnswer>(`/api/OptionChain/volatility?${new URLSearchParams({ underlying, ...asOf })}`)),
      maybe(() => api.get<TrendAnswer>(`/api/OptionChain/trend?${new URLSearchParams({ underlying, ...toUtc })}`)),
      maybe(() => api.get<StraddleBand>(`/api/OptionChain/band?${new URLSearchParams({ underlying, day: anchor })}`)),
      future
        ? Promise.resolve({ data: null, why: 'runs read the index' })
        : maybe(() => api.get<LiveRunSummary[]>(`/api/Strategy/runs?${new URLSearchParams({ fromDate: anchor, toDate: anchor, underlying, take: '50' })}`)),
    ])
    if (volat.data && volat.data.day.length && volat.data.sessionDate === anchor) {
      chain = chainColumns(volat.data, trend.data && trend.data.sessionDate === anchor ? trend.data : null)
      chainLabel = `${underlying} ${volat.data.expiryDate ? shortDate(volat.data.expiryDate) : ''}`.trim()
    } else {
      chainWhy = volat.why ? `The option chain did not load (${volat.why})` : `No option chain is recorded for ${underlying} on ${shortDate(anchor)}`
    }
    band = bandRead.data && bandRead.data.date === anchor ? bandRead.data : null

    if (future) runsWhy = `runs read the ${underlying} index, not its future; pick ${underlying} to see them.`
    else if (!runs.data) runsWhy = `the runs did not load (${runs.why})`
    else {
      const picked = runs.data.filter((r) => !r.isRecap && (r.trades > 0 || r.openPositions > 0))
      const views = await Promise.all(picked.map((r) => maybe(() => api.get<StrategyLiveView>(`/api/Strategy/runs/${r.runId}/live`))))
      picked.forEach((r, i) => {
        const v = views[i].data
        if (!v) return
        const got = runRows(r, v)
        orders = orders.concat(got.orders)
        signals = signals.concat(got.signals)
      })
    }
  } else {
    runsWhy = 'runs trade the options of NIFTY, BANKNIFTY and SENSEX; pick one of them to see its runs.'
  }

  return {
    symbol: sym,
    bars,
    vol,
    volLabel,
    volWhy,
    chain,
    chainLabel,
    chainWhy,
    band,
    flow: null,
    orders,
    signals,
    runDay: dayNumber(anchor),
    today: isToday,
    runsWhy,
  }
}

interface ChainMinuteAnswer {
  minuteUtc: string
  spotPrice: number
  atmStrike: number | null
  atmIv: number | null
  straddlePrice: number | null
  pcr: number | null
  maxPain: number | null
  callWall: number | null
  putWall: number | null
}
interface VolatilityAnswer {
  underlying: string
  expiryDate: string | null
  sessionDate: string | null
  day: ChainMinuteAnswer[]
}
interface TrendAnswer {
  sessionDate: string | null
  points: { capturedUtc: string; callOpenInterest: number; putOpenInterest: number; putCallRatio: number | null }[]
}

/** The chain minute by minute, as the workspace reads it; OI change is from the session's first capture. */
function chainColumns(v: VolatilityAnswer, trend: TrendAnswer | null) {
  const c = {
    t: [] as number[], spot: [] as number[], atm: [] as (number | null)[], iv: [] as (number | null)[], straddle: [] as (number | null)[],
    pcr: [] as (number | null)[], maxPain: [] as (number | null)[], callWall: [] as (number | null)[], putWall: [] as (number | null)[],
    callOi: [] as (number | null)[], putOi: [] as (number | null)[], callOiChg: [] as (number | null)[], putOiChg: [] as (number | null)[],
  }
  const pts = (trend?.points ?? []).map((p) => ({ t: istMinute(p.capturedUtc), call: p.callOpenInterest, put: p.putOpenInterest })).sort((a, b) => a.t - b.t)
  const base = pts[0] ?? null
  let k = -1
  for (const m of [...v.day].sort((a, b) => Date.parse(a.minuteUtc) - Date.parse(b.minuteUtc))) {
    const t = istMinute(m.minuteUtc)
    while (k + 1 < pts.length && pts[k + 1].t <= t) k++
    const p = k >= 0 && t - pts[k].t <= 10 ? pts[k] : null
    c.t.push(t)
    c.spot.push(m.spotPrice)
    c.atm.push(m.atmStrike)
    c.iv.push(m.atmIv)
    c.straddle.push(m.straddlePrice)
    c.pcr.push(m.pcr)
    c.maxPain.push(m.maxPain)
    c.callWall.push(m.callWall)
    c.putWall.push(m.putWall)
    c.callOi.push(p ? p.call : null)
    c.putOi.push(p ? p.put : null)
    c.callOiChg.push(p && base ? p.call - base.call : null)
    c.putOiChg.push(p && base ? p.put - base.put : null)
  }
  return c
}

const clock = (utc: string) => new Date(Date.parse(utc) + IST_MIN * 60_000).toISOString().slice(11, 19)

/** One run's fills (from its positions) and its entry and exit signals (from its activity). */
export function runRows(r: Pick<LiveRunSummary, 'runId' | 'strategyName' | 'lotSize'>, v: Pick<StrategyLiveView, 'positions' | 'activity'>): { orders: WsOrder[]; signals: WsSignal[] } {
  const code = r.strategyName
  const name = strategyName(code)
  const orders: WsOrder[] = []
  for (const p of v.positions) {
    if (p.side !== 'BUY') continue
    const lotSize = p.lotSize || r.lotSize || 1
    const lots = p.lots || (p.quantity ? Math.round(p.quantity / lotSize) : 0)
    const units = lots * lotSize || p.quantity
    const base = { run: r.runId, strategy: code, strategyName: name, symbol: p.symbol, lots, units }
    orders.push({ ...base, side: 'BUY', price: p.entryPrice, t: istMinute(p.openedUtc), at: clock(p.openedUtc), ltp: p.closedUtc ? null : p.ltp } as WsOrder)
    if (p.closedUtc && p.exitPrice != null) orders.push({ ...base, side: 'SELL', price: p.exitPrice, t: istMinute(p.closedUtc), at: clock(p.closedUtc) } as WsOrder)
  }
  const signals: WsSignal[] = []
  for (const a of v.activity) {
    if (a.type !== 'OPEN_GROUP' && a.type !== 'CLOSE_GROUP') continue
    let meta: Record<string, unknown> = {}
    const raw = a.metadataJson ?? null
    if (a.metadata && typeof a.metadata === 'object') meta = { ...a.metadata }
    else if (raw) {
      try { meta = JSON.parse(raw) as Record<string, unknown> } catch { meta = {} }
    }
    if (typeof meta.reason !== 'string' || !meta.reason) meta.reason = a.text
    signals.push({ run: r.runId, strategy: code, type: a.type, t: istMinute(a.atUtc), at: clock(a.atUtc), meta })
  }
  // Oldest first, as the trades are built.
  orders.sort((x, y) => x.t - y.t || (x.side === 'BUY' ? -1 : 1))
  signals.sort((x, y) => x.t - y.t)
  return { orders, signals }
}

/** The flow read in the chart's own timeframe (1, 5 or 15 minutes): per candle, OI × Δ, Vol × Δ, the walls' OI and the score. */
export async function loadFlow(underlying: string, day: string | null, tf: number) {
  const params = new URLSearchParams({ underlying, tf: String(tf) })
  if (day) params.set('day', day)
  const f = await api.get<FlowSession>(`/api/OptionChain/flow?${params}`)
  const byT = new Map<number, { oiDelta: number | null; volumeDelta: number | null; callWallOi: number | null; putWallOi: number | null; ce: number; pe: number }>()
  for (const c of f.candles) {
    byT.set(istMinute(c.startUtc), { oiDelta: c.oiDelta, volumeDelta: c.volumeDelta, callWallOi: c.callWallOi, putWallOi: c.putWallOi, ce: c.call.length, pe: c.put.length })
  }
  return { tf, day: dayNumber(f.sessionDate), byT }
}
