/**
 * Strategy Lab — the report's charts, drawn the way the backtest pages draw
 * theirs (pages/backtesting/charts.tsx): lightweight-charts with the
 * console's chart chrome (lib/chartTheme), colours read from the tokens at
 * creation and made again on a theme change, a readout that follows the
 * crosshair, and hand-drawn SVG bars with the shared geometry (lib/bars).
 *
 * LabLinesChart: before and after charges, one line each, in the compare
 * palette's first two slots (--run-1, --run-2), so the gap between them is
 * what charges cost. Used for the account's balance and the running total.
 *
 * PnlBars: diverging bars per year or month, --pos above the baseline and
 * --neg below, with the daily P&L chart's classes.
 *
 * TradeChart: one trade's day, the index's minute line over the option's,
 * on one time axis, with the entry and exit marked and the target and stop
 * drawn on the line each belongs to.
 */

import { useEffect, useMemo, useRef, useState } from 'react'
import {
  LineSeries,
  LineStyle,
  createChart,
  createSeriesMarkers,
  type IChartApi,
  type SeriesMarker,
  type Time,
  type UTCTimestamp,
} from 'lightweight-charts'
import { chartOptions, cssVar } from '../../lib/chartTheme'
import { useTheme } from '../../lib/theme'
import { barPath, niceStep } from '../../lib/bars'
import { formatInrSigned, formatInrWhole, formatNumber, formatPrice } from '../../lib/format'
import { barsToLine, levelPane, snapTime, chartSeconds, type LabEquityPoint, type LabTradeChart } from '../../lib/lab'
import { formatDayWithYear } from '../backtesting/readings'

const daySeconds = (day: string) => Math.floor(Date.parse(`${day}T00:00:00Z`) / 1000) as UTCTimestamp

/** Keeps a chart the size of its box. */
function observeSize(el: HTMLDivElement, chart: IChartApi): ResizeObserver {
  const observer = new ResizeObserver(() => {
    if (el.clientWidth > 0) chart.applyOptions({ width: el.clientWidth, height: el.clientHeight })
  })
  observer.observe(el)
  return observer
}

/* ------------------------------------------------------------ two lines */

