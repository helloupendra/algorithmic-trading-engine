/**
 * /markets/flow (admin): NIFTY candle by candle with what the option chain and
 * the near-month future did under each one, a sample four-point score of the
 * side they favour, the strike with delta near 0.6, and a run's BUY / exit
 * marks. Live while the market is open (polled every 15 s), any recorded day
 * after. The score has not been tested; the page says so.
 */

import { useEffect, useMemo, useState, type KeyboardEvent, type ReactNode } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useLiveRunHistory, useOptionChainView, useOptionFlow, useStrategyLive } from '../../../lib/queries'
import { strategyName } from '../../../lib/strategyNames'
import {
  FLOW_PANES,
  FLOW_TIMEFRAMES,
  istClock,
  lakh,
  shortVolume,
  signed,
  tradesOf,
  type FlowTimeframe,
} from '../../../lib/optionFlow'
import { FlowChart } from './FlowChart'
import { FlowPanel } from './FlowPanel'
import './flow.css'

const UNDERLYING = 'NIFTY'

function istToday(): string {
  return new Date(Date.now() + 19_800_000).toISOString().slice(0, 10)
}

function useDebounced<T>(value: T, ms: number): T {
  const [held, setHeld] = useState(value)
  useEffect(() => {
    const t = setTimeout(() => setHeld(value), ms)
    return () => clearTimeout(t)
  }, [value, ms])
  return held
}

