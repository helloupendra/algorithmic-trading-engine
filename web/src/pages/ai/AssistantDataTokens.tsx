/**
 * The Data tokens box: the keys an outside reader (Ira's server, Muse) opens
 * the desk's read-only data gateway with. On AI → Assistant's side panel.
 *
 * Each token is named, given scopes (desk, market, server) and a life, and is
 * shown once: the desk keeps only its SHA-256. It opens the gateway's GETs for
 * its scopes and nothing else. Revoke works from the next call. The brief to
 * hand the reader with it (where to ask, how, and how to read the answers)
 * is one copy away; the token goes in the reader's own secret field, never in
 * a chat.
 */

import { useId, useState } from 'react'
import type { FormEvent } from 'react'
import { clockTime } from '../../lib/ai'
import {
  DATA_SCOPES,
  dataTokenProblem,
  gatewayBase,
  readerBrief,
  useCreateDataToken,
  useDataTokens,
  useRevokeDataToken,
} from '../../lib/dataTokens'
import type { DataScope, DataTokenMade } from '../../lib/dataTokens'
import { ApiError } from '../../lib/api'
import { Badge, Panel, WaitText } from '../../components/ui'
import { CopyButton } from './parts'
import { errorText, useNow } from './common'

const LIVES: { days: number | null; label: string }[] = [
  { days: 30, label: '30 days' },
  { days: 90, label: '90 days' },
  { days: 180, label: '180 days' },
  { days: 366, label: 'a year' },
  { days: null, label: 'until revoked' },
]

