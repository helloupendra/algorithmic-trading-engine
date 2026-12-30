/**
 * The side of the flow chart: for the candle under the pointer (or pinned),
 * the score and its four questions, the strike with delta near 0.6 on each
 * side, the chain at that candle's last capture, and the run's trades.
 */

import { strategyName } from '../../../lib/strategyNames'
import {
  FLOW_POINTS,
  POINT_TEXT,
  istClock,
  lakh,
  nearDelta,
  pickStrikes,
  rupees,
  sideOf,
  signed,
  strongSide,
  type FlowCandle,
  type FlowPoint,
  type FlowTrade,
} from '../../../lib/optionFlow'
import type { OptionChain } from '../../../lib/types'

function Blocks({ n, side }: { n: number; side: 'ce' | 'pe' }) {
  return (
    <span className={`flow-blocks flow-blocks--${side}`} aria-hidden="true">
      {[0, 1, 2, 3].map((k) => (
        <i key={k} className={k < n ? 'is-on' : undefined} />
      ))}
    </span>
  )
}

function value(candle: FlowCandle, point: FlowPoint): string {
  switch (point) {
    case 'volume':
      return `z ${candle.volumeZ == null ? '–' : signed(candle.volumeZ)}`
    case 'fresh':
      return candle.oiChange == null ? 'first candle' : `OI ${lakh(candle.oiChange)}`
    case 'oiDelta':
      return lakh(candle.oiDelta)
    case 'volDelta':
      return lakh(candle.volumeDelta)
  }
}

