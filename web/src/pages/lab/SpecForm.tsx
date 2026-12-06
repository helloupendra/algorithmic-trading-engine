/**
 * Strategy Lab — the spec as a form, every field of section 2 of the design
 * with a plain label and a short hint, in the order a trader thinks of a
 * rule: the market and the candles, which days, the setup, the entry, the
 * option, the exits, the limits, the money.
 *
 * Condition and level boxes take the expressions of section 3. A click in
 * one makes it the box the reference panel writes into (insertTarget.ts).
 * Every issue, the editor's own or the server's, is shown under the field
 * whose spec path it names.
 */

import { useLayoutEffect, useRef, type ReactNode } from 'react'
import { Panel } from '../../components/ui'
import { IconPlus, IconX } from '../../components/icons'
import { formatNumber } from '../../lib/format'
import {
  LAB_LOT_SIZES,
  LAB_STRIKE_STEPS,
  LAB_TIMEFRAMES,
  LAB_UNDERLYINGS,
  issuesAt,
  parseNumber,
  type LabEntryWhen,
  type LabForm,
  type LabIssue,
  type LabOptionType,
  type LabStopKind,
  type LabTargetKind,
  type LabTrailKind,
} from '../../lib/lab'
import { useInsertTarget } from './insertTarget'

export type SetField = <K extends keyof LabForm>(key: K, value: LabForm[K]) => void

/* ------------------------------------------------------------ small parts */

function Issues({ issues }: { issues: readonly LabIssue[] }) {
  if (issues.length === 0) return null
  return (
    <>
      {issues.map((issue, i) => (
        <p key={`${issue.field}-${i}`} className="sl-issue">
          {issue.message}
        </p>
      ))}
    </>
  )
}

function Field({
  label,
  hint,
  issues = [],
  htmlFor,
  wide,
  children,
}: {
  label: string
  hint?: ReactNode
  issues?: readonly LabIssue[]
  htmlFor?: string
  wide?: boolean
  children: ReactNode
}) {
  return (
    <div className={`field ${wide ? 'sl-wide' : ''}`}>
      {htmlFor ? (
        <label className="field__label" htmlFor={htmlFor}>
          {label}
        </label>
      ) : (
        <span className="field__label">{label}</span>
      )}
      {children}
      {hint && <span className="field__help">{hint}</span>}
      <Issues issues={issues} />
    </div>
  )
}

function NumberInput({
  id,
  value,
  onChange,
  placeholder,
  invalid,
  prefix,
}: {
  id: string
  value: string
  onChange: (value: string) => void
  placeholder?: string
  invalid?: boolean
  prefix?: string
}) {
  return (
    <input
      id={id}
      className="field__input field__input--sm"
      inputMode="decimal"
      autoComplete="off"
      value={value}
      placeholder={placeholder}
      aria-invalid={invalid || undefined}
      aria-label={prefix}
      onChange={(e) => onChange(e.target.value)}
    />
  )
}

/** An expression box: a click in it makes it where the reference panel writes. */
export function ExprInput({
  id,
  value,
  onChange,
  placeholder,
  invalid,
  label,
}: {
  id: string
  value: string
  onChange: (value: string) => void
  placeholder?: string
  invalid?: boolean
  /** Its name, for the reference panel and for a screen reader. */
  label: string
}) {
  const register = useInsertTarget()
  const latest = useRef(onChange)
  useLayoutEffect(() => {
    latest.current = onChange
  })
  return (
    <input
      id={id}
      className="field__input field__input--sm sl-expr"
      value={value}
      spellCheck={false}
      autoComplete="off"
      autoCapitalize="off"
      placeholder={placeholder}
      aria-label={label}
      aria-invalid={invalid || undefined}
      onFocus={(e) => register({ el: e.currentTarget, apply: (v) => latest.current(v), label })}
      onChange={(e) => onChange(e.target.value)}
    />
  )
}

