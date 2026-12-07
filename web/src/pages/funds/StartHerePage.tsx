/**
 * Mutual funds → Start here (/funds), the section's first screen: five
 * questions, one a screen, for someone who knows nothing about money, and a
 * printable plan. How much to put in each month comes from one fixed rule
 * (lib/startHere.ts planFor), which kind of fund from one fixed table
 * (fundTypeFor, built on AMFI's and SEBI's investor education), and the funds
 * listed under each kind from one rule the API applies to every kind.
 *
 * Every word is in lib/startHereText.ts, in English and Hinglish. Education,
 * never advice: the strongest wording is "fits you", every figure is past and
 * says so, and mutualFunds.test.ts scans this page's words.
 */

import { useState, type FormEvent, type ReactNode } from 'react'
import { Link, Navigate, useLocation } from 'react-router-dom'
import { useMutualFundTypeFunds, useMutualFundTypes } from '../../lib/queries'
import { formatInrWhole } from '../../lib/format'
import { readAmount } from '../../lib/fundCalc'
import { reportHref, type MutualFundType } from '../../lib/mutualFunds'
import {
  HORIZON_YEARS,
  explorerAddress,
  growthRate,
  lowestOfLakh,
  planFor,
  planGrowth,
  type Bucket,
  type Emergency,
  type Horizon,
  type PlanResult,
  type Reaction,
  type StartTypeId,
} from '../../lib/startHere'
import { START_TEXT, monthYear, type Lang, type StartText } from '../../lib/startHereText'
import { QueryBoundary } from '../../components/ui'
import { FundsDisclaimer } from './FundsDisclaimer'
import '../data/data.css'
import './funds.css'

type Step = 'income' | 'spending' | 'emergency' | 'horizon' | 'reaction' | 'plan' | 'stop'

const QUESTIONS: Step[] = ['income', 'spending', 'emergency', 'horizon', 'reaction']
const PREVIOUS: Partial<Record<Step, Step>> = {
  spending: 'income',
  emergency: 'spending',
  horizon: 'emergency',
  reaction: 'horizon',
  plan: 'reaction',
  stop: 'spending',
}

const LANG_KEY = 'openfno.funds.lang'

function readLang(): Lang {
  try {
    return typeof window !== 'undefined' && window.localStorage.getItem(LANG_KEY) === 'hi' ? 'hi' : 'en'
  } catch {
    return 'en'
  }
}

const pct = (v: number) => `${v.toFixed(1)}%`

/** The plan's buckets in the order they are shown, one section per kind of fund. */
function typesOf(buckets: Bucket[]): StartTypeId[] {
  return [...new Set(buckets.map((b) => b.typeId))]
}

// ---------- the questions ----------

function Choice({ label, example, picked, onPick }: { label: string; example?: string; picked: boolean; onPick: () => void }) {
  return (
    <button type="button" className="sh-choice" aria-pressed={picked} onClick={onPick}>
      {label}
      {example && <small>{example}</small>}
    </button>
  )
}

function Screen({
  t,
  step,
  question,
  help,
  onBack,
  children,
}: {
  t: StartText
  step: Step
  question: string
  help?: string
  onBack?: () => void
  children: ReactNode
}) {
  const n = QUESTIONS.indexOf(step) + 1
  return (
    <section className="sh-card" aria-labelledby="sh-question">
      {n > 0 && <p className="sh-step">{t.questionOf(n, QUESTIONS.length)}</p>}
      <h2 id="sh-question" className="sh-q">
        {question}
      </h2>
      {help && <p className="sh-help">{help}</p>}
      {children}
      {onBack && (
        <div className="sh-nav">
          <button type="button" className="btn btn--ghost sh-btn" onClick={onBack}>
            {t.back}
          </button>
        </div>
      )}
    </section>
  )
}

function AmountQuestion({
  t,
  step,
  question,
  help,
  text,
  onText,
  onBack,
  onNext,
  below,
}: {
  t: StartText
  step: Step
  question: string
  help: string
  text: string
  onText: (v: string) => void
  onBack?: () => void
  onNext: () => void
  below?: ReactNode
}) {
  const amount = readAmount(text)
  const ok = amount != null && (step === 'spending' ? amount >= 0 : amount > 0)
  const submit = (e: FormEvent) => {
    e.preventDefault()
    if (ok) onNext()
  }
  return (
    <section className="sh-card" aria-labelledby="sh-question">
      <p className="sh-step">{t.questionOf(QUESTIONS.indexOf(step) + 1, QUESTIONS.length)}</p>
      <h2 id="sh-question" className="sh-q">
        {question}
      </h2>
      <p className="sh-help">{help}</p>
      <form className="sh-form" onSubmit={submit}>
        <label className="sh-amount-field">
          <span className="sh-rupee" aria-hidden="true">
            ₹
          </span>
          <input
            className="field__input sh-amount"
            inputMode="numeric"
            autoFocus
            value={text}
            onChange={(e) => onText(e.target.value)}
            placeholder="50,000"
            aria-label={`${question} (${t.rupeesPerMonth})`}
            aria-invalid={text.trim() !== '' && !ok}
          />
        </label>
        {text.trim() !== '' && !ok && <p className="sh-help sh-warn">{t.typeAmount}</p>}
        {below}
        <div className="sh-nav">
          {onBack && (
            <button type="button" className="btn btn--ghost sh-btn" onClick={onBack}>
              {t.back}
            </button>
          )}
          <button type="submit" className="btn btn--primary sh-btn" disabled={!ok}>
            {t.next}
          </button>
        </div>
      </form>
    </section>
  )
}

