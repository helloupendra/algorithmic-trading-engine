/**
 * Strategy Lab — the editor, for a new strategy (/research/strategy-lab/new) and a
 * saved one (/research/strategy-lab/:id).
 *
 * Top to bottom, the way the owner works: write the rules in his own words
 * and press "Read it", see how the desk understood them (the words, and every
 * assumption highlighted), then the form with every rule, which he can change
 * or add to, with the indicators and fields beside it. "Check" asks the
 * server; its errors land next to the fields they name. Then the period,
 * bounded by the dates that have option data, and Save or Run.
 *
 * The form is the source of truth: "Read it" fills it, Save stores it with
 * the words, Run sends it. Leaving with unsaved changes asks first; the
 * console's router cannot hold a click on the top bar, so a closing or
 * reloading tab is caught by the browser's own prompt.
 */

import { useEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useNavigate, useParams } from 'react-router-dom'
import { Badge, InlineError, Loading, Panel } from '../../components/ui'
import { useViewOnly, writeProps } from '../../lib/auth'
import { DateField } from '../../components/DateField'
import { IconFlask, IconPlay, IconTrash } from '../../components/icons'
import { formatNumber } from '../../lib/format'
import {
  LAB_TEXT_PLACEHOLDER,
  assumptionText,
  checkForm,
  checkPeriod,
  clampPeriod,
  defaultSpec,
  formToSpec,
  insertAt,
  issuesFromFailure,
  lastDays,
  normalizeSpec,
  readLabErrors,
  runnableRange,
  specToForm,
  wordsList,
  type LabForm,
  type LabIssue,
  type LabRange,
} from '../../lib/lab'
import { formatDayWithYear } from '../backtesting/readings'
import { InsertTargetContext, type InsertTarget } from './insertTarget'
import { ReferencePanel, type InsertOutcome } from './ReferencePanel'
import { SpecForm, type SetField } from './SpecForm'
import { useDeleteLabStrategy, useLabCheck, useLabCoverage, useLabParse, useLabStrategy, useSaveLabStrategy, useStartLabRun } from './useLab'
import '../backtesting/backtesting.css'
import './lab.css'

/** What the run report hands the editor for "Edit and run again". */
export interface LabCarried {
  spec?: unknown
  from?: string
  to?: string
}

function readCarried(state: unknown): LabCarried {
  const s = state && typeof state === 'object' ? (state as Record<string, unknown>) : {}
  return {
    spec: s.spec ?? undefined,
    from: typeof s.from === 'string' ? s.from : undefined,
    to: typeof s.to === 'string' ? s.to : undefined,
  }
}

/** The form and words as one string, to tell saved from changed. */
const snapshot = (text: string, form: LabForm) => JSON.stringify({ text: text.trim(), spec: formToSpec(form) })
const formKey = (form: LabForm) => JSON.stringify(formToSpec(form))

interface Reading {
  words: string[]
  assumptions: string[]
}

