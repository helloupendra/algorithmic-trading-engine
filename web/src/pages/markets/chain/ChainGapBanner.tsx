/**
 * The line above every chain tab that says what the recording of the day on
 * screen is missing: the exact minutes with no capture, thin captures, a
 * recorder that has gone quiet in an open session, and which of those minutes
 * the views fill from Dhan's 1-minute option history instead.
 *
 * Nothing at all for a complete day, a holiday or a day not begun. Nothing
 * while it loads either: "not read yet" is not "complete", and is never shown
 * as either. A failed read says the coverage could not be read.
 */

import { useSearchParams } from 'react-router-dom'
import { useChainGaps, useOptionChainRecordedDays } from '../../../lib/queries'
import { bannerDay, gapBanner } from '../../../lib/chainMetrics'
import { replayDay } from '../../../lib/chainReplay'
import './chain-metrics.css'

/** Beyond this many windows the list folds away under its headline. */
const SHOWN_WINDOWS = 4

export function ChainGapBanner({ underlying }: { underlying: string }) {
  const [params] = useSearchParams()
  const recorded = useOptionChainRecordedDays(underlying)
  const newest = recorded.data?.underlying === underlying ? recorded.data.days[0] : undefined
  const day = bannerDay(replayDay(params.get('d')), newest, Date.now())
  const gaps = useChainGaps(underlying, day)
  const data = gaps.data && gaps.data.underlying === underlying && gaps.data.date === day ? gaps.data : undefined

  if (!data) {
    return gaps.isError ? (
      <p className="cm-gaps cm-gaps--error small" role="status">
        What the {underlying} recording of this day covers could not be read; the views below may be missing minutes.
      </p>
    ) : null
  }

  const banner = gapBanner(data)
  if (!banner) return null
  const folded = banner.windows.length > SHOWN_WINDOWS

  return (
    <div className={`cm-gaps cm-gaps--${banner.tone}`} role="status">
      <p className="cm-gaps__head">
        <span className="cm-gaps__dot" aria-hidden="true" />
        {banner.headline}
      </p>
      {banner.windows.length > 0 &&
        (folded ? (
          <details className="cm-gaps__more">
            <summary className="small">{banner.windows.length} stretches</summary>
            <WindowList items={banner.windows} />
          </details>
        ) : (
          <WindowList items={banner.windows} />
        ))}
      {banner.history.length > 0 && (
        <p className="cm-gaps__history small">
          Shown instead from Dhan&apos;s 1-minute option history, ATM±10 only (no whole-chain totals):{' '}
          <span className="mono">{banner.history.join(', ')}</span>.
        </p>
      )}
    </div>
  )
}

function WindowList({ items }: { items: string[] }) {
  return (
    <ul className="cm-gaps__list small mono">
      {items.map((w) => (
        <li key={w}>{w}</li>
      ))}
    </ul>
  )
}
