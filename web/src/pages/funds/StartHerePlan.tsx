/**
 * Start here's plan (/funds, after the questions): the answers as chips that
 * edit in place, the monthly lines, and per fund type its funds by the fixed
 * rule, why it fits, what can go wrong and how it did (every figure from the
 * type's past figures), what the goal's money could grow to (with a chart and
 * a years slider), and the plan replayed on real past NAVs. Also the two
 * answer controls the questions use. The arithmetic is lib/startHere.ts; the
 * words lib/startHereText.ts.
 */

import { useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { formatInrWhole } from '../../lib/format'
import { checkedNavs } from '../../lib/fundCalc'
import { formatDay, reportHref, tidyName, type MutualFundType, type MutualFundTypeFund } from '../../lib/mutualFunds'
import { useMutualFundNavs, useMutualFundTypeFunds, useMutualFundTypes } from '../../lib/queries'
import {
  HORIZON_YEARS,
  digitsBefore,
  fillsPastGoal,
  firstMissing,
  groupDigits,
  growthRate,
  lowestOfLakh,
  monthStartBefore,
  planGrowth,
  questionsFor,
  replayPlan,
  stopsAfterSpending,
  leftOf,
  type Answers,
  type Bucket,
  type Horizon,
  type Plan,
  type Question,
  type StartTypeId,
} from '../../lib/startHere'
import { monthYear, monthsBetween, shortMonthYear, type StartText, type TypeFacts } from '../../lib/startHereText'
import { QueryBoundary } from '../../components/ui'
import { GrowthChart } from './StartHereChart'

/** A percent with a true minus sign: "6.5%", "−37.9%". */
export const pct = (v: number) => `${v < 0 ? '−' : ''}${Math.abs(v).toFixed(1)}%`
const rupees100 = (v: number) => formatInrWhole(Math.round(v / 100) * 100)
const rupees1000 = (v: number) => formatInrWhole(Math.round(v / 1000) * 1000)

/** Two percents for a range; to two places when one place would make them the same ("6.06% and 6.15%", not "6.1% and 6.1%"). */
export function pctPair(low: number, high: number): [string, string] {
  if (pct(low) !== pct(high)) return [pct(low), pct(high)]
  const two = (v: number) => `${v < 0 ? '−' : ''}${Math.abs(v).toFixed(2)}%`
  return [two(low), two(high)]
}

/** How the typical fund came back after its fall: by a month, within days, or not yet by the last NAV day. */
function fallBackText(t: StartText, fall: { trough: string; recovered: string | null }, asOf: string | null): string {
  if (!fall.recovered) return t.fallNotBack(formatDay(asOf))
  const days = Math.round((Date.parse(fall.recovered) - Date.parse(fall.trough)) / 86_400_000)
  return days <= 31 ? t.fallBackDays(days) : t.fallBack(shortMonthYear(fall.recovered))
}

// ---------- the two answer controls ----------

/** A rupee box that groups its digits as they are typed (35000 → 35,000), the caret kept after the same digit. */
export function AmountField({
  value,
  onValue,
  label,
  example,
  autoFocus,
}: {
  value: number | null
  onValue: (v: number | null) => void
  label: string
  example: string
  autoFocus?: boolean
}) {
  const input = useRef<HTMLInputElement>(null)
  const caret = useRef<number | null>(null)
  const text = value == null ? '' : groupDigits(String(value))
  useLayoutEffect(() => {
    const el = input.current
    if (caret.current == null || !el) return
    let pos = 0
    for (let seen = 0; pos < el.value.length && seen < caret.current; pos++) if (/\d/.test(el.value[pos])) seen++
    caret.current = null
    el.setSelectionRange(pos, pos)
  }, [text])
  return (
    <label className="sh-amount-field">
      <span className="sh-rupee" aria-hidden="true">
        ₹
      </span>
      <input
        ref={input}
        className="field__input sh-amount"
        inputMode="numeric"
        autoFocus={autoFocus}
        value={text}
        onChange={(e) => {
          caret.current = digitsBefore(e.target.value, e.target.selectionStart)
          const grouped = groupDigits(e.target.value)
          onValue(grouped === '' ? null : Number(grouped.replace(/,/g, '')))
        }}
        placeholder={example}
        aria-label={label}
      />
    </label>
  )
}

export interface ChoiceOption<V extends string> {
  value: V
  label: string
  example?: string
}

/** Big buttons, one per answer; the one picked is marked. */
export function Choices<V extends string>({
  options,
  picked,
  onPick,
  compact,
}: {
  options: ChoiceOption<V>[]
  picked: V | null
  onPick: (v: V) => void
  compact?: boolean
}) {
  return (
    <div className={compact ? 'sh-choices sh-choices--compact' : 'sh-choices'}>
      {options.map((o) => (
        <button key={o.value} type="button" className="sh-choice" aria-pressed={picked === o.value} onClick={() => onPick(o.value)}>
          {o.label}
          {o.example && <small>{o.example}</small>}
        </button>
      ))}
    </div>
  )
}

/** The words and the answers of each question. */
export function questionWords(t: StartText, q: Question): { question: string; why: string; help?: string; example?: string } {
  switch (q) {
    case 'income':
      return { question: t.q1, why: t.q1Why, help: t.q1Help, example: t.q1Example }
    case 'spending':
      return { question: t.q2, why: t.q2Why, help: t.q2Help, example: t.q2Example }
    case 'debt':
      return { question: t.qDebt, why: t.qDebtWhy, help: t.qDebtHelp }
    case 'emergency':
      return { question: t.q3, why: t.q3Why }
    case 'kept':
      return { question: t.qKept, why: t.qKeptWhy, help: t.qKeptHelp, example: t.qKeptExample }
    case 'horizon':
      return { question: t.q4, why: t.q4Why }
    case 'reaction':
      return { question: t.q5, why: t.q5Why }
  }
}

export function debtOptions(t: StartText): ChoiceOption<'yes' | 'no'>[] {
  return [
    { value: 'yes', label: t.qDebtYes },
    { value: 'no', label: t.qDebtNo },
  ]
}

export function emergencyOptions(t: StartText): ChoiceOption<'none' | 'some' | 'enough'>[] {
  return [
    { value: 'none', label: t.q3None },
    { value: 'some', label: t.q3Some },
    { value: 'enough', label: t.q3Enough },
  ]
}

export function horizonOptions(t: StartText): ChoiceOption<'within-1y' | '1-3y' | '3-5y' | '5y-plus'>[] {
  return [
    { value: 'within-1y', label: t.q4Within1, example: t.q4Within1Example },
    { value: '1-3y', label: t.q4OneToThree, example: t.q4OneToThreeExample },
    { value: '3-5y', label: t.q4ThreeToFive, example: t.q4ThreeToFiveExample },
    { value: '5y-plus', label: t.q4FivePlus, example: t.q4FivePlusExample },
  ]
}

export function reactionOptions(t: StartText): ChoiceOption<'take-out' | 'wait' | 'put-more'>[] {
  return [
    { value: 'take-out', label: t.q5Out },
    { value: 'wait', label: t.q5Wait },
    { value: 'put-more', label: t.q5More },
  ]
}

/** An amount answer is usable: income and the amount kept aside above 0, spending 0 or more. */
export function amountOk(q: Question, v: number | null): boolean {
  return v != null && (q === 'spending' ? v >= 0 : v > 0)
}

// ---------- the chips ----------

function chipText(t: StartText, a: Answers, q: Question): string {
  switch (q) {
    case 'income':
      return t.chipIncome(formatInrWhole(a.income))
    case 'spending':
      return t.chipSpending(formatInrWhole(a.spending))
    case 'debt':
      return t.chipDebt(a.debt ? t.debtShort[a.debt] : '…')
    case 'emergency':
      return t.chipEmergency(a.emergency ? t.emergencyShort[a.emergency] : '…')
    case 'kept':
      return t.chipKept(a.kept == null ? '…' : formatInrWhole(a.kept))
    case 'horizon':
      return t.chipHorizon(a.horizon ? t.horizonShort[a.horizon] : '…')
    case 'reaction':
      return t.chipReaction(a.reaction ? t.reactionShort[a.reaction] : '…')
  }
}

/** One answer's control, inside the plan: the same choices, smaller. */
function AnswerEditor({ t, a, q, set, onDone }: { t: StartText; a: Answers; q: Question; set: SetAnswer; onDone: () => void }) {
  const words = questionWords(t, q)
  const pick = <K extends Question>(key: K, v: Answers[K]) => {
    set(key, v)
    onDone()
  }
  return (
    <div className="sh-editor">
      <p className="sh-editor__q">{words.question}</p>
      {(q === 'income' || q === 'spending' || q === 'kept') && (
        <div className="sh-editor__row">
          <AmountField value={a[q]} onValue={(v) => set(q, v)} label={words.question} example={words.example ?? ''} autoFocus />
          <button type="button" className="btn btn--primary sh-btn" disabled={!amountOk(q, a[q])} onClick={onDone}>
            {t.done}
          </button>
        </div>
      )}
      {q === 'debt' && <Choices compact options={debtOptions(t)} picked={a.debt} onPick={(v) => pick('debt', v)} />}
      {q === 'emergency' && <Choices compact options={emergencyOptions(t)} picked={a.emergency} onPick={(v) => pick('emergency', v)} />}
      {q === 'horizon' && <Choices compact options={horizonOptions(t)} picked={a.horizon} onPick={(v) => pick('horizon', v)} />}
      {q === 'reaction' && <Choices compact options={reactionOptions(t)} picked={a.reaction} onPick={(v) => pick('reaction', v)} />}
    </div>
  )
}

export type SetAnswer = <K extends Question>(q: K, v: Answers[K]) => void

/**
 * Every answer as a chip; tapping one opens its control under the chips, and
 * every change recalculates the plan at once. An answer the change makes
 * necessary (the amount after "some", "after a fall" for a longer goal) opens
 * by itself.
 */
export function AnswerChips({ t, a, set }: { t: StartText; a: Answers; set: SetAnswer }) {
  const missing = firstMissing(a)
  const [editing, setEditing] = useState<Question | null>(missing)
  // An answer a change makes necessary opens by itself, and stays open while it is typed.
  const [lastMissing, setLastMissing] = useState(missing)
  if (missing !== lastMissing) {
    setLastMissing(missing)
    if (missing) setEditing(missing)
  }
  const open = editing
  return (
    <div className="sh-chips-block">
      <p className="sh-muted sh-noprint">{t.chipsTitle}</p>
      <div className="sh-chips">
        {questionsFor(a).map((q) => (
          <button
            key={q}
            type="button"
            className="sh-chip"
            aria-expanded={open === q}
            aria-label={`${chipText(t, a, q)}. ${t.chipEdit}`}
            onClick={() => setEditing(open === q && missing == null ? null : q)}
          >
            {chipText(t, a, q)}{' '}
            <span className="sh-noprint" aria-hidden="true">
              ✎
            </span>
          </button>
        ))}
      </div>
      {open && (
        <div className="sh-noprint">
          {missing === open && <p className="sh-text">{t.needsAnswer}</p>}
          <AnswerEditor key={open} t={t} a={a} q={open} set={set} onDone={() => setEditing(null)} />
        </div>
      )}
    </div>
  )
}

// ---------- the plan's lines ----------

function bucketLines(t: StartText, plan: Plan, horizon: Horizon): string[] {
  const name = (id: StartTypeId) => t.types[id].name
  const lines: string[] = []
  for (const b of plan.buckets) {
    const amount = formatInrWhole(b.monthly)
    if (b.kind === 'emergency') {
      lines.push(t.lineEmergency(amount, formatInrWhole(b.target), t.duration(b.months)))
      if (plan.emergencyHeld > 0) lines.push(t.lineEmergencyHeld(formatInrWhole(plan.emergencyHeld), formatInrWhole(plan.emergencyTarget)))
      if (plan.quick) lines.push(t.lineQuick)
    } else if (b.kind === 'both') lines.push(t.lineBoth(amount))
    else if (b.typeId === 'liquid' && plan.buckets.length === 1 && plan.goalType === 'liquid') lines.push(t.lineWithinYear(amount))
    else lines.push(t.lineGoal(amount, name(b.typeId)))
  }
  // "After that" would be after the goal when the emergency money is still filling at its date.
  if (plan.afterTarget)
    lines.push(fillsPastGoal(plan, horizon) ? t.lineFillsPastGoal : t.lineAfter(formatInrWhole(plan.afterTarget.monthly), name(plan.afterTarget.typeId)))
  return lines
}

/** Of the types Start here uses, the one whose middle fund grew fastest over 10 years, for the loan line. */
function fastestType(t: StartText, byId: Map<string, MutualFundType>): { name: string; pct: number } | null {
  let fastest: { name: string; pct: number } | null = null
  for (const id of Object.keys(t.types) as StartTypeId[]) {
    const g = byId.get(id)?.stats?.median10yPct
    if (g != null && (fastest == null || g > fastest.pct)) fastest = { name: t.types[id].name, pct: g }
  }
  return fastest
}

function typesOf(buckets: Bucket[]): StartTypeId[] {
  return [...new Set(buckets.map((b) => b.typeId))]
}

// ---------- one fund type ----------

function factsFor(typeId: StartTypeId, byId: Map<string, MutualFundType>, rows: MutualFundTypeFund[] | undefined): TypeFacts {
  const s = byId.get(typeId)?.stats ?? null
  const liquid = byId.get('liquid')?.stats ?? null
  const nifty = byId.get('index-nifty-50')?.stats ?? null
  const costs = (rows ?? [])
    .slice(0, 3)
    .map((r) => r.terPct)
    .filter((v): v is number => v != null)
  const fall = s?.typicalFall ?? null
  return {
    fall: s?.worstFallPct != null ? pct(s.worstFallPct) : null,
    g10: s?.median10yPct != null ? pct(s.median10yPct) : null,
    liquidG10: liquid?.median10yPct != null ? pct(liquid.median10yPct) : null,
    niftyG10: nifty?.median10yPct != null ? pct(nifty.median10yPct) : null,
    niftyFall: nifty?.worstFallPct != null ? pct(nifty.worstFallPct) : null,
    costLow: costs.length ? `${Math.min(...costs).toFixed(2)}%` : null,
    costHigh: costs.length ? `${Math.max(...costs).toFixed(2)}%` : null,
    backMonths: fall?.recovered ? monthsBetween(fall.trough, fall.recovered) : null,
  }
}

function TypeFunds({ t, typeId }: { t: StartText; typeId: StartTypeId }) {
  const funds = useMutualFundTypeFunds(typeId, 5)
  return (
    <div className="sh-block">
      <h4>{t.fundsTitle}</h4>
      <p className="sh-rule">{t.fundsRule}</p>
      <QueryBoundary query={funds}>
        {(d) => {
          const rows = d.rows.slice(0, 3)
          return rows.length === 0 ? (
            <p className="sh-help">{t.noFunds}</p>
          ) : (
            <>
              <div className="tablewrap">
                <table className="table sh-table">
                  <thead>
                    <tr>
                      <th scope="col">{t.colFund}</th>
                      <th scope="col" className="r">
                        {t.colCost}
                      </th>
                      <th scope="col" className="r">
                        {t.colGrowth}
                      </th>
                      <th scope="col" className="r">
                        {t.colAge}
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {rows.map((r, i) => (
                      <tr key={r.schemeCode}>
                        <td className="mf-wrap sh-fund">
                          <Link to={reportHref(r.schemeCode)} title={r.schemeName}>
                            {tidyName(r.schemeName)}
                          </Link>
                          {i === 0 && r.terPct != null && <span className="sh-tag">{t.lowestCost}</span>}
                        </td>
                        <td className="r num" data-label={t.colCost}>
                          {r.terPct == null ? t.notKnown : `${r.terPct.toFixed(2)}%`}
                        </td>
                        <td className="r num" data-label={t.colGrowth}>
                          {r.return5yPct == null ? t.notKnown : pct(r.return5yPct)}
                        </td>
                        <td className="r num" data-label={t.colAge}>
                          {t.years(r.ageYears)}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <p className="sh-muted">
                {t.fundsCount(rows.length, d.matching, d.funds)} {t.fundsNotPicks}
              </p>
            </>
          )
        }}
      </QueryBoundary>
    </div>
  )
}

function TypeSection({ t, typeId, byId, asOf }: { t: StartText; typeId: StartTypeId; byId: Map<string, MutualFundType>; asOf: string | null }) {
  const text = t.types[typeId]
  const s = byId.get(typeId)?.stats ?? null
  const funds = useMutualFundTypeFunds(typeId, 5)
  const facts = factsFor(typeId, byId, funds.data?.rows)
  const fall = s?.typicalFall ?? null
  const why = text.why(facts).filter((w): w is string => w != null)
  return (
    <section className="sh-type" aria-label={t.forType(text.name)}>
      <h3>{t.forType(text.name)}</h3>

      <TypeFunds t={t} typeId={typeId} />

      <div className="sh-block">
        <h4>{t.whyTitle}</h4>
        <ul className="sh-list">
          {why.map((w) => (
            <li key={w}>{w}</li>
          ))}
        </ul>
      </div>

      <div className="sh-block">
        <h4>{t.wrongTitle}</h4>
        <p className="sh-text">{text.wrong(facts)}</p>
        {fall && (
          <p className="sh-text">
            {t.fallStory(shortMonthYear(fall.peak), shortMonthYear(fall.trough), formatInrWhole(lowestOfLakh(fall.fallPct)))}{' '}
            {fallBackText(t, fall, asOf)}
          </p>
        )}
      </div>

      <div className="sh-block">
        <h4>{t.didTitle}</h4>
        {s == null ? (
          <p className="sh-help">{t.noFigures}</p>
        ) : (
          <>
            <p className="sh-text">
              {t.grewLine(s.median5yPct == null ? t.notKnown : pct(s.median5yPct), s.median10yPct == null ? t.notKnown : pct(s.median10yPct))}
            </p>
            {s.quartile1_5yPct != null && s.quartile3_5yPct != null && (
              <p className="sh-text">{t.middleHalf(...pctPair(s.quartile1_5yPct, s.quartile3_5yPct), 5)}</p>
            )}
            {s.quartile1_10yPct != null && s.quartile3_10yPct != null && (
              <p className="sh-text">{t.middleHalf(...pctPair(s.quartile1_10yPct, s.quartile3_10yPct), 10)}</p>
            )}
            {s.worstFallPct != null && (
              <p className="sh-text">
                {t.fellLine(pct(s.worstFallPct), monthYear(s.worstFallFrom), s.worstFallFunds, monthYear(s.worstFallAliveBefore))}
              </p>
            )}
            <p className="sh-muted">
              {t.middleFund} {t.pastNote}
            </p>
          </>
        )}
        <p className="sh-text sh-noprint">
          <Link to={`/funds/types#${typeId}`}>{t.seeTypeDid}</Link>
        </p>
      </div>
    </section>
  )
}

// ---------- what it could grow to ----------

function Grow({ t, plan, type, startYears }: { t: StartText; plan: Plan; type: MutualFundType | undefined; startYears: number }) {
  const [years, setYears] = useState(startYears)
  const s = type?.stats ?? null
  const rate = s ? growthRate(years, s.median5yPct, s.median10yPct) : null
  const band = rate && s ? (rate.overYears === 10 ? [s.quartile1_10yPct, s.quartile3_10yPct] : [s.quartile1_5yPct, s.quartile3_5yPct]) : [null, null]
  const growth = rate ? planGrowth(plan, years, rate.pct) : null
  const low = growth && band[0] != null ? planGrowth(plan, years, band[0]).value : null
  const high = growth && band[1] != null ? planGrowth(plan, years, band[1]).value : null
  // The band to ₹1,000, or to ₹100 when that makes both ends the same; left out when they still are.
  const bandText =
    low == null || high == null
      ? null
      : rupees1000(low) !== rupees1000(high)
        ? [rupees1000(low), rupees1000(high)]
        : rupees100(low) !== rupees100(high)
          ? [rupees100(low), rupees100(high)]
          : null
  const typeName = t.types[plan.goalType].name
  const paid = growth
    ? [growth.first, ...(growth.then ? [growth.then] : [])]
        .filter((p) => p.months > 0 && p.monthly > 0)
        .map((p) => t.growPaid(formatInrWhole(p.monthly), t.months(p.months)))
        .join(`, ${t.growThen} `)
    : ''
  return (
    <div className="sh-block">
      <h3>{t.growTitle}</h3>
      {growth == null || rate == null ? (
        <p className="sh-help">{t.growNoRate}</p>
      ) : (
        <>
          {plan.loan && <p className="sh-muted">{t.replayAfterLoan}</p>}
          <label className="sh-slider sh-noprint">
            <span>
              {t.growSlider}: <b>{years}</b>
            </span>
            <input type="range" min={1} max={20} step={1} value={years} onChange={(e) => setYears(Number(e.target.value))} />
          </label>
          {growth.invested === 0 ? (
            <p className="sh-text">{t.growNotYet(typeName, t.years(years))}</p>
          ) : (
            <>
              <p className="sh-line">{t.growLine(typeName, t.years(years), rupees1000(growth.value))}</p>
              <p className="sh-text">
                {t.growHow(paid, formatInrWhole(growth.invested), pct(rate.pct), t.years(rate.overYears), rupees1000(growth.value))}
              </p>
              {bandText && <p className="sh-text">{t.growBand(bandText[0], bandText[1])}</p>}
              <GrowthChart
                t={t}
                plan={plan}
                typeName={typeName}
                middlePct={rate.pct}
                lowPct={band[0] ?? null}
                highPct={band[1] ?? null}
                years={years}
              />
            </>
          )}
          <p className="sh-muted">{t.pastNote}</p>
        </>
      )}
    </div>
  )
}

// ---------- the plan on real past NAVs ----------

/** The first listed fund (by the fixed rule) with prices from on or before `start`. */
function fundFrom(rows: MutualFundTypeFund[] | undefined, start: string): MutualFundTypeFund | null {
  return rows?.find((r) => r.firstNavDate != null && r.firstNavDate <= start) ?? null
}

function ReplayPeriod({
  t,
  plan,
  years,
  asOf,
  liquidRows,
  goalRows,
}: {
  t: StartText
  plan: Plan
  years: number
  asOf: string
  liquidRows: MutualFundTypeFund[] | undefined
  goalRows: MutualFundTypeFund[] | undefined
}) {
  // years × 12 instalments, the last in the figures' month, as the fund report's worked examples count them.
  const start = monthStartBefore(asOf, years * 12 - 1)
  const liquidFund = fundFrom(liquidRows, start)
  const goalFund = plan.goalType === 'liquid' ? liquidFund : fundFrom(goalRows, start)
  const liquidNavs = useMutualFundNavs(liquidFund?.schemeCode ?? null)
  const goalNavs = useMutualFundNavs(goalFund && goalFund !== liquidFund ? goalFund.schemeCode : null)
  const result = useMemo(() => {
    if (!liquidNavs.data) return null
    const liquid = checkedNavs(liquidNavs.data.rows, liquidNavs.data.jumps).navs
    const goal = goalFund === liquidFund ? liquid : goalNavs.data ? checkedNavs(goalNavs.data.rows, goalNavs.data.jumps).navs : null
    return goal ? replayPlan(plan, liquid, goal, asOf, years) : null
  }, [plan, asOf, years, liquidNavs.data, goalNavs.data, goalFund, liquidFund])

  if (!liquidFund || !goalFund)
    return (
      <div className="sh-replay">
        <h4>{t.replayAgo(years, formatDay(start))}</h4>
        <p className="sh-help">{t.replayNoFund(years)}</p>
      </div>
    )
  const usesLiquid = plan.goalType === 'liquid' || plan.buckets.some((b) => b.typeId === 'liquid')
  const names = [...new Set((usesLiquid ? [liquidFund, goalFund] : [goalFund]).map((f) => tidyName(f.schemeName)))].join(` ${t.and} `)
  return (
    <div className="sh-replay">
      <h4>{t.replayAgo(years, formatDay(result?.start ?? start))}</h4>
      {result == null ? (
        <p className="sh-help">{liquidNavs.isError || goalNavs.isError ? t.noFigures : t.replayLoading}</p>
      ) : (
        <>
          <p className="sh-line">{t.replayLine(rupees100(result.invested), rupees100(result.value), formatDay(result.end))}</p>
          <p className="sh-text">
            {result.lowest == null
              ? t.replayNeverBelow
              : // A dip of a few rupees would read "₹12,000 was worth ₹12,000" once rounded to ₹100.
                result.lowest.invested - result.lowest.value < 100
                ? t.replayNeverBelow100
                : t.replayLow(formatDay(result.lowest.date), rupees100(result.lowest.invested), rupees100(result.lowest.value))}
          </p>
        </>
      )}
      <p className="sh-muted">{t.replayFunds(names)}</p>
    </div>
  )
}

function Replay({ t, plan }: { t: StartText; plan: Plan }) {
  const liquid = useMutualFundTypeFunds('liquid', 5)
  const goal = useMutualFundTypeFunds(plan.goalType, 5)
  const asOf = goal.data?.asOf ?? liquid.data?.asOf ?? null
  return (
    <div className="sh-block">
      <h3>{t.replayTitle}</h3>
      <p className="sh-text">{t.replayLead}</p>
      {plan.loan && <p className="sh-muted">{t.replayAfterLoan}</p>}
      {asOf == null ? (
        <p className="sh-help">{t.replayLoading}</p>
      ) : (
        <div className="sh-replays">
          {[5, 10].map((years) => (
            <ReplayPeriod key={years} t={t} plan={plan} years={years} asOf={asOf} liquidRows={liquid.data?.rows} goalRows={goal.data?.rows} />
          ))}
        </div>
      )}
      <p className="sh-muted">{t.replayNote}</p>
    </div>
  )
}

// ---------- the plan ----------

/** Too little left after spending: a kind stop, three ways to free up money. */
export function StopWords({ t, a }: { t: StartText; a: Answers }) {
  const left = leftOf(a) ?? 0
  return (
    <div className="sh-stop">
      {/* The exact amount: ₹460 rounded to ₹500 would read as enough for a ₹500 SIP. */}
      <p className="sh-line">{left > 0 ? t.tinyTitle(formatInrWhole(left)) : t.stopTitle}</p>
      <p className="sh-text">{t.stopLead}</p>
      <ol className="sh-list">
        {t.stopSteps.map((s) => (
          <li key={s}>{s}</li>
        ))}
      </ol>
      <p className="sh-text">{t.stopAgain}</p>
    </div>
  )
}

export function PlanView({
  t,
  answers,
  set,
  plan,
  onBack,
  onAgain,
}: {
  t: StartText
  answers: Answers
  set: SetAnswer
  plan: Plan | null
  onBack: () => void
  onAgain: () => void
}) {
  const types = useMutualFundTypes()
  const byId = useMemo(() => new Map((types.data?.types ?? []).map((x) => [x.id, x])), [types.data])
  const asOf = types.data?.asOf ?? null
  const left = leftOf(answers)

  let body: ReactNode = null
  if (stopsAfterSpending(answers)) body = <StopWords t={t} a={answers} />
  else if (plan) {
    const fastest = fastestType(t, byId)
    const lines = bucketLines(t, plan, answers.horizon!)
    const sips = plan.buckets.map((b) => t.inType(formatInrWhole(b.monthly), t.types[b.typeId].name)).join(` ${t.and} `)
    body = (
      <>
        <p className="sh-text">{t.planLead(formatInrWhole(answers.income), formatInrWhole(answers.spending), formatInrWhole(plan.saved))}</p>
        <div className="sh-lines">
          {plan.minimumStart && <p className="sh-lines__note">{t.lineMinimum}</p>}
          {plan.loan && (
            <>
              <p className="sh-lines__lead">{t.loanFirst}</p>
              {fastest && <p className="sh-lines__note">{t.loanFastest(fastest.name, pct(fastest.pct))}</p>}
              <ul>
                <li>{t.lineLoan(formatInrWhole(plan.loan.monthly))}</li>
                {plan.loan.start > 0 && <li>{t.lineLoanStart(formatInrWhole(plan.loan.start))}</li>}
                {/* The bank's share holds while the loan is paid off and after: it goes with the first lines. */}
                {plan.bank > 0 && <li>{t.lineBank(formatInrWhole(plan.bank))}</li>}
              </ul>
              <p className="sh-lines__lead">{t.afterLoan}</p>
            </>
          )}
          <ul>
            {lines.map((l) => (
              <li key={l}>{l}</li>
            ))}
            {!plan.loan && plan.bank > 0 && <li>{t.lineBank(formatInrWhole(plan.bank))}</li>}
          </ul>
        </div>
        <div className="sh-block">
          <h4>{t.ruleTitle}</h4>
          <ul className="sh-list">
            {t.ruleLines.map((l) => (
              <li key={l}>{l}</li>
            ))}
          </ul>
        </div>

        {types.isPending ? (
          <p className="sh-help">{t.loading}</p>
        ) : (
          typesOf(plan.buckets).map((id) => <TypeSection key={id} t={t} typeId={id} byId={byId} asOf={asOf} />)
        )}

        {!types.isPending && (
          <Grow
            key={`${plan.goalType}-${answers.horizon}`}
            t={t}
            plan={plan}
            type={byId.get(plan.goalType)}
            startYears={HORIZON_YEARS[answers.horizon!]}
          />
        )}

        <Replay t={t} plan={plan} />

        <div className="sh-block">
          <h3>{t.startTitle}</h3>
          <ol className="sh-list">
            <li>{t.start1}</li>
            <li>{t.start2}</li>
            {plan.loan && <li>{t.startLoan}</li>}
            <li>{t.start3(sips)}</li>
          </ol>
        </div>

        <div className="sh-block">
          <h3>{t.termsTitle}</h3>
          <ul className="sh-list">
            {t.terms.map((l) => (
              <li key={l}>{l}</li>
            ))}
          </ul>
        </div>

        <p className="sh-foot">{t.education}</p>
        <p className="sh-foot">{t.sources}</p>
      </>
    )
  }

  return (
    <div className="sh-print">
      <section className="sh-card sh-plan" aria-labelledby="sh-plan-title">
        <h2 id="sh-plan-title" className="sh-q">
          {t.planTitle}
        </h2>
        <AnswerChips t={t} a={answers} set={set} />
        {left != null && body}
      </section>

      <div className="sh-nav sh-noprint">
        <button type="button" className="btn btn--ghost sh-btn" onClick={onBack}>
          {t.back}
        </button>
        {plan && (
          <button type="button" className="btn btn--primary sh-btn" onClick={() => window.print()}>
            {t.print}
          </button>
        )}
        <button type="button" className="btn btn--ghost sh-btn" onClick={onAgain}>
          {t.startAgain}
        </button>
      </div>
    </div>
  )
}
