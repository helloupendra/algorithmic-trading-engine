/**
 * Markets → Option chain → OI heat-map: open interest by strike and minute
 * through one session (GET /api/OptionChain/heatmap), with the index's path
 * and the day's straddle band drawn over it and a scrubber that walks the
 * minutes.
 *
 * Rows are strikes (the highest at the top, as on a price chart), columns are
 * minutes. OI change is diverging: build-up one hue, unwinding the other, and
 * no change is the panel itself; OI is one hue, faint to full. The cells are
 * painted on a canvas (a session is some 375 columns by 30 or more strikes);
 * the axes, the index's path, the band, the hovered cell and the chosen
 * minute are SVG over it.
 *
 * The scrubber is the chain's replay clock: moving it rewinds the Chain and
 * Volatility tabs to the same minute, and the As of picker moves it. A column
 * filled from Dhan's 1-minute option history (a minute the recorder missed)
 * is marked along the top, and its OI change is measured from the session's
 * first bar rather than the previous close.
 */

import { useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { MouseEvent } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useChainHeatmap, useOptionChainRecordedExpiries, useStraddleBand } from '../../../lib/queries'
import {
  bandCaption,
  columnAt,
  heatCell,
  heatOpacity,
  heatScaleMax,
  heatValues,
  istHm,
  minuteMovers,
  strikeStep,
  utcMs,
} from '../../../lib/chainMetrics'
import type { ChainHeatmap, HeatMeasure, HeatSide, StraddleBand } from '../../../lib/chainMetrics'
import { LIVE } from '../../../lib/chainReplay'
import { compactIndian, compactSigned, expiryLabel, istDate, price } from '../../../lib/optionChain'
import { dayLabel } from '../../../lib/straddle'
import { useTheme } from '../../../lib/theme'
import { EmptyState, InlineError, Loading, Panel } from '../../../components/ui'
import { ReplayClockControl } from './ReplayClock'
import { useReplayClock } from './useReplayClock'
import { useWidth } from './useWidth'
import './chain-metrics.css'

const AXIS_W = 62
const TOP_H = 8
const BOTTOM_H = 22
const RIGHT_PAD = 8

export function HeatmapView({ underlying }: { underlying: string }) {
  const [params, setParams] = useSearchParams()
  const expiry = params.get('expiry') ?? undefined
  const replay = useReplayClock(underlying, null)
  const [side, setSide] = useState<HeatSide>('calls')
  const [measure, setMeasure] = useState<HeatMeasure>('change')

  const query = useChainHeatmap(underlying, expiry, replay.clock.day ?? undefined)
  const data = query.data && query.data.underlying === underlying ? query.data : undefined
  const band = useStraddleBand(underlying, data?.sessionDate ?? null)
  // The ReplayClock's own query for the day's expiries, so the picker costs no request.
  const recorded = useOptionChainRecordedExpiries(underlying, replay.sessionDay ?? undefined)
  const recordedExpiries = recorded.data?.underlying === underlying ? recorded.data.expiries.map((e) => e.expiryDate) : []
  const bandData = band.data && band.data.underlying === underlying && band.data.date === data?.sessionDate ? band.data : undefined

  const pickExpiry = (next: string) => {
    const search = new URLSearchParams(params)
    if (next) search.set('expiry', next)
    else search.delete('expiry')
    setParams(search, { replace: true })
  }

  if (query.isError && !data) return <InlineError error={query.error} />
  if (!data) return <Loading label={`Reading the ${underlying} open interest by minute…`} />

  const columns = data.columns
  const selected = columnAt(columns, replay.asOfUtc)
  const scrub = (i: number) => {
    const c = columns[i]
    if (c && data.sessionDate) replay.setClock({ day: data.sessionDate, time: istHm(c.minuteUtc) })
  }
  const rewound = replay.clock.day != null || replay.clock.time != null

  return (
    <div className="cm">
      <div className="oc-toolbar">
        <label className="oc-control">
          <span className="oc-control__label">Expiry</span>
          <select className="field__input field__input--sm" value={expiry ?? ''} onChange={(e) => pickExpiry(e.target.value)}>
            <option value="">Nearest{data.expiryDate && !expiry ? ` · ${expiryLabel(data.expiryDate, data.sessionDate ?? istDate(Date.now()))}` : ''}</option>
            {[...new Set([...recordedExpiries, ...(expiry ? [expiry] : [])])].sort().map((e) => (
              <option key={e} value={e}>
                {expiryLabel(e, data.sessionDate ?? istDate(Date.now()))}
              </option>
            ))}
          </select>
        </label>
        <div className="oc-seg" role="group" aria-label="Side">
          <button type="button" aria-pressed={side === 'calls'} onClick={() => setSide('calls')}>
            Calls
          </button>
          <button type="button" aria-pressed={side === 'puts'} onClick={() => setSide('puts')}>
            Puts
          </button>
        </div>
        <div className="oc-seg" role="group" aria-label="Measure">
          <button type="button" aria-pressed={measure === 'change'} onClick={() => setMeasure('change')} title="Against the previous day's close (a history minute: the session's first bar)">
            OI change
          </button>
          <button type="button" aria-pressed={measure === 'oi'} onClick={() => setMeasure('oi')}>
            OI
          </button>
        </div>
        <span className="oc-toolbar__spacer" />
        <ReplayClockControl underlying={underlying} replay={replay} expiry={data.expiryDate} />
      </div>

      <Panel
        title={`${underlying} ${side === 'calls' ? 'call' : 'put'} ${measure === 'change' ? 'OI change' : 'OI'} by strike and minute${data.sessionDate ? ` · ${dayLabel(data.sessionDate)}` : ''}`}
        actions={data.expiryDate ? <span className="faint small">{dayLabel(data.expiryDate)} expiry</span> : undefined}
      >
        {columns.length === 0 || data.strikes.length === 0 ? (
          <EmptyState>
            No priced minute for {underlying}
            {data.sessionDate ? ` on ${dayLabel(data.sessionDate)}` : ''} yet. The grid fills as each capture is priced, and the
            recorded days are filled in the background after the close.
          </EmptyState>
        ) : (
          <>
            <HeatGrid data={data} side={side} measure={measure} selected={selected} onPick={scrub} band={bandData} />
            <div className="cm-scrub">
              <input
                type="range"
                min={0}
                max={columns.length - 1}
                value={selected}
                onChange={(e) => scrub(Number(e.target.value))}
                aria-label="Minute (IST)"
                aria-valuetext={`${istHm(columns[selected]?.minuteUtc)} IST`}
              />
              <span className="mono small">{istHm(columns[selected]?.minuteUtc)} IST</span>
              {rewound && (
                <button type="button" className="btn btn--sm btn--primary" onClick={() => replay.setClock(LIVE)}>
                  Back to live
                </button>
              )}
            </div>
            <MinuteReadout data={data} index={selected} side={side} />
            <HeatLegend data={data} side={side} measure={measure} band={bandData} />
          </>
        )}
      </Panel>
    </div>
  )
}

