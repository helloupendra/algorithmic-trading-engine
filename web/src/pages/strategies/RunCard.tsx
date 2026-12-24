/**
 * Strategies module — the run card: one RUN (a strategy on one underlying)
 * with its spot, P&L, risk rules, every position as a row (closed legs stay
 * with quantity 0), and the activity / runner-output disclosures.
 *
 * Each open row has a "Carry" tick (27 Sep): in the manual book it keeps a
 * position past its exchange's close, in a strategy run it moves the leg to
 * the owner's manual book when the market close stops the run. A leg that
 * moved stays here as a "Carried" row; in the book it says which run it came
 * from.
 *
 * Shared by the Live runner (one card per running or just-stopped run) and
 * the Run history detail page (one card for any run ever started, read-only
 * for a trader who did not start it). Everything is keyed by runId — a
 * strategy may be live on several underlyings at once.
 */

import { useEffect, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import {
  useClosePositions,
  useLiveSummaryNow,
  useSetCarryForward,
  useSetRunCarryForward,
  useStopStrategy,
  useRepricedRunView,
  useStrategyLive,
  useStrategyLogs,
  useUpdateRunRisk,
} from '../../lib/queries'
import { formatAge, formatInrSigned, formatInrWhole, formatLots, formatNumber, formatPrice, formatTimeOnDay } from '../../lib/format'
import { formatContract } from '../../lib/symbols'
import { brokerSaleNote } from '../../lib/liveTrading'
import { activeWord, startedWord, stopOffered } from '../../lib/manualBook'
import { positionRowClass, positionValues } from '../../lib/positions'
import {
  formatDelta,
  formatThetaPerDay,
  greeksNote,
  greeksTitle,
  ltpAgeNote,
  thetaTone,
  totalsNote,
} from '../../lib/greeks'
import { effectiveRisk, isRiskEmpty, parseRiskDraft, riskChips, riskDraftFrom } from '../../lib/risk'
import { carriedNote, carryControl, carryHint, positionCountsNote, stopCarryWarning } from '../../lib/carry'
import type { CarryContext } from '../../lib/carry'
import { liveNet } from '../../lib/strategyList'
import { hasOwnName, strategyName } from '../../lib/strategyNames'
import { useEntryPlan } from './useEntryPlan'
import { answerAsOf } from '../../lib/asOf'
import type { RiskDraft, RiskDraftField } from '../../lib/risk'
import { Badge, FlashPrice, InlineError, Loading } from '../../components/ui'
import { RiskRulesForm } from '../../components/RiskRulesForm'
import { IconShield, IconStop } from '../../components/icons'
import type {
  LivePosition,
  RiskRules,
  StrategyActiveRun,
  StrategyLastExit,
  StrategyLiveView,
} from '../../lib/types'
import {
  ActivityList,
  CategoryBadge,
  ConsoleOutput,
  Disclosure,
  PnlValue,
  PositionPnlCell,
  PositionValueCell,
} from './shared'

/* ------------------------------------------------------------------ helpers */

function contractLabel(p: LivePosition): string {
  return p.contract?.label || formatContract(p.symbol)
}

/** "2026-09-11" → "11 Sep": the replayed day, read as an IST calendar date. */
function recapDayLabel(day: string): string {
  const at = new Date(`${day}T12:00:00+05:30`)
  return Number.isNaN(at.getTime())
    ? day
    : at.toLocaleDateString('en-IN', { day: 'numeric', month: 'short', timeZone: 'Asia/Kolkata' })
}

/** What the card needs to know about the strategy — a catalogue item fits, so does a history row. */
export interface RunCardStrategy {
  name: string
  category: string | null
}

/* ------------------------------------------------------------- risk metric */

function RiskMetric({
  label,
  limit,
  used,
  kind,
}: {
  label: string
  limit: number
  used: number
  kind: 'stop' | 'target'
}) {
  const pct = limit > 0 ? Math.min(100, (Math.max(0, used) / limit) * 100) : 0
  const modifier =
    kind === 'target' ? 'progress__bar--pos' : pct >= 100 ? 'progress__bar--neg' : pct >= 70 ? 'progress__bar--warn' : ''
  return (
    <div className="metric">
      <div className="metric__label">{label}</div>
      <div className="metric__value">{formatInrWhole(limit)}</div>
      <div className="metric__sub">{pct.toFixed(0)}% of the way</div>
      <div
        className="progress"
        role="progressbar"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.round(pct)}
        aria-label={label}
      >
        <div className={`progress__bar ${modifier}`} style={{ width: `${pct}%` }} />
      </div>
    </div>
  )
}

/* ------------------------------------------------------------ risk section */

