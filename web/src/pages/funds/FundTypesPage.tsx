/**
 * Mutual funds → Fund types (/funds/types): every kind of fund SEBI allows,
 * in plain words, in four families, with how each kind did in the past. The
 * words are in lib/fundTypes.ts (from SEBI's 2017 categorisation circular and
 * AMFI's investor education); the figures are the nightly ranking's
 * (GET api/MutualFunds/types), the median direct-plan growth fund of each
 * type. A comparison table sorts by any column, and a few sentences read it,
 * written from the figures.
 *
 * Facts and education only: a type is described, never picked for anyone.
 * mutualFunds.test.ts scans this page's words.
 */

import { useEffect, useState, type ReactNode } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { useMutualFundTypes } from '../../lib/queries'
import { formatDay, formatReturn, type MutualFundTypes } from '../../lib/mutualFunds'
import {
  FAMILIES,
  FUND_TYPE_SOURCES,
  RISK_LABEL,
  firstDirection,
  worstYearWhen,
  sortTypeRows,
  thinFigure,
  SENTENCE_MIN_FUNDS,
  typeRows,
  typeSentences,
  type TypeRow,
  type TypeSortKey,
} from '../../lib/fundTypes'
import { Panel, QueryBoundary } from '../../components/ui'
import { FundTypeCard } from './FundTypeCard'
import { FundsDisclaimer } from './FundsDisclaimer'
import '../data/data.css'
import './funds.css'

const COLUMNS: readonly { key: TypeSortKey; label: string; title: string; num: boolean }[] = [
  { key: 'name', label: 'Fund type', title: 'The type in plain words', num: false },
  {
    key: 'median5y',
    label: 'Avg yearly growth 5y',
    title: 'The middle fund’s average yearly growth (CAGR) over the last 5 years: half the funds of the type did better, half worse',
    num: true,
  },
  { key: 'median10y', label: '10y', title: 'The same over the last 10 years', num: true },
  {
    key: 'worstYear',
    label: 'Worst year',
    title: 'The middle fund’s lowest change over 12 months in a row since January 2016: money put in on the unluckiest day and taken out a year later',
    num: true,
  },
  { key: 'risk', label: 'Risk', title: 'The type’s usual riskometer level (SEBI’s six steps in four); each fund’s own is on its factsheet', num: false },
]

function Comparison({ data }: { data: MutualFundTypes }) {
  const [sort, setSort] = useState<{ key: TypeSortKey; dir: 'asc' | 'desc' }>({ key: 'median5y', dir: 'desc' })
  const rows = sortTypeRows(typeRows(data.types), sort.key, sort.dir)
  const sentences = typeSentences(data.types)
  const sortBy = (key: TypeSortKey) =>
    setSort((s) => (s.key === key ? { key, dir: s.dir === 'asc' ? 'desc' : 'asc' } : { key, dir: firstDirection(key) }))

  if (rows.length === 0) return <p className="empty">The nightly ranking has not worked out the fund types’ figures yet.</p>
  return (
    <>
      {sentences.length > 0 && (
        <ul className="ft-sentences">
          {sentences.map((s) => (
            <li key={s}>{s}</li>
          ))}
        </ul>
      )}
      <div className="tablewrap">
        <table className="table ft-table">
          <thead>
            <tr>
              {COLUMNS.map((c) => {
                const active = sort.key === c.key
                return (
                  <th
                    key={c.key}
                    scope="col"
                    className={c.num ? 'r' : undefined}
                    title={c.title}
                    aria-sort={active ? (sort.dir === 'asc' ? 'ascending' : 'descending') : undefined}
                  >
                    <button type="button" className={`ft-sort${active ? ' is-active' : ''}`} onClick={() => sortBy(c.key)}>
                      {c.label}
                      <span className="ft-sort__arrow" aria-hidden="true">
                        {active ? (sort.dir === 'asc' ? '↑' : '↓') : '↕'}
                      </span>
                    </button>
                  </th>
                )
              })}
            </tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.id}>
                <td>
                  <a href={`#${r.id}`}>{r.name}</a>
                  <span className="cell-sub">
                    {r.funds} {r.funds === 1 ? 'fund' : 'funds'}
                  </span>
                </td>
                <Figure row={r} figure="median5y" value={r.median5yPct} funds={r.funds5y} />
                <Figure row={r} figure="median10y" value={r.median10yPct} funds={r.funds10y} />
                <Figure row={r} figure="worstYear" value={r.worstYearPct} funds={r.worstYearFunds}>
                  {r.worstYearPct != null && <WorstYearWhen row={r} />}
                </Figure>
                <td>{r.risk ? RISK_LABEL[r.risk] : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="small-note">
        Each figure is the middle fund’s: the type’s direct-plan, growth-option funds, half above it and half below. Past, not promised. A figure
        from fewer than {SENTENCE_MIN_FUNDS} funds is greyed, with its count, and sorted after the others: one or two funds are not a type’s middle.
        Close-ended, interval, life cycle and pre-2017 types are left out: they cannot be bought on any day, or are no longer offered.
      </p>
    </>
  )
}