/**
 * A list of conditions, all of which must hold: one box a row, a remove
 * button, an add button under. An empty list still shows one blank row to
 * type in; blank rows are dropped when the spec is built.
 */
export function ConditionList({
  id,
  label,
  hint,
  rows,
  onChange,
  path,
  issues,
  placeholder,
}: {
  id: string
  label: string
  hint?: ReactNode
  rows: string[]
  onChange: (rows: string[]) => void
  /** The spec path of the list ("setup.long"); a row is path[i]. */
  path: string
  issues: readonly LabIssue[]
  placeholder?: string
}) {
  const shown = rows.length > 0 ? rows : ['']
  const setRow = (i: number, value: string) => onChange(shown.map((r, j) => (j === i ? value : r)))
  const removeRow = (i: number) => onChange(shown.length === 1 ? [] : shown.filter((_, j) => j !== i))
  const listIssues = issuesAt(issues, path, true)

  return (
    <div className="field">
      <span className="field__label" id={`${id}-label`}>
        {label}
      </span>
      <div className="sl-conds" role="group" aria-labelledby={`${id}-label`}>
        {shown.map((row, i) => {
          const rowIssues = issuesAt(issues, `${path}[${i}]`)
          return (
            <div key={i} className="sl-cond">
              <span className="sl-cond__n">{i + 1}</span>
              <ExprInput
                id={`${id}-${i}`}
                value={row}
                onChange={(v) => setRow(i, v)}
                placeholder={i === 0 ? placeholder : undefined}
                invalid={rowIssues.length > 0}
                label={`${label}, row ${i + 1}`}
              />
              <button
                type="button"
                className="btn btn--ghost btn--sm"
                onClick={() => removeRow(i)}
                disabled={shown.length === 1 && row === ''}
                aria-label={`Remove row ${i + 1} of ${label}`}
                title="Remove this condition"
              >
                <IconX style={{ width: 12, height: 12 }} />
              </button>
              {rowIssues.length > 0 && (
                <div className="sl-cond__issue">
                  <Issues issues={rowIssues} />
                </div>
              )}
            </div>
          )
        })}
        <button type="button" className="btn btn--ghost btn--sm sl-conds__add" onClick={() => onChange([...shown, ''])}>
          <IconPlus style={{ width: 12, height: 12 }} /> Add a condition
        </button>
      </div>
      {hint && <span className="field__help">{hint}</span>}
      <Issues issues={listIssues} />
    </div>
  )
}

function Seg<T extends string>({
  value,
  options,
  onChange,
  label,
}: {
  value: T
  options: ReadonlyArray<readonly [T, string]>
  onChange: (value: T) => void
  label: string
}) {
  return (
    <div className="seg seg--wrap" role="group" aria-label={label}>
      {options.map(([option, text]) => (
        <button key={option} type="button" className={`seg__btn ${value === option ? 'is-active' : ''}`} aria-pressed={value === option} onClick={() => onChange(option)}>
          {text}
        </button>
      ))}
    </div>
  )
}

/** Two expressions, one per side, for a level the setup candle fixes. */
function SidePair({
  id,
  long,
  short,
  onLong,
  onShort,
  pathLong,
  pathShort,
  issues,
  what,
  placeholders,
}: {
  id: string
  long: string
  short: string
  onLong: (v: string) => void
  onShort: (v: string) => void
  pathLong: string
  pathShort: string
  issues: readonly LabIssue[]
  what: string
  placeholders: [string, string]
}) {
  const longIssues = issuesAt(issues, pathLong)
  const shortIssues = issuesAt(issues, pathShort)
  return (
    <div className="sl-pair">
      <Field label={`${what}, long side`} htmlFor={`${id}-long`} issues={longIssues}>
        <ExprInput id={`${id}-long`} value={long} onChange={onLong} placeholder={placeholders[0]} invalid={longIssues.length > 0} label={`${what}, long side`} />
      </Field>
      <Field label={`${what}, short side`} htmlFor={`${id}-short`} issues={shortIssues}>
        <ExprInput id={`${id}-short`} value={short} onChange={onShort} placeholder={placeholders[1]} invalid={shortIssues.length > 0} label={`${what}, short side`} />
      </Field>
    </div>
  )
}

