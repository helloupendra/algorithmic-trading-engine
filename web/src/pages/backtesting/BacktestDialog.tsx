/**
 * Backtesting module — the launch dialog. Same shell as the live LaunchDialog
 * (strategy aside, underlying pick-list, lots / stop-loss / target, Advanced
 * parameters) plus what only a replay needs: a resolution choice built from
 * what is actually stored for that underlying, a date range bounded by that
 * coverage, the end-of-day square-off time, charges and data caveats.
 *
 * Coverage first: nothing here can be picked before the dialog has shown how
 * many sessions exist for it, and Start is blocked over a range with none.
 */

import { useEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { useBacktestBackfill, useBacktestCoverage, useFnoUnderlyings, useStartBacktest } from '../../lib/queries'
import { formatInrWhole, formatNumber } from '../../lib/format'
import { resolutionLabel, resolutionRank, toCandleResolution } from '../../lib/symbols'
import { compareHref } from '../../lib/backtestCompare'
import { parseTargets, startAll, withLegTarget } from '../../lib/backtestTargets'
import { parseRiskDraft, riskDraftFrom, riskFromLegacy } from '../../lib/risk'
import type { RiskDraft, RiskDraftField } from '../../lib/risk'
import { DateField } from '../../components/DateField'
import { InlineError, Loading } from '../../components/ui'
import { RiskRulesForm } from '../../components/RiskRulesForm'
import { RulesForm } from './RulesForm'
import { EquityPicker } from './EquityPicker'
import { ConditionsEditor, conditionsToText, textToConditions } from './ConditionsEditor'
import { describeRules, rulesFromParams, rulesToParams, type RulesDraft } from '../../lib/backtestRules'
import { IconChevronDown, IconChevronRight, IconPlay, IconX } from '../../components/icons'
import type {
  BacktestCoverageResolution,
  RiskRules,
  StartBacktestRequest,
  StartBacktestResponse,
  StrategyListItem,
} from '../../lib/types'
import {
  ParamGrid,
  StrategyAside,
  StrikeSelection,
  UnderlyingPicker,
  mergeParams,
  parseParamDefaults,
  useDialogChrome,
  useStrikeSelection,
  type ParamRow,
} from '../strategies/shared'
import { parseStrikeParams } from '../../lib/contracts'
import './backtesting.css'
import {
  addDays,
  countWeekdays,
  formatDayRange,
  istDate,
  RESERVED_PARAM_KEYS,
  todayIst,
} from './shared'

/** A run's parametersJson as an object, for reading its rule blocks back. */
function parseJsonObject(text: string | null | undefined): Record<string, unknown> | null {
  if (!text) return null
  try {
    const parsed = JSON.parse(text)
    return parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : null
  } catch {
    return null
  }
}

const DEFAULT_EOD = '15:15'
const DEFAULT_CAPITAL = 1_000_000

/** Pre-fill for "Run again": the values of an earlier run. */
export interface BacktestDialogInitial {
  underlying?: string
  resolution?: string
  fromDate?: string
  toDate?: string
  lots?: number
  /** Legacy overall stop-loss — used only when `risk` is absent. */
  stopLoss?: number | null
  /** Legacy overall target — used only when `risk` is absent. */
  target?: number | null
  risk?: RiskRules | null
  eodSquareOffIst?: string | null
  chargesPerLot?: number
  initialCapital?: number
  parametersJson?: string
}

/** The rules an earlier run was under: the three-level object, else its overall shorthands. */
function initialRiskDraft(initial: BacktestDialogInitial | undefined): RiskDraft {
  if (!initial) return riskDraftFrom(null)
  return riskDraftFrom(initial.risk ?? riskFromLegacy(initial.stopLoss, initial.target))
}

function clampDate(value: string, min: string | null, max: string | null): string {
  let v = value
  if (min && v < min) v = min
  if (max && v > max) v = max
  return v
}

/**
 * Only backfilled candles can drive a replay. Live 1m bars (source "live")
 * are reported by the coverage endpoint so the reader knows they exist, but
 * the runner reads the candles table only and the API rejects such a range.
 */
function replayable(r: BacktestCoverageResolution | null | undefined): boolean {
  return !!r && r.source === 'backfill' && r.barCount > 0
}

/**
 * The configurator itself. `inline` renders it as a page section (New backtest);
 * without it the same form is the launch dialog opened from a run or a card.
 */
export function BacktestConfigurator({
  strategy,
  onClose,
  onStarted,
  initial,
  inline = false,
}: {
  strategy: StrategyListItem
  onClose: () => void
  onStarted?: (response: StartBacktestResponse) => void
  initial?: BacktestDialogInitial
  inline?: boolean
}) {
  const underlyings = useFnoUnderlyings()
  const start = useStartBacktest()
  const backfill = useBacktestBackfill()
  const cardRef = useDialogChrome(onClose)

  const supported = useMemo(
    () => new Set(strategy.supportedUnderlyings.map((u) => u.toUpperCase())),
    [strategy.supportedUnderlyings],
  )
  const strategyRequired = useMemo(
    () => new Set(strategy.dataRequirements.map((d) => toCandleResolution(d.resolution))),
    [strategy.dataRequirements],
  )

  const [underlying, setUnderlying] = useState<string | null>(initial?.underlying ?? null)
  const [resolution, setResolution] = useState<string | null>(
    initial?.resolution ? toCandleResolution(initial.resolution) : null,
  )
  const [fromDate, setFromDate] = useState(initial?.fromDate ?? '')
  const [toDate, setToDate] = useState(initial?.toDate ?? '')
  const [seededFor, setSeededFor] = useState<string | null>(null)
  const [lots, setLots] = useState(String(Math.max(1, initial?.lots ?? strategy.defaultLots ?? 1)))
  const [risk, setRisk] = useState<RiskDraft>(() => initialRiskDraft(initial))
  const [riskField, setRiskField] = useState<RiskDraftField | null>(null)
  // Bumped on every failed submit so the form re-focuses the same field on a repeat.
  const [riskNonce, setRiskNonce] = useState(0)
  const [eodNone, setEodNone] = useState(initial?.eodSquareOffIst === '')
  const [eodTime, setEodTime] = useState(initial?.eodSquareOffIst || DEFAULT_EOD)
  const [charges, setCharges] = useState(String(initial?.chargesPerLot ?? 0))
  const [capital, setCapital] = useState(String(initial?.initialCapital ?? DEFAULT_CAPITAL))
  // On unless the run being repeated had it off: fewer lots, not no trade, when the money is short.
  const [lotsByCapital, setLotsByCapital] = useState(() => parseJsonObject(initial?.parametersJson)?.lots_by_capital !== false)
  const [advanced, setAdvanced] = useState(false)
  // Strike distances get their own inputs above; the free-form grid drops them
  // along with the keys the API merges into every run's parametersJson.
  const strike = useStrikeSelection(strategy, initial?.parametersJson)
  const [strikeField, setStrikeField] = useState<string | null>(null)
  const [params, setParams] = useState<ParamRow[]>(() =>
    parseParamDefaults(
      initial?.parametersJson ?? strategy.defaultParametersJson,
      new Set([...RESERVED_PARAM_KEYS, ...strike.omitKeys, 'long_conditions', 'short_conditions']),
    ),
  )
  const defaults = parseParamDefaults(strategy.defaultParametersJson, new Set())
    .reduce<Record<string, string>>((all, row) => ({ ...all, [row.key]: row.value }), {})
  const written = 'long_conditions' in defaults
  // A strategy that can trade either the option or the instrument itself lets the
  // run decide; one that only trades shares says so in the catalogue.
  const choosesKind = 'instrument_kind' in defaults
  const [kind, setKind] = useState<'options' | 'equity'>(() => {
    const initialKind = (parseJsonObject(initial?.parametersJson)?.instrument_kind as string) ?? defaults.instrument_kind
    return (strategy.instrumentKind ?? '').toLowerCase() === 'equity' || initialKind === 'equity' ? 'equity' : 'options'
  })
  // "lots" counts shares on an equity run, and there is no chain, strike or expiry.
  const equity = (strategy.instrumentKind ?? '').toLowerCase() === 'equity' || kind === 'equity'
  const [conditions, setConditions] = useState(() => {
    const source = parseJsonObject(initial?.parametersJson ?? strategy.defaultParametersJson) ?? {}
    return {
      long: conditionsToText(source.long_conditions),
      short: conditionsToText(source.short_conditions),
    }
  })
  const [rules, setRules] = useState<RulesDraft>(() => rulesFromParams(parseJsonObject(initial?.parametersJson)))
  const [targetsText, setTargetsText] = useState('')
  const targets = parseTargets(targetsText)
  const several = targets.targets != null && targets.targets.length > 0 ? targets.targets : null
  const [batch, setBatch] = useState<{ total: number; started: number[]; waiting: boolean; error: unknown } | null>(null)
  const starting = start.isPending || (batch != null && batch.error == null)
  const navigate = useNavigate()
  // Set when the form goes away, so a run still waiting for a free place is not started behind the user's back.
  const gone = useRef(false)
  useEffect(() => {
    gone.current = false
    return () => {
      gone.current = true
    }
  }, [])
  const [backfilling, setBackfilling] = useState<string | null>(null)
  const [validation, setValidation] = useState<string | null>(null)

  const list = underlyings.data ?? []
  const firstSupported = list.find((u) => supported.has(u.underlying.toUpperCase())) ?? null
  const chosenUnderlying = list.find((u) => u.underlying === underlying) ?? null

  useEffect(() => {
    // Only the F&O list can pre-fill an underlying; an equity run picks from the
    // stocks that have candles, and defaulting it to NIFTY would price the wrong
    // thing while the picker still says "choose a stock".
    if (!equity && underlying == null && firstSupported) setUnderlying(firstSupported.underlying)
  }, [equity, underlying, firstSupported])

  const coverage = useBacktestCoverage(underlying, strategy.id, equity ? 'equity' : undefined)
  // The query keeps the previous underlying's answer as a placeholder while
  // the new one loads; only an answer for the chosen underlying counts.
  const cov =
    coverage.data && underlying && coverage.data.underlying.toUpperCase() === underlying.toUpperCase()
      ? coverage.data
      : undefined
  const coverageLoading = !!underlying && (coverage.isPending || (coverage.isFetching && !cov))
  const rows = useMemo(
    () =>
      [...(cov?.resolutions ?? [])].sort(
        (a, b) => resolutionRank(a.resolution) - resolutionRank(b.resolution),
      ),
    [cov],
  )
  const chosen: BacktestCoverageResolution | null =
    rows.find((r) => r.resolution === resolution) ?? null

  // Default resolution: the strategy's required one if it is replayable, else
  // the first replayable resolution. Re-evaluated when the underlying changes.
  useEffect(() => {
    if (!cov) return
    if (resolution && rows.some((r) => r.resolution === resolution && replayable(r))) return
    const withData = rows.filter(replayable)
    const required = withData.find((r) => strategyRequired.has(r.resolution))
    const pick = required ?? withData[0] ?? null
    if (pick && pick.resolution !== resolution) setResolution(pick.resolution)
  }, [cov, rows, resolution, strategyRequired])

  // Index resolutions the strategy declares that are not replayable: the API
  // refuses such a run (the runner would feed the strategy an empty series).
  const missingRequired = useMemo(
    () => rows.filter((r) => strategyRequired.has(r.resolution) && r.resolution !== resolution && !replayable(r)),
    [rows, strategyRequired, resolution],
  )

  const today = todayIst()
  const minDate = chosen ? istDate(chosen.firstUtc) : null
  const maxDateRaw = chosen ? istDate(chosen.lastUtc) : null
  const maxDate = maxDateRaw && maxDateRaw > today ? today : maxDateRaw

  // Seed the date range with the full covered span once per (underlying,
  // resolution); a pre-filled range is clamped into the coverage instead.
  useEffect(() => {
    if (!chosen || !minDate || !maxDate) return
    const key = `${underlying}|${chosen.resolution}`
    if (seededFor === key) return
    setSeededFor(key)
    const wantFrom = seededFor == null && initial?.fromDate ? initial.fromDate : minDate
    const wantTo = seededFor == null && initial?.toDate ? initial.toDate : maxDate
    setFromDate(clampDate(wantFrom, minDate, maxDate))
    setToDate(clampDate(wantTo, minDate, maxDate))
  }, [chosen, minDate, maxDate, underlying, seededFor, initial])

  function pickUnderlying(u: string) {
    setUnderlying(u)
    setResolution(null)
    setSeededFor(null)
    setValidation(null)
  }

  // Sessions inside the chosen range — exact when the range is the whole
  // coverage, otherwise a weekday count capped by what is stored.
  const sessionsInRange = useMemo(() => {
    if (!chosen || !minDate || !maxDate || !fromDate || !toDate) return null
    const lo = fromDate > minDate ? fromDate : minDate
    const hi = toDate < maxDate ? toDate : maxDate
    if (hi < lo || toDate < fromDate) return { count: 0, exact: true }
    if (lo === minDate && hi === maxDate) return { count: chosen.sessions, exact: true }
    return { count: Math.min(chosen.sessions, countWeekdays(lo, hi)), exact: false }
  }, [chosen, minDate, maxDate, fromDate, toDate])

  const lotsNum = Number(lots)
  const lotSize = cov?.lotSize ?? chosenUnderlying?.lotSize ?? null
  const units = lotSize != null && Number.isInteger(lotsNum) && lotsNum > 0 ? lotsNum * lotSize : null

  function runBackfill(res: string) {
    if (!underlying) return
    setBackfilling(res)
    backfill.mutate(
      {
        underlying,
        resolutions: [res],
        fromDate: fromDate || addDays(today, -30),
        toDate: toDate || today,
      },
      { onSettled: () => setBackfilling(null) },
    )
  }

  function submit() {
    setValidation(null)
    setRiskField(null)
    setStrikeField(null)
    if (!chosenUnderlying) {
      setValidation('Pick an underlying — the strategy must know what it trades.')
      return
    }
    if (!chosen || !replayable(chosen)) {
      setValidation('Pick a resolution that has backfilled index candles (backfill one first if none has).')
      return
    }
    if (missingRequired.length > 0) {
      setValidation(
        `The strategy needs ${missingRequired.map((r) => r.label).join(' and ')} index candles and none are backfilled for ${chosenUnderlying.underlying} — backfill them first.`,
      )
      return
    }
    if (!fromDate || !toDate || toDate < fromDate) {
      setValidation('The date range must run from an earlier day to a later one.')
      return
    }
    if (toDate > today) {
      setValidation('The range cannot end after today.')
      return
    }
    if (!sessionsInRange || sessionsInRange.count === 0) {
      setValidation(
        `No ${chosenUnderlying.underlying} ${resolutionLabel(chosen.resolution)} sessions between ${formatDayRange(fromDate, toDate)} — pick dates inside ${formatDayRange(minDate, maxDate)} or backfill first.`,
      )
      return
    }
    if (!Number.isInteger(lotsNum) || lotsNum < 1) {
      setValidation('Lots must be a whole number of at least 1.')
      return
    }
    const strikes = parseStrikeParams(strike.params, strike.values)
    if (strikes.values === null) {
      setStrikeField(strikes.param)
      setValidation(strikes.error)
      return
    }
    const parsedRisk = parseRiskDraft(risk)
    if (parsedRisk.rules === null) {
      setRiskField(parsedRisk.field)
      setRiskNonce((n) => n + 1)
      setValidation(parsedRisk.error)
      return
    }
    if (targets.targets === null) {
      setValidation(targets.error)
      return
    }
    if (!eodNone && !/^([01]\d|2[0-3]):[0-5]\d$/.test(eodTime)) {
      setValidation('End-of-day square-off must be an HH:MM time (IST), or ticked as none.')
      return
    }
    const chg = Number(charges)
    if (!(chg >= 0)) {
      setValidation('Charges per lot must be zero or a positive rupee amount.')
      return
    }
    const cap = Number(capital)
    if (!(cap > 0)) {
      setValidation('Capital must be a positive amount.')
      return
    }
    const body: StartBacktestRequest = {
      strategyId: strategy.id,
      underlying: chosenUnderlying.underlying,
      resolution: chosen.resolution,
      fromDate,
      toDate,
      lots: lotsNum,
      // The legacy fields mirror the overall level so an API build from
      // before the three-level rules still applies them.
      stopLoss: parsedRisk.rules.overall?.stopLoss ?? null,
      target: parsedRisk.rules.overall?.target ?? null,
      risk: parsedRisk.rules,
      eodSquareOffIst: eodNone ? '' : eodTime,
      chargesPerLot: chg,
      parameters: {
        ...mergeParams(params, strikes.values),
        ...(choosesKind ? { instrument_kind: kind } : {}),
        ...(written
          ? { long_conditions: textToConditions(conditions.long), short_conditions: textToConditions(conditions.short) }
          : {}),
        ...rulesToParams(rules),
        lots_by_capital: lotsByCapital,
      },
      initialCapital: cap,
    }
    if (several) {
      void startSeveral(several.map((points) => withLegTarget(body, points)))
      return
    }
    start.mutate(body, {
      onSuccess: (response) => {
        onStarted?.(response)
        onClose()
      },
    })
  }

  async function startSeveral(bodies: StartBacktestRequest[]) {
    setBatch({ total: bodies.length, started: [], waiting: false, error: null })
    const result = await startAll(bodies, {
      start: start.mutateAsync,
      onProgress: (started, waiting) => setBatch({ total: bodies.length, started, waiting, error: null }),
      cancelled: () => gone.current,
    })
    if (gone.current) return
    if (result.error != null) {
      setBatch({ total: bodies.length, started: result.started, waiting: false, error: result.error })
      return
    }
    navigate(compareHref(result.started))
  }

  // Once coverage has loaded, the server's notes say where premiums come from
  // (stored expired-options history when there is one), so this line is only a placeholder.
  const notes: ReactNode[] = cov
    ? []
    : [
        <li key="premiums">
          Option premiums are fetched from FYERS history per contract on demand; expired contracts have
          no history — trades on them will be listed as skipped.
        </li>,
      ]
  if (cov && !cov.brokerLinked)
    notes.push(
      <li key="broker">
        Broker not linked: only contracts already stored can be priced. Restore the{' '}
        <Link to="/system/connectors">broker session</Link> to fetch missing premiums.
      </li>,
    )
  if (cov)
    notes.push(
      <li key="lot">
        Lot size {cov.lotSize}
        {cov.lotSizeSource !== 'master' ? ` (${cov.lotSizeSource})` : ''} is today's — historical
        lot-size changes are not modelled.
      </li>,
    )
  if (cov && cov.optionCandles.symbols > 0)
    notes.push(
      <li key="opt">
        {formatNumber(cov.optionCandles.symbols)} {cov.underlying} option contracts already stored (
        {formatDayRange(cov.optionCandles.firstUtc, cov.optionCandles.lastUtc)}).
      </li>,
    )
  for (const r of missingRequired) {
    notes.push(
      <li key={`req-${r.resolution}`} className="warn">
        The strategy declares {r.label} bars and none are backfilled for {cov?.underlying} — the run
        cannot start until they are (use the Backfill button on that resolution).
      </li>,
    )
  }
  for (const [i, n] of (cov?.notes ?? []).entries()) notes.push(<li key={`n${i}`}>{n}</li>)

  const canStart =
    !!chosenUnderlying &&
    replayable(chosen) &&
    missingRequired.length === 0 &&
    !!sessionsInRange &&
    sessionsInRange.count > 0 &&
    !starting

  const body = (
    <div className={inline ? 'bt-form' : 'modal__body'}>
      {!inline && (
        <div className="modal__head">
          <span className="section-title" style={{ margin: 0 }}>
            Backtest over stored history
          </span>
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={onClose}
            aria-label="Close"
            title="Close (Esc)"
          >
            <IconX style={{ width: 14, height: 14 }} />
          </button>
        </div>
      )}

          {choosesKind && (strategy.instrumentKind ?? '').toLowerCase() !== 'equity' && (
            <div className="field">
              <span className="field__label">What it trades</span>
              <div className="seg" role="radiogroup" aria-label="What it trades">
                {(['options', 'equity'] as const).map((option) => (
                  <button
                    key={option}
                    type="button"
                    role="radio"
                    aria-checked={kind === option}
                    className={`seg__btn ${kind === option ? 'is-active' : ''}`}
                    onClick={() => {
                      setKind(option)
                      setUnderlying(null)
                      setResolution(null)
                      setSeededFor(null)
                      setValidation(null)
                    }}
                  >
                    {option === 'options' ? 'Index options' : 'The stock itself'}
                  </button>
                ))}
              </div>
              <span className="field__help">
                {kind === 'options'
                  ? 'A signal buys the ATM option of the chosen index.'
                  : 'A signal buys or short-sells the stock, in shares.'}
              </span>
            </div>
          )}

          <div className="field">
            <span className="field__label">{equity ? 'Stock (required)' : 'Underlying (required)'}</span>
            {equity ? (
              <EquityPicker value={underlying} onChange={pickUnderlying} />
            ) : underlyings.isPending ? (
              <Loading label="Loading F&O universe…" />
            ) : underlyings.isError && underlyings.data === undefined ? (
              <InlineError error={underlyings.error} />
            ) : list.length === 0 ? (
              <div className="alert alert--warn" role="status">
                <span>
                  No F&O contracts loaded — import the instrument master first on{' '}
                  <Link to="/data/instruments">Data › Instruments</Link>.
                </span>
              </div>
            ) : (
              <>
                {underlyings.isError && (
                  <p className="small-note warn" role="status" style={{ margin: '0 0 8px' }}>
                    Refresh failed — showing the last loaded data.
                  </p>
                )}
                <UnderlyingPicker
                  list={list}
                  supported={supported}
                  value={underlying}
                  onChange={pickUnderlying}
                />
                {!firstSupported && (
                  <span className="field__help warn">
                    None of the loaded underlyings is supported by this strategy.
                  </span>
                )}
              </>
            )}
          </div>

          <div className="field">
            <span className="field__label">
              {equity ? 'Resolution (candles stored for ' : 'Resolution (index candles stored for '}
              {underlying ?? '…'})
            </span>
            {!underlying ? (
              <span className="field__help">Pick an underlying first.</span>
            ) : coverageLoading ? (
              <Loading label="Checking stored history…" />
            ) : coverage.isError && !cov ? (
              <InlineError error={coverage.error} />
            ) : (
              <>
                <div className="seg seg--wrap" role="radiogroup" aria-label="Resolution">
                  {rows.map((r) => {
                    const hasData = replayable(r)
                    const liveOnly = !hasData && r.source === 'live' && r.barCount > 0
                    const active = r.resolution === resolution
                    const button = (
                      <button
                        key={r.resolution}
                        type="button"
                        role="radio"
                        aria-checked={active}
                        className={`seg__btn seg__btn--meta ${active ? 'is-active' : ''}`}
                        disabled={!hasData}
                        onClick={() => {
                          setResolution(r.resolution)
                          setValidation(null)
                        }}
                        title={
                          hasData
                            ? `${formatNumber(r.barCount)} bars · backfilled candles`
                            : liveOnly
                              ? `${formatNumber(r.barCount)} live 1m bars from ingestion sessions — not replayable; backfill 1m candles to use this resolution`
                              : r.backfillable
                                ? 'Nothing stored — backfill it from FYERS'
                                : 'Nothing stored and no broker session to fetch it'
                        }
                      >
                        <span>
                          {r.label}
                          {strategyRequired.has(r.resolution) ? ' · strategy' : ''}
                        </span>
                        <small>
                          {hasData
                            ? `${formatNumber(r.sessions)} ${r.sessions === 1 ? 'session' : 'sessions'} · ${formatDayRange(r.firstUtc, r.lastUtc)}`
                            : liveOnly
                              ? 'live bars only — not replayable'
                              : 'no data'}
                        </small>
                      </button>
                    )
                    if (hasData || !r.backfillable) return button
                    return (
                      <span key={r.resolution} className="seg__group">
                        {button}
                        <button
                          type="button"
                          className="btn btn--ghost btn--sm"
                          disabled={!cov?.brokerLinked || backfill.isPending}
                          onClick={() => runBackfill(r.resolution)}
                          title={
                            cov?.brokerLinked
                              ? `Fetch ${r.label} candles for ${fromDate || addDays(today, -30)} → ${toDate || today}`
                              : 'FYERS is not linked'
                          }
                        >
                          {backfilling === r.resolution ? 'Fetching…' : 'Backfill'}
                        </button>
                      </span>
                    )
                  })}
                </div>
                {!rows.some(replayable) && (
                  <span className="field__help warn">
                    No backfilled index candles for {cov?.spotSymbol ?? underlying} at any resolution — backfill
                    one to make this underlying backtestable.
                  </span>
                )}
                {backfill.isSuccess && backfill.data && (
                  <span className="field__help pos" role="status">
                    {backfill.data.message}
                    {backfill.data.perResolution.length > 0 &&
                      ` — ${backfill.data.perResolution
                        .map((p) => `${resolutionLabel(p.resolution)}: ${formatNumber(p.candlesFetched)} candles`)
                        .join(', ')}`}
                  </span>
                )}
                {backfill.isError && <InlineError error={backfill.error} />}
              </>
            )}
          </div>

          <div className="form-row">
            <div className="field">
              <label className="field__label" htmlFor="bt-from">
                From (IST day)
              </label>
              <DateField
                id="bt-from"
                className="field__input"
                min={minDate ?? undefined}
                max={maxDate ?? today}
                value={fromDate}
                onChange={setFromDate}
              />
            </div>
            <div className="field">
              <label className="field__label" htmlFor="bt-to">
                To (IST day)
              </label>
              <DateField
                id="bt-to"
                className="field__input"
                min={minDate ?? undefined}
                max={maxDate ?? today}
                value={toDate}
                onChange={setToDate}
              />
            </div>
            <div className="field">
              <span className="field__label">Coverage</span>
              <span className="field__help" style={{ paddingBottom: 9 }}>
                {chosen && minDate && maxDate ? (
                  <>
                    {sessionsInRange
                      ? `${sessionsInRange.exact ? '' : '≈ '}${formatNumber(sessionsInRange.count)} ${sessionsInRange.count === 1 ? 'session' : 'sessions'} in range`
                      : 'pick both dates'}
                    {' · '}
                    stored {formatDayRange(minDate, maxDate)}
                    {(fromDate !== minDate || toDate !== maxDate) && (
                      <>
                        {' · '}
                        <button
                          type="button"
                          className="btn btn--ghost btn--sm"
                          style={{ padding: '0 4px' }}
                          onClick={() => {
                            setFromDate(minDate)
                            setToDate(maxDate)
                          }}
                        >
                          Full range
                        </button>
                      </>
                    )}
                  </>
                ) : (
                  'bounded by the chosen resolution once it has data'
                )}
              </span>
            </div>
          </div>

          <div className="form-row">
            <div className="field">
              <label className="field__label" htmlFor="bt-lots">
                {equity ? 'Shares' : 'Lots'}
              </label>
              <input
                id="bt-lots"
                className="field__input"
                type="number"
                min={1}
                step={1}
                inputMode="numeric"
                value={lots}
                onChange={(e) => setLots(e.target.value)}
              />
              <span className="field__help">
                {equity
                  ? 'shares bought or sold per signal'
                  : units != null
                    ? `= ${formatNumber(units)} units (lot size ${lotSize})`
                    : 'whole lots of the chosen underlying'}
              </span>
              <label className="field__help" style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                <input type="checkbox" checked={lotsByCapital} onChange={(e) => setLotsByCapital(e.target.checked)} />
                as many as the capital allows, at most this
              </label>
            </div>
            <div className="field">
              <label className="field__label" htmlFor="bt-eod">
                EOD square-off (IST)
              </label>
              <input
                id="bt-eod"
                className="field__input"
                type="time"
                value={eodTime}
                disabled={eodNone}
                onChange={(e) => setEodTime(e.target.value)}
              />
              <label className="field__help" style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                <input type="checkbox" checked={eodNone} onChange={(e) => setEodNone(e.target.checked)} />
                none — carry positions overnight
              </label>
            </div>
          </div>

          {written && (
            <div className="field">
              <span className="field__label">The setup (this is the strategy)</span>
              <ConditionsEditor
                long={conditions.long}
                short={conditions.short}
                onChange={setConditions}
                disabled={start.isPending}
              />
            </div>
          )}

          {!equity && strike.requirements.length > 0 && (
            <div className="field">
              <span className="field__label">
                Strike selection
                {chosenUnderlying
                  ? ` (on the ${chosenUnderlying.underlying} grid, step ${chosenUnderlying.strikeStep})`
                  : ''}
              </span>
              <StrikeSelection
                requirements={strike.requirements}
                underlying={chosenUnderlying}
                values={strike.values}
                onChange={(next) => {
                  strike.setValues(next)
                  setStrikeField(null)
                }}
                idPrefix="bt-strike"
                invalidParam={strikeField}
              />
              <span className="field__help">
                A contract the stored history cannot price is a skipped entry, listed in the run's data
                notes.
              </span>
            </div>
          )}

          <div className="field">
            <span className="field__label">
              Run rules (optional · applied to this strategy for this run, in the backtest only)
              {describeRules(rules) && <span className="faint"> · {describeRules(rules)}</span>}
            </span>
            <RulesForm draft={rules} onChange={setRules} disabled={start.isPending} />
          </div>

          <div className="field">
            <span className="field__label">Risk rules (all optional · leg → group → overall)</span>
            <RiskRulesForm
              value={risk}
              onChange={(next) => {
                setRisk(next)
                setRiskField(null)
              }}
              idPrefix="bt-risk"
              invalidField={riskField}
              invalidNonce={riskNonce}
              unitValue={equity ? (Number.isInteger(lotsNum) && lotsNum > 0 ? lotsNum : null) : units}
              unitNoun={equity ? 'rupee of price on one share' : 'premium point on one leg'}
            />
            <span className="field__help">
              On intraday candles a leg's stop-loss and target are filled at their own price, as soon as a candle reaches
              them; when one candle reaches both, the stop-loss counts. Everything else is checked at each candle's close.
            </span>
          </div>

          <div className="form-row">
            <div className="field">
              <label className="field__label" htmlFor="bt-targets">
                Compare leg targets (optional · points)
              </label>
              <input
                id="bt-targets"
                className="field__input"
                inputMode="decimal"
                placeholder="10, 20, 30, 50"
                value={targetsText}
                disabled={starting}
                aria-invalid={targets.targets === null}
                onChange={(e) => {
                  setTargetsText(e.target.value)
                  setValidation(null)
                }}
              />
              <span className="field__help">
                {several
                  ? `Starts ${several.length} runs, one for each target in place of the leg target above, and opens them side by side.`
                  : 'One run for each, up to 4, opened side by side. 0 is a run without a target.'}
              </span>
            </div>
            <div className="field">
              <span className="field__label">After a target is booked</span>
              <label className="field__help" style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                <input
                  type="checkbox"
                  checked={!!rules.stop_after_targets}
                  disabled={starting}
                  onChange={(e) => setRules((r) => ({ ...r, stop_after_targets: e.target.checked ? '1' : '' }))}
                />
                end the day: no more trades until tomorrow
              </label>
            </div>
          </div>

          <div>
            <button
              type="button"
              className="disclosure__btn"
              onClick={() => setAdvanced((v) => !v)}
              aria-expanded={advanced}
            >
              {advanced ? <IconChevronDown /> : <IconChevronRight />}
              Advanced
              <span className="faint" style={{ fontWeight: 500 }}>
                · charges, capital and parameters
              </span>
            </button>
            {advanced && (
              <div className="disclosure__body" style={{ display: 'grid', gap: 12 }}>
                <div className="form-row">
                  <div className="field" style={{ maxWidth: 260 }}>
                    <label className="field__label" htmlFor="bt-charges">
                      Charges per lot ₹
                    </label>
                    <input
                      id="bt-charges"
                      className="field__input"
                      type="number"
                      min={0}
                      step={5}
                      value={charges}
                      onChange={(e) => setCharges(e.target.value)}
                    />
                    <span className="field__help">flat, per lot, per fill · 0 = no brokerage/slippage</span>
                  </div>
                  <div className="field" style={{ maxWidth: 260 }}>
                    <label className="field__label" htmlFor="bt-capital">
                      Capital ({formatInrWhole(Number(capital) || 0)})
                    </label>
                    <input
                      id="bt-capital"
                      className="field__input"
                      type="number"
                      min={1000}
                      step={1000}
                      value={capital}
                      onChange={(e) => setCapital(e.target.value)}
                    />
                    <span className="field__help">
                      {lotsByCapital
                        ? `the money left (this, plus or minus the closed trades) sets the ${equity ? 'shares' : 'lots'} of each entry`
                        : 'an entry that needs more than the money left (this, plus or minus the closed trades) is not taken'}
                    </span>
                  </div>
                </div>
                <div className="field">
                  <span className="field__label">Parameters</span>
                  <ParamGrid rows={params} onChange={setParams} />
                </div>
              </div>
            )}
          </div>

          <div className="field">
            <span className="field__label">Data notes</span>
            <ul className="data-notes">{notes}</ul>
          </div>

          {validation && (
            <div className="alert alert--error" role="alert">
              {validation}
            </div>
          )}
          {start.isError && !batch && <InlineError error={start.error} />}
          {batch && batch.error == null && (
            <p className="small-note" role="status" style={{ margin: 0 }}>
              Started {batch.started.length} of {batch.total} runs.
              {batch.waiting && ' The server is full: the next one starts when a run finishes. Keep this page open.'}
            </p>
          )}
          {batch?.error != null && (
            <>
              <InlineError error={batch.error} />
              {batch.started.length > 0 && (
                <p className="small-note" style={{ margin: 0 }}>
                  {batch.started.length} of {batch.total} runs had started:{' '}
                  {batch.started.map((id, i) => (
                    <span key={id}>
                      {i > 0 && ', '}
                      <Link to={`/research/backtests/runs/${id}`}>#{id}</Link>
                    </span>
                  ))}
                  . Starting again starts all of them again.
                </p>
              )}
            </>
          )}

      <div className="modal__foot">
        <button type="button" className="btn btn--ghost" onClick={onClose}>
          {inline ? 'Pick another strategy' : 'Cancel'}
        </button>
        <button type="button" className="btn btn--pos" disabled={!canStart} onClick={submit}>
          <IconPlay style={{ width: 14, height: 14 }} />
          {starting
            ? 'Starting…'
            : `Start ${several ? `${several.length} backtests` : 'backtest'} on ${chosenUnderlying?.underlying ?? '…'}${chosen ? ` · ${resolutionLabel(chosen.resolution)}` : ''}`}
        </button>
      </div>
    </div>
  )

  if (inline) {
    return (
      <div className="bt-config">
        <StrategyAside strategy={strategy} titleId="backtest-title" />
        {body}
      </div>
    )
  }

  return (
    <div
      className="modal"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose()
      }}
    >
      <div
        className="modal__card"
        role="dialog"
        aria-modal="true"
        aria-labelledby="backtest-title"
        tabIndex={-1}
        ref={cardRef}
      >
        <StrategyAside strategy={strategy} titleId="backtest-title" />
        {body}
      </div>
    </div>
  )
}

/** The launch dialog: the configurator in a modal. */
export function BacktestDialog(props: {
  strategy: StrategyListItem
  onClose: () => void
  onStarted?: (response: StartBacktestResponse) => void
  initial?: BacktestDialogInitial
}) {
  return <BacktestConfigurator {...props} />
}