export function LabLinesChart({
  points,
  offset,
  ariaLabel,
  signed,
}: {
  points: LabEquityPoint[]
  /** Added to every value: the starting capital for a balance, 0 for a running total. */
  offset: number
  ariaLabel: string
  /** Values read as a P&L (+₹ / −₹) rather than a balance. */
  signed: boolean
}) {
  const ref = useRef<HTMLDivElement | null>(null)
  const [hover, setHover] = useState<LabEquityPoint | null>(null)
  const byTime = useMemo(() => new Map(points.map((p) => [daySeconds(p.day) as number, p])), [points])
  const { theme } = useTheme()

  useEffect(() => {
    const el = ref.current
    if (!el) return
    const base = chartOptions(el)
    const c = createChart(el, {
      ...base,
      timeScale: { ...base.timeScale, timeVisible: false, fixLeftEdge: true, fixRightEdge: true, lockVisibleTimeRangeOnResize: true },
      handleScale: { axisDoubleClickReset: { time: false } },
      localization: { priceFormatter: (p: number) => (signed ? formatInrSigned(p) : formatInrWhole(p)) },
    })
    const line = (token: string) =>
      c.addSeries(LineSeries, {
        color: cssVar(token),
        lineWidth: 2,
        priceFormat: { type: 'price', precision: 0, minMove: 1 },
        crosshairMarkerRadius: 4,
        crosshairMarkerBorderColor: cssVar('--surface'),
        crosshairMarkerBorderWidth: 2,
        lastValueVisible: false,
        priceLineVisible: false,
      })
    const before = line('--run-1')
    const after = line('--run-2')
    const toData = (pick: (p: LabEquityPoint) => number) =>
      points.map((p) => ({ time: daySeconds(p.day), value: pick(p) + offset }))
    before.setData(toData((p) => p.total))
    after.setData(toData((p) => p.afterCharges))
    const muted = cssVar('--text-3')
    if (offset !== 0) {
      before.createPriceLine({ price: offset, color: muted, lineWidth: 1, lineStyle: LineStyle.Solid, axisLabelVisible: true, title: 'start' })
    }
    before.createPriceLine({
      price: 0,
      color: offset !== 0 ? cssVar('--neg') : muted,
      lineWidth: 1,
      lineStyle: offset !== 0 ? LineStyle.Dashed : LineStyle.Solid,
      axisLabelVisible: offset !== 0,
      title: offset !== 0 ? 'zero' : '',
    })
    c.timeScale().fitContent()
    c.subscribeCrosshairMove((param) => {
      setHover(typeof param.time === 'number' ? (byTime.get(param.time) ?? null) : null)
    })
    const observer = observeSize(el, c)
    return () => {
      observer.disconnect()
      c.remove()
    }
  }, [points, offset, signed, byTime, theme])

  const shown = hover ?? points[points.length - 1] ?? null
  const money = (v: number) => (signed ? formatInrSigned(v) : formatInrWhole(v))

  return (
    <div className="chart-wrap">
      <div className="chart-readout" aria-live="off">
        {shown ? (
          <>
            <span className="chart-readout__time mono">{formatDayWithYear(shown.day)}</span>
            <span className="sl-key" aria-hidden="true" />
            <span>
              before charges <b className="mono">{money(shown.total + offset)}</b>
            </span>
            <span className="sl-key sl-key--2" aria-hidden="true" />
            <span>
              after charges <b className="mono">{money(shown.afterCharges + offset)}</b>
            </span>
          </>
        ) : (
          <span className="muted">No trading day in this run.</span>
        )}
      </div>
      <div ref={ref} className="chart sl-lines" role="img" aria-label={ariaLabel} />
    </div>
  )
}

/* ----------------------------------------------------------------- bars */

export interface PnlBar {
  key: string
  label: string
  value: number
  /** One line under the value in the readout ("12 trades · 41.7% won"). */
  sub?: string
}

function useWidth(ref: React.RefObject<HTMLDivElement | null>, fallback: number): number {
  const [width, setWidth] = useState(fallback)
  useEffect(() => {
    const el = ref.current
    if (!el) return
    const observer = new ResizeObserver(() => {
      if (el.clientWidth > 0) setWidth(el.clientWidth)
    })
    observer.observe(el)
    if (el.clientWidth > 0) setWidth(el.clientWidth)
    return () => observer.disconnect()
  }, [ref])
  return width
}

