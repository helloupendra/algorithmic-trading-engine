/**
 * The research notebook (docs/modules/research_notebook.md): an idea in words, a line that reads past candles, Python,
 * and what came out, top to bottom on one page. It saves itself as it is written. Running a cell runs everything above
 * it first, in a fresh Python on the server, so the page never shows a result its code would not give again.
 */

import { useCallback, useEffect, useRef, useState } from 'react'
import { Link, Navigate, useNavigate, useParams } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import Markdown from 'react-markdown'
import remarkGfm from 'remark-gfm'
import { ApiError } from '../../lib/api'
import { formatTimeOnDay } from '../../lib/format'
import {
  KIND_LABELS,
  changedSince,
  firstCells,
  follow,
  isCode,
  moveCell,
  newCell,
  notebookApi,
  savedElsewhere,
  seconds,
  startRun,
  useCreateNotebook,
  useDeleteNotebook,
  useNotebook,
  useNotebooks,
} from '../../lib/notebook'
import type { CellKind, CellOut, LiveRun, NotebookCell, NotebookDetail, NotebookSummary } from '../../lib/notebook'
import { InlineError, Loading, QueryBoundary } from '../../components/ui'
import { CopyButton } from '../../components/CopyButton'
import { IconTrash } from '../../components/icons'
import { CellOutputs } from './CellOutputs'
import { CodeEditor } from './CodeEditor'
import './notebook.css'

const SAVE_AFTER_MS = 1200
const ASK_EVERY_MS = 400
const HOME = '/research/notebook'

export function ResearchNotebookPage() {
  const { id } = useParams()
  const list = useNotebooks()
  if (id === undefined && list.data && list.data.length > 0) return <Navigate to={`${HOME}/${list.data[0].id}`} replace />
  return (
    <QueryBoundary query={list}>
      {(notebooks) => (
        <div className="rn">
          <Side notebooks={notebooks} openId={id === undefined ? null : Number(id)} />
          <main className="rn-main">{id === undefined ? <Nothing /> : <OpenNotebook key={id} id={Number(id)} />}</main>
        </div>
      )}
    </QueryBoundary>
  )
}

/* ------------------------------------------------------------- the list */

function useNewNotebook() {
  const create = useCreateNotebook()
  const navigate = useNavigate()
  return { create, start: () => create.mutate(firstCells(), { onSuccess: (made) => navigate(`${HOME}/${made.id}`) }) }
}

function NewButton({ className = 'btn btn--sm' }: { className?: string }) {
  const { create, start } = useNewNotebook()
  return (
    <>
      <button type="button" className={className} onClick={start} disabled={create.isPending}>
        {create.isPending ? 'Creating…' : 'New'}
      </button>
      {create.isError && <InlineError error={create.error} />}
    </>
  )
}

function Side({ notebooks, openId }: { notebooks: NotebookSummary[]; openId: number | null }) {
  const [find, setFind] = useState('')
  const navigate = useNavigate()
  const words = find.trim().toLowerCase()
  const shown = notebooks.filter((n) => n.title.toLowerCase().includes(words))
  return (
    <aside className="rn-side" aria-label="Notebooks">
      <div className="rn-side__head">
        <h2>Notebooks</h2>
        <NewButton />
      </div>
      {notebooks.length > 0 && (
        <>
          <select className="field__input rn-pick" aria-label="Notebook" value={openId ?? ''} onChange={(e) => navigate(`${HOME}/${e.target.value}`)}>
            {!notebooks.some((n) => n.id === openId) && <option value={openId ?? ''}>Choose a notebook</option>}
            {notebooks.map((n) => (
              <option key={n.id} value={n.id}>
                {n.title}
              </option>
            ))}
          </select>
          <input className="field__input rn-find" type="search" placeholder="Search notebooks" aria-label="Search notebooks" value={find} onChange={(e) => setFind(e.target.value)} />
          <ul className="rn-list">
            {shown.map((n) => (
              <li key={n.id}>
                <Link to={`${HOME}/${n.id}`} aria-current={n.id === openId ? 'page' : undefined}>
                  {n.title}
                  <small>saved {formatTimeOnDay(n.updatedUtc)}</small>
                </Link>
              </li>
            ))}
          </ul>
          {shown.length === 0 && <p className="rn-note">No notebook has “{find.trim()}” in its title.</p>}
        </>
      )}
      <div className="rn-boards">
        <h2>Boards</h2>
        <p>
          <Link to={`${HOME}/boards`}>Your drawing boards</Link> are here, as they were.
        </p>
      </div>
    </aside>
  )
}

