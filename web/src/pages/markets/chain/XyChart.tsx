/**
 * A small line chart on a numeric x axis (a strike, days to expiry, or an
 * instant), drawn as inline SVG at its container's width like the other charts
 * under the option chain (OptionChainAnalysis.tsx): one y axis, thin lines,
 * a crosshair with every series' value at the hovered x, and a legend only
 * when there is more than one series, the title naming a lone one.
 *
 * Series are told apart by stroke pattern as well as ink, so a neutral second
 * series next to the brand line reads without colour.
 */

import { useMemo, useState } from 'react'
import type { MouseEvent, ReactNode } from 'react'
import { useWidth } from './useWidth'

export interface XyPoint {
  x: number
  y: number | null
}

export interface XySeries {
  key: string
  label: string
  points: XyPoint[]
  /** A CSS colour or token: "var(--brand)". */
  stroke: string
  width?: number
  /** An SVG dash array: "4 3", "1.5 3". */
  dash?: string
  /** Dots on each point: for a few points (the term structure), not for a session's minutes. */
  dots?: boolean
}

export interface XyMarker {
  x: number
  label: string
  /** "spot" draws the chain page's spot line; anything else a quiet reference line. */
  tone?: 'spot' | 'ref'
}

export function XyChart({
  title,
  value,
  series,
  markers = [],
  xFormat,
  yFormat,
  height = 190,
  note,
  label,
}: {
  title: string
  value?: ReactNode
  series: XySeries[]
  markers?: XyMarker[]
  xFormat: (x: number) => string
  yFormat: (y: number) => string
  height?: number
  note?: ReactNode
  label: string
}) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hoverX, setHoverX] = useState<number | null>(null)

  const pad = { top: 12, right: 12, bottom: 22, left: 48 }
  const plotW = Math.max(0, width - pad.left - pad.right)
  const plotH = height - pad.top - pad.bottom

  const { xs, x0, x1, lo, hi } = useMemo(() => {
    const allX = new Set<number>()
    const ys: number[] = []
    for (const s of series)
      for (const p of s.points) {
        allX.add(p.x)
        if (p.y != null && Number.isFinite(p.y)) ys.push(p.y)
      }
    const sortedX = [...allX].sort((a, b) => a - b)
    let min = ys.length ? Math.min(...ys) : 0
    let max = ys.length ? Math.max(...ys) : 1
    if (min === max) {
      min -= Math.abs(min) * 0.02 || 1
      max += Math.abs(max) * 0.02 || 1
    }
    const padY = (max - min) * 0.1
    return { xs: sortedX, x0: sortedX[0] ?? 0, x1: sortedX[sortedX.length - 1] ?? 1, lo: min - padY, hi: max + padY }
  }, [series])

  const x = (v: number) => pad.left + (x1 === x0 ? plotW / 2 : ((v - x0) / (x1 - x0)) * plotW)
  const y = (v: number) => pad.top + plotH - ((v - lo) / (hi - lo)) * plotH

  const onMove = (e: MouseEvent<SVGSVGElement>) => {
    if (xs.length === 0) return
    const px = e.clientX - e.currentTarget.getBoundingClientRect().left
    let best = xs[0]
    for (const v of xs) if (Math.abs(x(v) - px) < Math.abs(x(best) - px)) best = v
    setHoverX(best)
  }

  const xTicks = useMemo(() => {
    if (xs.length <= 1) return xs
    const count = Math.max(2, Math.min(6, Math.floor(plotW / 90)))
    const out: number[] = []
    for (let i = 0; i < count; i++) out.push(xs[Math.round((i * (xs.length - 1)) / (count - 1))])
    return [...new Set(out)]
  }, [xs, plotW])

  const legend = series.length > 1
  const hovered = hoverX == null ? [] : series.map((s) => ({ s, p: s.points.find((p) => p.x === hoverX) })).filter((h) => h.p?.y != null)
  const empty = series.every((s) => s.points.every((p) => p.y == null))

  return (
    <figure className="oc-chart">
      <figcaption className="oc-chart__head">
        <span className="oc-chart__title">{title}</span>
        {legend &&
          series.map((s) => (
            <span key={s.key} className="oi-legend">
              <LineKey stroke={s.stroke} dash={s.dash} width={s.width} />
              {s.label}
            </span>
          ))}
        {value != null && <span className="oc-chart__value">{value}</span>}
      </figcaption>
      <div ref={ref} className="oc-chart__plot" onMouseLeave={() => setHoverX(null)}>
        {width > 0 && !empty && (
          <svg width={width} height={height} onMouseMove={onMove} role="img" aria-label={label}>
            {[hi - (hi - lo) * 0.1, (hi + lo) / 2, lo + (hi - lo) * 0.1].map((t, k) => (
              <g key={k}>
                <line x1={pad.left} x2={width - pad.right} y1={y(t)} y2={y(t)} className="oc-grid" />
                <text x={pad.left - 6} y={y(t) + 3.5} className="oc-tick" textAnchor="end">
                  {yFormat(t)}
                </text>
              </g>
            ))}
            {xTicks.map((t, i) => (
              <text key={t} x={x(t)} y={height - 6} className="oc-tick" textAnchor={i === 0 ? 'start' : i === xTicks.length - 1 ? 'end' : 'middle'}>
                {xFormat(t)}
              </text>
            ))}
            {markers
              .filter((m) => m.x >= x0 && m.x <= x1)
              .map((m) => (
                <g key={`${m.label}-${m.x}`}>
                  <line x1={x(m.x)} x2={x(m.x)} y1={pad.top} y2={pad.top + plotH} className={m.tone === 'spot' ? 'oc-spotline' : 'oc-refline'} />
                  <text x={x(m.x) + 4} y={pad.top + 9} className="oc-tick">
                    {m.label}
                  </text>
                </g>
              ))}
            {series.map((s) => (
              <g key={s.key}>
                {segments(s.points).map((seg, k) =>
                  seg.length === 1 ? (
                    <circle key={k} cx={x(seg[0].x)} cy={y(seg[0].y!)} r={2.5} fill={s.stroke} />
                  ) : (
                    <polyline
                      key={k}
                      points={seg.map((p) => `${x(p.x).toFixed(1)},${y(p.y!).toFixed(1)}`).join(' ')}
                      fill="none"
                      stroke={s.stroke}
                      strokeWidth={s.width ?? 2}
                      strokeDasharray={s.dash}
                      strokeLinejoin="round"
                      strokeLinecap="round"
                    />
                  ),
                )}
                {s.dots &&
                  s.points
                    .filter((p) => p.y != null)
                    .map((p) => <circle key={p.x} cx={x(p.x)} cy={y(p.y!)} r={4} fill={s.stroke} stroke="var(--surface)" strokeWidth={2} />)}
              </g>
            ))}
            {hoverX != null && hovered.length > 0 && (
              <g>
                <line x1={x(hoverX)} x2={x(hoverX)} y1={pad.top} y2={pad.top + plotH} className="oc-crosshair" />
                {hovered.map(({ s, p }) => (
                  <circle key={s.key} cx={x(hoverX)} cy={y(p!.y!)} r={4} fill={s.stroke} stroke="var(--surface)" strokeWidth={2} />
                ))}
              </g>
            )}
          </svg>
        )}
        {empty && <p className="oc-chart__note">Nothing to draw yet.</p>}
        {hoverX != null && hovered.length > 0 && (
          <div className="oc-tooltip" style={{ left: Math.min(Math.max(x(hoverX), 80), Math.max(80, width - 80)) }}>
            <b>{xFormat(hoverX)}</b>
            {hovered.map(({ s, p }) => (
              <span key={s.key}>
                {legend && (
                  <>
                    <LineKey stroke={s.stroke} dash={s.dash} width={s.width} /> {s.label}{' '}
                  </>
                )}
                {yFormat(p!.y!)}
              </span>
            ))}
          </div>
        )}
      </div>
      {note && <p className="oc-chart__note">{note}</p>}
    </figure>
  )
}

/** A run of points with a value: a missing reading breaks the line rather than bridging it. */
function segments(points: readonly XyPoint[]): XyPoint[][] {
  const out: XyPoint[][] = []
  let run: XyPoint[] = []
  for (const p of [...points].sort((a, b) => a.x - b.x)) {
    if (p.y == null || !Number.isFinite(p.y)) {
      if (run.length) out.push(run)
      run = []
    } else run.push(p)
  }
  if (run.length) out.push(run)
  return out
}

/** The legend's key: the series' own stroke and pattern, at legend size. */
export function LineKey({ stroke, dash, width = 2 }: { stroke: string; dash?: string; width?: number }) {
  return (
    <svg width={16} height={8} aria-hidden="true" className="cm-linekey">
      <line x1={1} x2={15} y1={4} y2={4} stroke={stroke} strokeWidth={Math.max(1.5, width)} strokeDasharray={dash} strokeLinecap="round" />
    </svg>
  )
}
