/**
 * A growth-option scheme search, by name, AMC, scheme code or ISIN: the
 * calculators pick a scheme with it, and Compare adds one. Each answer reads
 * as the explorer reads a fund: its name, then its AMC, plan and fund type in
 * plain words, and the NAV days stored.
 *
 * Growth options only: an IDCW option's NAV falls by each payout, so its NAVs
 * alone understate what an investment was worth.
 */

import { useState, type ReactNode } from 'react'
import { useMutualFundSchemes } from '../../lib/queries'
import { useDebounced } from '../../lib/useDebounced'
import { formatDay, planLabel } from '../../lib/mutualFunds'
import { fundTypeLine } from '../../lib/fundTypes'
import { QueryBoundary } from '../../components/ui'

export function SchemeSearch({
  label,
  hint,
  onPick,
  exclude = [],
}: {
  label: string
  /** Under the box until two characters are typed. */
  hint: ReactNode
  onPick: (code: number) => void
  /** Codes already picked, left out of the answers. */
  exclude?: readonly number[]
}) {
  const [text, setText] = useState('')
  const settled = useDebounced(text, 300)
  const search = useMutualFundSchemes(settled, { option: 'growth', take: 12 })
  const typed = settled.trim().length >= 2
  return (
    <div className="funds-calc">
      <label className="field field--wide">
        <span className="field__label">{label}</span>
        <input
          className="field__input"
          type="search"
          placeholder="Scheme name, AMC, scheme code or ISIN…"
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
      </label>
      {!typed ? (
        <p className="small-note mf-flush">{hint}</p>
      ) : (
        <QueryBoundary query={search} empty={`No growth-option scheme matches “${settled.trim()}”.`}>
          {(rows) => (
            <ul className="mf-list mf-flush funds-picks">
              {rows
                .filter((s) => s.firstNavDate && !exclude.includes(s.schemeCode))
                .map((s) => {
                  const type = fundTypeLine(s.typeId, s.lockInYears)
                  return (
                    <li key={s.schemeCode}>
                      <button type="button" className="btn btn--ghost btn--sm" onClick={() => onPick(s.schemeCode)}>
                        {s.schemeName}
                      </button>{' '}
                      <span className="muted">
                        {s.amc || '—'} · {planLabel(s.plan)}
                        {type && ` · ${type}`} · NAVs {formatDay(s.firstNavDate)} to {formatDay(s.lastNavDate)}
                        {s.isActive ? '' : ' · inactive'}
                      </span>
                    </li>
                  )
                })}
            </ul>
          )}
        </QueryBoundary>
      )}
    </div>
  )
}
