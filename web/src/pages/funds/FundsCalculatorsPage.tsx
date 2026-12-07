/**
 * Mutual funds → Calculators (/funds/calculators, ?code= picks a scheme):
 *
 * - a monthly SIP or a lump sum worked out on a scheme's real past NAVs from a
 *   day the reader picks (lib/fundCalc.ts), with the value line, a year-end
 *   table and XIRR or CAGR;
 * - the monthly SIP a goal needs at a yearly rate the reader assumes;
 * - a take-home budget: pay less the month's expenses.
 *
 * Arithmetic and past NAVs only. The assumed rate is the reader's, never a
 * forecast; the budget says what is left, never what to do with it.
 * mutualFunds.test.ts scans this page's words.
 */

import { useEffect, useMemo, useState } from 'react'
import { Link, useLocation, useSearchParams } from 'react-router-dom'
import { useMutualFundNavs, useMutualFundSchemes } from '../../lib/queries'
import { formatInrSigned, formatInrWhole, formatNumber } from '../../lib/format'
import { useDebounced } from '../../lib/useDebounced'
import {
  budget,
  byYear,
  checkedNavs,
  goalMonthlySip,
  lumpSumOnNavs,
  NAV_TOLERANCE_DAYS,
  readAmount,
  sipOnNavs,
  yearsBefore,
  type InvestResult,
} from '../../lib/fundCalc'
import { formatDay, formatNav, formatPct, formatReturn, optionLabel, planLabel, reportHref } from '../../lib/mutualFunds'
import type { MutualFundScheme } from '../../lib/mutualFunds'
import { Panel, QueryBoundary, StatTile } from '../../components/ui'
import { DateField } from '../../components/DateField'
import { HistoryChart } from '../portfolio/HistoryChart'
import { useWidth } from '../desk/data'
import { FundsDisclaimer } from './FundsDisclaimer'
import '../data/data.css'
import '../portfolio/portfolio.css'
import './funds.css'

type Kind = 'sip' | 'lumpsum'

const DEFAULT_AMOUNT: Record<Kind, string> = { sip: '10,000', lumpsum: '2,00,000' }

function signTone(value: number): string {
  if (Math.abs(value) < 0.5) return ''
  return value > 0 ? 'pos' : 'neg'
}

/** "8%", "8.5%", "−1%": a rate as typed, without trailing zeros. */
function rateWords(pct: number): string {
  const text = String(Math.round(Math.abs(pct) * 100) / 100)
  return `${pct < 0 ? '−' : ''}${text}%`
}

function ordinalDay(iso: string): string {
  const d = Number(iso.slice(8, 10))
  const mod100 = d % 100
  const suffix = mod100 >= 11 && mod100 <= 13 ? 'th' : d % 10 === 1 ? 'st' : d % 10 === 2 ? 'nd' : d % 10 === 3 ? 'rd' : 'th'
  return `${d}${suffix}`
}

// ---------- the scheme ----------

/** Search growth-option schemes by name, AMC, code or ISIN; a pick goes into the address (?code=). */
function SchemePicker({ onPick }: { onPick: (code: number) => void }) {
  const [text, setText] = useState('')
  const settled = useDebounced(text, 300)
  const search = useMutualFundSchemes(settled, { option: 'growth', take: 12 })
  const typed = settled.trim().length >= 2
  return (
    <div className="funds-calc">
      <label className="field field--wide">
        <span className="field__label">Scheme</span>
        <input
          className="field__input"
          type="search"
          placeholder="Scheme name, AMC, scheme code or ISIN…"
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
      </label>
      {!typed ? (
        <p className="small-note mf-flush">
          Type at least two characters. Growth options only: an IDCW option&rsquo;s NAV falls by each payout, so its NAVs
          alone would understate what an investment was worth.
        </p>
      ) : (
        <QueryBoundary query={search} empty={`No growth-option scheme matches “${settled.trim()}”.`}>
          {(rows) => (
            <ul className="mf-list mf-flush funds-picks">
              {rows
                .filter((s) => s.firstNavDate)
                .map((s) => (
                  <li key={s.schemeCode}>
                    <button type="button" className="btn btn--ghost btn--sm" onClick={() => onPick(s.schemeCode)}>
                      {s.schemeName}
                    </button>{' '}
                    <span className="muted">
                      {s.amc || '—'} · {planLabel(s.plan)} · NAVs {formatDay(s.firstNavDate)} to {formatDay(s.lastNavDate)}
                      {s.isActive ? '' : ' · inactive'}
                    </span>
                  </li>
                ))}
            </ul>
          )}
        </QueryBoundary>
      )}
    </div>
  )
}

