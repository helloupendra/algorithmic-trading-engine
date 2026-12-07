/**
 * Markets → Option chain → Volatility: the chain's IV as the platform prices
 * it, once a minute (GET /api/OptionChain/volatility).
 *
 * The recorder's own IV disagrees between a strike's call and put (NIFTY
 * 25,800 for 8 Dec at 12:59 on 7 Dec: 15.28% against 14.41%) and freezes from
 * 15:30, so the API prices every capture itself: Black-76 on the forward read
 * from the chain by put-call parity, time to 15:30 IST on expiry day. The smile
 * draws ours as the line and the vendor's call and put IV as two quiet ones
 * beside it, so the disagreement is there to see; the term structure is each
 * expiry's ATM IV at the same minute; under them, the ATM IV and the 25-delta
 * skew through the session, as two charts, never one with two scales.
 *
 * The As of clock is the chain's own (useReplayClock), so a minute picked on
 * the Chain tab opens here at that minute.
 */

import { useMemo } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useChainVolatility } from '../../../lib/queries'
import { forwardBasisLabel, istHm, sideDisagreement, smileRows, termRows, utcMs } from '../../../lib/chainMetrics'
import type { ChainMinute, ChainVolatility } from '../../../lib/chainMetrics'
import { expiryLabel, istDate, price } from '../../../lib/optionChain'
import { dayLabel } from '../../../lib/straddle'
import { formatInr, formatInrWhole } from '../../../lib/format'
import { EmptyState, InlineError, Loading, Panel } from '../../../components/ui'
import { Metric } from '../factorParts'
import { ReplayClockControl } from './ReplayClock'
import { useReplayClock } from './useReplayClock'
import { XyChart } from './XyChart'
import type { XySeries } from './XyChart'
import './chain-metrics.css'

const OURS = 'var(--brand)'
const VENDOR = 'var(--text-3)'
const VENDOR_CALL_DASH = '5 3'
const VENDOR_PUT_DASH = '1.5 3'

const pct = (v: number) => `${v.toFixed(1)}%`
const pct2 = (v: number | null | undefined) => (v == null ? '—' : `${v.toFixed(2)}%`)

export function VolatilityView({ underlying }: { underlying: string }) {
  const [params, setParams] = useSearchParams()
  const expiry = params.get('expiry') ?? undefined
  // The clock is measured from the newest recorded day, as on the Chain tab.
  const replay = useReplayClock(underlying, null)
  const asOf = replay.asOfUtc
  const query = useChainVolatility(underlying, expiry, asOf)
  const data = query.data && query.data.underlying === underlying ? query.data : undefined

  const pickExpiry = (next: string) => {
    const search = new URLSearchParams(params)
    if (next) search.set('expiry', next)
    else search.delete('expiry')
    setParams(search, { replace: true })
  }

  if (query.isError && !data) return <InlineError error={query.error} />
  if (!data) return <Loading label={`Pricing the ${underlying} chain…`} />

  return (
    <div className="cm">
      <div className="oc-toolbar">
        <label className="oc-control">
          <span className="oc-control__label">Expiry</span>
          <select className="field__input field__input--sm" value={expiry ?? ''} onChange={(e) => pickExpiry(e.target.value)}>
            <option value="">Nearest{data.expiryDate && !expiry ? ` · ${expiryLabel(data.expiryDate, data.sessionDate ?? istDate(Date.now()))}` : ''}</option>
            {expiryOptions(data, expiry).map((e) => (
              <option key={e} value={e}>
                {expiryLabel(e, data.sessionDate ?? istDate(Date.now()))}
              </option>
            ))}
          </select>
        </label>
        <span className="oc-toolbar__spacer" />
        <ReplayClockControl underlying={underlying} replay={replay} expiry={data.expiryDate} />
      </div>

      <MinuteLine data={data} rewound={Boolean(asOf)} fetchFailed={query.isError} />

      {!data.minute ? (
        <EmptyState>
          No priced minute for {underlying}
          {data.sessionDate ? ` on ${dayLabel(data.sessionDate)}` : ''} yet. The chain is priced as each capture lands, and the
          recorded days are filled in the background after the close.
        </EmptyState>
      ) : (
        <Body data={data} minute={data.minute} />
      )}
    </div>
  )
}

