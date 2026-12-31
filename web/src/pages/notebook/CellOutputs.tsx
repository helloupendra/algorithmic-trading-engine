/** What a cell made: words, a line about the data, a table, bars, or a chart of candles. */

import { useState } from 'react'
import type { PointerEvent } from 'react'
import { niceTicks } from '../../lib/bars'
import { columnDigits, shortDay, showNumber } from '../../lib/notebook'
import type { CellOut } from '../../lib/notebook'
import { useWidth } from '../markets/chain/useWidth'

type Out<K extends CellOut['k']> = Extract<CellOut, { k: K }>

export function CellOutputs({ outs }: { outs: CellOut[] }) {
  return outs.map((out, i) => <One key={i} out={out} />)
}

function One({ out }: { out: CellOut }) {
  switch (out.k) {
    case 'text':
      return (
        <>
          <pre className="rn-text">{out.text}</pre>
          {out.cut && <p className="rn-note">Cut here: a notebook keeps the first part of a long text.</p>}
        </>
      )
    case 'data':
      return (
        <p className="rn-data">
          <span className={out.ok ? 'rn-ok' : 'rn-gap'}>{out.text}</span> <span className="muted">{out.note}</span>
        </p>
      )
    case 'error':
      return (
        <div className="rn-error" role="alert">
          {out.line != null && (
            <b>
              Line {out.line}
              {out.cell != null && ` of cell [${out.cell}]`}
            </b>
          )}
          <pre>{out.text}</pre>
        </div>
      )
    case 'table':
      return <TableOut out={out} />
    case 'bars':
      return <BarsOut out={out} />
    case 'candles':
      return <CandlesOut out={out} />
    default:
      return null // a kind a newer server sends
  }
}

