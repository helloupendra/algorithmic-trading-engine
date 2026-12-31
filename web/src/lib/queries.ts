/**
 * TanStack Query hooks for every backend domain the UI shows.
 *
 * Conventions:
 *  - one exported hook per endpoint, named use<Thing>;
 *  - query keys are arrays rooted in a domain word, so invalidation can target
 *    a whole domain (`queryClient.invalidateQueries({ queryKey: ['watchlist'] })`);
 *  - polling intervals live here, not in components — a screen should not need
 *    to know how fresh "fresh" is.
 *
 * The market data in the DB is whatever the ingestor last saved; when the
 *  market is closed these queries simply keep returning the stored snapshot.
 */

import { keepPreviousData, replaceEqualDeep, useInfiniteQuery, useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import type { FlowSession, FlowTimeframe } from './optionFlow'
import type { VpResponse } from './volumeProfile'
import type { VolumeZones, ZoneMode } from './volumeZones'
import type { LiveOverview, LiveSummary } from './liveTrading'
import { atmContracts, contractCheck } from './liveReady'
import type { ContractCheck, ContractWanted, UpstoxContract } from './liveReady'
import type { InfiniteData, UseQueryResult } from '@tanstack/react-query'
import { useEffect, useMemo, useRef, useState } from 'react'
import { ApiError, api } from './api'
import { useViewOnly } from './auth'
import { answerAsOf, keepPageStamps, keepSentStamp, stampSent } from './asOf'
import { sessionPollMs } from './marketHours'
import { livePoll, useLiveAllState, useLiveConnection, useLivePrices } from './live'
import type { LiveConnection } from './live'
import {
  chainPositionsWithTicks,
  exposureLegSymbols,
  exposureWithTicks,
  pulseBehind,
  pulseWithTicks,
  runLegs,
  runLegSymbols,
  runViewSymbols,
  runViewWithTicks,
  runWithTicks,
  runsWithTicks,
  watchlistBehind,
  watchlistWithTicks,
} from './liveMarks'
import type { ListAsOf, RunLegs } from './liveMarks'
import { polledDown } from './queryState'
import type { Bar as StoryBar } from './runStory'
import { ordersQuery } from './orders'
import type { OrdersFilter } from './orders'
import { manualInstrumentQuery } from './ticket'
import {
  REPLAY_LOG_LINES,
  REPLAY_POLL_ACTIVE_MS,
  REPLAY_POLL_IDLE_MS,
  readReplayDays,
  readReplayLogs,
  readReplayQueue,
  readReplaySession,
  readReplayStatus,
  replayPollMs,
} from './replay'
import type { ReplayQueueBody, ReplayStartBody, ReplayStatus } from './replay'
import {
  AI_TRADER_LESSONS_POLL_MS,
  AI_TRADER_POLL_MS,
  AI_TRADER_SCOREBOARD_POLL_MS,
  aiTraderDecisionsQuery,
  aiTraderPositionsQuery,
  readAiTraderDecisionsPage,
  readAiTraderDetail,
  readAiTraderLessons,
  readAiTraderScoreboard,
  readAiTraderShadowBook,
  readAiTraderStatus,
} from './aiTrader'
import { readAiTraderDesk } from './aiTraderDesk'
import { footprintPath, footprintPollMs } from './footprint'
import type { AiTraderDecisionFilter, AiTraderDecisionsPage, AiTraderPoll } from './aiTrader'
import type { IvHistory, StraddleSeries } from './straddle'
import type {
  AlertEvent,
  BackfillHistoryResponse,
  BacktestBackfillRequest,
  BacktestBackfillResponse,
  BacktestCoverageResponse,
  BacktestEquity,
  BacktestRunSummary,
  BacktestRunView,
  BrokerSessionInfo,
  CandleDto,
  ChainPollerStatus,
  DeskPlanResponse,
  FnoUnderlying,
  IngestorProcessStatus,
  IngestorStatus,
  Instrument,
  InstrumentMastersResponse,
  KillSwitchState,
  LiveBar,
  LiveFeed,
  LiveQuote,
  LiveRunSummary,
  LiveRunUserSummary,
  StrategyTrackRecord,
  LiveTick,
  LiveWatchlistItem,
  MarketSessionInfo,
  OptionChain,
  OptionChainSeries,
  OpenPositionsResponse,
  OrdersResponse,
  PaperOrderRow,
  PruneWatchlistResponse,
  RiskEvent,
  RiskExposureResponse,
  RiskLimits,
  RunPnlSeriesResponse,
  SmcLadder,
  SmcStructure,
  StaleQuote,
  StaleWatchlistResponse,
  StartBacktestRequest,
  StartBacktestResponse,
  StartStrategyRequest,
  StartStrategyResponse,
  StopStrategyResponse,
  StrategyActiveRun,
  StrategyLastExit,
  StrategyListItem,
  StrategyLiveView,
  UpdateRunRiskRequest,
  UpdateRunRiskResponse,
} from './types'
import type { MeResponse } from './api'
import type { ServerIpReport, SystemHostReport } from './system'

// Re-exported so pages import user types from one place.
export type { MeResponse }

const POLL_FAST = 5_000
const POLL_SLOW = 15_000

// ---------- Live data ----------

export function useWatchlist() {
  return useQuery({
    queryKey: ['watchlist'],
    queryFn: () => api.get<LiveWatchlistItem[]>('/api/LiveData/watchlist'),
    refetchInterval: POLL_SLOW,
  })
}

/**
 * Every symbol's latest quote. Pushed prices are folded into this list while
 * a page holds the everything-feed (lib/live.ts, useLiveAll); the poll then
 * only brings what a tick does not carry and new rows. A page that holds it
 * and is refused it, or has lost the socket, polls fast instead; one that
 * does not hold it (it lays its own symbols' pushes over this list) polls as
 * it always has.
 */
export function useLatestQuotes() {
  const all = useLiveAllState()
  return useQuery({
    queryKey: ['quotes', 'all'],
    // Stamped with when it was asked (lib/asOf.ts): pushes are laid over it.
    queryFn: stampSent(() => api.get<LiveQuote[]>('/api/LiveData/latest/all')),
    structuralSharing: keepSentStamp,
    refetchInterval: all === 'off' || all === 'on' ? POLL_SLOW : POLL_FAST,
  })
}

export function useLiveBars(symbol: string | null, take = 500) {
  return useQuery({
    queryKey: ['bars', symbol, take],
    queryFn: stampSent(() =>
      api.get<LiveBar[]>(
        `/api/LiveData/bars?symbol=${encodeURIComponent(symbol!)}&take=${take}`,
      ),
    ),
    structuralSharing: keepSentStamp,
    enabled: !!symbol,
    refetchInterval: POLL_SLOW,
  })
}

/**
 * One instrument's one-minute bars for a run's day, for the run story chart:
 * today's live bars (every 5 s while the run is live, the latest 400 cover the
 * session), or the stored candles of an earlier day.
 */
export function useRunDayBars(symbol: string | null, day: string, isToday: boolean, live: boolean) {
  return useQuery({
    queryKey: ['runDayBars', symbol, day, isToday],
    queryFn: async (): Promise<StoryBar[]> => {
      if (isToday) {
        const rows = await api.get<LiveBar[]>(
          `/api/LiveData/bars?${new URLSearchParams({ symbol: symbol!, take: '400' })}`,
        )
        return rows
          .filter((r) => !r.resolution || r.resolution === '1m' || r.resolution === '1')
          .map((r) => ({ t: Date.parse(r.barStartUtc), o: r.open, h: r.high, l: r.low, c: r.close }))
      }
      const rows = await api.get<CandleDto[]>(
        `/api/MarketData/history/local?symbol=${encodeURIComponent(symbol!)}&resolution=1&fromDate=${day}&toDate=${day}`,
      )
      return rows.map((r) => ({ t: Date.parse(r.timestampUtc), o: r.open, h: r.high, l: r.low, c: r.close }))
    },
    enabled: !!symbol,
    refetchInterval: live ? 5_000 : false,
    staleTime: live ? 0 : 60_000,
  })
}

export function useRecentTicks(symbol: string | null, take = 50) {
  return useQuery({
    queryKey: ['ticks', symbol, take],
    queryFn: () =>
      api.get<LiveTick[]>(
        `/api/LiveData/ticks?symbol=${encodeURIComponent(symbol!)}&take=${take}`,
      ),
    enabled: !!symbol,
    refetchInterval: POLL_SLOW,
  })
}

export function useIngestorStatuses() {
  // The feed processes are the desk's machinery: the API refuses them to a view-only account.
  const viewOnly = useViewOnly()
  return useQuery({
    queryKey: ['ingestor', 'all'],
    queryFn: () => api.get<IngestorStatus[]>('/api/LiveData/status/all'),
    refetchInterval: POLL_SLOW,
    enabled: !viewOnly,
  })
}

/**
 * Whether a feed process is alive and how the API knows it (managed by this
 * instance, adopted from a persisted pid after a restart, or no pid known).
 */
export function useIngestorProcessStatus() {
  return useQuery({
    queryKey: ['ingestor', 'process'],
    queryFn: () => api.get<IngestorProcessStatus>('/api/Ingestor/status'),
    refetchInterval: POLL_SLOW,
  })
}

/**
 * Every live feed the API can run, one per connector that declares live ticks,
 * with whether each is running. The list is the server's: a vendor added there
 * appears here with no change to the console.
 *
 * Admin-only on the API: the topbar, mounted for every role, passes `enabled`
 * so a trader's console does not poll a 403.
 */
export function useFeeds({ enabled = true }: { enabled?: boolean } = {}) {
  return useQuery({
    queryKey: ['feeds'],
    queryFn: () => api.get<LiveFeed[]>('/api/Feeds'),
    refetchInterval: POLL_SLOW,
    enabled,
  })
}

/**
 * Settles on success and on failure alike: a start refused as "already
 * running", or a stop that timed out, still changed what the list should say.
 * The ingestor queries are refreshed too, since the FYERS row is that process.
 */
function useFeedMutation(action: 'start' | 'stop') {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (key: string) =>
      api.post<{ message: string }>(`/api/Feeds/${encodeURIComponent(key)}/${action}`),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['feeds'] })
      qc.invalidateQueries({ queryKey: ['ingestor'] })
    },
  })
}

export function useStartFeed() {
  return useFeedMutation('start')
}

export function useStopFeed() {
  return useFeedMutation('stop')
}

/** Recent output of one feed's process; only fetched while someone is looking. */
export function useFeedLogs(key: string | null, take = 80) {
  return useQuery({
    queryKey: ['feeds', 'logs', key, take],
    queryFn: () => api.get<string[]>(`/api/Feeds/${encodeURIComponent(key!)}/logs?take=${take}`),
    enabled: key !== null,
    refetchInterval: POLL_FAST,
  })
}

export function useStaleQuotes(staleAfterSeconds = 60) {
  return useQuery({
    queryKey: ['quotes', 'stale', staleAfterSeconds],
    queryFn: () =>
      api.get<StaleQuote[]>(`/api/LiveData/stale?staleAfterSeconds=${staleAfterSeconds}`),
    refetchInterval: POLL_SLOW,
  })
}

export function useAddWatchlistSymbol() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: { symbol: string; dataType: string; priority?: number }) =>
      api.post<LiveWatchlistItem>('/api/LiveData/watchlist', {
        symbol: input.symbol,
        dataType: input.dataType,
        isActive: true,
        priority: input.priority ?? 0,
      }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist'] }),
  })
}

