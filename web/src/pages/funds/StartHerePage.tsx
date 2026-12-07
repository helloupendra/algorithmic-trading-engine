/**
 * Mutual funds → Start here (/funds), the section's first screen: short
 * questions, one a screen, for someone who knows nothing about money, and a
 * printable plan. Which questions come depends on the answers (lib/startHere.ts
 * questionsFor): nothing left after spending ends on a kind screen, a costly
 * loan comes first, "some" emergency money asks how much, and the "after a
 * fall" question is only for money kept 3 years or more. "Your plan so far"
 * fills in beside the questions (a bar at the bottom on a phone), and the
 * plan's answers stay editable in place.
 *
 * How much to put in each month comes from one fixed rule (planFor), which
 * kind of fund from one fixed table (fundTypeFor, built on AMFI's and SEBI's
 * investor education), and the funds listed under each kind from one rule the
 * API applies to every kind. Every word is in lib/startHereText.ts, in English
 * and Hinglish. Education, never advice: the strongest wording is "fits you",
 * every figure is past and says so, and mutualFunds.test.ts scans the words.
 */

import { Fragment, useMemo, useState, type FormEvent, type ReactNode } from 'react'
import { Navigate, useLocation } from 'react-router-dom'
import { formatInrWhole } from '../../lib/format'
import {
  NO_ANSWERS,
  answersFromState,
  emergencyContext,
  explorerAddress,
  leftOf,
  openingScreen,
  planFor,
  planInputOf,
  planSoFar,
  questionsFor,
  roundTo100,
  screenAfter,
  screenBefore,
  type Answers,
  type Plan,
  type Question,
  type Screen,
  type SoFarItem,
} from '../../lib/startHere'
import { START_TEXT, type Lang, type StartText } from '../../lib/startHereText'
import { FundsDisclaimer } from './FundsDisclaimer'
import {
  AmountField,
  Choices,
  PlanView,
  StopWords,
  amountOk,
  debtOptions,
  emergencyOptions,
  horizonOptions,
  questionWords,
  reactionOptions,
  type SetAnswer,
} from './StartHerePlan'
import '../data/data.css'
import './funds.css'

const LANG_KEY = 'openfno.funds.lang'

function readLang(): Lang {
  try {
    return typeof window !== 'undefined' && window.localStorage.getItem(LANG_KEY) === 'hi' ? 'hi' : 'en'
  } catch {
    return 'en'
  }
}

// ---------- "your plan so far" ----------

function soFarLine(t: StartText, item: SoFarItem): string {
  switch (item.kind) {
    case 'income':
      return t.soIncome(formatInrWhole(item.amount))
    case 'left':
      return t.soLeft(formatInrWhole(item.amount))
    case 'stop':
      return t.soStop(formatInrWhole(item.amount))
    case 'loan':
      return t.soLoan(formatInrWhole(item.amount))
    case 'emergency':
      return t.soEmergency(formatInrWhole(item.monthly), t.duration(item.months))
    case 'emergency-ready':
      return t.soEmergencyReady
    case 'goal':
      return t.soGoal(formatInrWhole(item.monthly), t.types[item.typeId].name)
    case 'both':
      return t.soBoth(formatInrWhole(item.monthly))
  }
}

/** The plan as far as the answers go: beside the questions on a wide screen, a bar at the bottom on a phone. */
function SoFar({ t, a }: { t: StartText; a: Answers }) {
  const items = planSoFar(a)
  return (
    <aside className="sh-sofar" aria-label={t.soFarTitle} aria-live="polite">
      <p className="sh-sofar__title">{t.soFarTitle}</p>
      {items.length === 0 ? (
        <p className="sh-sofar__empty">{t.soFarEmpty}</p>
      ) : (
        <ul className="sh-sofar__list">
          {items.map((item, i) => (
            <Fragment key={item.kind}>
              <li className={`sh-sofar__item sh-sofar__item--${item.kind}`}>{soFarLine(t, item)}</li>
              {/* While the loan is paid off, a small liquid start; what follows is for after it is cleared. */}
              {item.kind === 'loan' && item.start > 0 && (
                <li className="sh-sofar__item sh-sofar__item--emergency">{t.soLoanStart(formatInrWhole(item.start))}</li>
              )}
              {item.kind === 'loan' && i < items.length - 1 && <li className="sh-sofar__sub">{t.afterLoan}</li>}
            </Fragment>
          ))}
        </ul>
      )}
    </aside>
  )
}

// ---------- the questions ----------

/** "Why we ask: …", the small line under every question. */
function WhyWeAsk({ t, why }: { t: StartText; why: string }) {
  return (
    <p className="sh-why">
      <b>{t.whyAsk}</b> {why}
    </p>
  )
}

/** What the "when" question opens with: the loan first, then the emergency money. */
function horizonContext(t: StartText, a: Answers): string[] {
  const lines: string[] = []
  if (a.debt === 'yes') lines.push(t.q4Loan)
  const em = emergencyContext(a)
  if (em === 'ready') lines.push(t.q4Ready)
  else if (em === 'half') lines.push(t.q4NotReady)
  else if (em === 'all') lines.push(t.q4AllFirst)
  return lines
}