function Nothing() {
  return (
    <div className="rn-none">
      <h1>No notebook yet</h1>
      <p>A notebook holds an idea, the candles to test it on, the Python that tests it, and what came out.</p>
      <NewButton className="btn btn--primary" />
    </div>
  )
}

/* ------------------------------------------------------------- one notebook */

function OpenNotebook({ id }: { id: number }) {
  const query = useNotebook(id)
  const [take, setTake] = useState(0)
  if (query.isError) return <InlineError error={query.error} />
  if (!query.data || query.isRefetching) return <Loading />
  // A new key after a reload: the editor starts over from what the server has.
  return <Editor key={take} detail={query.data} onReload={() => void query.refetch().then(() => setTake((n) => n + 1))} />
}

type Trouble = { kind: 'elsewhere'; version: number; message: string } | { kind: 'failed'; error: unknown }

function Editor({ detail, onReload }: { detail: NotebookDetail; onReload: () => void }) {
  const id = detail.id
  const qc = useQueryClient()
  const navigate = useNavigate()
  const remove = useDeleteNotebook()

  const [title, setTitle] = useState(detail.title)
  const [cells, setCells] = useState(detail.cells)
  const [saved, setSaved] = useState({ version: detail.version, utc: detail.updatedUtc })
  const [dirty, setDirty] = useState(false)
  const [trouble, setTrouble] = useState<Trouble | null>(null)
  const [results, setResults] = useState({ outputs: detail.outputs, ranUtc: detail.ranUtc, ranMs: detail.ranMs, ranOk: detail.ranOk })
  const [live, setLive] = useState<LiveRun | null>(detail.runId ? startRun(null) : null)
  const [runError, setRunError] = useState<unknown>(null)
  const [stopping, setStopping] = useState(false)
  const [gone, setGone] = useState<{ cell: NotebookCell; at: number } | null>(null)
  const [writing, setWriting] = useState<string | null>(null)

  // What a save sends is read when it is sent, from here, not from the render that asked for it.
  const now = useRef({ title: detail.title, cells: detail.cells, version: detail.version, edits: 0, savedEdits: 0 })
  const saving = useRef<Promise<void> | null>(null)

  const change = (next: { title?: string; cells?: NotebookCell[] }) => {
    if (next.title !== undefined) setTitle((now.current.title = next.title))
    if (next.cells !== undefined) setCells((now.current.cells = next.cells))
    now.current.edits++
    setDirty(true)
  }
  const editCell = (cellId: string, source: string) =>
    change({ cells: now.current.cells.map((c) => (c.id === cellId ? { ...c, source } : c)) })

  /** Saves until nothing is unsaved, one request at a time, and gives back the version that is on the server. */
  const save = useCallback(async (): Promise<number> => {
    while (saving.current || now.current.edits !== now.current.savedEdits) {
      if (saving.current) {
        await saving.current
        continue
      }
      const sent = { ...now.current }
      saving.current = (async () => {
        try {
          const done = await notebookApi.save(id, sent.title, sent.cells, sent.version)
          now.current.version = done.version
          now.current.savedEdits = sent.edits
          setSaved({ version: done.version, utc: done.updatedUtc })
          setTrouble(null)
          setDirty(now.current.edits !== sent.edits)
          void qc.invalidateQueries({ queryKey: ['notebooks'], exact: true })
        } catch (error) {
          const version = savedElsewhere(error)
          setTrouble(version != null ? { kind: 'elsewhere', version, message: (error as Error).message } : { kind: 'failed', error })
          throw error
        } finally {
          saving.current = null
        }
      })()
      await saving.current
    }
    return now.current.version
  }, [id, qc])

  // Saves a moment after the last change; again a little later if the server could not be reached. A notebook that
  // somebody else saved waits for the reader to choose.
  useEffect(() => {
    if (!dirty || trouble?.kind === 'elsewhere') return
    const timer = window.setTimeout(() => void save().catch(() => {}), trouble ? 10_000 : SAVE_AFTER_MS)
    return () => window.clearTimeout(timer)
  }, [dirty, trouble, title, cells, save])

  // Going to another page of the console saves at once; closing the tab with something unsaved asks first.
  useEffect(() => () => void save().catch(() => {}), [save])
  useEffect(() => {
    if (!dirty) return
    const warn = (e: BeforeUnloadEvent) => e.preventDefault()
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [dirty])

  function keepMine() {
    if (trouble?.kind !== 'elsewhere') return
    now.current.version = trouble.version
    setTrouble(null)
    void save().catch(() => {})
  }

  async function run(through: string | null) {
    if (live) return
    const code = now.current.cells.filter(isCode).map((c) => c.id)
    setRunError(null)
    setStopping(false)
    setLive(startRun(through ? code.slice(0, code.indexOf(through) + 1) : code))
    try {
      const version = await save()
      await notebookApi.run(id, version, through)
    } catch (error) {
      setLive(null)
      if (savedElsewhere(error) == null) setRunError(error)
    }
  }

  // Follows the run until it ends, then takes its saved results. A read that fails is asked again: the run goes on.
  const running = live !== null
  useEffect(() => {
    if (!running) return
    let over = false
    let timer = 0
    let from = 0
    const ask = async () => {
      try {
        const progress = await notebookApi.progress(id, from)
        if (over) return
        from = progress.next
        setLive((l) => l && follow(l, progress))
        if (!progress.running) {
          const fresh = await notebookApi.read(id)
          if (over) return
          setResults({ outputs: fresh.outputs, ranUtc: fresh.ranUtc, ranMs: fresh.ranMs, ranOk: fresh.ranOk })
          if (progress.error) setRunError(new Error(progress.error))
          setLive(null)
          return
        }
      } catch (error) {
        if (over) return
        if (error instanceof ApiError && error.status === 404) {
          // Asked before the run was accepted, or the server was restarted: the button's own answer says which.
          if (from > 0) {
            setRunError(error)
            setLive(null)
            return
          }
        }
      }
      timer = window.setTimeout(() => void ask(), ASK_EVERY_MS)
    }
    timer = window.setTimeout(() => void ask(), ASK_EVERY_MS)
    return () => {
      over = true
      window.clearTimeout(timer)
    }
  }, [running, id])

  function add(kind: CellKind) {
    const cell = newCell(kind)
    change({ cells: [...now.current.cells, cell] })
    setWriting(cell.id)
  }

  function takeOut(cell: NotebookCell) {
    const at = now.current.cells.indexOf(cell)
    if (at < 0) return
    change({ cells: now.current.cells.filter((c) => c !== cell) })
    setGone(cell.source.trim() ? { cell, at } : null)
  }

  function putBack() {
    if (!gone) return
    const next = [...now.current.cells]
    next.splice(gone.at, 0, gone.cell)
    change({ cells: next })
    setGone(null)
  }

  function deleteNotebook() {
    if (!window.confirm(`Delete "${title}"? Its cells and results are gone for good.`)) return
    now.current.savedEdits = now.current.edits // nothing to save on the way out
    remove.mutate(id, { onSuccess: () => navigate(HOME) })
  }

  const codeIds = cells.filter(isCode).map((c) => c.id)
  const changed = new Map(codeIds.map((c) => [c, changedSince(cells, results.outputs, c)]))
  const allFresh = codeIds.length > 0 && codeIds.every((c) => results.outputs.cells[c] && !changed.get(c))
  const ran = live
    ? stopping
      ? 'stopping…'
      : 'running…'
    : results.ranUtc == null || results.ranMs == null
      ? 'not run yet'
      : results.ranOk && allFresh
        ? `ran top to bottom in ${seconds(results.ranMs)}`
        : results.ranOk
          ? `last run ${formatTimeOnDay(results.ranUtc)}`
          : `last run ${formatTimeOnDay(results.ranUtc)}, did not finish`

  return (
    <>
      <header className="rn-top">
        <div className="rn-top__name">
          <h1>
            <input value={title} maxLength={160} aria-label="Title" onChange={(e) => change({ title: e.target.value })} onKeyDown={(e) => e.key === 'Enter' && e.currentTarget.blur()} />
          </h1>
          <p className="rn-meta" aria-live="polite">
            {dirty ? (trouble ? 'Not saved' : 'Saving…') : `Saved ${formatTimeOnDay(saved.utc)}`} · version {saved.version} · {ran}
          </p>
        </div>
        <div className="rn-acts">
          {live ? (
            <button
              type="button"
              className="btn"
              disabled={stopping}
              onClick={() => {
                setStopping(true)
                notebookApi.stop(id).catch(setRunError)
              }}
            >
              {stopping ? 'Stopping…' : 'Stop'}
            </button>
          ) : (
            <button type="button" className="btn btn--primary" disabled={codeIds.length === 0} onClick={() => void run(null)}>
              Run all
            </button>
          )}
          <button type="button" className="btn btn--ghost" onClick={deleteNotebook} disabled={remove.isPending} title="Delete notebook" aria-label="Delete notebook">
            <IconTrash />
          </button>
        </div>
      </header>

      {trouble?.kind === 'elsewhere' && (
        <div className="alert alert--warn rn-choice" role="alert">
          <span>{trouble.message} What you typed here is not saved.</span>
          <button type="button" className="btn btn--sm" onClick={onReload}>
            Open the saved one
          </button>
          <button type="button" className="btn btn--sm" onClick={keepMine}>
            Keep mine
          </button>
        </div>
      )}
      {trouble?.kind === 'failed' && <InlineError error={trouble.error} />}
      {runError != null && <InlineError error={runError} />}
      {remove.isError && <InlineError error={remove.error} />}

      <div className="rn-cells">
        {cells.map((cell, i) => {
          const following = live?.cells[cell.id]
          const asked = live?.asked?.includes(cell.id) ?? false
          const kept = results.outputs.cells[cell.id]
          return (
            <Cell
              key={cell.id}
              cell={cell}
              number={isCode(cell) ? codeIds.indexOf(cell.id) + 1 : null}
              state={following ? following.state : asked ? 'waiting' : null}
              ms={following?.state === 'done' ? following.ms : !following && !asked && kept ? kept.ms : null}
              changed={following || asked ? null : (changed.get(cell.id) ?? null)}
              outs={following ? following.outs : asked || !kept ? [] : kept.outs}
              busy={live !== null}
              first={i === 0}
              last={i === cells.length - 1}
              writing={writing === cell.id}
              onWriting={(on) => setWriting((w) => (on ? cell.id : w === cell.id ? null : w))}
              onChange={(source) => editCell(cell.id, source)}
              onRun={() => void run(cell.id)}
              onMove={(by) => change({ cells: moveCell(now.current.cells, cell.id, by) })}
              onRemove={() => takeOut(cell)}
            />
          )
        })}
      </div>

      {gone && (
        <p className="rn-undo" role="status">
          {KIND_LABELS[gone.cell.kind]} cell removed.{' '}
          <button type="button" className="btn btn--sm" onClick={putBack}>
            Undo
          </button>
        </p>
      )}
      <div className="rn-add">
        {(['note', 'data', 'python'] as const).map((kind) => (
          <button key={kind} type="button" className="btn btn--sm" onClick={() => add(kind)}>
            + {KIND_LABELS[kind]}
          </button>
        ))}
      </div>
    </>
  )
}

/* ------------------------------------------------------------- one cell */

interface CellProps {
  cell: NotebookCell
  /** Its place among the cells that run; null for a note. */
  number: number | null
  state: 'waiting' | 'running' | 'done' | null
  ms: number | null
  /** Where the code differs from what made these results. */
  changed: 'cell' | 'above' | null
  outs: CellOut[]
  busy: boolean
  first: boolean
  last: boolean
  writing: boolean
  onWriting: (on: boolean) => void
  onChange: (source: string) => void
  onRun: () => void
  onMove: (by: -1 | 1) => void
  onRemove: () => void
}

function Cell(props: CellProps) {
  const { cell, number, state, ms, changed, outs, busy, onChange, onRun } = props
  if (number === null) return <Note {...props} />
  const label = KIND_LABELS[cell.kind]
  return (
    <section className="rn-cell" aria-label={`${label} cell ${number}`}>
      <div className="rn-gut">
        <button type="button" className="rn-run" onClick={onRun} disabled={busy} aria-label={`Run to cell ${number}`} title="Run everything down to here (Shift+Enter)">
          <svg viewBox="0 0 10 10" width="9" height="9" aria-hidden="true">
            <path d="M2 1l7 4-7 4z" fill="currentColor" />
          </svg>
        </button>
        [{number}]
      </div>
      <div className={`rn-box${state === 'running' ? ' rn-box--on' : ''}`}>
        <div className="rn-hd">
          <b>{label}</b>
          <span className={changed ? 'rn-gap' : undefined}>
            {state === 'running'
              ? 'running…'
              : state === 'waiting'
                ? 'waiting'
                : changed
                  ? changed === 'cell'
                    ? 'changed since it ran'
                    : 'a cell above changed since it ran'
                  : ms != null
                    ? `ran in ${seconds(ms)}`
                    : 'not run yet'}
          </span>
          <Tools {...props} />
          <CopyButton text={cell.source} className="rn-tool" />
        </div>
        <CodeEditor code={cell.source} label={`${label} cell ${number}, code`} onChange={onChange} onRun={onRun} />
        {outs.length > 0 && (
          <div className={`rn-out${changed ? ' rn-out--old' : ''}`}>
            <CellOutputs outs={outs} />
          </div>
        )}
      </div>
    </section>
  )
}

function Note(props: CellProps) {
  const { cell, writing, onWriting, onChange } = props
  const empty = cell.source.trim() === ''
  return (
    <section className="rn-cell rn-cell--note" aria-label="Note">
      <div className="rn-gut" />
      <div className="rn-notebox">
        <div className="rn-hd rn-hd--note">
          <b>Note</b>
          <span />
          <Tools {...props} />
          <button type="button" className="rn-tool" onClick={() => onWriting(!writing)}>
            {writing ? 'Done' : 'Edit'}
          </button>
        </div>
        {writing ? (
          <textarea
            className="rn-write"
            autoFocus
            value={cell.source}
            aria-label="Note, in Markdown"
            placeholder="Write in plain words. ## makes a heading, - a list, **bold**."
            onChange={(e) => onChange(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Escape' || (e.key === 'Enter' && (e.shiftKey || e.metaKey || e.ctrlKey))) {
                e.preventDefault()
                onWriting(false)
              }
            }}
          />
        ) : (
          <div className="rn-words" onDoubleClick={() => onWriting(true)}>
            {empty ? <p className="muted">An empty note.</p> : <Markdown remarkPlugins={[remarkGfm]}>{cell.source}</Markdown>}
          </div>
        )}
      </div>
    </section>
  )
}

function Tools({ first, last, onMove, onRemove }: CellProps) {
  return (
    <span className="rn-tools">
      <button type="button" className="rn-tool" disabled={first} onClick={() => onMove(-1)} aria-label="Move up" title="Move up">
        ↑
      </button>
      <button type="button" className="rn-tool" disabled={last} onClick={() => onMove(1)} aria-label="Move down" title="Move down">
        ↓
      </button>
      <button type="button" className="rn-tool" onClick={onRemove} aria-label="Remove cell">
        Remove
      </button>
    </span>
  )
}