function Body({ data, minute }: { data: ChainVolatility; minute: ChainMinute }) {
  const rows = useMemo(() => smileRows(data.smile), [data.smile])
  const gap = useMemo(() => sideDisagreement(data.smile, minute.atmStrike), [data.smile, minute.atmStrike])
  const term = useMemo(() => termRows(data.term), [data.term])
  const vendorName = minute.source === 'history' ? 'the history' : minute.source === 'fyers' ? 'FYERS' : 'Dhan'

  const smileSeries: XySeries[] = [
    { key: 'ours', label: 'Our IV (OTM side)', stroke: OURS, width: 2, points: rows.map((r) => ({ x: r.strike, y: r.ours })) },
    { key: 'vcall', label: `${vendorName} call IV`, stroke: VENDOR, width: 1.25, dash: VENDOR_CALL_DASH, points: rows.map((r) => ({ x: r.strike, y: r.vendorCall })) },
    { key: 'vput', label: `${vendorName} put IV`, stroke: VENDOR, width: 1.25, dash: VENDOR_PUT_DASH, points: rows.map((r) => ({ x: r.strike, y: r.vendorPut })) },
  ]
  const termSeries: XySeries[] = [
    { key: 'ours', label: 'Our ATM IV', stroke: OURS, width: 2, dots: true, points: term.map((t) => ({ x: t.daysToExpiry, y: t.atmIv })) },
    { key: 'vendor', label: `${vendorName} ATM IV`, stroke: VENDOR, width: 1.25, dash: VENDOR_CALL_DASH, dots: true, points: term.map((t) => ({ x: t.daysToExpiry, y: t.vendorAtmIv })) },
  ]
  const dayPoints = data.day.map((m) => ({ ms: utcMs(m.minuteUtc), m }))
  const ivSeries: XySeries[] = [
    { key: 'ours', label: 'Our ATM IV', stroke: OURS, width: 2, points: dayPoints.map(({ ms, m }) => ({ x: ms, y: m.atmIv })) },
    { key: 'vendor', label: `${vendorName} ATM IV`, stroke: VENDOR, width: 1.25, dash: VENDOR_CALL_DASH, points: dayPoints.map(({ ms, m }) => ({ x: ms, y: m.vendorAtmIv })) },
  ]
  const skewSeries: XySeries[] = [{ key: 'skew', label: '25-delta skew', stroke: OURS, width: 2, points: dayPoints.map(({ ms, m }) => ({ x: ms, y: m.skew25 })) }]
  const lot = data.lotSize

  return (
    <>
      <div className="mf-metrics cm-metrics">
        <Metric label="Forward" value={price(minute.forward)} sub={`${forwardBasisLabel(minute.forwardBasis, minute.forwardStrikes)} · spot ${price(minute.spotPrice)}`} />
        <Metric
          label="ATM IV · ours"
          value={minute.atmIv != null ? pct2(minute.atmIv) : '—'}
          sub={minute.atmStrike != null ? `${minute.atmStrike.toLocaleString('en-IN')} · call ${pct2(minute.atmCallIv)} · put ${pct2(minute.atmPutIv)}` : 'no ATM strike'}
        />
        <Metric label={`ATM IV · ${vendorName}`} value={pct2(minute.vendorAtmIv)} sub="the recorder's own, mean of call and put" />
        <Metric
          label="ATM straddle"
          value={minute.straddlePrice != null ? formatInr(minute.straddlePrice) : '—'}
          sub={
            minute.straddlePrice != null
              ? `${minute.straddleBasis === 'mid' ? 'at mids' : minute.straddleBasis === 'ltp' ? 'at last trades' : 'mids and last trades'}${lot ? ` · ${formatInrWhole(minute.straddlePrice * lot)} a lot of ${lot}` : ''}`
              : 'not priced'
          }
        />
        <Metric
          label="25-delta skew"
          value={minute.skew25 != null ? `${minute.skew25 >= 0 ? '+' : '−'}${Math.abs(minute.skew25).toFixed(2)}` : '—'}
          sub="put IV less call IV, vol points"
        />
        <Metric label="To expiry" value={`${minute.daysToExpiry.toFixed(2)} d`} sub={data.expiryDate ? `to 15:30 IST ${dayLabel(data.expiryDate)}` : undefined} />
      </div>

      <Panel title={`${data.underlying} smile · ${data.expiryDate ? dayLabel(data.expiryDate) : ''} expiry at ${istHm(minute.minuteUtc)} IST`}>
        <XyChart
          title="IV by strike"
          series={smileSeries}
          markers={[
            { x: minute.forward, label: 'forward', tone: 'spot' },
            ...(minute.atmStrike != null ? [{ x: minute.atmStrike, label: 'ATM', tone: 'ref' as const }] : []),
          ]}
          xFormat={(v) => v.toLocaleString('en-IN')}
          yFormat={pct}
          height={240}
          label={`${data.underlying} IV by strike at ${istHm(minute.minuteUtc)} IST`}
          note={
            gap.vendor != null ? (
              <>
                Around the money the recorder&apos;s call and put IV differ by up to <b className="mono">{gap.vendor.toFixed(2)}</b> points; ours by{' '}
                <b className="mono">{gap.ours != null ? gap.ours.toFixed(2) : '—'}</b>. Ours is the out-of-the-money side&apos;s IV at each strike
                (the put below the forward, the call above), the side whose price is mostly time value.
              </>
            ) : (
              'Ours is the out-of-the-money side’s IV at each strike (the put below the forward, the call above).'
            )
          }
        />
      </Panel>

      <div className="cm-grid">
        <Panel title="Term structure">
          {term.length < 2 ? (
            <EmptyState>
              {term.length === 0 ? 'No expiry is priced at this minute.' : 'Only one expiry was recorded at this minute; the later ones are captured every five minutes.'}
            </EmptyState>
          ) : (
            <XyChart
              title="ATM IV against days to expiry"
              series={termSeries}
              xFormat={(v) => `${v.toFixed(1)} d`}
              yFormat={pct}
              label={`${data.underlying} ATM IV by expiry`}
              note={term.map((t) => `${dayLabel(t.expiryDate)} ${pct2(t.atmIv)} at ${istHm(t.minuteUtc)}`).join(' · ')}
            />
          )}
        </Panel>
        <Panel title="ATM IV through the session">
          <XyChart
            title={data.sessionDate ? dayLabel(data.sessionDate) : 'the session'}
            series={ivSeries}
            xFormat={(v) => istHm(new Date(v).toISOString())}
            yFormat={pct}
            label={`${data.underlying} ATM IV through the session`}
          />
        </Panel>
        <Panel title="25-delta skew through the session">
          <XyChart
            title="put IV less call IV"
            value={minute.skew25 != null ? `${minute.skew25.toFixed(2)} pts` : undefined}
            series={skewSeries}
            xFormat={(v) => istHm(new Date(v).toISOString())}
            yFormat={(v) => v.toFixed(2)}
            height={150}
            label={`${data.underlying} 25-delta skew through the session`}
          />
        </Panel>
      </div>

      <details className="cm-table">
        <summary className="small">Greeks by strike at {istHm(minute.minuteUtc)} IST{lot ? ` · theta and vega per lot of ${lot}` : ' · per unit'}</summary>
        <div className="tablewrap">
          <table className="table">
            <thead>
              <tr>
                <th className="num">Strike</th>
                <th className="num">IV</th>
                <th className="num">CE IV</th>
                <th className="num">PE IV</th>
                <th className="num">CE Δ</th>
                <th className="num">PE Δ</th>
                <th className="num">Gamma</th>
                <th className="num">Vega</th>
                <th className="num">Theta</th>
                <th className="num">CE</th>
                <th className="num">PE</th>
              </tr>
            </thead>
            <tbody>
              {data.smile.map((s) => (
                <tr key={s.strike} className={s.strike === minute.atmStrike ? 'cm-atm' : undefined}>
                  <td className="num mono">{s.strike.toLocaleString('en-IN')}</td>
                  <td className="num mono">{pct2(s.iv)}</td>
                  <td className="num mono">{pct2(s.callIv)}</td>
                  <td className="num mono">{pct2(s.putIv)}</td>
                  <td className="num mono">{fixed(s.callDelta, 3)}</td>
                  <td className="num mono">{fixed(s.putDelta, 3)}</td>
                  <td className="num mono">{fixed(s.gamma, 5)}</td>
                  <td className="num mono">{fixed(s.vega == null ? null : s.vega * (lot ?? 1), 2)}</td>
                  <td className="num mono">{fixed(s.theta == null ? null : s.theta * (lot ?? 1), 2)}</td>
                  <td className="num mono">{fixed(s.callPrice, 2)}</td>
                  <td className="num mono">{fixed(s.putPrice, 2)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>

      <p className="small-note">
        Priced by the platform once a minute: Black-76 on the forward, which is read from the chain by put-call parity (the
        median of strike + call − put over the six strikes nearest the spot, at mids, else last trades), with no discounting.
        Time runs to the contract&apos;s last trade, 15:30 IST on expiry day for an index option. Delta per side, gamma per point,
        vega per vol point, theta per calendar day. A minute marked &quot;history&quot; was filled from Dhan&apos;s 1-minute option history
        (ATM±10, last trades only).
      </p>
    </>
  )
}

function MinuteLine({ data, rewound, fetchFailed }: { data: ChainVolatility; rewound: boolean; fetchFailed: boolean }) {
  const minute = data.minute
  if (!minute) return null
  const age = (utcMs(data.serverUtc) - utcMs(minute.capturedUtc)) / 1000
  const today = data.sessionDate === istDate(utcMs(data.serverUtc))
  const tone = rewound ? 'replay' : !today ? 'closed' : age > 180 ? 'stale' : 'live'
  const source = minute.source === 'history' ? "Dhan's 1-minute option history (ATM±10)" : minute.source === 'fyers' ? 'FYERS' : 'Dhan'
  const text = rewound
    ? `replay · minute ${istHm(minute.minuteUtc)} IST on ${data.sessionDate ? dayLabel(data.sessionDate) : ''} · ${source}`
    : today
      ? `minute ${istHm(minute.minuteUtc)} IST · ${source}${age > 180 ? ` · ${Math.round(age / 60)} min old, the recorder or the pricing may be behind` : ''}`
      : `the last priced minute, ${istHm(minute.minuteUtc)} IST on ${data.sessionDate ? dayLabel(data.sessionDate) : ''} · ${source}`
  return (
    <p className={`oc-fresh oc-fresh--${tone}`} role="status">
      <span className="oc-fresh__dot" aria-hidden="true" />
      <span>{text}</span>
      {fetchFailed && <span className="warn"> · refresh failed, showing the last answer</span>}
    </p>
  )
}

/** The expiries the day priced, and the one the URL names even when the day did not price it. */
function expiryOptions(data: ChainVolatility, asked: string | undefined): string[] {
  const set = new Set(data.term.map((t) => t.expiryDate))
  if (data.expiryDate) set.add(data.expiryDate)
  if (asked) set.add(asked)
  return [...set].sort()
}

function fixed(v: number | null | undefined, digits: number): string {
  return v == null || !Number.isFinite(v) ? '—' : v.toFixed(digits)
}
