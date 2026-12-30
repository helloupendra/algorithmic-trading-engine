/**
 * Markets → Option chain → Chain: one expiry of one underlying, read the way a
 * trader reads it: where the price is, what every strike costs, how much is
 * written on it and how that moved today. The page around it (OptionChainPage)
 * picks the underlying; this view picks the expiry, the columns and the replay
 * clock: any recorded day and a minute on it, carried in the URL with the OI
 * history tab (ReplayClock), so a link opens the chain of that minute.
 *
 * Two layers, and the page always says which it is showing. The Dhan recorder
 * captures the whole chain once a minute (with IV and greeks); the Dhan feed
 * streams a second-by-second quote for the index, its futures and the strikes
 * around the money. The API overlays every fresh quote on the newest capture,
 * so the ATM rows move with the market while the far strikes wait for the next
 * capture — and a leg carrying a live quote has a teal dot beside its LTP.
 *
 * The spot line is drawn between the two strikes the price lies between, the
 * in-the-money half of each side is shaded, and the ATM row is highlighted:
 * the page is meant to be readable at a glance before it is read number by
 * number.
 */

import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { PointerEvent, ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { useOptionChainPositions, useOptionChainRecordedExpiries, useOptionChainTrend, useOptionChainView, useRepricedChainPositions } from '../../../lib/queries'
import { useLivePrices } from '../../../lib/live'
import { answerAsOf } from '../../../lib/asOf'
import type { OptionChain, OptionChainHeader, OptionChainLeg, OptionChainPosition, OptionChainQuote, OptionChainStrike } from '../../../lib/types'
import { EmptyState, InlineError, Loading, Panel } from '../../../components/ui'
import { ExportCsvButton } from '../../../components/ExportCsvButton'
import {
  BUILD_UP,
  arrowPercent,
  capturedExpiry,
  chainCsv,
  chainCsvName,
  columnPeak,
  compactIndian,
  compactSigned,
  describeFreshness,
  expiryLabel,
  isCallItm,
  isPutItm,
  applyTicksToChain,
  istDate,
  pointsVsSpot,
  positionMarker,
  positionsBySymbol,
  istStamp,
  istTime,
  price,
  recordedCadence,
  sidePeak,
  signedPercent,
  sourceLabel,
  spotMarkerIndex,
  strikeWindow,
  tone,
  type WindowSize,
} from '../../../lib/optionChain'
import { replayGapNote, replayMoment } from '../../../lib/chainReplay'
import { OptionChainAnalysis } from './OptionChainAnalysis'
import { ReplayClockControl } from './ReplayClock'
import { useReplayClock } from './useReplayClock'
import { PlainWordsCard } from './PlainWordsCard'
import { formatInrSigned } from '../../../lib/format'
import { alertLink } from '../../../lib/levelAlerts'
import { strategyName } from '../../../lib/strategyNames'

// --- columns ----------------------------------------------------------------------

type ColumnKey = 'analysis' | 'oi' | 'oiChg' | 'volume' | 'iv' | 'delta' | 'gamma' | 'theta' | 'vega' | 'bid' | 'ask' | 'ltp'

interface Toggles {
  greeks: boolean
  bidAsk: boolean
  perLot: boolean
}

/** Call-side columns, outermost first; the put side is the mirror. */
function callColumns(t: Toggles): ColumnKey[] {
  return [
    'analysis',
    'oi',
    'oiChg',
    'volume',
    'iv',
    ...(t.greeks ? (['delta', 'gamma', 'theta', 'vega'] as const) : []),
    ...(t.bidAsk ? (['bid', 'ask'] as const) : []),
    'ltp',
  ]
}

function columnTitle(key: ColumnKey, t: Toggles, lotSize: number | null): { label: string; hint: string } {
  switch (key) {
    case 'analysis': return { label: 'Analysis', hint: 'Build-up: what price and OI did together today (legend below the chain)' }
    case 'oi': return { label: 'OI', hint: 'Open interest — contracts outstanding. Bar scaled to the largest OI on either side' }
    case 'oiChg': return { label: 'OI chg', hint: "Change in OI since the previous day's close, and as a percentage" }
    case 'volume': return { label: 'Volume', hint: 'Contracts traded today' }
    case 'iv': return { label: 'IV', hint: 'Implied volatility, % (from the per-minute capture)' }
    case 'delta': return { label: 'Δ', hint: 'Delta (per-minute capture)' }
    case 'gamma': return { label: 'Γ', hint: 'Gamma (per-minute capture)' }
    case 'theta': return { label: 'Θ', hint: 'Theta, per day (per-minute capture)' }
    case 'vega': return { label: 'V', hint: 'Vega (per-minute capture)' }
    case 'bid': return { label: t.perLot ? 'Bid/lot' : 'Bid', hint: t.perLot ? `Best bid × lot size ${lotSize}` : 'Best bid' }
    case 'ask': return { label: t.perLot ? 'Ask/lot' : 'Ask', hint: t.perLot ? `Best ask × lot size ${lotSize}` : 'Best ask' }
    case 'ltp': return {
      label: t.perLot ? '₹/lot' : 'LTP',
      hint: t.perLot ? `Premium for one lot: LTP × ${lotSize}. Change % is the day's move` : "Last traded price and the day's change %",
    }
  }
}

interface Peaks {
  oi: number
  oiChange: number
  volume: number
  callOi: number
  putOi: number
  callVolume: number
  putVolume: number
}

function Bar({ value, peak, side }: { value: number | null | undefined; peak: number; side: 'call' | 'put' }) {
  const share = peak > 0 && value != null ? Math.min(1, Math.abs(value) / peak) : 0
  if (share === 0) return null
  return (
    <span
      className={`oc-bar oc-bar--${side === 'call' ? 'right' : 'left'} oc-bar--${side} ${value != null && value < 0 ? 'oc-bar--negative' : ''}`}
      style={{ width: `${(share * 100).toFixed(1)}%` }}
      aria-hidden="true"
    />
  )
}

function premium(value: number | null | undefined, t: Toggles, lotSize: number | null): string {
  if (value == null) return '—'
  if (t.perLot && lotSize) return `₹${Math.round(value * lotSize).toLocaleString('en-IN')}`
  return price(value)
}

function LegCell({
  column,
  leg,
  side,
  itm,
  peaks,
  toggles,
  lotSize,
  held,
}: {
  column: ColumnKey
  leg: OptionChainLeg | null
  side: 'call' | 'put'
  itm: boolean
  peaks: Peaks
  toggles: Toggles
  lotSize: number | null
  held?: OptionChainPosition[]
}) {
  const align = side === 'call' ? 'oc-cell--right' : 'oc-cell--left'
  const base = `oc-cell ${align} ${itm ? 'oc-itm' : ''}`

  if (!leg) return <td className={base}><span className="faint">—</span></td>

  switch (column) {
    case 'analysis': {
      const b = BUILD_UP[leg.buildUp]
      return <td className={`${base} oc-analysis ${b?.className ?? ''}`}>{b?.label ?? ''}</td>
    }
    case 'oi': {
      const heaviest = leg.openInterest != null && leg.openInterest > 0
        && leg.openInterest === (side === 'call' ? peaks.callOi : peaks.putOi)
      return (
        <td className={`${base} ${heaviest ? 'oc-peak' : ''}`} title={heaviest ? `Heaviest ${side} OI in the chain` : undefined}>
          <Bar value={leg.openInterest} peak={peaks.oi} side={side} />
          <span className="oc-value">{compactIndian(leg.openInterest)}</span>
        </td>
      )
    }
    case 'oiChg':
      return (
        <td className={base}>
          <span className={`oc-value ${tone(leg.openInterestChange)}`}>{compactSigned(leg.openInterestChange)}</span>
          {leg.openInterestChangePercent != null && (
            <span className={`oc-sub ${tone(leg.openInterestChangePercent)}`}>
              ({Math.abs(leg.openInterestChangePercent) >= 1000
                ? `${leg.openInterestChangePercent > 0 ? '>+' : '<−'}999%`
                : signedPercent(leg.openInterestChangePercent, 1)})
            </span>
          )}
        </td>
      )
    case 'volume': {
      const heaviest = leg.volume != null && leg.volume > 0
        && leg.volume === (side === 'call' ? peaks.callVolume : peaks.putVolume)
      return (
        <td className={`${base} ${heaviest ? 'oc-peak' : ''}`} title={heaviest ? `Most traded ${side} in the chain` : undefined}>
          <Bar value={leg.volume} peak={peaks.volume} side={side} />
          <span className="oc-value">{compactIndian(leg.volume)}</span>
        </td>
      )
    }
    case 'iv':
      return <td className={`${base} muted`}>{leg.impliedVolatility != null && leg.impliedVolatility > 0 ? leg.impliedVolatility.toFixed(1) : '—'}</td>
    case 'delta':
      return <td className={`${base} muted`}>{leg.delta != null ? leg.delta.toFixed(2) : '—'}</td>
    case 'gamma':
      return <td className={`${base} muted`}>{leg.gamma != null ? leg.gamma.toFixed(4) : '—'}</td>
    case 'theta':
      return <td className={`${base} muted`}>{leg.theta != null ? leg.theta.toFixed(1) : '—'}</td>
    case 'vega':
      return <td className={`${base} muted`}>{leg.vega != null ? leg.vega.toFixed(1) : '—'}</td>
    case 'bid':
      return <td className={`${base} muted`}>{premium(leg.bidPrice, toggles, lotSize)}</td>
    case 'ask':
      return <td className={`${base} muted`}>{premium(leg.askPrice, toggles, lotSize)}</td>
    case 'ltp': {
      const dot = leg.isLive ? <span className="oc-live-dot" title={`Live quote, ${istTime(leg.quoteUpdatedUtc, true)} IST`} /> : null
      const change = leg.priceChangePercent != null
        ? <span className={`oc-sub ${tone(leg.priceChangePercent)}`}>({signedPercent(leg.priceChangePercent, 1)})</span>
        : null
      const marker = positionMarker(held)
      const badge = marker ? (
        <span className={`oc-pos oc-pos--${marker.tone}`} title={heldTitle(held ?? [])}>
          {marker.label}
        </span>
      ) : null
      return (
        <td className={`${base} oc-ltp`}>
          {side === 'put' && badge}
          {side === 'put' && dot}
          {side === 'call' && change}
          <span className="oc-value"> {premium(leg.lastTradedPrice, toggles, lotSize)} </span>
          {side === 'put' && change}
          {side === 'call' && dot}
          {side === 'call' && badge}
        </td>
      )
    }
  }
}

/** One line per held position, for the marker's tooltip. */
function heldTitle(positions: OptionChainPosition[]): string {
  return positions
    .map((p) => {
      const side = p.direction.toUpperCase() === 'SHORT' ? 'Sold' : 'Bought'
      const pnl = p.unrealizedPnl != null ? ` · P&L ${formatInrSigned(p.unrealizedPnl)}` : ''
      return `${side} ${p.quantity} lot${p.quantity === 1 ? '' : 's'} @ ${price(p.averagePrice)} — ${p.isManual ? 'Manual' : strategyName(p.strategyName)} (run #${p.runId})${pnl}`
    })
    .join('\n')
}

// --- positions --------------------------------------------------------------------

/**
 * What is held on this underlying right now: every open leg of a running
 * strategy and every manual trade, marked at the live price. The same legs carry
 * a B/S marker in the chain below, so a position can be read against its strike.
 *
 * Each leg's LTP and P&L move with its pushed price between answers
 * (liveMarks.chainPositionsWithTicks), and the total with them: it is the
 * sum of the rows shown.
 *
 * Nothing held draws nothing: an empty box pushed the chain a panel's height
 * down, off the first screen of a laptop, to say so. The legend under the
 * chain says what a B / S marker is.
 */
function PositionsPanel({
  underlying,
  positions: answered,
  answeredAtMs,
  runLink,
}: {
  underlying: string
  positions: OptionChainPosition[]
  /** When the positions were asked for (lib/asOf.ts). */
  answeredAtMs: number
  runLink: (runId: number) => string
}) {
  const positions = useRepricedChainPositions(answered, answeredAtMs)
  if (positions.length === 0) return null
  const total = positions.reduce((sum, p) => sum + (p.unrealizedPnl ?? 0), 0)
  return (
    <Panel
      title={`Positions on ${underlying}`}
      actions={<span className={`oc-pos-total ${tone(total)}`}>Open P&amp;L {formatInrSigned(total)}</span>}
    >
      <div className="tablewrap">
        <table className="table oc-pos-table">
          <thead>
            <tr>
              <th>Book</th>
              <th>Contract</th>
              <th>Side</th>
              <th className="r">Lots</th>
              <th className="r">Avg</th>
              <th className="r">LTP</th>
              <th className="r">P&amp;L</th>
              <th className="r">SL / Target</th>
            </tr>
          </thead>
          <tbody>
            {positions.map((p) => {
              const short = p.direction.toUpperCase() === 'SHORT'
              const contract = p.strikePrice != null
                ? `${p.strikePrice.toLocaleString('en-IN')} ${p.instrumentType}`
                : p.instrumentType
              return (
                <tr key={`${p.runId}-${p.symbol}-${p.groupId}`}>
                  <td>
                    <Link to={runLink(p.runId)}>{p.isManual ? 'Manual' : strategyName(p.strategyName)}</Link>
                    <span className="faint"> #{p.runId}{p.userName ? ` · ${p.userName}` : ''}</span>
                  </td>
                  <td title={p.symbol}>
                    {contract}
                    {p.expiryDate ? <span className="faint"> · {expiryLabel(p.expiryDate, p.expiryDate).split(' (')[0]}</span> : null}
                  </td>
                  <td>
                    <span className={`oc-pos oc-pos--${short ? 'short' : 'long'}`}>{short ? 'SELL' : 'BUY'}</span>
                  </td>
                  <td className="r">
                    {p.quantity}
                    <span className="faint"> ×{p.lotSize}</span>
                  </td>
                  <td className="r">{price(p.averagePrice)}</td>
                  <td className="r">{price(p.markPrice)}</td>
                  <td className={`r ${tone(p.unrealizedPnl)}`}>{p.unrealizedPnl != null ? formatInrSigned(p.unrealizedPnl) : '—'}</td>
                  <td className="r muted">
                    {p.stopLossPrice != null ? price(p.stopLossPrice) : '—'} / {p.targetPrice != null ? price(p.targetPrice) : '—'}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>
    </Panel>
  )
}

// --- the chain ------------------------------------------------------------------

function ChainTable({
  chain,
  header,
  toggles,
  windowSize,
  scrollKey,
  positions,
}: {
  chain: OptionChain
  header: OptionChainHeader
  toggles: Toggles
  windowSize: WindowSize
  scrollKey: string
  positions: OptionChainPosition[]
}) {
  const held = useMemo(() => positionsBySymbol(positions), [positions])
  const wrapRef = useRef<HTMLDivElement>(null)
  const scrolledFor = useRef<string | null>(null)
  const spot = header.spot?.lastPrice ?? (chain.spotPrice > 0 ? chain.spotPrice : null)
  const lotSize = header.lotSize

  const strikes = chain.strikes
  const { start, end } = useMemo(
    () => strikeWindow(strikes.map((s) => s.strikePrice), chain.atTheMoneyStrike, windowSize),
    [strikes, chain.atTheMoneyStrike, windowSize],
  )
  const shown = strikes.slice(start, end)
  const markerAt = spotMarkerIndex(shown.map((s) => s.strikePrice), spot)

  const peaks = useMemo<Peaks>(
    () => ({
      oi: columnPeak(strikes, 'openInterest'),
      oiChange: columnPeak(strikes, 'openInterestChange'),
      volume: columnPeak(strikes, 'volume'),
      callOi: sidePeak(strikes, 'call', 'openInterest'),
      putOi: sidePeak(strikes, 'put', 'openInterest'),
      callVolume: sidePeak(strikes, 'call', 'volume'),
      putVolume: sidePeak(strikes, 'put', 'volume'),
    }),
    [strikes],
  )

  const calls = callColumns(toggles)
  // The mirror image, except that bid stays before ask on both sides.
  const puts = [...calls].reverse().map((c) => (c === 'bid' ? 'ask' : c === 'ask' ? 'bid' : c))
  const width = calls.length * 2 + 1

  // Bring the ATM row (and the strike column, on a narrow screen) into view
  // once per underlying, expiry and window — never on a poll, which would
  // yank the table away from wherever the reader scrolled to.
  useLayoutEffect(() => {
    const wrap = wrapRef.current
    if (!wrap || scrolledFor.current === scrollKey || shown.length === 0) return
    const row = wrap.querySelector<HTMLElement>('tr[data-atm="true"]') ?? wrap.querySelector<HTMLElement>('tr.oc-spot-row')
    const strikeCell = wrap.querySelector<HTMLElement>('td.oc-strike')
    const box = wrap.getBoundingClientRect()
    if (row) {
      const r = row.getBoundingClientRect()
      wrap.scrollTop += r.top - box.top - (wrap.clientHeight - r.height) / 2
    }
    if (strikeCell && wrap.scrollWidth > wrap.clientWidth) {
      const c = strikeCell.getBoundingClientRect()
      wrap.scrollLeft += c.left - box.left - (wrap.clientWidth - c.width) / 2
    }
    scrolledFor.current = scrollKey
  })

  const spotRow = (
    <tr key="spot" className="oc-spot-row" aria-label="Spot price">
      <td colSpan={calls.length} />
      <td className="oc-spot-cell">
        <span className={`oc-spot-pill ${header.spot?.isLive ? '' : 'oc-spot-pill--static'}`}>
          {chain.underlying} {price(spot)} <span className="oc-spot-chg">{arrowPercent(header.spot?.changePercent)}</span>
        </span>
      </td>
      <td colSpan={puts.length} />
    </tr>
  )

  const rows: ReactNode[] = []
  shown.forEach((strike: OptionChainStrike, i) => {
    if (markerAt === i) rows.push(spotRow)
    const callItm = isCallItm(strike.strikePrice, spot)
    const putItm = isPutItm(strike.strikePrice, spot)
    rows.push(
      <tr
        key={strike.strikePrice}
        className={`oc-row ${strike.isAtTheMoney ? 'oc-row--atm' : ''} ${
          (strike.call && held.has(strike.call.symbol)) || (strike.put && held.has(strike.put.symbol)) ? 'oc-row--held' : ''
        }`}
        data-atm={strike.isAtTheMoney ? 'true' : undefined}
      >
        {calls.map((c) => (
          <LegCell key={`c-${c}`} column={c} leg={strike.call} side="call" itm={callItm} peaks={peaks} toggles={toggles} lotSize={lotSize} held={strike.call ? held.get(strike.call.symbol) : undefined} />
        ))}
        <td className="oc-strike" title={strike.isAtTheMoney ? 'At the money' : undefined}>
          <b>{strike.strikePrice.toLocaleString('en-IN')}</b>
          <span className="oc-pcr" title="Put-call ratio at this strike">
            {strike.putCallRatio != null ? `PCR ${strike.putCallRatio.toFixed(2)}` : ' '}
          </span>
        </td>
        {puts.map((c) => (
          <LegCell key={`p-${c}`} column={c} leg={strike.put} side="put" itm={putItm} peaks={peaks} toggles={toggles} lotSize={lotSize} held={strike.put ? held.get(strike.put.symbol) : undefined} />
        ))}
      </tr>,
    )
  })
  if (markerAt === shown.length) rows.push(spotRow)

  return (
    <div className="tablewrap oc-wrap" ref={wrapRef}>
      <table className="table oc-table">
        <thead>
          <tr>
            <th colSpan={calls.length} className="oc-side oc-side--call">Calls</th>
            <th className="oc-strike-head">{header.daysToExpiry != null ? `${header.daysToExpiry}d to expiry` : ''}</th>
            <th colSpan={puts.length} className="oc-side oc-side--put">Puts</th>
          </tr>
          <tr>
            {calls.map((c) => {
              const t = columnTitle(c, toggles, lotSize)
              return <th key={`hc-${c}`} className={c === 'analysis' ? '' : 'r'} title={t.hint}>{t.label}</th>
            })}
            <th className="oc-strike-head" title="Strike price, and the put-call ratio of OI at it">Strike</th>
            {puts.map((c) => {
              const t = columnTitle(c, toggles, lotSize)
              return <th key={`hp-${c}`} className={c === 'analysis' ? 'r' : ''} title={t.hint}>{t.label}</th>
            })}
          </tr>
        </thead>
        <tbody>
          {rows.length > 0 ? rows : (
            <tr><td colSpan={width} className="empty">No strikes in this capture.</td></tr>
          )}
        </tbody>
      </table>
    </div>
  )
}

// --- header strip -----------------------------------------------------------------

function Change({ quote }: { quote: OptionChainQuote | null }) {
  if (!quote || quote.change == null) return null
  return (
    <span
      className={`oc-chg ${tone(quote.change)}`}
      title={`vs previous close ${price(quote.previousClose)} (${quote.previousCloseBasis === 'feed' ? "the feed's previous close" : "Dhan's close field"})`}
    >
      {quote.change > 0 ? '+' : quote.change < 0 ? '−' : ''}{price(Math.abs(quote.change))} ({signedPercent(quote.changePercent)})
    </span>
  )
}

/** "live", "last 15:29", or with the day when it is not today's: "last 11 Sep 05:40". */
function quoteAge(quote: OptionChainQuote | null, serverUtc: string): string {
  if (!quote) return ''
  if (quote.isLive) return 'live'
  const sameDay = quote.asOfUtc != null && istDate(Date.parse(quote.asOfUtc)) === istDate(Date.parse(serverUtc))
  const when = sameDay ? istTime(quote.asOfUtc) : istStamp(quote.asOfUtc)
  if (quote.basis === 'snapshot') return `capture ${when}`
  if (quote.basis === 'bar') return `1-min bar to ${when}`
  return `last ${when}`
}

/**
 * A line cut short by its cell (an ellipsis) carries its whole text as a
 * tooltip, set on the way in so it always matches the width the cell has now.
 * A line that fits gets none, so the cell's own explanation shows instead.
 */
function titleWhenCut(e: PointerEvent<HTMLElement>) {
  const el = e.currentTarget
  // Strictly wider: a line over by less than a pixel still ends in an ellipsis.
  if (el.scrollWidth > el.clientWidth) el.title = el.textContent ?? ''
  else el.removeAttribute('title')
}

/** Where each reading sits in the strip's grid (grid-area names in styles.css). */
type HeadArea = 'spot' | 'fut' | 'vix' | 'pcr' | 'pain' | 'atm' | 'sr' | 'oi' | 'lot'

function HeadItem({ area, label, children, sub, title }: { area: HeadArea; label: ReactNode; children: ReactNode; sub?: ReactNode; title?: string }) {
  return (
    <div className={`oc-head-item oc-head-item--${area}`} title={title}>
      <span className="oc-head-label" onPointerEnter={titleWhenCut}>{label}</span>
      <span className="oc-head-value">{children}</span>
      {sub != null && <span className="oc-head-sub" onPointerEnter={titleWhenCut}>{sub}</span>}
    </div>
  )
}

/**
 * The chain's readings in one strip. Its layout is chosen by the strip's own
 * width in styles.css: one row on a desk screen, two rows (where the price is,
 * over what the chain says) on a laptop, four short rows on a phone. Every
 * arrangement is filled edge to edge, so no reading is left alone on a row.
 */
function HeaderStrip({ chain, header }: { chain: OptionChain; header: OptionChainHeader }) {
  const spot = header.spot
  const future = header.future
  const vix = header.vix
  const symbol = spot?.symbol ? spot.symbol.split(':')[1] ?? spot.symbol : chain.underlying
  const spotPrice = spot?.lastPrice ?? (chain.spotPrice > 0 ? chain.spotPrice : null)
  const painVsSpot = pointsVsSpot(header.maxPainStrike, spotPrice)

  return (
    <div className="oc-header">
      <div className={`oc-head-grid ${header.spotIsFuture ? 'oc-head-grid--no-future' : ''}`}>
        <HeadItem
          area="spot"
          label={<>{symbol} · {header.exchange}{header.spotIsFuture ? ' · nearest future' : ''}</>}
          sub={header.spotIsFuture && spot?.basis === 'snapshot'
            ? <span className="warn">chain-reported price, not the future's own quote</span>
            : <>{quoteAge(spot, header.serverUtc)}{spot?.sourceKey ? ` · ${sourceLabel(spot.sourceKey)}` : ''}{spot && spot.change == null ? ' · previous close not known' : ''}</>}
          title={header.spotIsFuture ? 'MCX has no spot: the chain is read against the future its options are written on.' : undefined}
        >
          <span className={spot?.isLive ? '' : 'oc-dim'}>{price(spot?.lastPrice)}</span> <Change quote={spot} />
        </HeadItem>

        {!header.spotIsFuture && (
          <HeadItem
            area="fut"
            label={<>Future{future?.expiryDate ? ` · ${future.expiryDate.slice(8, 10)} ${new Date(`${future.expiryDate}T00:00:00Z`).toLocaleString('en-IN', { month: 'short', timeZone: 'UTC' })}` : ''}</>}
            sub={future?.premiumOverSpot != null
              ? <>prem {future.premiumOverSpot >= 0 ? '+' : '−'}{price(Math.abs(future.premiumOverSpot))} ({signedPercent(future.premiumPercent)}) · {quoteAge(future, header.serverUtc)}</>
              : future ? quoteAge(future, header.serverUtc) : header.mode === 'replay' ? 'not in replay' : 'no quote'}
          >
            <span className={future?.isLive ? '' : 'oc-dim'}>{price(future?.lastPrice)}</span> <Change quote={future} />
          </HeadItem>
        )}

        <HeadItem
          area="vix"
          label="India VIX"
          sub={vix ? quoteAge(vix, header.serverUtc) : header.mode === 'replay' ? 'not in replay' : 'not streamed'}
          title={vix ? undefined : 'No quote for NSE:INDIAVIX-INDEX. Add it to the live watchlist and the Dhan feed will stream it.'}
        >
          <span className={vix?.isLive ? '' : 'oc-dim'}>{price(vix?.lastPrice)}</span> <Change quote={vix} />
        </HeadItem>

        <HeadItem area="pcr" label="PCR" sub={<>of OI chg {header.putCallRatioOfChange != null ? header.putCallRatioOfChange.toFixed(2) : '—'}</>}
          title="Total put OI over total call OI. The second figure is the same ratio on today's OI change, given only when both sides added contracts.">
          {header.putCallRatio != null ? header.putCallRatio.toFixed(2) : '—'}
        </HeadItem>

        {/* The one reading that had no second line, so its cell read as empty: it now says how far it is from the spot. */}
        <HeadItem area="pain" label="Max pain" sub={painVsSpot ?? undefined}
          title="The expiry price at which option buyers, in total, would be paid the least. The second line is how far it is from the spot, in points.">
          {header.maxPainStrike != null ? header.maxPainStrike.toLocaleString('en-IN') : '—'}
        </HeadItem>

        <HeadItem area="atm" label="ATM" sub={<>IV {header.atTheMoneyIv != null ? `${header.atTheMoneyIv.toFixed(1)}%` : '—'}</>}
          title="The strike nearest the spot, and the mean implied volatility of its call and put.">
          {header.atTheMoneyStrike != null ? header.atTheMoneyStrike.toLocaleString('en-IN') : '—'}
        </HeadItem>

        <HeadItem area="sr" label="Support · Resistance"
          sub={<>PE {compactIndian(header.supportOpenInterest)} · CE {compactIndian(header.resistanceOpenInterest)}</>}
          title="Support: the strike with the most put OI. Resistance: the strike with the most call OI.">
          <span className="pos">{header.supportStrike != null ? header.supportStrike.toLocaleString('en-IN') : '—'}</span>
          {' · '}
          <span className="neg">{header.resistanceStrike != null ? header.resistanceStrike.toLocaleString('en-IN') : '—'}</span>
        </HeadItem>

        <HeadItem area="oi" label="Total OI · CE vs PE"
          sub={<>chg <span className={tone(header.totalCallOpenInterestChange)}>{compactSigned(header.totalCallOpenInterestChange)}</span> vs <span className={tone(header.totalPutOpenInterestChange)}>{compactSigned(header.totalPutOpenInterestChange)}</span></>}>
          <span className="neg">{compactIndian(header.totalCallOpenInterest)}</span>
          <span className="faint"> vs </span>
          <span className="pos">{compactIndian(header.totalPutOpenInterest)}</span>
        </HeadItem>

        {/* A fact about the contract rather than a reading of the market: the narrow, quiet cell at the end. */}
        <HeadItem area="lot" label="Lot" sub={header.lotSizeSource === 'configured' ? 'from config' : header.lotSizeSource === 'master' ? 'from master' : undefined}>
          {header.lotSize ?? '—'}
        </HeadItem>
      </div>
    </div>
  )
}

// --- freshness ------------------------------------------------------------------

function useNow(intervalMs: number): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), intervalMs)
    return () => clearInterval(id)
  }, [intervalMs])
  return now
}

