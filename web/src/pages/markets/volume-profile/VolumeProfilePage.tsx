/**
 * /markets/volume-profile (admin): the NIFTY future's volume profile (one
 * contract for every day shown, the nearest to expire on the last of them), built from its one-minute bars: where in price the day's volume
 * traded, the POC and the 70% value area, against yesterday's. One day with
 * its profile, or the last six side by side; drag across a day for the
 * profile of just those minutes. Support and resistance zones (the server's, from
 * the minutes closed by the moment asked for) are bands on the chart and a table
 * under it. The chart has the page's full width, the day's figures are under
 * it, and "Full screen" gives it the whole window. Live while the market is open
 * (polled every 15 s). Facts only: no rule here has been tested.
 */

import { useEffect, useMemo, useState, type KeyboardEvent } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useVolumeProfile, useVolumeZones } from '../../../lib/queries'
import { ZONE_TIMES, type ZoneMode } from '../../../lib/volumeZones'
import {
  SWEEP_AFTER,
  SWEEP_NAMES,
  SWEEP_SHORT,
  VP_ROWS,
  VP_TIMEFRAMES,
  candles,
  clock,
  dayLabel,
  fixedMinutes,
  highOf,
  lowOf,
  minutesOf,
  price0,
  prevLevels,
  price2,
  profile,
  readDay,
  shortDay,
  sweeps,
  volumeText,
  type FixedRange,
  type PrevLevels,
  type Profile,
  type Sweep,
  type VpRow,
  type VpSession,
  type VpTimeframe,
} from '../../../lib/volumeProfile'
import { VolumeProfileChart, type VpMode } from './VolumeProfileChart'
import { VolumeZonesSection } from './VolumeZonesSection'
import './volumeProfile.css'

const UNDERLYING = 'NIFTY'
const SESSIONS = 6

/** "NIFTY27JANFUT" from "NSE:NIFTY27JANFUT". */
const contractName = (symbol: string) => symbol.replace(/^[A-Z]+:/, '')

function istToday(): string {
  return new Date(Date.now() + 19_800_000).toISOString().slice(0, 10)
}

