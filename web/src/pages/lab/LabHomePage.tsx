/**
 * Strategy Lab — the module's home (/research/strategy-lab): the strategies the owner
 * has saved, with when each was last changed and what its latest run made,
 * and the recent runs, with their progress while they run. New strategy opens
 * the editor; a row opens its strategy or its report.
 */

import { useState } from 'react'
import { Link } from 'react-router-dom'
import { InlineError, Panel, QueryBoundary } from '../../components/ui'
import { WriteLink } from '../../components/WriteLink'
import { useViewOnly, writeProps } from '../../lib/auth'
import { IconClock, IconFlask, IconPlus, IconStop, IconTrash } from '../../components/icons'
import { formatDateTime, formatNumber } from '../../lib/format'
import { isLabRunActive, type LabRunSummary, type LabStrategySummary } from '../../lib/lab'
import { PnlValue } from '../strategies/shared'
import { BacktestStatusBadge, formatDayRange } from '../backtesting/shared'
import { useDeleteLabRun, useDeleteLabStrategy, useLabRuns, useLabStrategies, useStopLabRun } from './useLab'
import '../backtesting/backtesting.css'
import './lab.css'

const RECENT_RUNS = 25

function StrategyRow({ strategy }: { strategy: LabStrategySummary }) {
  const remove = useDeleteLabStrategy()
  const viewOnly = useViewOnly()
  const last = strategy.lastRun
  function confirmDelete() {
    if (window.confirm(`Delete "${strategy.name}"? Its runs stay in the list below. This cannot be undone.`)) remove.mutate(strategy.id)
  }
  return (
    <>
      <tr>
        <td className="bt-runs__name" title={strategy.name}>
          <Link to={`/research/strategy-lab/${strategy.id}`}>
            <b>{strategy.name || `Strategy ${strategy.id}`}</b>
          </Link>
        </td>
        <td className="muted">{formatDateTime(strategy.updatedUtc)}</td>
        <td className="r">
          {last && last.net != null ? (
            last.id != null ? (
              <Link to={`/research/strategy-lab/runs/${last.id}`} title="Open that run's report">
                <PnlValue value={last.net} />
              </Link>
            ) : (
              <PnlValue value={last.net} />
            )
          ) : last?.status ? (
            <span className="muted">{last.status}</span>
          ) : (
            <span className="muted">not run yet</span>
          )}
          {last?.createdUtc && <span className="cell-sub">{formatDateTime(last.createdUtc)}</span>}
        </td>
        <td className="r bt-runs__act">
          <span className="chip-row" style={{ justifyContent: 'flex-end' }}>
            <Link className="btn btn--sm" to={`/research/strategy-lab/${strategy.id}`}>
              Open
            </Link>
            <button type="button" className="btn btn--ghost btn--sm" {...writeProps(viewOnly, remove.isPending, 'Delete this strategy')} onClick={confirmDelete} aria-label={`Delete ${strategy.name}`}>
              <IconTrash style={{ width: 13, height: 13 }} />
            </button>
          </span>
        </td>
      </tr>
      {remove.isError && (
        <tr>
          <td colSpan={4}>
            <InlineError error={remove.error} />
          </td>
        </tr>
      )}
    </>
  )
}

