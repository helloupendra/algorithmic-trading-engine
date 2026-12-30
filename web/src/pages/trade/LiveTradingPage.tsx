/**
 * Trade → Live (admin): the owner's switch from paper to the broker, Upstox
 * part 3 (docs/modules/upstox_connector.md). Each script is Off (paper only),
 * Shadow (worked and logged, nothing sent) or Live (real orders at Upstox),
 * with its lots. Below: the day's positions against paper, and the detailed
 * log, tailed every 5 s, with problem lines coloured and a CSV/JSON download.
 *
 * Paper is never changed by this page: a script runs on paper whatever its
 * mode, and the paper record stays the yardstick for slippage.
 */

import { useEffect, useMemo, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fetchWithSession } from '../../lib/api'
import { upstoxChip } from '../../lib/liveReady'
import { useUpstoxOrderReadiness } from '../../lib/queries'
import { formatPrice } from '../../lib/format'
import {
  IST_TIME,
  ROUTE_MODES,
  changed,
  downloadPath,
  entrySlip,
  eventTone,
  exitOwed,
  goLiveQuestion,
  isProblem,
  kindLabel,
  lastId,
  logPath,
  mergeEvents,
  modeTone,
  orderTotals,
  parseLots,
  positionPnl,
  switchText,
  slNote,
} from '../../lib/liveTrading'
import type { LiveEvent, LiveLogAnswer, LiveOverview, LivePosition, LiveScript, LogFilter, RouteMode } from '../../lib/liveTrading'
import { formatContract } from '../../lib/symbols'
import { InlineError } from '../../components/ui'
import { Chip, Money, Waiting } from '../desk/parts'
import '../desk/desk.css'
import './trade.css'
import { withOwnNames } from '../../lib/strategyNames'

const OVERVIEW_KEY = ['live-trading', 'overview']

