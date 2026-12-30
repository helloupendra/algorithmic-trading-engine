/**
 * Markets → Footprint: the NIFTY near-month future's traded volume at each
 * price, bar by bar, split into the volume sellers started (left of each cell)
 * and the volume buyers started (right).
 *
 * The server builds the bars from the trades recorder's rows (GET
 * /api/Dhan/trades/footprint, DhanFootprint.cs); nothing raw comes to the
 * browser. Under the bars, each bar's delta (buying less selling) and volume.
 * The page asks again every few seconds while the recorder runs and keeps the
 * newest bar in view unless the reader has scrolled away from it.
 *
 * Drawn as inline SVG in pixel units, like the charts under the option chain:
 * a column of price rows per bar, the price axis and the delta and volume rows
 * held in view (sticky) while the ladder scrolls. A bar's column is memoised,
 * and the query keeps unchanged bars as the same objects between polls, so a
 * poll redraws only the bars that moved.
 *
 * Over it, the signal (SignalBoard.tsx): which side the market is on and the
 * trade side that follows, for the newest bar or the one picked on the strip or
 * the ladder. The same signal stands under every bar, with a flag on the bars
 * where it changed sides.
 *
 * The side of a trade is inferred, and Dhan's feed can carry several trades
 * in one packet; the note under the chart says both, with the day's numbers.
 */

import { memo, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { CSSProperties, MouseEvent as ReactMouseEvent } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useFootprint } from '../../../lib/queries'
import {
  FOOTPRINT_BAR_SIZES,
  FOOTPRINT_LIVE_POLL_MS,
  IMBALANCE_RATIO,
  cellOpacity,
  defaultStep,
  diagonalImbalances,
  fallbackSession,
  footprintPollMs,
  gapBefore,
  istHm,
  ladderRange,
  percentText,
  readBarMinutes,
  readStep,
  sessionLabel,
  shareOf,
  stepChoices,
  stepLabel,
  toPaise,
} from '../../../lib/footprint'
import type { Footprint, FootprintBar, FootprintLevel } from '../../../lib/footprint'
import { compactIndian, compactSigned } from '../../../lib/optionChain'
import { formatNumber, formatPrice, formatTime, shortSymbol } from '../../../lib/format'
import { InlineError, Loading } from '../../../components/ui'
import { readingAt, signalOf, signalTurns, type SideReading, type TradeSide } from '../../../lib/marketSide'
import { minuteOf, useChainAt, useMarketSide } from '../side/useMarketSide'
import { SignalBoard } from './SignalBoard'
import './footprint.css'

/** One bar's column. */
const COL_W = 108
/** One price row. */
const ROW_H = 16
const AXIS_W = 80
/** The candle strip at a column's left edge; the cells take the rest. */
const CANDLE_W = 10
const CELL_W = COL_W - CANDLE_W - 2
const HALF = CELL_W / 2
const SIGNAL_H = 24
const DELTA_H = 22
const VOL_H = 40
const TIME_H = 20
const FOOT_H = SIGNAL_H + DELTA_H + VOL_H + TIME_H
/** Past this many rows the axis labels every few rows, not each. */
const MAX_AXIS_LABELS = 600