function QuestionScreen({
  t,
  a,
  q,
  set,
  go,
  onBack,
}: {
  t: StartText
  a: Answers
  q: Question
  set: SetAnswer
  go: (next: Answers) => void
  onBack: (() => void) | null
}) {
  const words = questionWords(t, q)
  const list = questionsFor(a)
  const context = q === 'horizon' ? horizonContext(t, a) : []
  const pick = <K extends Question>(key: K, v: Answers[K]) => {
    const next = { ...a, [key]: v }
    set(key, v)
    go(next)
  }
  const isAmount = q === 'income' || q === 'spending' || q === 'kept'
  const ok = isAmount && amountOk(q, a[q])
  const submit = (e: FormEvent) => {
    e.preventDefault()
    if (ok) go(a)
  }
  const left = leftOf(a)
  const back = onBack && (
    <button type="button" className="btn btn--ghost sh-btn" onClick={onBack}>
      {t.back}
    </button>
  )

  return (
    <section className="sh-card" aria-labelledby="sh-question">
      {context.map((c) => (
        <p key={c} className="sh-context">
          {c}
        </p>
      ))}
      <p className="sh-step">{t.questionOf(list.indexOf(q) + 1, list.length)}</p>
      <h2 id="sh-question" className="sh-q">
        {words.question}
      </h2>
      <WhyWeAsk t={t} why={words.why} />
      {words.help && <p className="sh-help">{words.help}</p>}
      {isAmount ? (
        <form className="sh-form" onSubmit={submit}>
          <AmountField
            key={q}
            value={a[q]}
            onValue={(v) => set(q, v)}
            label={`${words.question} (${q === 'kept' ? '₹' : t.rupeesPerMonth})`}
            example={words.example ?? ''}
            autoFocus
          />
          {q === 'spending' && left != null && left > 0 && <p className="sh-saves">{t.savesAbout(formatInrWhole(roundTo100(left)))}</p>}
          <div className="sh-nav">
            {back}
            <button type="submit" className="btn btn--primary sh-btn" disabled={!ok} aria-describedby={ok ? undefined : 'sh-to-go-on'}>
              {t.next}
            </button>
          </div>
          {!ok && (
            <p id="sh-to-go-on" className="sh-muted">
              {t.typeToGoOn}
            </p>
          )}
        </form>
      ) : (
        <>
          {q === 'debt' && <Choices options={debtOptions(t)} picked={a.debt} onPick={(v) => pick('debt', v)} />}
          {q === 'emergency' && <Choices options={emergencyOptions(t)} picked={a.emergency} onPick={(v) => pick('emergency', v)} />}
          {q === 'horizon' && <Choices options={horizonOptions(t)} picked={a.horizon} onPick={(v) => pick('horizon', v)} />}
          {q === 'reaction' && <Choices options={reactionOptions(t)} picked={a.reaction} onPick={(v) => pick('reaction', v)} />}
          {back && <div className="sh-nav">{back}</div>}
        </>
      )}
    </section>
  )
}

// ---------- the page ----------

export function StartHerePage() {
  const location = useLocation()
  const [lang, setLangState] = useState<Lang>(readLang)
  // The budget helper links here with questions 1 and 2 answered, in the link's state; it opens on the next one.
  const [answers, setAnswers] = useState<Answers>(() => answersFromState(location.state))
  const [screen, setScreen] = useState<Screen>(() => openingScreen(answersFromState(location.state)))
  const plan = useMemo<Plan | null>(() => {
    const input = planInputOf(answers)
    const result = input && planFor(input)
    return result?.kind === 'plan' ? result : null
  }, [answers])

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
  const set: SetAnswer = (q, v) => setAnswers((a) => ({ ...a, [q]: v }))
  const toTop = () => {
    if (typeof window !== 'undefined' && typeof window.scrollTo === 'function') window.scrollTo({ top: 0 })
  }
  const show = (s: Screen) => {
    setScreen(s)
    toTop()
  }
  const back = (from: Screen) => {
    const before = screenBefore(answers, from)
    if (before) show(before)
  }
  const again = () => {
    setAnswers(NO_ANSWERS)
    show('income')
  }

  let body: ReactNode
  if (screen === 'plan') {
    body = <PlanView t={t} answers={answers} set={set} plan={plan} onBack={() => back('plan')} onAgain={again} />
  } else if (screen === 'stop') {
    body = (
      <section className="sh-card" aria-labelledby="sh-question">
        <h2 id="sh-question" className="sh-q">
          {t.planTitle}
        </h2>
        <StopWords t={t} a={answers} />
        <div className="sh-nav">
          <button type="button" className="btn btn--ghost sh-btn" onClick={() => back('stop')}>
            {t.back}
          </button>
        </div>
      </section>
    )
  } else {
    const q = screen
    const onBack = screenBefore(answers, q) ? () => back(q) : null
    body = (
      <div className="sh-ask">
        <QuestionScreen key={q} t={t} a={answers} q={q} set={set} go={(next) => show(screenAfter(next, q))} onBack={onBack} />
        <SoFar t={t} a={answers} />
      </div>
    )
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
