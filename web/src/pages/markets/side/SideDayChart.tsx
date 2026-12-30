/**
 * The day on the Market side page: the future's price above, and under it a
 * bar for every reading, up for buying votes and down for selling, solid when
 * the side is strong. Hover for a reading, click or use the arrow keys to put
 * the whole page at that minute.
 */
import { useState, type KeyboardEvent, type PointerEvent } from 'react'
import { AFTER, afterwards, sideTitle, type SideReading } from '../../../lib/marketSide'
import { clock, price0 } from '../../../lib/volumeProfile'
import { useWidth } from '../chain/useWidth'

const AXIS = 54
const PRICE_H = 190
const GAP = 26
const VOTE_H = 104
const TIME_H = 20
const H = PRICE_H + GAP + VOTE_H + TIME_H

export function SideDayChart({ readings, index, minutes, onPick }: { readings: SideReading[]; index: number; minutes: number; onPick: (i: number) => void }) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const [hover, setHover] = useState<number | null>(null)
  const plot = Math.max(0, width - AXIS)
  const x = (m: number) => (m / minutes) * plot
  const lo = Math.min(...readings.map((r) => r.price))
  const hi = Math.max(...readings.map((r) => r.price))
  const pad = Math.max(5, (hi - lo) * 0.08)
  const y = (p: number) => ((hi + pad - p) / (hi - lo + 2 * pad)) * PRICE_H
  const mid = PRICE_H + GAP + VOTE_H / 2
  const step = VOTE_H / 2 / 5
  const bar = Math.max(1.5, x(5) - 2)

  const near = (e: PointerEvent<SVGSVGElement>) => {
    const m = ((e.clientX - e.currentTarget.getBoundingClientRect().left) / plot) * minutes
    let best = 0
    readings.forEach((r, i) => {
      if (Math.abs(r.minute - m) < Math.abs(readings[best].minute - m)) best = i
    })
    return best
  }
  const onKey = (e: KeyboardEvent) => {
    const to = e.key === 'ArrowLeft' ? index - 1 : e.key === 'ArrowRight' ? index + 1 : null
    if (to == null || to < 0 || to >= readings.length) return
    e.preventDefault()
    onPick(to)
  }
  const shown = hover != null && hover < readings.length ? hover : null
  const tip = shown != null ? readings[shown] : null
  const after = shown != null ? afterwards(readings, shown) : null
  const ticks = [lo, (lo + hi) / 2, hi]
  const chosen = readings[index]

  return (
    <div className="mside__chart" ref={ref} tabIndex={0} onKeyDown={onKey} aria-label="The day's readings. Left and right arrows move by five minutes.">
      {width > 0 && (
        <svg width={width} height={H} role="img" aria-label="NIFTY future's price with the side's score every five minutes" onPointerMove={(e) => setHover(near(e))} onPointerLeave={() => setHover(null)} onClick={(e) => onPick(near(e as unknown as PointerEvent<SVGSVGElement>))}>
          {ticks.map((p) => (
            <g key={p}>
              <line className="mside__grid" x1={0} x2={plot} y1={y(p)} y2={y(p)} />
              <text x={plot + 8} y={y(p)} dominantBaseline="middle">
                {price0(p)}
              </text>
            </g>
          ))}
          <polyline className="mside__line" points={readings.map((r) => `${x(r.minute)},${y(r.price)}`).join(' ')} />
          <line className="mside__axis" x1={0} x2={plot} y1={mid} y2={mid} />
          <text x={plot + 8} y={mid - VOTE_H / 4} dominantBaseline="middle">
            Buying
          </text>
          <text x={plot + 8} y={mid + VOTE_H / 4} dominantBaseline="middle">
            Selling
          </text>
          {readings.map((r) =>
            r.score ? (
              <rect
                key={r.minute}
                className={`mside__bar2 ${r.score > 0 ? 'is-buy' : 'is-sell'}${r.strong ? ' is-strong' : ''}`}
                x={x(r.minute) - bar / 2}
                width={bar}
                y={r.score > 0 ? mid - r.score * step : mid}
                height={Math.abs(r.score) * step}
                rx={Math.min(2, bar / 3)}
              />
            ) : null,
          )}
          {[45, 105, 165, 225, 285, 345].map((m) => (
            <text key={m} x={x(m)} y={H - 6} textAnchor="middle">
              {clock(m)}
            </text>
          ))}
          {tip && shown !== index && <line className="mside__cross" x1={x(tip.minute)} x2={x(tip.minute)} y1={0} y2={H - TIME_H} />}
          <line className="mside__at" x1={x(chosen.minute)} x2={x(chosen.minute)} y1={0} y2={H - TIME_H} />
          <circle className="mside__dot" cx={x(chosen.minute)} cy={y(chosen.price)} r={5} />
        </svg>
      )}
      {tip && (
        <div className="mside__tip" style={x(tip.minute) > plot / 2 ? { right: width - x(tip.minute) + 12 } : { left: x(tip.minute) + 12 }}>
          <b>
            {clock(tip.minute)} · {sideTitle(tip)}
          </b>
          <span>
            {price0(tip.price)}, score {tip.score > 0 ? `+${tip.score}` : tip.score}
          </span>
          {tip.side && <span>{after == null ? `Next ${AFTER} min: not over` : `Next ${AFTER} min: ${price0(Math.abs(after))} points ${after >= 0 ? 'that way' : 'the other way'}`}</span>}
        </div>
      )}
    </div>
  )
}