/** When the worst year was: the middle fund's months, and the month most funds' worst ended in when that is another. */
function WorstYearWhen({ row }: { row: TypeRow }) {
  const w = worstYearWhen(row)
  if (!w) return null
  return w.common ? (
    <>
      <span className="cell-sub">middle fund {w.middle}</span>
      <span className="cell-sub">{w.common}</span>
    </>
  ) : (
    <span className="cell-sub">{w.middle}</span>
  )
}

/** A figure of the comparison; greyed, with how many funds it rests on, when that is fewer than SENTENCE_MIN_FUNDS. */
function Figure({
  row,
  figure,
  value,
  funds,
  children,
}: {
  row: TypeRow
  figure: 'median5y' | 'median10y' | 'worstYear'
  value: number | null
  funds: number
  children?: ReactNode
}) {
  const thin = thinFigure(row, figure)
  return (
    <td className={`r num${thin ? ' ft-thin' : ''}`}>
      {formatReturn(value, 1)}
      {thin && (
        <span className="cell-sub">
          from {funds} {funds === 1 ? 'fund' : 'funds'}
        </span>
      )}
      {children}
    </td>
  )
}

function Families({ data }: { data: MutualFundTypes }) {
  return (
    <>
      {FAMILIES.map((f) => {
        const types = data.types.filter((t) => t.family === f.key)
        if (types.length === 0) return null
        return (
          <Panel key={f.key} title={f.title}>
            <p className="ft-family">{f.text}</p>
            <div className="ft-grid">
              {types.map((t) => (
                <FundTypeCard key={t.id} type={t} />
              ))}
            </div>
          </Panel>
        )
      })}
    </>
  )
}

export function FundTypesPage() {
  const types = useMutualFundTypes()
  const { hash } = useLocation()

  // A link to one type (/funds/types#liquid) lands on its card once the cards are drawn.
  useEffect(() => {
    if (!types.data || !hash) return
    document.getElementById(decodeURIComponent(hash.slice(1)))?.scrollIntoView({ block: 'start' })
  }, [types.data, hash])

  return (
    <div className="page data-page funds-page">
      <header className="page__header">
        <div>
          <h1 className="page__title">Fund types</h1>
          <p className="page__subtitle">
            Every kind of mutual fund SEBI allows, in plain words: what it is, who it is for, its usual risk, and how its funds did in the past.
            New to funds? <Link to="/funds">Start here</Link> first.
          </p>
        </div>
      </header>

      {types.data?.asOf && (
        <p className="mf-asof" role="status">
          Figures to {formatDay(types.data.asOf)}, from AMFI’s NAVs: the middle direct-plan, growth-option fund of each type.
        </p>
      )}

      <QueryBoundary query={types}>
        {(data) => (
          <>
            <Panel title="How each fund type did">
              <Comparison data={data} />
            </Panel>
            <Families data={data} />
            <Panel title="Where these words come from">
              <ul className="mf-list mf-flush">
                {FUND_TYPE_SOURCES.map((s) => (
                  <li key={s.href}>
                    <a href={s.href} target="_blank" rel="noreferrer noopener">
                      {s.text}
                    </a>
                  </li>
                ))}
                {data.notes.map((n) => (
                  <li key={n}>{n}</li>
                ))}
                <li>General education about kinds of funds, not advice for any one person.</li>
              </ul>
            </Panel>
          </>
        )}
      </QueryBoundary>

      <FundsDisclaimer />
    </div>
  )
}