export function FlowChartPage() {
  const [params, setParams] = useSearchParams()
  const tf = (FLOW_TIMEFRAMES.find((t) => String(t) === params.get('tf')) ?? 5) as FlowTimeframe
  const today = istToday()
  const day = params.get('day') && params.get('day')! < today ? params.get('day')! : null
  const shownDay = day ?? today
  const set = (key: string, value: string | null) =>
    setParams(
      (p) => {
        const next = new URLSearchParams(p)
        if (value == null) next.delete(key)
        else next.set(key, value)
        return next
      },
      { replace: true },
    )

  const flow = useOptionFlow(UNDERLYING, day, tf)
  const session = flow.data && flow.data.sessionDate === shownDay && flow.data.timeframe === tf ? flow.data : undefined
  const candles = useMemo(() => session?.candles ?? [], [session])

  // The run whose legs are marked: the day's Opener by default.
  const runs = useLiveRunHistory({ fromDate: shownDay, toDate: shownDay, underlying: UNDERLYING, take: 50 })
  const runList = useMemo(() => runs.data ?? [], [runs.data])
  const chosenRun = params.get('run')
  const runId = useMemo(() => {
    if (chosenRun === 'none') return null
    if (chosenRun && runList.some((r) => String(r.runId) === chosenRun)) return Number(chosenRun)
    return runList.find((r) => strategyName(r.strategyName) === 'Opener')?.runId ?? null
  }, [chosenRun, runList])
  const live = useStrategyLive(runId ?? 0, runId != null)
  const trades = useMemo(() => (runId != null ? tradesOf(live.data?.positions) : []), [runId, live.data])

  // Which candle the panel describes: the one under the pointer, else the pinned one, else the newest.
  const [hover, setHover] = useState<number | null>(null)
  const [pin, setPin] = useState<number | null>(null)
  const [paneTops, setPaneTops] = useState<{ top: number; height: number }[]>([])
  useEffect(() => {
    setPin(null)
    setHover(null)
  }, [shownDay, tf])
  const focus = hover ?? pin ?? (candles.length ? candles.length - 1 : null)
  const candle = focus != null ? candles[focus] : undefined

  const chainAt = useDebounced(candle?.chainAtUtc ?? null, 250)
  const chain = useOptionChainView(UNDERLYING, session?.expiryDate ?? undefined, chainAt ?? undefined)
  const chainShown = chain.data && chainAt && session?.expiryDate ? chain.data : undefined

  const onKey = (e: KeyboardEvent<HTMLDivElement>) => {
    if (!candles.length) return
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault()
      const from = pin ?? focus ?? candles.length - 1
      setPin(Math.max(0, Math.min(candles.length - 1, from + (e.key === 'ArrowRight' ? 1 : -1))))
      setHover(null)
    } else if (e.key === 'Escape') setPin(null)
  }

  const change = candle ? candle.close - candle.open : 0
  const dir = change >= 0 ? 'up' : 'down'
  const legend: Record<(typeof FLOW_PANES)[number], ReactNode> = {
    price: candle && (
      <>
        <div className="flow__legend-row">
          <b>NIFTY 50 · {tf}m</b>
          <span>O <i className={dir}>{candle.open.toFixed(2)}</i></span>
          <span>H <i className={dir}>{candle.high.toFixed(2)}</i></span>
          <span>L <i className={dir}>{candle.low.toFixed(2)}</i></span>
          <span>C <i className={dir}>{candle.close.toFixed(2)}</i></span>
          <i className={dir}>
            {signed(change)} ({signed((change / candle.open) * 100)}%)
          </i>
          <span className="muted">· {istClock(candle.startUtc)}{candle.complete ? '' : ' · ban rahi hai'}</span>
        </div>
        <div className="flow__legend-row muted">
          <span className="sw sw--or" /> OR 30m {session?.openingRangeHigh?.toFixed(2) ?? '–'} / {session?.openingRangeLow?.toFixed(2) ?? '–'}
          <span className="sw sw--open" /> Day open {session?.dayOpen?.toFixed(2) ?? '–'}
        </div>
        <div className="flow__legend-row muted">
          <span className="sw sw--cw" /> Call wall {candle.callWall ?? '–'}
          {candle.callWallOi != null && ` · ${(candle.callWallOi / 1e7).toFixed(2)} Cr`}
          <span className="sw sw--pw" /> Put wall {candle.putWall ?? '–'}
          {candle.putWallOi != null && ` · ${(candle.putWallOi / 1e7).toFixed(2)} Cr`}
          {candle.pcr != null && ` · PCR ${candle.pcr.toFixed(2)}`}
        </div>
        <div className="flow__legend-row muted">
          <span className="tri tri--up" /> CE score 3+ <span className="tri tri--down" /> PE score 3+ (sample)
        </div>
      </>
    ),
    volume: candle && (
      <div className="flow__legend-row">
        <b>Futures volume</b> <span className="muted">{session?.futureSymbol?.replace('NSE:', '') ?? ''}</span> {shortVolume(candle.futureVolume)}
        <span className="muted"> · z</span> {candle.volumeZ == null ? '–' : signed(candle.volumeZ)}
        <span className="muted"> · gaadha bar = tez</span>
      </div>
    ),
    oiDelta: candle && (
      <div className="flow__legend-row">
        <b>OI × Δ</b> <span className="muted">09:15 se</span>{' '}
        <i className={(candle.oiDelta ?? 0) >= 0 ? 'up' : 'down'}>
          {lakh(candle.oiDelta)} → {(candle.oiDelta ?? 0) >= 0 ? 'CE' : 'PE'}
        </i>
      </div>
    ),
    volDelta: candle && (
      <div className="flow__legend-row">
        <b>Vol × Δ</b> <span className="muted">is candle ka</span>{' '}
        <i className={(candle.volumeDelta ?? 0) >= 0 ? 'up' : 'down'}>
          {lakh(candle.volumeDelta)} → {(candle.volumeDelta ?? 0) >= 0 ? 'CE' : 'PE'}
        </i>
      </div>
    ),
    score: candle && (
      <div className="flow__legend-row">
        <b>Score</b> <span className="muted">upar CE · neeche PE</span> <i className="up">CE {candle.call.length}/4</i>{' '}
        <i className="down">PE {candle.put.length}/4</i>
      </div>
    ),
  }

  return (
    <div className="page flow">
      <div className="flow__bar">
        <div className="flow__sym">
          <b>NIFTY 50</b>
          <span>NSE · Index</span>
        </div>
        <div className="seg" role="group" aria-label="Candle">
          {FLOW_TIMEFRAMES.map((t) => (
            <button
              key={t}
              type="button"
              className={`seg__btn${t === tf ? ' is-active' : ''}`}
              aria-pressed={t === tf}
              onClick={() => set('tf', t === 5 ? null : String(t))}
            >
              {t}m
            </button>
          ))}
        </div>
        <label className="flow__field">
          <span>Din</span>
          <input type="date" value={shownDay} max={today} onChange={(e) => set('day', e.target.value && e.target.value < today ? e.target.value : null)} />
        </label>
        <label className="flow__field">
          <span>Trades</span>
          <select value={runId == null ? 'none' : String(runId)} onChange={(e) => set('run', e.target.value)}>
            <option value="none">Koi nahi</option>
            {runList.map((r) => (
              <option key={r.runId} value={r.runId}>
                {strategyName(r.strategyName)} · #{r.runId}
              </option>
            ))}
          </select>
        </label>
        <span className="flow__chip">
          <b>Sample</b> · yeh score abhi test nahi hua
        </span>
        <span className="flow__status">
          {session?.live ? <span className="flow__live">● Live</span> : null}
          {session?.expiryDate && <span className="muted">Chain: {session.expiryDate} expiry</span>}
          {session?.lastCaptureUtc && <span className="muted">· chain {istClock(session.lastCaptureUtc)}</span>}
        </span>
      </div>

      {flow.isError && <p className="flow__note">Data nahi mila: {(flow.error as Error)?.message ?? 'error'}</p>}
      {session?.reason && <p className="flow__note">{session.reason}</p>}

      <div className="flow__main">
        <div className="flow__chart" tabIndex={0} onKeyDown={onKey} aria-label="NIFTY candle chart. Arrow keys move the pinned candle, Escape unpins.">
          <FlowChart
            session={session}
            trades={trades}
            fitKey={`${shownDay}:${tf}`}
            pinned={pin}
            onHover={setHover}
            onPick={(i) => setPin((p) => (p === i ? null : i))}
            onPaneTops={setPaneTops}
          />
          {FLOW_PANES.map((pane, i) =>
            paneTops[i] && legend[pane] ? (
              <div key={pane} className={`flow__legend flow__legend--${pane}`} style={{ top: paneTops[i].top + 4 }}>
                {legend[pane]}
              </div>
            ) : null,
          )}
          {flow.isPending && <div className="flow__empty">Load ho raha hai…</div>}
          {session && candles.length === 0 && <div className="flow__empty">Is din ki candles nahi mili.</div>}
        </div>
        <FlowPanel
          candle={candle}
          tf={tf}
          pinned={pin != null && hover == null}
          chain={chainShown}
          chainLoading={chain.isFetching}
          trades={trades}
          runName={runId != null ? (runList.find((r) => r.runId === runId)?.strategyName ?? null) : null}
        />
      </div>

      <details className="flow__help">
        <summary>Kaise padhein?</summary>
        <dl>
          <dt>Candle</dt>
          <dd>Hara = NIFTY us candle mein upar band hua, laal = neeche. Upar 1m / 5m / 15m se candle ka size badlo.</dd>
          <dt>OR, Day open</dt>
          <dd>Pehle 30 minute (09:15–09:44) ka high aur low; Opener isi ke bahar close par entry leta hai. Day open = din ka pehla bhav.</dd>
          <dt>Call wall / Put wall</dt>
          <dd>Spot ke upar sabse zyada call OI wala strike (rukawat) aur neeche sabse zyada put OI wala (support). Din bhar khisakti hain, isliye seedhi-tedhi line.</dd>
          <dt>Futures volume</dt>
          <dd>NIFTY ke near-month future ka volume (index ka apna volume nahi hota). Gaadha bar = normal se tez (z ≥ 0.5, pichhli 20 candles ke hisaab se).</dd>
          <dt>OI × Δ</dt>
          <dd>Aaj 09:15 se ATM ke 10-10 strikes par kitna naya OI aaya, delta se tola hua. Zero ke upar (hara) = puts zyada likhe gaye = CE ke liye accha; neeche (laal) = calls likhe gaye = PE.</dd>
          <dt>Vol × Δ</dt>
          <dd>Is candle mein options ki trading kis taraf jhuki: hara = call side, laal = put side.</dd>
          <dt>Score</dt>
          <dd>4 sawal, har "haan" ek block. Upar hare = CE, neeche laal = PE. 3 ya 4 = mazboot (chart par ▲ / ▼). Yeh rule abhi test nahi hua.</dd>
          <dt>Strike</dt>
          <dd>Delta ≈ 0.6 wala strike (aam taur par 1 strike ITM): NIFTY ke har 10 point par premium lagbhag 6 rupaye chalta hai.</dd>
          <dt>Trades</dt>
          <dd>Chune hue run ke BUY aur exit. P&amp;L = (exit − entry) × quantity, koi charges nahi.</dd>
          <dt>Mouse</dt>
          <dd>Scroll = zoom, drag = khiskao, click = candle pin (dobara click = hatao). Chart par click ke baad ← → se candle badlo, Esc se pin hatao.</dd>
        </dl>
      </details>

      <details className="flow__help">
        <summary>Saari candles (table)</summary>
        <div className="flow__table-wrap">
          <table className="flow__table">
            <thead>
              <tr>
                <th>Samay</th>
                <th>Open</th>
                <th>High</th>
                <th>Low</th>
                <th>Close</th>
                <th>Fut vol</th>
                <th>z</th>
                <th>OI × Δ</th>
                <th>Vol × Δ</th>
                <th>Call wall</th>
                <th>Put wall</th>
                <th>CE</th>
                <th>PE</th>
              </tr>
            </thead>
            <tbody>
              {candles.map((c, i) => (
                <tr key={c.startUtc} onClick={() => setPin(i)} className={i === pin ? 'is-pinned' : undefined}>
                  <td>{istClock(c.startUtc)}</td>
                  <td>{c.open.toFixed(2)}</td>
                  <td>{c.high.toFixed(2)}</td>
                  <td>{c.low.toFixed(2)}</td>
                  <td>{c.close.toFixed(2)}</td>
                  <td>{shortVolume(c.futureVolume)}</td>
                  <td>{c.volumeZ == null ? '–' : signed(c.volumeZ)}</td>
                  <td>{lakh(c.oiDelta)}</td>
                  <td>{lakh(c.volumeDelta)}</td>
                  <td>{c.callWall ?? '–'}</td>
                  <td>{c.putWall ?? '–'}</td>
                  <td className="up">{c.call.length}/4</td>
                  <td className="down">{c.put.length}/4</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </div>
  )
}