export function useRemoveWatchlistSymbol() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<{ message: string }>(`/api/LiveData/watchlist/${id}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist'] }),
  })
}

/** Rows the feed can no longer serve, with the reason each — what "Remove stale" would take out. */
export function useStaleWatchlist() {
  return useQuery({
    queryKey: ['watchlist', 'stale'],
    queryFn: () => api.get<StaleWatchlistResponse>('/api/LiveData/watchlist/stale'),
    refetchInterval: 60_000,
    staleTime: 30_000,
  })
}

/** Remove every stale row (or only the ids given) in one call; the ingestor resubscribes. */
export function usePruneWatchlist() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (ids?: number[]) => api.post<PruneWatchlistResponse>('/api/LiveData/watchlist/prune', { ids: ids ?? [] }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['watchlist'] })
    },
  })
}

// ---------- Strategy lab ----------

export interface LabIndicators {
  barIst: string | null
  open: number; high: number; low: number; close: number; volume: number
  sessionBars: number
  vwap: number | null
  ema: number | null
  emaPeriod: number
  sma20: number | null
  rsi14: number | null
  atr14: number | null
  atrPercent: number | null
  volumeZScore: number | null
  patterns: string[]
}

export interface LabVerdict {
  allowed: boolean
  blockedBy: string | null
  reason: string
  details: Record<string, unknown>
}

export interface LabSideVerdict {
  allowed: boolean
  blockedBy: string | null
  reason: string
}

export interface LabTimelineRow {
  barIst: string | null
  close: number
  /** The same candle judged for a call and for a put. */
  bullish: LabSideVerdict
  bearish: LabSideVerdict
}

export interface LabSideTally {
  allowed: number
  blocked: number
  blockedBy: Record<string, number>
}

export interface LabResult {
  symbol: string
  resolution: string
  barCount: number
  closedBarCount: number
  filtersConfigured: boolean
  /** Where the bars came from — stored candles for a window, or the live table. */
  source: string
  indicators: LabIndicators
  verdicts: { bullish: LabVerdict; bearish: LabVerdict }
  timeline: LabTimelineRow[]
  summary: {
    evaluated: number
    bullish: LabSideTally
    bearish: LabSideTally
  }
  error?: string
}

/**
 * Runs the real indicators and the real gate over real bars.
 *
 * A mutation, not a query: it is an experiment the operator asks for, and it
 * should run when they press the button rather than on a poll they cannot see.
 */
export function useEvaluateFilters() {
  return useMutation({
    mutationFn: (body: {
      symbol: string
      resolution: string
      fromDate?: string
      toDate?: string
      fromTime?: string
      toTime?: string
      bars?: number
      filters: unknown
    }) =>
      api.post<LabResult>('/api/StrategyLab/evaluate', body),
  })
}

// ---------- Backend process ----------

export interface BackendStatus {
  startedUtc: string
  uptimeSeconds: number
  version: string | null
  environment: string | null
}

/**
 * Whether the backend is up, and whether it is the SAME backend as a moment ago.
 *
 * A rebuild takes the API down for a few seconds and every polling page turns
 * red with "Failed to fetch", which reads as a fault rather than a restart.
 * Watching the process start time turns that into something the console can
 * state: it went away, it came back, and it is a new process.
 */
export function useBackendStatus() {
  const query = useQuery({
    queryKey: ['backend', 'status'],
    queryFn: () => api.get<BackendStatus>('/api/Backend/status'),
    refetchInterval: 5_000,
    // The outage is the thing being measured, so a failed poll must not stop
    // the polling, and the last good answer stays on screen meanwhile.
    retry: false,
    placeholderData: (previous) => previous,
  })

  const firstSeen = useRef<string | null>(null)
  const [restartedAt, setRestartedAt] = useState<string | null>(null)

  useEffect(() => {
    const started = query.data?.startedUtc
    if (!started) return
    if (firstSeen.current === null) {
      firstSeen.current = started
      return
    }
    if (firstSeen.current !== started) {
      firstSeen.current = started
      setRestartedAt(new Date().toISOString())
    }
  }, [query.data?.startedUtc])

  return {
    ...query,
    /** Set the moment a NEW process was first seen; null until one is. */
    restartedAt,
    acknowledgeRestart: () => setRestartedAt(null),
    // Not isError alone: a query that has never answered goes back to pending at each 5 s poll, and the
    // "Backend down" item vanished for the length of every failed fetch while the API was down.
    isDown: polledDown(query),
  }
}

/**
 * The server the platform runs on: disk, memory, CPU, the database and how
 * fast it grows, the Drive archive. Admin-only. The API caches the report for
 * ~12 s, so polling every 15 s costs it a cached read.
 */
/** The server's public IP (what brokers see) and the registered static IPs. The API keeps it ten minutes. */
export function useServerIp() {
  return useQuery({
    queryKey: ['system', 'server-ip'],
    queryFn: () => api.get<ServerIpReport>('/api/System/server-ip'),
    staleTime: 5 * 60_000,
  })
}

export function useSystemHost() {
  return useQuery({
    queryKey: ['system', 'host'],
    queryFn: () => api.get<SystemHostReport>('/api/System/host'),
    refetchInterval: POLL_SLOW,
  })
}

// ---------- Manual orders ----------

/** One instrument's live two-sided price and the rules its segment imposes. */
export interface ManualInstrument {
  supportsIdempotency?: boolean
  symbol: string
  exchange: string
  segment: string
  segmentLabel: string
  instrumentType: string
  underlying: string | null
  strikePrice: number | null
  expiryDate: string | null
  tickSize: number | null
  lotSize: number
  lotSizeSource: string
  /** "lots" for a derivative, "shares" for equity — the word the form should use. */
  quantityUnit: 'lots' | 'shares'
  ltp: number | null
  bid: number | null
  ask: number | null
  bidSize: number | null
  askSize: number | null
  open: number | null
  high: number | null
  low: number | null
  prevClose: number | null
  volume: number | null
  change: number | null
  changePercent: number | null
  quoteUpdatedUtc: string | null
  /** This lookup just put the symbol on the feed; the first tick is seconds away. */
  subscribing: boolean
  /** The calendar has retired this contract; it will never quote again. */
  expired: boolean
  /**
   * What a market order would fill at right now, by the rules the order is
   * booked by; null when it would be refused (no quote, or one too old while
   * the market is open).
   */
  buyAt: number | null
  sellAt: number | null
  tradable: boolean
  /** Why a quote that exists gives no price, e.g. "its latest quote is 300 s old; …"; absent on an older API. */
  untradableReason?: string | null
}

export interface ManualOrderResponse {
  message: string
  /** Held overnight (true) or intraday (false); absent on an API older than 28 Sep. */
  carryForward?: boolean
  runId: number
  groupId: string
  symbol: string
  side: string
  quantity: number
  lotSize: number
  filledQuantity: number
  price: number
  priceBasis: string
  signalId: number
}

/**
 * The ticket's live half. Polled fast: the operator is reading a bid and an ask
 * they are about to hit, and a price a few seconds stale is the one thing this
 * screen must not show. No placeholder across symbols (lib/ticket.ts): one
 * instrument's answer is never shown, or ordered, under another's name.
 */
export function useManualInstrument(symbol: string) {
  return useQuery(manualInstrumentQuery(symbol))
}

/** The caller's manual book, or null before their first order. */
export function useManualBook(enabled = true) {
  return useQuery({
    queryKey: ['manual', 'book'],
    queryFn: () => api.get<{ runId: number | null; status?: string; startedUtc?: string }>('/api/ManualOrders/book'),
    enabled,
    refetchInterval: POLL_SLOW,
  })
}

export function usePlaceManualOrder() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: import('./manualOrderIntent').ManualOrderIntent) =>
      api.post<ManualOrderResponse>('/api/ManualOrders/keyed', body),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['manual', 'book'] })
      qc.invalidateQueries({ queryKey: ['strategy', 'live'] })
      qc.invalidateQueries({ queryKey: ['positions'] })
    },
  })
}

// ---------- Instruments & derivatives ----------

export function useInstrumentSearch(query: string, type?: string, includeExpired = false) {
  return useQuery({
    queryKey: ['instruments', 'search', query, type, includeExpired],
    queryFn: () => {
      let url = `/api/Instruments/search?query=${encodeURIComponent(query)}`
      if (type) url += `&type=${type}`
      // Expired contracts are hidden unless a caller genuinely works with the
      // past (a historical backfill does; a trading ticket never does).
      if (includeExpired) url += '&includeExpired=true'
      return api.get<Instrument[]>(url)
    },
    enabled: query.trim().length >= 2,
    staleTime: 60_000,
  })
}

export function useStoredCandles(
  symbol: string | null,
  resolution = 'D',
  fromDate?: string,
  toDate?: string,
) {
  const range =
    (fromDate ? `&fromDate=${fromDate}` : '') + (toDate ? `&toDate=${toDate}` : '')
  return useQuery({
    queryKey: ['candles', symbol, resolution, fromDate, toDate],
    queryFn: () =>
      api.get<CandleDto[]>(
        `/api/MarketData/history/local?symbol=${encodeURIComponent(symbol!)}&resolution=${resolution}${range}`,
      ),
    enabled: !!symbol,
    staleTime: 60_000,
  })
}

/**
 * Market structure for one symbol and timeframe: the candles and the marks read
 * from them come back together, so the chart never draws a mark against a
 * different series than it was computed on.
 *
 * The chart's structure layer reads the ladder below instead, so nothing calls
 * this one today; it is kept in step with it rather than allowed to drift apart.
 */
export function useSmcStructure(params: {
  symbol: string | null
  resolution: string
  fromDate?: string
  toDate?: string
  method: string
  breakOn: string
  inducement: string
  /** Defaults mirror the endpoint's own, so a caller that does not care can leave them out. */
  zones?: string
  fvgMinSize?: number
  /** Ask for the zones still standing only: unmitigated blocks and unfilled gaps. */
  standingZonesOnly?: boolean
  includeLive: boolean
}) {
  const { symbol, resolution, fromDate, toDate, method, breakOn, inducement, includeLive } = params
  const { zones = 'touch', fvgMinSize = 0, standingZonesOnly = false } = params
  const range = (fromDate ? `&fromDate=${fromDate}` : '') + (toDate ? `&toDate=${toDate}` : '')
  return useQuery({
    // Every setting that changes the reading — or what of it is reported —
    // belongs in the key as well as the URL, or a switch flipped here is
    // answered from a cache computed under the old one. `standingZonesOnly` is
    // in for that second reason: asking for the history back has to go to the
    // server rather than be served the pruned list it fetched a minute ago.
    queryKey: [
      'smc', symbol, resolution, fromDate, toDate, method, breakOn, inducement, zones, fvgMinSize,
      standingZonesOnly, includeLive,
    ],
    queryFn: () =>
      api.get<SmcStructure>(
        `/api/Smc/structure?symbol=${encodeURIComponent(symbol!)}&resolution=${resolution}` +
          `${range}&method=${method}&breakOn=${breakOn}&inducement=${inducement}` +
          `&zones=${zones}&fvgMinSize=${fvgMinSize}&standingZonesOnly=${standingZonesOnly}` +
          `&includeLive=${includeLive}`,
      ),
    enabled: !!symbol,
    staleTime: 30_000,
    refetchInterval: includeLive ? POLL_SLOW : false,
  })
}

/**
 * The same structure on several timeframes at once. The last timeframe is the
 * one drawn; the ones above it come back as state and marks, so a 5-minute
 * chart can show the level the day is protecting without a second request.
 */
export function useSmcLadder(params: {
  symbol: string | null
  timeframes: string
  fromDate?: string
  toDate?: string
  method: string
  breakOn: string
  inducement: string
  /** Defaults mirror the endpoint's own, so a caller that does not care can leave them out. */
  zones?: string
  fvgMinSize?: number
  /** Ask for the zones still standing only: unmitigated blocks and unfilled gaps. */
  standingZonesOnly?: boolean
  includeLive: boolean
}) {
  const { symbol, timeframes, fromDate, toDate, method, breakOn, inducement, includeLive } = params
  const { zones = 'touch', fvgMinSize = 0, standingZonesOnly = false } = params
  const range = (fromDate ? `&fromDate=${fromDate}` : '') + (toDate ? `&toDate=${toDate}` : '')
  return useQuery({
    // As above: the key carries every setting the reading, or the reporting of
    // it, depends on.
    queryKey: [
      'smc-ladder', symbol, timeframes, fromDate, toDate, method, breakOn, inducement, zones, fvgMinSize,
      standingZonesOnly, includeLive,
    ],
    queryFn: () =>
      api.get<SmcLadder>(
        `/api/Smc/ladder?symbol=${encodeURIComponent(symbol!)}&timeframes=${encodeURIComponent(timeframes)}` +
          `${range}&method=${method}&breakOn=${breakOn}&inducement=${inducement}` +
          `&zones=${zones}&fvgMinSize=${fvgMinSize}&standingZonesOnly=${standingZonesOnly}` +
          `&includeLive=${includeLive}`,
      ),
    enabled: !!symbol,
    staleTime: 30_000,
    refetchInterval: includeLive ? POLL_SLOW : false,
  })
}

// ---------- Strategies ----------

// Halved once the tick write path stopped being the bottleneck (a tick cost
// ~30ms to store and now costs ~2ms), so the run view can be asked for a
// fresh mark twice as often without crowding the run's lock. That is the
// pace without the socket; with it the prices are pushed (the run card
// re-prices its legs from them) and a fill or a stop arrives as a desk event,
// so the view and its orders are read again only as a safety net.
const POLL_LIVE_VIEW = 1_000
const POLL_LIVE_VIEW_PUSHED = 15_000
const POLL_RUN_ORDERS_PUSHED = 30_000
const POLL_RUNNER_LOGS = 3_000

/**
 * An API build from before multi-instance answers with the flat single-run
 * fields only. The run list is rebuilt from them so the Live runner still
 * shows that one run (and its last exit) against such a backend.
 */
function legacyActiveRuns(s: Partial<StrategyListItem>): StrategyActiveRun[] {
  if (Array.isArray(s.activeRuns)) return s.activeRuns
  if (!s.isActive || s.runId == null || !s.underlying) return []
  return [
    {
      runId: s.runId,
      underlying: s.underlying,
      spotSymbol: s.spotSymbol ?? '',
      lots: s.lots ?? 0,
      stopLoss: s.stopLoss ?? null,
      target: s.target ?? null,
      startedBy: s.startedBy ?? '',
      startedUtc: s.startedUtc ?? '',
      processId: s.processId ?? 0,
    },
  ]
}

function legacyRecentExits(s: Partial<StrategyListItem>): StrategyLastExit[] {
  if (Array.isArray(s.recentExits)) return s.recentExits
  return s.lastExit ? [s.lastExit] : []
}

/**
 * An API build older than the catalog rewrite answers without the array
 * fields; default them so a stale backend degrades to empty chips instead of
 * crashing every strategy page on `.length`.
 */
function normalizeStrategy(s: Partial<StrategyListItem> & { id: number; name: string }): StrategyListItem {
  return {
    ...s,
    activeRuns: legacyActiveRuns(s),
    recentExits: legacyRecentExits(s),
    description: s.description ?? '',
    category: s.category ?? 'Other',
    supportedUnderlyings: s.supportedUnderlyings ?? [],
    instrumentKind: s.instrumentKind ?? 'options',
    legsSummary: s.legsSummary ?? '',
    dataRequirements: s.dataRequirements ?? [],
    defaultParametersJson: s.defaultParametersJson ?? '{}',
    defaultLots: s.defaultLots ?? 1,
    sourceFile: s.sourceFile ?? '',
    createdUtc: s.createdUtc ?? '',
    isActive: s.isActive ?? false,
    startedBy: s.startedBy ?? null,
    startedUtc: s.startedUtc ?? null,
    runId: s.runId ?? null,
    underlying: s.underlying ?? null,
    spotSymbol: s.spotSymbol ?? null,
    lots: s.lots ?? null,
    stopLoss: s.stopLoss ?? null,
    target: s.target ?? null,
    processId: s.processId ?? null,
    lastExit: s.lastExit ?? null,
  } as StrategyListItem
}

export function useStrategies({ enabled = true }: { enabled?: boolean } = {}) {
  return useQuery({
    queryKey: ['strategies'],
    queryFn: async () => {
      const rows = await api.get<Array<Partial<StrategyListItem> & { id: number; name: string }>>('/api/Strategy')
      return (Array.isArray(rows) ? rows : []).map(normalizeStrategy)
    },
    enabled,
    refetchInterval: POLL_FAST,
  })
}

/** Start a strategy on an underlying (paper). Body shape is the API contract. */
export function useStartStrategy() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, body }: { id: number; body: StartStrategyRequest }) =>
      api.post<StartStrategyResponse>(`/api/Strategy/${id}/start`, body),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['strategies'] })
      qc.invalidateQueries({ queryKey: ['strategy', 'live'] })
    },
  })
}

/**
 * Stop ONE run: square off every open position at the last mark and kill that
 * runner. Run-scoped on purpose — the same strategy may be live on other
 * underlyings, and those must keep trading.
 */
export function useStopStrategy() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, flatten = true }: { runId: number; flatten?: boolean }) =>
      api.post<StopStrategyResponse>(`/api/Strategy/runs/${runId}/stop`, { flatten }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['strategies'] })
      qc.invalidateQueries({ queryKey: ['strategy', 'live'] })
      // The retained snapshot carries the runner's final lines.
      qc.invalidateQueries({ queryKey: ['strategy', 'logs'] })
    },
  })
}

export interface ClosePositionsResponse {
  message: string
  runId: number
  closed: number
  skipped: number[]
}

/**
 * Square off SOME of a run's open positions and leave it trading.
 *
 * Stopping is all-or-nothing; this is the smaller instrument, for a run holding
 * several positions where only one has gone wrong. The fills are the same ones
 * the risk guard makes when a leg stop trips, so the run's ledger and activity
 * read identically either way.
 */
export function useClosePositions() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, positionIds }: { runId: number; positionIds: number[] }) =>
      api.post<ClosePositionsResponse>(`/api/Strategy/runs/${runId}/positions/close`, {
        positionIds,
      }),
    onSuccess: () => {
      // The run keeps running, so only its position-level views change.
      qc.invalidateQueries({ queryKey: ['strategy', 'live'] })
      qc.invalidateQueries({ queryKey: ['strategies'] })
      qc.invalidateQueries({ queryKey: ['positions'] })
    },
  })
}

export interface SetCarryForwardResponse {
  message: string
  runId: number
  positionId: number
  carryForward: boolean
  /** False when the position already had that tick. */
  changed: boolean
}

/**
 * Tick or untick "carry forward" on one open position (27 Sep: "if I want to
 * carry forward, there should be a tick there and ticking it is enough").
 * Only that run's live view changes; the change is also a CARRY_FORWARD row
 * in its activity, which the same view carries.
 */
export function useSetCarryForward() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, positionId, carryForward }: { runId: number; positionId: number; carryForward: boolean }) =>
      api.put<SetCarryForwardResponse>(`/api/Strategy/runs/${runId}/positions/${positionId}/carry-forward`, {
        carryForward,
      }),
    onSuccess: (_data, { runId }) => {
      qc.invalidateQueries({ queryKey: ['strategy', 'live', runId] })
      qc.invalidateQueries({ queryKey: ['positions'] })
    },
  })
}

/**
 * Switch a run's "carry every position" setting (the owner, 17 Nov: "agr trade
 * carry hoga toh yeh apne ap tick ho jana chaiye" — from the run's setting).
 * On, every position the run opens starts ticked and its open ones are ticked
 * now; off, the same unticked. One row can still be changed by hand after.
 */
export function useSetRunCarryForward() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, carryForward }: { runId: number; carryForward: boolean }) =>
      api.put<{ message: string; runId: number; carryForward: boolean; changed: boolean }>(
        `/api/Strategy/runs/${runId}/carry-forward`,
        { carryForward },
      ),
    onSuccess: (_data, { runId }) => {
      qc.invalidateQueries({ queryKey: ['strategy', 'live', runId] })
      qc.invalidateQueries({ queryKey: ['positions'] })
    },
  })
}

/**
 * Replace the risk rules of ONE running run. The guard picks the new rules up
 * on its next sweep and the run's activity gains a RISK_UPDATED row, so the
 * run's live view and the strategy list (which carries the overall
 * shorthand) are both refreshed.
 */
export function useUpdateRunRisk() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ runId, risk }: { runId: number; risk: UpdateRunRiskRequest }) =>
      api.patch<UpdateRunRiskResponse>(`/api/Strategy/runs/${runId}/risk`, risk),
    onSuccess: (_data, { runId }) => {
      qc.invalidateQueries({ queryKey: ['strategy', 'live', runId] })
      qc.invalidateQueries({ queryKey: ['strategies'] })
    },
  })
}

function liveViewQuery(runId: number, enabled: boolean, connection: LiveConnection) {
  const pollMs = livePoll(connection, POLL_LIVE_VIEW_PUSHED, POLL_LIVE_VIEW)
  return {
    queryKey: ['strategy', 'live', runId] as const,
    // Stamped with when it was asked (lib/asOf.ts): the run card re-prices it from pushes.
    queryFn: stampSent(() => api.get<StrategyLiveView>(`/api/Strategy/runs/${runId}/live`)),
    structuralSharing: keepSentStamp,
    enabled,
    // A finished run's view cannot change, so a stopped card is fetched once and
    // then left alone (the server marks-to-market on every call). A run id is
    // never reused, so a restart is simply a new key that polls from scratch.
    refetchInterval: (query: { state: { data?: StrategyLiveView } }) =>
      query.state.data && !query.state.data.isActive ? false : pollMs,
  }
}

/** Position-based live view of one run (works for finished runs too). */
export function useStrategyLive(runId: number, enabled: boolean) {
  return useQuery(liveViewQuery(runId, enabled, useLiveConnection()))
}

/**
 * Live views for a set of runs at once. Shares the cache key with
 * useStrategyLive, so a RunCard and the stat row never double fetch the same
 * run. Page totals read useStrategyLivesRepriced instead.
 */
export function useStrategyLives(runIds: number[]) {
  const connection = useLiveConnection()
  return useQueries({
    queries: runIds.map((runId) => liveViewQuery(runId, true, connection)),
  })
}

/**
 * One run's view as its card shows it: re-priced at the pushed prices of its
 * open legs and spot (liveMarks.runViewWithTicks), so the LTP column, each
 * row's P&L, the tiles and the risk meters move together. The poll still
 * brings everything a price does not: fills, stops, realized P&L, charges.
 */
export function useRepricedRunView(answer: StrategyLiveView | undefined, answeredAtMs: number): StrategyLiveView | undefined {
  const symbols = useMemo(() => (answer ? runViewSymbols(answer) : []), [answer])
  const prices = useLivePrices(symbols)
  return useMemo(() => (answer ? runViewWithTicks(answer, prices, answeredAtMs) : answer), [answer, prices, answeredAtMs])
}

/**
 * useStrategyLives with each view re-priced exactly as its card re-prices it,
 * for the totals above the cards (the Live runner's "Live P&L", the trader's
 * Library). With the socket up a view is read every 15 s; the totals summed
 * the raw answers, so they sat up to 15 s behind the cards under them, which
 * move with every push, and the header was not the sum of the cards.
 */
export function useStrategyLivesRepriced(runIds: number[]): Array<StrategyLiveView | undefined> {
  const lives = useStrategyLives(runIds)
  // useLivePrices keys on the sorted set, so a fresh array each render asks the hub nothing new.
  const prices = useLivePrices(lives.flatMap((q) => (q.data ? runViewSymbols(q.data) : [])))
  return lives.map((q) => (q.data ? runViewWithTicks(q.data, prices, answerAsOf(q)) : undefined))
}

// ---------- Run lists re-priced from their open legs ----------

/** How often a list of runs re-reads the open legs it is re-priced from; pushes and desk events do the rest. */
const POLL_RUN_LEGS = 60_000

/**
 * The open legs a list of runs is re-priced from (GET /api/Positions/open,
 * the query the Desk and Positions already hold), asked for only while a row
 * of the list is live with a leg open and prices are being pushed: without
 * pushes nothing is newer than the list itself, which keeps polling. Null
 * then, and while the legs have not arrived.
 */
export function useRunLegs(
  runs: ReadonlyArray<Pick<LiveRunSummary, 'isActive' | 'openPositions'>> | undefined,
  enabled = true,
): RunLegs | null {
  const connection = useLiveConnection()
  const pushed = connection === 'connected' || connection === 'legacy'
  const wanted = enabled && pushed && (runs?.some((r) => r.isActive && r.openPositions > 0) ?? false)
  const open = useOpenPositions(POLL_RUN_LEGS, wanted)
  const positions = wanted ? open.data?.positions : undefined
  const asOf = answerAsOf(open)
  return useMemo(() => runLegs(positions, asOf), [positions, asOf])
}

/**
 * A list of runs with each live row's open book at the pushed prices of its
 * legs (liveMarks.runsWithTicks); the list itself while nothing newer is
 * known. The caller re-renders when one of those legs is pushed, and for
 * nothing else: a list of stopped runs asks the hub for nothing.
 */
export function useLiveRuns<T extends LiveRunSummary>(
  runs: readonly T[] | undefined,
  listAsOf: ListAsOf,
  legs: RunLegs | null,
): readonly T[] | undefined {
  const symbols = useMemo(() => runLegSymbols(runs, legs), [runs, legs])
  const prices = useLivePrices(symbols)
  return useMemo(() => (runs ? runsWithTicks(runs, legs, prices, listAsOf) : runs), [runs, legs, prices, listAsOf])
}

/**
 * `value` with every part that equals the last render's kept as that object
 * (TanStack's structural sharing, across renders). A table rebuilt from a
 * list on every push then hands a memoised row the same object unless that
 * row's own figures moved, and only the rows a price reached re-render.
 */
export function useStructuralSharing<T>(value: T): T {
  const kept = useRef<T>(value)
  const shared = replaceEqualDeep(kept.current, value)
  useEffect(() => {
    kept.current = shared
  })
  return shared
}

/**
 * useLiveRuns for one row, for a long table: each live row holds its own
 * legs, so a push re-renders the rows it moves and not the other hundred.
 */
export function useLiveRun<T extends LiveRunSummary>(run: T, listAsOfMs: number, legs: RunLegs | null): T {
  const symbols = useMemo(() => runLegSymbols([run], legs), [run, legs])
  const prices = useLivePrices(symbols)
  return useMemo(() => runWithTicks(run, legs, prices, listAsOfMs), [run, legs, prices, listAsOfMs])
}

/**
 * Runner stdout/stderr ring buffer of one run. The API keeps a snapshot of the
 * last lines after the process exits (bounded to the newest finished runs), so
 * a stopped run is fetched once — only a live run keeps polling.
 */
export function useStrategyLogs(runId: number, live: boolean) {
  return useQuery({
    queryKey: ['strategy', 'logs', runId],
    queryFn: () => api.get<string[]>(`/api/Strategy/runs/${runId}/logs?take=200`),
    refetchInterval: live ? POLL_RUNNER_LOGS : false,
  })
}

// ---------- Live run history ----------

const POLL_RUN_HISTORY_ACTIVE = 10_000

/** Query of GET /api/Strategy/runs; every field optional, dates are IST days ("yyyy-MM-dd"). */
export interface LiveRunHistoryFilters {
  /** Admin only — a trader always gets their own runs whatever is passed. */
  userId?: number | null
  strategyId?: number | null
  underlying?: string | null
  /** Running (includes Stopping) | Stopped | Failed | Completed | Pending; omitted or "any" = every status. */
  status?: string | null
  fromDate?: string | null
  toDate?: string | null
  /** Default 100, max 500. */
  take?: number
  skip?: number
  /** True lists the recap runs alone (replayed days, tests); otherwise only live trading. Never the two mixed. */
  recap?: boolean
}

function runHistoryQuery(filters: LiveRunHistoryFilters): string {
  const q = new URLSearchParams()
  if (filters.recap) q.set('recap', 'true')
  if (filters.userId != null) q.set('userId', String(filters.userId))
  if (filters.strategyId != null) q.set('strategyId', String(filters.strategyId))
  if (filters.underlying) q.set('underlying', filters.underlying)
  if (filters.status && filters.status !== 'any') q.set('status', filters.status)
  if (filters.fromDate) q.set('fromDate', filters.fromDate)
  if (filters.toDate) q.set('toDate', filters.toDate)
  if (filters.take != null) q.set('take', String(filters.take))
  if (filters.skip != null && filters.skip > 0) q.set('skip', String(filters.skip))
  const s = q.toString()
  return s ? `?${s}` : ''
}

/**
 * Every live run matching the filters, newest first. A finished run never
 * changes, so the list is polled (every 10 s) only while at least one row is
 * still active — its status, P&L and duration are what move.
 */
export function useLiveRunHistory(filters: LiveRunHistoryFilters, enabled = true) {
  const query = runHistoryQuery(filters)
  return useQuery({
    queryKey: ['strategy', 'history', query],
    // Stamped with when it was asked (lib/asOf.ts): its live rows are re-priced from pushes.
    queryFn: stampSent(() => api.get<LiveRunSummary[]>(`/api/Strategy/runs${query}`)),
    structuralSharing: keepSentStamp,
    enabled,
    // Changing a filter keeps the last list on screen instead of blanking the
    // table while the new one loads.
    placeholderData: keepPreviousData,
    refetchInterval: (q: { state: { data?: LiveRunSummary[] } }) =>
      q.state.data?.some((r) => r.isActive) ? POLL_RUN_HISTORY_ACTIVE : false,
  })
}

/** Rows one history request carries at most (the API's cap). */
export const RUN_HISTORY_PAGE = 500

/**
 * The same list, paged: page N is `skip = N × take`, newest first. The Run
 * history page uses it so a range holding more runs than one request may
 * carry (the API caps `take` at 500) still reaches its oldest runs through
 * "Load older" — `hasNextPage` stays true while the last page came back full.
 * Polls like `useLiveRunHistory` (every page) while any loaded row is active.
 */
export function useLiveRunHistoryPages(filters: Omit<LiveRunHistoryFilters, 'skip'>, enabled = true) {
  const take = Math.min(Math.max(filters.take ?? RUN_HISTORY_PAGE, 1), RUN_HISTORY_PAGE)
  const base: LiveRunHistoryFilters = { ...filters, take }
  const key = runHistoryQuery(base)
  return useInfiniteQuery({
    queryKey: ['strategy', 'history', 'pages', key],
    // Each page stamped with when it was asked, as the single list is.
    queryFn: ({ pageParam }: { pageParam: number }) =>
      stampSent(() => api.get<LiveRunSummary[]>(`/api/Strategy/runs${runHistoryQuery({ ...base, skip: pageParam })}`))(),
    structuralSharing: keepPageStamps,
    initialPageParam: 0,
    // Every earlier page was full (that is the only way a next page is asked
    // for), so the next offset is simply pages × take.
    getNextPageParam: (lastPage: LiveRunSummary[], pages: LiveRunSummary[][]) =>
      lastPage.length >= take ? pages.length * take : undefined,
    enabled,
    placeholderData: keepPreviousData,
    refetchInterval: (q: { state: { data?: InfiniteData<LiveRunSummary[]> } }) =>
      q.state.data?.pages.some((page) => page.some((r) => r.isActive)) ? POLL_RUN_HISTORY_ACTIVE : false,
  })
}

/**
 * When each row of a paged run list was asked for, by run id: a row is
 * re-priced against the request that brought it, not the list's first page.
 */
export function pagedRowsAsOf(data: InfiniteData<LiveRunSummary[]> | undefined, dataUpdatedAt: number): Map<number, number> {
  const out = new Map<number, number>()
  for (const page of data?.pages ?? []) {
    const at = answerAsOf({ data: page, dataUpdatedAt })
    for (const run of page) out.set(run.runId, at)
  }
  return out
}

/** Per-user rollup (runs, active, net P&L, last run) — every user for an admin, own row for a trader. */
export function useLiveRunUserSummary(enabled = true) {
  return useQuery({
    queryKey: ['strategy', 'history', 'summary'],
    queryFn: () => api.get<LiveRunUserSummary[]>('/api/Strategy/runs/summary'),
    enabled,
    refetchInterval: POLL_SLOW,
  })
}

/**
 * One strategy's lifetime live record — every run of it ever, rolled up. A
 * trader's covers their own runs; an admin's covers everyone's. Polled while
 * the strategy has a run going, because those are the numbers still moving;
 * once nothing is running the record only changes when a run is started.
 */
export function useStrategyTrackRecord(strategyId: number | null, enabled = true) {
  return useQuery({
    queryKey: ['strategy', 'track-record', strategyId],
    queryFn: () => api.get<StrategyTrackRecord>(`/api/Strategy/${strategyId}/track-record`),
    enabled: enabled && strategyId != null && Number.isInteger(strategyId) && strategyId > 0,
    refetchInterval: (q: { state: { data?: StrategyTrackRecord } }) =>
      (q.state.data?.activeRuns ?? 0) > 0 ? POLL_RUN_HISTORY_ACTIVE : false,
  })
}

/**
 * Paper orders of one live run, newest first (fetched once; `live` re-polls
 * while the run is active: every second without the socket, every 30 s with
 * it, since each order and fill then arrives as a desk event).
 */
export function useLiveRunOrders(runId: number, live = false, enabled = true) {
  const connection = useLiveConnection()
  return useQuery({
    queryKey: ['strategy', 'orders', runId],
    queryFn: () => api.get<PaperOrderRow[]>(`/api/Strategy/runs/${runId}/orders`),
    enabled,
    refetchInterval: live ? livePoll(connection, POLL_RUN_ORDERS_PUSHED, POLL_LIVE_VIEW) : false,
  })
}

/** Underlyings with live option contracts in the instrument master. */
export function useFnoUnderlyings() {
  return useQuery({
    queryKey: ['derivatives', 'underlyings'],
    queryFn: () => api.get<FnoUnderlying[]>('/api/Instruments/derivatives/underlyings'),
    staleTime: 5 * 60_000,
  })
}

// ---------- Backtesting ----------

const POLL_BACKTEST_VIEW = 2_000
const POLL_BACKTEST_LIST_ACTIVE = 5_000
const POLL_BACKTEST_LIST_IDLE = 30_000

function isBacktestActive(status: string | undefined): boolean {
  return status === 'Running' || status === 'Pending'
}

/**
 * What the index has at each resolution for one underlying, plus what the
 * strategy needs — the dialog builds its resolution choices from this. One
 * answer per (underlying, strategy): the chosen driver resolution is not sent,
 * the dialog marks it as required itself, so toggling resolutions never
 * re-runs the coverage aggregate.
 */
/** Stocks with stored candles, for an equity strategy's underlying picker. */
export function useBacktestEquities(enabled: boolean) {
  return useQuery({
    queryKey: ['backtest', 'equities'],
    queryFn: () => api.get<BacktestEquity[]>('/api/Backtest/equities'),
    enabled,
    staleTime: 5 * 60_000,
  })
}

export function useBacktestCoverage(
  underlying: string | null,
  strategyId: number | null,
  instrumentKind?: string,
) {
  return useQuery({
    queryKey: ['backtest', 'coverage', underlying, strategyId, instrumentKind ?? ''],
    queryFn: () =>
      api.get<BacktestCoverageResponse>(
        `/api/Backtest/coverage?underlying=${encodeURIComponent(underlying!)}&strategyId=${strategyId}` +
          (instrumentKind ? `&instrumentKind=${encodeURIComponent(instrumentKind)}` : ''),
      ),
    enabled: !!underlying && strategyId != null,
    // Switching underlying keeps the last answer on screen instead of
    // blanking the picker while the new one loads.
    placeholderData: keepPreviousData,
    staleTime: 30_000,
  })
}

/** Pull index candles from FYERS for a set of resolutions, in 30-day chunks. */
export function useBacktestBackfill() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: BacktestBackfillRequest) =>
      api.post<BacktestBackfillResponse>('/api/Backtest/backfill', input),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['backtest', 'coverage'] })
      qc.invalidateQueries({ queryKey: ['coverage'] })
      qc.invalidateQueries({ queryKey: ['candles'] })
    },
  })
}

export function useStartBacktest() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: StartBacktestRequest) =>
      api.post<StartBacktestResponse>('/api/Backtest/runs', body),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['backtest', 'runs'] }),
  })
}

export function useStopBacktest() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.post<{ message: string }>(`/api/Backtest/runs/${id}/stop`),
    onSuccess: (_data, id) => {
      qc.invalidateQueries({ queryKey: ['backtest', 'runs'] })
      qc.invalidateQueries({ queryKey: ['backtest', 'run', id] })
    },
  })
}

export function useDeleteBacktest() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<null>(`/api/Backtest/runs/${id}`),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['backtest', 'runs'] })
    },
    // The run query is dropped only after the caller's own onSuccess (which
    // navigates away) has run, so a still-mounted run page does not re-create
    // it and poll a deleted id.
    onSettled: (_data, _error, id) => {
      qc.removeQueries({ queryKey: ['backtest', 'run', id] })
    },
  })
}

/** All OfflineReplay runs, newest first; polls fast only while one is running. */
export function useBacktestRuns() {
  return useQuery({
    queryKey: ['backtest', 'runs'],
    queryFn: () => api.get<BacktestRunSummary[]>('/api/Backtest/runs'),
    refetchInterval: (query: { state: { data?: BacktestRunSummary[] } }) =>
      query.state.data?.some((r) => isBacktestActive(r.status))
        ? POLL_BACKTEST_LIST_ACTIVE
        : POLL_BACKTEST_LIST_IDLE,
  })
}

/**
 * The full results view of one run; polls every 2 s until it is finished.
 * A run that cannot be loaded at all (404 for a deleted or mistyped id, an
 * outage before the first answer) is not polled — the page shows the error
 * and a reload retries; a transient error on a run already on screen keeps
 * the poll going while that run is still active.
 */
export function useBacktestRun(id: number | null) {
  return useQuery(backtestRunQuery(id))
}

function backtestRunQuery(id: number | null) {
  return {
    queryKey: ['backtest', 'run', id],
    queryFn: () => api.get<BacktestRunView>(`/api/Backtest/runs/${id}`),
    enabled: id != null,
    refetchInterval: (query: { state: { data?: BacktestRunView; status: string } }) => {
      const { data, status } = query.state
      if (!data) return status === 'error' ? false : POLL_BACKTEST_VIEW
      return isBacktestActive(data.status) ? POLL_BACKTEST_VIEW : false
    },
  }
}

/** Module-level, so the combined answer is the same object until a view changes. */
const runViewAnswers = (results: UseQueryResult<BacktestRunView>[]) => ({
  views: results.map((r) => r.data),
  errors: results.map((r) => r.error),
  pending: results.some((r) => r.isPending),
})

/**
 * Several runs' results views at once, in the order asked, for the compare
 * page. Shares the cache key and the poll with useBacktestRun, so a run
 * opened from the comparison is already loaded.
 */
export function useBacktestRunViews(ids: readonly number[]) {
  return useQueries({ queries: ids.map((id) => backtestRunQuery(id)), combine: runViewAnswers })
}

/**
 * Runner stdout/stderr: the live ring buffer while the process runs, its
 * final snapshot for the most recently finished runs. Fetched while `enabled`;
 * re-polled every 3 s only while `live` (a finished run's snapshot never changes).
 */
export function useBacktestLogs(id: number | null, enabled: boolean, live: boolean = enabled) {
  // The runner's own output carries the server's paths: the API refuses it to a view-only account.
  const viewOnly = useViewOnly()
  return useQuery({
    queryKey: ['backtest', 'logs', id],
    queryFn: () => api.get<string[]>(`/api/Backtest/runs/${id}/logs?take=200`),
    enabled: enabled && id != null && !viewOnly,
    refetchInterval: live ? POLL_RUNNER_LOGS : false,
  })
}

// ---------- Risk / session / system ----------

export function useKillSwitch() {
  // Who pulled the desk's kill switch and why: the API refuses it to a view-only account.
  const viewOnly = useViewOnly()
  return useQuery({
    queryKey: ['risk', 'killswitch'],
    queryFn: () => api.get<KillSwitchState>('/api/Risk/killswitch/status'),
    refetchInterval: POLL_FAST,
    enabled: !viewOnly,
  })
}

export function useSetKillSwitch() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: { activate: boolean; reason: string }) =>
      api.post<{ message: string }>(
        `/api/Risk/killswitch/${input.activate ? 'activate' : 'deactivate'}?reason=${encodeURIComponent(input.reason)}`,
      ),
    // Even an incomplete stop persists the switch. Refresh actual run/position
    // state instead of leaving running cards behind until the next poll.
    onSettled: () => Promise.all(
      [['risk'], ['strategy'], ['strategies'], ['positions'], ['optionChainPositions'], ['today']]
        .map(queryKey => qc.invalidateQueries({ queryKey })),
    ),
  })
}

const riskLimitsQuery = {
  queryKey: ['risk', 'limits'] as const,
  queryFn: () => api.get<RiskLimits>('/api/Risk/limits'),
}

export function useRiskLimits() {
  return useQuery({ ...riskLimitsQuery, refetchInterval: POLL_FAST })
}

export function useUpdateRiskLimits() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (limits: Omit<RiskLimits, 'source' | 'updatedBy' | 'updatedUtc'>) =>
      api.post<RiskLimits>('/api/Risk/limits', limits),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['risk', 'limits'] }),
  })
}

export function useRiskEvents(limit = 100) {
  return useQuery({
    queryKey: ['risk', 'events', limit],
    queryFn: () => api.get<RiskEvent[]>(`/api/Risk/events?limit=${limit}`),
    refetchInterval: POLL_FAST,
  })
}

export function useAlertEvents(limit = 100) {
  return useQuery({
    queryKey: ['alerts', 'events', limit],
    queryFn: () => api.get<AlertEvent[]>(`/api/Alerts/events?limit=${limit}`),
    refetchInterval: POLL_FAST,
  })
}

export function useMarketSession(exchange = 'NSE', segment = 'CM') {
  return useQuery({
    queryKey: ['session', exchange, segment],
    queryFn: () =>
      api.get<MarketSessionInfo>(`/api/MarketSession/check?exchange=${exchange}&segment=${segment}`),
    refetchInterval: 30_000,
  })
}

export function useBrokerSession() {
  // The desk's own broker session: the API refuses it to a view-only account.
  const viewOnly = useViewOnly()
  return useQuery({
    queryKey: ['broker', 'session'],
    queryFn: () => api.get<BrokerSessionInfo>('/api/Auth/session'),
    refetchInterval: 60_000,
    enabled: !viewOnly,
  })
}

// ---------- Users (admin) ----------

export function useRegisterUser() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: { userName: string; email: string; password: string }) =>
      api.post('/api/UserAuth/register', input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

// ---------- Backfill (admin) ----------

export function useBackfillHistory() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: {
      symbol: string
      resolution: string
      fromDate: string
      toDate: string
    }) => api.post<BackfillHistoryResponse>('/api/Backfill/history', input),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['candles'] })
      qc.invalidateQueries({ queryKey: ['coverage'] })
    },
  })
}

// ---------- Market intelligence ----------

import type { EquityGroup, MoversResponse, NewsCategory, NewsResponse } from './types'

/**
 * The news tabs the server offers. It changes only when a category is added,
 * so it is fetched once and kept — the headlines behind each tab are what
 * refresh, not the list of tabs.
 */
export function useMarketNewsCategories() {
  return useQuery({
    queryKey: ['news', 'categories'],
    queryFn: () => api.get<NewsCategory[]>('/api/MarketIntel/news/categories'),
    staleTime: 60 * 60_000,
  })
}

export function useMarketNews(category: string | null) {
  return useQuery({
    queryKey: ['news', category],
    queryFn: () => api.get<NewsResponse>(`/api/MarketIntel/news?category=${encodeURIComponent(category!)}`),
    enabled: category != null,
    refetchInterval: 5 * 60_000,
    staleTime: 4 * 60_000,
  })
}

export function useTopMovers(group: string | null, top = 10) {
  return useQuery({
    queryKey: ['movers', group, top],
    queryFn: () =>
      api.get<MoversResponse>(
        `/api/MarketIntel/movers?group=${encodeURIComponent(group!)}&top=${top}`,
      ),
    enabled: !!group,
    // Live quotes while the market is open; outside it the server keeps its
    // answer for minutes, and asking each minute is how the page finds the open.
    refetchInterval: (query) => (query.state.data?.source === 'dhan' ? POLL_SLOW : 60_000),
    staleTime: 10_000,
  })
}

export function useEquityGroups() {
  return useQuery({
    queryKey: ['equity-groups'],
    queryFn: () => api.get<EquityGroup[]>('/api/Equities/groups'),
    staleTime: 10 * 60_000,
  })
}

// ---------- Data coverage (the chartable-data inventory) ----------

export interface CoverageRow {
  symbol: string
  resolution: string
  fromUtc: string
  toUtc: string
  barCount: number
  source: 'backfill' | 'live'
}

export function useDataCoverage() {
  return useQuery({
    queryKey: ['coverage'],
    queryFn: () => api.get<CoverageRow[]>('/api/MarketData/coverage'),
    refetchInterval: 60_000,
  })
}

// ---------- Telegram Alerter ----------

/** GET /api/Alerts/status: the signal alerter's processes, and whether Telegram delivery is set up. */
export interface AlerterStatus {
  isRunning: boolean
  startedUtc: string | null
  managed: boolean
  processes: { underlying: string; processId: number | null; source: string; startedUtc: string | null }[]
  telegramConfigured: boolean
}

export function useAlerterStatus() {
  return useQuery({
    queryKey: ['alerts', 'status'],
    queryFn: () => api.get<AlerterStatus>('/api/alerts/status'),
    refetchInterval: 3000,
  })
}

export function useStartAlerter() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/alerts/start'),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['alerts', 'status'] }),
  })
}

// ---------- Data module v2 ----------

export interface OptionsBackfillRequest {
  exchange: string
  underlying: string
  expiryDate?: string
  strikeCountEachSide: number
  strikeStep: number
  resolution: string
  fromUtc: string
  toUtc: string
  includeCalls: boolean
  includePuts: boolean
}

export interface OptionsBackfillResponse {
  message?: string
  [key: string]: unknown
}

/** Backfill candles for an ATM±N option-chain window around an underlying. */
export function useOptionsBackfill() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: OptionsBackfillRequest) =>
      api.post<OptionsBackfillResponse>('/api/Options/history/backfill', input),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['candles'] })
      qc.invalidateQueries({ queryKey: ['coverage'] })
    },
  })
}

/** Bulk-add every member of an equity group to the live watchlist. */
export function useAddEquityGroupToWatchlist() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: { groupName: string; dataType: string }) =>
      api.post<{ groupName: string; totalMemberResolved: number; upserted: number; skipped: number }>(
        '/api/Equities/live/watchlist/group',
        { ...input, onlyEnabledMembers: true },
      ),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist'] }),
  })
}

export function useStopAlerter() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/alerts/stop'),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['alerts', 'status'] }),
  })
}

/**
 * What is live and at risk (admin), with each run's open book. Stamped with
 * when it was asked (lib/asOf.ts), since its rows are re-priced from pushes.
 * A run starting or stopping, a fill and a risk trip arrive as desk events
 * (['risk', 'exposure'] is in their keys), so with the socket up the poll is
 * a safety net.
 */
export function useRiskExposure() {
  return useQuery({
    queryKey: ['risk', 'exposure'],
    queryFn: stampSent(() => api.get<RiskExposureResponse>('/api/Risk/exposure')),
    structuralSharing: keepSentStamp,
    refetchInterval: livePoll(useLiveConnection(), 30_000, POLL_FAST),
  })
}

/** A stand-in run list that makes useRunLegs ask for the legs: "something is live and holds a leg". */
const ANY_LIVE_LEG = [{ isActive: true, openPositions: 1 }] as const

/**
 * useRiskExposure with each live run's open book, and the total, at the
 * pushed prices of its legs (liveMarks.exposureWithTicks), for the risk
 * page's "What is at risk right now". The caller re-renders on a push of one
 * of those legs; the query's own state (pending, error) is the exposure's.
 */
export function useLiveRiskExposure(): UseQueryResult<RiskExposureResponse> {
  const query = useRiskExposure()
  const answer = query.data
  const legs = useRunLegs(answer && answer.activeRuns.length > 0 ? ANY_LIVE_LEG : undefined)
  const prices = useLivePrices(useMemo(() => exposureLegSymbols(answer, legs), [answer, legs]))
  const answeredAt = answerAsOf(query)
  const data = useMemo(() => (answer ? exposureWithTicks(answer, legs, prices, answeredAt) : answer), [answer, legs, prices, answeredAt])
  return data === answer ? query : ({ ...query, data } as UseQueryResult<RiskExposureResponse>)
}

// ---------- Connectors (data vendors and brokers) ----------

export function useProviders() {
  return useQuery({
    queryKey: ['providers', 'list'],
    queryFn: () => api.get<import('./types').Provider[]>('/api/Providers'),
    refetchInterval: 60_000,
  })
}

export function useProviderBindings() {
  return useQuery({
    queryKey: ['providers', 'bindings'],
    queryFn: () => api.get<import('./types').ProviderBinding[]>('/api/Providers/bindings'),
  })
}

export function useSaveProviderCredentials() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({
      providerKey,
      ...body
    }: {
      providerKey: string
      clientId: string
      secretKey: string
      redirectUri: string
    }) => api.put<{ message: string }>(`/api/Providers/${providerKey}/credentials`, body),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['providers'] })
      qc.invalidateQueries({ queryKey: ['broker'] })
    },
  })
}

/**
 * What of the caller's scripts is real money: every paper page's mark and every sell button's question read it.
 * The API refuses it to a view-only account, which can sell nothing.
 */
export function useLiveSummary() {
  const viewOnly = useViewOnly()
  return useQuery({
    queryKey: ['live-trading', 'summary'],
    queryFn: () => api.get<LiveSummary>('/api/LiveTrading/summary'),
    refetchInterval: 10_000,
    enabled: !viewOnly,
  })
}

/** What Trade → Live shows, for the pages that need one line of it (admin only). The same query, read less often. */
export function useLiveOverview(enabled = true) {
  return useQuery({
    queryKey: ['live-trading', 'overview'],
    queryFn: () => api.get<LiveOverview>('/api/LiveTrading/overview'),
    refetchInterval: 60_000,
    enabled,
  })
}

/** The summary while it can be trusted: a failed refresh makes it unknown again, never "paper only". */
export function useLiveSummaryNow(): LiveSummary | undefined {
  const summary = useLiveSummary()
  return summary.isError ? undefined : summary.data
}

export function useDisconnectProvider() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (providerKey: string) =>
      api.post<{ message: string }>(`/api/Providers/${providerKey}/disconnect`),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['providers'] })
      qc.invalidateQueries({ queryKey: ['broker'] })
    },
  })
}

/** What the platform is taking from one connector, item by item. Polled: it is the live picture. */
export function useProviderUsage(providerKey: string, enabled = true) {
  return useQuery({
    queryKey: ['providers', 'usage', providerKey],
    queryFn: () => api.get<import('./types').ProviderUsage>(`/api/Providers/${providerKey}/usage`),
    enabled: enabled && providerKey.length > 0,
    refetchInterval: 10_000,
  })
}

/**
 * The market-movers snapshot: gainers, losers, OI build-up and PCR in one
 * answer. The API caches it for 45 s (six SmartAPI calls go into it), so this
 * polls at the same pace rather than faster.
 */
export function useAngelMovers(expiry = 'NEAR') {
  return useQuery({
    queryKey: ['angel', 'movers', expiry],
    queryFn: () => api.get<import('./movers').MoversSnapshot>(`/api/Angel/movers?expiry=${expiry}`),
    refetchInterval: 45_000,
  })
}

/** Angel One's own status: what is configured, and whether a session is held. */
export function useAngelStatus(enabled = true) {
  return useQuery({
    queryKey: ['angel', 'status'],
    queryFn: () => api.get<import('./angel').AngelStatus>('/api/Angel/status'),
    enabled,
    refetchInterval: 30_000,
  })
}

/** Sign in and price one instrument — the proof that the credentials and the IP are right. */
export function useAngelTest() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body?: { forceLogin?: boolean }) =>
      api.post<import('./angel').AngelTestResult>('/api/Angel/test', body ?? {}),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['angel', 'status'] }),
  })
}

/** Upstox's sign-in, checked against Upstox's own profile. Off until the connector has a session. */
export function useUpstoxStatus(enabled = true) {
  return useQuery({
    queryKey: ['upstox', 'status'],
    queryFn: () => api.get<import('./upstox').UpstoxStatus>('/api/Upstox/status'),
    enabled,
    refetchInterval: 60_000,
  })
}

/** Funds, positions and holdings, read from Upstox when asked: four calls, never polled. */
export function useUpstoxAccount() {
  return useMutation({
    mutationFn: () => api.get<import('./upstox').UpstoxAccount>('/api/Upstox/account'),
  })
}

/** The Test API: app set up, today's token, and the profile from Upstox. One call to Upstox, when pressed. */
export function useUpstoxTest() {
  return useMutation({
    mutationFn: () => api.get<import('./upstox').UpstoxTestReport>('/api/Upstox/test'),
  })
}

/**
 * Which Upstox contract an order would name, checked for the contracts given,
 * or for NIFTY's at-the-money CE and PE on the desk's own chain. Reads the
 * day's contract list on the server; nothing is sent to the exchange.
 */
export function useUpstoxContractCheck() {
  return useMutation({
    mutationFn: async (wanted: ContractWanted[] | null): Promise<ContractCheck[]> => {
      const list = wanted ?? atmContracts(await api.get<OptionChain>('/api/OptionChain/view?underlying=NIFTY'))
      if (list.length === 0) throw new Error("The desk's NIFTY option chain has no contract to check right now. Type one below.")
      return Promise.all(
        list.map(async (w) => {
          try {
            return contractCheck(w, await api.get<UpstoxContract>(`/api/Upstox/instruments/resolve?symbol=${encodeURIComponent(w.symbol)}`))
          } catch (e) {
            if (e instanceof ApiError && e.status === 404) return contractCheck(w, null)
            throw e
          }
        }),
      )
    },
  })
}

/** Connects with a pasted access token, once Upstox has said whose it is. */
export function useUpstoxSaveToken() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (accessToken: string) =>
      api.post<import('./upstox').UpstoxTokenResult>('/api/Upstox/token', { accessToken }),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['upstox'] })
      qc.invalidateQueries({ queryKey: ['providers'] })
    },
  })
}

/** Whether Upstox orders could be sent now, and under which rules. Makes no call to Upstox. */
export function useUpstoxOrderReadiness(enabled = true) {
  return useQuery({
    queryKey: ['upstox', 'orders', 'readiness'],
    queryFn: () => api.get<import('./upstox').UpstoxOrderReadiness>('/api/Upstox/orders/readiness'),
    enabled,
    refetchInterval: 60_000,
  })
}

/** Today's Upstox orders and trades, read when asked. */
export function useUpstoxOrderBook() {
  return useMutation({
    mutationFn: () => api.get<import('./upstox').UpstoxOrderBook>('/api/Upstox/orders'),
  })
}

/** One real limit BUY of one lot, cancelled at once: the proof the order path works. */
export function useUpstoxTestOrder() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { symbol: string; limitPrice: number; confirm: string }) =>
      api.post<import('./upstox').UpstoxTestOrderResult>('/api/Upstox/orders/test', body),
    onSettled: () => qc.invalidateQueries({ queryKey: ['upstox', 'orders', 'readiness'] }),
  })
}

/** Cancels one open Upstox order. */
export function useUpstoxCancelOrder() {
  return useMutation({
    mutationFn: (orderId: string) =>
      api.post<{ ok: boolean; message?: string; error?: string }>(`/api/Upstox/orders/${encodeURIComponent(orderId)}/cancel`, {}),
  })
}

/** Dhan's automatic PIN + TOTP sign-in: set up or not, and what it last did. */
export function useDhanAutoSignIn(enabled = true) {
  return useQuery({
    queryKey: ['dhan', 'auto-sign-in'],
    queryFn: () => api.get<import('./dhanSignIn').DhanAutoSignInStatus>('/api/Dhan/auto-sign-in'),
    enabled,
    refetchInterval: 30_000,
  })
}

/**
 * The footprint of the NIFTY near-month future, built on the server from the
 * trades recorder's rows: every few seconds while the recorder runs, every half
 * minute on a trading day before it starts, once for a past day
 * (lib/footprint.ts, footprintPollMs). The bars stay on screen while another
 * session, bar size or row loads.
 */
export function useFootprint(query: import('./footprint').FootprintQuery, enabled = true) {
  return useQuery({
    queryKey: ['dhan', 'footprint', query.date, query.barMinutes, query.step, query.securityId],
    queryFn: () => api.get<import('./footprint').Footprint>(footprintPath(query)),
    enabled,
    placeholderData: keepPreviousData,
    refetchInterval: (q) => footprintPollMs(q.state.data, Date.now(), query.date),
  })
}

/** Sign Dhan in now with the PIN and a TOTP code; the session and usage panels follow. */
export function useDhanSignInNow() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<import('./dhanSignIn').DhanSignInNowResult>('/api/Dhan/auto-sign-in?trigger=console', {}),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['dhan', 'auto-sign-in'] })
      qc.invalidateQueries({ queryKey: ['providers'] })
    },
  })
}

export function useTestProvider() {
  return useMutation({
    mutationFn: (providerKey: string) =>
      api.post<import('./types').ProviderTestResult>(`/api/Providers/${providerKey}/test`),
  })
}

// ---------- Data vendors added from the console ----------

export function useDataVendors() {
  return useQuery({
    queryKey: ['providers', 'vendors'],
    queryFn: () => api.get<import('./types').DataVendor[]>('/api/Providers/vendors'),
  })
}

export function useCreateDataVendor() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: import('./types').SaveDataVendorInput) =>
      api.post<{ message: string }>('/api/Providers/vendors', input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['providers'] }),
  })
}

export function useDeleteDataVendor() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<{ message: string }>(`/api/Providers/vendors/${id}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['providers'] }),
  })
}