// ---------- SIP or lump sum on past NAVs ----------

function ResultView({ r, scheme, amount }: { r: InvestResult; scheme: MutualFundScheme; amount: number }) {
  const [ref, width] = useWidth<HTMLDivElement>()
  const first = r.instalments[0]
  const years = byYear(r.points)
  const yearly = r.kind === 'sip' ? 'XIRR' : 'CAGR'
  const lead =
    r.kind === 'sip'
      ? `${formatInrWhole(amount)} on the ${ordinalDay(first.due)} of each month from ${formatDay(first.date)}: ` +
        `${formatNumber(r.instalments.length)} instalments, ${formatInrWhole(r.invested)} in all, ` +
        `were worth ${formatInrWhole(r.value)} on ${formatDay(r.endDate)}, when the NAV was ${formatNav(r.endNav)}.`
      : `${formatInrWhole(amount)} put in on ${formatDay(first.date)} at a NAV of ${formatNav(first.nav)} ` +
        `was worth ${formatInrWhole(r.value)} on ${formatDay(r.endDate)}, when the NAV was ${formatNav(r.endNav)}.`

  return (
    <div className="funds-result">
      <div className="stat-grid">
        <StatTile label="Put in" value={formatInrWhole(r.invested)} sub={r.kind === 'sip' ? `${formatNumber(r.instalments.length)} instalments` : formatDay(first.date)} />
        <StatTile label="Worth" value={formatInrWhole(r.value)} sub={`on ${formatDay(r.endDate)}`} />
        <StatTile
          label="Gain"
          value={<span className={signTone(r.gain)}>{formatInrSigned(r.gain)}</span>}
          sub={`${formatReturn(r.absolutePct)} on the money put in`}
        />
        <StatTile
          label={`${yearly}, a year`}
          value={r.yearlyPct == null ? '—' : formatPct(r.yearlyPct)}
          sub={r.yearlyPct == null ? 'Under a year: no yearly rate' : r.kind === 'sip' ? 'the yearly rate the instalments earned' : 'compound annual growth'}
        />
      </div>

      <p className="funds-lines">
        {lead} Past NAVs of {scheme.schemeName}; no exit load, stamp duty or tax is taken off.
        {r.skipped > 0 &&
          ` ${formatNumber(r.skipped)} month${r.skipped === 1 ? ' has' : 's have'} no NAV within ${NAV_TOLERANCE_DAYS} days of the instalment day, so nothing was put in then.`}
      </p>

      {r.points.length >= 2 && (
        <div>
          <ul className="pf-legend" aria-label="Lines">
            <li>
              <i className="pf-legend__swatch pf-legend__swatch--current" aria-hidden="true" /> Worth
            </li>
            <li>
              <i className="pf-legend__swatch pf-legend__swatch--invested" aria-hidden="true" /> Put in
            </li>
          </ul>
          <div ref={ref}>
            <HistoryChart points={r.points} width={width} height={200} formatDate={formatDay} />
          </div>
        </div>
      )}

      <div className="tablewrap">
        <table className="table">
          <caption className="small-note">At each year&rsquo;s last {r.kind === 'sip' ? 'instalment' : 'monthly reading'}, and on the last NAV day</caption>
          <thead>
            <tr>
              <th scope="col">Day</th>
              <th scope="col" className="r">
                Put in
              </th>
              <th scope="col" className="r">
                Worth
              </th>
              <th scope="col" className="r">
                Gain
              </th>
            </tr>
          </thead>
          <tbody>
            {years.map((p) => (
              <tr key={p.date}>
                <td>{formatDay(p.date)}</td>
                <td className="num">{formatInrWhole(p.invested)}</td>
                <td className="num">{formatInrWhole(p.current)}</td>
                <td className={`num ${signTone(p.pnl)}`}>{formatInrSigned(p.pnl)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  )
}

function PastNavCalculator() {
  const [params, setParams] = useSearchParams()
  const raw = params.get('code')
  const code = raw && /^\d+$/.test(raw) ? Number(raw) : null
  const navs = useMutualFundNavs(code)
  const [kind, setKind] = useState<Kind>('sip')
  const [amountText, setAmountText] = useState(DEFAULT_AMOUNT.sip)
  const [start, setStart] = useState<string | null>(null)

  // The NAVs as every return on the desk reads them: face-value changes scaled out, nothing across a jump no market makes.
  const checked = useMemo(() => checkedNavs(navs.data?.rows ?? [], navs.data?.jumps ?? []), [navs.data])
  const rows = checked.navs
  const firstDay = rows[0]?.date ?? null
  const lastDay = rows[rows.length - 1]?.date ?? null
  // Five years back from the last NAV, or the first NAV for a younger scheme, until the reader picks a day.
  const fallback = lastDay && firstDay ? [yearsBefore(lastDay, 5), firstDay].sort()[1] : null
  const day = start ?? fallback
  const amount = readAmount(amountText)

  const result = useMemo(() => {
    if (!day || amount == null || amount <= 0 || rows.length === 0) return null
    return kind === 'sip' ? sipOnNavs(rows, day, amount) : lumpSumOnNavs(rows, day, amount)
  }, [rows, day, amount, kind])

  const pick = (next: number | null) => {
    const p = new URLSearchParams(params)
    if (next == null) p.delete('code')
    else p.set('code', String(next))
    setParams(p, { replace: true })
    setStart(null)
  }

  const switchKind = (next: Kind) => {
    if (next === kind) return
    // A typed amount stays; the example amount follows the kind.
    if (amountText === DEFAULT_AMOUNT[kind]) setAmountText(DEFAULT_AMOUNT[next])
    setKind(next)
  }

  return (
    <Panel
      title="SIP or lump sum on past NAVs"
      actions={
        <div className="seg" role="group" aria-label="Kind">
          <button type="button" className="seg__btn" aria-pressed={kind === 'sip'} onClick={() => switchKind('sip')}>
            Monthly SIP
          </button>
          <button type="button" className="seg__btn" aria-pressed={kind === 'lumpsum'} onClick={() => switchKind('lumpsum')}>
            Lump sum
          </button>
        </div>
      }
    >
      {code == null ? (
        <SchemePicker onPick={pick} />
      ) : (
        <QueryBoundary query={navs}>
          {(data) => (
            <div className="funds-calc">
              <p className="mf-lead">
                <Link to={reportHref(data.scheme.schemeCode)}>{data.scheme.schemeName}</Link>{' '}
                <span className="muted">
                  {data.scheme.amc || '—'} · {planLabel(data.scheme.plan)} · {data.scheme.optionLabel || optionLabel(data.scheme.option)} ·
                  NAVs {formatDay(firstDay)} to {formatDay(lastDay)}
                </span>{' '}
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => pick(null)}>
                  Change scheme
                </button>
              </p>

              {checked.cut && (
                <p className="small-note small-note--warn mf-flush" role="status">
                  {checked.cut.note}
                </p>
              )}
              {checked.scaled.map((j) => (
                <p key={j.date} className="small-note mf-flush">
                  {j.note}
                </p>
              ))}

              {data.scheme.option === 'idcw' && (
                <p className="small-note small-note--warn mf-flush" role="status">
                  This is an IDCW option: its NAV falls by each payout and the payouts are not counted here, so the value
                  below understates what the money was worth. The growth option of the same scheme gives the full figure.
                </p>
              )}

              <div className="form-row">
                <label className="field">
                  <span className="field__label">{kind === 'sip' ? 'Each month (₹)' : 'Amount (₹)'}</span>
                  <input
                    className="field__input"
                    inputMode="decimal"
                    value={amountText}
                    onChange={(e) => setAmountText(e.target.value)}
                    aria-invalid={amount == null || amount <= 0}
                  />
                </label>
                <label className="field">
                  <span className="field__label">{kind === 'sip' ? 'First instalment' : 'Put in on'}</span>
                  <DateField
                    className="field__input"
                    value={day ?? ''}
                    min={firstDay ?? undefined}
                    max={lastDay ?? undefined}
                    onChange={(iso) => setStart(iso || null)}
                  />
                </label>
              </div>

              {rows.length === 0 ? (
                <p className="empty">No NAVs are stored for this scheme.</p>
              ) : amount == null || amount <= 0 ? (
                <p className="small-note small-note--warn mf-flush">Type an amount in rupees, such as 10,000.</p>
              ) : result == null ? (
                <p className="empty">
                  No NAV within {NAV_TOLERANCE_DAYS} days on or after {formatDay(day)}: pick a day between {formatDay(firstDay)} and{' '}
                  {formatDay(lastDay)}.
                </p>
              ) : (
                <ResultView r={result} scheme={data.scheme} amount={amount} />
              )}
            </div>
          )}
        </QueryBoundary>
      )}
      <p className="small-note">
        Each instalment is put in at the NAV of its day, or of the next NAV day within {NAV_TOLERANCE_DAYS} days, as AMFI
        published it; the units are valued at the last NAV stored. These are past NAVs: they say what happened, not what
        will.
      </p>
    </Panel>
  )
}

// ---------- the goal calculator ----------

function GoalCalculator() {
  const [targetText, setTargetText] = useState('25,00,000')
  const [yearsText, setYearsText] = useState('10')
  const [rateText, setRateText] = useState('8')
  const target = readAmount(targetText)
  const years = readAmount(yearsText)
  const rate = Number(rateText.trim())
  const rateOk = rateText.trim() !== '' && Number.isFinite(rate) && rate > -100 && rate <= 50
  const goal = target != null && years != null && rateOk ? goalMonthlySip(target, years, rate) : null
  const lower = goal && rateOk ? goalMonthlySip(target!, years!, rate - 2) : null
  const higher = goal && rateOk ? goalMonthlySip(target!, years!, rate + 2) : null

  return (
    <Panel title="Goal: the monthly SIP a target needs">
      <div className="funds-calc">
        <div className="form-row">
          <label className="field">
            <span className="field__label">Target (₹)</span>
            <input className="field__input" inputMode="decimal" value={targetText} onChange={(e) => setTargetText(e.target.value)} />
          </label>
          <label className="field">
            <span className="field__label">Years</span>
            <input className="field__input" inputMode="numeric" value={yearsText} onChange={(e) => setYearsText(e.target.value)} />
          </label>
          <label className="field">
            <span className="field__label">Assumed rate, % a year</span>
            <input className="field__input" inputMode="decimal" value={rateText} onChange={(e) => setRateText(e.target.value)} />
          </label>
        </div>

        {goal == null ? (
          <p className="small-note small-note--warn mf-flush">
            Type a target in rupees, a number of years and a yearly rate between −99 and 50 percent.
          </p>
        ) : (
          <>
            <div className="stat-grid">
              <StatTile label="Each month" value={formatInrWhole(goal.monthly)} sub={`for ${formatNumber(goal.months)} months`} />
              <StatTile label="Put in" value={formatInrWhole(goal.invested)} />
              <StatTile label="From the assumed rate" value={formatInrWhole(goal.growth)} />
            </div>
            <p className="funds-lines">
              At {rateWords(rate)} a year, assumed, {formatInrWhole(goal.monthly)} at the start of each month for{' '}
              {formatNumber(goal.months)} months grows to {formatInrWhole(target)}.
              {lower && higher && (
                <>
                  {' '}
                  The same target at {rateWords(rate - 2)} needs {formatInrWhole(lower.monthly)} a month; at {rateWords(rate + 2)},{' '}
                  {formatInrWhole(higher.monthly)}.
                </>
              )}
            </p>
          </>
        )}
        <p className="small-note mf-flush">
          The rate is your assumption, not a forecast and not any fund&rsquo;s figure: real returns move year to year and can
          be negative. The monthly rate is the yearly one compounded, (1 + rate)<sup>1/12</sup> − 1; no tax or charges are
          taken off.
        </p>
      </div>
    </Panel>
  )
}

// ---------- the budget helper ----------

const STARTING_LINES = ['Rent or home loan EMI', 'Food and groceries', 'Bills, phone and transport', 'Other loan EMIs', 'Everything else']

function BudgetHelper() {
  const [payText, setPayText] = useState('')
  const [lines, setLines] = useState<{ label: string; text: string }[]>(STARTING_LINES.map((label) => ({ label, text: '' })))
  const pay = readAmount(payText)
  const result = budget(
    pay ?? 0,
    lines.map((l) => ({ label: l.label, amount: readAmount(l.text) ?? Number.NaN })),
  )
  const edit = (i: number, patch: Partial<{ label: string; text: string }>) =>
    setLines((all) => all.map((l, k) => (k === i ? { ...l, ...patch } : l)))

  return (
    <Panel title="Budget: what a month leaves">
      <div className="funds-calc">
        <div className="form-row">
          <label className="field">
            <span className="field__label">Take-home pay a month (₹)</span>
            <input className="field__input" inputMode="decimal" value={payText} onChange={(e) => setPayText(e.target.value)} placeholder="80,000" />
          </label>
        </div>
        <div className="funds-budget-lines">
          {lines.map((l, i) => (
            <div key={i} className="funds-budget-line">
              <input
                className="field__input"
                value={l.label}
                onChange={(e) => edit(i, { label: e.target.value })}
                aria-label={`Expense ${i + 1}: what it is`}
              />
              <input
                className="field__input"
                inputMode="decimal"
                value={l.text}
                onChange={(e) => edit(i, { text: e.target.value })}
                placeholder="₹ a month"
                aria-label={`${l.label || `Expense ${i + 1}`}: rupees a month`}
              />
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                onClick={() => setLines((all) => all.filter((_, k) => k !== i))}
                aria-label={`Remove ${l.label || `expense ${i + 1}`}`}
              >
                Remove
              </button>
            </div>
          ))}
          <div>
            <button type="button" className="btn btn--ghost btn--sm" onClick={() => setLines((all) => [...all, { label: '', text: '' }])}>
              Add a line
            </button>
          </div>
        </div>

        {pay == null || pay <= 0 ? (
          <p className="small-note mf-flush">Type the month&rsquo;s take-home pay and the expenses to see what is left.</p>
        ) : (
          <div className="stat-grid">
            <StatTile label="Take-home pay" value={formatInrWhole(pay)} />
            <StatTile label="Expenses" value={formatInrWhole(result.spent)} />
            <StatTile
              label="Left"
              value={<span className={signTone(result.left)}>{formatInrWhole(result.left)}</span>}
              sub={result.leftPct == null ? undefined : `${formatPct(result.leftPct, 1)} of take-home pay`}
            />
          </div>
        )}
        <p className="small-note mf-flush">
          Arithmetic for learning, nothing more: it subtracts the expenses you type from the pay you type, and stores
          nothing. How much of what is left to save or invest, and where, is a personal decision; for a plan of your own,
          consult a SEBI-registered investment adviser.
        </p>
      </div>
    </Panel>
  )
}

export function FundsCalculatorsPage() {
  // More tools links to a panel (#goal, #budget): the router does not scroll to it, so this does once the page is drawn.
  const { hash } = useLocation()
  useEffect(() => {
    if (hash) document.getElementById(hash.slice(1))?.scrollIntoView({ block: 'start' })
  }, [hash])

  return (
    <div className="page data-page funds-page">
      <header className="page__header">
        <div>
          <p className="mf-crumb">
            <Link to="/funds/tools">More tools</Link> / calculators
          </p>
          <h1 className="page__title">Calculators</h1>
          <p className="page__subtitle">
            What a monthly SIP or a lump sum in a scheme was worth on its real past NAVs, the monthly SIP a target needs at a
            rate you assume, and what a month&rsquo;s pay leaves after expenses. Arithmetic only.
          </p>
        </div>
      </header>

      <PastNavCalculator />
      <div id="goal">
        <GoalCalculator />
      </div>
      <div id="budget">
        <BudgetHelper />
      </div>

      <FundsDisclaimer />
    </div>
  )
}
