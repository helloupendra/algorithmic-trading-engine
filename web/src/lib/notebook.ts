/**
 * Research notebooks: the /api/Notebooks contract, and the rules the page follows that need no screen
 * (docs/modules/research_notebook.md).
 *
 * A notebook runs from its top in a fresh Python every time, so a cell's result depends on the code above it and on
 * nothing else. That makes "is this result still true?" a question the page can answer by itself: `changedSince`.
 */

import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, ApiError } from './api'

export type CellKind = 'note' | 'data' | 'python'

export interface NotebookCell {
  id: string
  kind: CellKind
  source: string
}

/** What a cell made, as notebook_box/host.py sends it. */
export type CellOut =
  | { k: 'text'; text: string; cut?: boolean }
  | { k: 'data'; ok: boolean; text: string; note: string }
  | { k: 'error'; text: string; line: number | null; cell: number | null }
  | { k: 'table'; columns: string[]; index: number; rows: (string | number | null)[][]; total: number; wide: number }
  | { k: 'bars'; title: string; rows: [string, number][]; count: number; above: number; average: number; note: string }
  | { k: 'candles'; title: string; rows: [string, number, number, number, number][]; lines: number[]; marks: [number, string][]; note: string }

export interface CellOutput {
  /** Which run made it, and the cell's place among that run's code cells, from 0. */
  run: string
  at: number
  ok: boolean
  ms: number
  outs: CellOut[]
}

export interface NotebookOutputs {
  runs: Record<string, { atUtc: string; sources: string[] }>
  cells: Record<string, CellOutput>
}

export interface NotebookSummary {
  id: number
  title: string
  version: number
  createdUtc: string
  updatedUtc: string
  updatedBy: string | null
  ranUtc: string | null
  ranMs: number | null
  ranOk: boolean | null
}

export interface NotebookDetail extends NotebookSummary {
  cells: NotebookCell[]
  outputs: NotebookOutputs
  /** The run that is on now, when the page is opened in the middle of one. */
  runId: string | null
}

export type RunEvent =
  | { t: 'start'; cell: string }
  | { t: 'out'; cell: string; out: CellOut }
  | { t: 'end'; cell: string; ok: boolean; ms: number }

export interface RunProgress {
  id: string
  running: boolean
  next: number
  events: RunEvent[]
  ok: boolean
  error: string | null
}

/* ---------------------------------------------------------------- cells */

export const KIND_LABELS: Record<CellKind, string> = { note: 'Note', data: 'Data', python: 'Python' }

export function newCell(kind: CellKind, source = ''): NotebookCell {
  const bytes = crypto.getRandomValues(new Uint8Array(6))
  return { id: Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join(''), kind, source }
}

const DAY_MS = 86_400_000
const istDay = (ms: number) => new Date(ms + 330 * 60_000).toISOString().slice(0, 10)

/** A new notebook: a place for the idea, and one line that already reads two weeks of candles. */
export function firstCells(now = Date.now()): NotebookCell[] {
  return [
    newCell('note', '## The idea\n\nWhat do you want to find out?'),
    newCell('data', `nifty = fno.futures("NIFTY", "5m", "${istDay(now - 14 * DAY_MS)}", "${istDay(now - DAY_MS)}")\nnifty.head(3)`),
  ]
}

export const isCode = (cell: NotebookCell) => cell.kind !== 'note'

/** Moves a cell one place up (-1) or down (+1); the same list when it is already at that end. */
export function moveCell(cells: NotebookCell[], id: string, by: -1 | 1): NotebookCell[] {
  const at = cells.findIndex((c) => c.id === id)
  const to = at + by
  if (at < 0 || to < 0 || to >= cells.length) return cells
  const next = [...cells]
  ;[next[at], next[to]] = [next[to], next[at]]
  return next
}

/** Whether a cell's result came from other code than is on the page now, and where the change is; null when it is still true. */
export function changedSince(cells: NotebookCell[], outputs: NotebookOutputs, id: string): 'cell' | 'above' | null {
  const output = outputs.cells[id]
  const code = cells.filter(isCode)
  const at = code.findIndex((c) => c.id === id)
  if (!output || at < 0) return null
  const ran = outputs.runs[output.run]?.sources
  if (!ran || ran[output.at] !== code[at].source) return 'cell'
  return output.at === at && code.slice(0, at).every((c, i) => c.source === ran[i]) ? null : 'above'
}