// ---------- Users v2 (admin) ----------

export function useUserAccounts() {
  return useQuery({
    queryKey: ['users', 'accounts'],
    queryFn: () => api.get<import('./types').UserAdmin[]>('/api/Users'),
  })
}

export function usePlatformModules() {
  return useQuery({
    queryKey: ['users', 'modules'],
    queryFn: () => api.get<import('./types').PlatformModuleInfo[]>('/api/Users/modules'),
    staleTime: Infinity,
  })
}

export function useUserRoles() {
  return useQuery({
    queryKey: ['users', 'roles'],
    queryFn: () => api.get<string[]>('/api/Users/roles'),
    staleTime: Infinity,
  })
}

export function useUpdateUser() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...input }: { id: number } & import('./types').UpdateUserInput) =>
      api.patch<import('./types').UserAdmin>(`/api/Users/${id}`, input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

export function useSetUserGrants() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, moduleKeys }: { id: number; moduleKeys: string[] }) =>
      api.put<import('./types').UserAdmin>(`/api/Users/${id}/grants`, { moduleKeys }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

export function useResetUserPassword() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, newPassword }: { id: number; newPassword: string }) =>
      api.post<{ message: string }>(`/api/Users/${id}/password`, { newPassword }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

export function useRevokeUserSessions() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.post<{ message: string }>(`/api/Users/${id}/revoke-sessions`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

// ---------- The trader's account at the simulated broker ----------
//
// The platform issues each trader an account at the simulated broker and reads
// it back through the back office, so these are reads of the broker's own
// numbers — never a balance the console kept for itself.

export function useTraderSimBroker() {
  return useQuery({
    queryKey: ['trader', 'simbroker'],
    queryFn: () => api.get<import('./types').TraderSimBrokerResponse>('/api/Trader/simbroker'),
    refetchInterval: 15_000,
  })
}

/** The trader's own credentials. A mutation, because asking is a deliberate act. */
export function useTraderSimBrokerCredentials() {
  return useMutation({
    mutationFn: () => api.post<import('./types').SimBrokerCredentials>('/api/Trader/simbroker/credentials', {}),
  })
}

// ---------- Traders' broker accounts, from the admin side ----------

export function useSimBrokerAccount(userId: number, enabled: boolean) {
  return useQuery({
    queryKey: ['simbroker', 'accounts', userId],
    queryFn: () => api.get<import('./types').SimBrokerAccountResponse>(`/api/SimBroker/accounts/${userId}`),
    enabled,
    refetchInterval: 20_000,
    // A broker that cannot be reached is worth saying once, not four times.
    retry: false,
  })
}

export function useIssueSimBrokerAccount() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ userId, openingFunds, name }: { userId: number; openingFunds: number; name?: string }) =>
      api.post<import('./types').SimBrokerAccountLink>(`/api/SimBroker/accounts/${userId}`, { openingFunds, name }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['simbroker'] }),
  })
}

