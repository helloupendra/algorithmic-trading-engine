import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { VIEW_ONLY_TIP, useViewOnly } from '../lib/auth'

/**
 * A link to a page whose only job is to change something (a new backtest, a new strategy). A view-only account
 * sees the same control switched off, with the reason as its tooltip, rather than a link to a page it is refused.
 */
export function WriteLink({ to, className, children }: { to: string; className?: string; children: ReactNode }) {
  const viewOnly = useViewOnly()
  if (viewOnly) {
    return (
      <button type="button" className={className} disabled title={VIEW_ONLY_TIP}>
        {children}
      </button>
    )
  }
  return (
    <Link className={className} to={to}>
      {children}
    </Link>
  )
}