export function FootprintPage() {
  const [params, setParams] = useSearchParams()
  const date = params.get('date')
  const barMinutes = readBarMinutes(params.get('bar'))
  const step = readStep(params.get('step')) ?? defaultStep(barMinutes)
  const idText = params.get('id')
  const securityId = idText && /^\d+$/.test(idText) ? Number(idText) : null

  const fp = useFootprint({ date, barMinutes, step, securityId })
  const data = fp.data

  // Only what is chosen goes in the address, so a footprint can be linked to as it was seen.
  const setQuery = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [key, value] of Object.entries(changes)) {
      if (value == null) next.delete(key)
      else next.set(key, value)
    }
    setParams(next, { replace: true })
  }

  // Opened on today with nothing to show and nothing coming (a day off, or the
  // recorder off): the newest session with rows instead.
  const fallback = !date && data && !fp.isPlaceholderData ? fallbackSession(data) : null
  useEffect(() => {
    if (!fallback) return
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev)
        next.set('date', fallback)
        return next
      },
      { replace: true },
    )
  }, [fallback, setParams])

  const bars = data?.bars ?? []
  const last = bars.length > 0 ? bars[bars.length - 1] : null
  const live = !!data?.recorder.recordingNow
  const sessions = useMemo(() => {
    if (!data) return []
    return data.sessions.includes(data.session) ? data.sessions : [data.session, ...data.sessions]
  }, [data])

  const steps = stepChoices(data?.tick ?? null)

  // The signal of the same day; while another day is on its way the old one is not shown over the new bars.
  const ms = useMarketSide(data?.session ?? null, bars.length > 0)
  const readings = ms.day === data?.session ? ms.readings : NO_READINGS
  const atMinute = Number(params.get('at')) || null
  const pinned = atMinute != null ? readings.findIndex((x) => x.minute === atMinute) : -1
  const index = pinned >= 0 ? pinned : readings.length - 1
  const newest = index === readings.length - 1
  const chain = useChainAt(ms.day, ms.latestDay, readings[index], newest, readings.length > 0)
  const [focus, setFocus] = useState<{ minute: number } | null>(null)
  const pick = (minute: number | null) => setQuery({ at: minute == null ? null : String(minute) })
  const name = data?.symbol ? shortSymbol(data.symbol) : data?.recorder.legs?.[0] ? shortSymbol(data.recorder.legs[0].symbol) : 'NIFTY future'

  return (
    <div className="page fp">
      <div className="fp__bar">
        <div className="fp__title">
          <span className="fp__name">Footprint</span>
          <span className="fp__sym mono">{name}</span>
          {live && (
            <span className="pill pill--live" title={`Recording now; this page asks again every ${FOOTPRINT_LIVE_POLL_MS / 1000} s`}>
              <span className="pill__dot" />
              live
            </span>
          )}
        </div>
        <div className="fp__controls scroll-x">
          <label className="fp__field">
            <span className="fp__label">Session</span>
            <select
              className="field__input field__input--sm"
              value={date ?? data?.session ?? ''}
              onChange={(e) => setQuery({ date: e.target.value, id: null, at: null })}
              disabled={!data}
            >
              {sessions.map((s) => (
                <option key={s} value={s}>
                  {sessionLabel(s)}
                </option>
              ))}
            </select>
          </label>
          {data && data.contracts.length > 1 && (
            <label className="fp__field">
              <span className="fp__label">Contract</span>
              <select
                className="field__input field__input--sm"
                value={data.securityId ?? ''}
                onChange={(e) => setQuery({ id: e.target.value })}
              >
                {data.contracts.map((c) => (
                  <option key={c.securityId} value={c.securityId}>
                    {shortSymbol(c.symbol)}
                  </option>
                ))}
              </select>
            </label>
          )}
          <div className="seg" role="group" aria-label="Bar size">
            {FOOTPRINT_BAR_SIZES.map((m) => (
              <button
                key={m}
                type="button"
                className={`seg__btn${barMinutes === m ? ' is-active' : ''}`}
                aria-pressed={barMinutes === m}
                onClick={() => setQuery({ bar: String(m), step: null })}
              >
                {m}m
              </button>
            ))}
          </div>
          <div className="seg" role="group" aria-label="Price row">
            {steps.map((s) => (
              <button
                key={s}
                type="button"
                className={`seg__btn${Math.abs(step - s) < 1e-9 ? ' is-active' : ''}`}
                aria-pressed={Math.abs(step - s) < 1e-9}
                title={s === steps[0] ? 'One row per tick: every price the contract traded at' : `Rows of ₹${stepLabel(s)}`}
                onClick={() => setQuery({ step: String(s) })}
              >
                ₹{stepLabel(s)}
              </button>
            ))}
          </div>
        </div>
      </div>

      {data && bars.length > 0 &&
        (readings.length > 0 ? (
          <SignalBoard
            readings={readings}
            index={index}
            minutes={ms.session?.sessionMinutes ?? 375}
            day={data.session}
            live={ms.live}
            chain={chain.isPlaceholderData ? undefined : chain.data}
            chainError={chain.isError}
            onPick={(minute) => {
              pick(minute)
              setFocus({ minute: minute ?? readings[readings.length - 1].minute })
            }}
          />
        ) : (
          <div className="fpsig__wait" role="status">
            {ms.vp.isError ? <InlineError error={ms.vp.error} /> : ms.vp.isPending || ms.vp.isPlaceholderData ? 'Reading the signal…' : 'The first signal comes at 09:30, fifteen minutes after the open.'}
          </div>
        ))}

      {fp.isError && data && <InlineError error={fp.error} />}
      {data?.truncated && (
        <div className="alert alert--warn" role="status">
          This session holds more rows than one read takes, so the bars end early, at {last ? istHm(last.startUtc) : '—'}.
        </div>
      )}

      <div className={`fp__stage${fp.isPlaceholderData ? ' is-loading' : ''}`}>
        {fp.isPending ? (
          <Loading label="Building the footprint…" />
        ) : fp.isError && !data ? (
          <div className="fp__empty">
            <InlineError error={fp.error} />
          </div>
        ) : data && bars.length === 0 ? (
          <Empty data={data} onOpen={(s) => setQuery({ date: s, id: null, at: null })} />
        ) : data ? (
          <Ladder
            data={data}
            viewKey={`${data.session}|${data.securityId}|${data.barMinutes}|${data.step}`}
            readings={readings}
            picked={atMinute}
            focus={focus}
            onPick={(end) => {
              const x = readingAt(readings, end)
              if (x) pick(x === readings[readings.length - 1] ? null : x.minute)
            }}
          />
        ) : null}
      </div>

      {data && bars.length > 0 && <Stats data={data} />}
      {data && bars.length > 0 && <Legend />}
      {data && bars.length > 0 && <Note data={data} />}
    </div>
  )
}