/** Money in, or out with a negative amount. */
export function useSimBrokerFunds() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ userId, amount, reference }: { userId: number; amount: number; reference?: string }) =>
      api.post<import('./types').SimBrokerFunds>(`/api/SimBroker/accounts/${userId}/funds`, { amount, reference }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['simbroker'] }),
  })
}

export function useSimBrokerKillSwitch() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ userId, active, squareOff }: { userId: number; active: boolean; squareOff: boolean }) =>
      api.post<import('./types').SimBrokerKillSwitch>(`/api/SimBroker/accounts/${userId}/kill-switch`, { active, squareOff }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['simbroker'] }),
  })
}

export function useRevealSimBrokerCredentials() {
  return useMutation({
    mutationFn: (userId: number) =>
      api.post<import('./types').SimBrokerCredentials>(`/api/SimBroker/accounts/${userId}/credentials`, {}),
  })
}

/**
 * The market at a glance — indices, large caps, commodities — the same for
 * everyone, with each tile moved by its pushed price between answers (the
 * Desk, the status strip, the watchlist page and the chart all read it
 * here). With the socket up the answer is only asked for twice a minute: it
 * brings what a tick does not carry, the previous close and the day's open.
 */
export function useMarketPulse() {
  const connection = useLiveConnection()
  const query = useQuery({
    queryKey: ['market', 'pulse'],
    queryFn: stampSent(() => api.get<import('./types').MarketPulseResponse>('/api/MarketPulse')),
    structuralSharing: keepSentStamp,
    refetchInterval: livePoll(connection, 30_000, POLL_FAST),
  })
  const answer = query.data
  const answeredAt = answerAsOf(query)
  const symbols = useMemo(() => (answer?.groups ?? []).flatMap((g) => g.items.map((i) => i.symbol)), [answer])
  const prices = useLivePrices(symbols)
  const data = useMemo(() => (answer ? pulseWithTicks(answer, prices, answeredAt) : answer), [answer, prices, answeredAt])
  useRefetchWhenBehind(answer ? pulseBehind(answer, prices, answeredAt) : false, query.refetch)
  return { ...query, data }
}