export function LabEditorPage() {
  const { id: idParam } = useParams()
  const id = idParam != null && /^\d+$/.test(idParam) ? Number(idParam) : null
  const navigate = useNavigate()
  const location = useLocation()
  // Read once: the state of the visit that opened the page.
  const [carried] = useState(() => readCarried(location.state))

  const strategy = useLabStrategy(id)
  const parse = useLabParse()
  const check = useLabCheck()
  const save = useSaveLabStrategy()
  const start = useStartLabRun()
  const remove = useDeleteLabStrategy()
  // A view-only account reads a saved strategy here; nothing it types is kept or run.
  const viewOnly = useViewOnly()

  const [text, setText] = useState('')
  const [form, setForm] = useState<LabForm>(() => specToForm(carried.spec ? normalizeSpec(carried.spec) : defaultSpec()))
  /** What Save last stored (or the empty start), to tell when there is something unsaved. */
  const [saved, setSaved] = useState(() => snapshot('', specToForm(defaultSpec())))
  /** The form as "Read it" or the load last filled it, to tell when the owner has changed it since. */
  const [filled, setFilled] = useState(() => formKey(specToForm(defaultSpec())))
  const [reading, setReading] = useState<Reading | null>(null)
  const [checked, setChecked] = useState<{ ok: boolean; words: string[] } | null>(null)
  const [serverIssues, setServerIssues] = useState<LabIssue[]>([])
  /** Which answer the server issues came from: "Read it" shows its own beside the words. */
  const [issueSource, setIssueSource] = useState<'parse' | 'check' | 'run'>('check')
  /** Client issues show once the owner has asked for a check, a save or a run, not while he types the first line. */
  const [attempted, setAttempted] = useState(false)
  const [period, setPeriod] = useState<Partial<LabRange>>({ from: carried.from, to: carried.to })
  /** The saved strategy the page holds; set before the first save moves a new one to its own address, so it is not loaded again. */
  const [loadedId, setLoadedId] = useState<number | null>(null)
  const checkRef = useRef<HTMLDivElement | null>(null)

  // A saved strategy fills the page once per id, so a refetch never lands on top of edits.
  useEffect(() => {
    if (id == null || !strategy.data || loadedId === id) return
    setLoadedId(id)
    const savedForm = specToForm(normalizeSpec(strategy.data.spec))
    if (strategy.data.name) savedForm.name = strategy.data.name
    const shown = carried.spec ? specToForm(normalizeSpec(carried.spec)) : savedForm
    const savedText = strategy.data.text ?? ''
    setText(savedText)
    setForm(shown)
    setSaved(snapshot(savedText, savedForm))
    setFilled(formKey(shown))
  }, [id, strategy.data, carried.spec, loadedId])

  const dirty = !viewOnly && snapshot(text, form) !== saved
  useEffect(() => {
    if (!dirty) return
    const warn = (e: BeforeUnloadEvent) => {
      e.preventDefault()
      e.returnValue = ''
    }
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [dirty])

  const set: SetField = (key, value) => setForm((f) => ({ ...f, [key]: value }))

  // The period: bounded by the dates with option data for the chosen index.
  const coverage = useLabCoverage(form.underlying)
  const range = useMemo(
    () => (coverage.isPlaceholderData ? null : runnableRange(coverage.data)),
    [coverage.data, coverage.isPlaceholderData],
  )
  useEffect(() => {
    if (!range) return
    setPeriod((p) => {
      const next = clampPeriod(p, range)
      return next.from === p.from && next.to === p.to ? p : next
    })
  }, [range])
  const from = period.from ?? ''
  const to = period.to ?? ''

  const clientIssues = useMemo(() => checkForm(form), [form])
  const noOverlap = !!coverage.data && !coverage.isPlaceholderData && !range
  const periodIssues = noOverlap
    ? [{ field: 'period', message: `No dates have both index and option minutes for ${form.underlying} yet, so it cannot run.` }]
    : checkPeriod(from, to, range)
  const shownIssues = useMemo(() => [...(attempted ? clientIssues : []), ...serverIssues], [attempted, clientIssues, serverIssues])
  const saveBlocked = clientIssues.some((i) => i.blocksSave)
  const runBlocked = clientIssues.length > 0 || periodIssues.length > 0

  // The box the reference panel writes into: the last expression box clicked.
  const target = useRef<InsertTarget | null>(null)
  const register = useMemo(() => (t: InsertTarget) => {
    target.current = t
  }, [])
  function insert(write: string): InsertOutcome {
    const t = target.current
    if (t && t.el.isConnected) {
      const value = t.el.value
      const startAt = t.el.selectionStart ?? value.length
      const endAt = t.el.selectionEnd ?? startAt
      const next = insertAt(value, startAt, endAt, write)
      t.apply(next.value)
      requestAnimationFrame(() => {
        t.el.focus()
        t.el.setSelectionRange(next.caret, next.caret)
      })
      return { done: 'inserted', into: t.label }
    }
    if (navigator.clipboard) {
      void navigator.clipboard.writeText(write).catch(() => {})
      return { done: 'copied' }
    }
    return { done: 'none' }
  }

  function readIt() {
    if (!text.trim()) return
    if (formKey(form) !== filled && !window.confirm('Replace the form with what the desk reads from your words? Changes you made in the form will be lost.')) return
    parse.mutate(text, {
      onSuccess: (res) => {
        setReading({ words: wordsList(res.words), assumptions: (Array.isArray(res.assumptions) ? res.assumptions : []).map(assumptionText) })
        setIssueSource('parse')
        setServerIssues(readLabErrors(res.errors))
        setChecked(null)
        if (res.spec) {
          const next = specToForm(normalizeSpec(res.spec))
          if (!next.name.trim()) next.name = form.name
          setForm(next)
          setFilled(formKey(next))
        }
      },
      onError: (error) => {
        setReading(null)
        setIssueSource('parse')
        setServerIssues(issuesFromFailure(error))
      },
    })
  }

  function runCheck() {
    setAttempted(true)
    check.mutate(formToSpec(form), {
      onSuccess: (res) => {
        setChecked({ ok: !!res.ok, words: wordsList(res.words) })
        setIssueSource('check')
        setServerIssues(readLabErrors(res.errors))
        requestAnimationFrame(() => checkRef.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }))
      },
      onError: (error) => {
        setChecked(null)
        setIssueSource('check')
        setServerIssues(issuesFromFailure(error))
      },
    })
  }

  function runSave() {
    setAttempted(true)
    if (saveBlocked) return
    const body = { name: form.name.trim(), text, spec: formToSpec(form) }
    save.mutate(
      { id, body },
      {
        onSuccess: (savedId) => {
          setSaved(snapshot(text, form))
          if (id == null) {
            setLoadedId(savedId)
            navigate(`/research/strategy-lab/${savedId}`, { replace: true })
          }
        },
      },
    )
  }

  function runNow() {
    setAttempted(true)
    if (runBlocked) return
    start.mutate(
      { strategyId: id, name: form.name.trim(), spec: formToSpec(form), from, to },
      {
        onSuccess: (res) => navigate(`/research/strategy-lab/runs/${res.id}`),
        onError: (error) => {
          setIssueSource('run')
          setServerIssues(issuesFromFailure(error))
          requestAnimationFrame(() => checkRef.current?.scrollIntoView({ behavior: 'smooth', block: 'nearest' }))
        },
      },
    )
  }

  function confirmDelete() {
    if (id == null) return
    if (window.confirm(`Delete "${form.name || 'this strategy'}"? Its runs stay in the list. This cannot be undone.`)) {
      remove.mutate(id, { onSuccess: () => navigate('/research/strategy-lab') })
    }
  }

  const leave = (e: React.MouseEvent) => {
    if (dirty && !window.confirm('Leave without saving your changes?')) e.preventDefault()
  }

  if (idParam != null && id == null) {
    return (
      <div className="page">
        <InlineError error={new Error('That is not a strategy id.')} />
        <Link to="/research/strategy-lab">Back to the Strategy Lab</Link>
      </div>
    )
  }
  if (id != null && loadedId !== id && !strategy.isError) return <Loading label="Opening the strategy…" />
  if (id != null && loadedId !== id && strategy.isError) {
    return (
      <div className="page">
        <InlineError error={strategy.error} />
        <Link to="/research/strategy-lab">Back to the Strategy Lab</Link>
      </div>
    )
  }

  const runReasons = [
    ...clientIssues.map((i) => i.message),
    ...periodIssues.map((i) => i.message),
  ]

  return (
    <div className="page">
      <header className="page__header">
        <div>
          <h1 className="page__title">{form.name.trim() || (id == null ? 'New strategy' : 'Strategy')}</h1>
          <p className="page__subtitle">
            Write the rules in your own words, see how the desk read them, change any rule or add an indicator, pick a period and run it
            on real minute data. Buy only: every trade buys a call or a put.
          </p>
        </div>
        <div className="run-card__actions">
          <Link className="btn btn--ghost btn--sm" to="/research/strategy-lab" onClick={leave}>
            Back to the Strategy Lab
          </Link>
          {id != null && (
            <button type="button" className="btn btn--ghost btn--sm" {...writeProps(viewOnly, remove.isPending)} onClick={confirmDelete}>
              <IconTrash style={{ width: 13, height: 13 }} /> {remove.isPending ? 'Deleting…' : 'Delete'}
            </button>
          )}
        </div>
      </header>
      {remove.isError && <InlineError error={remove.error} />}

      <Panel title="Write the strategy in your words">
        <label className="field__label" htmlFor="sl-text" style={{ display: 'block', marginBottom: 6 }}>
          The rules, as you would tell a trader
        </label>
        <textarea
          id="sl-text"
          className="field__input sl-text"
          value={text}
          placeholder={LAB_TEXT_PLACEHOLDER}
          onChange={(e) => setText(e.target.value)}
        />
        <div className="sl-read-row">
          <button type="button" className="btn btn--primary" {...writeProps(viewOnly, !text.trim() || parse.isPending)} onClick={readIt}>
            {parse.isPending ? 'Reading…' : 'Read it'}
          </button>
          <span className="field__help">
            {parse.isPending
              ? 'The desk is reading your words; this can take up to two minutes.'
              : 'The desk turns your words into the form below. Nothing runs until you press Run.'}
          </span>
        </div>
        {reading && (
          <div className="sl-reading">
            {reading.words.length > 0 && (
              <div>
                <h3 className="sl-subhead">How the desk understood it</h3>
                <ul className="sl-words">
                  {reading.words.map((w, i) => (
                    <li key={i}>{w}</li>
                  ))}
                </ul>
              </div>
            )}
            {reading.assumptions.length > 0 && (
              <div>
                <h3 className="sl-subhead">What it assumed (your words did not say)</h3>
                <ul className="sl-assumptions">
                  {reading.assumptions.map((a, i) => (
                    <li key={i}>{a}</li>
                  ))}
                </ul>
              </div>
            )}
            {serverIssues.length > 0 && (
              <div className="alert alert--error alert--stack" role="alert">
                <span>
                  <b>Some of it could not be read.</b> Each problem is also shown at its field below.
                </span>
                <ul className="sl-reasons" style={{ color: 'inherit' }}>
                  {serverIssues.map((i, n) => (
                    <li key={n}>
                      {i.field ? <span className="mono">{i.field}: </span> : null}
                      {i.message}
                    </li>
                  ))}
                </ul>
              </div>
            )}
            <p className="small-note" style={{ margin: 0 }}>
              The form below now holds what the desk read. Change anything there; your words stay as you wrote them.
            </p>
          </div>
        )}
        {parse.isError && !reading && <div style={{ marginTop: 10 }}><InlineError error={parse.error} /></div>}
      </Panel>

      <InsertTargetContext.Provider value={register}>
        <div className="sl-layout">
          <SpecForm form={form} set={set} issues={shownIssues} />
          <ReferencePanel onInsert={insert} />
        </div>
      </InsertTargetContext.Provider>

      {(checked || (issueSource !== 'parse' && serverIssues.length > 0)) && (
        <div ref={checkRef}>
          <Panel
            title={
              <>
                <IconFlask /> {issueSource === 'run' ? 'Why the run did not start' : 'The check'}
              </>
            }
            actions={checked && issueSource === 'check' ? checked.ok ? <Badge tone="pos">Ready to run</Badge> : <Badge tone="neg">Needs changes</Badge> : null}
          >
            {checked && checked.words.length > 0 && (
              <>
                <h3 className="sl-subhead">The rules in words</h3>
                <ul className="sl-words">
                  {checked.words.map((w, i) => (
                    <li key={i}>{w}</li>
                  ))}
                </ul>
              </>
            )}
            {serverIssues.length > 0 && (
              <>
                <h3 className="sl-subhead" style={{ marginTop: 12 }}>
                  What to change ({formatNumber(serverIssues.length)})
                </h3>
                <ul className="sl-reasons" style={{ fontSize: 13, color: 'var(--neg)' }}>
                  {serverIssues.map((i, n) => (
                    <li key={n}>
                      {i.field ? <span className="mono muted">{i.field}: </span> : null}
                      {i.message}
                    </li>
                  ))}
                </ul>
              </>
            )}
            {checked?.ok && serverIssues.length === 0 && <p className="small-note">The server read every rule. Pick the period and run it.</p>}
          </Panel>
        </div>
      )}

      <Panel title="Period">
        <p className="sl-section-hint">
          {coverage.isPending
            ? `Looking up the dates that have ${form.underlying} data…`
            : coverage.isError
              ? 'The dates with data could not be read.'
              : coverage.data && !coverage.isPlaceholderData
                ? `${coverage.data.underlying || form.underlying}: index minutes ${formatDayWithYear(coverage.data.indexFrom)} to ${formatDayWithYear(coverage.data.indexTo)}, option minutes ${formatDayWithYear(coverage.data.optionsFrom)} to ${formatDayWithYear(coverage.data.optionsTo)}${coverage.data.sessions != null ? ` · ${formatNumber(coverage.data.sessions)} sessions` : ''}. A run stays where both exist.`
                : `Looking up the dates that have ${form.underlying} data…`}
        </p>
        {coverage.isError && <InlineError error={coverage.error} />}
        <div className="sl-period">
          <div className="field">
            <label className="field__label" htmlFor="sl-from">
              From
            </label>
            <DateField id="sl-from" value={from} min={range?.from} max={range?.to} disabled={!range} onChange={(v) => setPeriod((p) => ({ ...p, from: v }))} />
          </div>
          <div className="field">
            <label className="field__label" htmlFor="sl-to">
              To
            </label>
            <DateField id="sl-to" value={to} min={range?.from} max={range?.to} disabled={!range} onChange={(v) => setPeriod((p) => ({ ...p, to: v }))} />
          </div>
          {range && (
            <div className="seg seg--wrap" role="group" aria-label="Quick periods">
              {(
                [
                  ['Last month', 30],
                  ['3 months', 91],
                  ['1 year', 365],
                ] as const
              ).map(([label, days]) => (
                <button key={label} type="button" className="seg__btn" onClick={() => setPeriod(lastDays(range, days))}>
                  {label}
                </button>
              ))}
              <button type="button" className="seg__btn" onClick={() => setPeriod(range)}>
                All
              </button>
            </div>
          )}
        </div>
        {(noOverlap || ((attempted || from || to) && periodIssues.length > 0 && range)) && (
          <p className="sl-issue" style={{ marginTop: 8 }}>
            {periodIssues[0].message}
          </p>
        )}
      </Panel>

      {save.isError && <InlineError error={save.error} />}

      <div className="sl-actions">
        <span className="sl-actions__state">
          {dirty ? <b>Unsaved changes</b> : id != null ? 'Saved' : 'Not saved yet'}
          {attempted && clientIssues.length > 0 && (
            <>
              {' · '}
              {formatNumber(clientIssues.length)} {clientIssues.length === 1 ? 'thing' : 'things'} to fix in the form
            </>
          )}
        </span>
        <button type="button" className="btn btn--sm" {...writeProps(viewOnly, check.isPending)} onClick={runCheck}>
          {check.isPending ? 'Checking…' : 'Check'}
        </button>
        <button type="button" className="btn btn--sm" {...writeProps(viewOnly, save.isPending || (attempted && saveBlocked), saveBlocked ? 'Give it a name and fix the numbers marked in the form' : 'Keep this strategy in the list')} onClick={runSave}>
          {save.isPending ? 'Saving…' : 'Save'}
        </button>
        <button
          type="button"
          className="btn btn--primary btn--sm"
          {...writeProps(
            viewOnly,
            start.isPending || (attempted && runBlocked),
            runBlocked ? runReasons[0] : `Run on ${formatDayWithYear(from)} to ${formatDayWithYear(to)}`,
          )}
          onClick={runNow}
        >
          <IconPlay style={{ width: 13, height: 13 }} /> {start.isPending ? 'Starting…' : 'Run'}
        </button>
      </div>
      {attempted && runBlocked && (
        <ul className="sl-reasons" aria-label="Why Run is waiting">
          {runReasons.slice(0, 6).map((r, i) => (
            <li key={i}>{r}</li>
          ))}
          {runReasons.length > 6 && <li>and {formatNumber(runReasons.length - 6)} more, marked in the form</li>}
        </ul>
      )}
    </div>
  )
}