/* ------------------------------------------------------------- the form */

const ENTRY_OPTIONS: ReadonlyArray<readonly [LabEntryWhen, string]> = [
  ['next_open', "Next candle's open"],
  ['close', "Setup candle's close"],
  ['break', 'When the index breaks a level'],
]

const ENTRY_HINTS: Record<LabEntryWhen, string> = {
  next_open: "Bought at the open of the candle after the setup (the option's 1-minute open, else its last close).",
  close: "Bought at the setup candle's close.",
  break: "Bought at the option's close in the minute the index trades beyond the level.",
}

const OPTION_TYPES: ReadonlyArray<readonly [LabOptionType, string]> = [
  ['CE', 'Call (CE)'],
  ['PE', 'Put (PE)'],
]

const TARGET_KINDS: ReadonlyArray<readonly [LabTargetKind, string]> = [
  ['none', 'No target'],
  ['premium_points', 'Premium points'],
  ['premium_percent', 'Premium percent'],
  ['index_points', 'Index points'],
]

const STOP_KINDS: ReadonlyArray<readonly [LabStopKind, string]> = [...TARGET_KINDS.map(([k, t]) => [k, k === 'none' ? 'No stop' : t] as const), ['index_level', 'Index level (an expression)']]

const TRAIL_KINDS: ReadonlyArray<readonly [LabTrailKind, string]> = [
  ['none', 'No trail'],
  ['index_points', 'Index points'],
  ['index_expr', 'Index distance from an expression'],
  ['premium_points', 'Premium points'],
]

const VALUE_HINT: Record<string, string> = {
  premium_points: 'Rupees of premium from the entry price, e.g. 20.',
  premium_percent: 'Percent of the entry premium, e.g. 30.',
  index_points: 'Index points from the index at entry, e.g. 40.',
}

function KindSelect<T extends string>({ id, value, options, onChange, label }: { id: string; value: T; options: ReadonlyArray<readonly [T, string]>; onChange: (v: T) => void; label: string }) {
  return (
    <select id={id} className="field__input field__input--sm" value={value} aria-label={label} onChange={(e) => onChange(e.target.value as T)}>
      {options.map(([k, t]) => (
        <option key={k} value={k}>
          {t}
        </option>
      ))}
    </select>
  )
}