function FreshnessLine({ header, receivedAt, fetchFailed }: { header: OptionChainHeader; receivedAt: number; fetchFailed: boolean }) {
  const now = useNow(1000)
  const serverNow = Date.parse(header.serverUtc) + (now - receivedAt)
  const f = describeFreshness(header, serverNow)
  return (
    <p className={`oc-fresh oc-fresh--${f.tone}`} role="status">
      <span className="oc-fresh__dot" aria-hidden="true" />
      <span>{f.text}</span>
      {fetchFailed && <span className="warn"> · refresh failed, showing the last answer</span>}
    </p>
  )
}

// --- controls -------------------------------------------------------------------

function Toggle({ on, onChange, children, disabled, title }: { on: boolean; onChange: (v: boolean) => void; children: ReactNode; disabled?: boolean; title?: string }) {
  return (
    <button type="button" className="oc-toggle" aria-pressed={on} disabled={disabled} title={title} onClick={() => onChange(!on)}>
      <span className="oc-toggle__box" aria-hidden="true" />
      {children}
    </button>
  )
}

function BuildUpLegend() {
  return (
    <div className="oc-legend">
      {Object.values(BUILD_UP).map((b) => (
        <span key={b.label}>
          <b className={b.className}>{b.label}</b> <span className="muted">{b.meaning}</span>
        </span>
      ))}
      <span className="faint">
        Shaded: in the money. Teal dot: LTP from a live quote. Bold bar: heaviest OI or volume on that side. B / S: lots bought or sold on that leg by a strategy or a manual trade.
      </span>
    </div>
  )
}