/* ---------------------------------------------------------------- a run */

/** A run as the page follows it. `asked` is the cells it will run; null when the page came in the middle. */
export interface LiveRun {
  asked: string[] | null
  next: number
  cells: Record<string, { state: 'running' | 'done'; ok: boolean; ms: number; outs: CellOut[] }>
}

export const startRun = (asked: string[] | null): LiveRun => ({ asked, next: 0, cells: {} })

export function follow(live: LiveRun, progress: Pick<RunProgress, 'next' | 'events'>): LiveRun {
  const cells = { ...live.cells }
  for (const e of progress.events) {
    const cell = cells[e.cell] ?? { state: 'running' as const, ok: true, ms: 0, outs: [] }
    if (e.t === 'start') cells[e.cell] = { state: 'running', ok: true, ms: 0, outs: [] }
    else if (e.t === 'out') cells[e.cell] = { ...cell, outs: [...cell.outs, e.out] }
    else cells[e.cell] = { ...cell, state: 'done', ok: e.ok, ms: e.ms }
  }
  return { ...live, next: progress.next, cells }
}

/* ---------------------------------------------------------------- words and numbers */

export function seconds(ms: number): string {
  return ms < 100 ? 'under 0.1 s' : `${(ms / 1000).toFixed(1)} s`
}

/** Digits after the point for a column of a table: as many as its values have, at most 2 for prices and 4 for small numbers. */
export function columnDigits(values: (string | number | null)[]): number {
  const numbers = values.filter((v): v is number => typeof v === 'number')
  const most = numbers.some((v) => Math.abs(v) >= 100) ? 2 : 4
  let digits = 0
  for (const v of numbers) while (digits < most && Math.abs(v - Number(v.toFixed(digits))) > 1e-9) digits++
  return digits
}

export function showNumber(value: number, digits: number): string {
  const text = Math.abs(value).toLocaleString('en-IN', { minimumFractionDigits: digits, maximumFractionDigits: digits })
  return value < 0 && Number(value.toFixed(digits)) !== 0 ? `−${text}` : text
}

/** "2026-12-01" as "1 Dec"; anything that is not a day is left as it is. */
export function shortDay(label: string): string {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(label)) return label
  return new Date(`${label}T00:00:00Z`).toLocaleDateString('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' })
}

/* ---------------------------------------------------------------- the API */

export function useNotebooks() {
  return useQuery({ queryKey: ['notebooks'], queryFn: () => api.get<NotebookSummary[]>('/api/Notebooks') })
}

/** One notebook, read when the page opens it and never swapped under somebody typing: the page asks again itself. */
export function useNotebook(id: number | null) {
  return useQuery({
    queryKey: ['notebooks', id],
    queryFn: () => api.get<NotebookDetail>(`/api/Notebooks/${id}`),
    enabled: id != null,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    staleTime: Infinity,
    gcTime: 0,
  })
}

export function useCreateNotebook() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (cells: NotebookCell[]) => api.post<NotebookDetail>('/api/Notebooks', { title: '', cells }),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['notebooks'], exact: true }),
  })
}

export function useDeleteNotebook() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api.delete<void>(`/api/Notebooks/${id}`),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['notebooks'], exact: true }),
  })
}

export const notebookApi = {
  read: (id: number) => api.get<NotebookDetail>(`/api/Notebooks/${id}`),
  save: (id: number, title: string, cells: NotebookCell[], version: number) =>
    api.put<NotebookSummary>(`/api/Notebooks/${id}`, { title, cells, version }),
  run: (id: number, version: number, through: string | null) => api.post<RunProgress>(`/api/Notebooks/${id}/run`, { version, through }),
  progress: (id: number, from: number) => api.get<RunProgress>(`/api/Notebooks/${id}/run?from=${from}`),
  stop: (id: number) => api.delete<void>(`/api/Notebooks/${id}/run`),
}

/** The version now on the server, when a save was refused because somebody saved first; null for any other error. */
export function savedElsewhere(error: unknown): number | null {
  if (!(error instanceof ApiError) || error.status !== 409) return null
  const version = (error.body as { version?: unknown } | undefined)?.version
  return typeof version === 'number' ? version : null
}
