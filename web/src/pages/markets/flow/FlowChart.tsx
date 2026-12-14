/**
 * The flow chart itself: NIFTY candles with the opening range, the day's open,
 * the call and put walls as steps, the run's BUY / exit marks and the 3+ score
 * arrows; under it four panes (futures volume, OI × Δ, Vol × Δ, the score).
 * One lightweight-charts chart, rebuilt on a theme change like the others.
 */

import { useEffect, useMemo, useRef, useState } from 'react'
import {
  BaselineSeries,
  CandlestickSeries,
  HistogramSeries,
  LineSeries,
  LineStyle,
  LineType,
  createChart,
  createSeriesMarkers,
  type IChartApi,
  type IPriceLine,
  type ISeriesApi,
  type ISeriesMarkersPluginApi,
  type MouseEventParams,
  type SeriesMarker,
  type Time,
} from 'lightweight-charts'
import { chartOptions, cssVar } from '../../../lib/chartTheme'
import { useTheme } from '../../../lib/theme'
import { STRONG_SCORE, STRONG_VOLUME_Z, candleIndexAt, chartTime, rupees, type FlowSession, type FlowTrade } from '../../../lib/optionFlow'

interface Series {
  price: ISeriesApi<'Candlestick'>
  callWall: ISeriesApi<'Line'>
  putWall: ISeriesApi<'Line'>
  volume: ISeriesApi<'Histogram'>
  oiDelta: ISeriesApi<'Baseline'>
  volDelta: ISeriesApi<'Histogram'>
  ce: ISeriesApi<'Histogram'>
  pe: ISeriesApi<'Histogram'>
  markers: ISeriesMarkersPluginApi<Time>
  lines: IPriceLine[]
}