// --- the grid ------------------------------------------------------------------

interface Hover {
  col: number
  row: number
  left: number
}

function HeatGrid({
  data,
  side,
  measure,
  selected,
  onPick,
  band,
}: {
  data: ChainHeatmap
  side: HeatSide
  measure: HeatMeasure
  selected: number
  onPick: (i: number) => void
  band: StraddleBand | undefined
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const canvasRef = useRef<HTMLCanvasElement>(null)
  const { theme } = useTheme()
  const [hover, setHover] = useState<Hover | null>(null)

  // Highest strike at the top.
  const strikes = useMemo(() => [...data.strikes].map((s, i) => ({ s, i })).sort((a, b) => b.s - a.s), [data.strikes])
  const columns = data.columns
  const n = columns.length
  const rows = strikes.length
  const rowH = rows > 40 ? 10 : rows > 28 ? 12 : 14
  const plotW = Math.max(0, width - AXIS_W - RIGHT_PAD)
  const colW = n > 0 ? plotW / n : 0
  const height = TOP_H + rows * rowH + BOTTOM_H
  const max = useMemo(() => heatScaleMax(columns, side, measure), [columns, side, measure])
  const step = useMemo(() => strikeStep([...data.strikes].sort((a, b) => a - b)), [data.strikes])
  const top = strikes[0]?.s ?? 0

  const yOfPrice = (p: number) => TOP_H + ((top - p) / (step || 1) + 0.5) * rowH
  const xOf = (i: number) => AXIS_W + i * colW

  useLayoutEffect(() => {
    const canvas = canvasRef.current
    if (!canvas || plotW <= 0) return
    const dpr = window.devicePixelRatio || 1
    canvas.width = Math.round(plotW * dpr)
    canvas.height = Math.round(rows * rowH * dpr)
    canvas.style.width = `${plotW}px`
    canvas.style.height = `${rows * rowH}px`
    const ctx = canvas.getContext('2d')
    if (!ctx) return
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    ctx.clearRect(0, 0, plotW, rows * rowH)
    const styles = getComputedStyle(canvas)
    const ink = {
      build: styles.getPropertyValue('--heat-build').trim() || '#6f97ff',
      unwind: styles.getPropertyValue('--heat-unwind').trim() || '#cf7f30',
      oi: styles.getPropertyValue('--brand').trim() || '#9d91ff',
    }
    const gap = colW > 3 ? 0.5 : 0
    columns.forEach((c, ci) => {
      const values = heatValues(c, side, measure)
      strikes.forEach(({ i }, r) => {
        const cell = heatCell(values[i] ?? null, max, measure)
        if (!cell || cell.strength <= 0) return
        ctx.globalAlpha = heatOpacity(cell.strength)
        ctx.fillStyle = ink[cell.pole]
        ctx.fillRect(ci * colW, r * rowH + 0.5, Math.max(0.5, colW - gap), rowH - 1)
      })
    })
    ctx.globalAlpha = 1
  }, [columns, strikes, side, measure, max, plotW, colW, rowH, rows, theme])

  const onMove = (e: MouseEvent<SVGSVGElement>) => {
    const rect = e.currentTarget.getBoundingClientRect()
    const px = e.clientX - rect.left
    const py = e.clientY - rect.top
    const col = Math.floor((px - AXIS_W) / (colW || 1))
    const row = Math.floor((py - TOP_H) / rowH)
    if (col < 0 || col >= n || row < 0 || row >= rows) {
      setHover(null)
      return
    }
    setHover({ col, row, left: px })
  }

  // The index's path through the session, as one line over the grid.
  const spotPath = columns
    .map((c, i) => (c.spotPrice > 0 ? `${(xOf(i) + colW / 2).toFixed(1)},${yOfPrice(c.spotPrice).toFixed(1)}` : null))
    .filter(Boolean)
    .join(' ')

  const labelEvery = Math.max(1, Math.ceil(16 / rowH))
  const timeTicks = n > 1 ? [0, Math.floor((n - 1) / 4), Math.floor((n - 1) / 2), Math.floor((3 * (n - 1)) / 4), n - 1] : [0]
  const bandFrom = band?.setAtUtc ? columns.findIndex((c) => utcMs(c.minuteUtc) >= utcMs(band.setAtUtc)) : -1
  const bandLines =
    band && band.state === 'set' && bandFrom >= 0
      ? [
          { v: band.upper, cls: 'cm-band' },
          { v: band.lower, cls: 'cm-band' },
          ...(band.expiryDay ? [{ v: band.wideUpper, cls: 'cm-band cm-band--wide' }, { v: band.wideLower, cls: 'cm-band cm-band--wide' }] : []),
        ].filter((l): l is { v: number; cls: string } => l.v != null && l.v <= top + step / 2 && l.v >= (strikes[rows - 1]?.s ?? 0) - step / 2)
      : []

  const hc = hover ? columns[hover.col] : null
  const hs = hover ? strikes[hover.row] : null
  const hv = hc && hs ? heatValues(hc, side, measure)[hs.i] : null
  const hOi = hc && hs ? (side === 'calls' ? hc.callOi : hc.putOi)[hs.i] : null
  const hChange = hc && hs ? (side === 'calls' ? hc.callOiChange : hc.putOiChange)[hs.i] : null

  return (
    <div ref={ref} className="cm-heat" onMouseLeave={() => setHover(null)}>
      {width > 0 && (
        <div className="cm-heat__stage" style={{ height }}>
          <canvas ref={canvasRef} className="cm-heat__cells" style={{ left: AXIS_W, top: TOP_H }} />
          <svg
            width={width}
            height={height}
            className="cm-heat__over"
            onMouseMove={onMove}
            onClick={() => hover && onPick(hover.col)}
            role="img"
            aria-label={`${data.underlying} ${side === 'calls' ? 'call' : 'put'} open interest by strike and minute`}
          >
            {/* Minutes from the option history, marked along the top. */}
            {columns.map((c, i) =>
              c.source === 'history' ? <rect key={i} x={xOf(i)} y={1} width={Math.max(1, colW)} height={TOP_H - 3} className="cm-heat__hist" /> : null,
            )}
            {strikes.map(({ s }, r) =>
              r % labelEvery === 0 ? (
                <text key={s} x={AXIS_W - 6} y={TOP_H + r * rowH + rowH / 2} dy="0.35em" textAnchor="end" className="oc-tick">
                  {s.toLocaleString('en-IN')}
                </text>
              ) : null,
            )}
            {timeTicks.map((i, k) => (
              <text key={k} x={xOf(i) + colW / 2} y={height - 6} className="oc-tick" textAnchor={k === 0 ? 'start' : k === timeTicks.length - 1 ? 'end' : 'middle'}>
                {istHm(columns[i]?.minuteUtc)}
              </text>
            ))}
            {bandLines.map((l, k) => (
              <line key={k} x1={xOf(bandFrom)} x2={AXIS_W + plotW} y1={yOfPrice(l.v)} y2={yOfPrice(l.v)} className={l.cls} />
            ))}
            {spotPath && <polyline points={spotPath} className="cm-heat__spot" />}
            {selected >= 0 && <rect x={xOf(selected)} y={TOP_H} width={Math.max(1.5, colW)} height={rows * rowH} className="cm-heat__selected" />}
            {hover && <rect x={xOf(hover.col)} y={TOP_H + hover.row * rowH} width={Math.max(1.5, colW)} height={rowH} className="cm-heat__hover" />}
          </svg>
          {hc && hs && (
            <div className="oc-tooltip cm-heat__tip" style={{ left: Math.min(Math.max(hover!.left, 110), Math.max(110, width - 110)) }}>
              <b>
                {istHm(hc.minuteUtc)} IST · {hs.s.toLocaleString('en-IN')} {side === 'calls' ? 'CE' : 'PE'}
              </b>
              <span>OI change {hChange == null ? '—' : compactSigned(hChange)}</span>
              <span>OI {hOi == null ? '—' : compactIndian(hOi)}</span>
              <span className="muted">index {price(hc.spotPrice)}</span>
              {hc.source === 'history' && <span className="warn">from the option history · change since the first bar</span>}
              {hv == null && <span className="muted">no reading at this strike</span>}
            </div>
          )}
        </div>
      )}
    </div>
  )
}

// --- under the grid ---------------------------------------------------------------

function MinuteReadout({ data, index, side }: { data: ChainHeatmap; index: number; side: HeatSide }) {
  const column = data.columns[index]
  if (!column) return null
  const changes = side === 'calls' ? column.callOiChange : column.putOiChange
  const oi = side === 'calls' ? column.callOi : column.putOi
  const movers = minuteMovers(data.strikes, changes)
  const total = changes.reduce<number>((s, v) => s + (v ?? 0), 0)
  const totalOi = oi.reduce<number>((s, v) => s + (v ?? 0), 0)
  const name = side === 'calls' ? 'CE' : 'PE'
  const list = (rows: { strike: number; value: number }[]) =>
    rows.length ? rows.map((r) => `${r.strike.toLocaleString('en-IN')} ${compactSigned(r.value)}`).join(' · ') : 'none'
  return (
    <p className="cm-readout small">
      <b className="mono">{istHm(column.minuteUtc)} IST</b> · index <span className="mono">{price(column.spotPrice)}</span> · {name} OI on these
      strikes <span className="mono">{compactIndian(totalOi)}</span>, change <span className="mono">{compactSigned(total)}</span>
      {column.source === 'history' && <span className="warn"> · from the option history</span>}
      <br />
      Largest build-up: <span className="mono">{list(movers.build)}</span>
      <br />
      Largest unwinding: <span className="mono">{list(movers.unwind)}</span>
    </p>
  )
}

function HeatLegend({ data, side, measure, band }: { data: ChainHeatmap; side: HeatSide; measure: HeatMeasure; band: StraddleBand | undefined }) {
  const max = heatScaleMax(data.columns, side, measure)
  const history = data.columns.filter((c) => c.source === 'history').length
  const caption = bandCaption(band)
  return (
    <div className="cm-legend small">
      {measure === 'change' ? (
        <span className="cm-legend__item">
          <span className="mono">{compactSigned(-max)}</span>
          <span className="cm-ramp cm-ramp--diverging" aria-hidden="true" />
          <span className="mono">{compactSigned(max)}</span>
          <span className="muted">unwinding · build-up (strongest 2% capped)</span>
        </span>
      ) : (
        <span className="cm-legend__item">
          <span className="mono">0</span>
          <span className="cm-ramp cm-ramp--sequential" aria-hidden="true" />
          <span className="mono">{compactIndian(max)}</span>
          <span className="muted">open interest</span>
        </span>
      )}
      <span className="cm-legend__item">
        <span className="cm-key cm-key--spot" aria-hidden="true" /> index
      </span>
      {caption && (
        <span className="cm-legend__item">
          <span className="cm-key cm-key--band" aria-hidden="true" /> {caption}
          {band?.expiryDay && (
            <>
              {' '}
              <span className="cm-key cm-key--wide" aria-hidden="true" /> wide band
            </>
          )}
        </span>
      )}
      {history > 0 && (
        <span className="cm-legend__item">
          <span className="cm-key cm-key--hist" aria-hidden="true" /> {history} {history === 1 ? 'minute' : 'minutes'} from Dhan&apos;s 1-minute option
          history (ATM±10 only, change since the session&apos;s first bar)
        </span>
      )}
    </div>
  )
}
