/**
 * Start here → "What this could grow to": the goal's money year by year at
 * its type's past middle growth (the line), with the band between the funds a
 * quarter of the way up and down the type (the 25th and 75th percentile
 * growth). One series, one y-axis, a crosshair with a tooltip (pointer, touch
 * and arrow keys) and the same numbers as a table; the years slider is the
 * plan's (StartHerePlan.tsx).
 * The arithmetic is lib/startHere.ts planPath.
 */

import { useEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent, type RefObject } from 'react'
import { formatInrWhole } from '../../lib/format'
import { planPath, type Plan } from '../../lib/startHere'
import type { StartText } from '../../lib/startHereText'

const HEIGHT = 240
const PAD = { top: 14, right: 14, bottom: 28, left: 56 }

/** ₹ on an axis, as people say it: ₹0, in full under ₹10,000, then K, L (lakh) and from ₹1 crore Cr ("₹50L", "₹1Cr"). */
function axisRupees(v: number, step: number): string {
  if (v === 0) return '₹0'
  if (v >= 1e7) return `₹${trim(v / 1e7)}Cr`
  if (step >= 1e5 || v >= 1e5) return `₹${trim(v / 1e5)}L`
  if (step >= 1e3 && v >= 1e4) return `₹${trim(v / 1e3)}K`
  return formatInrWhole(v)
}

function trim(n: number): string {
  return Number.isInteger(n) ? String(n) : n.toFixed(n < 10 ? 1 : 0).replace(/\.0$/, '')
}

/** A clean step for about four gridlines up to `max`: 1, 2 or 5 times a power of ten. */
function niceStep(max: number): number {
  const raw = max / 4
  const p = Math.pow(10, Math.floor(Math.log10(Math.max(raw, 1))))
  for (const k of [1, 2, 5, 10]) if (k * p >= raw) return k * p
  return 10 * p
}

function useWidth<T extends HTMLElement>(): [RefObject<T | null>, number] {
  const ref = useRef<T>(null)
  const [width, setWidth] = useState(600)
  useEffect(() => {
    const el = ref.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const ro = new ResizeObserver(([e]) => setWidth(Math.max(260, Math.round(e.contentRect.width))))
    ro.observe(el)
    return () => ro.disconnect()
  }, [])
  return [ref, width]
}