/**
 * The first pushes of a session land on yesterday's answer, which they are
 * not laid over (its high, low and previous close are the last session's):
 * ask for today's at once rather than at the next poll, at most every 10 s.
 */
function useRefetchWhenBehind(behind: boolean, refetch: () => Promise<unknown>): void {
  const askedAt = useRef(0)
  useEffect(() => {
    if (!behind || Date.now() - askedAt.current < 10_000) return
    askedAt.current = Date.now()
    void refetch()
  }, [behind, refetch])
}

const myWatchlistQuery = {
  queryKey: ['watchlist', 'me'] as const,
  queryFn: stampSent(() => api.get<import('./types').MyWatchlistItem[]>('/api/Watchlist/me')),
  structuralSharing: keepSentStamp,
}

/** The viewer's list; its rows' prices are pushed on the page that shows them, so the socket slows the poll. */
export function useMyWatchlist() {
  return useQuery({ ...myWatchlistQuery, refetchInterval: livePoll(useLiveConnection(), 30_000, POLL_FAST) })
}

/**
 * The viewer's list as the Watchlist page shows it: each row moved to its
 * newer pushed price (price, the day's range, the quote's age), and asked for
 * again at once when those prices are from a later day than the rows. With
 * the socket up the list is read only twice a minute, so at the open every
 * row showed yesterday's price for up to 30 s while the pulse above it,
 * which asked again, moved.
 */
export function useMyWatchlistLive() {
  const query = useMyWatchlist()
  const answer = query.data
  const answeredAt = answerAsOf(query)
  const symbols = useMemo(() => (answer ?? []).map((w) => w.symbol), [answer])
  const prices = useLivePrices(symbols)
  const rows = useMemo(() => (answer ? watchlistWithTicks(answer, prices, answeredAt) : answer), [answer, prices, answeredAt])
  useRefetchWhenBehind(answer ? watchlistBehind(answer, prices, answeredAt) : false, query.refetch)
  return { query, rows }
}

export function useAddToMyWatchlist() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (symbol: string) => api.post<{ message: string }>('/api/Watchlist/me', { symbol }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist', 'me'] }),
  })
}