function RunRow({ run }: { run: LabRunSummary }) {
  const stop = useStopLabRun()
  const remove = useDeleteLabRun()
  const viewOnly = useViewOnly()
  const active = isLabRunActive(run.status)
  function confirmStop() {
    if (window.confirm(`Stop the run "${run.name}"?`)) stop.mutate(run.id)
  }
  function confirmDelete() {
    if (window.confirm(`Delete the run "${run.name}" and its report? This cannot be undone.`)) remove.mutate(run.id)
  }
  return (
    <>
      <tr>
        <td className="bt-runs__name" title={run.name}>
          <Link to={`/research/strategy-lab/runs/${run.id}`}>
            <b>{run.name || `Run ${run.id}`}</b>
          </Link>
          <span className="cell-sub">{formatDateTime(run.createdUtc)}</span>
        </td>
        <td className="mono">{run.underlying}</td>
        <td className="muted">{formatDayRange(run.from, run.to)}</td>
        <td>
          <BacktestStatusBadge status={run.status} progressPercent={run.progress} stacked />
          {active && (
            <div className="progress" style={{ marginTop: 4, maxWidth: 120 }} role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(run.progress ?? 0)} aria-label={`Progress of ${run.name}`}>
              <div className="progress__bar" style={{ width: `${Math.max(0, Math.min(100, run.progress ?? 0))}%` }} />
            </div>
          )}
        </td>
        <td className="r">{run.net != null ? <PnlValue value={run.net} /> : <span className="muted">—</span>}</td>
        <td className="r">{run.trades != null ? formatNumber(run.trades) : <span className="muted">—</span>}</td>
        <td className="r bt-runs__act">
          <span className="chip-row" style={{ justifyContent: 'flex-end' }}>
            <Link className="btn btn--sm" to={`/research/strategy-lab/runs/${run.id}`}>
              Open
            </Link>
            {active && (
              <button type="button" className="btn btn--danger btn--sm" {...writeProps(viewOnly, stop.isPending, 'Stop this run')} onClick={confirmStop}>
                <IconStop style={{ width: 12, height: 12 }} /> {stop.isPending ? 'Stopping…' : 'Stop'}
              </button>
            )}
            <button type="button" className="btn btn--ghost btn--sm" {...writeProps(viewOnly, remove.isPending, active ? 'Stop this run and delete it' : 'Delete this run and its report')} onClick={confirmDelete} aria-label={`Delete run ${run.name}`}>
              <IconTrash style={{ width: 13, height: 13 }} />
            </button>
          </span>
        </td>
      </tr>
      {(stop.isError || remove.isError) && (
        <tr>
          <td colSpan={7}>
            <InlineError error={stop.error ?? remove.error} />
          </td>
        </tr>
      )}
    </>
  )
}

export function LabHomePage() {
  const strategies = useLabStrategies()
  const runs = useLabRuns()
  const [allRuns, setAllRuns] = useState(false)

  return (
    <div className="page">
      <header className="page__header">
        <div>
          <h1 className="page__title">Strategy Lab</h1>
          <p className="page__subtitle">
            Write an option-buying strategy in your own words, see how the desk read it, change any rule or indicator, and backtest it on
            years of NIFTY, BANKNIFTY and SENSEX minute data with a full report.
          </p>
        </div>
        <WriteLink className="btn btn--primary" to="/research/strategy-lab/new">
          <IconPlus style={{ width: 14, height: 14 }} /> New strategy
        </WriteLink>
      </header>

      <Panel
        title={
          <>
            <IconFlask /> Saved strategies
          </>
        }
        actions={strategies.data ? <span className="small-note" style={{ margin: 0 }}>{formatNumber(strategies.data.length)} saved</span> : null}
      >
        <QueryBoundary query={strategies} empty="No strategy saved yet. Start with New strategy: write the rules in your words and the desk fills in the form.">
          {(list) => (
            <div className="tablewrap">
              <table className="table bt-runs">
                <thead>
                  <tr>
                    <th>Name</th>
                    <th>Last updated</th>
                    <th className="r">Last run net</th>
                    <th className="bt-runs__act" aria-label="Actions" />
                  </tr>
                </thead>
                <tbody>
                  {[...list]
                    .sort((a, b) => (b.updatedUtc ?? '').localeCompare(a.updatedUtc ?? ''))
                    .map((s) => (
                      <StrategyRow key={s.id} strategy={s} />
                    ))}
                </tbody>
              </table>
            </div>
          )}
        </QueryBoundary>
      </Panel>

      <Panel
        title={
          <>
            <IconClock /> Recent runs
          </>
        }
        actions={runs.data ? <span className="small-note" style={{ margin: 0 }}>{formatNumber(runs.data.length)} in all</span> : null}
      >
        <QueryBoundary query={runs} empty="No run yet. Open a strategy, pick a period and press Run.">
          {(list) => (
            <>
              <div className="tablewrap">
                <table className="table bt-runs">
                  <thead>
                    <tr>
                      <th>Run</th>
                      <th>Index</th>
                      <th>Period</th>
                      <th>Status</th>
                      <th className="r">Net</th>
                      <th className="r">Trades</th>
                      <th className="bt-runs__act" aria-label="Actions" />
                    </tr>
                  </thead>
                  <tbody>
                    {(allRuns ? list : list.slice(0, RECENT_RUNS)).map((r) => (
                      <RunRow key={r.id} run={r} />
                    ))}
                  </tbody>
                </table>
              </div>
              {list.length > RECENT_RUNS && (
                <button type="button" className="btn btn--ghost btn--sm" style={{ marginTop: 8 }} onClick={() => setAllRuns((v) => !v)}>
                  {allRuns ? `Show the latest ${RECENT_RUNS}` : `Show all ${formatNumber(list.length)}`}
                </button>
              )}
            </>
          )}
        </QueryBoundary>
      </Panel>
    </div>
  )
}