/**
 * The run's risk rules at all three levels: chips for what is set, the
 * overall stop-loss / target progress bars, and — while the run is live and
 * the viewer may control it — an inline editor whose Save PATCHes the rules
 * so the guard applies them on its next sweep. Shown even when nothing is
 * set, so the operator sees "No risk rules · Set" rather than a silent
 * absence of protection.
 */
function RiskSection({
  runId,
  view,
  isActive,
  canEdit,
}: {
  runId: number
  view: StrategyLiveView
  isActive: boolean
  canEdit: boolean
}) {
  const update = useUpdateRunRisk()
  const [editing, setEditing] = useState(false)
  const [draft, setDraft] = useState<RiskDraft>(riskDraftFrom(null))
  const [invalidField, setInvalidField] = useState<RiskDraftField | null>(null)
  // Bumped on every failed save so the form re-focuses the same field on a repeat.
  const [invalidNonce, setInvalidNonce] = useState(0)
  const [validation, setValidation] = useState<string | null>(null)

  // The three-level object when the API sends one, else the overall
  // shorthands an older build carries.
  const rules: RiskRules = effectiveRisk(view)
  const chips = riskChips(rules)
  const empty = isRiskEmpty(rules)
  // The risk guard judges the overall stop-loss and target on net P&L, after
  // charges (StrategyRiskGuardService.OverallNet, 27 Sep): measured on gross,
  // the meters showed a run the guard had stopped as short of its stop.
  const total = liveNet(view.pnl)
  const overallSl = rules.overall?.stopLoss ?? null
  const overallTg = rules.overall?.target ?? null
  const groups = (view.groups ?? []).filter((g) => g.openLegs > 0)
  const showGroups = !!rules.group && groups.length > 0

  // The run ended while the editor was open: there is nothing left to PATCH.
  useEffect(() => {
    if (!isActive && editing) setEditing(false)
  }, [isActive, editing])

  function beginEdit() {
    setDraft(riskDraftFrom(rules))
    setInvalidField(null)
    setValidation(null)
    update.reset()
    setEditing(true)
  }

  function cancel() {
    setEditing(false)
    setInvalidField(null)
    setValidation(null)
    update.reset()
  }

  function save() {
    setValidation(null)
    setInvalidField(null)
    const parsed = parseRiskDraft(draft)
    if (parsed.rules === null) {
      setInvalidField(parsed.field)
      setInvalidNonce((n) => n + 1)
      setValidation(parsed.error)
      return
    }
    update.mutate({ runId, risk: parsed.rules }, { onSuccess: () => setEditing(false) })
  }

  return (
    <section className="risk-section" aria-label={`Risk rules of run ${runId}`}>
      <div className="risk-section__head">
        <span className="risk-section__title">
          <IconShield /> Risk
        </span>
        <span className="risk-section__chips">
          {empty ? (
            <span className="muted" style={{ fontSize: 12.5 }}>
              No risk rules
            </span>
          ) : (
            chips.map((c) => (
              <Badge key={c.level} tone={c.level === 'overall' ? 'accent' : 'neutral'}>
                {c.label}
              </Badge>
            ))
          )}
        </span>
        {isActive && canEdit && !editing && (
          <div className="risk-section__actions">
            <button
              type="button"
              className="btn btn--ghost btn--sm"
              onClick={beginEdit}
              title="Change the rules of this run — the guard applies them on its next sweep"
            >
              {empty ? 'Set' : 'Edit'}
            </button>
          </div>
        )}
      </div>

      {!editing && (overallSl != null || overallTg != null || showGroups) && (
        <div className="risk-section__bars">
          {overallSl != null && (
            <RiskMetric label="Overall stop-loss" limit={overallSl} used={-Math.min(total, 0)} kind="stop" />
          )}
          {overallTg != null && (
            <RiskMetric label="Overall target" limit={overallTg} used={Math.max(total, 0)} kind="target" />
          )}
          {showGroups && (
            <div className="metric">
              <div className="metric__label">Open groups</div>
              <div className="metric__value" style={{ whiteSpace: 'normal' }}>
                {groups.map((g, i) => (
                  <span key={g.groupId} className="mono" title={`${g.openLegs} open · ${g.closedLegs} closed`}>
                    {i > 0 ? ' · ' : ''}
                    {g.groupId} <PnlValue value={g.pnl} />
                  </span>
                ))}
              </div>
              <div className="metric__sub">
                group SL {rules.group?.stopLoss != null ? formatInrWhole(rules.group.stopLoss) : '—'} · target{' '}
                {rules.group?.target != null ? formatInrWhole(rules.group.target) : '—'}
              </div>
            </div>
          )}
        </div>
      )}

      {editing && (
        <div
          className="risk-section__editor"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              e.stopPropagation()
              cancel()
            }
          }}
        >
          <RiskRulesForm
            value={draft}
            onChange={(next) => {
              setDraft(next)
              setInvalidField(null)
            }}
            idPrefix={`run-${runId}-risk`}
            invalidField={invalidField}
            invalidNonce={invalidNonce}
            disabled={update.isPending}
            autoFocus
          />
          {validation && (
            <div className="alert alert--error" role="alert">
              {validation}
            </div>
          )}
          {update.isError && <InlineError error={update.error} />}
          <div className="risk-section__editor-foot">
            <button type="button" className="btn btn--primary btn--sm" disabled={update.isPending} onClick={save}>
              {update.isPending ? 'Saving…' : 'Save'}
            </button>
            <button type="button" className="btn btn--ghost btn--sm" disabled={update.isPending} onClick={cancel}>
              Cancel
            </button>
            <span className="faint" style={{ fontSize: 12 }}>
              Esc cancels · applies on the guard's next sweep; the change is logged in Activity
            </span>
          </div>
        </div>
      )}
    </section>
  )
}

