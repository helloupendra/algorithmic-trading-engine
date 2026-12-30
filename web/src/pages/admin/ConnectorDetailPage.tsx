/**
 * One connector, in full: what the platform is taking from it right now, what
 * it can deliver, its app credentials, its session, and a probe that fetches
 * real bars so "saved" and "working" are never confused.
 *
 * Reached from the Connectors directory, and from the OAuth callback — the API
 * redirects to /system/connectors/{key} so the operator lands where they pressed
 * Connect.
 */

import { useEffect, useState } from 'react'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import { useMutation } from '@tanstack/react-query'
import { api } from '../../lib/api'
import {
  useAngelStatus,
  useAngelTest,
  useDhanAutoSignIn,
  useDhanSignInNow,
  useDisconnectProvider,
  useLiveSummaryNow,
  useProviderBindings,
  useProviderUsage,
  useUpstoxOrderReadiness,
  useProviders,
  useSaveProviderCredentials,
  useTestProvider,
} from '../../lib/queries'
import type { Provider, ProviderTestResult } from '../../lib/types'
import { formatAge, formatDateTime } from '../../lib/format'
import { Advanced, Badge, EmptyState, InlineError, Loading, Panel } from '../../components/ui'
import { CAPABILITY_LABELS, kindLabel, signsInItself as signsInAutomatically } from '../../lib/providers'
import { usageView } from '../../lib/usage'
import { upstoxUsageRow } from '../../lib/liveReady'
import { settingsInWords } from '../../lib/plainWords'
import { disconnectQuestion } from '../../lib/liveTrading'
import { angelFailureHint, angelReadiness } from '../../lib/angel'
import { dhanAutoSignInView } from '../../lib/dhanSignIn'
import { UpstoxOrdersPanel, UpstoxPanel, UpstoxTestPanel } from './UpstoxPanel'

/**
 * Angel One keeps its credentials in .env, not in the console: a SmartAPI
 * session needs four values (API key, client code, trading PIN, TOTP secret)
 * and the two encrypted fields every connector shares hold two. Until that is
 * built the page says where the values live, and offers the one thing that
 * actually proves them — a sign-in followed by a real price.
 */
function AngelPanel() {
  const status = useAngelStatus()
  const test = useAngelTest()
  const readiness = angelReadiness(status.data)
  const result = test.data
  const hint = result && !result.ok ? angelFailureHint(result.message) : null

  return (
    <Panel title="Angel One session">
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
        <Badge tone={readiness.tone}>{readiness.label}</Badge>
        <span className="muted small">{readiness.detail}</span>
      </div>

      {status.data && (
        <div className="kv-grid" style={{ marginTop: 12 }}>
          <div>
            <span>Root URL</span>
            <span className="mono">{status.data.rootUrl}</span>
          </div>
          <div>
            <span>Client code</span>
            <span className="mono">{status.data.clientCode || '—'}</span>
          </div>
          <div>
            <span>Registered static IP</span>
            <span className="mono">{status.data.staticIp || 'not recorded'}</span>
          </div>
          {status.data.sessionStartedUtc && (
            <div>
              <span>Signed in</span>
              <span>{formatAge(status.data.sessionStartedUtc)}</span>
            </div>
          )}
          {status.data.missing.length > 0 && (
            <div>
              <span>Missing on the server</span>
              <span>{settingsInWords(status.data.missing)}</span>
            </div>
          )}
        </div>
      )}

      <p className="muted small" style={{ marginTop: 10 }}>
        {status.data?.note ??
          'The SmartAPI app answers only from the static IP it was registered with.'}{' '}
        The login details are kept on the server, not on this page.
      </p>
      <Advanced>
        Read from <code>.env</code> (ANGEL_*); a change there needs an API restart.
        {(status.data?.missing.length ?? 0) > 0 && <> Missing: <span className="mono">{status.data!.missing.join(', ')}</span>.</>}
      </Advanced>

      <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
        <button
          className="btn"
          onClick={() => test.mutate({ forceLogin: false })}
          disabled={test.isPending || status.data?.configured === false}
        >
          {test.isPending ? 'Testing…' : 'Test connection'}
        </button>
        <button
          className="btn btn--ghost"
          onClick={() => test.mutate({ forceLogin: true })}
          disabled={test.isPending || status.data?.configured === false}
        >
          Sign in again
        </button>
      </div>

      {result && (
        <div style={{ marginTop: 12 }}>
          <Badge tone={result.ok ? 'pos' : 'neg'}>{result.ok ? 'working' : result.step}</Badge>{' '}
          <span className={result.ok ? '' : 'muted'}>{result.message}</span>
          {hint && <div className="muted small" style={{ marginTop: 6 }}>{hint}</div>}
        </div>
      )}
      {test.isError && <InlineError error={test.error} />}
    </Panel>
  )
}

