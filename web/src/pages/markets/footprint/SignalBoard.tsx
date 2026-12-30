/**
 * The signal over the footprint: which side the market is on, the trade side
 * that follows (calls, puts, or wait), the strike and the price where the
 * reading starts to fail. A dial for how one-sided it is, and the whole day
 * under it as a strip to drag through. The readings are the Market side page's
 * own (lib/marketSide.ts), so the two pages always say the same, and its
 * record is said here too: a reading of now, not of what comes next.
 */
import { Link } from 'react-router-dom'
import {
  AFTER,
  LOOKBACK,
  READ_EVERY,
  SIDE_KEYS,
  SIDE_RECORD,
  afterwards,
  movementOf,
  sceneOf,
  signalOf,
  sinceMinute,
  strikesFor,
  tally,
  type Movement,
  type SideReading,
} from '../../../lib/marketSide'
import type { OptionChain } from '../../../lib/types'
import { clock, price0, price2 } from '../../../lib/volumeProfile'

const MOVEMENT: Record<Movement, string> = { up: 'Market is going up', down: 'Market is going down', sideways: 'Market is sideways' }
const shortDate = (day: string) => new Date(`${day}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' })

export function SignalBoard({
  readings,
  index,
  minutes,
  day,
  live,
  chain,
  chainError,
  onPick,
}: {
  readings: readonly SideReading[]
  index: number
  /** The session's length, minutes from 09:15. */
  minutes: number
  day: string
  live: boolean
  chain: OptionChain | undefined
  chainError: boolean
  /** A reading picked on the strip; null for the latest. */
  onPick: (minute: number | null) => void
}) {
  const r = readings[index]
  const { trade, lean } = signalOf(r)
  const newest = index === readings.length - 1
  const since = sinceMinute(readings, index)
  const mine = SIDE_KEYS.filter((k) => r.votes[k] === (r.side === 'sell' ? -1 : 1)).length
  const known = SIDE_KEYS.filter((k) => r.votes[k] != null).length
  const after = afterwards(readings, index)
  const t = tally(readings)
  const s = SIDE_RECORD
  const tone = trade === 'CE' ? 'buy' : trade === 'PE' ? 'sell' : 'wait'

  return (
    <section className={`fpsig fpsig--${tone}`} aria-label="Signal">
      <div className="fpsig__call">
        <Dial score={r.score} />
        <div aria-live={live && newest ? 'polite' : undefined}>
          <p className="fpsig__when">
            {newest ? (live ? 'Signal now' : 'Last signal of the day') : 'Signal'} · {clock(r.minute)}
            {!newest && (
              <button type="button" className="fpsig__latest" onClick={() => onPick(null)}>
                Go to latest
              </button>
            )}
          </p>
          <h2 className="fpsig__title">{trade ? `${trade === 'CE' ? '▲' : '▼'} ${trade} side` : 'Wait'}</h2>
          <p className="fpsig__sub">
            {trade
              ? `${trade === 'CE' ? 'Buyers' : 'Sellers'} are strong: ${mine} of ${known} checks agree, since ${clock(since)}.`
              : lean
                ? `Leaning to ${lean}, but only ${mine} of ${known} checks agree. Three are needed.`
                : 'The checks do not agree on a side, so there is none to trade.'}
          </p>
        </div>
      </div>

      <div className="fpsig__move">
        <h3>{MOVEMENT[movementOf(r)]}</h3>
        <ul>
          {sceneOf(r).map((x) => (
            <li key={x}>{x}</li>
          ))}
          {after != null && Math.round(after) !== 0 && (
            <li>
              What came after: in the next {AFTER} minutes price went {price0(Math.abs(after))} points {after > 0 ? 'this way' : 'the other way'}.
            </li>
          )}
        </ul>
      </div>

      <Trade r={r} trade={trade} chain={chain} error={chainError} />

      <Strip readings={readings} index={index} minutes={minutes} onPick={onPick} />

      <p className="fpsig__record">
        <b>How far to trust it:</b> over {s.days} days, NIFTY went the signal's way in the next {AFTER} minutes {Math.round(s.right)}% of the time, like a coin toss
        {t.strong > 0 && `; this day ${t.right} of ${t.strong}`}. It says who is ahead now. Do not buy on it alone.{' '}
        <Link to={`/markets/side?day=${day}${newest ? '' : `&at=${r.minute}`}`}>See all five checks</Link>
      </p>
    </section>
  )
}

const CX = 80
const CY = 78
const at = (deg: number, radius: number) => {
  const a = ((180 - deg) * Math.PI) / 180
  return `${(CX + radius * Math.cos(a)).toFixed(2)},${(CY - radius * Math.sin(a)).toFixed(2)}`
}

/** A half dial of eleven steps, all selling on the left to all buying on the right. */
function Dial({ score }: { score: number }) {
  const step = 180 / 11
  return (
    <svg className="fpsig__dial" viewBox="0 0 160 100" role="img" aria-label={`${score} on a dial from -5, all selling, to +5, all buying`}>
      {Array.from({ length: 11 }, (_, i) => {
        const k = i - 5
        const a = i * step + 1
        const b = (i + 1) * step - 1
        const on = k < 0 ? score <= k : k > 0 ? score >= k : score === 0
        return (
          <path
            key={k}
            d={`M${at(a, 70)}A70,70 0 0 1 ${at(b, 70)}L${at(b, 54)}A54,54 0 0 0 ${at(a, 54)}Z`}
            className={`fpsig__seg fpsig__seg--${k < 0 ? 'sell' : k > 0 ? 'buy' : 'mid'}${on ? ' is-on' : ''}`}
          />
        )
      })}
      <g className="fpsig__needle" style={{ transform: `rotate(${score * step}deg)`, transformOrigin: `${CX}px ${CY}px` }}>
        <path d={`M${CX - 3.5},${CY}L${CX},${CY - 48}L${CX + 3.5},${CY}Z`} />
      </g>
      <circle cx={CX} cy={CY} r={6} className="fpsig__hub" />
      <text x={18} y={96} textAnchor="middle" className="fpsig__end fpsig__end--sell">Selling</text>
      <text x={142} y={96} textAnchor="middle" className="fpsig__end fpsig__end--buy">Buying</text>
    </svg>
  )
}

function Trade({ r, trade, chain, error }: { r: SideReading; trade: 'CE' | 'PE' | null; chain: OptionChain | undefined; error: boolean }) {
  if (!trade)
    return (
      <div className="fpsig__trade">
        <h3>Strike</h3>
        <p className="fpsig__muted">None while the signal says wait.</p>
      </div>
    )
  const lot = chain?.header?.lotSize ?? 65
  const rows = strikesFor(chain, trade === 'CE' ? 'buy' : 'sell', lot)
  const x = rows.find((row) => row.place === 'ITM') ?? rows[0]
  const holdsAverage = r.votes.average === (trade === 'CE' ? 1 : -1)
  return (
    <div className="fpsig__trade">
      <h3>Strike</h3>
      {x ? (
        <>
          <p className="fpsig__strike">
            <b>
              {price0(x.strike)} {x.type}
            </b>{' '}
            {shortDate(chain!.expiryDate.slice(0, 10))}
          </p>
          <p>
            ₹{price2(x.premium)}, one lot ₹{price0(x.lotCost)}
          </p>
        </>
      ) : (
        <p className="fpsig__muted">{error ? 'The option chain could not be read.' : chain ? 'The chain has no price for this minute.' : 'Reading the option chain…'}</p>
      )}
      {holdsAverage && (
        <p className="fpsig__fail">
          Weakens if the future goes back {trade === 'CE' ? 'under' : 'over'} <b>{price0(r.average)}</b>, the day's average price.
        </p>
      )}
    </div>
  )
}

/** The day's readings in a strip: up and green for buying, down and red for selling, full colour when strong. Drag it, or use the arrow keys. */
function Strip({ readings, index, minutes, onPick }: { readings: readonly SideReading[]; index: number; minutes: number; onPick: (minute: number | null) => void }) {
  const last = readings[readings.length - 1].minute
  const slots = Math.floor((Math.max(minutes, last) - LOOKBACK) / READ_EVERY) + 1
  const r = readings[index]
  const pos = (minute: number) => ((minute - LOOKBACK) / READ_EVERY + 0.5) / slots
  const { trade, lean } = signalOf(r)
  const hours = Array.from({ length: 7 }, (_, i) => 45 + i * 60).filter((m) => m <= minutes)
  const pick = (minute: number) => {
    const near = readings.reduce((a, b) => (Math.abs(b.minute - minute) < Math.abs(a.minute - minute) ? b : a))
    onPick(near.minute === last ? null : near.minute)
  }
  return (
    <div className="fpsig__strip">
      <svg viewBox={`0 0 ${slots * 10} 44`} preserveAspectRatio="none" aria-hidden="true">
        <rect x={pos(r.minute) * slots * 10 - 5} y={0} width={10} height={44} className="fpsig__at" />
        <line x1={0} x2={slots * 10} y1={22} y2={22} className="fpsig__mid" vectorEffect="non-scaling-stroke" />
        {readings.map((x) => {
          const h = Math.max(1, Math.abs(x.score) * 4.2)
          const cls = x.side ? `is-${x.side}${x.strong ? ' is-strong' : ''}` : 'is-none'
          return <rect key={x.minute} x={pos(x.minute) * slots * 10 - 4} width={8} y={x.score > 0 ? 22 - h : x.score < 0 ? 22 : 21} height={x.score === 0 ? 2 : h} className={`fpsig__tick ${cls}`} />
        })}
      </svg>
      <div className="fpsig__hours" aria-hidden="true">
        {hours.map((m) => (
          <span key={m} style={{ left: `${pos(m) * 100}%` }}>
            {clock(m)}
          </span>
        ))}
      </div>
      <input
        type="range"
        min={LOOKBACK}
        max={LOOKBACK + (slots - 1) * READ_EVERY}
        step={READ_EVERY}
        value={r.minute}
        onChange={(e) => pick(Number(e.target.value))}
        aria-label="The day's signals"
        aria-valuetext={`${clock(r.minute)}: ${trade ? `${trade} side` : lean ? `wait, leaning to ${lean}` : 'wait'}`}
      />
    </div>
  )
}
