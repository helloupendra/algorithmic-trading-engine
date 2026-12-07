/**
 * Markets → Option chain → Alerts: what the chain alerts recorded on a day,
 * and the rules they run on (GET /api/OptionChain/alerts).
 *
 * Four rules, each an event at most once a day: the index breaking the day's
 * straddle band (the wide band on expiry day), our ATM IV jumping, a strike's
 * OI building or unwinding unusually fast, and the chain recorder going quiet
 * while the market is open (to the system channel). The settings are the
 * desk's, not a user's: everyone with the chain sees them, an admin changes
 * them here, and the scanner reads them on its next pass.
 */

import { useMemo, useState } from 'react'
import type { ReactNode } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useChainAlerts, useSaveChainAlertSettings } from '../../../lib/queries'
import { alertKindLabel, istHm, settingsFromForm } from '../../../lib/chainMetrics'
import type { ChainAlertSettings, ChainAlerts } from '../../../lib/chainMetrics'
import { replayDay } from '../../../lib/chainReplay'
import { istDate } from '../../../lib/optionChain'
import { dayLabel } from '../../../lib/straddle'
import { formatAge } from '../../../lib/format'
import { EmptyState, InlineError, Loading, Panel } from '../../../components/ui'
import './chain-metrics.css'

type NumberKey = 'ivJumpPoints' | 'ivJumpMinutes' | 'oiSurgePercent' | 'oiSurgeSidePercent' | 'oiSurgeMinutes' | 'oiSurgeStrikes' | 'recorderStallMinutes'
type SwitchKey = 'bandBreak' | 'ivJump' | 'oiSurge' | 'recorderStall' | 'telegram'