/**
 * Dhan's automatic sign-in: the desk takes the day's token with the account's
 * PIN and a TOTP code, so the morning no longer waits for Connect. The values
 * live in the server's .env (DHAN_PIN, DHAN_TOTP_SECRET), never in the console.
 */
function DhanAutoSignInPanel() {
  const status = useDhanAutoSignIn()
  const signIn = useDhanSignInNow()
  const view = dhanAutoSignInView(status.data)
  const result = signIn.data

  return (
    <Panel title="Automatic sign-in">
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
        <Badge tone={view.tone}>{view.label}</Badge>
        <span className="muted small">{view.detail}</span>
      </div>

      {status.data?.lastAttemptUtc && (
        <div className="kv-grid" style={{ marginTop: 12 }}>
          <div>
            <span>Last try</span>
            <span>
              {formatAge(status.data.lastAttemptUtc)} ({status.data.lastTrigger ?? 'automatic'})
            </span>
          </div>
          {status.data.lastExpiresUtc && (
            <div>
              <span>Token it took ends</span>
              <span>{formatDateTime(status.data.lastExpiresUtc)}</span>
            </div>
          )}
        </div>
      )}

      <p className="muted small" style={{ marginTop: 10 }}>
        It never replaces a token while one is working during the session: Dhan ends a renewed token at once,
        so a new one is taken only before the 08:45 start or when the old one has run out. A refused PIN is not
        retried by the machine, because repeated wrong PINs can lock the account. Refused codes are: one every
        five minutes after the first three, nine a day at most.
      </p>

      <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
        <button
          className="btn"
          onClick={() => signIn.mutate()}
          disabled={signIn.isPending || status.data?.configured === false}
          title={status.data?.configured === false ? "Dhan's PIN and TOTP secret are not saved on the server yet" : undefined}
        >
          {signIn.isPending ? 'Signing in…' : 'Sign in now'}
        </button>
      </div>

      {result && (
        <div className="alert alert--success" role="status" style={{ marginTop: 12 }}>
          {result.message}
        </div>
      )}
      {signIn.isError && <InlineError error={signIn.error} />}
    </Panel>
  )
}

/**
 * Each kind of data this connector could give, and whether the platform is
 * taking it right now. The same panel for every connector: the API reads rows
 * by their source key, so nothing here knows which vendor it is looking at.
 */