export function PnlBars({ bars, ariaLabel, unit }: { bars: PnlBar[]; ariaLabel: string; unit: string }) {
  const ref = useRef<HTMLDivElement | null>(null)
  const width = useWidth(ref, 560)
  const [hovered, setHovered] = useState<number | null>(null)
  const n = bars.length

  const height = 200
  const mL = 68
  const mR = 10
  const mT = 12
  const mB = 26
  const plotW = Math.max(40, width - mL - mR)
  const plotH = height - mT - mB
  const maxAbs = Math.max(1, ...bars.map((b) => Math.abs(b.value)))
  const step = niceStep(maxAbs)
  const extent = Math.ceil(maxAbs / step) * step
  const hasPos = bars.some((b) => b.value > 0)
  const hasNeg = bars.some((b) => b.value < 0)
  const yMax = hasPos || !hasNeg ? extent : 0
  const yMin = hasNeg ? -extent : 0
  const y = (v: number) => mT + ((yMax - v) / (yMax - yMin)) * plotH
  const slot = n > 0 ? plotW / n : plotW
  const barW = Math.min(36, Math.max(3, slot - 3))
  const xOf = (i: number) => mL + i * slot + (slot - barW) / 2
  const ticks: number[] = []
  for (let v = yMin; v <= yMax + 1e-9; v += step) ticks.push(v)
  const labelEvery = Math.max(1, Math.ceil(n / Math.max(1, Math.floor(plotW / 58))))
  const active = hovered != null ? bars[hovered] : null
  const up = bars.filter((b) => b.value > 0).length

  return (
    <div className="daily-pnl" ref={ref}>
      <div className="daily-pnl__readout" aria-live="off">
        {active ? (
          <>
            <span className="mono">{active.label}</span>
            <b className={`mono ${active.value > 0 ? 'pos' : active.value < 0 ? 'neg' : ''}`}>{formatInrSigned(active.value)}</b>
            {active.sub && <span className="muted">{active.sub}</span>}
          </>
        ) : n === 0 ? (
          <span className="muted">Nothing to show.</span>
        ) : (
          <>
            <span className="muted">
              {formatNumber(up)} of {formatNumber(n)} {unit} up
            </span>
            <span className="faint">point at a bar for its figures</span>
          </>
        )}
      </div>
      {n > 0 && (
        <svg viewBox={`0 0 ${width} ${height}`} width={width} height={height} role="img" aria-label={ariaLabel} onMouseLeave={() => setHovered(null)}>
          {ticks.map((v) => (
            <g key={v}>
              <line x1={mL} x2={mL + plotW} y1={y(v)} y2={y(v)} className={v === 0 ? 'daily-pnl__zero' : 'daily-pnl__grid'} />
              <text x={mL - 8} y={y(v) + 3.5} textAnchor="end" className="daily-pnl__tick">
                {formatInrSigned(v)}
              </text>
            </g>
          ))}
          {bars.map((b, i) => (
            <g key={b.key}>
              {b.value !== 0 && (
                <path
                  d={barPath(xOf(i), barW, y(0), y(b.value), 4)}
                  className={`daily-pnl__bar ${b.value > 0 ? 'daily-pnl__bar--pos' : 'daily-pnl__bar--neg'} ${hovered === i ? 'is-hover' : ''}`}
                />
              )}
              {(i % labelEvery === 0 || i === n - 1) && (
                <text x={xOf(i) + barW / 2} y={height - 8} textAnchor="middle" className="daily-pnl__tick">
                  {b.label}
                </text>
              )}
              <rect
                x={mL + i * slot}
                y={mT}
                width={slot}
                height={plotH}
                className="daily-pnl__hit"
                tabIndex={0}
                onMouseEnter={() => setHovered(i)}
                onFocus={() => setHovered(i)}
                onBlur={() => setHovered((h) => (h === i ? null : h))}
              >
                <title>{`${b.label}: ${formatInrSigned(b.value)}${b.sub ? ` · ${b.sub}` : ''}`}</title>
              </rect>
            </g>
          ))}
        </svg>
      )}
    </div>
  )
}

/* ---------------------------------------------------------- trade chart */