export function useRemoveFromMyWatchlist() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (symbol: string) =>
      api.delete<{ message: string }>(`/api/Watchlist/me/${encodeURIComponent(symbol)}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist', 'me'] }),
  })
}

export function useResetMyWatchlist() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/Watchlist/me/reset'),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['watchlist', 'me'] }),
  })
}

// ---------- Strategy packages (admin) ----------

export function useStrategyPackages() {
  return useQuery({
    queryKey: ['packages', 'list'],
    queryFn: () => api.get<import('./types').StrategyPackage[]>('/api/StrategyPackages'),
  })
}

export function useStrategyCatalogNames() {
  return useQuery({
    queryKey: ['packages', 'catalog'],
    queryFn: () =>
      api.get<import('./types').StrategyCatalogName[]>('/api/StrategyPackages/catalog'),
    staleTime: 60_000,
  })
}

export function useCreateStrategyPackage() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: import('./types').SaveStrategyPackageInput) =>
      api.post<import('./types').StrategyPackage>('/api/StrategyPackages', input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['packages'] }),
  })
}

export function useUpdateStrategyPackage() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...input }: { id: number } & import('./types').SaveStrategyPackageInput) =>
      api.put<import('./types').StrategyPackage>(`/api/StrategyPackages/${id}`, input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['packages'] }),
  })
}

export function useSetPackageStrategies() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, strategyNames }: { id: number; strategyNames: string[] }) =>
      api.put<import('./types').StrategyPackage>(`/api/StrategyPackages/${id}/strategies`, {
        strategyNames,
      }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['packages'] }),
  })
}

export function useDeleteStrategyPackage() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<{ message: string }>(`/api/StrategyPackages/${id}`),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['packages'] })
      qc.invalidateQueries({ queryKey: ['users'] })
    },
  })
}

export function useSetUserStrategyGrants() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, strategyNames }: { id: number; strategyNames: string[] }) =>
      api.put<{ message: string }>(`/api/Users/${id}/strategy-grants`, { strategyNames }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['users'] }),
  })
}

// ---------- Invites ----------

export function useInvites() {
  return useQuery({
    queryKey: ['invites'],
    queryFn: () => api.get<import('./types').UserInvite[]>('/api/Invites'),
  })
}

export function useCreateInvite() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (input: {
      email: string
      suggestedUserName?: string
      /** "Trader" (the default) or "Viewer": a view-only account takes no grants and no package. */
      role?: 'Trader' | 'Viewer'
      moduleKeys: string[]
      strategyPackageId: number | null
      validDays: number
    }) => api.post<import('./types').CreatedInvite>('/api/Invites', input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['invites'] }),
  })
}

export function useRevokeInvite() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.post<{ message: string }>(`/api/Invites/${id}/revoke`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['invites'] }),
  })
}

// ---------- Activity log (admin) ----------

export interface ActivityLogFilters {
  userId?: number | null
  module?: string
  action?: string
  succeeded?: boolean
  search?: string
  limit?: number
}

export function useActivityLog(filters: ActivityLogFilters) {
  const params = new URLSearchParams()
  if (filters.userId != null) params.set('userId', String(filters.userId))
  if (filters.module) params.set('module', filters.module)
  if (filters.action) params.set('action', filters.action)
  if (filters.succeeded != null) params.set('succeeded', String(filters.succeeded))
  if (filters.search) params.set('search', filters.search)
  params.set('limit', String(filters.limit ?? 200))

  return useQuery({
    queryKey: ['activity', 'log', params.toString()],
    queryFn: () => api.get<import('./types').ActivityLogPage>(`/api/ActivityLog?${params}`),
    refetchInterval: 15_000,
  })
}

export function useActivityFacets() {
  return useQuery({
    queryKey: ['activity', 'facets'],
    queryFn: () => api.get<import('./types').ActivityLogFacets>('/api/ActivityLog/facets'),
    refetchInterval: 30_000,
  })
}

export function useActivityUserSummary(userId: number | null) {
  return useQuery({
    queryKey: ['activity', 'user', userId],
    queryFn: () =>
      api.get<import('./types').ActivityUserSummary>(`/api/ActivityLog/users/${userId}/summary`),
    enabled: userId != null,
  })
}


// --- option chain ------------------------------------------------------------

/**
 * One strike through the session — the OI-change curves. `fromUtc` is the
 * session's start: without it the answer is every capture of the expiry,
 * a week of a weekly's days laid end to end.
 */
export function useOptionChainSeries(
  underlying: string,
  strike: number | null,
  expiry?: string,
  toUtc?: string,
  fromUtc?: string,
) {
  return useQuery({
    queryKey: ['optionChainSeries', underlying, strike, expiry ?? null, toUtc ?? null, fromUtc ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying, strike: String(strike) })
      if (expiry) params.set('expiry', expiry)
      if (fromUtc) params.set('fromUtc', fromUtc)
      if (toUtc) params.set('toUtc', toUtc)
      return api.get<OptionChainSeries>(`/api/OptionChain/series?${params}`)
    },
    enabled: Boolean(underlying) && strike != null && strike > 0,
    refetchInterval: toUtc ? false : POLL_SLOW,
    placeholderData: keepPreviousData,
  })
}

/**
 * The expiries recorded for the underlying on one IST day (the newest
 * capture's day when none is given), with how often each was captured. The set
 * is fixed from the session's first round, so it is asked for again only every
 * five minutes, in case a recorder started late.
 */
export function useOptionChainRecordedExpiries(underlying: string, day?: string) {
  return useQuery({
    queryKey: ['optionChainRecordedExpiries', underlying, day ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying })
      if (day) params.set('day', day)
      return api.get<import('./types').OptionChainRecordedExpiries>(`/api/OptionChain/expiries/recorded?${params}`)
    },
    enabled: Boolean(underlying),
    staleTime: 60_000,
    refetchInterval: 300_000,
    placeholderData: keepPreviousData,
  })
}

/**
 * The IST days the underlying's chain was recorded on, newest first: what the
 * chain's day picker lists. Only a new session changes it, and the API keeps
 * it for two minutes, so it is asked for again every five.
 */
export function useOptionChainRecordedDays(underlying: string) {
  return useQuery({
    queryKey: ['optionChainRecordedDays', underlying],
    queryFn: () =>
      api.get<import('./types').OptionChainRecordedDays>(`/api/OptionChain/days/recorded?${new URLSearchParams({ underlying })}`),
    enabled: Boolean(underlying),
    staleTime: 60_000,
    refetchInterval: 300_000,
    placeholderData: keepPreviousData,
  })
}

/**
 * The live chain view: the newest capture with fresh live quotes overlaid and
 * the header strip. Polls every 3 s while the underlying's market is open and
 * every 60 s otherwise; a replay (`asOfUtc`) never changes, so it never polls.
 */
/**
 * Open paper positions on the underlying's contracts — live strategy legs and
 * manual trades, never a backtest's — polled with the chain so a new fill
 * shows within seconds.
 */
function chainPositionsQuery(underlying: string) {
  return {
    queryKey: ['optionChainPositions', underlying] as const,
    // Stamped with when it was asked (lib/asOf.ts): the panel re-prices its legs from pushes.
    queryFn: stampSent(() =>
      api.get<import('./types').OptionChainPosition[]>(
        `/api/OptionChain/positions?${new URLSearchParams({ underlying, mode: 'LivePaper' })}`,
      ),
    ),
    structuralSharing: keepSentStamp,
    enabled: Boolean(underlying),
  }
}

/**
 * Every 3 s in the session without the socket, as before. With it each held
 * leg's price is pushed and a fill, a close or a carry arrives as a desk
 * event (['optionChainPositions'] is in their keys), so the list is read
 * every 15 s as a safety net.
 */
export function useOptionChainPositions(underlying: string, live: boolean) {
  const connection = useLiveConnection()
  return useQuery({
    ...chainPositionsQuery(underlying),
    refetchInterval: live ? livePoll(connection, 15_000, 3_000) : 30_000,
    placeholderData: keepPreviousData,
  })
}

/**
 * The chain page's held legs with each mark and P&L moved to its newer
 * pushed price (liveMarks.chainPositionsWithTicks), so the panel's rows and
 * its total move with the chain beside them.
 */
export function useRepricedChainPositions(
  positions: import('./types').OptionChainPosition[],
  answeredAtMs: number,
): import('./types').OptionChainPosition[] {
  const prices = useLivePrices(useMemo(() => positions.map((p) => p.symbol), [positions]))
  return useMemo(() => chainPositionsWithTicks(positions, prices, answeredAtMs), [positions, prices, answeredAtMs])
}

function chainViewQuery(underlying: string, expiry?: string, asOfUtc?: string) {
  return {
    queryKey: ['optionChainView', underlying, expiry ?? null, asOfUtc ?? null] as const,
    queryFn: stampSent(() => {
      const params = new URLSearchParams({ underlying })
      if (expiry) params.set('expiry', expiry)
      if (asOfUtc) params.set('asOfUtc', asOfUtc)
      return api.get<OptionChain>(`/api/OptionChain/view?${params}`)
    }),
    structuralSharing: keepSentStamp,
    enabled: Boolean(underlying),
  }
}

export function useOptionChainView(underlying: string, expiry?: string, asOfUtc?: string) {
  return useQuery({
    ...chainViewQuery(underlying, expiry, asOfUtc),
    refetchInterval: (query) => (asOfUtc ? false : query.state.data?.header?.marketOpen ? 3_000 : 60_000),
    placeholderData: keepPreviousData,
  })
}

/**
 * The flow chart's session (admin only): the index in candles with the chain
 * and the future under each. Polled every 15 s while the session is open; a
 * finished day is asked once.
 */
export function useOptionFlow(underlying: string, day: string | null, tf: FlowTimeframe) {
  return useQuery({
    queryKey: ['optionFlow', underlying, day ?? 'today', tf] as const,
    queryFn: () => {
      const params = new URLSearchParams({ underlying, tf: String(tf) })
      if (day) params.set('day', day)
      return api.get<FlowSession>(`/api/OptionChain/flow?${params}`)
    },
    enabled: Boolean(underlying),
    refetchInterval: (query: { state: { data?: FlowSession } }) => sessionPollMs(day, query.state.data?.live, Date.now()),
    placeholderData: keepPreviousData,
  })
}

/** The near future's one-minute bars over the last few sessions, for the volume profile page. */
export function useVolumeProfile(underlying: string, day: string | null, sessions: number) {
  return useQuery({
    queryKey: ['volumeProfile', underlying, day ?? 'today', sessions] as const,
    queryFn: () => {
      const params = new URLSearchParams({ underlying, sessions: String(sessions) })
      if (day) params.set('day', day)
      return api.get<VpResponse>(`/api/OptionChain/volume-profile?${params}`)
    },
    enabled: Boolean(underlying),
    refetchInterval: (query: { state: { data?: VpResponse } }) => sessionPollMs(day, query.state.data?.live, Date.now()),
    placeholderData: keepPreviousData,
  })
}

/** The volume zones of one future on a day, at a moment (`at`, IST "11:00") or at the latest; polled while the day is on. */
export function useVolumeZones(q: { underlying: string; day: string | null; symbol: string | null; at: string | null; mode: ZoneMode; timeframe: number }, options: { enabled: boolean; live: boolean }) {
  return useQuery({
    queryKey: ['volumeZones', q.underlying, q.day, q.symbol, q.at, q.mode, q.timeframe] as const,
    queryFn: () => {
      const params = new URLSearchParams({ underlying: q.underlying, mode: q.mode, timeframe: String(q.timeframe) })
      if (q.day) params.set('day', q.day)
      if (q.symbol) params.set('symbol', q.symbol)
      if (q.at) params.set('at', q.at)
      return api.get<VolumeZones>(`/api/OptionChain/volume-zones?${params}`)
    },
    enabled: options.enabled,
    refetchInterval: q.at ? false : () => sessionPollMs(q.day, options.live, Date.now()),
  })
}

/** The session's trend — spot, total OI and PCR per capture. */
export function useOptionChainTrend(underlying: string, expiry?: string, toUtc?: string, marketOpen?: boolean) {
  return useQuery({
    queryKey: ['optionChainTrend', underlying, expiry ?? null, toUtc ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying })
      if (expiry) params.set('expiry', expiry)
      if (toUtc) params.set('toUtc', toUtc)
      return api.get<import('./types').OptionChainTrend>(`/api/OptionChain/trend?${params}`)
    },
    enabled: Boolean(underlying),
    // Captures arrive once a minute; asking more often only repeats the answer.
    refetchInterval: toUtc ? false : marketOpen ? 30_000 : 120_000,
    placeholderData: keepPreviousData,
  })
}

// --- straddle & IV -------------------------------------------------------------

function straddleQuery(underlying: string, date: string | null) {
  return {
    queryKey: ['straddle', underlying, date] as const,
    queryFn: () => {
      const params = new URLSearchParams({ underlying })
      if (date) params.set('date', date)
      return api.get<StraddleSeries>(`/api/Straddle?${params}`)
    },
    enabled: Boolean(underlying),
  }
}

/**
 * One session's ATM straddle; no date is today (or the newest recorded day
 * before today's first capture). A past session cannot change and is read
 * once. Today's is asked for twice a minute while the market is open (the
 * recorder captures once a minute) and every two minutes after.
 */
export function useStraddleSeries(underlying: string, date: string | null) {
  return useQuery({
    ...straddleQuery(underlying, date),
    staleTime: (query) => (query.state.data && !query.state.data.isToday ? Infinity : 0),
    refetchInterval: (query) => {
      const data = query.state.data
      if (data && !data.isToday) return false
      return data?.marketOpen ? 30_000 : 120_000
    },
  })
}

/** Module-level, so the combined list is the same array until an answer changes. */
const sessionAnswers = (results: UseQueryResult<StraddleSeries>[]) => results.map((r) => r.data)

/** Past sessions laid over the chosen one, in the order asked: closed days, each read once. */
export function useStraddleSessions(underlying: string, dates: readonly string[]): (StraddleSeries | undefined)[] {
  return useQueries({
    queries: dates.map((date) => ({ ...straddleQuery(underlying, date), staleTime: Infinity })),
    combine: sessionAnswers,
  })
}

/** The ATM IV by day and the current value's rank: a minute apart in the session, ten after it. */
export function useIvHistory(underlying: string, marketOpen: boolean) {
  return useQuery({
    queryKey: ['straddleIvHistory', underlying],
    queryFn: () => api.get<IvHistory>(`/api/Straddle/iv-history?underlying=${encodeURIComponent(underlying)}`),
    enabled: Boolean(underlying),
    refetchInterval: marketOpen ? 60_000 : 600_000,
  })
}


// --- option chain poller -----------------------------------------------------
//
// Python is the FYERS fallback; the aggregate health also reads Dhan's recorder.

export function useChainHealth() {
  return useQuery({
    queryKey: ['chainHealth'],
    queryFn: () => api.get<import('./chainHealth').OptionChainHealth>('/api/OptionChain/health'),
    refetchInterval: POLL_SLOW,
  })
}

export function useChainPollerStatus() {
  return useQuery({
    queryKey: ['chainPoller', 'status'],
    queryFn: () => api.get<ChainPollerStatus>('/api/OptionChain/poller/status'),
    refetchInterval: POLL_SLOW,
  })
}

export function useStartChainPoller() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/OptionChain/poller/start'),
    onSuccess: () => Promise.all([qc.invalidateQueries({ queryKey: ['chainPoller'] }), qc.invalidateQueries({ queryKey: ['chainHealth'] })]),
  })
}

export function useStopChainPoller() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/OptionChain/poller/stop'),
    onSuccess: () => Promise.all([qc.invalidateQueries({ queryKey: ['chainPoller'] }), qc.invalidateQueries({ queryKey: ['chainHealth'] })]),
  })
}

export function useChainPollerLogs(take = 200) {
  return useQuery({
    queryKey: ['chainPoller', 'logs', take],
    queryFn: () => api.get<string[]>(`/api/OptionChain/poller/logs?take=${take}`),
    refetchInterval: POLL_SLOW,
  })
}

// ---------------------------------------------------------------------------
// Symbol masters (Data module)
// ---------------------------------------------------------------------------

/**
 * The FYERS symbol masters and the refresh job. Polls every 3 s while a
 * refresh runs so the page follows it master by master; the job is
 * server-side and survives the tab being closed.
 */
export function useInstrumentMasters() {
  return useQuery({
    queryKey: ['instruments', 'masters'],
    queryFn: () => api.get<InstrumentMastersResponse>('/api/Instruments/masters'),
    refetchInterval: (query) => (query.state.data?.job.isRunning ? 3_000 : false),
    staleTime: 10_000,
  })
}

/** Download the latest masters from FYERS and import them (admin). 409 when one is already running. */
export function useRefreshInstrumentMasters() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ message: string }>('/api/Instruments/masters/refresh', {}),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['instruments'] })
    },
  })
}

// ---------------------------------------------------------------------------
// Market factors: participant positioning, futures build-up, global cues, events.
// ---------------------------------------------------------------------------

/** FII/DII cash and participant-wise index positions; NSE posts them once each evening. */
export function useMarketFlows(days = 20) {
  return useQuery({
    queryKey: ['marketFactors', 'flows', days],
    queryFn: () => api.get<import('./factors').MarketFlows>(`/api/MarketFactors/flows?days=${days}`),
    refetchInterval: 300_000,
  })
}

/** Index futures build-up, daily and live against the last close; the live part moves with the feed. */
export function useMarketFutures(days = 10) {
  return useQuery({
    queryKey: ['marketFactors', 'futures', days],
    queryFn: () => api.get<import('./factors').MarketFutures>(`/api/MarketFactors/futures?days=${days}`),
    refetchInterval: 15_000,
  })
}

/** GIFT Nifty and overseas markets; the API shares one snapshot and refreshes it every two minutes. */
export function useGlobalCues() {
  return useQuery({
    queryKey: ['marketFactors', 'global'],
    queryFn: () => api.get<import('./factors').GlobalCues>('/api/MarketFactors/global'),
    refetchInterval: 120_000,
  })
}

export function useMarketEvents(from?: string, to?: string) {
  return useQuery({
    queryKey: ['marketFactors', 'events', from ?? null, to ?? null],
    queryFn: () => {
      const params = new URLSearchParams()
      if (from) params.set('from', from)
      if (to) params.set('to', to)
      const query = params.toString()
      return api.get<import('./factors').MarketEvents>(`/api/MarketFactors/events${query ? `?${query}` : ''}`)
    },
    refetchInterval: 600_000,
  })
}

export function useAddMarketEvent() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: import('./factors').SaveMarketEvent) =>
      api.post<import('./factors').MarketEvent>('/api/MarketFactors/events', body),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['marketFactors', 'events'] }),
  })
}

export function useDeleteMarketEvent() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<void>(`/api/MarketFactors/events/${id}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['marketFactors', 'events'] }),
  })
}

/** Fetch NSE's missing evening files now (admin). */
export function useSyncMarketFactors() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<{ lines: string[] }>('/api/MarketFactors/sync?sessions=20'),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['marketFactors', 'flows'] })
      qc.invalidateQueries({ queryKey: ['marketFactors', 'futures'] })
    },
  })
}

// ---------------------------------------------------------------------------
// Mutual funds: AMFI's scheme master and NAVs, coverage first.
// ---------------------------------------------------------------------------

/** What is stored: schemes by plan, option, category and AMC, the NAV range, the last sync and the backfill. */
export function useMutualFundCoverage() {
  return useQuery({
    queryKey: ['mutualFunds', 'coverage'],
    queryFn: () => api.get<import('./mutualFunds').MutualFundCoverage>('/api/MutualFunds/coverage'),
    // The NAVs change once a night; a running backfill moves every minute or two.
    refetchInterval: 60_000,
  })
}

import type {
  MutualFundCompare,
  MutualFundExplore,
  MutualFundNavResponse,
  MutualFundJob,
  MutualFundJobResponse,
  MutualFundReport,
  MutualFundScheme,
  MutualFundTypeFunds,
  MutualFundTypes,
} from './mutualFunds'

/** A 400 or 404 is the API's answer about the request itself (an unknown scheme, a bad list): asking again changes nothing. */
function retryUnlessRefused(failureCount: number, error: Error): boolean {
  const status = (error as { status?: number } | null)?.status
  if (status === 400 || status === 401 || status === 403 || status === 404) return false
  return failureCount < 2
}

export interface MutualFundSchemeFilter {
  /** "direct", "regular" or "unknown". */
  plan?: string
  /** "growth", "idcw", "other" or "unknown". */
  option?: string
  active?: boolean
  take?: number
}

/**
 * Schemes whose name or AMC contains the text, or whose code or ISIN it is;
 * active ones first. Asks nothing under two characters; the caller debounces.
 */
export function useMutualFundSchemes(search: string, filter: MutualFundSchemeFilter = {}) {
  const text = search.trim()
  const params = new URLSearchParams({ search: text, take: String(filter.take ?? 50) })
  if (filter.plan) params.set('plan', filter.plan)
  if (filter.option) params.set('option', filter.option)
  if (filter.active != null) params.set('active', String(filter.active))
  const qs = params.toString()
  return useQuery({
    queryKey: ['mutualFunds', 'schemes', qs],
    queryFn: () => api.get<MutualFundScheme[]>(`/api/MutualFunds/schemes?${qs}`),
    enabled: text.length >= 2,
    // The previous answer stays on screen while the next one loads, so the table does not blink per keystroke.
    placeholderData: keepPreviousData,
    staleTime: 5 * 60_000,
  })
}

/** One scheme's fund report, to its latest NAV day or to `asOf` (yyyy-MM-dd). Its figures change once a night. */
export function useMutualFundReport(code: number | null, asOf?: string | null) {
  return useQuery({
    queryKey: ['mutualFunds', 'report', code, asOf ?? null],
    queryFn: () =>
      api.get<MutualFundReport>(`/api/MutualFunds/${code}/report${asOf ? `?asOf=${encodeURIComponent(asOf)}` : ''}`),
    enabled: code != null && code > 0,
    staleTime: 10 * 60_000,
    retry: retryUnlessRefused,
  })
}