function UsagePanel({ provider }: { provider: Provider }) {
  const usage = useProviderUsage(provider.key)
  const view = usageView(usage)
  const isUpstox = provider.key === 'upstox'
  const readiness = useUpstoxOrderReadiness(isUpstox)
  const rows = isUpstox ? view.rows.map((row) => upstoxUsageRow(row, readiness.data)) : view.rows

  return (
    <Panel title={`What we take from ${provider.displayName}`}>
      {view.kind === 'failed' && <InlineError error={view.error} />}
      <div className="tablewrap">
        <table className="table">
          <thead>
            <tr>
              <th>Data</th>
              <th>Status</th>
              <th>Detail</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.id}>
                <td>{row.label}</td>
                <td>
                  {row.badge.tone === 'muted' ? (
                    <span className="muted">{row.badge.label}</span>
                  ) : (
                    <Badge tone={row.badge.tone}>{row.badge.label}</Badge>
                  )}
                </td>
                <td className="muted" style={{ whiteSpace: 'normal', minWidth: 160 }}>
                  {row.summary}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="small-note muted">
        {view.kind === 'ready' ? (
          <>
            {view.markets} · checked {formatAge(view.checkedUtc)}
            {view.stale ? ' — the latest refresh failed, so these are the last known answers' : ' · refreshes every 10 s'}
          </>
        ) : view.kind === 'checking' ? (
          'Checking what this connector is delivering…'
        ) : (
          'Could not check this connector. Nothing above is known to be on or off.'
        )}
      </p>
    </Panel>
  )
}

function CredentialsForm({ provider }: { provider: Provider }) {
  const saveCredentials = useSaveProviderCredentials()
  const [form, setForm] = useState({ clientId: '', secretKey: '', redirectUri: '' })

  // Pre-fill from whatever the server already knows; the secret is never
  // returned, so that field always starts empty.
  useEffect(() => {
    setForm((f) => ({
      clientId: f.clientId || provider.credentials.clientId,
      secretKey: f.secretKey,
      redirectUri: f.redirectUri || provider.credentials.redirectUri || provider.suggestedRedirectUri,
    }))
  }, [provider])

  // A redirect URL is where a hosted login sends the browser back. A connector
  // that signs in over REST has no browser leg, so asking for one would mean
  // storing an invented URL to satisfy a required field.
  const hasBrowserLogin = provider.auth === 'OAuthDaily'

  return (
    <Panel title="App credentials">
      <p className="muted" style={{ maxWidth: '78ch' }}>
        {hasBrowserLogin ? (
          <>
            Each installation uses its <b>own</b> {provider.displayName} app. Register the redirect URL{' '}
            <code>{provider.suggestedRedirectUri}</code> with the vendor, then save the app id and secret
            here — stored encrypted in this installation's database, never in the repository.
          </>
        ) : (
          <>
            {provider.displayName} signs in with the username and password it issued you, over its own
            API. There is no browser step and no redirect URL. Both are stored encrypted in this
            installation's database, never in the repository.
          </>
        )}
      </p>
      <p className="small-note muted">
        Current source:{' '}
        {provider.credentials.source === 'database' ? (
          <Badge tone="pos">saved by {provider.credentials.updatedBy ?? 'admin'}</Badge>
        ) : provider.credentials.source === 'config' ? (
          <Badge tone="accent">saved on the server</Badge>
        ) : (
          <Badge tone="warn">not configured</Badge>
        )}
        {provider.credentials.updatedUtc && <> · updated {formatAge(provider.credentials.updatedUtc)}</>}
      </p>
      {saveCredentials.isError && <InlineError error={saveCredentials.error} />}
      {saveCredentials.isSuccess && (
        <div className="alert alert--success" role="status">
          Credentials saved — you can connect now.
        </div>
      )}
      <form
        className="form-row"
        onSubmit={(e) => {
          e.preventDefault()
          saveCredentials.mutate(
            { providerKey: provider.key, ...form },
            { onSuccess: () => setForm((f) => ({ ...f, secretKey: '' })) },
          )
        }}
      >
        <div className="field">
          <label className="field__label" htmlFor="cd-client">
            {provider.credentials.clientIdLabel ?? (hasBrowserLogin ? 'App id (client id)' : 'Username')}
          </label>
          <input
            id="cd-client"
            className="field__input"
            required
            value={form.clientId}
            onChange={(e) => setForm({ ...form, clientId: e.target.value })}
          />
        </div>
        <div className="field">
          <label className="field__label" htmlFor="cd-secret">
            {provider.credentials.secretLabel ?? (hasBrowserLogin ? 'Secret key' : 'Password')}
          </label>
          <input
            id="cd-secret"
            className="field__input"
            type="password"
            required
            placeholder={provider.credentials.hasSecret ? 'saved — re-enter to change' : ''}
            value={form.secretKey}
            onChange={(e) => setForm({ ...form, secretKey: e.target.value })}
            autoComplete="new-password"
          />
        </div>
        {hasBrowserLogin && (
          <div className="field">
            <label className="field__label" htmlFor="cd-redirect">
              Redirect URL (register with the vendor)
            </label>
            <input
              id="cd-redirect"
              className="field__input"
              required
              value={form.redirectUri}
              onChange={(e) => setForm({ ...form, redirectUri: e.target.value })}
            />
          </div>
        )}
        <button className="btn btn--primary" disabled={saveCredentials.isPending}>
          {saveCredentials.isPending ? 'Saving…' : 'Save credentials'}
        </button>
      </form>
    </Panel>
  )
}