export function SpecForm({ form, set, issues }: { form: LabForm; set: SetField; issues: readonly LabIssue[] }) {
  const at = (path: string, exact = false) => issuesAt(issues, path, exact)
  const bad = (path: string, exact = false) => at(path, exact).length > 0
  const lotSize = LAB_LOT_SIZES[form.underlying]
  const lots = parseNumber(form.lots)
  const step = LAB_STRIKE_STEPS[form.underlying]

  return (
    <div className="sl-form">
      <Panel title="Market & candles">
        <p className="sl-section-hint">Which index the signals come from, how big a candle is, and the hours the strategy may trade.</p>
        <div className="sl-grid">
          <Field label="Strategy name" htmlFor="sl-name" issues={at('name')} wide>
            <input
              id="sl-name"
              className="field__input"
              value={form.name}
              placeholder="e.g. NIFTY 3-candle breakout"
              aria-invalid={bad('name') || undefined}
              onChange={(e) => set('name', e.target.value)}
            />
          </Field>
          <Field label="Index" hint="Signals come from the index itself; the trade buys its option." issues={at('underlying')}>
            <Seg value={form.underlying} options={LAB_UNDERLYINGS.map((u) => [u, u] as const)} onChange={(v) => set('underlying', v)} label="Index" />
          </Field>
          <Field label="Candle size" htmlFor="sl-timeframe" hint="Built from 1-minute bars, starting 09:15." issues={at('timeframe')}>
            <select id="sl-timeframe" className="field__input field__input--sm" value={form.timeframe} onChange={(e) => set('timeframe', e.target.value)}>
              {LAB_TIMEFRAMES.map((m) => (
                <option key={m} value={String(m)}>
                  {m} minute{m === 1 ? '' : 's'}
                </option>
              ))}
            </select>
          </Field>
          <Field label="First candle to look at" htmlFor="sl-first" hint="09:15 means all. A candle before it is never c0, c1, …" issues={at('session.first_candle')}>
            <input id="sl-first" type="time" className="field__input field__input--sm" value={form.firstCandle} aria-invalid={bad('session.first_candle') || undefined} onChange={(e) => set('firstCandle', e.target.value)} />
          </Field>
          <Field label="Last new trade" htmlFor="sl-last" hint="No new trade starts after this time." issues={at('session.last_entry')}>
            <input id="sl-last" type="time" className="field__input field__input--sm" value={form.lastEntry} aria-invalid={bad('session.last_entry') || undefined} onChange={(e) => set('lastEntry', e.target.value)} />
          </Field>
          <Field label="Square off" htmlFor="sl-sq" hint="Anything open is sold at the option's close of the minute before (15:15 → the 15:14 close)." issues={at('session.square_off')}>
            <input id="sl-sq" type="time" className="field__input field__input--sm" value={form.squareOff} aria-invalid={bad('session.square_off') || undefined} onChange={(e) => set('squareOff', e.target.value)} />
          </Field>
        </div>
      </Panel>

      <Panel title="Day filter">
        <p className="sl-section-hint">
          Facts about the day that every setup must also meet, such as <code>prev_day.range &lt;= 0.8 * adr(10)</code>. Leave it empty to
          trade every day.
        </p>
        <ConditionList id="sl-day" label="Trade only on days when" rows={form.dayFilter} onChange={(v) => set('dayFilter', v)} path="day_filter" issues={issues} placeholder="prev_day.range <= 0.8 * adr(10)" />
      </Panel>

      <Panel title="Setup">
        <p className="sl-section-hint">
          Every condition in a list must hold on a closed candle. <code>c0</code> is the candle that just closed, <code>c1</code> the one
          before it. A side with no conditions never trades; a candle where both sides hold is skipped.
        </p>
        <div className="sl-pair">
          <ConditionList
            id="sl-long"
            label={`Long setup (buys the ${form.tradeLong})`}
            rows={form.setupLong}
            onChange={(v) => set('setupLong', v)}
            path="setup.long"
            issues={issues}
            placeholder="c0.high > c1.high"
          />
          <ConditionList
            id="sl-short"
            label={`Short setup (buys the ${form.tradeShort})`}
            rows={form.setupShort}
            onChange={(v) => set('setupShort', v)}
            path="setup.short"
            issues={issues}
            placeholder="c0.low < c1.low"
          />
        </div>
        <Issues issues={at('setup', true)} />
      </Panel>

      <Panel title="Entry">
        <div className="sl-grid">
          <Field label="Buy at" hint={ENTRY_HINTS[form.entryWhen]} issues={at('entry.when')} wide>
            <Seg value={form.entryWhen} options={ENTRY_OPTIONS} onChange={(v) => set('entryWhen', v)} label="Buy at" />
          </Field>
        </div>
        {form.entryWhen === 'break' && (
          <div style={{ display: 'grid', gap: 14, marginTop: 14 }}>
            <SidePair
              id="sl-level"
              what="Break level"
              long={form.entryLevelLong}
              short={form.entryLevelShort}
              onLong={(v) => set('entryLevelLong', v)}
              onShort={(v) => set('entryLevelShort', v)}
              pathLong="entry.level.long"
              pathShort="entry.level.short"
              issues={issues}
              placeholders={['c0.high', 'c0.low']}
            />
            <div className="sl-grid">
              <Field label="The level stays live" htmlFor="sl-valid" hint="Candles after the setup, or until the last new trade." issues={at('entry.valid_for')}>
                <div className="rules__pair">
                  <NumberInput
                    id="sl-valid"
                    value={form.entryValidFor === 'day' ? '' : form.entryValidFor}
                    onChange={(v) => set('entryValidFor', v)}
                    placeholder={form.entryValidFor === 'day' ? 'all day' : '1'}
                    invalid={bad('entry.valid_for')}
                    prefix="Candles the level stays live"
                  />
                  <label className="sl-check" style={{ alignItems: 'center' }}>
                    <input type="checkbox" checked={form.entryValidFor === 'day'} onChange={(e) => set('entryValidFor', e.target.checked ? 'day' : '1')} />
                    <span>All day</span>
                  </label>
                </div>
              </Field>
            </div>
          </div>
        )}
      </Panel>

      <Panel title="Option & strike">
        <p className="sl-section-hint">Buy only: every trade buys a call or a put.</p>
        <div className="sl-grid">
          <Field label="Long setup buys" issues={at('trade.long')}>
            <Seg value={form.tradeLong} options={OPTION_TYPES} onChange={(v) => set('tradeLong', v)} label="Long setup buys" />
          </Field>
          <Field label="Short setup buys" issues={at('trade.short')}>
            <Seg value={form.tradeShort} options={OPTION_TYPES} onChange={(v) => set('tradeShort', v)} label="Short setup buys" />
          </Field>
          <Field
            label="Round strike to"
            htmlFor="sl-round"
            hint={`The index at entry rounded to this step. Blank: ${form.underlying}'s own ${step}. 100 means never a 50 strike.`}
            issues={at('trade.strike.round_to')}
          >
            <NumberInput id="sl-round" value={form.roundTo} onChange={(v) => set('roundTo', v)} placeholder={String(step)} invalid={bad('trade.strike.round_to')} />
          </Field>
          <Field label="Steps into the money" htmlFor="sl-itm" hint="0 at the money, 1 one step in, −1 one step out." issues={at('trade.strike.itm_steps')}>
            <NumberInput id="sl-itm" value={form.itmSteps} onChange={(v) => set('itmSteps', v)} placeholder="0" invalid={bad('trade.strike.itm_steps')} />
          </Field>
          <Field
            label="Lots"
            htmlFor="sl-lots"
            hint={
              lots != null && Number.isInteger(lots) && lots > 0
                ? `${formatNumber(lots)} × ${lotSize} (${form.underlying} lot size) = ${formatNumber(lots * lotSize)} units a trade.`
                : `Each lot is ${lotSize} units of ${form.underlying}.`
            }
            issues={at('trade.lots')}
          >
            <NumberInput id="sl-lots" value={form.lots} onChange={(v) => set('lots', v)} placeholder="1" invalid={bad('trade.lots')} />
          </Field>
        </div>
      </Panel>

      <Panel title="Exits">
        <p className="sl-section-hint">
          A target fills at exactly its price when the option's 1-minute high reaches it. A premium stop fills at the stop, or at the
          minute's open if the option opens below it. An index stop or trail sells at the close of the minute the index crosses it.
          Target and stop in the same minute: the stop.
        </p>
        <div style={{ display: 'grid', gap: 12 }}>
          <div className="sl-exit">
            <div className="sl-exit__head">
              <span className="sl-exit__title">Target</span>
            </div>
            <div className="sl-grid">
              <Field label="Kind" htmlFor="sl-target-kind">
                <KindSelect id="sl-target-kind" value={form.targetKind} options={TARGET_KINDS} onChange={(v) => set('targetKind', v)} label="Target kind" />
              </Field>
              {form.targetKind !== 'none' && (
                <Field label="Target" htmlFor="sl-target" hint={VALUE_HINT[form.targetKind]} issues={at('exit.target')}>
                  <NumberInput id="sl-target" value={form.targetValue} onChange={(v) => set('targetValue', v)} placeholder="20" invalid={bad('exit.target')} />
                </Field>
              )}
            </div>
          </div>

          <div className="sl-exit">
            <div className="sl-exit__head">
              <span className="sl-exit__title">Stop</span>
            </div>
            <div className="sl-grid">
              <Field label="Kind" htmlFor="sl-stop-kind">
                <KindSelect id="sl-stop-kind" value={form.stopKind} options={STOP_KINDS} onChange={(v) => set('stopKind', v)} label="Stop kind" />
              </Field>
              {form.stopKind !== 'none' && form.stopKind !== 'index_level' && (
                <Field label="Stop" htmlFor="sl-stop" hint={VALUE_HINT[form.stopKind]} issues={at('exit.stop', true)}>
                  <NumberInput id="sl-stop" value={form.stopValue} onChange={(v) => set('stopValue', v)} placeholder="15" invalid={bad('exit.stop', true)} />
                </Field>
              )}
            </div>
            {form.stopKind === 'index_level' && (
              <>
                <SidePair
                  id="sl-stop-level"
                  what="Stop level"
                  long={form.stopLong}
                  short={form.stopShort}
                  onLong={(v) => set('stopLong', v)}
                  onShort={(v) => set('stopShort', v)}
                  pathLong="exit.stop.index_level.long"
                  pathShort="exit.stop.index_level.short"
                  issues={issues}
                  placeholders={['c0.low', 'c0.high']}
                />
                <span className="field__help">An index level fixed when the setup candle closes, e.g. c0.low for a long trade.</span>
                <Issues issues={at('exit.stop', true)} />
              </>
            )}
          </div>

          <div className="sl-exit">
            <div className="sl-exit__head">
              <span className="sl-exit__title">Trailing stop</span>
              <span className="field__help">Follows the best price since entry and only tightens.</span>
            </div>
            <div className="sl-grid">
              <Field label="Kind" htmlFor="sl-trail-kind">
                <KindSelect id="sl-trail-kind" value={form.trailKind} options={TRAIL_KINDS} onChange={(v) => set('trailKind', v)} label="Trail kind" />
              </Field>
              {form.trailKind !== 'none' && form.trailKind !== 'index_expr' && (
                <Field label="Trail by" htmlFor="sl-trail" hint={VALUE_HINT[form.trailKind]} issues={at('exit.trail', true)}>
                  <NumberInput id="sl-trail" value={form.trailValue} onChange={(v) => set('trailValue', v)} placeholder="30" invalid={bad('exit.trail', true)} />
                </Field>
              )}
            </div>
            {form.trailKind === 'index_expr' && (
              <>
                <SidePair
                  id="sl-trail-expr"
                  what="Trail distance"
                  long={form.trailLong}
                  short={form.trailShort}
                  onLong={(v) => set('trailLong', v)}
                  onShort={(v) => set('trailShort', v)}
                  pathLong="exit.trail.index_expr.long"
                  pathShort="exit.trail.index_expr.short"
                  issues={issues}
                  placeholders={['1.5 * atr(14)', '1.5 * atr(14)']}
                />
                <span className="field__help">Index points worked out when the setup candle closes, e.g. 1.5 * atr(14).</span>
                <Issues issues={at('exit.trail', true)} />
              </>
            )}
          </div>

          <div className="sl-exit">
            <div className="sl-exit__head">
              <span className="sl-exit__title">Exit early when</span>
              <span className="field__help">Judged at each candle close; sells at that candle's close. Optional.</span>
            </div>
            <div className="sl-pair">
              <ConditionList
                id="sl-xl"
                label="A long trade exits when"
                rows={form.exitWhenLong}
                onChange={(v) => set('exitWhenLong', v)}
                path="exit.exit_when.long"
                issues={issues}
                placeholder="cross_below(ema(9), ema(21))"
              />
              <ConditionList
                id="sl-xs"
                label="A short trade exits when"
                rows={form.exitWhenShort}
                onChange={(v) => set('exitWhenShort', v)}
                path="exit.exit_when.short"
                issues={issues}
                placeholder="cross_above(ema(9), ema(21))"
              />
            </div>
            <Issues issues={at('exit.exit_when', true)} />
          </div>

          <div className="sl-grid">
            <Field label="Most minutes in a trade" htmlFor="sl-maxmin" hint="Sold after this many minutes. Blank: no limit." issues={at('exit.max_minutes')}>
              <NumberInput id="sl-maxmin" value={form.maxMinutes} onChange={(v) => set('maxMinutes', v)} placeholder="no limit" invalid={bad('exit.max_minutes')} />
            </Field>
          </div>
        </div>
      </Panel>

      <Panel title="Limits">
        <div className="sl-grid">
          <div className="field sl-wide">
            <label className="sl-check">
              <input type="checkbox" checked={form.oneAtATime} onChange={(e) => set('oneAtATime', e.target.checked)} />
              <span>One trade at a time</span>
              <span className="field__help">A setup while a trade is open is skipped.</span>
            </label>
            <Issues issues={at('limits.one_at_a_time')} />
          </div>
          <Field label="Trades a day, at most" htmlFor="sl-mtd" hint="Blank: no limit." issues={at('limits.max_trades_per_day')}>
            <NumberInput id="sl-mtd" value={form.maxTradesPerDay} onChange={(v) => set('maxTradesPerDay', v)} placeholder="no limit" invalid={bad('limits.max_trades_per_day')} />
          </Field>
          <Field label="Stop the day after losing trades" htmlFor="sl-mld" hint="The day ends after this many losing trades." issues={at('limits.max_losses_per_day')}>
            <NumberInput id="sl-mld" value={form.maxLossesPerDay} onChange={(v) => set('maxLossesPerDay', v)} placeholder="no limit" invalid={bad('limits.max_losses_per_day')} />
          </Field>
          <Field label="Day loss limit (₹)" htmlFor="sl-dl" hint="The day ends once the booked loss reaches this." issues={at('limits.day_loss')}>
            <NumberInput id="sl-dl" value={form.dayLoss} onChange={(v) => set('dayLoss', v)} placeholder="no limit" invalid={bad('limits.day_loss')} />
          </Field>
          <Field label="Day profit target (₹)" htmlFor="sl-dp" hint="The day ends once the booked profit reaches this." issues={at('limits.day_profit')}>
            <NumberInput id="sl-dp" value={form.dayProfit} onChange={(v) => set('dayProfit', v)} placeholder="no limit" invalid={bad('limits.day_profit')} />
          </Field>
        </div>
      </Panel>

      <Panel title="Capital & costs">
        <div className="sl-grid">
          <Field label="Starting capital (₹)" htmlFor="sl-cap" hint="The money the account view starts with." issues={at('capital')}>
            <NumberInput id="sl-cap" value={form.capital} onChange={(v) => set('capital', v)} placeholder="30000" invalid={bad('capital')} />
          </Field>
          <Field label="Slippage (%)" htmlFor="sl-slip" hint="Of the premium, against each fill. 0 for none." issues={at('costs.slippage_percent')}>
            <NumberInput id="sl-slip" value={form.slippagePercent} onChange={(v) => set('slippagePercent', v)} placeholder="0" invalid={bad('costs.slippage_percent')} />
          </Field>
          <div className="field">
            <label className="sl-check">
              <input type="checkbox" checked={form.charges} onChange={(e) => set('charges', e.target.checked)} />
              <span>Take off charges</span>
              <span className="field__help">Brokerage and statutory charges on every trade.</span>
            </label>
            <Issues issues={at('costs.charges')} />
          </div>
        </div>
      </Panel>
    </div>
  )
}