export function ChainAlertsView({ underlying }: { underlying: string }) {
  const [params] = useSearchParams()
  const today = istDate(Date.now())
  const day = replayDay(params.get('d')) ?? today
  const query = useChainAlerts(day === today ? null : day)
  const [all, setAll] = useState(false)

  if (query.isError && !query.data) return <InlineError error={query.error} />
  if (!query.data) return <Loading label="Reading the chain alerts…" />
  const data = query.data
  const events = all ? data.events : data.events.filter((e) => e.underlying === underlying)

  return (
    <div className="cm">
      <StatusLine data={data} />

      <Panel
        title={`Alerts on ${dayLabel(day)}${day === today ? ' · today' : ''}`}
        actions={
          <div className="oc-seg" role="group" aria-label="Which underlyings">
            <button type="button" aria-pressed={!all} onClick={() => setAll(false)}>
              {underlying}
            </button>
            <button type="button" aria-pressed={all} onClick={() => setAll(true)}>
              All
            </button>
          </div>
        }
      >
        {events.length === 0 ? (
          <EmptyState>
            No chain alert {all ? '' : `for ${underlying} `}on {dayLabel(day)}
            {day === today && data.serviceEnabled ? ' so far' : ''}.
            {!data.serviceEnabled && ' The scanner is off on this installation (OptionChainAlerts:Enabled).'}
          </EmptyState>
        ) : (
          <div className="tablewrap">
            <table className="table cm-alerts">
              <thead>
                <tr>
                  <th>IST</th>
                  <th>Underlying</th>
                  <th>Alert</th>
                  <th>What</th>
                  <th>Telegram</th>
                </tr>
              </thead>
              <tbody>
                {events.map((e) => (
                  <tr key={e.id}>
                    <td className="mono">{istHm(e.occurredUtc)}</td>
                    <td>{e.underlying}</td>
                    <td>
                      <span className={`cm-kind cm-kind--${e.kind || 'other'}`}>{alertKindLabel(e.kind)}</span>
                    </td>
                    <td>
                      <b>{e.title}</b>
                      <div className="small muted">{e.message}</div>
                    </td>
                    <td className="small">{e.deliveredToTelegram ? 'sent' : <span className="muted">page only</span>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Panel>

      {/* Keyed by what is stored: a save, or another admin's, starts the form again from it. */}
      <SettingsPanel key={JSON.stringify(data.settings)} data={data} />
    </div>
  )
}

function StatusLine({ data }: { data: ChainAlerts }) {
  const telegram = !data.telegramConfigured
    ? 'Telegram is not configured on this installation; alerts are on this page only.'
    : !data.settings.telegram
      ? 'Telegram is off in the settings below; alerts are on this page only.'
      : `Market alerts go to the ${data.marketChannel} channel, at most ${data.maxMessages} messages in ${data.messageWindowMinutes} minutes (the rest are on this page); a stalled recorder goes to the system channel.`
  return (
    <div className="cm-status small">
      <p>
        {data.serviceEnabled ? (
          <>
            Scanned every 30 seconds while the market is open
            {data.lastScanUtc ? ` · last ${formatAge(data.lastScanUtc)}` : ' · not scanned yet since the API started'}.
          </>
        ) : (
          <span className="warn">The chain alert scanner is off on this installation (OptionChainAlerts:Enabled=false).</span>
        )}{' '}
        {telegram}
        {data.telegramSuppressed > 0 && ` ${data.telegramSuppressed} held back since the API started.`}
      </p>
      {data.lastError && (
        <p className="warn">
          Last scan error {data.lastErrorUtc ? `at ${istHm(data.lastErrorUtc)} IST` : ''}: {data.lastError}
        </p>
      )}
      {data.lastTelegramProblem && <p className="muted">Telegram: {data.lastTelegramProblem}</p>}
      {data.settingsProblem && <p className="warn">{data.settingsProblem}</p>}
    </div>
  )
}

function SettingsPanel({ data }: { data: ChainAlerts }) {
  const save = useSaveChainAlertSettings()
  const [form, setForm] = useState<ChainAlertSettings>(data.settings)
  const [text, setText] = useState<Partial<Record<keyof ChainAlertSettings, string>>>({})
  const [error, setError] = useState<string | null>(null)
  const stored = JSON.stringify(data.settings)

  const editable = data.canEdit
  const dirty = useMemo(() => JSON.stringify(form) !== stored || Object.keys(text).length > 0, [form, stored, text])

  const toggle = (key: SwitchKey) => setForm((f) => ({ ...f, [key]: !f[key] }))
  const numberField = (key: NumberKey, label: string, unit: string, step = '1') => (
    <label className="cm-field">
      <span>{label}</span>
      <input
        className="field__input field__input--sm mono"
        type="number"
        min={0}
        step={step}
        value={text[key] ?? String(form[key])}
        disabled={!editable}
        onChange={(e) => setText((t) => ({ ...t, [key]: e.target.value }))}
      />
      <span className="muted">{unit}</span>
    </label>
  )
  const switchRow = (key: SwitchKey, label: string, detail: ReactNode) => (
    <div className="cm-rule">
      <button type="button" className="oc-toggle" aria-pressed={form[key]} disabled={!editable} onClick={() => toggle(key)}>
        <span className="oc-toggle__box" aria-hidden="true" />
        {label}
      </button>
      <div className="cm-rule__detail small">{detail}</div>
    </div>
  )

  const onSave = () => {
    const next = settingsFromForm(form, text)
    if ('error' in next) {
      setError(next.error)
      return
    }
    setError(null)
    save.mutate(next)
  }

  return (
    <Panel title="Rules" actions={<span className="faint small">{editable ? 'an admin’s settings, for every reader' : 'read-only: an admin changes these'}</span>}>
      <div className="cm-rules">
        {switchRow(
          'bandBreak',
          'Straddle band break',
          <>The index trades through the day&apos;s band (09:30 ± 1.62 × E; on expiry day the wide band). Once a day each way.</>,
        )}
        {switchRow(
          'ivJump',
          'ATM IV jump',
          <>
            Our ATM IV moves by {numberField('ivJumpPoints', '', 'vol points', '0.25')} within {numberField('ivJumpMinutes', '', 'minutes')}, from 09:30, not in an
            expiry&apos;s last hour. Once a day each way.
          </>,
        )}
        {switchRow(
          'oiSurge',
          'OI surge at a strike',
          <>
            A strike&apos;s OI moves by {numberField('oiSurgePercent', '', '% of itself')} and {numberField('oiSurgeSidePercent', '', "% of its side's OI", '0.5')}{' '}
            within {numberField('oiSurgeMinutes', '', 'minutes')}, across the money ± {numberField('oiSurgeStrikes', '', 'strikes')}. Once a day per strike, side and
            direction.
          </>,
        )}
        {switchRow(
          'recorderStall',
          'Chain recorder stall',
          <>No capture of an index chain for {numberField('recorderStallMinutes', '', 'minutes')} while its market is open. To the system channel.</>,
        )}
        {switchRow('telegram', 'Send to Telegram', <>Off: the market alerts are recorded on this page only. A recorder stall is sent either way.</>)}
        <label className="cm-field cm-field--wide">
          <span>Underlyings</span>
          <input
            className="field__input field__input--sm mono"
            value={text.underlyings ?? form.underlyings.join(', ')}
            disabled={!editable}
            onChange={(e) => setText((t) => ({ ...t, underlyings: e.target.value }))}
          />
        </label>
      </div>
      {editable && (
        <div className="cm-save">
          <span className="muted small">The scanner reads the saved rules on its next pass.</span>
          <button type="button" className="btn btn--sm btn--primary" disabled={!dirty || save.isPending} onClick={onSave}>
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
          {dirty && (
            <button
              type="button"
              className="btn btn--sm btn--ghost"
              onClick={() => {
                setForm(data.settings)
                setText({})
                setError(null)
              }}
            >
              Discard
            </button>
          )}
          {error && <span className="warn small">{error}</span>}
          {save.isError && <InlineError error={save.error} />}
        </div>
      )}
      <p className="small-note">
        The defaults were set on recorded days: ATM IV moved one point in five minutes once in five index-days (NIFTY, 7 Dec
        12:20), and the OI rule at 25% and 4% fired at about six NIFTY strike-sides a day, four on SENSEX and none on BANKNIFTY.
      </p>
    </Panel>
  )
}