function SessionPanel({ provider }: { provider: Provider }) {
  const disconnect = useDisconnectProvider()
  const liveSummary = useLiveSummaryNow()
  const test = useTestProvider()
  const [connectError, setConnectError] = useState<unknown>(null)
  const [result, setResult] = useState<ProviderTestResult | null>(null)

  const connect = useMutation({
    mutationFn: () => api.get<{ authUrl: string }>(`/api/Providers/${provider.key}/auth-url`),
    onSuccess: ({ authUrl }) => {
      // Leave the SPA: vendor hosted login → API callback → back to this page.
      window.location.assign(authUrl)
    },
    onError: setConnectError,
  })

  const credentialsMissing = provider.credentials.source === 'none'
  const needsLogin = provider.auth !== 'None'
  // A username/password connector signs itself in whenever it needs a token.
  // It has no browser session to be "connected", so judging it by one showed
  // "Not connected" directly above a test that had just returned 130 bars.
  const signsInItself = signsInAutomatically(provider)
  // A daily-login connector can also run on a token set in the server's
  // configuration. Its session row then says "not connected" while its data
  // arrives, so the session line from the usage check decides what is shown.
  // Same query as the usage panel below: one request, not two.
  const usage = useProviderUsage(provider.key)
  const sessionUsage = usage.data?.items.find((item) => item.id === 'session')
  const runsWithoutSignIn =
    needsLogin && !signsInItself && !provider.session.isConnected && sessionUsage?.state === 'on'

  return (
    <Panel title="Session">
      {connectError != null && <InlineError error={connectError} />}
      {disconnect.isError && <InlineError error={disconnect.error} />}
      <div className="broker-state">
        <div>
          <div
            className={`killswitch__state ${
              !needsLogin ||
              (signsInItself && !credentialsMissing) ||
              (provider.session.isConnected && !provider.session.needsReconnect)
                ? 'pos'
                : 'warn'
            }`}
          >
            {!needsLogin
              ? 'Always available'
              : signsInItself
                ? credentialsMissing
                  ? 'Credentials needed'
                  : 'Signs in automatically'
                : provider.session.isConnected
                ? provider.session.needsReconnect
                  ? 'Token is from a previous day'
                  : 'Connected'
                : runsWithoutSignIn
                  ? 'Running without a sign-in'
                  : 'Not connected'}
          </div>
          <p className="muted">
            {!needsLogin ? (
              <>This connector needs no login — it reads what the platform already has.</>
            ) : signsInItself ? (
              credentialsMissing ? (
                <>Save the username and password above. Nothing else is needed — there is no browser step.</>
              ) : (
                <>
                  {provider.displayName} takes a fresh token with the saved username and password whenever it
                  needs one, so there is no daily login. <b>Test connection</b> proves it end to end.
                </>
              )
            ) : provider.session.isConnected ? (
              <>
                Token saved {formatAge(provider.session.connectedUtc)} (
                {formatDateTime(provider.session.connectedUtc)}).
                {provider.auth === 'OAuthDaily' &&
                  ' Tokens expire daily — reconnect each trading morning.'}
              </>
            ) : runsWithoutSignIn ? (
              <>
                Data is arriving on a token set in the server&apos;s configuration, not on a sign-in, and that
                token ends on its own. <b>Connect</b> gives a fresh token for the whole day.
              </>
            ) : (
              <>No usable token. Connect to authorise this platform against your account.</>
            )}
          </p>
        </div>
        <div className="broker-state__actions">
          {/* Every daily-login connector, broker or data-only: a data vendor with a
              browser sign-in had no way to sign in from here. */}
          {needsLogin && !signsInItself && (
            <button
              type="button"
              className="btn btn--primary"
              disabled={connect.isPending || credentialsMissing}
              title={credentialsMissing ? 'Save the app credentials above first' : undefined}
              onClick={() => {
                setConnectError(null)
                connect.mutate()
              }}
            >
              {connect.isPending
                ? 'Redirecting…'
                : provider.session.isConnected
                  ? `Reconnect ${provider.displayName}`
                  : `Connect ${provider.displayName}`}
            </button>
          )}
          <button
            type="button"
            className="btn btn--ghost"
            disabled={test.isPending}
            onClick={() => {
              setResult(null)
              test.mutate(provider.key, { onSuccess: setResult })
            }}
          >
            {test.isPending ? 'Testing…' : 'Test connection'}
          </button>
          {needsLogin && provider.session.isConnected && (
            <button
              type="button"
              className="btn btn--ghost"
              disabled={disconnect.isPending}
              onClick={() => {
                if (window.confirm(disconnectQuestion(provider, liveSummary))) disconnect.mutate(provider.key)
              }}
            >
              Disconnect…
            </button>
          )}
        </div>
      </div>
      {test.isError && <InlineError error={test.error} />}
      {result && (
        <div className={`alert ${result.ok ? 'alert--success' : 'alert--error'}`} role="status">
          <b>{result.probe}</b> — {result.message}{' '}
          <span className="muted">({result.elapsedMs} ms)</span>
        </div>
      )}
    </Panel>
  )
}

