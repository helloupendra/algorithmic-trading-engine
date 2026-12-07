/**
 * Mutual funds → compare (/funds/compare?codes=120716,100822), open to every account:
 * two to four schemes side by side, every figure ending on the latest NAV day
 * all of them have. The rows come from lib/mutualFunds.ts (compareSections),
 * so each figure reads as the scheme's own report reads it, and every "—"
 * carries its reason in text. The address is the comparison: it can be shared.
 *
 * The first rows are the report's In short figures (lib/fundReportShort.ts).
 * With fewer than two schemes picked, the page offers a search to add one and
 * an example to start from: the three lowest-cost direct Nifty 50 index funds
 * with figures, as the explorer lists them tonight.
 *
 * Facts only: the columns keep the order of the address, and nothing marks a
 * column as ahead of another.
 */

import { Fragment } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useMutualFundCompare, useMutualFundExplore, useMutualFundTypes } from '../../lib/queries'
import {
  MF_COMPARE_MAX,
  MF_COMPARE_MIN,
  compareAsOfLine,
  compareHref,
  compareSections,
  exploreParams,
  lowestCostQuery,
  parseCompareCodes,
  planLabel,
  reportHref,
  schemeOptionText,
  splitCategory,
  type MutualFundCompare,
} from '../../lib/mutualFunds'
import { Panel, QueryBoundary } from '../../components/ui'
import { FundsDisclaimer } from './FundsDisclaimer'
import { fundTypeLine } from '../../lib/fundTypes'
import { SHORT_SIP, compareFallNote, compareInShort, typeFallOf } from '../../lib/fundReportShort'
import { formatInrWhole } from '../../lib/format'
import { SchemeSearch } from './SchemeSearch'
import '../data/data.css'
import './funds.css'