const NO_READINGS: SideReading[] = []

/** The day in numbers, under the bars. */
function Stats({ data }: { data: Footprint }) {
  const t = data.totals
  const bars = data.bars
  const last = bars[bars.length - 1]
  const high = Math.max(...bars.map((b) => b.high))
  const low = Math.min(...bars.map((b) => b.low))
  return (
    <div className="fp__stats">
      <Stat k="Last" v={formatPrice(last.close)} />
      <Stat k="High" v={formatPrice(high)} />
      <Stat k="Low" v={formatPrice(low)} />
      <Stat k="Volume placed" v={compactIndian(t.placed)} title={`${formatNumber(t.placed)} units at a price`} />
      <Stat k="Buying" v={compactIndian(t.buy)} tone="pos" />
      <Stat k="Selling" v={compactIndian(t.sell)} tone="neg" />
      <Stat k="Delta" v={compactSigned(t.delta)} tone={t.delta > 0 ? 'pos' : t.delta < 0 ? 'neg' : undefined} />
      <Stat k="Merged" v={percentText(t.mergedShare)} title={`${formatNumber(t.mergedPackets)} of ${formatNumber(t.packets)} packets carried more than one trade`} />
      <Stat k="Last trade" v={data.asOfUtc ? formatTime(data.asOfUtc) : '—'} />
    </div>
  )
}

function Stat({ k, v, tone, title }: { k: string; v: string; tone?: 'pos' | 'neg'; title?: string }) {
  return (
    <div className="fp__stat" title={title}>
      <span className="fp__stat-k">{k}</span>
      <span className={`fp__stat-v mono${tone ? ` ${tone}` : ''}`}>{v}</span>
    </div>
  )
}

/** No bars: why, and when there will be. */
function Empty({ data, onOpen }: { data: Footprint; onOpen: (session: string) => void }) {
  const r = data.recorder
  const legs = r.legs ?? []
  const latest = data.sessions.find((s) => s !== data.session) ?? null
  const when = legs.length > 0 ? `${legs[0].fromIst} to ${legs[legs.length - 1].untilIst} IST` : null
  const contracts = legs.map((l) => shortSymbol(l.symbol)).join(', then ')
  const waiting = footprintPollMs(data, Date.now()) !== false
  return (
    <div className="fp__empty">
      <b>No trades recorded for {sessionLabel(data.session)}.</b>
      {!r.enabled ? (
        <span>The trades recorder is switched off (Dhan:Trades:Enabled), so nothing is being recorded.</span>
      ) : r.tradingDay === true && when && waiting ? (
        <span>
          Recording runs today from {when} on {contracts}. The first bars appear here once trades arrive; the page checks every half minute
          until then.
        </span>
      ) : r.tradingDay === true && when ? (
        <span>
          Recording was planned today from {when} on {contracts}, and no trades reached the table. The API log's [dhan-trades] lines say
          why.
        </span>
      ) : r.tradingDay === false ? (
        <span>The derivatives do not trade today, so the recorder does not run.</span>
      ) : null}
      <span className="fp__empty-rule">
        The trades recorder runs on trading days from 09:00 IST, fifteen minutes before the open, to two minutes after the derivatives
        close (15:47 IST from 7 Dec 2026).
      </span>
      {latest && (
        <button type="button" className="btn btn--sm" onClick={() => onOpen(latest)}>
          Open {sessionLabel(latest)}
        </button>
      )}
    </div>
  )
}

interface Hover {
  col: number
  pricePaise: number
  /** Where the tip goes in the stage: beside the pointer, on the side with room. */
  place: CSSProperties
}

