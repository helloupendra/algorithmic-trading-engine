/**
 * "Today in plain words": the chain's numbers as a few sentences at the top of
 * the Chain and Levels tabs, for a reader who does not yet know what to look
 * at. Each sentence links to the tab that shows it in detail. The sentences
 * are lib/chainPlainWords.ts; this only gathers the readings and lays them out.
 *
 * The walls, the straddle and the OI change are the chain answer already on
 * screen; the band and our ATM IV are read for the same day and minute, so in
 * replay the card says what was true then.
 */

import { Link, useSearchParams } from 'react-router-dom'
import { useChainVolatility, useStraddleBand } from '../../../lib/queries'
import { expectedMove } from '../../../lib/factors'
import { capturedExpiry, chainViewUrl, istDate } from '../../../lib/optionChain'
import type { OptionChain } from '../../../lib/types'
import { plainWords, plainWordsTitle } from '../../../lib/chainPlainWords'
import './chain-metrics.css'

export function PlainWordsCard({
  underlying,
  chain,
  asOfUtc,
}: {
  underlying: string
  chain: OptionChain | undefined
  asOfUtc?: string
}) {
  const [params] = useSearchParams()
  const header = chain?.header ?? null
  const expiry = chain ? capturedExpiry(chain.expiryDate) : null
  const captured = header?.snapshotCapturedUtc ?? null
  const todayIso = istDate(Date.now())
  const shownDay = asOfUtc ? istDate(Date.parse(asOfUtc)) : captured ? istDate(Date.parse(captured)) : todayIso
  const today = !asOfUtc && shownDay === todayIso

  const vol = useChainVolatility(underlying, expiry ?? undefined, asOfUtc)
  const band = useStraddleBand(underlying, shownDay)
  const volData = vol.data && vol.data.underlying === underlying ? vol.data : undefined
  const bandData = band.data && band.data.underlying === underlying && band.data.date === shownDay ? band.data : undefined

  if (!chain || !header) return null

  const first = volData?.day.find((m) => m.atmIv != null) ?? null
  const lines = plainWords({
    underlying,
    today,
    spot: header.spot?.lastPrice ?? chain.spotPrice ?? null,
    supportStrike: header.supportStrike,
    supportOi: header.supportOpenInterest,
    resistanceStrike: header.resistanceStrike,
    resistanceOi: header.resistanceOpenInterest,
    move: expectedMove(chain),
    expiryDate: expiry,
    band: band.isError ? undefined : bandData,
    iv: volData ? { now: volData.minute?.atmIv ?? null, open: first?.atmIv ?? null, openUtc: first?.minuteUtc ?? null } : undefined,
    callOiChange: header.totalCallOpenInterestChange,
    putOiChange: header.totalPutOpenInterestChange,
  })

  return (
    <section className="cm-plain" aria-label="The chain in plain words">
      <h2 className="cm-plain__title">{plainWordsTitle(today, shownDay, asOfUtc)}</h2>
      <ul className="cm-plain__list">
        {lines.map((line) => (
          <li key={line.view + line.text.slice(0, 24)}>
            {line.text}{' '}
            <Link className="cm-plain__more small" to={chainViewUrl(line.view, params)}>
              {LINK_LABEL[line.view] ?? 'Details'}
            </Link>
          </li>
        ))}
      </ul>
      <p className="cm-plain__note small muted">Readings of the chain, not advice: nothing here says to trade.</p>
    </section>
  )
}

const LINK_LABEL: Partial<Record<string, string>> = {
  levels: 'Levels',
  straddle: 'Straddle & IV',
  heatmap: 'OI heat-map',
  vol: 'Volatility',
}