function CompareTable({ data }: { data: MutualFundCompare }) {
  // The types' typical falls, for a fund whose NAVs start after its type's (Fund types reads the same answer).
  const types = useMutualFundTypes()
  const sections = [compareInShort(data.funds, typeFallOf(types.data)), ...compareSections(data.funds)]
  const fallNote = compareFallNote(data.funds)
  const notes = fallNote ? [...data.notes, fallNote] : data.notes
  return (
    <>
      <p className="mf-asof" role="status">
        {compareAsOfLine(data.asOf, data.funds.length)}
      </p>

      {notes.length > 0 && (
        <div className="alert alert--warn alert--stack" role="status">
          <b>Read with these</b>
          <ul className="mf-list mf-flush">
            {notes.map((n, i) => (
              <li key={i}>{n}</li>
            ))}
          </ul>
        </div>
      )}

      <Panel title="Side by side">
        <div className="tablewrap">
          <table className="table table--sticky mf-compare">
            <thead>
              <tr>
                <th scope="col">Scheme</th>
                {data.funds.map((f) => (
                  <th key={f.scheme.schemeCode} scope="col">
                    <Link to={reportHref(f.scheme.schemeCode)}>{f.scheme.schemeName}</Link>
                    <span className="cell-sub">
                      {f.scheme.amc || '—'} · {planLabel(f.scheme.plan)} · {schemeOptionText(f.scheme)}
                    </span>
                    <span className="cell-sub" title={`AMFI: ${f.categoryName || splitCategory(f.scheme.category).name}`}>
                      {fundTypeLine(f.typeId, f.scheme.lockInYears, f.categoryName || splitCategory(f.scheme.category).name)}
                    </span>
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {sections.map((section) => (
                <Fragment key={section.title}>
                  <tr className="mf-compare__section">
                    <th scope="colgroup">{section.title}</th>
                    <td colSpan={data.funds.length} />
                  </tr>
                  {section.rows.map((row) => (
                    <tr key={row.key}>
                      <th scope="row" title={row.hint}>
                        {row.label}
                      </th>
                      {row.cells.map((cell, i) => (
                        <td key={data.funds[i]?.scheme.schemeCode ?? i}>
                          <span className={cell.tone ?? (cell.missing ? 'muted' : '')}>{cell.text}</span>
                          {cell.sub && <span className="cell-sub">{cell.sub}</span>}
                          {cell.missing && <span className="cell-sub">{cell.missing}</span>}
                          {cell.note && <span className="cell-sub mf-cell-note">{cell.note}</span>}
                        </td>
                      ))}
                    </tr>
                  ))}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
        <p className="small-note">
          In short: {formatInrWhole(SHORT_SIP)} a month is the worked SIP scaled, and its sums are rounded to ₹100. CAGR
          is the compound annual growth of the NAV. Category position is the place by return among funds of the same type
          and plan (an index fund among those copying the same index) with a return for the period, 1st being the
          highest. Against the benchmark is the fund&rsquo;s CAGR minus the benchmark&rsquo;s, in percentage points (pp); for an index fund it is the
          tracking difference. SIP and lump-sum values are on the last day, with no tax, exit load or stamp duty taken off.
          Each scheme&rsquo;s report has the dates and sources of every figure.
        </p>
      </Panel>

    </>
  )
}

/** The example Compare offers: a type's lowest-cost direct growth funds with figures, as the explorer lists them. */
const EXAMPLE = { type: 'index-nifty-50', funds: 3, text: 'Nifty 50 index funds' } as const

function ExampleLink() {
  const query = useMutualFundExplore(lowestCostQuery(EXAMPLE.type, EXAMPLE.funds))
  const codes = (query.data?.rows ?? []).filter((r) => r.terPct != null).map((r) => r.schemeCode)
  if (codes.length >= MF_COMPARE_MIN) {
    return (
      <Link to={compareHref(codes)}>
        the {codes.length} lowest-cost {EXAMPLE.text}
      </Link>
    )
  }
  // Until the list answers (or if it cannot), the explorer sorted the same way.
  const explore = exploreParams({ search: '', type: EXAMPLE.type, category: '', plan: 'direct', option: 'growth', allHistory: false, sort: 'ter', dir: 'asc', page: 1 })
  return <Link to={`/funds/explore?${explore.toString()}`}>{EXAMPLE.text}, lowest cost first</Link>
}

function AddFund({ codes }: { codes: readonly number[] }) {
  const [, setParams] = useSearchParams()
  const add = (code: number) => setParams({ codes: [...codes, code].join(',') })
  return (
    <Panel title="Add a fund">
      <p className="mf-lead">
        {codes.length === 0 ? 'No schemes picked yet.' : `Scheme ${codes[0]} is picked; one more is needed.`} Search for a
        fund below, or start from an example: <ExampleLink />.
      </p>
      <SchemeSearch
        label="Add a fund"
        onPick={add}
        exclude={codes}
        hint={
          <>
            Type at least two characters. Growth options only. You can also tick {MF_COMPARE_MIN} to {MF_COMPARE_MAX}{' '}
            schemes in <Link to="/funds/explore">the list of all funds</Link> and press Compare.
          </>
        }
      />
    </Panel>
  )
}

export function MutualFundComparePage() {
  const [params] = useSearchParams()
  const { codes, dropped } = parseCompareCodes(params.get('codes'))
  const compare = useMutualFundCompare(codes)

  return (
    <div className="page data-page funds-page">
      <header className="page__header">
        <div>
          <p className="mf-crumb">
            <Link to="/funds/tools">More tools</Link> / compare
          </p>
          <h1 className="page__title">Compare funds</h1>
          <p className="page__subtitle">
            {MF_COMPARE_MIN} to {MF_COMPARE_MAX} schemes side by side, every figure ending on the same NAV day. The address
            is the comparison: share it to share this view.
          </p>
        </div>
      </header>

      {dropped > 0 && (
        <p className="small-note small-note--warn" role="status">
          The address names {codes.length + dropped} schemes; the first {MF_COMPARE_MAX} are compared.
        </p>
      )}

      {codes.length < MF_COMPARE_MIN ? (
        <AddFund codes={codes} />
      ) : (
        <QueryBoundary query={compare}>{(data) => <CompareTable data={data} />}</QueryBoundary>
      )}

      <FundsDisclaimer />
    </div>
  )
}
