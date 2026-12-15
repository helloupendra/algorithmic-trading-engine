/**
 * /markets/volume-profile (admin): the near-month NIFTY future's volume
 * profile, built from its one-minute bars: where in price the day's volume
 * traded, the POC and the 70% value area, against yesterday's. One day with
 * its profile, or the last six side by side; drag across a day for the
 * profile of just those minutes. Live while the market is open (polled every
 * 15 s). Facts only: no rule here has been tested.
 */

import { useEffect, useMemo, useState, type KeyboardEvent } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useVolumeProfile } from '../../../lib/queries'
import {
  VP_ROWS,
  VP_TIMEFRAMES,
  clock,
  dayLabel,
  fixedMinutes,
  price0,
  price2,
  profile,
  readDay,
  shortDay,
  volumeText,
  type FixedRange,
  type Profile,
  type VpRow,
  type VpSession,
  type VpTimeframe,
} from '../../../lib/volumeProfile'
import { VolumeProfileChart, type VpMode } from './VolumeProfileChart'
import './volumeProfile.css'

const UNDERLYING = 'NIFTY'
const SESSIONS = 6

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
  const picked = params.get('pick')
  const di = useMemo(() => {
    const i = picked ? sessions.findIndex((s) => s.date === picked) : -1
    return i >= 0 ? i : sessions.length - 1
  }, [picked, sessions])

  const [fixed, setFixed] = useState<FixedRange | null>(null)
  const day = sessions[di]?.date
  useEffect(() => setFixed(null), [day, tf, mode])

  const pick = (i: number) => set({ pick: i === sessions.length - 1 ? null : sessions[i].date })
  const onKey = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key === 'Escape') setFixed(null)
    else if (mode === 'day' && sessions.length && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) {
      e.preventDefault()
      pick(Math.max(0, Math.min(sessions.length - 1, di + (e.key === 'ArrowLeft' ? -1 : 1))))
    }
  }

  const session = sessions[di]
  const newest = sessions[sessions.length - 1]
  const fixedProfile = useMemo(() => {
    if (!fixed || !session || mode !== 'day') return null
    const { m0, m1 } = fixedMinutes(fixed, tf)
    return profile(session, row, m0, m1)
  }, [fixed, session, mode, tf, row])

  return (
    <div className="page vp">
      <div className="vp__bar">
        <div className="vp__sym">
          <b>NIFTY FUT</b>
          <span>{session ? session.futureSymbol.replace('NSE:', '') : 'near month'} · NSE</span>
        </div>
        <div className="seg" role="group" aria-label="Dikhao">
          {(
            [
              ['day', 'Ek din'],
              ['all', 'Saare din'],
            ] as const
          ).map(([m, label]) => (
            <button key={m} type="button" className={`seg__btn${m === mode ? ' is-active' : ''}`} aria-pressed={m === mode} onClick={() => set({ view: m === 'day' ? null : m })}>
              {label}
            </button>
          ))}
        </div>
        {mode === 'day' && sessions.length > 0 && (
          <div className="seg" role="group" aria-label="Din">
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
        <div className="seg" role="group" aria-label="Row (point)">
          <span className="vp__seg-label">Row</span>
          {VP_ROWS.map((r) => (
            <button key={r} type="button" className={`seg__btn${r === row ? ' is-active' : ''}`} aria-pressed={r === row} onClick={() => set({ row: r === 10 ? null : String(r) })}>
              {r}
            </button>
          ))}
        </div>
        {mode === 'day' && (
          <button type="button" className={`vp__toggle${showPrev ? ' is-on' : ''}`} aria-pressed={showPrev} onClick={() => set({ prev: showPrev ? '0' : null })}>
            Kal ke levels
          </button>
        )}
        <label className="vp__field">
          <span>Tak</span>
          <input type="date" value={upto ?? today} max={today} onChange={(e) => set({ day: e.target.value && e.target.value < today ? e.target.value : null, pick: null })} />
        </label>
        {fixed && (
          <button type="button" className="vp__fixed-chip" title="Esc bhi daba sakte hain" onClick={() => setFixed(null)}>
            Fixed range: {clock(fixedMinutes(fixed, tf).m0)}–{clock(fixedMinutes(fixed, tf).m1)} ✕
          </button>
        )}
        <span className="vp__chip" title="Profile 1-minute candles se andaaza hai; koi rule test nahi hua">
          <b>Sample</b> · andaaza, test nahi hua
        </span>
        <span className="vp__status">
          {data?.live ? <span className="vp__live">● Live</span> : null}
          {newest?.lastBarUtc && (
            <span className="muted">
              · {shortDay(newest.date)} {new Date(newest.lastBarUtc).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', timeZone: 'Asia/Kolkata' })} tak
            </span>
          )}
        </span>
      </div>

      {query.isError && <p className="vp__note">Data nahi mila: {(query.error as Error)?.message ?? 'error'}</p>}
      {data?.reason && <p className="vp__note">{data.reason}</p>}

      <div className="vp__main">
        <div className="vp__chart" tabIndex={0} onKeyDown={onKey} aria-label="Volume profile chart. ← → se din badlo, Esc se fixed range hatao.">
          <VolumeProfileChart sessions={sessions} profiles={profiles} mode={mode} di={di} tf={tf} row={row} showPrev={showPrev} fixed={fixed} onFixed={setFixed} />
          {query.isPending && <div className="vp__empty">Load ho raha hai…</div>}
          {data && sessions.length === 0 && <div className="vp__empty">Koi din nahi mila.</div>}
        </div>
        <aside className="vp__side">
          {mode === 'all' ? (
            <AllDays sessions={sessions} profiles={profiles} row={row} onPick={(i) => set({ view: null, pick: i === sessions.length - 1 ? null : sessions[i].date })} />
          ) : session && profiles[di] ? (
            <OneDay session={session} p={profiles[di]!} prevSession={sessions[di - 1]} prev={di > 0 ? profiles[di - 1] : null} fixed={fixed && fixedProfile ? { ...fixedMinutes(fixed, tf), p: fixedProfile } : null} />
          ) : null}
          <HowTo asOf={sessions[sessions.length - 1]} />
        </aside>
      </div>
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
        {!session.complete && n > 0 && <span className="muted vp__h2-sub"> ({clock(session.minutes[n - 1])} tak)</span>}
      </h2>
      <div className="vp__px">
        {price2(last)}
        <small className={change >= 0 ? 'up' : 'down'}>
          {change >= 0 ? '+' : ''}
          {price2(change)} open se
        </small>
      </div>
      <div className="vp__card">
        <table className="vp__levels">
          <thead>
            <tr>
              <th />
              <th>Futures</th>
              <th title="Futures ke daam minus premium">Index</th>
            </tr>
          </thead>
          <tbody>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--poc" />
                POC<span className="why">sabse zyada volume</span>
              </td>
              <td>{price0(p.pocPrice)}</td>
              <td>{index(p.pocPrice)}</td>
            </tr>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--va" />
                VAH<span className="why">value area ka upar ka kinara</span>
              </td>
              <td>{price0(p.vah)}</td>
              <td>{index(p.vah)}</td>
            </tr>
            <tr>
              <td className="n">
                <span className="vp__sw vp__sw--va" />
                VAL<span className="why">value area ka neeche ka kinara</span>
              </td>
              <td>{price0(p.val)}</td>
              <td>{index(p.val)}</td>
            </tr>
          </tbody>
        </table>
        <p className="vp__small">
          Din ka volume {volumeText(p.total)} · value area {price0(p.vah - p.val)} point chauda
          {session.basis != null && ` · futures index se ${price0(session.basis)} point ${session.basis >= 0 ? 'upar (premium)' : 'neeche (discount)'}, isliye index wale daam alag`}.
        </p>
      </div>
      {prev && prevSession && (
        <>
          <h3>Kal ({dayLabel(prevSession.date)}) ke levels</h3>
          <div className="vp__card">
            <table className="vp__levels">
              <tbody>
                {(
                  [
                    ['Kal POC', prev.pocPrice],
                    ['Kal VAH', prev.vah],
                    ['Kal VAL', prev.val],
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
      <h3>Is din kya hua (sirf tathya)</h3>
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

function AllDays({ sessions, profiles, row, onPick }: { sessions: VpSession[]; profiles: (Profile | null)[]; row: number; onPick: (i: number) => void }) {
  return (
    <>
      <h2>Saare din · har din ka apna profile</h2>
      <p className="vp__small">
        Row: {row} point. Open = din ka open kal ke value area ke upar, andar ya neeche. Kisi din par click karein to woh din bada khulega.
      </p>
      <table className="vp__days">
        <thead>
          <tr>
            <th>Din</th>
            <th>POC</th>
            <th>VAL–VAH</th>
            <th>Chaudai</th>
            <th title="Din ka open, kal ke value area ke mukable">Open</th>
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
                    <span className="vp__pill vp__pill--up">upar</span>
                  ) : open < q.val ? (
                    <span className="vp__pill vp__pill--down">neeche</span>
                  ) : (
                    <span className="vp__pill">andar</span>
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
      <h3>Kaise padhein</h3>
      <div className="vp__card">
        <dl className="vp__how">
          <dt>POC</dt>
          <dd>Jis daam par sabse zyada maal bika. Price aksar yahan wapas khinchta hai.</dd>
          <dt>VAH / VAL</dt>
          <dd>Din ke 70% volume wali range ke kinare. Andar = market daam ko &quot;theek&quot; maan raha hai.</dd>
          <dt>Moti row</dt>
          <dd>Wahan price ruk-ruk kar chalta hai (support / resistance jaisa).</dd>
          <dt>Patli row</dt>
          <dd>Wahan se price tezi se nikal jaata hai.</dd>
          <dt>Kal ke levels</dt>
          <dd>Aaj ka open kal ke value area ke upar, andar ya neeche, din ka mizaaj batata hai. Yeh aam padhai hai, hamare data par test nahi hui.</dd>
          <dt>Mouse</dt>
          <dd>Chart par drag = us samay ka fixed range profile (Esc se hatao). Chart par click ke baad ← → se din badlo.</dd>
        </dl>
      </div>
      <p className="vp__small">
        Data: desk ke NIFTY near-month future ke 1-minute bars, 09:15–15:29. Har minute ka volume uski high–low ki rows mein barabar baanta gaya hai; asli profile har tick
        se banta hai, isliye yeh andaaza hai. NIFTY index ka apna volume nahi hota, isliye futures.
        {asOf && ` Data ${dayLabel(asOf.date)}${asOf.complete ? '' : `, ${clock(asOf.minutes[asOf.minutes.length - 1] ?? 0)}`} tak.`}
      </p>
    </>
  )
}
