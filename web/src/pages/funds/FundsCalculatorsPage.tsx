/**
 * Mutual funds → Calculators (/funds/calculators, ?code= picks a scheme):
 *
 * - a monthly SIP or a lump sum worked out on a scheme's real past NAVs from a
 *   day the reader picks (lib/fundCalc.ts), with the value line, a year-end
 *   table and XIRR or CAGR; an example scheme until the reader picks one;
 * - the monthly SIP a goal needs at a fund type's past yearly growth (the
 *   middle fund's, from the nightly ranking) or a rate the reader types;
 * - a take-home budget: pay less the month's expenses, with a link that
 *   carries both into Start here's first two questions.
 *
 * Arithmetic and past NAVs only: a past rate is labelled past, never a
 * forecast; the budget says what is left, never what to do with it. The
 * page's one disclaimer is the shared footer.
 * mutualFunds.test.ts scans this page's words.
 */

import { useEffect, useMemo, useState, type InputHTMLAttributes } from 'react'
import { Link, useLocation, useSearchParams } from 'react-router-dom'
import { useMutualFundNavs, useMutualFundTypes } from '../../lib/queries'
import { formatInrSigned, formatInrWhole, formatNumber } from '../../lib/format'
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
import { formatDay, formatNav, formatPct, formatReturn, planLabel, reportHref, schemeOptionText } from '../../lib/mutualFunds'
import type { MutualFundScheme } from '../../lib/mutualFunds'
import { Panel, QueryBoundary, StatTile } from '../../components/ui'
import { DateField } from '../../components/DateField'
import { HistoryChart } from '../portfolio/HistoryChart'
import { useWidth } from '../desk/data'
import { GOAL_RATE_TYPES, middleHalf, pastRate, plainTypeName } from '../../lib/fundTypes'
import { startHereState } from '../../lib/startHere'
import { useGroupedDigits } from './useGroupedDigits'
import { FundsDisclaimer } from './FundsDisclaimer'
import { SchemeSearch } from './SchemeSearch'
import '../data/data.css'
import '../portfolio/portfolio.css'
import './funds.css'

type Kind = 'sip' | 'lumpsum'

const DEFAULT_AMOUNT: Record<Kind, string> = { sip: '10,000', lumpsum: '2,00,000' }

/**
 * A rupee box: whole rupees, the digits grouped the Indian way as they are
 * typed ("150000" → "1,50,000"), as Start here's boxes do.
 */
function RupeeInput({
  value,
  onText,
  ...rest
}: { value: string; onText: (text: string) => void } & Omit<InputHTMLAttributes<HTMLInputElement>, 'value' | 'onChange' | 'inputMode'>) {
  const { ref, regroup } = useGroupedDigits(value)
  return <input ref={ref} {...rest} inputMode="numeric" value={value} onChange={(e) => onText(regroup(e))} />
}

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
        <table className="table table--sticky">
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

/**
 * The scheme the SIP calculator opens on when the address names none: UTI
 * Nifty 50 Index Fund, direct growth, with NAVs from 2013, as an example to
 * start from. "Change scheme" leaves it (?code= empty) for the search.
 */
export const EXAMPLE_SCHEME = 120716

function PastNavCalculator() {
  const [params, setParams] = useSearchParams()
  const raw = params.get('code')
  const example = raw == null
  const code = example ? EXAMPLE_SCHEME : raw && /^\d+$/.test(raw) ? Number(raw) : null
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
    p.set('code', next == null ? '' : String(next))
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
        <SchemeSearch
          label="Scheme"
          onPick={pick}
          hint={
            <>
              Type at least two characters. Growth options only: an IDCW option&rsquo;s NAV falls by each payout, so its
              NAVs alone would understate what an investment was worth.
            </>
          }
        />
      ) : (
        <QueryBoundary query={navs}>
          {(data) => (
            <div className="funds-calc">
              <p className="mf-lead">
                <Link to={reportHref(data.scheme.schemeCode)}>{data.scheme.schemeName}</Link>{' '}
                <span className="muted">
                  {data.scheme.amc || '—'} · {planLabel(data.scheme.plan)} · {schemeOptionText(data.scheme)} ·
                  NAVs {formatDay(firstDay)} to {formatDay(lastDay)}
                </span>{' '}
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => pick(null)}>
                  Change scheme
                </button>
              </p>
              {example && <p className="small-note mf-flush">An example to start from: change it to any scheme.</p>}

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
                  <RupeeInput className="field__input" value={amountText} onText={setAmountText} aria-invalid={amount == null || amount <= 0} />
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
        published it; the units are valued at the last NAV stored.
      </p>
    </Panel>
  )
}

// ---------- the goal calculator ----------

/** "6.1%": a rate to one decimal, with a true minus. */
const rate1 = (pct: number) => `${pct < 0 ? '−' : ''}${Math.abs(pct).toFixed(1)}%`