/** The tip's room: past this near the stage's right or bottom edge it opens the other way. */
const TIP_W = 330
const TIP_H = 200

/** The chart: price axis, the bars' columns, and the signal, delta, volume and time rows. */
function Ladder({
  data,
  viewKey,
  readings,
  picked,
  focus,
  onPick,
}: {
  data: Footprint
  viewKey: string
  readings: readonly SideReading[]
  /** The minute of the reading picked; null for the latest. */
  picked: number | null
  /** Brings that minute's bar into view: a pick on the strip, not one on the ladder itself. */
  focus: { minute: number } | null
  /** The end of the bar clicked, minutes from 09:15. */
  onPick: (endMinute: number) => void
}) {
  const bars = data.bars
  const stepPaise = toPaise(data.step)
  const range = ladderRange(bars)!
  const rows = Math.round((range.topPaise - range.bottomPaise) / stepPaise) + 1
  const width = bars.length * COL_W
  const height = rows * ROW_H
  const last = bars[bars.length - 1]
  const lastRow = Math.round((range.topPaise - (toPaise(last.close) - (toPaise(last.close) % stepPaise))) / stepPaise)

  const scroller = useRef<HTMLDivElement>(null)
  const pinnedRight = useRef(true)
  const shownKey = useRef<string | null>(null)
  const [hover, setHover] = useState<Hover | null>(null)

  // A new view opens on the newest bar with its close mid-screen; a poll keeps
  // the newest bar in view only if the reader is there already.
  useLayoutEffect(() => {
    const el = scroller.current
    if (!el) return
    if (shownKey.current !== viewKey) {
      shownKey.current = viewKey
      el.scrollLeft = el.scrollWidth
      el.scrollTop = Math.max(0, lastRow * ROW_H - (el.clientHeight - FOOT_H) / 2)
      pinnedRight.current = true
    } else if (pinnedRight.current) {
      el.scrollLeft = el.scrollWidth
    }
  }, [viewKey, width, lastRow])

  const signals = useMemo(() => bars.map((b) => readingAt(readings, minuteOf(b.startUtc) + data.barMinutes)), [bars, readings, data.barMinutes])
  const colOf = (minute: number) => bars.findIndex((b) => minuteOf(b.startUtc) < minute && minute <= minuteOf(b.startUtc) + data.barMinutes)
  const turns = signalTurns(readings).flatMap((t) => {
    const col = colOf(t.minute)
    return col < 0 ? [] : [{ col, trade: t.trade }]
  })
  const pickedCol = picked == null ? -1 : colOf(picked)

  const bringIn = (col: number) => {
    const el = scroller.current
    if (!el || col < 0) return
    const y = ((range.topPaise - toPaise(bars[col].close)) / stepPaise) * ROW_H
    el.scrollTo({ left: (col + 0.5) * COL_W + AXIS_W - (el.clientWidth + AXIS_W) / 2, top: Math.max(0, y - (el.clientHeight - FOOT_H) / 2) })
  }
  // A pick on the strip moves the view to its bar, and a new view (a link, another bar size) opens on the picked one. A poll moves nothing.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => bringIn(focus ? colOf(focus.minute) : -1), [focus])
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => bringIn(pickedCol), [viewKey])

  const onScroll = () => {
    const el = scroller.current
    if (el) pinnedRight.current = el.scrollLeft + el.clientWidth >= el.scrollWidth - COL_W
  }

  const onMove = (e: ReactMouseEvent<SVGSVGElement>) => {
    const box = e.currentTarget.getBoundingClientRect()
    const x = e.clientX - box.left
    const y = e.clientY - box.top
    const col = Math.floor(x / COL_W)
    const row = Math.floor(y / ROW_H)
    if (col < 0 || col >= bars.length || row < 0 || row >= rows) return setHover(null)
    const stage = scroller.current?.parentElement?.getBoundingClientRect()
    if (!stage) return
    const sx = e.clientX - stage.left
    const sy = e.clientY - stage.top
    const place: CSSProperties = {
      ...(sx + 14 + TIP_W > stage.width ? { right: stage.width - sx + 14 } : { left: sx + 14 }),
      ...(sy + 14 + TIP_H > stage.height ? { bottom: stage.height - sy + 14 } : { top: sy + 14 }),
    }
    setHover({ col, pricePaise: range.topPaise - row * stepPaise, place })
  }

  return (
    <>
      <div className="fp__scroll" ref={scroller} onScroll={onScroll} style={{ '--fp-row': `${ROW_H}px` } as CSSProperties}>
        <div className="fp__grid" style={{ gridTemplateColumns: `${AXIS_W}px ${width}px`, gridTemplateRows: `${height}px ${FOOT_H}px` }}>
          <div className="fp__axis">
            <PriceAxis rows={rows} topPaise={range.topPaise} stepPaise={stepPaise} lastRow={lastRow} />
          </div>

          <div className="fp__ladder">
            <svg
              width={width}
              height={height}
              role="img"
              aria-label={`Footprint of ${data.symbol ?? 'the future'} on ${sessionLabel(data.session)}, ${bars.length} bars of ${data.barMinutes} minutes`}
              onMouseMove={onMove}
              onMouseLeave={() => setHover(null)}
              onClick={(e) => {
                const col = Math.floor((e.clientX - e.currentTarget.getBoundingClientRect().left) / COL_W)
                if (bars[col]) onPick(minuteOf(bars[col].startUtc) + data.barMinutes)
              }}
            >
              {hover && (
                <rect x={0} y={((range.topPaise - hover.pricePaise) / stepPaise) * ROW_H} width={width} height={ROW_H} className="fp-hover-row" />
              )}
              {bars.map((bar, i) => (
                <BarColumn key={bar.startUtc} bar={bar} x={i * COL_W} topPaise={range.topPaise} stepPaise={stepPaise} gap={gapBefore(bars, i, data.barMinutes)} height={height} />
              ))}
              {pickedCol >= 0 && <rect x={pickedCol * COL_W + 1} y={1} width={COL_W - 2} height={height - 2} className="fp-picked" />}
              {turns.map((t) => (
                <Turn key={t.col} trade={t.trade} bar={bars[t.col]} x={t.col * COL_W} topPaise={range.topPaise} stepPaise={stepPaise} height={height} />
              ))}
            </svg>
          </div>

          <div className="fp__corner">
            <svg width={AXIS_W} height={FOOT_H} aria-hidden="true">
              <text x={AXIS_W - 8} y={SIGNAL_H / 2} dy="0.35em" textAnchor="end" className="fp-foot-label">Signal</text>
              <text x={AXIS_W - 8} y={SIGNAL_H + DELTA_H / 2} dy="0.35em" textAnchor="end" className="fp-foot-label">Delta</text>
              <text x={AXIS_W - 8} y={SIGNAL_H + DELTA_H + VOL_H / 2} dy="0.35em" textAnchor="end" className="fp-foot-label">Volume</text>
              <text x={AXIS_W - 8} y={SIGNAL_H + DELTA_H + VOL_H + TIME_H / 2} dy="0.35em" textAnchor="end" className="fp-foot-label">IST</text>
            </svg>
          </div>

          <div className="fp__foot">
            <Footer bars={bars} barMinutes={data.barMinutes} signals={signals} />
          </div>
        </div>
      </div>
      {hover && <Tip data={data} hover={hover} stepPaise={stepPaise} />}
    </>
  )
}