export function VolumeProfilePage() {
  const [params, setParams] = useSearchParams()
  const today = istToday()
  const upto = params.get('day') && params.get('day')! < today ? params.get('day')! : null
  const mode: VpMode = params.get('view') === 'all' ? 'all' : 'day'
  const tf = (VP_TIMEFRAMES.find((t) => String(t) === params.get('tf')) ?? 5) as VpTimeframe
  const row = (VP_ROWS.find((r) => String(r) === params.get('row')) ?? 10) as VpRow
  const showPrev = params.get('prev') !== '0'
  const showSweeps = params.get('sweeps') !== '0'
  const zoneChoice = params.get('zones')
  const zoneMode: ZoneMode | null = zoneChoice === 'off' ? null : zoneChoice === 'session' ? 'session' : 'fixed'
  const zoneAt = ZONE_TIMES.find((t) => t === params.get('at')) ?? null
  const set = (changes: Record<string, string | null>) =>
    setParams(
      (p) => {
        const next = new URLSearchParams(p)
        for (const [key, value] of Object.entries(changes)) {
          if (value == null) next.delete(key)
          else next.set(key, value)
        }
        return next
      },
      { replace: true },
    )

  const query = useVolumeProfile(UNDERLYING, upto, SESSIONS)
  const data = query.data && query.data.throughDate === (upto ?? query.data.throughDate) ? query.data : undefined
  const sessions = useMemo(() => data?.sessions ?? [], [data])
  const profiles = useMemo(() => sessions.map((s) => profile(s, row)), [sessions, row])
  // Each session's previous-day levels and the sweeps of them, at the candle size shown.
  const levelsBy = useMemo<(PrevLevels | null)[]>(
    () => sessions.map((_, i) => (showSweeps && i > 0 && profiles[i - 1] ? prevLevels(sessions[i - 1], profiles[i - 1]!) : null)),
    [sessions, profiles, showSweeps],
  )
  const sweepsBy = useMemo<(Sweep[] | null)[]>(() => sessions.map((s, i) => (levelsBy[i] ? sweeps(s, candles(s, tf), levelsBy[i]!, tf) : null)), [sessions, levelsBy, tf])
  const picked = params.get('pick')
  const di = useMemo(() => {
    const i = picked ? sessions.findIndex((s) => s.date === picked) : -1
    return i >= 0 ? i : sessions.length - 1
  }, [picked, sessions])

  const [full, setFull] = useState(false)
  const [fixed, setFixed] = useState<FixedRange | null>(null)
  const day = sessions[di]?.date
  useEffect(() => setFixed(null), [day, tf, mode])

  // In full screen, Esc clears a fixed range first and leaves full screen when there is none.
  useEffect(() => {
    if (!full) return
    const onEsc = (e: globalThis.KeyboardEvent) => {
      if (e.key !== 'Escape') return
      if (fixed) setFixed(null)
      else setFull(false)
    }
    window.addEventListener('keydown', onEsc)
    return () => window.removeEventListener('keydown', onEsc)
  }, [full, fixed])

  const pick = (i: number) => set({ pick: i === sessions.length - 1 ? null : sessions[i].date })
  const onKey = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key === 'Escape') {
      if (!full) setFixed(null)
    } else if (mode === 'day' && sessions.length && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) {
      e.preventDefault()
      pick(Math.max(0, Math.min(sessions.length - 1, di + (e.key === 'ArrowLeft' ? -1 : 1))))
    }
  }

  const session = sessions[di]
  // The zones of the day shown, in the contract shown; with all days side by side, of the newest.
  const zoneDay = mode === 'all' ? sessions[sessions.length - 1] : session
  const zones = useVolumeZones(
    { underlying: UNDERLYING, day: zoneDay?.date ?? null, symbol: zoneDay?.futureSymbol ?? null, at: zoneAt, mode: zoneMode ?? 'fixed', timeframe: tf },
    { enabled: zoneMode != null && zoneDay != null, live: Boolean(data?.live && zoneDay && !zoneDay.complete) },
  )
  const zonesShown = zoneMode ? (zones.data ?? null) : null
  const newest = sessions[sessions.length - 1]
  const fixedProfile = useMemo(() => {
    if (!fixed || !session || mode !== 'day') return null
    const { m0, m1 } = fixedMinutes(fixed, tf, minutesOf(session))
    return profile(session, row, m0, m1)
  }, [fixed, session, mode, tf, row])

  return (
    <div className={`page vp${full ? ' vp--full' : ''}`}>
      <div className="vp__bar">
        <div className="vp__sym">
          <b>NIFTY FUT</b>
          <span>{session ? contractName(session.futureSymbol) : 'near month'} · NSE</span>
        </div>
        <div className="seg" role="group" aria-label="View">
          {(
            [
              ['day', 'One day'],
              ['all', 'All days'],
            ] as const
          ).map(([m, label]) => (
            <button key={m} type="button" className={`seg__btn${m === mode ? ' is-active' : ''}`} aria-pressed={m === mode} onClick={() => set({ view: m === 'day' ? null : m })}>
              {label}
            </button>
          ))}
        </div>
        {mode === 'day' && sessions.length > 0 && (
          <div className="seg" role="group" aria-label="Day">
            {sessions.map((s, i) => (
              <button key={s.date} type="button" className={`seg__btn${i === di ? ' is-active' : ''}`} aria-pressed={i === di} onClick={() => pick(i)}>
                {shortDay(s.date)}
                {!s.complete && <small className="vp__live-tag">live</small>}
              </button>
            ))}
          </div>
        )}
        <div className="seg" role="group" aria-label="Candle">
          {VP_TIMEFRAMES.map((t) => (
            <button key={t} type="button" className={`seg__btn${t === tf ? ' is-active' : ''}`} aria-pressed={t === tf} onClick={() => set({ tf: t === 5 ? null : String(t) })}>
              {t}m
            </button>
          ))}
        </div>
        <div className="seg" role="group" aria-label="Row size (points)">
          <span className="vp__seg-label">Row</span>
          {VP_ROWS.map((r) => (
            <button key={r} type="button" className={`seg__btn${r === row ? ' is-active' : ''}`} aria-pressed={r === row} onClick={() => set({ row: r === 10 ? null : String(r) })}>
              {r}
            </button>
          ))}
        </div>
        {mode === 'day' && (
          <button type="button" className={`vp__toggle${showPrev ? ' is-on' : ''}`} aria-pressed={showPrev} onClick={() => set({ prev: showPrev ? '0' : null })}>
            Previous day
          </button>
        )}
        <button type="button" className={`vp__toggle${showSweeps ? ' is-on' : ''}`} aria-pressed={showSweeps} onClick={() => set({ sweeps: showSweeps ? '0' : null })}>
          Sweeps
        </button>
        <div className="seg" role="group" aria-label="Support and resistance zones">
          <span className="vp__seg-label">Zones</span>
          {(
            [
              ['fixed', '360 candles'],
              ['session', 'This day'],
              ['off', 'Off'],
            ] as const
          ).map(([m, label]) => (
            <button key={m} type="button" className={`seg__btn${m === (zoneMode ?? 'off') ? ' is-active' : ''}`} aria-pressed={m === (zoneMode ?? 'off')} onClick={() => set({ zones: m === 'fixed' ? null : m })}>
              {label}
            </button>
          ))}
        </div>
        {zoneMode && (
          <label className="vp__field" title="Only what had traded by then is read">
            <span>Zones as of</span>
            <select value={zoneAt ?? ''} onChange={(e) => set({ at: e.target.value || null })}>
              <option value="">{zoneDay?.complete ? 'the close' : 'now'}</option>
              {ZONE_TIMES.map((t) => (
                <option key={t} value={t}>
                  {t}
                </option>
              ))}
            </select>
          </label>
        )}
        <label className="vp__field">
          <span>Up to</span>
          <input type="date" value={upto ?? today} max={today} onChange={(e) => set({ day: e.target.value && e.target.value < today ? e.target.value : null, pick: null })} />
        </label>
        {fixed && (
          <button type="button" className="vp__fixed-chip" title="Esc clears it too" onClick={() => setFixed(null)}>
            Fixed range: {clock(fixedMinutes(fixed, tf, minutesOf(session)).m0)}–{clock(fixedMinutes(fixed, tf, minutesOf(session)).m1)} ✕
          </button>
        )}
        <span className="vp__status">
          {data?.live ? <span className="vp__live">● Live</span> : null}
          {newest?.lastBarUtc && (
            <span className="muted">
              · last bar {shortDay(newest.date)} {new Date(newest.lastBarUtc).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', timeZone: 'Asia/Kolkata' })}
            </span>
          )}
        </span>
        <button type="button" className={`vp__toggle${full ? ' is-on' : ''}`} aria-pressed={full} title={full ? 'Esc leaves it too' : 'The chart on the whole window'} onClick={() => setFull(!full)}>
          {full ? 'Exit full screen' : 'Full screen'}
        </button>
      </div>

      {session && (
        <p className="vp__estimate" role="note">
          <b>Estimated.</b> POC, VAH and VAL are worked out from one-minute bars, not from every trade. Checked against every trade on 16 days (8–30 Dec 2026): POC was
          within 10 points, VAH and VAL within 40. The day&apos;s high and low are real trades. No trading rule on these levels has been tested.
        </p>
      )}
      {mode === 'day' && session?.nearestSymbol && session.nearestSymbol !== session.futureSymbol && (
        <p className="vp__note">
          All days here are read from {contractName(session.futureSymbol)}, so that they compare. Footprint followed {contractName(session.nearestSymbol)} on{' '}
          {shortDay(session.date)}, which trades at other prices; set &quot;Up to&quot; to that day to see it here.
        </p>
      )}

      {query.isError && <p className="vp__note">Could not load the data: {(query.error as Error)?.message ?? 'error'}</p>}
      {data?.reason && <p className="vp__note">{data.reason}</p>}

      <div className="vp__main">
        <div className="vp__chart" tabIndex={0} onKeyDown={onKey} aria-label="Volume profile chart. Left and right arrows change the day; Escape clears the fixed range.">
          <VolumeProfileChart sessions={sessions} profiles={profiles} mode={mode} di={di} tf={tf} row={row} showPrev={showPrev} levelsBy={levelsBy} sweepsBy={sweepsBy} zones={zonesShown} fixed={fixed} onFixed={setFixed} />
          {query.isPending && <div className="vp__empty">Loading…</div>}
          {data && sessions.length === 0 && <div className="vp__empty">No sessions found.</div>}
        </div>
        <aside className="vp__side">
          {mode === 'all' ? (
            <AllDays sessions={sessions} profiles={profiles} row={row} onPick={(i) => set({ view: null, pick: i === sessions.length - 1 ? null : sessions[i].date })} />
          ) : session && profiles[di] ? (
            <>
              <OneDay session={session} p={profiles[di]!} prevSession={sessions[di - 1]} prev={di > 0 ? profiles[di - 1] : null} fixed={fixed && fixedProfile ? { ...fixedMinutes(fixed, tf, minutesOf(session)), p: fixedProfile } : null} />
              {showSweeps && levelsBy[di] && <Sweeps list={sweepsBy[di] ?? []} levels={levelsBy[di]!} tf={tf} />}
            </>
          ) : null}
          <HowTo asOf={sessions[sessions.length - 1]} />
        </aside>
      </div>

      {zoneMode && zoneDay && <VolumeZonesSection data={zones.data} pending={zones.isPending} error={zones.isError ? ((zones.error as Error)?.message ?? 'error') : null} />}
    </div>
  )
}