// --- page -----------------------------------------------------------------------

/**
 * The contracts a reader can see: both legs of every strike in the window the
 * table shows (the same slice ChainTable draws), and the header's spot,
 * future and VIX. What the page asks the hub to push.
 */
function chainSymbols(chain: OptionChain, windowSize: WindowSize): string[] {
  const strikes = chain.strikes
  const { start, end } = strikeWindow(strikes.map((s) => s.strikePrice), chain.atTheMoneyStrike, windowSize)
  const symbols: string[] = []
  for (const strike of strikes.slice(start, end)) {
    if (strike.call) symbols.push(strike.call.symbol)
    if (strike.put) symbols.push(strike.put.symbol)
  }
  const h = chain.header
  for (const quote of [h?.spot, h?.future, h?.vix]) if (quote?.symbol) symbols.push(quote.symbol)
  return symbols
}

/**
 * The same chain for an admin and for a trader: the API scopes the positions
 * to whoever is asking, and a run's page is one URL for both.
 */
const runLink = (runId: number) => `/trade/runs/${runId}`

export function ChainView({ underlying }: { underlying: string }) {
  const [params, setParams] = useSearchParams()
  const expiry = params.get('expiry') ?? undefined
  const [windowSize, setWindowSize] = useState<WindowSize>(20)
  const [toggles, setToggles] = useState<Toggles>({ greeks: false, bidAsk: false, perLot: false })
  // The day the live chain was last seen on, for this underlying: the newest
  // session even in the minutes before the recorded days list it.
  const [liveSeen, setLiveSeen] = useState<{ underlying: string; day: string } | null>(null)
  const replay = useReplayClock(underlying, liveSeen?.underlying === underlying ? liveSeen.day : null)
  const asOfUtc = replay.asOfUtc

  // The expiries recorded on the day shown: the nearest every minute, a few later ones every five.
  const recorded = useOptionChainRecordedExpiries(underlying, replay.sessionDay ?? undefined)
  const recordedData = recorded.data && recorded.data.underlying === underlying ? recorded.data : undefined
  const view = useOptionChainView(underlying, expiry, asOfUtc)
  // keepPreviousData must never show one underlying's chain under another's tab.
  const data = view.data && view.data.underlying === underlying ? view.data : undefined

  // Prices between polls. The hub pushes the contracts on screen (the strikes
  // in the window, the spot, the future and VIX), at most four times a
  // second, and each push is laid over the chain in the cache, so an LTP
  // moves within a fraction of a second of reaching the platform instead of
  // waiting up to three seconds for the next poll. A replay is left alone.
  const liveSymbols = useMemo(() => (data && !asOfUtc ? chainSymbols(data, windowSize) : []), [data, asOfUtc, windowSize])
  const prices = useLivePrices(liveSymbols)
  const queryClient = useQueryClient()
  // The chain last written here, and the newest push already laid over it. A
  // chain the cache holds that is not this one is a fresh poll, which carries
  // every push received before it was asked for (lib/asOf.ts); the ones that
  // came while it was in flight are laid over it as it lands, which is why the
  // chain is in the effect's dependencies and not only the prices.
  const overlaid = useRef<{ chain: OptionChain | null; upToMs: number }>({ chain: null, upToMs: 0 })
  useEffect(() => {
    if (asOfUtc || prices.size === 0) return
    const key = ['optionChainView', underlying, expiry ?? null, null]
    const state = queryClient.getQueryState<OptionChain>(key)
    const chain = state?.data
    const serverUtc = chain?.header?.serverUtc
    if (!chain || !serverUtc) return
    const since = overlaid.current.chain === chain ? overlaid.current.upToMs : answerAsOf(state)
    const fresh = [...prices.values()].filter((t) => t.receivedAtMs > since)
    if (fresh.length === 0) return
    // The server's clock now: its stamp on the data plus the time since it arrived.
    const nowIso = new Date(Date.parse(serverUtc) + (Date.now() - state.dataUpdatedAt)).toISOString()
    const next = applyTicksToChain(chain, fresh, nowIso)
    overlaid.current = { chain: next, upToMs: Math.max(...fresh.map((t) => t.receivedAtMs)) }
    if (next !== chain) queryClient.setQueryData(key, next)
  }, [prices, data, queryClient, underlying, expiry, asOfUtc])
  const header = data?.header ?? null
  // An empty chain (nothing captured) names .NET's default date as its expiry; it is none.
  const chainExpiry = capturedExpiry(data?.expiryDate)
  const trend = useOptionChainTrend(underlying, expiry ?? chainExpiry ?? undefined, asOfUtc, header?.marketOpen)
  // Positions are today's, not the replay clock's: hidden while replaying.
  const positionsQuery = useOptionChainPositions(underlying, Boolean(header?.marketOpen))
  const positions = !asOfUtc && positionsQuery.data ? positionsQuery.data : []
  const trendData = trend.data && trend.data.underlying === underlying ? trend.data : undefined

  const liveDay = !asOfUtc && header?.snapshotCapturedUtc ? istDate(Date.parse(header.snapshotCapturedUtc)) : null
  useEffect(() => {
    if (liveDay && (liveSeen?.underlying !== underlying || liveSeen.day !== liveDay)) setLiveSeen({ underlying, day: liveDay })
  }, [liveDay, liveSeen, underlying])
  // Rewound to a minute nothing of this expiry was captured by on the day:
  // the chain shown is the one before, and the page says so.
  const gapNote = asOfUtc && replay.sessionDay ? replayGapNote(replay.sessionDay, replay.clock.time, header?.snapshotCapturedUtc) : null

  const setParam = (key: string, value: string | undefined) => {
    const next = new URLSearchParams(params)
    if (value) next.set(key, value)
    else next.delete(key)
    setParams(next, { replace: true })
  }

  // Days to expiry as they stood on the day shown, not as they stand today.
  const shownDay = replay.sessionDay ?? istDate(Date.now())
  // Each recorded expiry with its cadence mark; the one on screen and the one
  // a link named are kept even when that day's list does not have them.
  const expiryOptions = useMemo(() => {
    const list = (recordedData?.expiries ?? []).map((e) => ({ date: e.expiryDate, cadence: recordedCadence(e) }))
    for (const extra of [chainExpiry, capturedExpiry(expiry)]) {
      if (extra && !list.some((o) => o.date === extra)) list.push({ date: extra, cadence: null })
    }
    return list.sort((a, b) => a.date.localeCompare(b.date))
  }, [recordedData, chainExpiry, expiry])
  // The nearest is what every read gets without an expiry, so picking it
  // clears the choice: the page then follows the nearest into the next week.
  const pickExpiry = (d: string) => setParam('expiry', d && d === recordedData?.defaultExpiry ? undefined : d)

  return (
    <>
      <PlainWordsCard underlying={underlying} chain={data} asOfUtc={asOfUtc} />
      <div className="oc-toolbar">
        <label className="oc-control">
          <span className="oc-control__label">Expiry</span>
          <select
            className="field__input field__input--sm"
            value={chainExpiry ?? expiry ?? ''}
            onChange={(e) => pickExpiry(e.target.value)}
            aria-label="Expiry"
            title="The nearest expiry is recorded every minute; the later ones marked here less often"
            disabled={expiryOptions.length === 0}
          >
            {expiryOptions.length === 0 && <option value="">no expiry captured</option>}
            {expiryOptions.map((o) => (
              <option key={o.date} value={o.date}>
                {expiryLabel(o.date, shownDay)}{o.cadence ? ` · ${o.cadence}` : ''}
              </option>
            ))}
          </select>
        </label>

        <div className="oc-seg" role="group" aria-label="Strikes shown">
          {([10, 20, 'all'] as const).map((w) => (
            <button key={w} type="button" aria-pressed={windowSize === w} onClick={() => setWindowSize(w)}>
              {w === 'all' ? 'All' : `±${w}`}
            </button>
          ))}
        </div>

        <Toggle on={toggles.greeks} onChange={(v) => setToggles((t) => ({ ...t, greeks: v }))}>Greeks</Toggle>
        <Toggle on={toggles.bidAsk} onChange={(v) => setToggles((t) => ({ ...t, bidAsk: v }))}>Bid/Ask</Toggle>
        <Toggle
          on={toggles.perLot}
          onChange={(v) => setToggles((t) => ({ ...t, perLot: v }))}
          disabled={!header?.lotSize}
          title="Show premiums for one lot (price × lot size). OI and volume are unchanged."
        >
          Per lot{header?.lotSize ? <span className="faint"> ×{header.lotSize}</span> : null}
        </Toggle>
        <ExportCsvButton
          fileName={data ? chainCsvName(data) : 'chain.csv'}
          csv={() => (data ? chainCsv(data) : '')}
          disabled={!data || data.strikes.length === 0}
          title="Every strike of this chain as a CSV file, not only the ones shown, at the prices on screen"
        />
        <Link
          className="btn btn--ghost btn--sm"
          to={alertLink('pcr', underlying, header?.putCallRatio)}
          title="Be told when this chain's PCR goes above or below a level (Markets → Alerts)"
        >
          Alert on PCR
        </Link>

        <span className="oc-toolbar__spacer" />

        <ReplayClockControl underlying={underlying} replay={replay} expiry={chainExpiry ?? capturedExpiry(expiry)} />
      </div>

      {view.isError && !data && <InlineError error={view.error} />}
      {!data && view.isPending && <Loading label={`Loading the ${underlying} chain…`} />}
      {!data && !view.isPending && !view.isError && <Loading label={`Loading the ${underlying} chain…`} />}

      {data && header && (
        <>
          <HeaderStrip chain={data} header={header} />
          <FreshnessLine header={header} receivedAt={view.dataUpdatedAt} fetchFailed={view.isError} />
          {gapNote && <p className="small-note warn">{gapNote}</p>}
          {!asOfUtc && <PositionsPanel underlying={underlying} positions={positions} answeredAtMs={answerAsOf(positionsQuery)} runLink={runLink} />}

          {data.strikes.length === 0 ? (
            <EmptyState>
              {asOfUtc && replay.sessionDay ? (
                <>
                  Nothing of {underlying}'s chain{expiry ? ` for the ${expiry} expiry` : ''} was captured by{' '}
                  {replayMoment(replay.sessionDay, replay.clock.time)}.
                </>
              ) : (
                <>
                  No chain has been captured for {underlying}{expiry ? ` (${expiry})` : ''} yet. The Dhan chain recorder captures each
                  underlying once a minute while its exchange is open; this page fills in with the first capture.
                </>
              )}
            </EmptyState>
          ) : (
            <>
              {data.openInterestUnavailable && (
                <p className="small-note warn">
                  No open interest in this capture — only price and volume were recorded. The OI columns are blank rather than
                  zero.
                </p>
              )}
              <ChainTable
                chain={data}
                header={header}
                toggles={toggles}
                windowSize={windowSize}
                scrollKey={`${underlying}|${data.expiryDate}|${windowSize}|${asOfUtc ? 'r' : 'l'}`}
                positions={positions}
              />
              <BuildUpLegend />
              <Panel title="OI analysis" className="oc-analysis-panel">
                <OptionChainAnalysis chain={data} header={header} trend={trendData ?? null} trendLoading={trend.isPending} />
              </Panel>
            </>
          )}
        </>
      )}
    </>
  )
}
