/**
 * /markets/side (admin): which side is stronger in NIFTY now, what the scene
 * is, and the strike that side points to. It joins what the Footprint, Volume
 * profile, Flow chart and Option chain pages read into one answer
 * (lib/marketSide.ts), for the newest minute or any minute of the day picked on
 * the chart, with what price did after each reading. The record under it says
 * how often such a reading was followed: about half the time, so it describes
 * the market and is not a signal. No strategy reads it.
 */
import { useMemo, type ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { EmptyState, InlineError, Loading, Panel } from '../../../components/ui'
import {
  AFTER,
  READ_EVERY,
  SIDE_KEYS,
  SIDE_RECORD,
  SIDE_TEXT,
  afterwards,
  sceneOf,
  sideReadings,
  sideTitle,
  strikesFor,
  tally,
  usualMove,
  voteCount,
  type SideKey,
  type SideReading,
} from '../../../lib/marketSide'
import { useFootprint, useOptionChainView, useOptionFlow, useVolumeProfile, useVolumeZones } from '../../../lib/queries'
import type { OptionChain } from '../../../lib/types'
import { clock, dayLabel, price0, price2, profile } from '../../../lib/volumeProfile'
import { istMinute, nearestZones, zoneRange } from '../../../lib/volumeZones'
import { SideDayChart } from './SideDayChart'
import './marketSide.css'

const NIFTY = 'NIFTY'
const OPEN_MINUTE = 555

const minuteOf = (utc: string) => istMinute(utc).minute
const utcAt = (day: string, minute: number) => new Date(Date.parse(`${day}T00:00:00+05:30`) + (OPEN_MINUTE + minute) * 60_000).toISOString()
const shortDate = (day: string) => new Date(`${day}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' })

export function MarketSidePage() {
  const [params, setParams] = useSearchParams()
  const asked = params.get('day')
  const at = Number(params.get('at')) || null
  const set = (changes: Record<string, string | null>) =>
    setParams(
      (p) => {
        const next = new URLSearchParams(p)
        for (const [k, v] of Object.entries(changes)) {
          if (v == null) next.delete(k)
          else next.set(k, v)
        }
        return next
      },
      { replace: true },
    )

  const vp = useVolumeProfile(NIFTY, asked, 2)
  const sessions = vp.data?.sessions ?? []
  const session = sessions[sessions.length - 1]
  const before = sessions[sessions.length - 2]
  const day = session?.date ?? null

  // The recorder holds two contracts around an expiry: the one it recorded most of.
  const ask = { date: day, barMinutes: READ_EVERY, step: 100 }
  const first = useFootprint({ ...ask, securityId: null }, day != null)
  const busiest = first.data?.session === day ? [...first.data.contracts].sort((a, b) => b.rows - a.rows)[0] : undefined
  const other = busiest && busiest.securityId !== first.data?.securityId ? busiest.securityId : null
  const second = useFootprint({ ...ask, securityId: other }, other != null)
  const footprint = (other != null ? second : first).data
  const flow = useOptionFlow(day ? NIFTY : '', day, 5)

  const live = Boolean(vp.data?.live && session && !session.complete)
  const readings = useMemo(() => {
    if (!session) return []
    const p = before ? profile(before, 10) : null
    const delta = footprint?.session === session.date ? footprint.bars.map((b) => ({ m0: minuteOf(b.startUtc), buy: b.buy, sell: b.sell })) : []
    const oi =
      flow.data?.sessionDate === session.date
        ? flow.data.candles.flatMap((c) => (c.oiDelta == null ? [] : [{ m1: minuteOf(c.startUtc) + 5, oiDelta: c.oiDelta }]))
        : []
    const all = sideReadings(session, p, delta, oi)
    if (session.complete || !vp.data) return all
    // A minute still trading is not read.
    const now = minuteOf(vp.data.serverUtc)
    return all.filter((r) => r.minute <= now)
  }, [session, before, footprint, flow.data, vp.data])

  const pinned = at != null ? readings.findIndex((r) => r.minute === at) : -1
  const index = pinned >= 0 ? pinned : readings.length - 1
  const reading = readings[index]
  const newest = index === readings.length - 1
  const pick = (i: number) => set({ at: i === readings.length - 1 ? null : String(readings[i].minute) })

  const latestDay = first.data?.sessions[0] ?? day
  const chain = useOptionChainView(day ? NIFTY : '', undefined, reading && day && !(newest && day === latestDay) ? utcAt(day, reading.minute) : undefined)
  const zones = useVolumeZones({ underlying: NIFTY, day, symbol: session?.futureSymbol ?? null, at: null, mode: 'fixed', timeframe: 5 }, { enabled: day != null && newest, live })

  const days = first.data?.sessions ?? (day ? [day] : [])
  const near = newest && zones.data && !zones.data.reason ? nearestZones(zones.data) : null

  return (
    <div className="page mside">
      <div className="mside__bar">
        <h1 className="mside__name">Market side</h1>
        <span className="muted">NIFTY future</span>
        {live && newest && (
          <span className="pill pill--live">
            <span className="pill__dot" />
            live
          </span>
        )}
        <div className="mside__controls">
          {!newest && (
            <button type="button" className="btn btn--sm" onClick={() => set({ at: null })}>
              Back to the latest
            </button>
          )}
          <label className="mside__field">
            <span className="muted">Day</span>
            <select className="field__input field__input--sm" value={day ?? ''} disabled={!days.length} onChange={(e) => set({ day: e.target.value === days[0] ? null : e.target.value, at: null })}>
              {day && !days.includes(day) && <option value={day}>{dayLabel(day)}</option>}
              {days.map((d) => (
                <option key={d} value={d}>
                  {dayLabel(d)}
                </option>
              ))}
            </select>
          </label>
        </div>
      </div>

      {vp.isPending ? (
        <Loading label="Reading the day…" />
      ) : vp.isError && !vp.data ? (
        <InlineError error={vp.error} />
      ) : !reading ? (
        <EmptyState>{vp.data?.reason ?? 'The first reading comes at 09:30, fifteen minutes after the open.'}</EmptyState>
      ) : (
        <>
          <div className="mside__top">
            <Now r={reading} day={day!} newest={newest} live={live}>
              {near && (near.above || near.below) && (
                <li>
                  {near.above ? `Next resistance ${near.above.label} at ${zoneRange(near.above)}` : 'No resistance zone above'}
                  {near.below ? `; next support ${near.below.label} at ${zoneRange(near.below)}` : '; no support zone below'}.
                </li>
              )}
            </Now>
            <Strike r={reading} chain={chain.isPlaceholderData ? undefined : chain.data} error={chain.isError} usual={usualMove(readings, reading.minute)} />
          </div>

          <Panel title="The day, reading by reading">
            <SideDayChart readings={readings} index={index} minutes={session!.sessionMinutes ?? 375} onPick={pick} />
            <DayTally readings={readings} index={index} />
          </Panel>

          <Panel title="The five checks">
            <Checks r={reading} />
          </Panel>

          <Record />
        </>
      )}
    </div>
  )
}

const tone = (side: SideReading['side']) => (side === 'buy' ? 'pos' : side === 'sell' ? 'neg' : 'muted')
const arrow = (side: SideReading['side']) => (side === 'buy' ? '▲' : side === 'sell' ? '▼' : '◆')

function Now({ r, day, newest, live, children }: { r: SideReading; day: string; newest: boolean; live: boolean; children: ReactNode }) {
  return (
    <section className={`mside__now mside__now--${r.side ?? 'none'}`} aria-live={live && newest ? 'polite' : undefined}>
      <p className="mside__when">
        {dayLabel(day)}, {clock(r.minute)} · NIFTY future {price2(r.price)}
      </p>
      <h2 className={`mside__title ${tone(r.side)}`}>
        <span aria-hidden="true">{arrow(r.side)}</span> {sideTitle(r)}
      </h2>
      <Tug score={r.score} />
      <p className="mside__count">Checks: {voteCount(r)}</p>
      <ul className="mside__scene">
        {sceneOf(r).map((s) => (
          <li key={s}>{s}</li>
        ))}
        {children}
      </ul>
    </section>
  )
}

/** Five steps to each side of the middle, filled by the score. */
function Tug({ score }: { score: number }) {
  return (
    <div className="mside__tug" role="img" aria-label={`Score ${score} on a scale from -5 (all selling) to +5 (all buying)`}>
      <span className="mside__tug-end neg">Selling</span>
      <div className="mside__tug-cells">
        {[-5, -4, -3, -2, -1, 1, 2, 3, 4, 5].map((k) => {
          const on = k < 0 ? score <= k : score >= k
          return <span key={k} className={`mside__cell${on ? (k < 0 ? ' is-sell' : ' is-buy') : ''}${k === -1 ? ' mside__cell--mid' : ''}`} />
        })}
      </div>
      <span className="mside__tug-end pos">Buying</span>
    </div>
  )
}

function Strike({ r, chain, error, usual }: { r: SideReading; chain: OptionChain | undefined; error: boolean; usual: number | null }) {
  if (!r.side)
    return (
      <section className="mside__strike">
        <h3>Strike</h3>
        <p className="mside__none">None: no side is ahead, so there is no side to pick a strike for.</p>
      </section>
    )
  const lot = chain?.header?.lotSize ?? 65
  const rows = strikesFor(chain, r.side, lot)
  const main = rows.find((x) => x.place === 'ITM') ?? rows[0]
  return (
    <section className="mside__strike">
      <h3>Strike on the {r.side === 'buy' ? 'buying' : 'selling'} side</h3>
      {!main ? (
        <p className="mside__none">{error ? 'The option chain could not be read.' : chain ? 'The chain has no prices for this minute.' : 'Reading the option chain…'}</p>
      ) : (
        <>
          <p className="mside__pick">
            <b>
              {price0(main.strike)} {main.type}
            </b>
            <span className="muted">expiry {shortDate(chain!.expiryDate.slice(0, 10))}</span>
          </p>
          <p className="mside__cost">
            ₹{price2(main.premium)} · one lot of {lot} costs ₹{price0(main.lotCost)}
          </p>
          {main.needed != null && (
            <p className="mside__need">
              NIFTY must go <b>{price0(Math.ceil(main.needed))} points {r.side === 'buy' ? 'up' : 'down'}</b> in half an hour just to earn back the costs.
              {usual != null && ` Its usual half hour that day: ${price0(usual)} points, either way.`}
            </p>
          )}
          <table className="mside__strikes">
            <thead>
              <tr>
                <th>Strike</th>
                <th>Premium</th>
                <th>One lot</th>
                <th title="How much the premium moves for 10 points of NIFTY">Per 10 pts</th>
                <th title="Points NIFTY must go this way in half an hour to earn back the spread, the charges and the time value">Needs</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((x) => (
                <tr key={x.strike} className={x === main ? 'is-main' : undefined}>
                  <td>
                    {price0(x.strike)} {x.type} <span className="muted">{x.place}</span>
                  </td>
                  <td>₹{price2(x.premium)}</td>
                  <td>₹{price0(x.lotCost)}</td>
                  <td>₹{(x.delta * 10).toFixed(1)}</td>
                  <td>{x.needed == null ? '–' : `${Math.ceil(x.needed)} pts`}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <p className="mside__small">
            One strike in the money, nearest expiry: what our own strategies buy. It only follows the side above, which is <b>not a buy signal</b> (see the record below).
          </p>
        </>
      )}
    </section>
  )
}

function DayTally({ readings, index }: { readings: SideReading[]; index: number }) {
  const t = tally(readings)
  const r = readings[index]
  const after = afterwards(readings, index)
  return (
    <p className="mside__tally">
      {t.strong > 0 ? (
        <>
          This day a side was strong at <b>{t.strong}</b> of the quarter hours; price went that way in the next {AFTER} minutes after <b>{t.right}</b> of them.
        </>
      ) : (
        'No strong reading has had its half hour yet this day.'
      )}
      {after != null && (
        <>
          {' '}
          After {clock(r.minute)}: {after === 0 ? 'no move' : `${price0(Math.abs(after))} points ${after > 0 ? 'that way' : 'the other way'}`}.
        </>
      )}
    </p>
  )
}

function Checks({ r }: { r: SideReading }) {
  const share = (v: number | null) => (v == null ? 'not recorded' : `${Math.round(50 + v * 50)}% buying, ${Math.round(50 - v * 50)}% selling`)
  const value: Record<SideKey, string> = {
    now: share(r.nowShare),
    day: share(r.dayShare),
    average: `${price0(r.price)} against ${price0(r.average)}`,
    value: r.votes.value == null ? 'no previous day' : r.votes.value === 1 ? 'above it' : r.votes.value === -1 ? 'under it' : 'inside it',
    oi: r.oiDelta == null ? 'not recorded' : r.oiDelta > 0 ? 'puts written more' : r.oiDelta < 0 ? 'calls written more' : 'even',
  }
  return (
    <ul className="mside__checks">
      {SIDE_KEYS.map((k) => {
        const v = r.votes[k]
        const side = v === 1 ? 'buy' : v === -1 ? 'sell' : null
        return (
          <li key={k}>
            <div>
              <b>{SIDE_TEXT[k].title}</b>
              <span className="muted">{SIDE_TEXT[k].how}</span>
            </div>
            <span className="mside__value">{value[k]}</span>
            <span className={`mside__vote ${tone(side)}`}>{v == null ? '–' : side ? `${arrow(side)} ${side === 'buy' ? 'Buying' : 'Selling'}` : 'Neither'}</span>
          </li>
        )
      })}
    </ul>
  )
}

function Record() {
  const s = SIDE_RECORD
  return (
    <section className="mside__record" role="note">
      <h3>Can it be trusted for the next move? No.</h3>
      <p>
        We ran the same rules over {s.days} days ({s.from} to {s.to}). After a strong reading, NIFTY went that way in the next {AFTER} minutes{' '}
        <b>{Math.round(s.right)}% of the time</b> ({price0(s.readings)} readings, {s.points} points on average): the same as tossing a coin. So this page says who is ahead now, not what comes
        next.
      </p>
      <p className="muted">
        Those years have no recorded buyers and sellers or option chain, so rising and falling minutes stood in for the first two checks and the last was left out. On the {s.recorded.days} days with
        everything recorded ({s.recorded.from} to {s.recorded.to}) it was {Math.round(s.recorded.right)}% of {s.recorded.readings}, too few to tell. The buyer and seller split is itself estimated: see{' '}
        <Link to="/markets/footprint">Footprint</Link>. Levels: <Link to="/markets/volume-profile">Volume profile</Link>. No strategy uses this page.
      </p>
    </section>
  )
}