export function GrowthChart({
  t,
  plan,
  typeName,
  middlePct,
  lowPct,
  highPct,
  years,
}: {
  t: StartText
  plan: Plan
  typeName: string
  middlePct: number
  lowPct: number | null
  highPct: number | null
  years: number
}) {
  const [box, width] = useWidth<HTMLDivElement>()
  const [at, setAt] = useState<number | null>(null)

  const paths = useMemo(() => {
    const middle = planPath(plan, years, middlePct)
    const low = lowPct == null ? null : planPath(plan, years, lowPct)
    const high = highPct == null ? null : planPath(plan, years, highPct)
    return { middle, low, high }
  }, [plan, years, middlePct, lowPct, highPct])

  const top = Math.max(...paths.middle.map((p) => p.value), ...(paths.high?.map((p) => p.value) ?? [0]))
  const step = niceStep(top)
  const yMax = Math.max(step, Math.ceil(top / step) * step)
  const plotW = width - PAD.left - PAD.right
  const plotH = HEIGHT - PAD.top - PAD.bottom
  const months = years * 12
  const x = (month: number) => PAD.left + (plotW * month) / months
  const y = (v: number) => PAD.top + plotH - (plotH * v) / yMax
  const line = (pts: { month: number; value: number }[]) =>
    pts.map((p, i) => `${i ? 'L' : 'M'}${x(p.month).toFixed(1)},${y(p.value).toFixed(1)}`).join('')
  const band =
    paths.low && paths.high
      ? `${line(paths.high)}L${[...paths.low]
          .reverse()
          .map((p) => `${x(p.month).toFixed(1)},${y(p.value).toFixed(1)}`)
          .join('L')}Z`
      : null

  const yearTicks = Array.from({ length: years + 1 }, (_, i) => i).filter((i) => years <= 10 || i % (years <= 20 ? 2 : 5) === 0)
  const valueTicks = Array.from({ length: Math.round(yMax / step) + 1 }, (_, i) => i * step)

  const pick = (e: PointerEvent<SVGSVGElement>) => {
    const r = e.currentTarget.getBoundingClientRect()
    const month = ((e.clientX - r.left - PAD.left) / plotW) * months
    setAt(Math.min(years, Math.max(1, Math.round(month / 12))))
  }
  const keys = (e: KeyboardEvent<SVGSVGElement>) => {
    if (e.key === 'ArrowRight') setAt((a) => Math.min(years, (a ?? 0) + 1))
    else if (e.key === 'ArrowLeft') setAt((a) => Math.max(1, (a ?? 2) - 1))
    else return
    e.preventDefault()
  }

  const shown = at == null ? null : Math.min(at, years)
  const tip = shown == null ? null : { year: shown, middle: paths.middle[shown * 12], low: paths.low?.[shown * 12], high: paths.high?.[shown * 12] }
  const tipLeft = tip ? Math.min(Math.max(x(tip.year * 12) - 90, 0), width - 180) : 0

  return (
    <div className="sh-chart">
      <div className="sh-chart__box" ref={box}>
        <svg
          width={width}
          height={HEIGHT}
          role="img"
          aria-label={t.chartLabel(typeName)}
          tabIndex={0}
          onPointerMove={pick}
          onPointerDown={pick}
          onPointerLeave={(e) => {
            // A finger lifting also leaves: the tapped year's tooltip stays until the next tap.
            if (e.pointerType === 'mouse') setAt(null)
          }}
          onFocus={() => setAt((a) => a ?? years)}
          onBlur={() => setAt(null)}
          onKeyDown={keys}
        >
          {valueTicks.map((v) => (
            <g key={v}>
              <line className="sh-chart__grid" x1={PAD.left} x2={width - PAD.right} y1={y(v)} y2={y(v)} />
              <text className="sh-chart__tick" x={PAD.left - 6} y={y(v)} dy="0.32em" textAnchor="end">
                {axisRupees(v, step)}
              </text>
            </g>
          ))}
          <text className="sh-chart__tick" x={PAD.left - 14} y={HEIGHT - 8} textAnchor="end">
            {t.growSlider}
          </text>
          {yearTicks.map((i) => (
            <text key={i} className="sh-chart__tick" x={x(i * 12)} y={HEIGHT - 8} textAnchor="middle">
              {i}
            </text>
          ))}
          {band && <path className="sh-chart__band" d={band} />}
          <path className="sh-chart__line" d={line(paths.middle)} />
          {tip && (
            <g>
              <line className="sh-chart__cross" x1={x(tip.year * 12)} x2={x(tip.year * 12)} y1={PAD.top} y2={PAD.top + plotH} />
              <circle className="sh-chart__dot" cx={x(tip.year * 12)} cy={y(tip.middle.value)} r={4.5} />
            </g>
          )}
        </svg>
        {tip && (
          <div className="sh-chart__tip" style={{ left: tipLeft }} role="status">
            <div className="sh-chart__tip-title">{t.chartTipYear(tip.year)}</div>
            <div>
              <b>{formatInrWhole(Math.round(tip.middle.value / 1000) * 1000)}</b> {t.chartTipMiddle}
            </div>
            {tip.low && tip.high && (
              <div>
                <b>
                  {formatInrWhole(Math.round(tip.low.value / 1000) * 1000)} – {formatInrWhole(Math.round(tip.high.value / 1000) * 1000)}
                </b>{' '}
                {t.chartTipBand}
              </div>
            )}
            <div>
              <b>{formatInrWhole(tip.middle.invested)}</b> {t.chartTipPut}
            </div>
          </div>
        )}
      </div>
      <p className="sh-muted">
        {t.chartLine} {band ? t.chartBandKey : ''}
      </p>
      <details className="sh-chart__table">
        <summary>{t.chartTable}</summary>
        <div className="tablewrap">
          <table className="table table--sticky">
            <thead>
              <tr>
                <th scope="col">{t.chartColYear}</th>
                <th scope="col" className="r">
                  {t.chartTipPut}
                </th>
                <th scope="col" className="r">
                  {t.chartTipMiddle}
                </th>
                {paths.low && paths.high && (
                  <th scope="col" className="r">
                    {t.chartTipBand}
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {Array.from({ length: years }, (_, i) => i + 1).map((yr) => (
                <tr key={yr}>
                  <td>{yr}</td>
                  <td className="r num">{formatInrWhole(paths.middle[yr * 12].invested)}</td>
                  <td className="r num">{formatInrWhole(Math.round(paths.middle[yr * 12].value / 1000) * 1000)}</td>
                  {paths.low && paths.high && (
                    <td className="r num">
                      {formatInrWhole(Math.round(paths.low[yr * 12].value / 1000) * 1000)} –{' '}
                      {formatInrWhole(Math.round(paths.high[yr * 12].value / 1000) * 1000)}
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </div>
  )
}