/**
 * The price axis: a label per row (every few rows past MAX_AXIS_LABELS), and the
 * last price's row tagged. Memoised, so the pointer moving over the ladder does
 * not redraw it.
 */
const PriceAxis = memo(function PriceAxis({ rows, topPaise, stepPaise, lastRow }: { rows: number; topPaise: number; stepPaise: number; lastRow: number }) {
  const labelEvery = Math.max(1, Math.ceil(rows / MAX_AXIS_LABELS))
  const digits = stepPaise % 100 === 0 ? 0 : 2
  return (
    <svg width={AXIS_W} height={rows * ROW_H} aria-hidden="true">
      {Array.from({ length: rows }, (_, row) => {
        if (row % labelEvery !== 0 && row !== lastRow) return null
        const price = (topPaise - row * stepPaise) / 100
        const isLast = row === lastRow
        return (
          <g key={row}>
            {isLast && <rect x={2} y={row * ROW_H + 1} width={AXIS_W - 6} height={ROW_H - 2} rx={3} className="fp-axis-tag" />}
            <text x={AXIS_W - 8} y={row * ROW_H + ROW_H / 2} dy="0.35em" textAnchor="end" className={`fp-axis${isLast ? ' fp-axis--last' : ''}`}>
              {price.toLocaleString('en-IN', { minimumFractionDigits: digits, maximumFractionDigits: 2 })}
            </text>
          </g>
        )
      })}
    </svg>
  )
})

const TURN_H = 20

