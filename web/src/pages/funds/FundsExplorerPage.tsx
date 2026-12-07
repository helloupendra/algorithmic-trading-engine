/**
 * Mutual funds → More tools → Explore (/funds/explore): every active growth and IDCW scheme AMFI
 * lists, with its past returns, its place in its category, its volatility,
 * its TER and its latest NAV, from the nightly ranking
 * (GET api/MutualFunds/explore). Search, filters, sort and page live in the
 * address, so a view can be shared; ticks pick two to four schemes to compare.
 *
 * Facts only. The list opens by name, not by return; a sort is the reader's
 * choice of column; a category place is a fact about past returns. Nothing
 * marks a scheme as a pick. mutualFunds.test.ts scans this page's words.
 */

import { useEffect, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { useMutualFundExplore, useMutualFundTypes } from '../../lib/queries'
import { FAMILIES, fundTypeLine, plainTypeName } from '../../lib/fundTypes'
import { formatDateTime, formatNumber } from '../../lib/format'
import { useDebounced } from '../../lib/useDebounced'
import {
  EXPLORE_PAGE,
  EXPLORE_SORTS,
  MF_COMPARE_MAX,
  MF_COMPARE_MIN,
  compareHref,
  exploreDirection,
  exploreParams,
  exploreQuery,
  exploreRange,
  formatDay,
  formatNav,
  formatPct,
  formatReturn,
  optionLabel,
  planLabel,
  rankText,
  readExploreState,
  reportHref,
  type ExploreSort,
  type ExploreState,
  type MutualFundExplore,
  type MutualFundExploreRow,
  type MutualFundExploreType,
} from '../../lib/mutualFunds'
import { Panel, QueryBoundary } from '../../components/ui'
import { IconX } from '../../components/icons'
import { FundTypeCard } from './FundTypeCard'
import { FundsDisclaimer } from './FundsDisclaimer'
import '../data/data.css'
import './funds.css'

const PLAN_FILTERS = [
  { key: '', label: 'All plans' },
  { key: 'direct', label: 'Direct' },
  { key: 'regular', label: 'Regular' },
] as const

const OPTION_FILTERS = [
  { key: '', label: 'All options' },
  { key: 'growth', label: 'Growth' },
  { key: 'idcw', label: 'IDCW' },
] as const

const PERIODS = [
  { years: 1, sub: 'past 1 year' },
  { years: 3, sub: 'past 3 years' },
  { years: 5, sub: 'past 5 years' },
  { years: 10, sub: 'past 10 years' },
] as const

type Picked = Pick<MutualFundExploreRow, 'schemeCode' | 'schemeName'>

function periodFigures(row: MutualFundExploreRow, years: 1 | 3 | 5 | 10): { pct: number | null; rank: number | null; peers: number | null } {
  switch (years) {
    case 1:
      return { pct: row.return1yPct, rank: row.rank1y, peers: row.peers1y }
    case 3:
      return { pct: row.return3yPct, rank: row.rank3y, peers: row.peers3y }
    case 5:
      return { pct: row.return5yPct, rank: row.rank5y, peers: row.peers5y }
    default:
      return { pct: row.return10yPct, rank: row.rank10y, peers: row.peers10y }
  }
}

function toneOf(pct: number | null): string {
  if (pct == null || Math.abs(pct) < 0.005) return ''
  return pct > 0 ? 'pos' : 'neg'
}

/** The order words for a column: a name reads A to Z, a figure lowest or highest first. */
function directionLabels(sort: ExploreSort): { asc: string; desc: string } {
  return sort === 'name' ? { asc: 'A to Z', desc: 'Z to A' } : { asc: 'Lowest first', desc: 'Highest first' }
}

function ExploreTable({
  data,
  picked,
  onToggle,
}: {
  data: MutualFundExplore
  picked: Picked[]
  onToggle: (row: MutualFundExploreRow) => void
}) {
  // A reason is said once under the table, not on every row it applies to.
  const reasons = [...new Set(data.rows.map((r) => r.missing).filter((m): m is string => !!m))]
  // A NAV jump is the scheme's own: said under the table with its name.
  const jumps = data.rows.filter((r) => r.navNote)
  return (
    <>
      <div className="tablewrap tablewrap--tall">
        <table className="table table--sticky funds-table">
          <thead>
            <tr>
              <th scope="col">Scheme</th>
              <th scope="col" className="c">
                Pick
              </th>
              <th scope="col" className="col--wide" title="The fund type in plain words; AMFI's category name under it">
                Type
              </th>
              {PERIODS.map((p) => (
                <th
                  key={p.years}
                  scope="col"
                  className="r"
                  title={`${p.years === 1 ? 'Growth over the past year: the NAV’s change' : `Average yearly growth (CAGR) over the past ${p.years} years`}, and the place among funds of the same type and plan, an index fund among those copying the same index (1st is the highest past return)`}
                >
                  Avg yearly growth
                  <span className="cell-sub">{p.sub} · place</span>
                </th>
              ))}
              <th scope="col" className="r" title="Volatility: the annualised swing of daily NAV changes over 3 years (1 year for a younger scheme)">
                Ups and downs (volatility)
              </th>
              <th scope="col" className="r" title="TER, the total expense ratio: the plan’s cost, a percent of your money taken each year">
                Yearly cost (TER)
              </th>
              <th scope="col" className="r" title="NAV, the net asset value: the price of one unit on its latest day">
                Price of 1 unit (NAV)
              </th>
            </tr>
          </thead>
          <tbody>
            {data.rows.map((row) => {
              const isPicked = picked.some((p) => p.schemeCode === row.schemeCode)
              const full = !isPicked && picked.length >= MF_COMPARE_MAX
              return (
                <tr key={row.schemeCode} className={isPicked ? 'row--selected' : ''}>
                  <td className="mf-wrap">
                    <Link to={reportHref(row.schemeCode)}>{row.schemeName}</Link>
                    <span className="cell-sub">
                      {row.amc || '—'} · {planLabel(row.plan)} · {optionLabel(row.option)}
                    </span>
                    <span className="cell-sub col--phone">{fundTypeLine(row.typeId, row.lockInYears, row.category)}</span>
                    {row.missing && <span className="cell-sub muted">No figures: see below the table</span>}
                    {row.navNote && <span className="cell-sub muted">A NAV jump: see below the table</span>}
                  </td>
                  <td className="c">
                    <input
                      type="checkbox"
                      checked={isPicked}
                      disabled={full}
                      onChange={() => onToggle(row)}
                      aria-label={`Pick ${row.schemeName} to compare`}
                      title={full ? `${MF_COMPARE_MAX} schemes picked already` : 'Pick to compare'}
                    />
                  </td>
                  <td className="col--wide mf-wrap">
                    {fundTypeLine(row.typeId, row.lockInYears, row.category)}
                    {row.typeId && knownType(row.typeId) && <span className="cell-sub muted">{row.category}</span>}
                  </td>
                  {PERIODS.map((p) => {
                    const f = periodFigures(row, p.years)
                    return (
                      <td key={p.years} className="r num">
                        <span className={toneOf(f.pct)}>{formatReturn(f.pct)}</span>
                        {f.rank != null && <span className="cell-sub">{rankText(f.rank, f.peers)}</span>}
                      </td>
                    )
                  })}
                  <td className="r num">
                    {formatPct(row.volatilityPct)}
                    {row.volatilityPct != null && row.volatilityYears === 1 && <span className="cell-sub">over 1 year</span>}
                  </td>
                  <td className="r num">
                    {formatPct(row.terPct)}
                    {row.terDate && <span className="cell-sub">{formatDay(row.terDate)}</span>}
                  </td>
                  <td className="r num">
                    {formatNav(row.lastNav)}
                    {row.lastNavDate && <span className="cell-sub">{formatDay(row.lastNavDate)}</span>}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>
      {(reasons.length > 0 || jumps.length > 0) && (
        <ul className="mf-list">
          {reasons.map((r) => (
            <li key={r}>{r}</li>
          ))}
          {jumps.map((r) => (
            <li key={r.schemeCode}>
              <b>{r.schemeName}</b> ({planLabel(r.plan)}): {r.navNote}
            </li>
          ))}
        </ul>
      )}
    </>
  )
}

/**
 * The schemes with too little history for figures (under a year of NAVs, or not in the nightly ranking) are left out
 * until asked for; the box says how many.
 */
function ShortHistoryToggle({
  data,
  on,
  go,
}: {
  data: MutualFundExplore | undefined
  on: boolean
  go: (next: Partial<ExploreState>) => void
}) {
  const count = data?.shortHistory ?? 0
  return (
    <label className="mf-check">
      <input type="checkbox" checked={on} onChange={(e) => go({ allHistory: e.target.checked })} />
      <span>
        Show funds with too little history
        {data && (
          <span className="muted">
            {' '}
            · {formatNumber(count)} {count === 1 ? 'fund' : 'funds'} with less than a year of NAVs or not in the nightly ranking
            {on ? ', shown without figures' : ', left out'}
          </span>
        )}
      </span>
    </label>
  )
}

/** True for a type the plain names know: its AMFI name then goes under the plain one. */
function knownType(id: string): boolean {
  return plainTypeName(id) !== ''
}

/**
 * Under the filters: the chosen type's AMFI names in grey and its card (what it is, its risk, how it did), or the AMFI
 * category an older address filtered by, with a way back to every type.
 */
function TypeFilterNote({
  state,
  types,
  categoryLabel,
  go,
}: {
  state: ExploreState
  types: MutualFundExploreType[]
  categoryLabel: string | undefined
  go: (next: Partial<ExploreState>) => void
}) {
  const all = useMutualFundTypes()
  const chosen = types.find((t) => t.id === state.type)
  const full = all.data?.types.find((t) => t.id === state.type)
  if (state.category && !state.type)
    return (
      <p className="mf-amfi">
        Showing AMFI’s category {categoryLabel ?? state.category}.{' '}
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => go({ category: '' })}>
          Show every fund type
        </button>
      </p>
    )
  if (!state.type) return null
  return (
    <>
      {chosen && <p className="mf-amfi">AMFI files these under: {chosen.amfiNames.join('; ')}.</p>}
      {full && <FundTypeCard type={full} compact />}
    </>
  )
}

export function FundsExplorerPage() {
  const [params, setParams] = useSearchParams()
  const state = readExploreState(params)
  const [text, setText] = useState(state.search)
  const settled = useDebounced(text, 300)
  const [picked, setPicked] = useState<Picked[]>([])
  const navigate = useNavigate()
  const explore = useMutualFundExplore(exploreQuery(state))

  const go = (next: Partial<ExploreState>) => {
    // Any change but a page turn starts again at page 1.
    const merged: ExploreState = { ...state, page: 1, ...next }
    setParams(exploreParams(merged), { replace: true })
  }

  // The search box writes the address once the typing pauses.
  useEffect(() => {
    if (settled.trim() !== state.search.trim()) {
      setParams(exploreParams({ ...readExploreState(params), search: settled, page: 1 }), { replace: true })
    }
  }, [settled, state.search, params, setParams])

  const toggle = (row: MutualFundExploreRow) =>
    setPicked((list) =>
      list.some((p) => p.schemeCode === row.schemeCode)
        ? list.filter((p) => p.schemeCode !== row.schemeCode)
        : list.length >= MF_COMPARE_MAX
          ? list
          : [...list, { schemeCode: row.schemeCode, schemeName: row.schemeName }],
    )
  const canCompare = picked.length >= MF_COMPARE_MIN && picked.length <= MF_COMPARE_MAX
  const data = explore.data
  const pages = data ? Math.max(1, Math.ceil(data.total / EXPLORE_PAGE)) : 1
  const order = directionLabels(state.sort)
  const filtered = Boolean(state.search.trim() || state.type || state.category || state.plan || state.option)

  return (
    <div className="page data-page funds-page">
      <header className="page__header">
        <div>
          <h1 className="page__title">Mutual funds</h1>
          <p className="page__subtitle">
            Every active scheme AMFI lists, with its past returns, its place among funds of its type, its volatility,
            its cost and its latest NAV. Open a scheme for its full report, or tick {MF_COMPARE_MIN} to {MF_COMPARE_MAX} to
            compare them. Past returns say what happened, not what will.
          </p>
        </div>
        <Link className="btn btn--ghost btn--sm" to="/funds/calculators">
          Calculators
        </Link>
      </header>

      {data && (
        <p className="mf-asof" role="status">
          {data.asOf
            ? `Figures to ${formatDay(data.asOf)}, from AMFI's NAVs${data.computedUtc ? `; worked out ${formatDateTime(data.computedUtc)} IST` : ''}.`
            : 'The nightly ranking has not run yet, so the figures are blank.'}
        </p>
      )}

      <Panel
        title="Schemes"
        actions={
          <>
            <div className="seg" role="group" aria-label="Plan">
              {PLAN_FILTERS.map((f) => (
                <button key={f.label} type="button" className="seg__btn" aria-pressed={state.plan === f.key} onClick={() => go({ plan: f.key })}>
                  {f.label}
                </button>
              ))}
            </div>
            <div className="seg" role="group" aria-label="Option">
              {OPTION_FILTERS.map((f) => (
                <button key={f.label} type="button" className="seg__btn" aria-pressed={state.option === f.key} onClick={() => go({ option: f.key })}>
                  {f.label}
                </button>
              ))}
            </div>
          </>
        }
      >
        <div className="form-row funds-filters">
          <label className="field field--wide">
            <span className="field__label">Search</span>
            <input
              className="field__input"
              type="search"
              placeholder="Scheme name, AMC, scheme code or ISIN…"
              value={text}
              onChange={(e) => setText(e.target.value)}
            />
          </label>
          <label className="field">
            <span className="field__label">Fund type</span>
            <select className="field__input" value={state.type} onChange={(e) => go({ type: e.target.value, category: '' })}>
              <option value="">All fund types</option>
              {FAMILIES.map((f) => {
                const types = (data?.types ?? []).filter((t) => t.family === f.key)
                return types.length === 0 ? null : (
                  <optgroup key={f.key} label={f.title}>
                    {types.map((t) => (
                      <option key={t.id} value={t.id} title={`AMFI: ${t.amfiNames.join('; ')}`}>
                        {plainTypeName(t.id, t.name)} ({formatNumber(t.schemes)})
                      </option>
                    ))}
                  </optgroup>
                )
              })}
            </select>
          </label>
          <label className="field">
            <span className="field__label">Sort by</span>
            <select className="field__input" value={state.sort} onChange={(e) => go({ sort: e.target.value as ExploreSort, dir: '' })}>
              {EXPLORE_SORTS.map((s) => (
                <option key={s.key} value={s.key}>
                  {s.label}
                </option>
              ))}
            </select>
          </label>
          <label className="field">
            <span className="field__label">Order</span>
            <select
              className="field__input"
              value={exploreDirection(state)}
              onChange={(e) => go({ dir: e.target.value === 'desc' ? 'desc' : 'asc' })}
            >
              <option value="asc">{order.asc}</option>
              <option value="desc">{order.desc}</option>
            </select>
          </label>
        </div>

        <div className="mf-explain">
          <p>
            <b>Direct</b>: bought straight from the fund house, lower yearly cost. <b>Regular</b>: through an agent, paid out of your
            money.
          </p>
          <p>
            <b>Growth</b>: profits stay invested. <b>IDCW</b>: part is paid out now and then.
          </p>
        </div>

        <ShortHistoryToggle data={data} on={state.allHistory} go={go} />

        <TypeFilterNote state={state} types={data?.types ?? []} categoryLabel={data?.categories.find((c) => c.key === state.category)?.label} go={go} />

        <QueryBoundary query={explore}>
          {(d) =>
            d.rows.length === 0 ? (
              <p className="empty">{filtered ? 'No scheme matches this search and these filters.' : 'No schemes are stored yet.'}</p>
            ) : (
              <div aria-busy={explore.isPlaceholderData}>
                <ExploreTable data={d} picked={picked} onToggle={toggle} />
              </div>
            )
          }
        </QueryBoundary>

        {data && data.total > 0 && (
          <div className="funds-pager">
            <span className="small-note mf-flush">{exploreRange(data.skip, data.rows.length, data.total)}</span>
            <button type="button" className="btn btn--ghost btn--sm" disabled={state.page <= 1} onClick={() => go({ page: state.page - 1 })}>
              Previous
            </button>
            <button type="button" className="btn btn--ghost btn--sm" disabled={state.page >= pages} onClick={() => go({ page: state.page + 1 })}>
              Next
            </button>
          </div>
        )}

        <div className="mf-picked" aria-live="polite">
          {picked.length === 0 ? (
            <span className="small-note mf-flush">
              Tick {MF_COMPARE_MIN} to {MF_COMPARE_MAX} schemes to compare them side by side; ticks stay while you search again.
            </span>
          ) : (
            <>
              <span className="small-note mf-flush">Picked:</span>
              {picked.map((p) => (
                <button
                  key={p.schemeCode}
                  type="button"
                  className="btn btn--ghost btn--sm"
                  onClick={() => setPicked((list) => list.filter((x) => x.schemeCode !== p.schemeCode))}
                  aria-label={`Remove ${p.schemeName}`}
                  title={p.schemeName}
                >
                  <span className="mf-picked__name">{p.schemeName}</span> <IconX style={{ width: 12, height: 12 }} />
                </button>
              ))}
            </>
          )}
          <button
            type="button"
            className="btn btn--primary btn--sm"
            disabled={!canCompare}
            onClick={() => navigate(compareHref(picked.map((p) => p.schemeCode)))}
            title={canCompare ? undefined : `Pick ${MF_COMPARE_MIN} to ${MF_COMPARE_MAX} schemes`}
          >
            Compare{picked.length > 0 ? ` (${picked.length})` : ''}
          </button>
        </div>
      </Panel>

      {data && data.notes.length > 0 && (
        <Panel title="How to read these figures">
          <ul className="mf-list mf-flush">
            {data.notes.map((n) => (
              <li key={n}>{n}</li>
            ))}
          </ul>
        </Panel>
      )}

      <FundsDisclaimer />
    </div>
  )
}