/* ---------------------------------------------------------- positions table */

/**
 * The greeks column group of one row: delta (IV and source under it), theta
 * in rupees a day for THIS position, and vega in rupees per point of IV.
 * Rupees carry the P&L colours: a bought option's theta is a cost (red), a
 * written one's income (green). Stale figures dim and say "as of" rather than
 * pass for now. A closed leg has none; an open option nothing could price
 * says so on hover instead of showing zeros.
 */
function GreeksCells({ p }: { p: LivePosition }) {
  const g = p.greeks
  if (p.status !== 'Open' || !g) {
    const why =
      p.status === 'Open'
        ? 'Not priced: no live quote for this contract or its underlying yet'
        : undefined
    return (
      <>
        <td className="r greeks-first" title={why}>
          <span className="faint">—</span>
        </td>
        <td className="r" title={why}>
          <span className="faint">—</span>
        </td>
        <td className="r" title={why}>
          <span className="faint">—</span>
        </td>
      </>
    )
  }
  const title = greeksTitle(g)
  const dim = g.stale ? 'muted' : ''
  const deltaOne = g.source === 'delta-one'
  return (
    <>
      <td className={`r mono greeks-first ${dim}`} title={title}>
        {formatDelta(g.delta)}
        <span className="cell-sub">{greeksNote(g)}</span>
      </td>
      <td className="r mono" title={title}>
        {deltaOne ? (
          <span className="faint">—</span>
        ) : (
          <>
            <span className={g.stale ? 'muted' : thetaTone(g.thetaRupeesPerDay)}>
              {formatThetaPerDay(g.thetaRupeesPerDay)}
            </span>
            <span className="cell-sub">{g.theta.toFixed(2)} pts/unit</span>
          </>
        )}
      </td>
      <td className={`r mono ${dim}`} title={title}>
        {deltaOne ? (
          <span className="faint">—</span>
        ) : (
          <>
            {formatInrSigned(g.vegaRupeesPerIvPoint)}
            <span className="cell-sub">per 1% IV</span>
          </>
        )}
      </td>
    </>
  )
}

/**
 * The run's own carry setting (17 Nov): "agr trade carry hoga toh yeh apne ap
 * tick ho jana chaiye" — from the run's setting. On, every position the run
 * opens starts ticked and the open ones are ticked now; one row can still be
 * changed by hand. Shown for a strategy run whose API knows the setting.
 */
function RunCarrySwitch({
  runId,
  on,
  canControl,
  canCarryForward,
}: {
  runId: number
  on: boolean
  canControl: boolean
  canCarryForward: boolean
}) {
  const set = useSetRunCarryForward()
  const disabled = !canControl || !canCarryForward || set.isPending
  const title = !canControl
    ? 'Only the owner of this run or an admin can change carry forward'
    : !canCarryForward
      ? 'This run is not live — nothing will carry its positions now'
      : on
        ? 'Untick to make every position of this run intraday again'
        : 'Tick to carry every position of this run overnight: each new entry starts ticked, and the open ones are ticked now'
  return (
    <div className="run-carry">
      <label className="run-carry__label" title={title}>
        <input
          type="checkbox"
          className="carry-check"
          checked={on}
          disabled={disabled}
          onChange={(e) => set.mutate({ runId, carryForward: e.target.checked })}
        />
        <span>
          <b>Carry every position overnight</b>
          <span className="run-carry__sub">
            {on
              ? 'On: each new entry is ticked by itself; at the close the ticked legs move to the manual book.'
              : 'Off: positions are intraday unless you tick one below.'}
          </span>
        </span>
      </label>
      {set.isError && <InlineError error={set.error} />}
    </div>
  )
}