/** Where the signal changed sides: under the bar for calls, over it for puts, inside the drawing at the day's ends. */
function Turn({ trade, bar, x, topPaise, stepPaise, height }: { trade: TradeSide; bar: FootprintBar; x: number; topPaise: number; stepPaise: number; height: number }) {
  const rowY = (price: number) => Math.floor((topPaise - toPaise(price)) / stepPaise) * ROW_H
  const wanted = trade === 'CE' ? rowY(bar.low) + ROW_H * 2 : rowY(bar.high) - TURN_H - ROW_H
  const y = Math.min(Math.max(wanted, 2), height - TURN_H - 2)
  return (
    <g className="fp-turn">
      <rect x={x + CANDLE_W} y={y} width={CELL_W} height={TURN_H} rx={TURN_H / 2} className={`fp-sig-bg--${trade}`} />
      <text x={x + CANDLE_W + HALF} y={y + TURN_H / 2} dy="0.35em" textAnchor="middle" className="fp-sig fp-sig--on">
        {trade === 'CE' ? '▲ CE side' : '▼ PE side'}
      </text>
    </g>
  )
}

/** One bar's signal: a filled tag for a side, plain words for a lean or a wait. */
function SignalCell({ x, reading }: { x: number; reading: SideReading | null }) {
  if (!reading) return null
  const { trade, lean } = signalOf(reading)
  const mid = x + CANDLE_W + HALF
  return (
    <g>
      {trade && <rect x={x + CANDLE_W} y={3} width={CELL_W} height={SIGNAL_H - 6} rx={3} className={`fp-sig-bg--${trade}`} />}
      <text x={mid} y={SIGNAL_H / 2} dy="0.35em" textAnchor="middle" className={`fp-sig ${trade ? 'fp-sig--on' : lean ? `fp-sig--lean-${lean}` : 'fp-sig--none'}`}>
        {trade ? `${trade === 'CE' ? '▲' : '▼'} ${trade}` : lean ? `wait (${lean})` : 'wait'}
      </text>
    </g>
  )
}

/** Under the bars: each bar's signal, delta (tinted by its size against the day's largest), volume and start time. */
const Footer = memo(function Footer({ bars, barMinutes, signals }: { bars: readonly FootprintBar[]; barMinutes: number; signals: readonly (SideReading | null)[] }) {
  const maxAbsDelta = Math.max(1, ...bars.map((b) => Math.abs(b.delta)))
  const maxVolume = Math.max(1, ...bars.map((b) => b.volume))
  return (
    <svg width={bars.length * COL_W} height={FOOT_H} aria-hidden="true">
      {bars.map((bar, i) => {
        const x = i * COL_W
        const deltaTone = bar.delta > 0 ? 'pos' : bar.delta < 0 ? 'neg' : 'flat'
        const volH = Math.max(1, (bar.volume / maxVolume) * (VOL_H - 16))
        return (
          <g key={bar.startUtc}>
            {gapBefore(bars, i, barMinutes) && <line x1={x + 0.5} x2={x + 0.5} y1={0} y2={FOOT_H} className="fp-gap" />}
            <SignalCell x={x} reading={signals[i]} />
            <rect
              x={x + CANDLE_W}
              y={SIGNAL_H + 2}
              width={CELL_W}
              height={DELTA_H - 4}
              rx={2}
              className={`fp-delta fp-delta--${deltaTone}`}
              fillOpacity={0.08 + 0.42 * Math.sqrt(Math.abs(bar.delta) / maxAbsDelta)}
            />
            <text x={x + CANDLE_W + HALF} y={SIGNAL_H + DELTA_H / 2} dy="0.35em" textAnchor="middle" className={`fp-foot fp-foot--${deltaTone}`}>
              {compactSigned(bar.delta)}
            </text>
            <rect x={x + CANDLE_W + HALF - 14} y={SIGNAL_H + DELTA_H + VOL_H - 2 - volH} width={28} height={volH} rx={1.5} className="fp-vol" />
            <text x={x + CANDLE_W + HALF} y={SIGNAL_H + DELTA_H + 9} textAnchor="middle" className="fp-foot">
              {compactIndian(bar.volume)}
            </text>
            <text x={x + CANDLE_W + HALF} y={SIGNAL_H + DELTA_H + VOL_H + TIME_H / 2} dy="0.35em" textAnchor="middle" className="fp-foot fp-foot--time">
              {istHm(bar.startUtc)}
            </text>
          </g>
        )
      })}
    </svg>
  )
})

interface ColumnProps {
  bar: FootprintBar
  x: number
  topPaise: number
  stepPaise: number
  gap: boolean
  height: number
}

/**
 * One bar: a thin candle at its left edge, then a cell per price row with the
 * selling on the left half and the buying on the right, each tinted by its
 * share of the bar's busiest cell. The point of control is outlined; a side
 * that outweighs the other side one row across (diagonally) is set in bold.
 */