/** Two to four schemes' reports, all ending on their common NAV day. */
export function useMutualFundCompare(codes: readonly number[]) {
  const list = codes.join(',')
  return useQuery({
    queryKey: ['mutualFunds', 'compare', list],
    queryFn: () => api.get<MutualFundCompare>(`/api/MutualFunds/compare?codes=${list}`),
    enabled: codes.length >= 2 && codes.length <= 4,
    staleTime: 10 * 60_000,
    retry: retryUnlessRefused,
  })
}

/**
 * The fund explorer: every active growth and IDCW scheme with its figures from
 * the nightly ranking, filtered, sorted and paged by the API. `query` is
 * exploreQuery(state); the figures change once a night.
 */
export function useMutualFundExplore(query: string) {
  return useQuery({
    queryKey: ['mutualFunds', 'explore', query],
    queryFn: () => api.get<MutualFundExplore>(`/api/MutualFunds/explore?${query}`),
    placeholderData: keepPreviousData,
    staleTime: 5 * 60_000,
    retry: retryUnlessRefused,
  })
}

/**
 * Every fund type with its median direct growth fund's past figures (the
 * nightly ranking's): what Start here and Fund types read. Once a night.
 */
export function useMutualFundTypes() {
  return useQuery({
    queryKey: ['mutualFunds', 'types'],
    queryFn: () => api.get<MutualFundTypes>('/api/MutualFunds/types'),
    staleTime: 10 * 60_000,
    retry: retryUnlessRefused,
  })
}

/** A fund type's funds by the API's one fixed rule (direct, growth, 5 years old, no lock-in, lowest yearly cost first). */
export function useMutualFundTypeFunds(typeId: string | null, take = 3) {
  return useQuery({
    queryKey: ['mutualFunds', 'typeFunds', typeId, take],
    queryFn: () => api.get<MutualFundTypeFunds>(`/api/MutualFunds/types/${encodeURIComponent(typeId ?? '')}/funds?take=${take}`),
    enabled: !!typeId,
    staleTime: 10 * 60_000,
    retry: retryUnlessRefused,
  })
}

/**
 * One scheme's whole stored NAV history, oldest first (about 250 rows a year,
 * from April 2006 at most): what the calculators work on, so a new start day
 * is worked out at once with nothing asked again.
 */
export function useMutualFundNavs(code: number | null) {
  return useQuery({
    queryKey: ['mutualFunds', 'nav', code],
    queryFn: () => api.get<MutualFundNavResponse>(`/api/MutualFunds/${code}/nav`),
    enabled: code != null && code > 0,
    staleTime: 10 * 60_000,
    retry: retryUnlessRefused,
  })
}

/**
 * Run a fund-report job now (admin; the API decides who may): it starts at
 * once outside market hours, else after the close. The coverage then shows
 * the run, or the request waiting for its turn.
 */