export function TradeChart({ data, day }: { data: LabTradeChart; day: string }) {
  const ref = useRef<HTMLDivElement | null>(null)
  const { theme } = useTheme()

  const index = useMemo(() => barsToLine(data.index, day), [data.index, day])
  const option = useMemo(() => barsToLine(data.option, day), [data.option, day])
  const entryT = data.entry ? chartSeconds(data.entry.t, day) : null
  const exitT = data.exit ? chartSeconds(data.exit.t, day) : null
  const targetPane = data.target != null ? levelPane(data.target, option, index) : null
  const stopPane = data.stop != null ? levelPane(data.stop, option, index) : null

  useEffect(() => {
    const el = ref.current
    if (!el || (index.length === 0 && option.length === 0)) return
    const base = chartOptions(el)
    const c = createChart(el, {
      ...base,
      layout: { ...base.layout, panes: { separatorColor: cssVar('--line'), separatorHoverColor: cssVar('--surface2'), enableResize: false } },
      timeScale: { ...base.timeScale, fixLeftEdge: true, fixRightEdge: true },
      localization: { priceFormatter: (p: number) => formatPrice(p) },
    })
    const surface = cssVar('--surface')
    const addLine = (token: string, pane: number) =>
      c.addSeries(
        LineSeries,
        {
          color: cssVar(token),
          lineWidth: 2,
          priceFormat: { type: 'price', precision: 2, minMove: 0.05 },
          crosshairMarkerRadius: 3,
          crosshairMarkerBorderColor: surface,
          lastValueVisible: false,
          priceLineVisible: false,
        },
        pane,
      )
    const indexSeries = index.length > 0 ? addLine('--text-2', 0) : null
    const optionSeries = option.length > 0 ? addLine('--brand', indexSeries ? 1 : 0) : null
    indexSeries?.setData(index.map((p) => ({ time: p.time as UTCTimestamp, value: p.value })))
    optionSeries?.setData(option.map((p) => ({ time: p.time as UTCTimestamp, value: p.value })))
    if (indexSeries && optionSeries) {
      const panes = c.panes()
      panes[0]?.setStretchFactor(1)
      panes[1]?.setStretchFactor(1)
    }

    const pos = cssVar('--pos')
    const neg = cssVar('--neg')
    const marks = (times: number[]): SeriesMarker<Time>[] => {
      const out: SeriesMarker<Time>[] = []
      const entryAt = entryT != null ? snapTime(times, entryT) : null
      const exitAt = exitT != null ? snapTime(times, exitT) : null
      if (entryAt != null) out.push({ time: entryAt as UTCTimestamp, position: 'belowBar', shape: 'arrowUp', color: pos, text: 'buy' })
      if (exitAt != null) out.push({ time: exitAt as UTCTimestamp, position: 'aboveBar', shape: 'arrowDown', color: neg, text: 'sell' })
      return out.sort((a, b) => (a.time as number) - (b.time as number))
    }
    if (optionSeries) createSeriesMarkers(optionSeries, marks(option.map((p) => p.time)))
    if (indexSeries) createSeriesMarkers(indexSeries, marks(index.map((p) => p.time)))

    const level = (price: number | null | undefined, pane: 'option' | 'index' | null, title: string, color: string) => {
      const series = pane === 'option' ? optionSeries : pane === 'index' ? indexSeries : null
      if (price == null || !series) return
      series.createPriceLine({ price, color, lineWidth: 1, lineStyle: LineStyle.Dashed, axisLabelVisible: true, title })
    }
    level(data.target, targetPane, 'target', pos)
    level(data.stop, stopPane, 'stop', neg)
    c.timeScale().fitContent()
    const observer = observeSize(el, c)
    return () => {
      observer.disconnect()
      c.remove()
    }
  }, [index, option, entryT, exitT, data.target, data.stop, targetPane, stopPane, theme])

  if (index.length === 0 && option.length === 0) {
    return <p className="empty">The chart endpoint sent no minute bars for this trade's day.</p>
  }

  return (
    <div className="chart-wrap">
      <div className="chart-readout" aria-live="off">
        {index.length > 0 && (
          <span>
            <span className="sl-key" style={{ borderTopColor: 'var(--text-2)' }} aria-hidden="true" /> index, 1-minute close
          </span>
        )}
        {option.length > 0 && (
          <span>
            <span className="sl-key" style={{ borderTopColor: 'var(--brand)' }} aria-hidden="true" /> option premium
            {index.length > 0 ? ' (lower pane)' : ''}
          </span>
        )}
        {data.entry && <span className="mono">buy {formatPrice(data.entry.price)}</span>}
        {data.exit && <span className="mono">sell {formatPrice(data.exit.price)}</span>}
        {data.target != null && <span className="mono pos">target {formatPrice(data.target)}</span>}
        {data.stop != null && <span className="mono neg">stop {formatPrice(data.stop)}</span>}
        {option.length === 0 && <span className="warn">no option bars were sent</span>}
        {index.length === 0 && <span className="warn">no index bars were sent</span>}
      </div>
      <div ref={ref} className="chart sl-trade-chart" role="img" aria-label="The trade's day: the index's minute closes over the option's, with the entry, exit, target and stop marked" />
    </div>
  )
}