const BarColumn = memo(function BarColumn({ bar, x, topPaise, stepPaise, gap, height }: ColumnProps) {
  const marks = useMemo(() => diagonalImbalances(bar.levels, stepPaise), [bar.levels, stepPaise])
  const maxSide = Math.max(1, ...bar.levels.map((l) => Math.max(l.buy, l.sell, l.unknown)))
  const rowY = (paise: number) => ((topPaise - paise) / stepPaise) * ROW_H
  // A price, not a row: the candle reads where in its row a price sits.
  const priceY = (price: number) => ((topPaise + stepPaise - toPaise(price)) / stepPaise) * ROW_H
  const up = bar.close >= bar.open
  const bodyTop = priceY(Math.max(bar.open, bar.close))
  const bodyH = Math.max(1, priceY(Math.min(bar.open, bar.close)) - bodyTop)
  const poc = toPaise(bar.poc)

  return (
    <g>
      {gap && <line x1={x + 0.5} x2={x + 0.5} y1={0} y2={height} className="fp-gap" />}
      <line x1={x + 5} x2={x + 5} y1={priceY(bar.high)} y2={priceY(bar.low)} className="fp-wick" />
      <rect x={x + 3} y={bodyTop} width={4} height={bodyH} className={up ? 'fp-body fp-body--up' : 'fp-body fp-body--down'} />
      {bar.levels.map((level) => (
        <Cell key={level.price} level={level} x={x + CANDLE_W} y={rowY(toPaise(level.price))} max={maxSide} marks={marks.get(toPaise(level.price))} />
      ))}
      <rect x={x + CANDLE_W - 0.5} y={rowY(poc) + 0.5} width={CELL_W + 1} height={ROW_H - 1} rx={2} className="fp-poc" />
    </g>
  )
})

function Cell({ level, x, y, max, marks }: { level: FootprintLevel; x: number; y: number; max: number; marks?: { buy: boolean; sell: boolean } }) {
  const mid = y + ROW_H / 2
  // Volume with no side (the pre-open auction, or no price to compare with) and none with one: shown as it is, in grey.
  if (level.buy === 0 && level.sell === 0) {
    return (
      <g>
        <rect x={x} y={y + 0.5} width={CELL_W} height={ROW_H - 1} className="fp-cell-bg fp-cell-bg--unknown" fillOpacity={cellOpacity(level.unknown, max)} />
        <text x={x + HALF} y={mid} dy="0.35em" textAnchor="middle" className="fp-cell fp-cell--unknown">
          {compactIndian(level.unknown)}
        </text>
      </g>
    )
  }
  return (
    <g>
      <rect x={x} y={y + 0.5} width={HALF - 0.5} height={ROW_H - 1} className="fp-cell-bg fp-cell-bg--sell" fillOpacity={cellOpacity(level.sell, max)} />
      <rect x={x + HALF + 0.5} y={y + 0.5} width={HALF - 0.5} height={ROW_H - 1} className="fp-cell-bg fp-cell-bg--buy" fillOpacity={cellOpacity(level.buy, max)} />
      <text x={x + HALF - 5} y={mid} dy="0.35em" textAnchor="end" className={`fp-cell${marks?.sell ? ' fp-cell--imb-sell' : level.sell === 0 ? ' fp-cell--zero' : ''}`}>
        {compactIndian(level.sell)}
      </text>
      <text x={x + HALF + 5} y={mid} dy="0.35em" className={`fp-cell${marks?.buy ? ' fp-cell--imb-buy' : level.buy === 0 ? ' fp-cell--zero' : ''}`}>
        {compactIndian(level.buy)}
      </text>
    </g>
  )
}