function GoalCalculator() {
  const types = useMutualFundTypes()
  const [targetText, setTargetText] = useState('25,00,000')
  const [yearsText, setYearsText] = useState('10')
  // A fund type's id, or 'custom' for a rate the reader types. Opens on the type Start here gives money kept 5 years or more.
  const [choice, setChoice] = useState<string>('index-nifty-50')
  const [rateText, setRateText] = useState('8')
  const target = readAmount(targetText)
  const years = readAmount(yearsText)

  const stats = (id: string) => types.data?.types.find((t) => t.id === id)?.stats ?? null
  const options = GOAL_RATE_TYPES.map((id) => ({ id, name: plainTypeName(id), past: pastRate(stats(id)) }))
  const chosen = options.find((o) => o.id === choice) ?? null
  const custom = chosen == null
  const typed = Number(rateText.trim())
  const typedOk = rateText.trim() !== '' && Number.isFinite(typed) && typed > -100 && typed <= 50
  const rate = custom ? (typedOk ? typed : null) : (chosen.past?.pct ?? null)
  const goal = target != null && years != null && rate != null ? goalMonthlySip(target, years, rate) : null

  // The spread beside it: a type's middle half over the same years, or 2 points either side of a typed rate.
  const typeStats = chosen ? stats(chosen.id) : null
  const band = custom
    ? rate != null
      ? ([rate - 2, rate + 2] as const)
      : null
    : chosen.past && typeStats
      ? middleHalf(typeStats, chosen.past.years)?.map((v) => Math.round(v * 10) / 10)
      : null
  const lower = goal && band ? goalMonthlySip(target!, years!, band[0]) : null
  const higher = goal && band ? goalMonthlySip(target!, years!, band[1]) : null

  return (
    <Panel title="Goal: the monthly SIP a target needs">
      <div className="funds-calc">
        <div className="form-row">
          <label className="field">
            <span className="field__label">How much money do you want? (₹)</span>
            <RupeeInput className="field__input" value={targetText} onText={setTargetText} />
          </label>
          <label className="field">
            <span className="field__label">In how many years?</span>
            <input className="field__input" inputMode="numeric" value={yearsText} onChange={(e) => setYearsText(e.target.value)} />
          </label>
          <label className="field">
            <span className="field__label">Growth a year, past</span>
            <select className="field__input" value={choice} onChange={(e) => setChoice(e.target.value)}>
              {options.map((o) => (
                <option key={o.id} value={o.id} disabled={o.past == null}>
                  {`${o.name}: ${o.past ? `${rate1(o.past.pct)}, past ${o.past.years} years` : types.isPending ? 'loading' : 'not known'}`}
                </option>
              ))}
              <option value="custom">Custom: a rate you type</option>
            </select>
          </label>
          {custom && (
            <label className="field">
              <span className="field__label">Your rate, % a year</span>
              <input className="field__input" inputMode="decimal" value={rateText} onChange={(e) => setRateText(e.target.value)} />
            </label>
          )}
        </div>

        {goal == null ? (
          <p className="small-note small-note--warn mf-flush">
            {target == null || years == null
              ? 'Type how much money and in how many years.'
              : custom
                ? 'Type a yearly rate between −99 and 50 percent.'
                : types.isPending
                  ? 'Loading the fund types’ past figures.'
                  : 'This type’s past growth is not known: pick another or type a rate.'}
          </p>
        ) : (
          <>
            <div className="stat-grid">
              <StatTile label="Each month" value={formatInrWhole(goal.monthly)} sub={`for ${formatNumber(goal.months)} months`} />
              <StatTile label="Put in" value={formatInrWhole(goal.invested)} />
              <StatTile label="From growth" value={formatInrWhole(goal.growth)} />
            </div>
            <p className="funds-lines">
              At {custom ? `${rateWords(rate!)} a year, the rate you typed` : `${rate1(rate!)} a year, the middle ${chosen.name}’s growth over the past ${chosen.past!.years} years`},{' '}
              {formatInrWhole(goal.monthly)} at the start of each month for {formatNumber(goal.months)} months grows to{' '}
              {formatInrWhole(target)}.
              {lower && higher && band && (
                <>
                  {' '}
                  {custom
                    ? `The same target at ${rateWords(band[0])} needs ${formatInrWhole(lower.monthly)} a month; at ${rateWords(band[1])}, ${formatInrWhole(higher.monthly)}.`
                    : `At the edges of the middle half of its funds, ${rate1(band[0])} and ${rate1(band[1])}, it needs ${formatInrWhole(lower.monthly)} and ${formatInrWhole(higher.monthly)} a month.`}
                </>
              )}
            </p>
          </>
        )}
        <p className="small-note mf-flush">
          A type&rsquo;s rate is its middle direct growth fund&rsquo;s yearly growth over the past 10 years (5 for a younger
          type), from the nightly ranking of AMFI&rsquo;s NAVs. Real returns move year to year and can be negative. The
          monthly rate is the yearly one compounded, (1 + rate)<sup>1/12</sup> − 1; no tax or charges are taken off.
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
            <RupeeInput className="field__input" value={payText} onText={setPayText} placeholder="80,000" />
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
              <RupeeInput
                className="field__input"
                value={l.text}
                onText={(text) => edit(i, { text })}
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
          <>
            <div className="stat-grid">
              <StatTile label="Take-home pay" value={formatInrWhole(pay)} />
              <StatTile label="Expenses" value={formatInrWhole(result.spent)} />
              <StatTile
                label="Left"
                value={<span className={signTone(result.left)}>{formatInrWhole(result.left)}</span>}
                sub={result.leftPct == null ? undefined : `${formatPct(result.leftPct, 1)} of take-home pay`}
              />
            </div>
            {result.left > 0 && (
              <p className="mf-flush">
                <Link className="btn btn--primary btn--sm" to="/funds" state={startHereState(pay, result.spent)}>
                  Plan this {formatInrWhole(result.left)} → Start here
                </Link>
              </p>
            )}
          </>
        )}
        <p className="small-note mf-flush">
          It subtracts the expenses you type from the pay you type, and stores nothing. &ldquo;Plan this&rdquo; opens Start
          here with the pay and the expenses already answered; they go nowhere else, not even into the address.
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
            fund type&rsquo;s past growth or a rate you type, and what a month&rsquo;s pay leaves after expenses. Arithmetic
            only.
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