export function FlowChart({
  session,
  trades,
  fitKey,
  pinned,
  onHover,
  onPick,
  onPaneTops,
}: {
  session: FlowSession | undefined
  trades: readonly FlowTrade[]
  /** The view is fitted again when this changes (a new day or timeframe), not on every poll. */
  fitKey: string
  pinned: number | null
  onHover: (index: number | null) => void
  onPick: (index: number) => void
  /** Where each pane starts and how tall it is, for the legends laid over them. */
  onPaneTops: (tops: { top: number; height: number }[]) => void
}) {
  const ref = useRef<HTMLDivElement | null>(null)
  const chartRef = useRef<IChartApi | null>(null)
  const seriesRef = useRef<Series | null>(null)
  const fittedRef = useRef<string | null>(null)
  const indexByTime = useRef(new Map<number, number>())
  const handlers = useRef({ onHover, onPick, onPaneTops })
  handlers.current = { onHover, onPick, onPaneTops }
  const [built, setBuilt] = useState(0)

  const { theme } = useTheme()
  useEffect(() => {
    const el = ref.current
    if (!el) return
    const chart = createChart(el, {
      ...chartOptions(el),
      autoSize: true,
      rightPriceScale: { borderColor: cssVar('--line'), minimumWidth: 72 },
      timeScale: { borderColor: cssVar('--line'), timeVisible: true, secondsVisible: false, rightOffset: 3 },
    })
    chartRef.current = chart
    const pos = cssVar('--pos')
    const neg = cssVar('--neg')
    const warn = cssVar('--warn')
    const accent = cssVar('--accent')
    const lakh = { type: 'custom' as const, minMove: 0.1, formatter: (v: number) => `${v.toFixed(Math.abs(v) >= 100 ? 0 : 1)} L` }

    const price = chart.addSeries(CandlestickSeries, {
      upColor: pos,
      wickUpColor: pos,
      downColor: neg,
      wickDownColor: neg,
      borderVisible: false,
      priceLineVisible: false,
    })
    const wall = (color: string, title: string) =>
      chart.addSeries(LineSeries, {
        color,
        lineWidth: 2,
        lineStyle: LineStyle.Dashed,
        lineType: LineType.WithSteps,
        priceLineVisible: false,
        lastValueVisible: true,
        crosshairMarkerVisible: false,
        title,
      })
    const callWall = wall(warn, 'Call wall')
    const putWall = wall(accent, 'Put wall')

    const volume = chart.addSeries(HistogramSeries, { priceFormat: { type: 'volume' }, priceLineVisible: false, lastValueVisible: false }, 1)
    const oiDelta = chart.addSeries(
      BaselineSeries,
      {
        baseValue: { type: 'price', price: 0 },
        topLineColor: pos,
        topFillColor1: `${pos}40`,
        topFillColor2: `${pos}08`,
        bottomLineColor: neg,
        bottomFillColor1: `${neg}08`,
        bottomFillColor2: `${neg}40`,
        lineWidth: 2,
        priceFormat: lakh,
        priceLineVisible: false,
        lastValueVisible: false,
      },
      2,
    )
    const volDelta = chart.addSeries(HistogramSeries, { priceFormat: lakh, priceLineVisible: false, lastValueVisible: false }, 3)
    const ce = chart.addSeries(HistogramSeries, { color: pos, priceFormat: { type: 'price', precision: 0, minMove: 1 }, priceLineVisible: false, lastValueVisible: false }, 4)
    const pe = chart.addSeries(HistogramSeries, { color: neg, priceFormat: { type: 'price', precision: 0, minMove: 1 }, priceLineVisible: false, lastValueVisible: false }, 4)
    for (const [series, at] of [[ce, STRONG_SCORE], [pe, -STRONG_SCORE]] as const)
      series.createPriceLine({ price: at, color: cssVar('--line-strong'), lineWidth: 1, lineStyle: LineStyle.Dotted, axisLabelVisible: true, title: at > 0 ? 'CE 3+' : 'PE 3+' })

    const panes = chart.panes()
    const stretch = [5, 1.1, 1, 1, 1]
    panes.forEach((p, i) => p.setStretchFactor(stretch[i] ?? 1))

    seriesRef.current = { price, callWall, putWall, volume, oiDelta, volDelta, ce, pe, markers: createSeriesMarkers(price, []), lines: [] }

    const at = (p: MouseEventParams<Time>) => (p.time == null ? null : (indexByTime.current.get(p.time as number) ?? null))
    const move = (p: MouseEventParams<Time>) => handlers.current.onHover(p.point ? at(p) : null)
    const click = (p: MouseEventParams<Time>) => {
      const i = at(p)
      if (i != null) handlers.current.onPick(i)
    }
    chart.subscribeCrosshairMove(move)
    chart.subscribeClick(click)

    const report = () => {
      let top = 0
      handlers.current.onPaneTops(
        chart.panes().map((p) => {
          const h = p.getHeight()
          const row = { top, height: h }
          top += h + 1
          return row
        }),
      )
    }
    const observer = new ResizeObserver(() => requestAnimationFrame(report))
    observer.observe(el)
    setBuilt((n) => n + 1)

    return () => {
      observer.disconnect()
      chart.unsubscribeCrosshairMove(move)
      chart.unsubscribeClick(click)
      chart.remove()
      chartRef.current = null
      seriesRef.current = null
      fittedRef.current = null
    }
  }, [theme])

  const candles = useMemo(() => session?.candles ?? [], [session])

  useEffect(() => {
    const chart = chartRef.current
    const s = seriesRef.current
    if (!chart || !s) return
    const pos = cssVar('--pos')
    const neg = cssVar('--neg')

    const times = candles.map((c) => chartTime(c.startUtc))
    indexByTime.current = new Map(times.map((t, i) => [t as number, i]))

    s.price.setData(candles.map((c, i) => ({ time: times[i], open: c.open, high: c.high, low: c.low, close: c.close })))
    const step = (pick: (i: number) => number | null) =>
      candles.flatMap((_, i) => {
        const v = pick(i)
        return v == null ? [] : [{ time: times[i], value: v }]
      })
    // A wall far from the day's prices (26,500 at the close on 11 Dec, with the day inside
    // 25,550–25,950) would squash the candles. The line is drawn only within half the day's
    // range beyond its high or low; further out it is in the legend and the panel, not the scale.
    const dayHigh = Math.max(...candles.map((c) => c.high))
    const dayLow = Math.min(...candles.map((c) => c.low))
    const reach = Math.max(dayHigh - dayLow, 50) * 0.5
    const wall = (pick: (i: number) => number | null) =>
      candles.map((_, i) => {
        const v = pick(i)
        return v != null && v >= dayLow - reach && v <= dayHigh + reach ? { time: times[i], value: v } : { time: times[i] }
      })
    s.callWall.setData(wall((i) => candles[i].callWall))
    s.putWall.setData(wall((i) => candles[i].putWall))
    s.volume.setData(
      candles.flatMap((c, i) =>
        c.futureVolume == null
          ? []
          : [{ time: times[i], value: c.futureVolume, color: `${c.close >= c.open ? pos : neg}${c.volumeZ != null && c.volumeZ >= STRONG_VOLUME_Z ? 'ee' : '55'}` }],
      ),
    )
    s.oiDelta.setData(step((i) => (candles[i].oiDelta == null ? null : candles[i].oiDelta! / 1e5)))
    s.volDelta.setData(
      candles.flatMap((c, i) => (c.volumeDelta == null ? [] : [{ time: times[i], value: c.volumeDelta / 1e5, color: `${c.volumeDelta >= 0 ? pos : neg}cc` }])),
    )
    s.ce.setData(candles.map((c, i) => ({ time: times[i], value: c.call.length })))
    s.pe.setData(candles.map((c, i) => ({ time: times[i], value: -c.put.length })))
    s.ce.priceScale().applyOptions({ scaleMargins: { top: 0.08, bottom: 0.08 } })
    s.ce.applyOptions({ autoscaleInfoProvider: () => ({ priceRange: { minValue: -4.4, maxValue: 4.4 } }) })
    s.pe.applyOptions({ autoscaleInfoProvider: () => ({ priceRange: { minValue: -4.4, maxValue: 4.4 } }) })

    // The day's levels.
    for (const line of s.lines) s.price.removePriceLine(line)
    s.lines = []
    const level = (price: number | null, title: string, style: LineStyle) => {
      if (price == null) return
      s.lines.push(s.price.createPriceLine({ price, color: cssVar('--text-3'), lineWidth: 1, lineStyle: style, axisLabelVisible: true, title }))
    }
    level(session?.openingRangeHigh ?? null, 'OR high', LineStyle.Dashed)
    level(session?.openingRangeLow ?? null, 'OR low', LineStyle.Dashed)
    level(session?.dayOpen ?? null, 'Day open', LineStyle.Dotted)

    // Marks: the 3+ score arrows, then the run's legs.
    const marks: SeriesMarker<Time>[] = []
    candles.forEach((c, i) => {
      if (c.call.length >= STRONG_SCORE) marks.push({ time: times[i], position: 'belowBar', shape: 'arrowUp', color: pos, size: 0.6 })
      if (c.put.length >= STRONG_SCORE) marks.push({ time: times[i], position: 'aboveBar', shape: 'arrowDown', color: neg, size: 0.6 })
    })
    for (const tr of trades) {
      const ei = candleIndexAt(candles, tr.entryUtc)
      if (ei >= 0)
        marks.push({
          time: times[ei],
          position: 'belowBar',
          shape: 'arrowUp',
          color: pos,
          text: `BUY ${tr.strike ?? ''} ${tr.side ?? ''} ₹${tr.entryPrice.toFixed(2)}`.replace(/\s+/g, ' '),
        })
      const xi = tr.exitUtc ? candleIndexAt(candles, tr.exitUtc) : -1
      if (xi >= 0 && tr.exitPrice != null)
        marks.push({
          time: times[xi],
          position: 'aboveBar',
          shape: 'arrowDown',
          color: (tr.pnl ?? 0) >= 0 ? pos : neg,
          text: `Exit ₹${tr.exitPrice.toFixed(2)}${tr.pnl != null ? ` · ${rupees(tr.pnl)}` : ''}`,
        })
    }
    s.markers.setMarkers(marks.sort((a, b) => (a.time as number) - (b.time as number)))

    if (fittedRef.current !== fitKey && candles.length > 0) {
      fittedRef.current = fitKey
      // fitContent puts the 09:15 candle on the very edge, where its time label and a
      // marker's text (BUY ... on an early entry) are cut off; leave some room on the left.
      const pad = Math.max(2, Math.round(candles.length * 0.06))
      chart.timeScale().setVisibleLogicalRange({ from: -pad, to: candles.length - 1 + 3 })
    }
    requestAnimationFrame(() => {
      if (chartRef.current !== chart) return
      let top = 0
      handlers.current.onPaneTops(
        chart.panes().map((p) => {
          const h = p.getHeight()
          const row = { top, height: h }
          top += h + 1
          return row
        }),
      )
    })
  }, [candles, trades, session, fitKey, built])

  // The pinned candle stays marked by the crosshair's vertical line when the pointer leaves.
  useEffect(() => {
    const chart = chartRef.current
    const s = seriesRef.current
    if (!chart || !s || pinned == null || !candles[pinned]) return
    chart.setCrosshairPosition(candles[pinned].close, chartTime(candles[pinned].startUtc), s.price)
  }, [pinned, candles, built])

  return <div ref={ref} className="flow__canvas" />
}