/** What the pointer is on: the bar, the row, and its numbers. */
function Tip({ data, hover, stepPaise }: { data: Footprint; hover: Hover; stepPaise: number }) {
  const bar = data.bars[hover.col]
  if (!bar) return null
  const level = bar.levels.find((l) => toPaise(l.price) === hover.pricePaise)
  const marks = level ? diagonalImbalances(bar.levels, stepPaise).get(hover.pricePaise) : undefined
  const from = hover.pricePaise / 100
  const to = (hover.pricePaise + stepPaise) / 100
  const end = new Date(Date.parse(bar.startUtc) + data.barMinutes * 60_000).toISOString()
  return (
    <div className="fp__tip" style={hover.place} role="status">
      <div className="fp__tip-head">
        {istHm(bar.startUtc)}–{istHm(end)} · {stepPaise > 10 ? `${formatPrice(from)} to ${formatPrice(to)}` : formatPrice(from)}
      </div>
      {level ? (
        <dl className="fp__tip-rows">
          <dt>Selling</dt>
          <dd className="neg">{formatNumber(level.sell)}</dd>
          <dt>Buying</dt>
          <dd className="pos">{formatNumber(level.buy)}</dd>
          {level.unknown > 0 && (
            <>
              <dt>No side</dt>
              <dd>{formatNumber(level.unknown)}</dd>
            </>
          )}
          <dt>Delta</dt>
          <dd>{compactSigned(level.buy - level.sell)}</dd>
        </dl>
      ) : (
        <div className="fp__tip-none">Nothing traded in this row.</div>
      )}
      {marks?.buy && <div className="fp__tip-mark pos">Buying {IMBALANCE_RATIO}:1 over the selling a row below</div>}
      {marks?.sell && <div className="fp__tip-mark neg">Selling {IMBALANCE_RATIO}:1 over the buying a row above</div>}
      {level && toPaise(bar.poc) === hover.pricePaise && <div className="fp__tip-mark">The bar's point of control</div>}
      <div className="fp__tip-foot">
        Bar: O {formatPrice(bar.open)} H {formatPrice(bar.high)} L {formatPrice(bar.low)} C {formatPrice(bar.close)} · delta {compactSigned(bar.delta)} ·
        volume {compactIndian(bar.volume)}
        {bar.mergedPackets > 0 && ` · ${percentText(shareOf(bar.mergedVolume, bar.volume))} merged`}
      </div>
    </div>
  )
}

function Legend() {
  return (
    <div className="fp__legend" aria-label="Legend">
      <span className="fp__key">
        <i className="fp__swatch fp__swatch--sell" /> Selling: trades that hit the bid (left)
      </span>
      <span className="fp__key">
        <i className="fp__swatch fp__swatch--buy" /> Buying: trades that lifted the offer (right)
      </span>
      <span className="fp__key">
        <i className="fp__swatch fp__swatch--poc" /> Point of control: the bar's busiest row
      </span>
      <span className="fp__key">
        <b className="pos">bold</b> / <b className="neg">bold</b> Imbalance: one side {IMBALANCE_RATIO}:1 or more over the other side one row across
      </span>
      <span className="fp__key">Signal: a side when three of the five checks agree at the bar's end. Click a bar to read its signal above.</span>
      <span className="fp__key">Delta: buying less selling. Volumes in units, not lots.</span>
    </div>
  )
}

/** The honest part: what is inferred, and how much came several trades to a packet. */
function Note({ data }: { data: Footprint }) {
  const t = data.totals
  const beforeOnly = t.unplacedAtStart >= t.unplaced
  return (
    <div className="fp__note">
      <p>
        <b>How to read this.</b> Which side started a trade is inferred from the book, not reported by the exchange. A trade at or above
        the ask the book showed just before it counts as buying; at or below the bid, as selling. Anything in between is read from the last
        price move (up from the last different price is buying, down is selling). On {sessionLabel(data.session)} the book decided{' '}
        {percentText(shareOf(t.byQuote, t.placed))} of the placed volume and the price move {percentText(shareOf(t.byTick, t.placed))}
        {t.unknown > 0 && (
          <>
            ; {percentText(shareOf(t.unknown, t.placed))} has no side
            {t.auction > 0 ? ' (the pre-open auction, where nobody crosses a spread, or no earlier price to compare with)' : ' (no earlier price to compare with)'}
          </>
        )}
        .
      </p>
      <p>
        Dhan sends the contract's state as it changes, not every single trade. When several trades fall between two packets, their combined
        volume is placed at the last trade's price and given the last trade's side, so a sweep across several prices shows as one cell.{' '}
        {formatNumber(t.mergedPackets)} of {formatNumber(t.packets)} packets carried more than one trade:{' '}
        <b>{percentText(t.mergedShare)}</b> of the placed volume. Read the split per bar or per price band rather than trade by trade.
      </p>
      {t.unplaced > 0 && (
        <p>
          {percentText(t.placedShare)} of the volume Dhan counted over this window has a price. The other {compactIndian(t.unplaced)} has
          none:{' '}
          {beforeOnly
            ? 'it traded before recording began.'
            : t.unplacedAtStart > 0
              ? `${compactIndian(t.unplacedAtStart)} traded before recording began, the rest while the connection was being re-established.`
              : 'it traded while the connection was being re-established.'}
        </p>
      )}
    </div>
  )
}