export function FlowPanel({
  candle,
  tf,
  pinned,
  chain,
  chainLoading,
  trades,
  runName,
}: {
  candle: FlowCandle | undefined
  tf: number
  pinned: boolean
  chain: OptionChain | undefined
  chainLoading: boolean
  trades: readonly FlowTrade[]
  runName: string | null
}) {
  if (!candle) return <aside className="flow__side muted">Point at a candle.</aside>

  const change = candle.close - candle.open
  const strong = strongSide(candle)
  const end = istClock(new Date(new Date(candle.startUtc).getTime() + tf * 60_000).toISOString())
  const { call: pc, put: pp } = pickStrikes(chain)

  const spot = chain?.spotPrice ?? candle.spot ?? candle.close
  const strikes = [...(chain?.strikes ?? [])].sort((a, b) => a.strikePrice - b.strikePrice)
  const atmIndex = strikes.length
    ? strikes.reduce((best, s, i) => (Math.abs(s.strikePrice - spot) < Math.abs(strikes[best].strikePrice - spot) ? i : best), 0)
    : -1
  const rows = atmIndex < 0 ? [] : strikes.slice(Math.max(0, atmIndex - 5), atmIndex + 6)
  const maxOi = Math.max(1, ...rows.flatMap((s) => [s.call?.openInterest ?? 0, s.put?.openInterest ?? 0]))
  const atmRow = atmIndex >= 0 ? strikes[atmIndex] : undefined

  const lean =
    candle.call.length > candle.put.length
      ? `Leaning CE (${candle.call.length}/4).`
      : candle.put.length > candle.call.length
        ? `Leaning PE (${candle.put.length}/4).`
        : ''

  return (
    <aside className="flow__side" aria-live="polite">
      <div className="flow-head">
        <h2>
          {istClock(candle.startUtc)}–{end} · {tf}m candle
        </h2>
        <span className="flow-pin">{pinned ? '📌 pinned · Esc' : 'click to pin'}</span>
      </div>
      <div className="flow-px">
        {candle.close.toFixed(2)}
        <small className={change >= 0 ? 'up' : 'down'}>
          {signed(change)} ({signed((change / candle.open) * 100)}%)
        </small>
        {!candle.complete && <small className="muted"> · candle still forming</small>}
      </div>

      <div className="flow-card">
        <div className="flow-score">
          <span className="up">CE</span>
          <Blocks n={candle.call.length} side="ce" />
          <span className="muted">{candle.call.length}/4</span>
        </div>
        <div className="flow-score">
          <span className="down">PE</span>
          <Blocks n={candle.put.length} side="pe" />
          <span className="muted">{candle.put.length}/4</span>
        </div>
        <p className="flow-say">
          {strong ? (
            <>
              <b className={strong === 'CE' ? 'up' : 'down'}>
                {strong} side strong ({strong === 'CE' ? candle.call.length : candle.put.length}/4).
              </b>{' '}
              By the sample rule, a chance to buy {strong} here.
            </>
          ) : (
            <>
              <b>Neither side reaches 3/4.</b> Sample rule: wait. {lean}
            </>
          )}
        </p>
      </div>

      <h3>The 4 questions</h3>
      <table className="flow-checks">
        <tbody>
          {FLOW_POINTS.map((p) => {
            const side = sideOf(candle, p)
            return (
              <tr key={p}>
                <td>
                  {POINT_TEXT[p].title}
                  <span className="flow-why">{POINT_TEXT[p].why}</span>
                </td>
                <td className="flow-val">{value(candle, p)}</td>
                <td className="flow-res">
                  <span className={`flow-pill${side ? ` flow-pill--${side.toLowerCase()}` : ''}`}>{side ?? '–'}</span>
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>

      <h3>Which strike? (delta ≈ 0.6)</h3>
      <div className="flow-picks">
        <div className={`flow-pick${strong === 'CE' ? ' is-best' : ''}`}>
          <div className="flow-pick__k up">{pc ? `${pc.strike} CE` : '–'}</div>
          <div className="muted">
            ₹{pc?.ltp?.toFixed(2) ?? '–'} · Δ {pc ? pc.delta.toFixed(2) : '–'} · IV {pc?.iv?.toFixed(1) ?? '–'}
          </div>
        </div>
        <div className={`flow-pick${strong === 'PE' ? ' is-best is-put' : ''}`}>
          <div className="flow-pick__k down">{pp ? `${pp.strike} PE` : '–'}</div>
          <div className="muted">
            ₹{pp?.ltp?.toFixed(2) ?? '–'} · Δ {pp ? pp.delta.toFixed(2) : '–'} · IV {pp?.iv?.toFixed(1) ?? '–'}
          </div>
        </div>
      </div>
      {((pc && !nearDelta(pc)) || (pp && !nearDelta(pp))) && (
        <p className="muted">No strike is near delta 0.6 on this candle, as on an expiry afternoon: this is the closest one at the money.</p>
      )}

      <h3>
        Option chain {candle.chainAtUtc ? `· ${istClock(candle.chainAtUtc)}` : ''} · spot {spot.toFixed(2)}
        {chainLoading && <span className="muted"> · …</span>}
      </h3>
      {rows.length === 0 ? (
        <p className="muted">{chainLoading ? 'Loading the chain…' : 'No chain was recorded for this candle.'}</p>
      ) : (
        <table className="flow-oc">
          <thead>
            <tr>
              <th colSpan={3} className="c">CALL (CE)</th>
              <th />
              <th colSpan={3} className="c">PUT (PE)</th>
            </tr>
            <tr>
              <th>OI (L)</th>
              <th>Δ</th>
              <th>LTP</th>
              <th className="k">Strike</th>
              <th>LTP</th>
              <th>Δ</th>
              <th>OI (L)</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((s) => {
              const k = s.strikePrice
              const isCw = candle.callWall === k
              const isPw = candle.putWall === k
              const cItm = k < spot ? ' itm' : ''
              const pItm = k > spot ? ' itm' : ''
              const oi = (v: number | null | undefined, side: 'left' | 'right', wall: string) =>
                v == null ? null : <span className={`flow-oc__bar${wall}`} style={{ [side]: 0, width: `${((v / maxOi) * 100).toFixed(1)}%` }} />
              const add = (v: number | null | undefined) => (v == null ? null : <span className="flow-oc__add">{lakh(v)}</span>)
              return (
                <tr key={k} className={s === atmRow ? 'is-atm' : undefined}>
                  <td className={`oi${cItm}`}>
                    {oi(s.call?.openInterest, 'right', isCw ? ' is-cw' : '')}
                    <span className="v">{s.call?.openInterest != null ? (s.call.openInterest / 1e5).toFixed(1) : '–'}</span>
                    {add(s.call?.openInterestChange)}
                  </td>
                  <td className={cItm.trim()}>{s.call?.delta?.toFixed(2) ?? '–'}</td>
                  <td className={`${cItm.trim()}${pc?.strike === k ? ' is-pick-ce' : ''}`}>{s.call?.lastTradedPrice?.toFixed(1) ?? '–'}</td>
                  <td className="k">
                    {k}
                    {isCw && <span className="flow-wall flow-wall--c">CALL WALL</span>}
                    {isPw && <span className="flow-wall flow-wall--p">PUT WALL</span>}
                  </td>
                  <td className={`${pItm.trim()}${pp?.strike === k ? ' is-pick-pe' : ''}`}>{s.put?.lastTradedPrice?.toFixed(1) ?? '–'}</td>
                  <td className={pItm.trim()}>{s.put?.delta?.toFixed(2) ?? '–'}</td>
                  <td className={`oi${pItm}`}>
                    {oi(s.put?.openInterest, 'left', isPw ? ' is-pw' : '')}
                    <span className="v">{s.put?.openInterest != null ? (s.put.openInterest / 1e5).toFixed(1) : '–'}</span>
                    {add(s.put?.openInterestChange)}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      )}
      <p className="flow-note">
        Small number under OI = OI change. Shaded = ITM. Box = the delta 0.6 strike.
        {atmRow?.call?.impliedVolatility != null && ` ATM IV: CE ${atmRow.call.impliedVolatility.toFixed(1)} · PE ${atmRow.put?.impliedVolatility?.toFixed(1) ?? '–'}.`}
      </p>

      <h3>Trades {runName ? `· ${strategyName(runName)}` : ''}</h3>
      {trades.length === 0 ? (
        <p className="muted">The chosen run has no trades on this day.</p>
      ) : (
        trades.map((t) => (
          <div key={t.key} className="flow-trade">
            <div className="flow-trade__w">
              <span>
                BUY {t.label}
              </span>
              {t.pnl != null ? <span className={t.pnl >= 0 ? 'up' : 'down'}>{rupees(t.pnl)}</span> : <span className="muted">open</span>}
            </div>
            <div className="muted">
              {istClock(t.entryUtc)} @ ₹{t.entryPrice.toFixed(2)}
              {t.exitUtc && t.exitPrice != null ? ` → ${istClock(t.exitUtc)} @ ₹${t.exitPrice.toFixed(2)}` : ''}
            </div>
          </div>
        ))
      )}
      <p className="flow-note">P&amp;L = (exit − entry) × quantity, no charges.</p>
    </aside>
  )
}