function TableOut({ out }: { out: Out<'table'> }) {
  const digits = out.columns.map((_, i) => columnDigits(out.rows.map((r) => r[i])))
  const words = out.columns.map((_, i) => i < out.index || out.rows.some((r) => typeof r[i] === 'string'))
  const hidden = [
    out.total > out.rows.length && `the first ${out.rows.length} of ${out.total.toLocaleString('en-IN')} rows`,
    out.wide > out.columns.length - out.index && `the first ${out.columns.length - out.index} of ${out.wide} columns`,
  ].filter(Boolean)
  return (
    <>
      <div className="rn-table">
        <table>
          <thead>
            <tr>
              {out.columns.map((c, i) => (
                <th key={i} className={words[i] ? 'rn-l' : undefined}>
                  {c}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {out.rows.map((row, r) => (
              <tr key={r}>
                {row.map((v, i) => (
                  <td key={i} className={words[i] ? 'rn-l' : undefined}>
                    {v == null ? '—' : typeof v === 'number' ? showNumber(v, digits[i]) : v}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {hidden.length > 0 && <p className="rn-note">Shown: {hidden.join(', ')}.</p>}
    </>
  )
}

/** The item under the pointer in a row of equal bands; a finger's touch keeps it until the next one. */
function useBand(count: number, left: number, right: number) {
  const [at, setAt] = useState<number | null>(null)
  const read = (e: PointerEvent<SVGSVGElement>) => {
    const x = e.clientX - e.currentTarget.getBoundingClientRect().left
    setAt(x < left || x > right ? null : Math.min(count - 1, Math.floor(((x - left) / (right - left)) * count)))
  }
  return {
    at,
    on: { onPointerMove: read, onPointerDown: read, onPointerLeave: (e: PointerEvent<SVGSVGElement>) => e.pointerType === 'mouse' && setAt(null) },
  }
}

/** One value: how far its digits go, the same for a whole chart. */
const digitsOf = (values: number[]) => Math.min(2, columnDigits(values))

function BarsOut({ out }: { out: Out<'bars'> }) {
  const [box, width] = useWidth<HTMLDivElement>()
  const height = 200
  const [left, right, top, bottom] = [50, width - 4, 10, height - 24]
  const values = out.rows.map((r) => r[1])
  const { min, max, ticks } = niceTicks(Math.min(0, ...values), Math.max(0, ...values))
  const y = (v: number) => top + ((bottom - top) * (max - v)) / (max - min || 1)
  const band = (right - left) / out.rows.length
  const { at, on } = useBand(out.rows.length, left, right)
  const every = Math.ceil(54 / Math.max(band, 0.1))
  const digits = digitsOf(values)
  const over = at == null ? null : out.rows[at]
  const summary = `${out.count.toLocaleString('en-IN')} ${out.count === 1 ? 'value' : 'values'}, ${out.above.toLocaleString('en-IN')} above zero, average ${showNumber(out.average, digits)}`

  return (
    <figure className="rn-fig">
      <figcaption>
        {out.title && <b>{out.title}</b>}
        <span>{over ? `${over[0]}: ${over[1] > 0 ? '+' : ''}${showNumber(over[1], digits)}` : summary}</span>
      </figcaption>
      <div ref={box}>
        {width > 0 && (
          <svg width={width} height={height} role="img" aria-label={`${out.title || 'Bars'}. ${summary}.`} {...on}>
            {ticks.map((t) => (
              <g key={t}>
                <line x1={left} x2={right} y1={y(t)} y2={y(t)} className={t === 0 ? 'rn-zero' : 'rn-grid'} />
                <text x={left - 8} y={y(t) + 4} textAnchor="end">
                  {showNumber(t, columnDigits(ticks))}
                </text>
              </g>
            ))}
            {out.rows.map(([label, v], i) => {
              const x = left + i * band + band / 2
              const w = Math.max(1, Math.min(band * 0.64, 34))
              return (
                <g key={i} opacity={at == null || at === i ? 1 : 0.45}>
                  <rect x={x - w / 2} width={w} y={Math.min(y(v), y(0))} height={Math.max(1, Math.abs(y(v) - y(0)))} rx={Math.min(2, w / 4)} className={v >= 0 ? 'rn-up' : 'rn-down'} />
                  {i % every === 0 && (
                    <text x={x} y={height - 6} textAnchor="middle">
                      {shortDay(label)}
                    </text>
                  )}
                </g>
              )
            })}
          </svg>
        )}
      </div>
      {out.note && <p className="rn-note">{out.note}</p>}
    </figure>
  )
}

function CandlesOut({ out }: { out: Out<'candles'> }) {
  const [box, width] = useWidth<HTMLDivElement>()
  const height = 290
  const [left, right, top, bottom] = [4, width - 62, 14, height - 24]
  const lows = out.rows.map((r) => r[3])
  const highs = out.rows.map((r) => r[2])
  const lo = Math.min(...lows, ...out.lines)
  const hi = Math.max(...highs, ...out.lines)
  const pad = (hi - lo || 1) * 0.06
  const { ticks } = niceTicks(lo, hi)
  const y = (v: number) => top + ((bottom - top) * (hi + pad - v)) / (hi - lo + 2 * pad)
  const band = (right - left) / out.rows.length
  const x = (i: number) => left + i * band + band / 2
  const { at, on } = useBand(out.rows.length, left, right)
  const digits = digitsOf(out.rows.flatMap((r) => r.slice(1) as number[]))

  // One day: a time every so often. Several: the day, where it starts.
  const oneDay = out.rows[0][0].slice(0, 10) === out.rows[out.rows.length - 1][0].slice(0, 10)
  const labels: [number, string][] = []
  out.rows.forEach(([t], i) => {
    const starts = i === 0 || out.rows[i - 1][0].slice(0, 10) !== t.slice(0, 10)
    const text = oneDay ? t.slice(11) : starts ? shortDay(t.slice(0, 10)) : ''
    const last = labels[labels.length - 1]
    if (text && (!last || x(i) - x(last[0]) >= 64)) labels.push([i, text])
  })
  const over = at == null ? null : out.rows[at]
  const first = out.rows[0]
  const last = out.rows[out.rows.length - 1]

  return (
    <figure className="rn-fig">
      <figcaption>
        {out.title && <b>{out.title}</b>}
        <span>
          {over
            ? `${shortDay(over[0].slice(0, 10))} ${over[0].slice(11)} · open ${showNumber(over[1], digits)} · high ${showNumber(over[2], digits)} · low ${showNumber(over[3], digits)} · close ${showNumber(over[4], digits)}`
            : `${shortDay(first[0].slice(0, 10))} ${first[0].slice(11)} to ${oneDay ? '' : `${shortDay(last[0].slice(0, 10))} `}${last[0].slice(11)} IST, ${out.rows.length.toLocaleString('en-IN')} candles`}
        </span>
      </figcaption>
      <div ref={box}>
        {width > 0 && (
          <svg width={width} height={height} role="img" aria-label={`${out.title || 'Candles'}: from ${first[0]} to ${last[0]} IST, last close ${showNumber(last[4], digits)}`} {...on}>
            {ticks
              .filter((t) => y(t) >= top - 4 && y(t) <= bottom && !out.lines.some((v) => Math.abs(y(v) - y(t)) < 13))
              .map((t) => (
                <g key={t}>
                  <line x1={left} x2={right} y1={y(t)} y2={y(t)} className="rn-grid" />
                  <text x={right + 8} y={y(t) + 4}>
                    {showNumber(t, columnDigits(ticks))}
                  </text>
                </g>
              ))}
            {at != null && <rect x={x(at) - band / 2} width={band} y={top} height={bottom - top} className="rn-over" />}
            {out.rows.map(([t, open, high, low, close], i) => {
              const w = Math.max(1, band * 0.64)
              return (
                <g key={t} className={close >= open ? 'rn-up' : 'rn-down'}>
                  <line x1={x(i)} x2={x(i)} y1={y(high)} y2={y(low)} />
                  <rect x={x(i) - w / 2} width={w} y={y(Math.max(open, close))} height={Math.max(1, Math.abs(y(open) - y(close)))} />
                </g>
              )
            })}
            {out.lines.map((v, i) => (
              <g key={i} className="rn-level">
                <line x1={left} x2={right} y1={y(v)} y2={y(v)} />
                <text x={right + 8} y={y(v) + 4}>
                  {showNumber(v, digits)}
                </text>
              </g>
            ))}
            {out.marks.map(([i, text]) => {
              const under = y(out.rows[i][3]) + 6
              const flip = x(i) > width * 0.7
              return (
                <g key={`${i}${text}`} className="rn-mark">
                  <path d={`M${x(i)} ${under}l-5 9h10z`} />
                  <text x={x(i) + (flip ? -10 : 10)} y={under + 11} textAnchor={flip ? 'end' : 'start'}>
                    {text}, {out.rows[i][0].slice(11)}
                  </text>
                </g>
              )
            })}
            {labels.map(([i, text]) => (
              <text key={i} x={Math.max(x(i), left + 16)} y={height - 6} textAnchor="middle">
                {text}
              </text>
            ))}
          </svg>
        )}
      </div>
      {out.note && <p className="rn-note">{out.note}</p>}
    </figure>
  )
}
