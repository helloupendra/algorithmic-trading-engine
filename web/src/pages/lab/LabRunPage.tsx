/**
 * Strategy Lab — one run's report (/research/strategy-lab/runs/:runId).
 *
 * While the run waits or runs, the page reads it every 2 s and shows the
 * progress and the runner's message. Then the result (section 5 of the
 * design): the tiles, the starting-capital account with its balance before
 * and after charges, the running total, year by year and month by month,
 * exits, sides and hours, the rules in words, what was skipped and why, and
 * every trade, filtered and paged; a trade opens on its day's chart.
 *
 * "Edit and run again" opens the editor with this run's spec and period.
 */

import { useMemo, useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { Badge, InlineError, Loading, Panel, StatTile } from '../../components/ui'
import { ExportCsvButton } from '../../components/ExportCsvButton'
import { IconActivity, IconClock, IconFlask, IconLayers, IconPen, IconStop, IconTrash, IconX } from '../../components/icons'
import { csvFileName, toCsv } from '../../lib/csv'
import { formatDateTime, formatInrSigned, formatInrWhole, formatNumber, formatPrice } from '../../lib/format'
import {
  ALL_TRADES,
  breakdownColumns,
  equityPoints,
  filterTrades,
  formatPoints,
  formatRate,
  isLabRunActive,
  monthLabel,
  normalizeSpec,
  pageOf,
  tradeChoices,
  tradesPerDay,
  winRateReading,
  wordsList,
  type LabBreakdownRow,
  type LabResult,
  type LabRun,
  type LabTradeChart,
  type LabTradeFilter,
  type LabTradeRow,
} from '../../lib/lab'
import { PnlValue, useDialogChrome } from '../strategies/shared'
import { useViewOnly, writeProps } from '../../lib/auth'
import { BacktestStatusBadge, formatDayRange } from '../backtesting/shared'
import { formatDayWithYear } from '../backtesting/readings'
import { LabLinesChart, PnlBars, TradeChart } from './charts'
import { useDeleteLabRun, useLabRun, useLabTradeChart, useStopLabRun } from './useLab'
import type { LabCarried } from './LabEditorPage'
import '../backtesting/backtesting.css'
import './lab.css'

const tone = (v: number | null | undefined) => (v == null || v === 0 ? undefined : v > 0 ? 'pos' : 'neg')
const list = <T,>(value: T[] | null | undefined): T[] => (Array.isArray(value) ? value : [])

/* ------------------------------------------------------------- progress */

function Progress({ run }: { run: LabRun }) {
  const pct = Math.max(0, Math.min(100, run.progress ?? 0))
  return (
    <div className="bt-progress" role="status" aria-live="polite">
      <div className="bt-progress__row">
        <span className="pulse-dot" aria-hidden="true" />
        <span className="bt-progress__pct">{pct.toFixed(0)}%</span>
        <span>{run.status === 'Pending' ? 'waiting for the runner to start…' : 'running'}</span>
        {run.message && <span className="faint">{run.message}</span>}
      </div>
      <div className="progress progress--lg" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(pct)} aria-label="Run progress">
        <div className="progress__bar" style={{ width: `${pct}%` }} />
      </div>
    </div>
  )
}

/* ------------------------------------------------------------ breakdowns */

function cell(value: unknown, kind: string) {
  if (typeof value !== 'number') return value == null ? '—' : String(value)
  if (kind === 'money') return <PnlValue value={value} />
  if (kind === 'rate') return formatRate(value)
  return formatNumber(value)
}