function PositionsTable({
  positions,
  runId,
  runActive,
  canClose,
  carry: carryContext,
}: {
  positions: LivePosition[]
  runId: number
  /** Whether the run is still going: its closed rows stay dimmed while it can open another leg. */
  runActive: boolean
  /**
   * Whether the viewer may square off. NOT tied to the run being live: a run
   * stopped with flatten=false still holds open positions somebody has to be
   * able to close, and the manual book has no runner process at all, so it
   * reports isActive=false while its positions are genuinely open.
   */
  canClose: boolean
  /**
   * The carry-forward tick's context, or null when the API predates it (the
   * Carry column is then left out rather than shown as ticks that cannot work).
   */
  carry: CarryContext | null
}) {
  // The greeks columns appear once any open leg has figures (an API older
  // than 27 Sep sends none, and a finished run has no open leg to price).
  const showGreeks = positions.some((p) => p.status === 'Open' && p.greeks != null)
  const anyOpen = positions.some((p) => p.status === 'Open')

  const close = useClosePositions()
  const liveSummary = useLiveSummaryNow()
  // Which row was asked for, so only that row shows "Closing…" while several
  // are squared off one after another.
  const [closingId, setClosingId] = useState<number | null>(null)

  // The carry-forward tick (27 Sep). One row at a time, like Square off.
  const setCarry = useSetCarryForward()
  const [carryingId, setCarryingId] = useState<number | null>(null)
  const showCarry = carryContext != null

  function toggleCarry(p: LivePosition, next: boolean) {
    setCarryingId(p.id)
    setCarry.mutate({ runId, positionId: p.id, carryForward: next }, { onSettled: () => setCarryingId(null) })
  }

  function confirmClose(p: LivePosition) {
    const msg =
      `Square off ${contractLabel(p)} at the last price?\n\n` +
      `This closes only this position — the run keeps trading and may open another.\n\n` +
      brokerSaleNote(liveSummary, runId, p.symbol, () => contractLabel(p))
    if (!window.confirm(msg)) return
    setClosingId(p.id)
    close.mutate(
      { runId, positionIds: [p.id] },
      { onSettled: () => setClosingId(null) },
    )
  }

  return (
    <div className="tablewrap tablewrap--rows5">
      {close.isError && <InlineError error={close.error} />}
      {setCarry.isError && <InlineError error={setCarry.error} />}
      <table className="table">
        <thead>
          <tr>
            <th>Contract</th>
            <th>Side</th>
            <th className="r">Lots</th>
            <th className="r">Lot size</th>
            <th className="r">Qty</th>
            <th className="r" title="Entry premium and the time the position was opened (IST)">Entry</th>
            <th className="r" title="Closing fill and the time the position was closed (IST)">Exit</th>
            <th className="r">LTP</th>
            <th className="r" title="Entry premium × quantity; open rows also show the value at the last price">
              Value
            </th>
            <th className="r">P&L</th>
            {showGreeks && (
              <>
                <th
                  className="r greeks-first"
                  title="Delta per unit (the option's move per 1-point move in the underlying), with IV and where the figures came from"
                >
                  Δ · IV
                </th>
                <th
                  className="r"
                  title="Theta for this position: rupees a day of time is worth to it — negative when you bought (time costs you), positive when you sold (time pays you)"
                >
                  Θ ₹/day
                </th>
                <th className="r" title="Vega for this position: rupees it makes or loses on a one-point rise in implied volatility">
                  Vega ₹
                </th>
              </>
            )}
            <th className="r" title="Stop-loss and target set on this position when it was opened">
              SL / Target
            </th>
            {showCarry && (
              <th
                className="c"
                title={carryHint(carryContext.isManualBook)}
              >
                Carry
              </th>
            )}
            <th>Status</th>
            {canClose && <th aria-label="Actions" />}
          </tr>
        </thead>
        <tbody>
          {positions.map((p) => {
            const open = p.status === 'Open'
            const carried = p.status === 'Carried'
            const values = positionValues({ ...p, mark: p.ltp })
            // A carried leg before today's first tick is still on the last
            // session's price: say how old it is rather than let it read as now.
            const ltpAge = open ? ltpAgeNote(p.ltpUpdatedUtc) : null
            const moved = carriedNote(p)
            const tick = carryContext ? carryControl(p, carryContext) : null
            return (
              <tr key={p.id} className={positionRowClass(open, anyOpen, runActive)}>
                <td className="mono" title={`${p.symbol} · group ${p.groupId}`}>
                  {contractLabel(p)}
                  {moved && <span className="cell-sub">{moved}</span>}
                  {/* Under the name rather than beside Open: the Status column
                      stays one badge wide, so the table does not grow. */}
                  {open && p.carryForward && (
                    <span className="cell-sub">
                      <Badge tone="live">Carry forward</Badge>
                    </span>
                  )}
                </td>
                <td>
                  <Badge tone={p.side === 'BUY' ? 'pos' : 'neg'}>{p.side}</Badge>
                </td>
                <td className="r">{formatNumber(p.lots)}</td>
                <td className="r muted">{formatNumber(p.lotSize)}</td>
                <td className="r">{formatNumber(p.quantity)}</td>
                <td className="r mono">
                  {formatPrice(p.entryPrice)}
                  <span className="cell-sub">{formatTimeOnDay(p.openedUtc)}</span>
                </td>
                <td className="r mono">
                  {carried ? (
                    <>
                      <span className="muted">→ book</span>
                      <span className="cell-sub">{formatTimeOnDay(p.closedUtc)}</span>
                    </>
                  ) : open || p.exitPrice == null ? (
                    <span className="muted">—</span>
                  ) : (
                    <>
                      {formatPrice(p.exitPrice)}
                      <span className="cell-sub">{formatTimeOnDay(p.closedUtc)}</span>
                    </>
                  )}
                </td>
                <td className="r">
                  {open ? (
                    <>
                      <FlashPrice value={p.ltp} />
                      {ltpAge && <span className="cell-sub">{ltpAge}</span>}
                    </>
                  ) : (
                    <span className="muted">—</span>
                  )}
                </td>
                <PositionValueCell values={values} open={open} />
                <PositionPnlCell pnl={p.pnl} values={values} />
                {showGreeks && <GreeksCells p={p} />}
                <td className="r mono" style={{ whiteSpace: 'nowrap' }}>
                  {p.stopLossPrice == null && p.targetPrice == null ? (
                    <span className="faint">—</span>
                  ) : (
                    <>
                      <span className="neg">{p.stopLossPrice == null ? '—' : formatPrice(p.stopLossPrice)}</span>
                      <span className="faint"> / </span>
                      <span className="pos">{p.targetPrice == null ? '—' : formatPrice(p.targetPrice)}</span>
                    </>
                  )}
                </td>
                {showCarry && (
                  <td className="c">
                    {tick?.show ? (
                      <input
                        type="checkbox"
                        className="carry-check"
                        checked={tick.checked}
                        disabled={tick.disabled || carryingId === p.id}
                        title={tick.title}
                        aria-label={`Carry forward ${contractLabel(p)}`}
                        onChange={(e) => toggleCarry(p, e.target.checked)}
                      />
                    ) : (
                      <span className="faint">—</span>
                    )}
                  </td>
                )}
                <td>
                  {open ? (
                    <Badge tone="accent">Open</Badge>
                  ) : carried ? (
                    <Badge tone="warn">Carried</Badge>
                  ) : (
                    <Badge>Closed</Badge>
                  )}
                </td>
                {canClose && (
                  <td className="r">
                    {open && (
                      <button
                        type="button"
                        className="btn btn--sm btn--danger"
                        onClick={() => confirmClose(p)}
                        disabled={close.isPending}
                        title="Square off this position at the last price and leave the run trading"
                      >
                        {closingId === p.id ? 'Closing…' : 'Square off'}
                      </button>
                    )}
                  </td>
                )}
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}

/* ------------------------------------------------------------ runner output */

/**
 * The runner's recent output. Polled while the run is live; fetched once for a
 * finished run, whose last lines (the traceback of a crashed runner included)
 * the API retains after the process exits.
 */
function RunnerOutput({
  runId,
  isActive,
  adopted = false,
}: {
  runId: number
  isActive: boolean
  /**
   * Adopted after an API restart: the API holds the process but not its
   * pipes. Its output still arrives, from the runner's own log file, as every
   * run's does.
   */
  adopted?: boolean
}) {
  const logs = useStrategyLogs(runId, isActive)
  const { refetch } = logs

  // The run ended while this box was open: the last poll predates the exit,
  // so pull the retained snapshot once instead of showing a stale tail.
  const wasActive = useRef(isActive)
  useEffect(() => {
    if (wasActive.current && !isActive) void refetch()
    wasActive.current = isActive
  }, [isActive, refetch])

  const lines = Array.isArray(logs.data) ? logs.data : []
  let placeholder: string
  if (logs.isPending) placeholder = 'Loading runner output…'
  else if (logs.isError) placeholder = 'Could not load the runner output.'
  else if (adopted)
    placeholder =
      'Adopted after an API restart. Its output is read from logs/engine/runner-<runId>-<pid>.log on the API host, which has no lines yet.'
  else if (!isActive) placeholder = 'No output was retained for this run.'
  else placeholder = 'No output yet — the runner prints a [CONFIG] line at startup and a [STATUS] line every 10 s.'
  return <ConsoleOutput lines={lines} placeholder={placeholder} />
}

/* ---------------------------------------------------------------- run card */

export interface RunCardProps {
  strategy: RunCardStrategy
  runId: number
  /** Registry snapshot of a live run — paints the header before the live view loads. */
  run: StrategyActiveRun | null
  /** Exit record of a finished run — same purpose. */
  exit: StrategyLastExit | null
  /**
   * Stop and risk editing are offered (an admin, or the user who started the
   * run). The API enforces the same rule; this only hides what would 403.
   */
  canControl?: boolean
  /** Offered on a finished card; when absent there is no Dismiss button (the history detail). */
  onDismiss?: () => void
  dismissTitle?: string
  /** Extra disclosures rendered after Activity and Runner output (the order ledger). */
  children?: ReactNode
  /** A "Chart & story" link to the run's own page; off on that page itself. */
  storyLink?: boolean
}

export function RunCard({
  strategy,
  runId,
  run,
  exit,
  canControl = true,
  onDismiss,
  dismissTitle,
  children,
  storyLink = true,
}: RunCardProps) {
  const live = useStrategyLive(runId, true)
  const stop = useStopStrategy()
  const liveSummary = useLiveSummaryNow()
  const [showActivity, setShowActivity] = useState(false)
  const [showOutput, setShowOutput] = useState(false)

  // Prices at the speed of the feed, not of the poll: the open legs and, while
  // the run is live, its spot are pushed, and the view is re-priced from them
  // (lib/liveMarks.ts) so the LTP column, each row's P&L, the tiles and the
  // risk meters move together. The poll (a second without the socket, 15 s
  // with it) still brings everything else: fills, stops, realized, charges.
  // The page totals above the cards re-price the same way
  // (useStrategyLivesRepriced), so a total is always the sum of its cards.
  const view = useRepricedRunView(live.data, answerAsOf(live))
  // A TrendRider-family run says where and when it buys, or why not today.
  const entry = useEntryPlan(view, Date.now())
  // What the card knows: the run's view, or the list row or exit it came
  // from. With none of them (a first load) it says so, rather than reading
  // as a stopped run that started at "—".
  const known = view != null || run != null || exit != null
  const isActive = view ? view.isActive : run != null
  const positions = view?.positions ?? []
  const openCount = positions.filter((p) => p.status === 'Open').length
  const underlying = view?.underlying ?? run?.underlying ?? exit?.underlying ?? null
  const stopReason = view?.stopReason ?? exit?.reason ?? null
  const startedBy = view?.startedBy ?? run?.startedBy ?? null
  // Whose account this is. Said only when it differs from who started it —
  // the morning job starts every account's runs as the admin.
  const owner = view?.ownerName ?? run?.ownerName ?? null
  const ownerNote = owner && owner !== startedBy ? `${owner} · ` : ''
  // The API's own rule when it sent one; otherwise what the caller decided.
  const mayControl = view?.canControl ?? canControl
  const startedUtc = view?.startedUtc ?? run?.startedUtc ?? null
  const stoppedUtc = view?.stoppedUtc ?? exit?.atUtc ?? null
  // The meta line's times, each once it is known: a first load has neither,
  // and a card made from a recent exit has the stop before the view brings
  // the start. "started · —" read as a fact about the run.
  const when = [
    startedUtc != null ? `${startedWord(view?.isManualBook)}${startedBy ? ` by ${startedBy}` : ''} · ${formatTimeOnDay(startedUtc)}` : null,
    !isActive && stoppedUtc ? `stopped ${formatTimeOnDay(stoppedUtc)}` : null,
  ].filter((part): part is string => part != null)

  // "Capital used" sub-line: premium paid for open BUY legs and received for
  // open SELL legs; a zero side is left out rather than shown as ₹0.
  const capitalParts: string[] = []
  if (view?.pnl.premiumOutlay != null && view.pnl.premiumOutlay > 0)
    capitalParts.push(`outlay ${formatInrWhole(view.pnl.premiumOutlay)}`)
  if (view?.pnl.premiumReceived != null && view.pnl.premiumReceived > 0)
    capitalParts.push(`received ${formatInrWhole(view.pnl.premiumReceived)}`)

  // The stop result belongs to exactly one run. The mutation lives in this
  // card and the card is keyed by runId, but the guard makes the rule
  // explicit: a message for run 42 never renders under any other card.
  const stopResult = stop.isSuccess && stop.variables?.runId === runId ? stop.data : null
  const stopError = stop.isError && stop.variables?.runId === runId ? stop.error : null

  function confirmStop() {
    const where = underlying ? ` on ${underlying}` : ''
    const carryWarning = stopCarryWarning(positions)
    const msg =
      `Square off ${openCount} open position${openCount === 1 ? '' : 's'} at the last price and stop ${strategyName(strategy.name)}${where}?` +
      (carryWarning ? `\n\n${carryWarning}` : '') +
      `\n\n${brokerSaleNote(liveSummary, runId, null, formatContract)}`
    if (window.confirm(msg)) stop.mutate({ runId })
  }

  return (
    <section
      id={`run-${runId}`}
      className={`run-card ${!known ? '' : isActive ? 'run-card--live' : 'run-card--stopped'}`}
      aria-label={`${strategyName(strategy.name)}${underlying ? ` on ${underlying}` : ''} run ${runId}`}
    >
      <header className="run-card__head">
        <span className="run-card__name" title={hasOwnName(strategy.name) ? strategy.name : undefined}>
          {strategyName(strategy.name)}
          <CategoryBadge category={strategy.category} />
        </span>
        {underlying && (
          <span className="badge badge--accent" title={view?.spotSymbol ?? run?.spotSymbol ?? undefined}>
            {underlying} <FlashPrice value={view?.spotLtp} bold />
          </span>
        )}
        {!known ? (
          <Badge tone="neutral">{live.isError ? 'not loaded' : 'loading…'}</Badge>
        ) : isActive ? (
          <Badge tone="live">{activeWord(view?.isManualBook)}</Badge>
        ) : (
          <Badge tone="warn">Stopped{stopReason ? ` · ${stopReason}` : ''}</Badge>
        )}
        {view?.session === 'recap' && (
          <span
            className="badge"
            title={
              `Replay of ${view.recapDate ? recapDayLabel(view.recapDate) : 'an earlier session'}. ` +
              'Entry, exit, order and activity times are the replayed market times, so they match that day’s chart. ' +
              'Started and stopped are the real times.'
            }
          >
            Recap{view.recapDate ? ` · ${recapDayLabel(view.recapDate)}` : ''} · market time
          </span>
        )}
        <span className="run-card__meta">
          {ownerNote && <b>{ownerNote}</b>}
          {when.join(' · ')}
          <span className="faint">{when.length > 0 ? '· ' : ''}run #{runId}</span>
        </span>
        <div className="run-card__actions">
          {storyLink && !view?.isManualBook && (
            <Link className="btn btn--sm" to={`/trade/runs/${runId}`} title="The day's chart with every BUY and SELL, the levels, the exits, and a replay">
              Chart &amp; story
            </Link>
          )}
          {!known ? null : isActive ? (
            stopOffered({ canControl: mayControl, isManualBook: view?.isManualBook }) && (
              <button
                type="button"
                className="btn btn--danger btn--sm"
                disabled={stop.isPending}
                onClick={confirmStop}
              >
                <IconStop style={{ width: 13, height: 13 }} />
                {stop.isPending ? 'Stopping…' : 'Stop'}
              </button>
            )
          ) : (
            onDismiss && (
              <button type="button" className="btn btn--ghost btn--sm" onClick={onDismiss} title={dismissTitle}>
                Dismiss
              </button>
            )
          )}
        </div>
      </header>

      {stopError && (
        <div style={{ marginBottom: 10 }}>
          <InlineError error={stopError} />
        </div>
      )}
      {stopResult && (
        <p className={`small-note${stopResult.stillOpen === 0 ? '' : ' neg'}`} style={{ margin: '0 0 10px' }} role="status">
          {stopResult.message}
          {stopResult.flattened > 0 ? ` · squared off ${stopResult.flattened}` : ''}
        </p>
      )}

      {!view && live.isPending && <Loading label="Loading run…" />}
      {!view && live.isError && <InlineError error={live.error} />}

      {view && (
        <>
          <div className="metric-strip">
            <div className="metric">
              <div className="metric__label">Net P&L</div>
              <div className="metric__value metric__value--lg">
                <PnlValue value={liveNet(view.pnl)} />
              </div>
              {/* Net of the fills' charges, like the run history beside it:
                  until 28 Sep this card said +₹3,000 for a run the history
                  called +₹2,912. */}
              <div className="metric__sub">
                {view.pnl.charges != null
                  ? `after ${formatInrWhole(view.pnl.charges)} charges · gross ${formatInrWhole(view.pnl.total)}`
                  : 'realized + unrealized'}
              </div>
            </div>
            <div className="metric">
              <div className="metric__label">Realized</div>
              <div className="metric__value">
                <PnlValue value={view.pnl.realized} />
              </div>
            </div>
            <div className="metric">
              <div className="metric__label">Unrealized</div>
              <div className="metric__value">
                <PnlValue value={view.pnl.unrealized} />
              </div>
              <div className="metric__sub">{positionCountsNote(positions)}</div>
            </div>
            <div className="metric">
              <div className="metric__label">Lots</div>
              <div className="metric__value">{formatLots(view.lots, view.lotSize)}</div>
              <div className="metric__sub">
                {view.lotSize != null ? `qty ${formatNumber((view.lots ?? 0) * view.lotSize)}` : ''}
                {view.lotSizeSource && view.lotSizeSource !== 'master' ? ` · lot size ${view.lotSizeSource}` : ''}
              </div>
            </div>
            {view.greeks && (
              <div className="metric">
                <div className="metric__label">Greeks · open legs</div>
                {/* The owner's words, 27 Sep: "like theta shows when you buy".
                    Red when the book pays for time, green when it collects —
                    stale or not: the colour is the question he asked, and the
                    line below says "as of" when any leg is old. Wraps rather
                    than truncates: in a half-width phone tile the rupees were
                    the part cut off. */}
                <div
                  className={`metric__value ${thetaTone(view.greeks.thetaRupeesPerDay)}`}
                  style={{ whiteSpace: 'normal' }}
                  title="Theta ₹/day: what one more day is worth to the open legs if nothing else moves — a bought option pays it, a sold one collects it"
                >
                  {/* The rupees never split across lines ("+" / "₹223/day"). */}
                  Theta <span style={{ whiteSpace: 'nowrap' }}>{formatThetaPerDay(view.greeks.thetaRupeesPerDay)}</span>
                </div>
                <div className="metric__sub">{totalsNote(view.greeks)}</div>
              </div>
            )}
            {view.pnl.capitalUsed != null && (
              <div className="metric">
                <div className="metric__label">Capital used</div>
                <div className="metric__value">{formatInrWhole(view.pnl.capitalUsed)}</div>
                <div className="metric__sub">
                  {capitalParts.length > 0 ? capitalParts.join(' · ') : 'no open premium'}
                </div>
              </div>
            )}
          </div>

          <RiskSection runId={runId} view={view} isActive={isActive} canEdit={mayControl} />

          {view.carryForwardAll !== undefined && view.canCarryForward !== undefined && !view.isManualBook && (
            <RunCarrySwitch
              runId={runId}
              on={view.carryForwardAll}
              canControl={mayControl}
              canCarryForward={view.canCarryForward}
            />
          )}

          {positions.length > 0 ? (
            <>
              <PositionsTable
                positions={positions}
                runId={runId}
                runActive={isActive}
                canClose={mayControl}
                carry={
                  // An API older than 28 Sep sends neither flag: no Carry column.
                  view.canCarryForward === undefined
                    ? null
                    : {
                        canControl: mayControl,
                        canCarryForward: view.canCarryForward,
                        isManualBook: view.isManualBook ?? false,
                      }
                }
              />
              {/* Under the table's frame, not inside it: it explains the Carry
                  column, it is not a row. */}
              {view.canCarryForward !== undefined && openCount > 0 && (
                <p className="small-note carry-note">{carryHint(view.isManualBook ?? false)}</p>
              )}
            </>
          ) : isActive && view.isManualBook ? (
            <p className="empty">Nothing is open. An order placed by hand shows here.</p>
          ) : isActive ? (
            <div className={`waiting${entry && entry.status !== 'watching' && entry.status !== 'before_window' ? ' waiting--off' : ''}`} role="status">
              <span className="pulse-dot" aria-hidden="true" />
              <span>
                {entry ? entry.headline : 'Waiting for entry conditions'}
                {view.underlying ? (
                  <>
                    {' '}
                    — spot {view.underlying} {formatPrice(view.spotLtp)} · last tick{' '}
                    {view.spotUpdatedUtc ? formatAge(view.spotUpdatedUtc) : 'not yet received'}
                  </>
                ) : null}
              </span>
            </div>
          ) : (
            <p className="empty">No positions were opened during this run.</p>
          )}

          <Disclosure
            label={`Activity (${view.activity.length})`}
            open={showActivity}
            onToggle={() => setShowActivity((v) => !v)}
          >
            <ActivityList items={view.activity} />
          </Disclosure>
          {!view.isManualBook && (
            <Disclosure
              label={`Runner output${view.runner?.adopted ? ' · adopted after API restart' : ''}`}
              open={showOutput}
              onToggle={() => setShowOutput((v) => !v)}
            >
              <RunnerOutput runId={runId} isActive={isActive} adopted={view.runner?.adopted ?? false} />
            </Disclosure>
          )}
          {children}
        </>
      )}
    </section>
  )
}
