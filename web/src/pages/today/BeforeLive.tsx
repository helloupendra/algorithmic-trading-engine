/**
 * "Before you can trade live": the first thing on Today for the owner, four
 * lines that say whether a real order could go to Upstox now. It reads what
 * the desk already knows; the funds are a call to Upstox, so they are read
 * only when asked. It changes nothing.
 */

import { Link } from 'react-router-dom'
import { useLiveOverview, useMarketSession, useProviders, useUpstoxAccount, useUpstoxOrderReadiness } from '../../lib/queries'
import { beforeLive } from '../../lib/liveReady'
import type { ReadFunds } from '../../lib/liveReady'
import { Badge } from '../../components/ui'

export function BeforeLive() {
  const readiness = useUpstoxOrderReadiness()
  const providers = useProviders()
  const session = useMarketSession('NSE', 'FO')
  const overview = useLiveOverview()
  const account = useUpstoxAccount()

  // A failed refresh makes a state unknown again: this list must never be greener than the desk.
  const ready = readiness.isError ? undefined : readiness.data
  const read = account.data
  const funds: ReadFunds | undefined = account.isError
    ? { available: null, note: 'Upstox did not answer.' }
    : read === undefined
      ? undefined
      : read.ok
        ? { available: read.funds?.availableMargin ?? null, note: read.fundsNote }
        : { available: null, note: read.error }
  const rows = beforeLive({
    readiness: ready,
    tokenEndsUtc: providers.data?.find((p) => p.key === 'upstox')?.session.expiresUtc ?? null,
    session: session.data,
    funds,
    squareOffIst: overview.isError || !overview.data ? undefined : overview.data.rules.squareOffIst || null,
  })
  const done = rows.filter((r) => r.tone === 'pos').length

  return (
    <section className="tdy-ready" aria-label="Before you can trade live">
      <h2 className="tdy-ready__head">
        Before you can trade live <span className="faint">{done} of {rows.length} ready</span>
      </h2>
      <ul className="tdy-ready__list">
        {rows.map((r) => (
          <li key={r.key} className="tdy-ready__row">
            <span className="tdy-ready__label">{r.label}</span>
            <Badge tone={r.tone}>{r.state}</Badge>
            <span className="tdy-ready__detail">
              {r.detail}{' '}
              {r.key === 'token' && r.tone !== 'pos' && <Link to="/system/connectors/upstox">Upstox →</Link>}
              {r.key === 'funds' && (
                <button type="button" className="tdy-fold" onClick={() => account.mutate()} disabled={account.isPending || !ready?.signedIn}>
                  {account.isPending ? 'Reading…' : read ? 'Read again' : 'Read funds'}
                </button>
              )}
            </span>
          </li>
        ))}
      </ul>
    </section>
  )
}