export function ConnectorDetailPage() {
  const { providerKey = '' } = useParams()
  const [searchParams, setSearchParams] = useSearchParams()
  const providers = useProviders()
  const bindings = useProviderBindings()

  const provider = providers.data?.find((p) => p.key === providerKey)

  const connected = searchParams.get('connected')
  const reason = searchParams.get('reason')

  if (providers.isLoading) return <Loading label="Loading connector…" />
  if (providers.isError) return <InlineError error={providers.error} />

  if (!provider) {
    return (
      <div className="page">
        <header className="page__header">
          <h1 className="page__title">Connector not found</h1>
        </header>
        <EmptyState>
          No connector is registered under <code>{providerKey}</code>.{' '}
          <Link to="/system/connectors">Back to connectors</Link>.
        </EmptyState>
      </div>
    )
  }

  const servingHere = (bindings.data ?? []).filter((b) => b.providerKeys.includes(provider.key))

  return (
    <div className="page">
      <header className="page__header">
        <h1 className="page__title">
          {provider.displayName} <span className="mono muted">{provider.key}</span>
        </h1>
        <p className="page__subtitle">
          {kindLabel(provider.kind)}
          {provider.auth === 'OAuthDaily' && ' · daily OAuth login'}
          {provider.auth === 'ApiKey' && ' · API key'}
        </p>
      </header>

      <p className="small-note">
        <Link to="/system/connectors">← All connectors</Link>
      </p>

      {connected === '1' && (
        <div className="alert alert--success" role="status">
          {provider.displayName} connected — the token is saved. You can start its feed now, on Data → Feeds.
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => setSearchParams({}, { replace: true })}
          >
            Dismiss
          </button>
        </div>
      )}
      {connected === '0' && (
        <div className="alert alert--error" role="alert">
          {provider.displayName} connection failed{reason ? `: ${reason}` : '.'}
          <button
            type="button"
            className="btn btn--ghost btn--sm"
            onClick={() => setSearchParams({}, { replace: true })}
          >
            Dismiss
          </button>
        </div>
      )}

      {!provider.isInstalled && (
        <Panel title="Adapter not installed">
          <p className="muted" style={{ maxWidth: '78ch' }}>
            {provider.plannedNote} There is nothing to configure until the adapter ships — a connector
            is code, not a configuration row.
          </p>
        </Panel>
      )}

      {provider.isInstalled && (
        <>
          <UsagePanel provider={provider} />

          <Panel title="What it can deliver">
            <div className="tablewrap">
              <table className="table">
                <thead>
                  <tr>
                    {CAPABILITY_LABELS.map((c) => (
                      <th key={c.key}>{c.label}</th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  <tr>
                    {CAPABILITY_LABELS.map((c) => (
                      <td key={c.key}>
                        {provider.capabilities[c.key] ? (
                          <Badge tone="pos">yes</Badge>
                        ) : (
                          <span className="muted">—</span>
                        )}
                      </td>
                    ))}
                  </tr>
                </tbody>
              </table>
            </div>
            <p className="small-note muted">
              Declared by the connector itself, so a strategy that needs open interest can be told
              before it runs instead of finding nulls at runtime.
            </p>
            <div className="kv-grid">
              {provider.capabilities.maxStreamSymbols != null && (
                <div>
                  <span>Stream limit</span>
                  <span>{provider.capabilities.maxStreamSymbols} symbols</span>
                </div>
              )}
              {provider.capabilities.historyMaxDaysPerCall != null && (
                <div>
                  <span>History window</span>
                  <span>{provider.capabilities.historyMaxDaysPerCall} days per call</span>
                </div>
              )}
              {provider.capabilities.segments.length > 0 && (
                <div>
                  <span>Segments</span>
                  <span>{provider.capabilities.segments.join(', ')}</span>
                </div>
              )}
              {provider.capabilities.resolutions.length > 0 && (
                <div>
                  <span>Resolutions</span>
                  <span className="mono">{provider.capabilities.resolutions.join(', ')}</span>
                </div>
              )}
            </div>
          </Panel>

          {provider.key === 'angel' ? (
            <AngelPanel />
          ) : (
            <>
              {provider.auth !== 'None' && <CredentialsForm provider={provider} />}

              <SessionPanel provider={provider} />
              {provider.key === 'dhan' && <DhanAutoSignInPanel />}
              {provider.key === 'upstox' && <UpstoxTestPanel />}
              {provider.key === 'upstox' && <UpstoxPanel provider={provider} />}
              {provider.key === 'upstox' && <UpstoxOrdersPanel provider={provider} />}
            </>
          )}

          <Panel title="What this connector is serving">
            {servingHere.length === 0 ? (
              <EmptyState>Nothing is routed to this connector right now.</EmptyState>
            ) : (
              <div className="tablewrap">
                <table className="table">
                  <thead>
                    <tr>
                      <th>Capability</th>
                      <th>Position in the chain</th>
                      <th>Source of this decision</th>
                    </tr>
                  </thead>
                  <tbody>
                    {servingHere.map((b) => (
                      <tr key={b.capability}>
                        <td>{b.capability}</td>
                        <td>
                          {b.providerKeys.indexOf(provider.key) === 0 ? (
                            <Badge tone="pos">primary</Badge>
                          ) : (
                            <Badge tone="neutral">
                              fallback #{b.providerKeys.indexOf(provider.key)}
                            </Badge>
                          )}
                        </td>
                        <td>
                          {b.isFallback ? (
                            <Badge tone="neutral">automatic</Badge>
                          ) : (
                            <Badge tone="accent">configured</Badge>
                          )}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </Panel>
        </>
      )}
    </div>
  )
}
