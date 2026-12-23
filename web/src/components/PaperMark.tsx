/**
 * Says of a page that its money is paper, and what is real beside it. Today,
 * the Desk, Positions and Risk show only paper fills; before this nothing on
 * them said so, and nothing said when a script also traded at Upstox.
 */

import { Link } from 'react-router-dom'
import { useAuth } from '../lib/auth'
import { formatInrSigned } from '../lib/format'
import { realMoney } from '../lib/liveTrading'
import type { LiveSummary } from '../lib/liveTrading'
import { useLiveSummary } from '../lib/queries'
import './paperMark.css'

export function PaperMark({ what }: { what: string }) {
  const { isAdmin, isViewer } = useAuth()
  const summary = useLiveSummary()
  return <PaperMarkLine what={what} summary={summary.isError ? undefined : summary.data} failed={summary.isError && !isViewer} isAdmin={isAdmin} />
}

/** `summary` undefined: not read (yet), or `failed`: then the line says that real money is not known, never that there is none. */
export function PaperMarkLine({ what, summary: known, failed, isAdmin }: { what: string; summary: LiveSummary | undefined; failed: boolean; isAdmin: boolean }) {
  const real = realMoney(known)
  const shadow = known?.routes.filter((r) => r.mode === 'Shadow').length ?? 0
  const where = isAdmin ? <Link to="/trade/live">Trade → Live</Link> : null

  return (
    <p className="papermark" role="note">
      <span className="papermark__chip">PAPER</span>
      <span>{what} are paper trades, not your broker account.</span>
      {real ? (
        <span className="papermark__real">
          <span className="papermark__chip papermark__chip--live">LIVE</span>
          {[
            real.scripts > 0 ? `${real.scripts} script${real.scripts === 1 ? '' : 's'} with real money` : null,
            `${real.open} open at Upstox`,
          ]
            .filter(Boolean)
            .join(', ')}
          {real.pnl != null && (
            <>
              , today <b className={real.pnl > 0 ? 'pos' : real.pnl < 0 ? 'neg' : undefined}>{formatInrSigned(real.pnl)}</b>
            </>
          )}
          {where && <>. See {where}</>}
        </span>
      ) : failed ? (
        <span className="warn">Whether a script also trades real money could not be read.</span>
      ) : known && shadow > 0 ? (
        <span>
          {shadow} script{shadow === 1 ? '' : 's'} in <span className="papermark__chip papermark__chip--shadow">SHADOW</span>: logged, nothing sent
          {where && <>. See {where}</>}
        </span>
      ) : null}
    </p>
  )
}