function ScriptRow({ s, ordersEnabled, owed }: { s: LiveScript; ordersEnabled: boolean; owed: LivePosition | null }) {
  const qc = useQueryClient()
  const [mode, setMode] = useState<RouteMode>(s.mode)
  const [lotsText, setLotsText] = useState(String(s.lots))
  const lots = parseLots(lotsText)

  // A save, or another admin's, moves the row: the form follows what is saved.
  useEffect(() => {
    setMode(s.mode)
    setLotsText(String(s.lots))
  }, [s.mode, s.lots])

  const save = useMutation({
    mutationFn: () =>
      api.put<{ note: string | null }>('/api/LiveTrading/routes', { userId: s.userId, strategyName: s.strategyName, mode, lots: lots ?? 1 }),
    onSuccess: () => qc.invalidateQueries({ queryKey: OVERVIEW_KEY }),
  })
  const clear = useMutation({
    mutationFn: () => api.post('/api/LiveTrading/routes/clear-halt', { userId: s.userId, strategyName: s.strategyName }),
    onSuccess: () => qc.invalidateQueries({ queryKey: OVERVIEW_KEY }),
  })

  const dirty = lots != null && changed(s, mode, lots)
  const goingLive = dirty && mode === 'Live'

  function submit() {
    const question = goLiveQuestion(s, mode, lots ?? 1, ordersEnabled)
    if (question == null || window.confirm(question)) save.mutate()
  }

  return (
    <tr className={s.haltReason ? 'lt-halted' : undefined}>
      <td>
        <span className="tr-legname">{s.display}</span>
        <span className="tr-sub dk-t3">
          {s.userName} · {s.runsToday.length > 0 ? `run ${s.runsToday.map((id) => `#${id}`).join(', ')} today` : 'no run today'}
        </span>
      </td>
      <td>
        <span className="dk-seg" role="group" aria-label={`Mode of ${s.display}, ${s.userName}`}>
          {ROUTE_MODES.map((m) => (
            <button key={m} type="button" aria-pressed={mode === m} onClick={() => setMode(m)} className={m === 'Live' ? 'lt-live-btn' : undefined}>
              {m}
            </button>
          ))}
        </span>
      </td>
      <td>
        <input
          className="field__input field__input--sm lt-lots"
          inputMode="numeric"
          value={lotsText}
          onChange={(e) => setLotsText(e.target.value)}
          disabled={mode === 'Off'}
          aria-label={`Lots of ${s.display}`}
          aria-invalid={lots == null}
        />
      </td>
      <td className="lt-act">
        {dirty ? (
          <>
            <button
              type="button"
              className={`btn btn--sm ${goingLive ? 'btn--danger' : 'btn--primary'}`}
              disabled={save.isPending}
              onClick={submit}
              title={switchText(s, mode, lots ?? 1, ordersEnabled)}
            >
              {save.isPending ? 'Saving…' : goingLive ? 'Go LIVE…' : 'Save'}
            </button>
            <span className={`tr-sub ${goingLive ? 'warn' : 'dk-t3'} lt-wrap`}>{switchText(s, mode, lots ?? 1, ordersEnabled)}</span>
          </>
        ) : lots == null ? (
          <span className="tr-sub warn">Lots are a whole number, 1 or more.</span>
        ) : (
          <Chip tone={modeTone(s.mode) ?? undefined}>{s.mode === 'Off' ? 'Paper only' : `${s.mode} · ${s.lots} lot`}</Chip>
        )}
        {save.isError && <InlineError error={save.error} />}
        {save.data?.note && <span className="tr-sub warn lt-wrap">{save.data.note}</span>}
      </td>
      <td className="lt-wrap">
        {s.haltReason ? (
          <>
            <span className="neg">Stopped: {s.haltReason}</span>{' '}
            <button type="button" className="btn btn--sm" disabled={clear.isPending} onClick={() => clear.mutate()}>
              Clear the stop
            </button>
          </>
        ) : owed ? (
          <span className="warn">No new entry until its exit of {formatContract(owed.symbol)} is done.</span>
        ) : s.updatedBy ? (
          <span className="dk-t3">
            Set by {s.updatedBy}
            {s.updatedUtc ? ` at ${IST_TIME(s.updatedUtc)}` : ''}
          </span>
        ) : null}
      </td>
    </tr>
  )
}

function CloseAll({ mode, open }: { mode: 'SHADOW' | 'LIVE'; open: number }) {
  const qc = useQueryClient()
  const [typed, setTyped] = useState('')
  const close = useMutation({
    mutationFn: () => api.post<{ queued: number }>('/api/LiveTrading/close-all', { mode, confirm: typed }),
    onSuccess: () => {
      setTyped('')
      void qc.invalidateQueries({ queryKey: OVERVIEW_KEY })
    },
  })
  if (open === 0) return null
  return (
    <span className="lt-close">
      <input
        className="field__input field__input--sm"
        placeholder="Type CLOSE ALL"
        value={typed}
        onChange={(e) => setTyped(e.target.value)}
        aria-label={`Type CLOSE ALL to close every ${mode} position`}
      />
      <button type="button" className="btn btn--sm btn--danger" disabled={typed !== 'CLOSE ALL' || close.isPending} onClick={() => close.mutate()}>
        Close {open} {mode} position{open === 1 ? '' : 's'}
      </button>
      {close.data && <span className="dk-t3">{close.data.queued} queued: each goes at the bid, 3 tries.</span>}
      {close.isError && <InlineError error={close.error} />}
    </span>
  )
}

function useLiveLog(filter: LogFilter, tail: boolean) {
  const [events, setEvents] = useState<LiveEvent[]>([])
  const [error, setError] = useState<unknown>(null)
  const [loaded, setLoaded] = useState(false)
  const after = useRef<number | null>(null)
  const key = `${filter.day}|${filter.strategy ?? ''}|${filter.mode ?? ''}`

  useEffect(() => {
    let alive = true
    setEvents([])
    setLoaded(false)
    setError(null)
    after.current = null

    const read = async () => {
      try {
        const answer = await api.get<LiveLogAnswer>(logPath(filter, after.current))
        if (!alive) return
        setEvents((current) => {
          const merged = mergeEvents(current, answer.lines)
          after.current = lastId(merged)
          return merged
        })
        setLoaded(true)
        setError(null)
      } catch (e) {
        if (alive) setError(e)
      }
    }

    void read()
    const timer = tail ? window.setInterval(() => void read(), 5_000) : undefined
    return () => {
      alive = false
      if (timer) window.clearInterval(timer)
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the key names the filter
  }, [key, tail])

  return { events, error, loaded }
}

async function download(day: string, format: 'csv' | 'json') {
  const response = await fetchWithSession(downloadPath(day, format))
  if (!response.ok) throw new Error(`The download failed (${response.status}).`)
  const url = URL.createObjectURL(await response.blob())
  const link = document.createElement('a')
  link.href = url
  link.download = `openfno-live-log-${day}.${format}`
  document.body.appendChild(link)
  link.click()
  link.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 0)
}

export function LiveTradingPage() {
  const overview = useQuery({
    queryKey: OVERVIEW_KEY,
    queryFn: () => api.get<LiveOverview>('/api/LiveTrading/overview'),
    refetchInterval: 5_000,
  })
  const days = useQuery({
    queryKey: ['live-trading', 'days'],
    queryFn: () => api.get<{ days: string[] }>('/api/LiveTrading/log/days'),
    refetchInterval: 60_000,
  })

  const readiness = useUpstoxOrderReadiness()

  const o = overview.data
  const today = o?.today ?? null
  const [day, setDay] = useState<string | null>(null)
  const [strategy, setStrategy] = useState<string | null>(null)
  const [mode, setMode] = useState<'SHADOW' | 'LIVE' | null>(null)
  const [problemsOnly, setProblemsOnly] = useState(false)
  const [downloadError, setDownloadError] = useState<unknown>(null)

  const shownDay = day ?? today
  const log = useLiveLog({ day: shownDay ?? '', strategy, mode }, shownDay != null && shownDay === today)
  const shown = useMemo(() => {
    const lines = problemsOnly ? log.events.filter(isProblem) : log.events
    return [...lines].reverse()
  }, [log.events, problemsOnly])
  const problems = useMemo(() => log.events.filter(isProblem).length, [log.events])

  const dayOptions = useMemo(() => {
    const set = new Set(days.data?.days ?? [])
    if (today) set.add(today)
    return [...set].sort().reverse()
  }, [days.data, today])
  const strategies = useMemo(() => [...new Set((o?.scripts ?? []).map((s) => s.strategyName))], [o])

  if (overview.isError && !o) return <InlineError error={overview.error} />
  if (!o) return <Waiting>Reading the live desk…</Waiting>

  const openOf = (m: 'SHADOW' | 'LIVE') => o.positions.filter((p) => p.mode === m && p.status === 'Open').length
  const routed = o.scripts.filter((s) => s.mode !== 'Off').length
  const signedIn = readiness.isError ? null : (readiness.data?.signedIn ?? null)
  const link = upstoxChip(o.ordersEnabled, signedIn)

  return (
    <div className="page tr lt">
      <div className="tr-bar">
        <Chip tone={link.tone} title="A real order needs both: today's sign-in, and orders switched on on the server">
          {link.text}
        </Chip>
        <Chip tone={o.killSwitchOn ? 'neg' : o.killSwitchOn == null ? 'warn' : undefined}>
          Kill switch {o.killSwitchOn == null ? 'not read' : o.killSwitchOn ? 'ON' : 'off'}
        </Chip>
        <span className="tr-summary">
          <b>{routed}</b> of {o.scripts.length} script{o.scripts.length === 1 ? '' : 's'} routed
        </span>
        {orderTotals(o.totals).map((t) => (
          <span key={t.mode} className="tr-summary">
            <Chip tone={modeTone(t.mode) ?? undefined}>{t.mode}</Chip> <span className="dk-t3">today, before charges:</span> {t.trades} trade
            {t.trades === 1 ? '' : 's'}, {t.open} open · closed{' '}
            <Money value={t.grossPnl} />
            {t.open > 0 && <> · open {t.openPnl != null ? <Money value={t.openPnl} /> : <span className="dk-t3">no price</span>}</>}
            {t.trades > 0 && <span className="dk-t3"> · charges {formatPrice(t.charges)}</span>}
          </span>
        ))}
        <span className="tr-grow" />
        {overview.isFetching && <span className="dk-t3 dk-xs">reading…</span>}
      </div>
      {o.brokerNotReady && (
        <p className="dk-note warn" role="status">
          {o.ordersEnabled ? o.brokerNotReady : 'Orders to Upstox are switched off on the server, so no real order can go.'} Shadow goes on and logs what
          live would do; a Live script sends nothing and alerts{o.ordersEnabled ? ' until Upstox is signed in' : ' until orders are switched on'}.
        </p>
      )}
      <p className="dk-note">
        <b>P&L on this page</b> is a breakdown: the fills at Upstox (LIVE) or those that would have been sent (SHADOW), today, before charges. The
        headline P&L, all scripts on paper after charges, is on Today.
      </p>
      <p className="dk-note">
        <b>Kill switch:</b> {o.killSwitchEffect}
      </p>

      <div className="tr-sheet">
        <div className="tr-acct">
          <div className="tr-acct__head">
            <h2>Scripts</h2>
            <span className="dk-t3">
              Off = paper only · Shadow = worked and logged, nothing sent · Live = real orders at Upstox. Paper runs the same in every mode. A
              setting holds from day to day until changed.
            </span>
          </div>
          {o.scripts.length === 0 ? (
            <p className="tr-empty">No script has run on paper in the last two weeks. A script appears here once the runner has started it.</p>
          ) : (
            <div className="tr-scroll">
              <table className="dk-t lt-scripts">
                <thead>
                  <tr>
                    <th>Script</th>
                    <th>Mode</th>
                    <th>Lots</th>
                    <th>Now</th>
                    <th>State</th>
                  </tr>
                </thead>
                <tbody>
                  {o.scripts.map((s) => (
                    <ScriptRow key={`${s.userId}|${s.strategyName}`} s={s} ordersEnabled={o.ordersEnabled} owed={exitOwed(s, o.positions)} />
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>

        <div className="tr-acct">
          <div className="tr-acct__head">
            <h2>Positions</h2>
            <span className="dk-t3">
              Today’s and any still open. Entry and exit against paper on the same units. P&L is exit − entry, before charges; an open one’s is at the
              last price.
            </span>
            <span className="tr-grow" />
            <CloseAll mode="LIVE" open={openOf('LIVE')} />
            <CloseAll mode="SHADOW" open={openOf('SHADOW')} />
          </div>
          {o.positions.length === 0 ? (
            <p className="tr-empty">No live or shadow position today.</p>
          ) : (
            <div className="tr-scroll">
              <table className="dk-t">
                <thead>
                  <tr>
                    <th>Mode</th>
                    <th>Script</th>
                    <th>Contract</th>
                    <th className="r">Units</th>
                    <th className="r" title="The broker's average entry, and paper's on the same units">
                      Entry · paper
                    </th>
                    <th className="r">Exit · paper</th>
                    <th className="r" title="The contract's last price, for a position still open">
                      Last
                    </th>
                    <th className="r" title="Exit − entry, before charges; at the last price while it is open">
                      P&L
                    </th>
                    <th className="r">Charges</th>
                    <th>Status</th>
                  </tr>
                </thead>
                <tbody>
                  {o.positions.map((p) => {
                    const slip = entrySlip(p)
                    const sl = slNote(p, o.rules.slPercent)
                    const pnl = positionPnl(p, o.rules.maxQuoteAgeSeconds)
                    const old = pnl.stale ? `The last price is ${Math.round(p.lastPriceAgeSeconds ?? 0)} s old: this is not now.` : undefined
                    return (
                      <tr key={p.id}>
                        <td>
                          <Chip tone={modeTone(p.mode) ?? undefined}>{p.mode}</Chip>
                        </td>
                        <td>
                          {p.display} <span className="dk-t3">#{p.runId}</span>
                        </td>
                        <td title={p.symbol}>{formatContract(p.symbol)}</td>
                        <td className="r dk-n">{p.status === 'Open' ? p.quantity : p.soldQuantity}</td>
                        <td className="r dk-n" title={slip != null ? `${slip >= 0 ? '+' : ''}${slip} a unit against paper` : undefined}>
                          {formatPrice(p.entryPrice)} <span className="dk-t3">· {p.paperEntryPrice != null ? formatPrice(p.paperEntryPrice) : '—'}</span>
                        </td>
                        <td className="r dk-n">
                          {p.exitPrice != null ? formatPrice(p.exitPrice) : '—'}{' '}
                          <span className="dk-t3">· {p.paperExitPrice != null ? formatPrice(p.paperExitPrice) : '—'}</span>
                        </td>
                        <td className={`r dk-n ${old ? 'warn' : ''}`} title={old}>
                          {p.status === 'Open' ? (p.lastPrice != null ? formatPrice(p.lastPrice) : 'no price') : ''}
                          {old && ' old'}
                        </td>
                        <td className="r" title={old}>
                          {pnl.value != null ? <Money value={pnl.value} /> : <span className="dk-t3">—</span>}
                        </td>
                        <td className="r dk-n dk-t3">{p.charges != null ? formatPrice(p.charges) : ''}</td>
                        <td>
                          {p.status !== 'Open' ? (
                            <span className="dk-t3">{p.exitReason ? withOwnNames(p.exitReason) : 'Closed'}</span>
                          ) : p.exitReason != null ? (
                            <>
                              <Chip tone="neg">Closing</Chip> <span className="dk-t3">{withOwnNames(p.exitReason ?? '')}</span>
                            </>
                          ) : (
                            <Chip tone="warn">Open</Chip>
                          )}
                          {sl && <span className={sl.missing ? 'neg' : 'dk-t3'}> {sl.text}</span>}
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
        </div>

        <div className="tr-acct">
          <div className="tr-acct__head">
            <h2>Log</h2>
            <span className="dk-t3">
              Every signal, try, fill, miss, refusal and owner action{shownDay === today ? ', read every 5 s' : ''}. Never deleted; no token or secret is written.
            </span>
          </div>
          <div className="tr-bar lt-logbar">
            <select className="field__input field__input--sm" value={shownDay ?? ''} onChange={(e) => setDay(e.target.value || null)} aria-label="Day">
              {dayOptions.map((d) => (
                <option key={d} value={d}>
                  {d === today ? `Today (${d})` : d}
                </option>
              ))}
            </select>
            <select
              className="field__input field__input--sm"
              value={strategy ?? ''}
              onChange={(e) => setStrategy(e.target.value || null)}
              aria-label="Script"
            >
              <option value="">All scripts</option>
              {strategies.map((name) => (
                <option key={name} value={name}>
                  {o.scripts.find((s) => s.strategyName === name)?.display ?? name}
                </option>
              ))}
            </select>
            <span className="dk-seg" role="group" aria-label="Mode">
              <button type="button" aria-pressed={mode == null} onClick={() => setMode(null)}>
                All
              </button>
              <button type="button" aria-pressed={mode === 'SHADOW'} onClick={() => setMode('SHADOW')}>
                Shadow
              </button>
              <button type="button" aria-pressed={mode === 'LIVE'} onClick={() => setMode('LIVE')}>
                Live
              </button>
            </span>
            <label className="lt-check">
              <input type="checkbox" checked={problemsOnly} onChange={(e) => setProblemsOnly(e.target.checked)} /> Problems only (
              {problems})
            </label>
            <span className="tr-grow" />
            {shownDay && (
              <>
                <button
                  type="button"
                  className="btn btn--sm"
                  onClick={() => {
                    setDownloadError(null)
                    download(shownDay, 'csv').catch(setDownloadError)
                  }}
                >
                  Download CSV
                </button>
                <button
                  type="button"
                  className="btn btn--sm"
                  onClick={() => {
                    setDownloadError(null)
                    download(shownDay, 'json').catch(setDownloadError)
                  }}
                >
                  JSON
                </button>
              </>
            )}
          </div>
          {downloadError != null && <InlineError error={downloadError} />}
          {log.error != null && <InlineError error={log.error} />}
          {!log.loaded ? (
            <Waiting>Reading the log…</Waiting>
          ) : shown.length === 0 ? (
            <p className="tr-empty">{problemsOnly ? 'No problem line on this day.' : 'Nothing logged on this day yet.'}</p>
          ) : (
            <div className="tr-scroll lt-logscroll">
              <table className="dk-t lt-log">
                <thead>
                  <tr>
                    <th>Time</th>
                    <th>Mode</th>
                    <th>Script</th>
                    <th>Kind</th>
                    <th>What happened</th>
                    <th className="r">Price</th>
                    <th className="r" title="Bid / ask when the line was written">
                      Bid / ask
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {shown.map((e) => {
                    const tone = eventTone(e)
                    return (
                      <tr key={e.id} className={isProblem(e) ? `lt-row--${e.severity === 'error' ? 'error' : 'warn'}` : undefined}>
                        <td className="dk-n" title={e.atUtc}>
                          {IST_TIME(e.atUtc)}
                        </td>
                        <td>{e.mode ? <Chip tone={modeTone(e.mode) ?? undefined}>{e.mode}</Chip> : <span className="dk-t3">—</span>}</td>
                        <td>{e.display || <span className="dk-t3">desk</span>}</td>
                        <td className={tone ?? undefined}>
                          {kindLabel(e.kind)}
                          {e.attempt != null ? ` ${e.attempt}` : ''}
                        </td>
                        <td className="lt-msg" title={[e.orderId && `order ${e.orderId}`, e.tag && `tag ${e.tag}`].filter(Boolean).join(' · ') || undefined}>
                          {e.message}
                        </td>
                        <td className="r dk-n">{e.price != null ? formatPrice(e.price) : ''}</td>
                        <td className="r dk-n dk-t3">
                          {e.bid != null || e.ask != null ? `${e.bid != null ? formatPrice(e.bid) : '—'} / ${e.ask != null ? formatPrice(e.ask) : '—'}` : ''}
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
        </div>
      </div>

      <p className="dk-note tr-foot">
        Rules: {o.rules.price}; {o.rules.fillWaitSeconds} s to fill, then cancelled and tried again at a fresh price, {o.rules.attempts} tries in all. An
        entry that does not fill is logged as missed. An exit that does not fill alerts and is tried again until the position is closed; its script
        takes no new entry before that.{' '}
        {o.rules.slPercent != null &&
          `After every entry an SL order rests at Upstox, ${o.rules.slPercent}% under it, for when the desk itself is down; the script’s own exits come first and take it off before they sell. It is a limit order, so a very fast fall can pass it. `}
        No new entry after {o.rules.squareOffIst} IST, when every position closes (product{' '}
        {o.rules.product}: Upstox also squares off an intraday position near the close). A stale quote (over {o.rules.maxQuoteAgeSeconds} s), no sign-in or
        a refusal sends nothing: a log line and an alert. The whole Upstox account is matched with the desk every {o.rules.reconcileMinutes} min: a
        difference, or a position the desk bought and has no record of, alerts and stops that script’s new orders until it is cleared here. What you
        trade there by hand is noted in the log and left alone.
      </p>
    </div>
  )
}
