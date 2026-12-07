/**
 * One fund type's card: what it is, who it is for, its usual risk and how
 * long money usually stays in it (lib/fundTypes.ts), and its past figures
 * (the nightly ranking's median direct-plan growth fund). Fund types shows a
 * card a type; the explorer shows the chosen type's card above its list.
 * Facts and education only. mutualFunds.test.ts scans this file's words.
 */

import { Link } from 'react-router-dom'
import { formatReturn, type MutualFundType } from '../../lib/mutualFunds'
import { FUND_TYPE_INFO, RISK_LABEL, monthYearOf, plainTypeName } from '../../lib/fundTypes'
import './funds.css'

/** "−37.9%" with a true minus; "—" when not known. */
const pct1 = (v: number | null | undefined) => (v == null ? '—' : `${v < 0 ? '−' : ''}${Math.abs(v).toFixed(1)}%`)

/** The explorer showing a type's direct-plan growth funds. */
export function typeFundsHref(id: string): string {
  return `/funds/explore?${new URLSearchParams({ type: id, plan: 'direct', option: 'growth' }).toString()}`
}

/** One fund type: what it is, who it is for, its risk and time, and its past figures. Also shown above the explorer's list. */
export function FundTypeCard({ type, compact = false }: { type: MutualFundType; compact?: boolean }) {
  const info = FUND_TYPE_INFO[type.id]
  const s = type.stats
  return (
    <article className={`ft-card${compact ? ' ft-card--compact' : ''}`} id={compact ? undefined : type.id} aria-labelledby={`ft-${type.id}`}>
      <header className="ft-card__head">
        <h3 id={`ft-${type.id}`}>{plainTypeName(type.id, type.name)}</h3>
        <span className="ft-card__sebi">SEBI: {type.name}</span>
      </header>
      {info && (
        <>
          <p>{info.what}</p>
          <p className="ft-card__who">{info.who}</p>
          <dl className="ft-card__facts">
            <div>
              <dt>Usual risk</dt>
              <dd>{RISK_LABEL[info.risk]}</dd>
            </div>
            <div>
              <dt>Money usually stays</dt>
              <dd>{info.time}</dd>
            </div>
          </dl>
        </>
      )}
      {!type.forBeginners && <p className="small-note">Not for someone new to funds: it cannot be bought and sold on any day, or is no longer offered.</p>}
      {s && s.funds > 0 ? (
        <>
          <dl className="ft-card__figures">
            <div>
              <dt>Avg yearly growth, middle fund</dt>
              <dd>
                1y {formatReturn(s.median1yPct, 1)} · 3y {formatReturn(s.median3yPct, 1)} · 5y {formatReturn(s.median5yPct, 1)} · 10y{' '}
                {formatReturn(s.median10yPct, 1)}
              </dd>
            </div>
            {s.quartile1_5yPct != null && s.quartile3_5yPct != null && (
              <div>
                <dt>Middle half of the funds, 5y</dt>
                <dd>
                  {pct1(s.quartile1_5yPct)} to {pct1(s.quartile3_5yPct)} a year
                </dd>
              </div>
            )}
            {s.worstFallPct != null && (
              <div>
                <dt>Biggest fall since 2016</dt>
                <dd>
                  {pct1(s.worstFallPct)}
                  {s.typicalFall && ` (${monthYearOf(s.typicalFall.peak)} to ${monthYearOf(s.typicalFall.trough)})`}
                </dd>
              </div>
            )}
            {s.worstYearPct != null && (
              <div>
                <dt>Worst year</dt>
                <dd>
                  {formatReturn(s.worstYearPct, 1)}
                  {s.worstYearStart && s.worstYearEnd && ` (${monthYearOf(s.worstYearStart)} to ${monthYearOf(s.worstYearEnd)})`}
                </dd>
              </div>
            )}
            {s.medianVolatilityPct != null && (
              <div>
                <dt>Ups and downs (volatility)</dt>
                <dd>{pct1(s.medianVolatilityPct)} a year</dd>
              </div>
            )}
          </dl>
          <p className="ft-card__foot">
            <Link to={typeFundsHref(type.id)}>
              See its {s.funds} direct growth {s.funds === 1 ? 'fund' : 'funds'}
            </Link>
            <span className="muted"> · past, not promised</span>
          </p>
        </>
      ) : (
        <p className="small-note">No direct-plan growth fund of this type had a NAV on the ranking’s day, so it has no figures.</p>
      )}
    </article>
  )
}