function OneDay({
  session,
  p,
  prevSession,
  prev,
  fixed,
}: {
  session: VpSession
  p: Profile
  prevSession: VpSession | undefined
  prev: Profile | null
  fixed: { m0: number; m1: number; p: Profile } | null
}) {
  const n = session.minutes.length
  const last = session.close[n - 1]
  const change = last - session.open[0]
  const index = (v: number) => (session.basis != null ? `≈ ${price0(v - session.basis)}` : '–')
  return (
    <>
      <h2>
        {dayLabel(session.date)} · volume profile
        {!session.complete && n > 0 && <span className="muted vp__h2-sub"> (to {clock(session.minutes[n - 1])})</span>}
      </h2>
      <div className="vp__px">
        {price2(last)}
        <small className={change >= 0 ? 'up' : 'down'}>
          {change >= 0 ? '+' : ''}
          {price2(change)} from the open
        </small>
      </div>
      <dl className="vp__ohl">
        <div>
          <dt>Open</dt>
          <dd>{price2(session.open[0])}</dd>
        </div>
        <div>
          <dt>{session.complete ? 'High' : 'High so far'}</dt>
          <dd>{price2(highOf(session))}</dd>
        </div>
        <div>
          <dt>{session.complete ? 'Low' : 'Low so far'}</dt>
          <dd>{price2(lowOf(session))}</dd>
        </div>
      </dl>
      <div className="vp__card">
        <table className="vp__levels">
          <thead>
            <tr>
              <th />
              <th>Futures</th>
              <th title="Futures level minus the day's premium">Index</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--poc" />
                POC<span className="why">price with the most volume</span>
              </td>
              <td>{price0(p.pocPrice)}</td>
              <td>{index(p.pocPrice)}</td>
            </tr>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--va" />
                VAH<span className="why">top of the value area</span>
              </td>
              <td>{price0(p.vah)}</td>
              <td>{index(p.vah)}</td>
            </tr>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--va" />
                VAL<span className="why">bottom of the value area</span>
              </td>
              <td>{price0(p.val)}</td>
              <td>{index(p.val)}</td>
            </tr>
          </tbody>
        </table>
        <p className="vp__small">
          Day volume {volumeText(p.total)} · value area {price0(p.vah - p.val)} points wide
          {session.basis != null &&
            ` · the future trades ${price0(Math.abs(session.basis))} points ${session.basis >= 0 ? 'above' : 'below'} the index (${session.basis >= 0 ? 'premium' : 'discount'}), so the index levels differ`}
          .
        </p>
      </div>
      {prev && prevSession && (
        <>
          <h3>Previous day ({dayLabel(prevSession.date)})</h3>
          <div className="vp__card">
            <table className="vp__levels">
              <tbody>
                {(
                  [
                    ['Prev high', highOf(prevSession)],
                    ['Prev VAH', prev.vah],
                    ['Prev POC', prev.pocPrice],
                    ['Prev VAL', prev.val],
                    ['Prev low', lowOf(prevSession)],
                  ] as const
                ).map(([name, v]) => (
                  <tr key={name}>
                    <td className="n">
                      <span className="vp__sw vp__sw--prev" />
                      {name}
                    </td>
                    <td>{price0(v)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
      <h3>What happened (facts only)</h3>
      <div className="vp__card">
        <ul className="vp__say">
          {readDay(session, p, prev).map((s) => (
            <li key={s}>{s}</li>
          ))}
        </ul>
      </div>
      {fixed && (
        <>
          <h3>
            Fixed range {clock(fixed.m0)}–{clock(fixed.m1)}
          </h3>
          <div className="vp__card">
            <table className="vp__levels">
              <tbody>
                <tr>
                  <td className="n">POC</td>
                  <td>{price0(fixed.p.pocPrice)}</td>
                </tr>
                <tr>
                  <td className="n">VAH</td>
                  <td>{price0(fixed.p.vah)}</td>
                </tr>
                <tr>
                  <td className="n">VAL</td>
                  <td>{price0(fixed.p.val)}</td>
                </tr>
                <tr>
                  <td className="n">Volume</td>
                  <td>{volumeText(fixed.p.total)}</td>
                </tr>
              </tbody>
            </table>
          </div>
        </>
      )}
    </>
  )
}

function Sweeps({ list, levels, tf }: { list: Sweep[]; levels: PrevLevels; tf: number }) {
  return (
    <>
      <h3>Sweeps of the previous day&apos;s levels</h3>
      <div className="vp__card">
        <p className="vp__small vp__small--top">
          PDH {price0(levels.high)} · pVAH {price0(levels.vah)} · pVAL {price0(levels.val)} · PDL {price0(levels.low)}. A sweep: price went past one and a {tf}m candle
          closed back on the side it came from, the same candle or the next.
        </p>
        {list.length === 0 ? (
          <p className="vp__small">No sweeps so far.</p>
        ) : (
          <table className="vp__levels vp__sweeps">
            <thead>
              <tr>
                <th>Time</th>
                <th>Level</th>
                <th>Past by</th>
                <th title={`The ${SWEEP_AFTER} minutes after the sweep`}>Next {SWEEP_AFTER} min</th>
              </tr>
            </thead>
            <tbody>
              {list.map((w) => (
                <tr key={`${w.level}-${w.k0}`}>
                  <td>{clock(w.start)}</td>
                  <td title={SWEEP_NAMES[w.level]}>
                    <span className="vp__diamond" />
                    {SWEEP_SHORT[w.level]} {price0(w.price)} {w.dir === 'up' ? '↑' : '↓'}
                  </td>
                  <td>{w.past.toFixed(1)}</td>
                  <td>
                    {w.back == null ? (
                      <span className="muted">wait</span>
                    ) : (
                      <>
                        {price0(w.back)} back
                        {w.further ? <span className="muted"> · {price0(w.further)} further</span> : null}
                        {w.partial && <span className="muted"> · so far</span>}
                      </>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        <p className="vp__small">
          &quot;Back&quot; = how far price went back from the level; &quot;further&quot; = how far past the sweep&apos;s farthest point. Seen after the fact: in our
          35-day test (Sep–Dec 2026), buying the bounce at the previous day&apos;s VAL/VAH came out about flat.
        </p>
      </div>
    </>
  )
}

function AllDays({ sessions, profiles, row, onPick }: { sessions: VpSession[]; profiles: (Profile | null)[]; row: number; onPick: (i: number) => void }) {
  return (
    <>
      <h2>All days · each with its own profile</h2>
      <p className="vp__small">
        Rows of {row} points. Open: where the day opened against the previous day's value area. Click a day to open it.
      </p>
      <table className="vp__days">
        <thead>
          <tr>
            <th>Day</th>
            <th>POC</th>
            <th>VAL–VAH</th>
            <th>Width</th>
            <th title="Where the day opened against the previous day's value area">Open</th>
          </tr>
        </thead>
        <tbody>
          {sessions.map((s, i) => {
            const p = profiles[i]
            const q = i > 0 ? profiles[i - 1] : null
            const open = s.open[0]
            return (
              <tr key={s.date} tabIndex={0} onClick={() => onPick(i)} onKeyDown={(e) => (e.key === 'Enter' ? onPick(i) : undefined)}>
                <td>
                  {shortDay(s.date)}
                  {!s.complete && <small className="vp__live-tag">live</small>}
                </td>
                <td>{p ? price0(p.pocPrice) : '–'}</td>
                <td>{p ? `${price0(p.val)}–${price0(p.vah)}` : '–'}</td>
                <td>{p ? price0(p.vah - p.val) : '–'}</td>
                <td>
                  {!q || open == null ? (
                    <span className="muted">–</span>
                  ) : open > q.vah ? (
                    <span className="vp__pill vp__pill--up">above</span>
                  ) : open < q.val ? (
                    <span className="vp__pill vp__pill--down">below</span>
                  ) : (
                    <span className="vp__pill">inside</span>
                  )}
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </>
  )
}

function HowTo({ asOf }: { asOf: VpSession | undefined }) {
  return (
    <>
      <h3>How to read it</h3>
      <div className="vp__card">
        <dl className="vp__how">
          <dt>POC</dt>
          <dd>The price where the most volume traded. Price often gets pulled back to it.</dd>
          <dt>VAH / VAL</dt>
          <dd>The edges of the range that holds 70% of the day&apos;s volume. Inside it, the market treats the price as fair.</dd>
          <dt>Thick row</dt>
          <dd>Price spent time there (acts like support or resistance).</dd>
          <dt>Thin row</dt>
          <dd>Price moved through quickly.</dd>
          <dt>Previous day</dt>
          <dd>
            Opening above, inside or below the previous day&apos;s value area hints at the day&apos;s tone. This is the common reading; it has not been tested on our data.
          </dd>
          <dt>Sweep</dt>
          <dd>
            A candle went past the previous day&apos;s high, low, VAH or VAL and closed back: the orders resting there were taken, and price turned. Easy to see after the
            fact; it does not say a turn will follow.
          </dd>
          <dt>Mouse</dt>
          <dd>Drag across the chart for a fixed-range profile (Esc clears it). After clicking the chart, the left and right arrows change the day. On a phone, tap to see a price. Full screen, at the top right, gives the chart the whole window.</dd>
        </dl>
      </div>
      <p className="vp__small">
        Data: the desk&apos;s one-minute bars of one NIFTY future for every day shown, the nearest to expire on the last of them, from 09:15 to its close (15:45;
        15:30 on its expiry day). The high and low also count every trade Footprint recorded, so the two pages agree. Each
        minute&apos;s volume is spread evenly over the rows its high–low touches; a true profile is built from every trade. On the 16 days compared, in rows of 10, POC
        was exact on 13 and one row off on 3; VAH and VAL were both exact on 7 and up to four rows off on the rest. The NIFTY index has no volume of its own, hence
        the future.
        {asOf && ` Data up to ${dayLabel(asOf.date)}${asOf.complete ? '' : `, ${clock(asOf.minutes[asOf.minutes.length - 1] ?? 0)}`}.`}
      </p>
    </>
  )
}