export function DataTokensCard({ className = 'ai-side' }: { className?: string }) {
  const tokens = useDataTokens()
  const create = useCreateDataToken()
  const revoke = useRevokeDataToken()
  const [adding, setAdding] = useState(false)
  const [label, setLabel] = useState('')
  const [scopes, setScopes] = useState<DataScope[]>(['desk', 'market'])
  const [days, setDays] = useState<number | null>(180)
  const [made, setMade] = useState<DataTokenMade | null>(null)
  const [confirm, setConfirm] = useState<number | null>(null)
  const id = useId()
  const now = useNow(60_000)
  const t = tokens.data
  const base = gatewayBase(typeof window === 'undefined' ? 'https://www.openfno.com' : window.location.origin)
  const problem = dataTokenProblem({ label, scopes, days })
  const working = t?.tokens.filter((x) => x.state === 'active').length ?? 0
  const full = t != null && working >= t.maxTokens

  const toggle = (scope: DataScope) =>
    setScopes((current) =>
      current.includes(scope) ? current.filter((s) => s !== scope) : DATA_SCOPES.map((s) => s.scope).filter((s) => s === scope || current.includes(s)),
    )

  const submit = (e: FormEvent) => {
    e.preventDefault()
    if (problem || create.isPending) return
    create.mutate(
      { label, scopes, days },
      {
        onSuccess: (m) => {
          setMade(m)
          setAdding(false)
          setLabel('')
        },
      },
    )
  }

  return (
    <Panel title={<>Data tokens</>} className={`ai-phones ${className}`}>
      {tokens.isPending ? (
        <p className="faint ai-flush" role="status"><WaitText label="Asking the API…" /></p>
      ) : !t ? (
        <p className="small-note warn ai-flush">
          {tokens.error instanceof ApiError && tokens.error.status === 404
            ? 'This API build has no data tokens yet: they come with the next deploy.'
            : `The data tokens could not be read: ${errorText(tokens.error)}`}
        </p>
      ) : (
        <>
          <p className="ai-side__line">
            <Badge tone={t.enabled ? 'pos' : 'neutral'}>{t.enabled ? 'on' : 'off'}</Badge>
            <span className="faint">
              {working} of {t.maxTokens} working
            </span>
          </p>
          <p className="small-note ai-flush">
            A data token lets an outside reader (Ira's server, Muse) read the desk through <span className="mono">/api/data</span>: only
            the parts its scopes open, only reads. It is shown once, and the desk keeps only its hash.
          </p>
          {!t.enabled && <p className="small-note ai-flush">The data gateway is switched off on this desk (DataGateway:Enabled).</p>}

          {t.tokens.length > 0 && (
            <ul className="ai-owners">
              {t.tokens.map((x) => (
                <li key={x.id} className="ai-owner">
                  <span className="ai-owner__who">
                    <b>{x.label}</b>{' '}
                    {x.state !== 'active' && <Badge tone="neutral">{x.state}</Badge>}
                    <span className="faint">
                      {' '}
                      · {x.scopes.length > 0 ? x.scopes.join(', ') : 'no scope'} · {x.expiresUtc ? `until ${clockTime(x.expiresUtc, now)} IST` : 'until revoked'} ·{' '}
                      {x.lastUsedUtc ? `last read ${clockTime(x.lastUsedUtc, now)} IST` : 'not used yet'}
                    </span>
                  </span>
                  {confirm === x.id ? (
                    <span className="ai-owner__confirm">
                      <span className="small">Its reader is refused from the next call.</span>
                      <button
                        type="button"
                        className="btn btn--danger btn--sm"
                        disabled={revoke.isPending}
                        onClick={() => revoke.mutate(x.id, { onSuccess: () => setConfirm(null) })}
                      >
                        {revoke.isPending ? 'Revoking…' : 'Revoke'}
                      </button>
                      <button type="button" className="btn btn--ghost btn--sm" onClick={() => setConfirm(null)}>
                        Cancel
                      </button>
                    </span>
                  ) : (
                    <button type="button" className="btn btn--ghost btn--sm" onClick={() => setConfirm(x.id)}>
                      Revoke
                    </button>
                  )}
                </li>
              ))}
            </ul>
          )}
          {revoke.isError && (
            <div className="alert alert--error ai-flush" role="alert">
              {errorText(revoke.error)}
            </div>
          )}

          {made && (
            <div className="ai-pair ai-phones__made" role="status">
              <span className="ai-action__label">Token for {made.label}</span>
              <code className="ai-phones__token mono" aria-label="The data token">
                {made.token}
              </code>
              <p className="small-note ai-flush">
                Shown once: paste it into the reader's own secret field now (for Muse, its API-key or credentials box), never into a
                chat. The desk cannot show it again. Opens: {made.scopes.join(', ')}.
              </p>
              <div className="ai-pair__tools">
                <CopyButton text={made.token} label="Copy token" className="btn btn--primary btn--sm" />
                <CopyButton text={readerBrief(base, made.scopes)} label="Copy the brief" className="btn btn--ghost btn--sm" />
                <button type="button" className="btn btn--ghost btn--sm" onClick={() => setMade(null)}>
                  Done
                </button>
              </div>
            </div>
          )}

          {adding ? (
            <form className="ai-pinform" onSubmit={submit}>
              <label className="ai-action__label" htmlFor={`${id}-label`}>
                Who reads with it
              </label>
              <input
                id={`${id}-label`}
                className="field__input field__input--sm"
                maxLength={60}
                placeholder="Muse (Meta)"
                autoComplete="off"
                value={label}
                onChange={(e) => setLabel(e.target.value)}
              />
              <fieldset className="ai-scopes">
                <legend className="ai-action__label">What it may read</legend>
                {DATA_SCOPES.map((s) => (
                  <label key={s.scope} className="ai-scopes__item">
                    <input type="checkbox" checked={scopes.includes(s.scope)} onChange={() => toggle(s.scope)} />
                    <span>
                      <b>{s.label}</b> <span className="faint">· {s.opens}</span>
                    </span>
                  </label>
                ))}
              </fieldset>
              <label className="ai-action__label" htmlFor={`${id}-life`}>
                Works for
              </label>
              <select
                id={`${id}-life`}
                className="field__input field__input--sm"
                value={days == null ? 'never' : String(days)}
                onChange={(e) => setDays(e.target.value === 'never' ? null : Number(e.target.value))}
              >
                {LIVES.map((l) => (
                  <option key={l.label} value={l.days == null ? 'never' : String(l.days)}>
                    {l.label}
                  </option>
                ))}
              </select>
              {problem && label.trim() !== '' && <p className="small-note warn ai-flush">{problem}</p>}
              <div className="ai-pair__tools">
                <button type="submit" className="btn btn--primary btn--sm" disabled={problem != null || create.isPending}>
                  {create.isPending ? 'Making…' : 'Make a token'}
                </button>
                <button type="button" className="btn btn--ghost btn--sm" disabled={create.isPending} onClick={() => setAdding(false)}>
                  Cancel
                </button>
              </div>
            </form>
          ) : (
            !made && (
              <div className="ai-pair__tools">
                <button
                  type="button"
                  className="btn btn--sm"
                  disabled={!t.enabled || full}
                  title={full ? 'Revoke a token to add another' : undefined}
                  onClick={() => setAdding(true)}
                >
                  Add a reader
                </button>
                {full && <span className="faint small">At the most: revoke one to add another.</span>}
              </div>
            )
          )}
          {create.isError && (
            <div className="alert alert--error ai-flush" role="alert">
              {errorText(create.error)}
            </div>
          )}

          <details className="ai-phones__guide">
            <summary>What a reader is told</summary>
            <pre className="ai-scopes__brief mono">{readerBrief(base, scopes.length > 0 ? scopes : ['desk', 'market'])}</pre>
            <p className="ai-pair__tools ai-flush">
              <CopyButton text={readerBrief(base, scopes.length > 0 ? scopes : ['desk', 'market'])} label="Copy the brief" className="btn btn--ghost btn--sm" />
            </p>
          </details>
        </>
      )}
    </Panel>
  )
}
