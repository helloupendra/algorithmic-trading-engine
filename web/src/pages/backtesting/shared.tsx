/**
 * Backtesting module — helpers shared by the overview, the runs list, the
 * dialog and the run page: IST calendar-day arithmetic (a backtest is
 * bounded by IST dates, not UTC instants), the status badge, the one-line
 * run description and the ticks that pick runs for a comparison. The
 * readings that are plain arithmetic (session estimates from bar counts)
 * live in readings.ts, where they are tested.
 */

import { Link } from 'react-router-dom'
import { Badge } from '../../components/ui'
import { compareHref, MAX_COMPARE, MIN_COMPARE } from '../../lib/backtestCompare'
// The classes used here (bt-pick, bt-compare-add) and by the pages that share this module. Each page is its own
// lazy chunk: one that did not import the stylesheet itself (the runs list, the overview, run history) opened
// without these rules unless another backtesting page had been visited first.
import './backtesting.css'
import { formatLots } from '../../lib/format'
import { resolutionLabel } from '../../lib/symbols'
import type { BacktestStatus } from '../../lib/types'
import { formatDayWithYear } from './readings'

/* ------------------------------------------------------------- IST dates */

const IST_OFFSET_MS = 5.5 * 60 * 60 * 1000
const DAY_MS = 24 * 60 * 60 * 1000

/** "yyyy-MM-dd" of the IST calendar day a UTC instant falls on. */
export function istDate(iso: string | null | undefined): string | null {
  if (!iso) return null
  const t = new Date(iso).getTime()
  if (Number.isNaN(t)) return null
  return new Date(t + IST_OFFSET_MS).toISOString().slice(0, 10)
}

export function todayIst(): string {
  return istDate(new Date().toISOString())!
}

export function addDays(ymd: string, days: number): string {
  return new Date(Date.parse(`${ymd}T00:00:00Z`) + days * DAY_MS).toISOString().slice(0, 10)
}

/** Mon–Fri days in [from, to] inclusive; 0 when the range is empty. */
export function countWeekdays(from: string, to: string): number {
  const start = Date.parse(`${from}T00:00:00Z`)
  const end = Date.parse(`${to}T00:00:00Z`)
  if (Number.isNaN(start) || Number.isNaN(end) || end < start) return 0
  let n = 0
  for (let t = start; t <= end; t += DAY_MS) {
    const dow = new Date(t).getUTCDay()
    if (dow !== 0 && dow !== 6) n++
  }
  return n
}

/** "19 Aug 2025 → 03 Sept 2026": full years, with ISO instants resolved to IST days. */
export function formatDayRange(from: string | null | undefined, to: string | null | undefined): string {
  return `${formatDayWithYear(from)} → ${formatDayWithYear(to)}`
}

/* -------------------------------------------------------- compare picking */

/** The tick beside a run on a runs list that picks it for a comparison (lib/backtestCompare.togglePick). */
export function ComparePick({ runId, picked, onToggle }: { runId: number; picked: readonly number[]; onToggle: (runId: number) => void }) {
  const on = picked.includes(runId)
  const full = !on && picked.length >= MAX_COMPARE
  return (
    <td className="bt-pick">
      {/* The label is the target: a 13px box alone is too small for a finger. */}
      <label className="bt-pick__hit">
        <input
          type="checkbox"
          checked={on}
          disabled={full}
          onChange={() => onToggle(runId)}
          aria-label={`Compare run ${runId}`}
          title={full ? `At most ${MAX_COMPARE} runs side by side` : on ? 'Leave out of the comparison' : 'Add to the comparison'}
        />
      </label>
    </td>
  )
}

/** Clear, and Compare once two runs are ticked: a link, so the comparison opens at its own address. */
export function CompareButton({ picked, onClear }: { picked: readonly number[]; onClear: () => void }) {
  const ready = picked.length >= MIN_COMPARE
  return (
    <span className="bt-compare-add">
      {picked.length > 0 && (
        <button type="button" className="btn btn--ghost btn--sm" onClick={onClear}>
          Clear
        </button>
      )}
      {ready ? (
        <Link className="btn btn--sm" to={compareHref(picked)}>
          Compare {picked.length}
        </Link>
      ) : (
        <span className="small-note" style={{ margin: 0 }} title={`Tick ${MIN_COMPARE} to ${MAX_COMPARE} runs to see them side by side`}>
          {picked.length === 0 ? `Tick ${MIN_COMPARE}–${MAX_COMPARE} runs to compare` : 'Tick one more to compare'}
        </span>
      )}
    </span>
  )
}

/* ------------------------------------------------------------- run status */

export function isActiveStatus(status: string | null | undefined): boolean {
  return status === 'Running' || status === 'Pending'
}

/** "Stop loss hit: P&L −5,120 ≤ −5,000" -> "Stop loss hit" for a badge; the full text goes in the title. */
function shortReason(reason: string): string {
  const cut = reason.indexOf(':')
  return cut > 0 ? reason.slice(0, cut) : reason
}

export function BacktestStatusBadge({
  status,
  progressPercent,
  stopReason,
  stacked,
}: {
  status: BacktestStatus | string
  progressPercent?: number | null
  stopReason?: string | null
  /** In a table row: the outcome in the badge and its reason on a line under it, so the column stays narrow. */
  stacked?: boolean
}) {
  if (stacked && stopReason && (status === 'Completed' || status === 'Stopped')) {
    return (
      <span className="status-cell" title={stopReason}>
        <Badge tone="warn">{status}</Badge>
        <span className="cell-sub">{status === 'Completed' ? shortReason(stopReason) : stopReason}</span>
      </span>
    )
  }
  switch (status) {
    case 'Running':
      return (
        <Badge tone="live">
          running{progressPercent != null ? ` · ${Math.round(progressPercent)}%` : ''}
        </Badge>
      )
    case 'Pending':
      return <Badge tone="accent">pending</Badge>
    case 'Completed':
      // A stop-loss / target trip ends the replay early but is still a
      // Completed run (the runner posted its summary); the reason must show.
      return stopReason ? (
        <span title={stopReason}>
          <Badge tone="warn">Completed · {shortReason(stopReason)}</Badge>
        </span>
      ) : (
        <Badge tone="pos">Completed</Badge>
      )
    case 'Failed':
      return <Badge tone="neg">Failed</Badge>
    case 'Stopped':
      return <Badge tone="warn">Stopped{stopReason ? ` · ${stopReason}` : ''}</Badge>
    default:
      return <Badge>{status}</Badge>
  }
}

/** "BANKNIFTY · 5m · 19 Aug 2025 → 03 Sept 2026 · 2 lots × 30 = 60". */
export function runSpecLabel(run: {
  underlying: string
  resolution: string
  fromDate: string
  toDate: string
  lots: number
  lotSize?: number | null
}): string {
  return [
    run.underlying,
    resolutionLabel(run.resolution),
    formatDayRange(run.fromDate, run.toDate),
    formatLots(run.lots, run.lotSize ?? null),
  ].join(' · ')
}

/**
 * Keys the backend merges into a run's parametersJson that the dialog shows
 * as dedicated fields — they are stripped from the "Parameters" grid.
 */
export const RESERVED_PARAM_KEYS: ReadonlySet<string> = new Set([
  'lots',
  'lots_by_capital',
  'stop_loss',
  'target',
  'risk',
  'underlying',
  'resolution',
  'eod_square_off_ist',
  'charges_per_lot',
  'initial_capital',
])