function BreakdownTable({ rows, keyLabel, keyText = (k) => k, maxHeight }: { rows: LabBreakdownRow[]; keyLabel: string; keyText?: (key: string) => string; maxHeight?: number }) {
  const columns = useMemo(() => breakdownColumns(rows), [rows])
  if (rows.length === 0) return <p className="empty">Nothing here.</p>
  return (
    <div className="tablewrap" style={maxHeight ? { maxHeight, overflowY: 'auto' } : undefined}>
      <table className="table sl-table">
        <thead>
          <tr>
            <th>{keyLabel}</th>
            {columns.map((c) => (
              <th key={c.key} className={c.kind === 'text' ? undefined : 'r'}>
                {c.label}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.key}>
              <td className="mono">{keyText(String(row.key))}</td>
              {columns.map((c) => (
                <td key={c.key} className={c.kind === 'text' ? undefined : 'r'}>
                  {cell(row[c.key], c.kind)}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

function barsOf(rows: LabBreakdownRow[], label: (key: string) => string) {
  return rows
    .filter((r) => typeof r.net === 'number')
    .map((r) => ({
      key: String(r.key),
      label: label(String(r.key)),
      value: r.net,
      sub: `${formatNumber(r.trades)} ${r.trades === 1 ? 'trade' : 'trades'}${typeof r.win_rate === 'number' ? ` · ${formatRate(r.win_rate)} won` : ''}`,
    }))
}

/* ---------------------------------------------------------------- trades */

const TRADE_CSV = [
  { header: '#', value: (t: LabTradeRow) => t.n },
  { header: 'Day', value: (t: LabTradeRow) => t.day },
  { header: 'Side', value: (t: LabTradeRow) => t.side },
  { header: 'Strike', value: (t: LabTradeRow) => t.strike },
  { header: 'Entry time', value: (t: LabTradeRow) => t.entry_time },
  { header: 'Entry', value: (t: LabTradeRow) => t.entry },
  { header: 'Entry from', value: (t: LabTradeRow) => t.entry_from },
  { header: 'Index at entry', value: (t: LabTradeRow) => t.spot },
  { header: 'Stop', value: (t: LabTradeRow) => t.stop },
  { header: 'Exit time', value: (t: LabTradeRow) => t.exit_time },
  { header: 'Exit', value: (t: LabTradeRow) => t.exit },
  { header: 'Result', value: (t: LabTradeRow) => t.result },
  { header: 'Points', value: (t: LabTradeRow) => t.points },
  { header: 'P&L (₹)', value: (t: LabTradeRow) => t.pnl },
  { header: 'Charges (₹)', value: (t: LabTradeRow) => t.charges },
]

function TradesPanel({ run, trades, onOpen }: { run: LabRun; trades: LabTradeRow[]; onOpen: (t: LabTradeRow) => void }) {
  const [filter, setFilter] = useState<LabTradeFilter>(ALL_TRADES)
  const [page, setPage] = useState(1)
  const choices = useMemo(() => tradeChoices(trades), [trades])
  const filtered = useMemo(() => filterTrades(trades, filter), [trades, filter])
  const shown = pageOf(filtered, page)
  const net = filtered.reduce((s, t) => s + (t.pnl ?? 0), 0)
  const change = (patch: Partial<LabTradeFilter>) => {
    setFilter((f) => ({ ...f, ...patch }))
    setPage(1)
  }

  return (
    <Panel
      title={
        <>
          <IconLayers /> Trades
        </>
      }
      actions={
        <div className="filter-row">
          <select className="field__input field__input--sm" value={filter.side} onChange={(e) => change({ side: e.target.value })} aria-label="Filter by side">
            <option value="">Both sides</option>
            {choices.sides.map((s) => (
              <option key={s} value={s}>
                {s}
              </option>
            ))}
          </select>
          <select className="field__input field__input--sm" value={filter.result} onChange={(e) => change({ result: e.target.value })} aria-label="Filter by result">
            <option value="">Every result</option>
            {choices.results.map((r) => (
              <option key={r} value={r}>
                {r}
              </option>
            ))}
          </select>
          <select className="field__input field__input--sm" value={filter.month} onChange={(e) => change({ month: e.target.value })} aria-label="Filter by month">
            <option value="">Every month</option>
            {choices.months.map((m) => (
              <option key={m} value={m}>
                {monthLabel(m)}
              </option>
            ))}
          </select>
          <span className="small-note" style={{ margin: 0 }}>
            {formatNumber(filtered.length)} of {formatNumber(trades.length)} · <PnlValue value={net} /> before charges
          </span>
          <ExportCsvButton
            fileName={csvFileName('strategy-lab', String(run.id), 'trades', run.name, run.from, run.to)}
            csv={() => toCsv(filtered, TRADE_CSV)}
            disabled={filtered.length === 0}
            title="The trades shown, as a CSV file"
          />
        </div>
      }
    >
      {trades.length === 0 ? (
        <p className="empty">The rules never traded in this period.</p>
      ) : filtered.length === 0 ? (
        <p className="empty">No trade matches these filters.</p>
      ) : (
        <>
          <div className="tablewrap">
            <table className="table sl-table sl-trades">
              <thead>
                <tr>
                  <th>#</th>
                  <th>Day</th>
                  <th>Side</th>
                  <th className="r">Strike</th>
                  <th>In</th>
                  <th className="r">Entry</th>
                  <th className="r" title="The index at entry">Index</th>
                  <th className="r">Stop</th>
                  <th>Out</th>
                  <th className="r">Exit</th>
                  <th>Result</th>
                  <th className="r">Points</th>
                  <th className="r">P&L</th>
                  <th className="r">Charges</th>
                </tr>
              </thead>
              <tbody>
                {shown.rows.map((t) => (
                  <tr key={t.n} onClick={() => onOpen(t)}>
                    <td>
                      <button
                        type="button"
                        className="sl-trade-n"
                        onClick={(e) => {
                          e.stopPropagation()
                          onOpen(t)
                        }}
                        aria-label={`Open trade ${t.n} on its chart`}
                      >
                        {t.n}
                      </button>
                    </td>
                    <td className="mono">{formatDayWithYear(t.day)}</td>
                    <td>
                      <Badge tone={t.side === 'CE' ? 'pos' : t.side === 'PE' ? 'neg' : 'neutral'}>{t.side}</Badge>
                    </td>
                    <td className="r mono">{formatNumber(t.strike)}</td>
                    <td className="mono">
                      {t.entry_time}
                      {t.entry_from && <span className="cell-sub">{t.entry_from}</span>}
                    </td>
                    <td className="r mono">{formatPrice(t.entry)}</td>
                    <td className="r mono muted">{formatPrice(t.spot)}</td>
                    <td className="r mono muted">{t.stop != null ? formatPrice(t.stop) : '—'}</td>
                    <td className="mono">{t.exit_time}</td>
                    <td className="r mono">{formatPrice(t.exit)}</td>
                    <td>{t.result}</td>
                    <td className={`r mono ${tone(t.points) ?? ''}`}>{formatPoints(t.points)}</td>
                    <td className="r">
                      <PnlValue value={t.pnl} />
                    </td>
                    <td className="r mono muted">{formatInrWhole(t.charges)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {shown.pages > 1 && (
            <div className="sl-pager">
              <button type="button" className="btn btn--ghost btn--sm" disabled={shown.page <= 1} onClick={() => setPage(shown.page - 1)}>
                Previous
              </button>
              <span>
                Page {formatNumber(shown.page)} of {formatNumber(shown.pages)}
              </span>
              <button type="button" className="btn btn--ghost btn--sm" disabled={shown.page >= shown.pages} onClick={() => setPage(shown.page + 1)}>
                Next
              </button>
            </div>
          )}
          <p className="small-note">Click a trade to see its day: the index and the option minute by minute, with the entry and exit marked.</p>
        </>
      )}
    </Panel>
  )
}

/** The chart answer as the page reads it: every part optional, anything else ignored. */
function readChart(raw: unknown): LabTradeChart {
  const b = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : {}
  const point = (v: unknown) => {
    const p = v && typeof v === 'object' ? (v as Record<string, unknown>) : null
    return p && (typeof p.t === 'number' || typeof p.t === 'string') && typeof p.price === 'number' ? { t: p.t, price: p.price } : null
  }
  const num = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) ? v : null)
  return {
    index: Array.isArray(b.index) ? (b.index as LabTradeChart['index']) : [],
    option: Array.isArray(b.option) ? (b.option as LabTradeChart['option']) : [],
    entry: point(b.entry),
    exit: point(b.exit),
    target: num(b.target),
    stop: num(b.stop),
  }
}

function TradeModal({ runId, trade, onClose }: { runId: number; trade: LabTradeRow; onClose: () => void }) {
  const viewOnly = useViewOnly()
  const chart = useLabTradeChart(runId, trade.n, !viewOnly)
  const cardRef = useDialogChrome(onClose)
  const data = useMemo(() => (chart.data ? readChart(chart.data) : null), [chart.data])

  return (
    <div
      className="modal"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose()
      }}
    >
      <div className="modal__card sl-trade-modal" role="dialog" aria-modal="true" aria-labelledby="sl-trade-title" tabIndex={-1} ref={cardRef}>
        <div className="modal__body">
          <div className="modal__head">
            <h2 className="modal__title" id="sl-trade-title">
              Trade {trade.n} · {formatDayWithYear(trade.day)} · {trade.side} {formatNumber(trade.strike)}
            </h2>
            <button type="button" className="btn btn--ghost btn--sm" onClick={onClose} aria-label="Close">
              <IconX style={{ width: 13, height: 13 }} />
            </button>
          </div>
          <dl className="sl-trade-facts">
            <div>
              <dt>Bought</dt>
              <dd className="mono">
                {formatPrice(trade.entry)} at {trade.entry_time}
              </dd>
            </div>
            <div>
              <dt>Sold</dt>
              <dd className="mono">
                {formatPrice(trade.exit)} at {trade.exit_time}
              </dd>
            </div>
            <div>
              <dt>Result</dt>
              <dd>{trade.result}</dd>
            </div>
            <div>
              <dt>Points</dt>
              <dd className={`mono ${tone(trade.points) ?? ''}`}>{formatPoints(trade.points)}</dd>
            </div>
            <div>
              <dt>P&L</dt>
              <dd>
                <PnlValue value={trade.pnl} /> <span className="muted">· charges {formatInrWhole(trade.charges)}</span>
              </dd>
            </div>
            <div>
              <dt>Index at entry</dt>
              <dd className="mono">{formatPrice(trade.spot)}</dd>
            </div>
            {trade.stop != null && (
              <div>
                <dt>Stop</dt>
                <dd className="mono">{formatPrice(trade.stop)}</dd>
              </div>
            )}
          </dl>
          {viewOnly ? (
            <p className="small-note">The day's chart is drawn on request, which a view-only account does not make. The trade's figures are above.</p>
          ) : chart.isPending ? (
            <Loading label="Loading the day's minutes…" />
          ) : chart.isError ? (
            <InlineError error={chart.error} />
          ) : data ? (
            <TradeChart data={data} day={trade.day} />
          ) : (
            <p className="empty">No chart came back for this trade.</p>
          )}
        </div>
      </div>
    </div>
  )
}

/* ---------------------------------------------------------------- report */

function Report({ run, result }: { run: LabRun; result: LabResult }) {
  const s = result.summary
  const account = result.account
  const capital = account?.capital ?? run.spec?.capital ?? 0
  const points = useMemo(() => equityPoints(result.equity), [result.equity])
  const [open, setOpen] = useState<LabTradeRow | null>(null)
  const sessions = result.period?.sessions ?? null
  const perDay = s ? tradesPerDay(s.trades, sessions) : null
  const win = s ? winRateReading(s) : null
  const words = wordsList(result.words)
  const notes = wordsList(result.notes)
  const skippedReasons = Object.entries(result.skipped?.by_reason ?? {}).filter(([, n]) => typeof n === 'number' && n > 0)
  const byYear = list(result.by_year)
  const byMonth = list(result.by_month)

  return (
    <>
      {s && (
        <div className="metric-grid">
          <StatTile label="Net, before charges" value={<PnlValue value={s.net} />} tone={tone(s.net)} sub={`profit factor ${s.profit_factor != null ? s.profit_factor.toFixed(2) : '—'}`} />
          <StatTile label="Net, after charges" value={<PnlValue value={s.net_after_charges} />} tone={tone(s.net_after_charges)} sub={`charges ${formatInrWhole(s.charges)}`} />
          <StatTile
            label="Trades"
            value={formatNumber(s.trades)}
            sub={perDay != null ? `${perDay.toFixed(1)} a day over ${formatNumber(sessions)} sessions` : sessions != null ? `over ${formatNumber(sessions)} sessions` : undefined}
          />
          <StatTile label="Win rate" value={formatRate(s.win_rate)} tone={win?.tone} sub={win?.words} />
          <StatTile
            label="Largest drawdown"
            value={formatInrSigned(-Math.abs(s.max_drawdown))}
            tone={s.max_drawdown !== 0 ? 'neg' : undefined}
            sub={s.drawdown_from || s.drawdown_to ? `${formatDayWithYear(s.drawdown_from)} → ${formatDayWithYear(s.drawdown_to)}` : undefined}
          />
          <StatTile
            label="Months up"
            value={`${formatNumber(s.months_up)} of ${formatNumber(s.months)}`}
            tone={s.months > 0 ? (s.months_up * 2 >= s.months ? 'pos' : 'neg') : undefined}
            sub={`days: ${formatNumber(s.days_up)} up, ${formatNumber(s.days_down)} down of ${formatNumber(s.days_traded)} traded`}
          />
          <StatTile label="Average win / loss" value={`${formatInrSigned(s.avg_win)} / ${formatInrSigned(-Math.abs(s.avg_loss))}`} />
          <StatTile
            label="Best / worst day"
            value={`${formatInrSigned(s.best_day?.[1])} / ${formatInrSigned(s.worst_day?.[1])}`}
            sub={s.best_day || s.worst_day ? `${formatDayWithYear(s.best_day?.[0])} · ${formatDayWithYear(s.worst_day?.[0])}` : undefined}
          />
        </div>
      )}

      {account && (
        <Panel
          title={
            <>
              <IconFlask /> {formatInrWhole(capital)} account
            </>
          }
          actions={<span className="muted" style={{ fontSize: 12 }}>the balance is the starting money plus the running total</span>}
        >
          <div className="stat-grid">
            <StatTile
              label="Balance at the end"
              value={formatInrWhole(account.end_after_charges)}
              tone={account.end_after_charges >= capital ? 'pos' : 'neg'}
              sub={`after charges · ${formatInrWhole(account.end)} before them`}
            />
            <StatTile
              label="Lowest balance"
              value={formatInrWhole(account.low)}
              tone={account.low < capital ? 'neg' : undefined}
              sub={account.low_day ? `on ${formatDayWithYear(account.low_day)}` : undefined}
            />
            <StatTile
              label="Could not pay for a trade"
              value={account.cannot_pay_from ? formatDayWithYear(account.cannot_pay_from.day) : 'Never'}
              tone={account.cannot_pay_from ? 'neg' : 'pos'}
              sub={
                account.cannot_pay_from
                  ? `${account.cannot_pay_from.time}: ${formatInrWhole(account.cannot_pay_from.balance)} in the account, ${formatInrWhole(account.cannot_pay_from.needed)} needed`
                  : 'the balance always covered the next premium'
              }
            />
            <StatTile
              label="Hit zero"
              value={account.zero_on ? formatDayWithYear(account.zero_on) : 'Never'}
              tone={account.zero_on ? 'neg' : 'pos'}
              sub={account.zero_on ? 'every trade after it is money the account did not have' : undefined}
            />
          </div>
          {points.length > 0 && (
            <div style={{ marginTop: 14 }}>
              <LabLinesChart points={points} offset={capital} signed={false} ariaLabel={`The ${formatInrWhole(capital)} account's balance each day, before and after charges`} />
            </div>
          )}
        </Panel>
      )}

      {points.length > 0 && (
        <Panel
          title={
            <>
              <IconActivity /> Running total
            </>
          }
          actions={<span className="muted" style={{ fontSize: 12 }}>{formatNumber(points.length)} trading days</span>}
        >
          <LabLinesChart points={points} offset={0} signed ariaLabel="The running total of P&L each day, before and after charges" />
        </Panel>
      )}

      <div className="sl-two">
        <Panel
          title={
            <>
              <IconClock /> By year
            </>
          }
        >
          <PnlBars bars={barsOf(byYear, (k) => k)} ariaLabel="Net P&L each year" unit={byYear.length === 1 ? 'year' : 'years'} />
          <div style={{ marginTop: 10 }}>
            <BreakdownTable rows={byYear} keyLabel="Year" />
          </div>
        </Panel>
        <Panel
          title={
            <>
              <IconClock /> By month
            </>
          }
        >
          <PnlBars bars={barsOf(byMonth, (k) => monthLabel(k).replace(/ (\d{2})(\d{2})$/, ' $2'))} ariaLabel="Net P&L each month" unit={byMonth.length === 1 ? 'month' : 'months'} />
          <div style={{ marginTop: 10 }}>
            <BreakdownTable rows={byMonth} keyLabel="Month" keyText={monthLabel} maxHeight={320} />
          </div>
        </Panel>
      </div>

      <div className="sl-two">
        <Panel title="How trades ended">
          <BreakdownTable rows={list(result.by_exit)} keyLabel="Exit" />
        </Panel>
        <Panel title="By side">
          <BreakdownTable rows={list(result.by_side)} keyLabel="Side" />
        </Panel>
      </div>
      <Panel title="By hour of entry">
        <BreakdownTable rows={list(result.by_hour)} keyLabel="Hour" />
      </Panel>

      <div className="sl-two">
        <Panel title="The rules in words">
          {words.length > 0 ? (
            <ul className="sl-words">
              {words.map((w, i) => (
                <li key={i}>{w}</li>
              ))}
            </ul>
          ) : (
            <p className="empty">The result came without the rules in words.</p>
          )}
        </Panel>
        <Panel title="Skipped and notes">
          <p style={{ margin: '0 0 8px', fontSize: 13 }}>
            {result.skipped?.total ? (
              <>
                <b>{formatNumber(result.skipped.total)}</b> {result.skipped.total === 1 ? 'setup was' : 'setups were'} not traded:
              </>
            ) : (
              'No setup was skipped.'
            )}
          </p>
          {skippedReasons.length > 0 && (
            <div className="tablewrap">
              <table className="table sl-table">
                <tbody>
                  {skippedReasons.map(([reason, n]) => (
                    <tr key={reason}>
                      <td>{reason}</td>
                      <td className="r mono">{formatNumber(n)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          {notes.length > 0 && (
            <ul className="bt-notes">
              {notes.map((n, i) => (
                <li key={i}>{n}</li>
              ))}
            </ul>
          )}
        </Panel>
      </div>

      <TradesPanel run={run} trades={list(result.trades)} onOpen={setOpen} />

      {open && <TradeModal runId={run.id} trade={open} onClose={() => setOpen(null)} />}
    </>
  )
}

/* ------------------------------------------------------------------ page */

export function LabRunPage() {
  const { runId } = useParams()
  const id = runId != null && /^\d+$/.test(runId) ? Number(runId) : null
  const navigate = useNavigate()
  const run = useLabRun(id)
  const stop = useStopLabRun()
  const remove = useDeleteLabRun()
  const viewOnly = useViewOnly()
  const view = run.data
  const active = isLabRunActive(view?.status)
  const result = view?.result ?? null

  if (id == null) {
    return (
      <div className="page">
        <InlineError error={new Error('That is not a run id.')} />
      </div>
    )
  }

  function confirmStop() {
    if (view && window.confirm(`Stop the run "${view.name}"? What it has done so far is not kept as a result.`)) stop.mutate(view.id)
  }
  function confirmDelete() {
    if (view && window.confirm(`Delete the run "${view.name}" and its report? This cannot be undone.`)) {
      remove.mutate(view.id, { onSuccess: () => navigate('/research/strategy-lab') })
    }
  }
  function editAgain() {
    if (!view) return
    const state: LabCarried = { spec: view.spec, from: view.from, to: view.to }
    navigate(view.strategyId != null ? `/research/strategy-lab/${view.strategyId}` : '/research/strategy-lab/new', { state })
  }

  const spec = view?.spec ? normalizeSpec(view.spec) : null
  const period = result?.period

  return (
    <div className="page">
      <header className="page__header">
        <div>
          <h1 className="page__title" style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
            {view ? view.name || spec?.name || `Run ${view.id}` : `Run ${id}`}
            {view && <BacktestStatusBadge status={view.status} progressPercent={view.progress} />}
          </h1>
          <p className="page__subtitle">
            {view ? (
              <>
                {spec ? `${spec.underlying} · ${spec.timeframe}-minute candles · ` : ''}
                {formatDayRange(period?.from ?? view.from, period?.to ?? view.to)}
                {period?.sessions != null ? ` · ${formatNumber(period.sessions)} sessions` : ''}
                <span className="faint">
                  {' '}
                  · run {view.id}
                  {view.startedUtc ? ` · started ${formatDateTime(view.startedUtc)}` : ''}
                  {view.completedUtc ? ` · finished ${formatDateTime(view.completedUtc)}` : ''}
                </span>
              </>
            ) : (
              'Loading the run…'
            )}
          </p>
        </div>
        {view && (
          <div className="run-card__actions">
            {active ? (
              <button type="button" className="btn btn--danger btn--sm" {...writeProps(viewOnly, stop.isPending)} onClick={confirmStop}>
                <IconStop style={{ width: 13, height: 13 }} /> {stop.isPending ? 'Stopping…' : 'Stop'}
              </button>
            ) : null}
            <button type="button" className="btn btn--ghost btn--sm" {...writeProps(viewOnly, remove.isPending)} onClick={confirmDelete}>
              <IconTrash style={{ width: 13, height: 13 }} /> {remove.isPending ? 'Deleting…' : 'Delete'}
            </button>
            <button type="button" className="btn btn--primary btn--sm" {...writeProps(viewOnly, !view.spec, "Open the editor with this run's rules and period")} onClick={editAgain}>
              <IconPen style={{ width: 13, height: 13 }} /> Edit and run again
            </button>
          </div>
        )}
      </header>

      {run.isPending && <Loading label="Loading the run…" />}
      {run.isError && !view && <InlineError error={run.error} />}
      {run.isError && view && (
        <p className="small-note warn" role="status" style={{ margin: 0 }}>
          Refresh failed — showing the last loaded report.
        </p>
      )}
      {stop.isError && <InlineError error={stop.error} />}
      {remove.isError && <InlineError error={remove.error} />}

      {view && (
        <>
          {active && <Progress run={view} />}
          {view.status === 'Failed' && (
            <div className="alert alert--error" role="alert">
              <span>
                <b>The run failed:</b> {view.error || view.message || 'the runner stopped without a reason.'}
              </span>
            </div>
          )}
          {view.status === 'Stopped' && (
            <div className="alert alert--warn" role="status">
              <span>Stopped before it finished{view.message ? `: ${view.message}` : '.'}</span>
            </div>
          )}
          {result ? (
            <Report run={view} result={result} />
          ) : view.status === 'Completed' ? (
            <p className="empty">The run finished but sent no report.</p>
          ) : null}
          <p className="small-note">
            Option prices are real minute bars; a trade the data cannot price is skipped, never filled at a guess. Lot sizes are today's
            for every year. <Link to="/research/strategy-lab">All strategies and runs</Link>
          </p>
        </>
      )}
    </div>
  )
}