// ---------- the plan ----------

function bucketLines(t: StartText, plan: Extract<PlanResult, { kind: 'plan' }>): string[] {
  const name = (id: StartTypeId) => t.types[id].name
  const lines: string[] = []
  for (const b of plan.buckets) {
    const amount = formatInrWhole(b.monthly)
    if (b.kind === 'emergency') {
      lines.push(t.lineEmergency(amount, formatInrWhole(b.target), t.months(b.months)))
      if (plan.emergencyHeld > 0) lines.push(t.lineEmergencyHeld(formatInrWhole(plan.emergencyHeld), formatInrWhole(plan.emergencyTarget)))
    } else if (b.kind === 'both') lines.push(t.lineBoth(amount))
    else if (b.typeId === 'liquid' && plan.buckets.length === 1 && plan.goalType === 'liquid') lines.push(t.lineWithinYear(amount))
    else lines.push(t.lineGoal(amount, name(b.typeId)))
  }
  if (plan.afterTarget) lines.push(t.lineAfter(formatInrWhole(plan.afterTarget.monthly), name(plan.afterTarget.typeId)))
  if (plan.bank > 0) lines.push(t.lineBank(formatInrWhole(plan.bank)))
  return lines
}

function TypeFunds({ t, typeId }: { t: StartText; typeId: StartTypeId }) {
  const funds = useMutualFundTypeFunds(typeId, 3)
  return (
    <div className="sh-block">
      <h4>{t.fundsTitle}</h4>
      <p className="sh-rule">{t.fundsRule}</p>
      <QueryBoundary query={funds}>
        {(d) =>
          d.rows.length === 0 ? (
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
                    {d.rows.map((r, i) => (
                      <tr key={r.schemeCode}>
                        <td className="mf-wrap">
                          <Link to={reportHref(r.schemeCode)}>{r.schemeName}</Link>
                          {i === 0 && r.terPct != null && <span className="sh-tag">{t.lowestCost}</span>}
                        </td>
                        <td className="r num">{r.terPct == null ? t.notKnown : `${r.terPct.toFixed(2)}%`}</td>
                        <td className="r num">{r.return5yPct == null ? t.notKnown : pct(r.return5yPct)}</td>
                        <td className="r num">{t.years(r.ageYears)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
              <p className="sh-muted">
                {t.fundsCount(d.rows.length, d.matching, d.funds)} {t.fundsNotPicks}
              </p>
            </>
          )
        }
      </QueryBoundary>
    </div>
  )
}

function TypeSection({ t, typeId, type }: { t: StartText; typeId: StartTypeId; type: MutualFundType | undefined }) {
  const text = t.types[typeId]
  const s = type?.stats ?? null
  const since = monthYear(s?.worstFallFrom ?? '2016-01-01')
  return (
    <section className="sh-type" aria-label={t.forType(text.name)}>
      <h3>{t.forType(text.name)}</h3>

      <TypeFunds t={t} typeId={typeId} />

      <div className="sh-block">
        <h4>{t.whyTitle}</h4>
        <ul className="sh-list">
          {text.why.map((w) => (
            <li key={w}>{w}</li>
          ))}
        </ul>
      </div>

      <div className="sh-block">
        <h4>{t.wrongTitle}</h4>
        <p className="sh-text">{text.wrong}</p>
        {s?.worstFallPct != null && (
          <p className="sh-text">{t.lowestPoint(formatInrWhole(100_000), formatInrWhole(lowestOfLakh(s.worstFallPct)), since)}</p>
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
            {s.worstFallPct != null && (
              <p className="sh-text">{t.fellLine(pct(s.worstFallPct), since, s.worstFallFunds, monthYear(s.worstFallAliveBefore))}</p>
            )}
            <p className="sh-muted">
              {t.middleFund} {t.pastNote}
            </p>
          </>
        )}
      </div>
    </section>
  )
}

function PlanView({
  t,
  plan,
  income,
  spending,
  horizon,
  onBack,
  onAgain,
}: {
  t: StartText
  plan: Extract<PlanResult, { kind: 'plan' }>
  income: number
  spending: number
  horizon: Horizon
  onBack: () => void
  onAgain: () => void
}) {
  const types = useMutualFundTypes()
  const byId = new Map((types.data?.types ?? []).map((x) => [x.id, x]))
  const lines = bucketLines(t, plan)

  // What the goal's money could grow to at its type's past middle rate, over the years question 4 stands for.
  const years = HORIZON_YEARS[horizon]
  const goalStats = byId.get(plan.goalType)?.stats ?? null
  const rate = goalStats ? growthRate(years, goalStats.median5yPct, goalStats.median10yPct) : null
  const growth = rate ? planGrowth(plan, years, rate.pct) : null
  const thousands = (v: number) => formatInrWhole(Math.round(v / 1000) * 1000)
  const paid = growth
    ? [growth.first, ...(growth.then ? [growth.then] : [])]
        .filter((p) => p.months > 0 && p.monthly > 0)
        .map((p) => t.growPaid(formatInrWhole(p.monthly), t.months(p.months)))
        .join(`, ${t.growThen} `)
    : ''

  const sips = plan.buckets.map((b) => t.inType(formatInrWhole(b.monthly), t.types[b.typeId].name)).join(` ${t.and} `)

  return (
    <div className="sh-print">
      <section className="sh-card sh-plan" aria-labelledby="sh-plan-title">
        <h2 id="sh-plan-title" className="sh-q">
          {t.planTitle}
        </h2>
        <p className="sh-text">{t.planLead(formatInrWhole(income), formatInrWhole(spending), formatInrWhole(plan.saved))}</p>
        <ul className="sh-lines">
          {lines.map((l) => (
            <li key={l}>{l}</li>
          ))}
        </ul>
        <div className="sh-block">
          <h4>{t.ruleTitle}</h4>
          <ul className="sh-list">
            {t.ruleLines.map((l) => (
              <li key={l}>{l}</li>
            ))}
          </ul>
        </div>

        {typesOf(plan.buckets).map((id) => (
          <TypeSection key={id} t={t} typeId={id} type={byId.get(id)} />
        ))}

        {growth?.invested !== 0 && (
          <div className="sh-block">
            <h3>{t.growTitle}</h3>
            {types.isPending ? (
              <p className="sh-help">{t.loading}</p>
            ) : growth == null || rate == null ? (
              <p className="sh-help">{t.growNoRate}</p>
            ) : (
              <>
                <p className="sh-line">{t.growLine(t.types[plan.goalType].name, t.years(years), thousands(growth.value))}</p>
                <p className="sh-text">
                  {t.growHow(paid, formatInrWhole(growth.invested), pct(rate.pct), t.years(rate.overYears), thousands(growth.value))}
                </p>
                <p className="sh-muted">{t.pastNote}</p>
              </>
            )}
          </div>
        )}

        <div className="sh-block">
          <h3>{t.startTitle}</h3>
          <ol className="sh-list">
            <li>{t.start1}</li>
            <li>{t.start2}</li>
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
      </section>

      <div className="sh-nav sh-noprint">
        <button type="button" className="btn btn--ghost sh-btn" onClick={onBack}>
          {t.back}
        </button>
        <button type="button" className="btn btn--primary sh-btn" onClick={() => window.print()}>
          {t.print}
        </button>
        <button type="button" className="btn btn--ghost sh-btn" onClick={onAgain}>
          {t.startAgain}
        </button>
      </div>
    </div>
  )
}

// ---------- the page ----------

export function StartHerePage() {
  const location = useLocation()
  const [lang, setLangState] = useState<Lang>(readLang)
  const [step, setStep] = useState<Step>('income')
  const [incomeText, setIncomeText] = useState('')
  const [spendingText, setSpendingText] = useState('')
  const [emergency, setEmergency] = useState<Emergency | null>(null)
  const [horizon, setHorizon] = useState<Horizon | null>(null)
  const [reaction, setReaction] = useState<Reaction | null>(null)

  const explorer = explorerAddress(location.search)
  if (explorer) return <Navigate to={explorer} replace />

  const t = START_TEXT[lang]
  const setLang = (next: Lang) => {
    setLangState(next)
    try {
      window.localStorage.setItem(LANG_KEY, next)
    } catch {
      // A browser that keeps nothing still switches for this visit.
    }
  }

  const income = readAmount(incomeText) ?? 0
  const spending = readAmount(spendingText) ?? 0
  const back = () => setStep((s) => PREVIOUS[s] ?? 'income')
  const again = () => {
    setIncomeText('')
    setSpendingText('')
    setEmergency(null)
    setHorizon(null)
    setReaction(null)
    setStep('income')
  }
  const plan =
    emergency && horizon && reaction
      ? planFor({ income, spending, emergency, horizon, reaction })
      : planFor({
          income,
          spending,
          emergency: 'none',
          horizon: '5y-plus',
          reaction: 'wait',
        })
  const surplus = income - spending

  let body: ReactNode
  switch (step) {
    case 'income':
      body = (
        <AmountQuestion
          t={t}
          step="income"
          question={t.q1}
          help={t.q1Help}
          text={incomeText}
          onText={setIncomeText}
          onNext={() => setStep('spending')}
        />
      )
      break
    case 'spending':
      body = (
        <AmountQuestion
          t={t}
          step="spending"
          question={t.q2}
          help={t.q2Help}
          text={spendingText}
          onText={setSpendingText}
          onBack={back}
          onNext={() => setStep(plan.kind === 'stop' ? 'stop' : 'emergency')}
          below={
            readAmount(spendingText) != null && surplus > 0 ? (
              <p className="sh-saves">{t.savesAbout(formatInrWhole(Math.round(surplus / 100) * 100))}</p>
            ) : null
          }
        />
      )
      break
    case 'stop':
      body = (
        <Screen
          t={t}
          step="stop"
          question={plan.kind === 'stop' && plan.reason === 'too-little' ? t.tinyTitle(formatInrWhole(Math.max(0, surplus))) : t.stopTitle}
          onBack={back}
        >
          <p className="sh-text">{t.stopLead}</p>
          <ul className="sh-list">
            {t.stopSteps.map((s) => (
              <li key={s}>{s}</li>
            ))}
          </ul>
          <p className="sh-text">{t.stopAgain}</p>
        </Screen>
      )
      break
    case 'emergency':
      body = (
        <Screen t={t} step="emergency" question={t.q3} onBack={back}>
          <div className="sh-choices">
            {(
              [
                ['none', t.q3None],
                ['some', t.q3Some],
                ['enough', t.q3Enough],
              ] as const
            ).map(([key, label]) => (
              <Choice
                key={key}
                label={label}
                picked={emergency === key}
                onPick={() => {
                  setEmergency(key)
                  setStep('horizon')
                }}
              />
            ))}
          </div>
        </Screen>
      )
      break
    case 'horizon':
      body = (
        <Screen t={t} step="horizon" question={t.q4} onBack={back}>
          <div className="sh-choices">
            {(
              [
                ['within-1y', t.q4Within1, t.q4Within1Example],
                ['1-3y', t.q4OneToThree, t.q4OneToThreeExample],
                ['3-5y', t.q4ThreeToFive, t.q4ThreeToFiveExample],
                ['5y-plus', t.q4FivePlus, t.q4FivePlusExample],
              ] as const
            ).map(([key, label, example]) => (
              <Choice
                key={key}
                label={label}
                example={example}
                picked={horizon === key}
                onPick={() => {
                  setHorizon(key)
                  setStep('reaction')
                }}
              />
            ))}
          </div>
        </Screen>
      )
      break
    case 'reaction':
      body = (
        <Screen t={t} step="reaction" question={t.q5} onBack={back}>
          <div className="sh-choices">
            {(
              [
                ['take-out', t.q5Out],
                ['wait', t.q5Wait],
                ['put-more', t.q5More],
              ] as const
            ).map(([key, label]) => (
              <Choice
                key={key}
                label={label}
                picked={reaction === key}
                onPick={() => {
                  setReaction(key)
                  setStep('plan')
                }}
              />
            ))}
          </div>
        </Screen>
      )
      break
    case 'plan':
      body =
        plan.kind === 'plan' && horizon ? (
          <PlanView t={t} plan={plan} income={income} spending={spending} horizon={horizon} onBack={back} onAgain={again} />
        ) : null
      break
  }

  return (
    <div className="page data-page funds-page sh">
      <header className="page__header sh-noprint">
        <div>
          <h1 className="page__title">{t.title}</h1>
          <p className="page__subtitle">{t.intro}</p>
        </div>
        <div className="seg" role="group" aria-label={t.language}>
          <button type="button" className="seg__btn" aria-pressed={lang === 'en'} onClick={() => setLang('en')}>
            {t.english}
          </button>
          <button type="button" className="seg__btn" aria-pressed={lang === 'hi'} onClick={() => setLang('hi')}>
            {t.hinglish}
          </button>
        </div>
      </header>

      {body}

      <div className="sh-noprint">
        <FundsDisclaimer />
      </div>
    </div>
  )
}