export function useRunMutualFundJob() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (job: MutualFundJob) => api.post<MutualFundJobResponse>(`/api/MutualFunds/analytics/${job}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['mutualFunds', 'coverage'] }),
  })
}

// ---------- Sentinel incidents (admin) ----------

import { historyQuery, incidentsQuery, readIncidentHistory, readIncidentList } from './incidents'
import type { IncidentFilters } from './incidents'
import type { IncidentNotes, IncidentSummary } from './types'

/**
 * What Sentinel found. Every 15 s: its health agent checks every 30 s and the
 * others every 60 s, so a new incident shows here within one of their checks.
 */
export function useIncidents(filters: IncidentFilters) {
  const qs = incidentsQuery(filters)
  return useQuery({
    queryKey: ['incidents', 'list', qs],
    queryFn: async () => readIncidentList(await api.get<unknown>(`/api/Incidents?${qs}`)),
    refetchInterval: 15_000,
  })
}

/** Live incidents counted by severity — the page header. */
export function useIncidentSummary() {
  return useQuery({
    queryKey: ['incidents', 'summary'],
    queryFn: () => api.get<IncidentSummary>('/api/Incidents/summary'),
    refetchInterval: 15_000,
  })
}

/**
 * "Someone is on it": the incident stays live, with a name and a time against it.
 *
 * The list is re-read on failure as well as success: the usual failure is a
 * 409 because Sentinel resolved the row first, and the row on screen should
 * show that now rather than keep offering buttons until the next poll.
 */
export function useAcknowledgeIncident() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.post<unknown>(`/api/Incidents/${id}/acknowledge`),
    onSettled: () => qc.invalidateQueries({ queryKey: ['incidents'] }),
  })
}

/**
 * Closes it now, with what caused it and what was done when the form has them
 * (sent in the same request, so a refused resolve stores no notes either). If
 * the condition is still there, Sentinel opens a new incident on its next
 * check and alerts again. Re-reads on failure too (see
 * {@link useAcknowledgeIncident}).
 */
export function useResolveIncident() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, notes }: { id: number; notes?: IncidentNotes }) =>
      api.post<unknown>(`/api/Incidents/${id}/resolve`, notes),
    onSettled: () => qc.invalidateQueries({ queryKey: ['incidents'] }),
  })
}

/**
 * Writes or corrects an incident's root cause, what was done, and the fix
 * reference — open or resolved. Re-reads the list and the history either way:
 * a 409 means Sentinel changed the row while the form was open.
 */
export function useIncidentNotes() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, notes }: { id: number; notes: IncidentNotes }) =>
      api.post<unknown>(`/api/Incidents/${id}/notes`, notes),
    onSettled: () => qc.invalidateQueries({ queryKey: ['incidents'] }),
  })
}

/**
 * Every problem of the last `days` days, one row per fingerprint with its
 * episodes. Once a minute: it is for looking back, and a new episode is on the
 * live list first.
 */
export function useIncidentHistory(days: number) {
  const qs = historyQuery(days)
  return useQuery({
    queryKey: ['incidents', 'history', qs],
    queryFn: async () => readIncidentHistory(await api.get<unknown>(`/api/Incidents/history?${qs}`)),
    refetchInterval: 60_000,
  })
}

// ---------- Sentinel desk checkups (admin) ----------

import { WAIT_POLL_MS, checkupsQuery, readCheckupLatest, readCheckupList } from './checkup'
import type { CheckupDetail, CheckupRunAnswer } from './checkup'

/**
 * The newest finished checkup, the one in progress, and when the desk was last
 * checked. Once a minute; every 5 s while the page waits for a checkup it
 * asked for (`waiting`) or one is in progress, so the report shows as soon as
 * Sentinel writes it. Pending lasts ten minutes at most, so neither can poll
 * fast for long.
 */
export function useCheckupLatest(waiting = false) {
  return useQuery({
    queryKey: ['checkups', 'latest'],
    queryFn: async () => readCheckupLatest(await api.get<unknown>('/api/Checkups/latest')),
    refetchInterval: (query) => (waiting || query.state.data?.pending ? WAIT_POLL_MS : 60_000),
  })
}

/** The last `take` checkups, newest first, each with its items counted; at the latest's pace while one is on its way. */
export function useCheckups(take: number, fast = false) {
  const qs = checkupsQuery(take)
  return useQuery({
    queryKey: ['checkups', 'list', qs],
    queryFn: async () => readCheckupList(await api.get<unknown>(`/api/Checkups?${qs}`)),
    refetchInterval: fast ? WAIT_POLL_MS : 60_000,
  })
}

/**
 * One checkup in full, for the history's `?id=`; not fetched without an id. A
 * finished report never changes, so only one still in progress is re-read.
 */
export function useCheckup(id: number | null) {
  return useQuery({
    queryKey: ['checkups', 'detail', id],
    queryFn: () => api.get<CheckupDetail>(`/api/Checkups/${id}`),
    enabled: id != null,
    refetchInterval: (query) => {
      const status = query.state.data?.status
      return status === 'requested' || status === 'running' ? WAIT_POLL_MS : false
    },
  })
}

/**
 * Asks Sentinel for a checkup now. The answer is the checkup to wait for: a new
 * request, or the one already pending. Re-reads either way, so the page shows
 * the pending checkup at once.
 */
export function useRunCheckup() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => api.post<CheckupRunAnswer>('/api/Checkups/run'),
    onSettled: () => qc.invalidateQueries({ queryKey: ['checkups'] }),
  })
}

// ---------- Analysis: forecasts with proof ----------

import { forecastsQuery, readForecastList, readForecastModels, readScoreboard } from './analysis'
import type { ForecastFilters } from './analysis'

/**
 * `VITE_ANALYSIS_MOCK=1 npm run dev` answers the Forecasts endpoints from
 * lib/analysis.fixture.ts, so the Analysis page can be reviewed before the API
 * has them. `import.meta.env.DEV` is the literal `false` in a production
 * build, so this branch — and the fixture's chunk with it — is dropped there.
 */
const ANALYSIS_MOCK = import.meta.env.DEV && import.meta.env.VITE_ANALYSIS_MOCK === '1'

/**
 * A 404 means this server has no Forecasts API yet: retrying it only keeps
 * the page on "Reading…" for a few seconds before it can say so. Other
 * failures keep the app's usual two retries (401/403 never retry, as there).
 */
function forecastsRetry(failureCount: number, error: unknown): boolean {
  const status = (error as { status?: number } | null)?.status
  if (status === 401 || status === 403 || status === 404) return false
  return failureCount < 2
}

async function forecastsGet(path: string): Promise<unknown> {
  if (ANALYSIS_MOCK) {
    const { fixtureResponse } = await import('./analysis.fixture')
    return fixtureResponse(path)
  }
  return api.get<unknown>(path)
}

/**
 * Issued forecasts, newest session first. Every 60 s: forecasts arrive once
 * at 08:50 IST and are scored once after 15:50, so a minute is plenty.
 */
export function useForecasts(filters: ForecastFilters) {
  const qs = forecastsQuery(filters)
  return useQuery({
    queryKey: ['forecasts', 'list', qs],
    queryFn: async () => readForecastList(await forecastsGet(`/api/Forecasts${qs ? `?${qs}` : ''}`)),
    refetchInterval: 60_000,
    retry: forecastsRetry,
  })
}

/** Each model version's live record against its baseline, per index and across all. */
export function useForecastScoreboard() {
  return useQuery({
    queryKey: ['forecasts', 'scoreboard'],
    queryFn: async () => readScoreboard(await forecastsGet('/api/Forecasts/scoreboard')),
    refetchInterval: 60_000,
    retry: forecastsRetry,
  })
}

/** The registered model versions, with the backtest each was registered with. */
export function useForecastModels() {
  return useQuery({
    queryKey: ['forecasts', 'models'],
    queryFn: async () => readForecastModels(await forecastsGet('/api/Forecasts/models')),
    refetchInterval: 60_000,
    retry: forecastsRetry,
  })
}

// ---------- Deploys (admin) ----------

import type {
  DeployHistory,
  IntelAnnouncement,
  IntelBoardMeeting,
  IntelBreadthDay,
  IntelDailyBar,
  IntelHeadline,
  IntelPage,
  IntelSnapshot,
} from './types'

/**
 * What this machine did with the last pushes. Every 10 s on the Deployments
 * page, often enough that watching a deploy land feels live; the Desk, open
 * all day, asks once a minute.
 */
export function useDeployHistory(pollMs = 10_000, enabled = true) {
  return useQuery({
    queryKey: ['deploy', 'history'],
    queryFn: () => api.get<DeployHistory>('/api/Deploy/history?limit=20'),
    enabled,
    refetchInterval: pollMs,
  })
}

// ---------- Market intelligence (market-data grant) ----------

/**
 * What the market-intelligence recorders stored: headlines and filings (with
 * the local model's reading once scored), board meetings, the morning
 * snapshots of GIFT Nifty and overseas markets, their daily bars, and NSE
 * breadth. The API serves these reads to admins and to traders holding the
 * market-data grant; every hook takes `enabled`, so a console without the
 * grant never asks.
 */
const INTEL_TAKE = 60

/** Headlines first seen since `from` (an IST date), newest first. The recorder polls its feeds every few minutes. */
export function useIntelNews(from: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'news', from],
    queryFn: () => api.get<IntelPage<IntelHeadline>>(`/api/MarketIntelligence/news?${new URLSearchParams({ from, take: String(INTEL_TAKE) })}`),
    enabled,
    refetchInterval: 120_000,
  })
}

/** NSE filings broadcast since `from`, newest first. */
export function useIntelAnnouncements(from: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'announcements', from],
    queryFn: () =>
      api.get<IntelPage<IntelAnnouncement>>(`/api/MarketIntelligence/announcements?${new URLSearchParams({ from, take: String(INTEL_TAKE) })}`),
    enabled,
    refetchInterval: 120_000,
  })
}

/** Board meetings between two IST dates; announced days ahead, so read rarely. */
export function useIntelCalendar(from: string, to: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'calendar', from, to],
    queryFn: () => api.get<IntelBoardMeeting[]>(`/api/MarketIntelligence/calendar?${new URLSearchParams({ from, to })}`),
    enabled,
    refetchInterval: 30 * 60_000,
  })
}

/** Every snapshot of one IST date. The recorder takes one every 15 minutes from 06:00, plus one at 08:45. */
export function useIntelSnapshots(date: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'snapshots', date],
    queryFn: () => api.get<IntelSnapshot[]>(`/api/MarketIntelligence/global/snapshots?${new URLSearchParams({ date })}`),
    enabled,
    refetchInterval: 5 * 60_000,
  })
}

/** Overseas daily bars since `from`: the last close of a market no morning snapshot has priced yet. */
export function useIntelGlobalDaily(from: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'global-daily', from],
    queryFn: () => api.get<IntelDailyBar[]>(`/api/MarketIntelligence/global/daily?${new URLSearchParams({ from })}`),
    enabled,
    refetchInterval: 30 * 60_000,
  })
}

/** NSE breadth per session since `from`; written once each evening from NSE's files. */
export function useIntelBreadth(from: string, enabled: boolean) {
  return useQuery({
    queryKey: ['intel', 'breadth', from],
    queryFn: () => api.get<IntelBreadthDay[]>(`/api/MarketIntelligence/breadth?${new URLSearchParams({ from })}`),
    enabled,
    refetchInterval: 30 * 60_000,
  })
}

// ---------- The Desk: the same questions, at the pace of a screen open all day ----------

/**
 * The Desk asks what the owning pages ask, under the same query keys, so a
 * visit to either finds the answer already there. It does not ask as often:
 * it stays open from before the open to after the close, and a level on the
 * chain or a leg's mark does not need the 1–3 s those pages use while someone
 * trades from them.
 */
const DESK_CHAIN_LIVE = 30_000
const DESK_LEGS_LIVE = 15_000
const DESK_IDLE = 5 * 60_000

/** The chain view's header (walls, PCR, max pain, IV, straddle) for each underlying. */
export function useDeskChainViews(underlyings: readonly string[], live: boolean) {
  return useQueries({
    queries: underlyings.map((u) => ({
      ...chainViewQuery(u),
      refetchInterval: live ? DESK_CHAIN_LIVE : DESK_IDLE,
      placeholderData: keepPreviousData,
    })),
  })
}

/** The platform limits (admin-only on the API). They change when an admin saves them, not with the market. */
export function useDeskRiskLimits(enabled: boolean) {
  return useQuery({ ...riskLimitsQuery, enabled, refetchInterval: DESK_IDLE })
}

/** The viewer's own watchlist, for "held and watched"; its symbols change by hand, not by the minute. */
export function useDeskWatchlist(enabled: boolean) {
  return useQuery({ ...myWatchlistQuery, enabled, refetchInterval: DESK_IDLE })
}

/** Today's one-minute bars for a small trace; the latest 375 cover a whole NSE session. */
export function useIntradayTrace(symbol: string, live: boolean) {
  return useQuery({
    queryKey: ['bars', symbol, 375],
    queryFn: () => api.get<LiveBar[]>(`/api/LiveData/bars?${new URLSearchParams({ symbol, take: '375' })}`),
    refetchInterval: live ? 60_000 : false,
  })
}

// ---------- The day's P&L series, open positions across books, the morning plan ----------

/**
 * One IST day of live runs' P&L, minute by minute (strategies grant; a
 * trader gets their own runs). The recorder writes once a minute, so a day
 * still being traded is read once a minute; a finished day never changes.
 */
export function useRunPnlSeries(date: string | null, live: boolean, enabled = true) {
  return useQuery({
    queryKey: ['strategy', 'pnl-series', date],
    queryFn: () => api.get<RunPnlSeriesResponse>(`/api/Strategy/runs/pnl-series?${new URLSearchParams({ date: date ?? '' })}`),
    enabled: enabled && date != null,
    refetchInterval: live ? 60_000 : false,
  })
}

/**
 * Every open leg the viewer may see, across runs and manual books, marked at
 * the live price (strategies grant; a trader gets their own). Without the
 * socket the Desk reads it every 15 s in the session and the Positions page,
 * where legs are closed and ticked, every 5 s; with it both lay the pushed
 * prices over the legs and read the list once a minute, a fill or a carry
 * arriving as a desk event in between.
 */
export function useOpenPositions(pollMs: number | false, enabled = true) {
  return useQuery({
    queryKey: ['positions', 'open'],
    queryFn: stampSent(() => api.get<OpenPositionsResponse>('/api/Positions/open')),
    structuralSharing: keepSentStamp,
    enabled,
    refetchInterval: pollMs,
  })
}

/** How often the Desk reads the open legs: every 15 s in the session without the socket, every minute otherwise. */
export const deskLegsPoll = (live: boolean, connection: LiveConnection) =>
  livePoll(connection, 60_000, live ? DESK_LEGS_LIVE : 60_000)

/**
 * The morning plan against what is live (admin). A 404 means there is no
 * plan file on the server, which asking again will not change.
 */
export function useDeskPlan(enabled: boolean) {
  return useQuery({
    queryKey: ['desk', 'plan'],
    queryFn: () => api.get<DeskPlanResponse>('/api/Desk/plan'),
    enabled,
    refetchInterval: 60_000,
    retry: (failures: number, error: unknown) => {
      const status = (error as { status?: number } | null)?.status
      return status !== 404 && status !== 401 && status !== 403 && failures < 2
    },
  })
}

/**
 * The order ledgers of several runs at once, under the same keys as one
 * run's (useLiveRunOrders), so a run's page and the Orders page share them.
 * A finished run's ledger is read once; a live one every 30 s, plenty for a
 * list a person reads, and cheap across two dozen runs.
 */
export function useRunsOrders(runs: ReadonlyArray<{ runId: number; live: boolean }>, enabled = true) {
  return useQueries({
    queries: runs.map(({ runId, live }) => ({
      queryKey: ['strategy', 'orders', runId],
      queryFn: () => api.get<PaperOrderRow[]>(`/api/Strategy/runs/${runId}/orders`),
      enabled,
      refetchInterval: live ? 30_000 : (false as const),
    })),
    combine: combineLedgers,
  })
}

/** Without the socket, a day still being traded is read every 15 s; with it, orders and fills arrive as desk events. */
const POLL_ORDERS = 15_000
const POLL_ORDERS_PUSHED = 60_000

/**
 * One IST day of orders across every run and manual book the viewer may see
 * (GET /api/Orders; a trader gets their own), newest first, a page at a
 * time: the first page, and the next each time the page asks for more. The
 * order and fill desk events re-read it (['orders'] is in their keys), so
 * the poll is the safety net: a minute with the socket, 15 s without it,
 * while `live` (the day is today). A day that is over never changes.
 */
export function useOrders(filter: OrdersFilter, live: boolean) {
  const connection = useLiveConnection()
  return useInfiniteQuery({
    queryKey: ['orders', 'day', filter],
    queryFn: ({ pageParam }) => api.get<OrdersResponse>(`/api/Orders${ordersQuery({ ...filter, date: filter.date ?? '', skip: pageParam })}`),
    initialPageParam: 0,
    getNextPageParam: (last: OrdersResponse) => (last.skip + last.orders.length < last.total ? last.skip + last.take : undefined),
    enabled: filter.date != null,
    placeholderData: keepPreviousData,
    refetchInterval: live ? livePoll(connection, POLL_ORDERS_PUSHED, POLL_ORDERS) : false,
  })
}

/**
 * The ledgers as one value, rebuilt only when one of them changes, so a page
 * merging a few thousand orders does it once per answer, not once per render.
 */
function combineLedgers(results: ReadonlyArray<{ data?: PaperOrderRow[]; isError: boolean }>) {
  return {
    ledgers: results.map((r) => r.data),
    failed: results.map((r) => r.isError),
    loaded: results.filter((r) => r.data !== undefined).length,
  }
}

// ---------- Market replay (Data → Replay, admin) ----------

/**
 * Replay a recorded trading day through the strategy runners
 * (lib/replay.ts has the shapes, the readers and the start order). Every
 * answer goes through a reader, so a body of the wrong shape shows as "not
 * known" rather than as an empty list or an idle desk.
 */

/** The recorded days and what each holds, newest first. A day is recorded once; a minute's staleness is plenty. */
export function useReplayDays() {
  return useQuery({
    queryKey: ['replay', 'days'],
    queryFn: async () => readReplayDays(await api.get<unknown>('/api/Replay/days')),
    staleTime: 60_000,
  })
}

/** Whether a replay can start, and the session: every 2 s while one runs, every 15 s otherwise. */
export function useReplayStatus() {
  return useQuery({
    queryKey: ['replay', 'status'],
    queryFn: async () => readReplayStatus(await api.get<unknown>('/api/Replay/status')),
    refetchInterval: (q: { state: { data?: ReplayStatus } }) => replayPollMs(q.state.data),
  })
}

/** The player's log, asked for only while it is shown; as often as the status while a replay runs. */
export function useReplayLogs(enabled: boolean, active: boolean, lines = REPLAY_LOG_LINES) {
  return useQuery({
    queryKey: ['replay', 'logs', lines],
    queryFn: async () => readReplayLogs(await api.get<unknown>(`/api/Replay/logs?lines=${lines}`)),
    enabled,
    refetchInterval: enabled ? (active ? REPLAY_POLL_ACTIVE_MS : REPLAY_POLL_IDLE_MS) : false,
  })
}

/** POST /api/Replay/start with runs already started as recaps of the day (launchReplay). Answers the session. */
export function useStartReplay() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (body: ReplayStartBody) => readReplaySession(await api.post<unknown>('/api/Replay/start', body)),
    // The answer is the session: shown at once, so the set-up closes before a
    // second press can start the same runs again. The read that follows corrects it.
    onSuccess: (session) => {
      if (session) {
        qc.setQueryData<ReplayStatus>(['replay', 'status'], { canStart: false, whyNot: 'A replay is already running.', session })
      }
    },
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['replay'] })
      qc.invalidateQueries({ queryKey: ['strategies'] })
    },
  })
}

/**
 * POST /api/Replay/queue: recorded days to replay one after another with the
 * AI Trader alone. Answers the queue; the status (and with it the session of
 * the first day, when it starts at once) is read again.
 */
export function useQueueReplay() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (body: ReplayQueueBody) => readReplayQueue(await api.post<unknown>('/api/Replay/queue', body)),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['replay'] })
    },
  })
}

/** DELETE /api/Replay/queue: no further day starts; the day playing now plays on. */
export function useCancelReplayQueue() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async () => readReplayQueue(await api.delete<unknown>('/api/Replay/queue')),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['replay'] })
    },
  })
}

/** Pause, resume or stop the session. A stop squares its runs off at the replay's prices, so the run lists are read again. */
export function useReplayControl() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (action: 'pause' | 'resume' | 'stop') => readReplaySession(await api.post<unknown>(`/api/Replay/${action}`)),
    onSettled: (_data, _error, action) => {
      qc.invalidateQueries({ queryKey: ['replay'] })
      if (action === 'stop') {
        qc.invalidateQueries({ queryKey: ['strategies'] })
        qc.invalidateQueries({ queryKey: ['strategy', 'live'] })
      }
    },
  })
}

// ---------- AI Trader (AI → Agents, Today, Data → Replay; admin) ----------

/**
 * The AI Trader's record (lib/aiTrader.ts has the shapes, the readers and the
 * words). Keyed under ['ai', ...] so switching an agent on AI → Agents, which
 * invalidates ['ai'], reads its on/off here again at once.
 */

/**
 * Its own desk for AI → AI Trader: the switch and the hours, today's net,
 * its positions, the scripts it runs and its last look. Read every 30 s.
 */
export function useAiTraderDesk() {
  return useQuery({
    queryKey: ['ai', 'trader', 'desk'],
    queryFn: async () => readAiTraderDesk(await api.get<unknown>('/api/AiTrader/desk')),
    refetchInterval: AI_TRADER_POLL_MS,
  })
}

/** On or off, shadow or live, its limits, today's counts and the last three decisions. */
export function useAiTraderStatus(enabled = true) {
  return useQuery({
    queryKey: ['ai', 'trader', 'status'],
    queryFn: async () => readAiTraderStatus(await api.get<unknown>('/api/AiTrader/status')),
    enabled,
    refetchInterval: enabled ? AI_TRADER_POLL_MS : false,
  })
}

/**
 * A day's decisions (IST) or a replay's, newest first, a page at a time
 * (nextBeforeId). No placeholder from the last filter: another day's rows
 * under this day's label would read as this day's. A function `pollMs` is
 * asked again after every read, so a replay's lists stop once it has settled
 * (replayRecordPollMs).
 */
export function useAiTraderDecisions(filter: AiTraderDecisionFilter, pollMs: AiTraderPoll) {
  const ready = !!filter.day || filter.replay != null
  return useInfiniteQuery({
    queryKey: ['ai', 'trader', 'decisions', filter.day ?? null, filter.replay ?? null],
    queryFn: async ({ pageParam }: { pageParam: number | null }) =>
      readAiTraderDecisionsPage(await api.get<unknown>(`/api/AiTrader/decisions?${aiTraderDecisionsQuery(filter, pageParam)}`)),
    initialPageParam: null as number | null,
    getNextPageParam: (last: AiTraderDecisionsPage) => last.nextBeforeId ?? undefined,
    enabled: ready,
    refetchInterval: ready ? pollMs : false,
  })
}

/**
 * The shadow book: a day's positions (IST) or a replay's, oldest first, net
 * after charges. Polled while the day is today or the replay is on (and for
 * a few minutes after it ends), since a minute check can close a position
 * between looks.
 */
export function useAiTraderPositions(filter: AiTraderDecisionFilter, pollMs: AiTraderPoll) {
  const ready = !!filter.day || filter.replay != null
  return useQuery({
    queryKey: ['ai', 'trader', 'positions', filter.replay != null ? null : (filter.day ?? null), filter.replay ?? null],
    queryFn: async () => readAiTraderShadowBook(await api.get<unknown>(`/api/AiTrader/positions?${aiTraderPositionsQuery(filter)}`)),
    enabled: ready,
    refetchInterval: ready ? pollMs : false,
  })
}

/** The scoreboard: each replay and live shadow day against the fixed rule, newest first; read every minute. */
export function useAiTraderScoreboard(enabled = true) {
  return useQuery({
    queryKey: ['ai', 'trader', 'scoreboard'],
    queryFn: async () => readAiTraderScoreboard(await api.get<unknown>('/api/AiTrader/scoreboard?take=60')),
    enabled,
    refetchInterval: enabled ? AI_TRADER_SCOREBOARD_POLL_MS : false,
  })
}

/** Its lessons: each with the day it came from, its test's evidence once tested, and the one under test; read every minute. */
export function useAiTraderLessons(enabled = true) {
  return useQuery({
    queryKey: ['ai', 'trader', 'lessons'],
    queryFn: async () => readAiTraderLessons(await api.get<unknown>('/api/AiTrader/lessons')),
    enabled,
    refetchInterval: enabled ? AI_TRADER_LESSONS_POLL_MS : false,
  })
}

/** One decision in full: the brief, the plan and the result. A decision never changes once it is kept. */
export function useAiTraderDecision(id: number | null) {
  return useQuery({
    queryKey: ['ai', 'trader', 'decision', id],
    queryFn: async () => readAiTraderDetail(await api.get<unknown>(`/api/AiTrader/decisions/${id}`)),
    enabled: id != null,
    staleTime: Infinity,
  })
}

// --- the chain priced once a minute (option_chain_minutes) ------------------------

/** "2026-12-07": the IST day of an instant. */
const istDayOfMs = (ms: number) => new Date(ms + 330 * 60_000).toISOString().slice(0, 10)

/**
 * How often a chain-metrics read is asked again: never for a replay or a past
 * day (they cannot change), twice a minute while the answer is today's (the
 * table gains a row a minute), and every five minutes otherwise, so a page left
 * open overnight picks up the next session.
 */
function chainMetricsPoll(replay: boolean, sessionDate: string | null | undefined, serverUtc: string | undefined): number | false {
  if (replay) return false
  if (sessionDate && serverUtc && sessionDate === istDayOfMs(Date.parse(serverUtc))) return 30_000
  return 300_000
}

/** The smile at one minute, the term structure and the ATM IV through the day. `asOfUtc` is the replay clock. */
export function useChainVolatility(underlying: string, expiry?: string, asOfUtc?: string) {
  return useQuery({
    queryKey: ['chainMetrics', 'volatility', underlying, expiry ?? null, asOfUtc ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying })
      if (expiry) params.set('expiry', expiry)
      if (asOfUtc) params.set('asOfUtc', asOfUtc)
      return api.get<import('./chainMetrics').ChainVolatility>(`/api/OptionChain/volatility?${params}`)
    },
    enabled: Boolean(underlying),
    placeholderData: keepPreviousData,
    refetchInterval: (q) => chainMetricsPoll(Boolean(asOfUtc), q.state.data?.sessionDate, q.state.data?.serverUtc),
  })
}

/** OI and its change by strike and minute through one session; no day is the newest priced one. */
export function useChainHeatmap(underlying: string, expiry: string | undefined, day: string | undefined, margin = 10) {
  return useQuery({
    queryKey: ['chainMetrics', 'heatmap', underlying, expiry ?? null, day ?? null, margin],
    queryFn: () => {
      const params = new URLSearchParams({ underlying, margin: String(margin) })
      if (expiry) params.set('expiry', expiry)
      if (day) params.set('day', day)
      return api.get<import('./chainMetrics').ChainHeatmap>(`/api/OptionChain/heatmap?${params}`)
    },
    enabled: Boolean(underlying),
    placeholderData: keepPreviousData,
    refetchInterval: (q) =>
      chainMetricsPoll(day != null && day !== istDayOfMs(Date.now()), q.state.data?.sessionDate, q.state.data?.serverUtc),
  })
}

/** The day's straddle band: pending before 09:30, then fixed except for the high, low and breaks since. */
export function useStraddleBand(underlying: string | null, day: string | null | undefined) {
  return useQuery({
    queryKey: ['chainMetrics', 'band', underlying, day ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying: underlying ?? '' })
      if (day) params.set('day', day)
      return api.get<import('./chainMetrics').StraddleBand>(`/api/OptionChain/band?${params}`)
    },
    enabled: Boolean(underlying),
    staleTime: 30_000,
    refetchInterval: (q) => (q.state.data && q.state.data.date !== istDayOfMs(Date.now()) ? false : 60_000),
  })
}

/** What a day's recorded chain is missing. A closed day is read once; today every minute. */
export function useChainGaps(underlying: string, day: string | null | undefined) {
  return useQuery({
    queryKey: ['chainMetrics', 'gaps', underlying, day ?? null],
    queryFn: () => {
      const params = new URLSearchParams({ underlying })
      if (day) params.set('day', day)
      return api.get<import('./chainMetrics').ChainGaps>(`/api/OptionChain/gaps?${params}`)
    },
    enabled: Boolean(underlying),
    staleTime: (q) => (q.state.data && q.state.data.date !== istDayOfMs(Date.now()) ? Infinity : 30_000),
    refetchInterval: (q) => (q.state.data && q.state.data.date !== istDayOfMs(Date.now()) ? false : 60_000),
  })
}

/** The option-chain alerts of a day (today when none), with their settings and how they are delivered. */
export function useChainAlerts(day?: string | null) {
  return useQuery({
    queryKey: ['chainMetrics', 'alerts', day ?? null],
    queryFn: () => api.get<import('./chainMetrics').ChainAlerts>(`/api/OptionChain/alerts${day ? `?day=${day}` : ''}`),
    refetchInterval: day && day !== istDayOfMs(Date.now()) ? false : 30_000,
  })
}

/** Replaces the chain alerts' settings (an admin's); answers with what was stored. */
export function useSaveChainAlertSettings() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (settings: import('./chainMetrics').ChainAlertSettings) =>
      api.put<import('./chainMetrics').ChainAlertSettings>('/api/OptionChain/alerts/settings', settings),
    onSettled: () => qc.invalidateQueries({ queryKey: ['chainMetrics', 'alerts'] }),
  })
}
