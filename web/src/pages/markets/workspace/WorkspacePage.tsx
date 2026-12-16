/**
 * Markets → Chart workspace: one chart, every indicator we have, and a
 * strategy's buys, exits and the scene behind each.
 *
 * The page is the approved design of 16 Dec 2026, ported as it was (wsLib,
 * wsChart, wsApp: one canvas, menus and the scene panel in plain DOM), run
 * here on the desk's own data (wsLoad): the symbol's one-minute candles for
 * the day and the nine before it, and for NIFTY, BANKNIFTY or SENSEX the
 * near-month future's volume, the chain minute by minute, the straddle band,
 * the flow read and the day's runs. Today's data is read again every 15 s.
 *
 * Admin-only, like the Flow chart and Volume profile pages it draws from.
 * The symbol and day live in the address; the indicators, their numbers, the
 * timeframe and the strategy are remembered in the browser.
 */
import { memo, useEffect, useMemo, useRef, useState } from 'react'
import type { RefObject } from 'react'
import { useSearchParams } from 'react-router-dom'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { useMarketPulse, useMyWatchlist } from '../../../lib/queries'
import { setWsData } from './wsLib'
import type { WsSymbol } from './wsLib'
import { mountWorkspace } from './wsApp'
import type { WsController } from './wsApp'
import { CHAIN_INDICES, FUTURE_PREFIX, PRESET_SYMBOLS, istDay, loadFlow, loadWorkspace } from './wsLoad'
import './workspace.css'

const DEFAULT_SYMBOL = 'NSE:NIFTY50-INDEX'
const STORE_KEY = 'openfno.workspace.v1'
const LIVE_POLL_MS = 15_000

interface Saved {
  tf: number
  strat: string
  on?: Record<string, boolean>
  params?: Record<string, unknown>
}

function readSaved(): Saved {
  try {
    const raw = localStorage.getItem(STORE_KEY)
    if (raw) {
      const v = JSON.parse(raw) as Partial<Saved>
      return { tf: typeof v.tf === 'number' ? v.tf : 5, strat: typeof v.strat === 'string' ? v.strat : 'opener', on: v.on, params: v.params }
    }
  } catch {
    // a broken entry is a fresh start
  }
  return { tf: 5, strat: 'opener' }
}

/** Is the NSE session open now (09:15–15:30 IST on a weekday)? Only then is today read again. */
function sessionOpen(nowMs: number): boolean {
  const ist = new Date(nowMs + 330 * 60_000)
  const day = ist.getUTCDay()
  const m = ist.getUTCHours() * 60 + ist.getUTCMinutes()
  return day >= 1 && day <= 5 && m >= 9 * 60 && m <= 15 * 60 + 35
}

/** The workspace's markup: the design's template. Rendered once; wsApp owns what is inside. */
const Shell = memo(function Shell({ rootRef }: { rootRef: RefObject<HTMLDivElement | null> }) {
  return (
    <div className="ws" ref={rootRef}>
      <header className="top" id="top">
        <button className="pick" id="btn-sym" aria-haspopup="dialog" title="Symbol" />
        <div className="seg" id="tf" role="group" aria-label="Timeframe" />
        <button className="pick" id="btn-day" aria-haspopup="dialog" title="Day" />
        <button className="pick" id="btn-ind" aria-haspopup="dialog" title="Indicators over the price and in panes under it" />
        <button className="pick" id="btn-strat" aria-haspopup="dialog" title="Draw a strategy's levels, buys and exits" />
        <span className="spacer" />
        <span className="sample" title="Paper trading: the strategies' orders are filled on paper, at the market's prices.">
          <span className="sample__long">Paper trading</span>
          <span className="sample__short">Paper</span>
        </span>
      </header>
      <section className="vals" id="vals" aria-live="off" />
      <main className="work">
        <div className="chartcol">
          <div className="stage" id="stage">
            <canvas tabIndex={0} aria-label="Price chart. Arrow keys move the crosshair, plus and minus zoom." />
            <div className="stage__note" id="note" hidden />
            <div className="stage__empty" id="empty" hidden />
          </div>
          <div className="tools" id="tools">
            <span className="tools__label">Candle</span>
            <button data-act="prev" aria-label="Previous candle" title="Previous candle">‹</button>
            <button data-act="next" aria-label="Next candle" title="Next candle">›</button>
            <span className="tools__label">Zoom</span>
            <button data-act="out" aria-label="Zoom out" title="Zoom out">−</button>
            <button data-act="in" aria-label="Zoom in" title="Zoom in">+</button>
            <button data-act="fit" title="Show the whole session">Fit day</button>
            <button data-act="latest" title="Jump to the latest candle">Latest</button>
            <span className="tools__hint">Tap or hover a candle for its values · tap ▲ or ✕ for the scene · swipe sideways to move · pinch or scroll to zoom</span>
          </div>
        </div>
        <aside className="scene" id="scene" aria-label="Scene" hidden />
      </main>
      <div className="scrim" id="scrim" hidden />
      <div className="pop" id="pop" role="dialog" hidden />
    </div>
  )
})

export function WorkspacePage() {
  const [params, setParams] = useSearchParams()
  const symbol = params.get('symbol') ?? DEFAULT_SYMBOL
  const day = params.get('day')
  const [tf, setTf] = useState(() => readSaved().tf)
  const rootRef = useRef<HTMLDivElement>(null)
  const ctl = useRef<WsController | null>(null)

  const pulse = useMarketPulse()
  const watchlist = useMyWatchlist()
  const symbols = useMemo<WsSymbol[]>(() => {
    const seen = new Set(PRESET_SYMBOLS.map((s) => s.key))
    const out = [...PRESET_SYMBOLS]
    for (const g of pulse.data?.groups ?? []) {
      for (const i of g.items) {
        if (seen.has(i.symbol)) continue
        seen.add(i.symbol)
        out.push({ key: i.symbol, name: i.name, sub: i.contract ?? i.symbol, group: g.title, chain: CHAIN_INDICES[i.symbol] ?? null })
      }
    }
    for (const w of watchlist.data ?? []) {
      if (seen.has(w.symbol)) continue
      seen.add(w.symbol)
      out.push({ key: w.symbol, name: w.symbol.replace(/^[A-Z]+:/, '').replace(/-(EQ|INDEX)$/, ''), sub: w.symbol, group: 'Your watchlist', chain: null })
    }
    return out
  }, [pulse.data, watchlist.data])
  const symbolsRef = useRef(symbols)
  symbolsRef.current = symbols

  const live = day == null || day === istDay(Date.now())
  const data = useQuery({
    queryKey: ['workspace', symbol, day],
    queryFn: () => loadWorkspace({ symbol, day }, symbolsRef.current),
    refetchInterval: () => (live && sessionOpen(Date.now()) ? LIVE_POLL_MS : false),
    staleTime: live ? 5_000 : 5 * 60_000,
    placeholderData: keepPreviousData,
  })

  // The flow read answers in 1, 5 or 15 minutes, on NIFTY (admin).
  const underlying = symbol.startsWith(FUTURE_PREFIX) ? null : (CHAIN_INDICES[symbol] ?? null)
  const flowTf = tf === 1 || tf === 5 || tf === 15 ? tf : null
  const flow = useQuery({
    queryKey: ['workspace', 'flow', underlying, day, flowTf],
    queryFn: () => loadFlow(underlying!, day, flowTf!),
    enabled: underlying === 'NIFTY' && flowTf != null,
    refetchInterval: () => (live && sessionOpen(Date.now()) ? LIVE_POLL_MS : false),
    retry: false,
  })

  // Mount the workspace once; it lives as long as the page.
  const hooksRef = useRef({
    setQuery: (_key: 'symbol' | 'day', _value: string | null) => {},
  })
  hooksRef.current.setQuery = (key, value) => {
    const next = new URLSearchParams(params)
    if (value) next.set(key, value)
    else next.delete(key)
    setParams(next, { replace: false })
  }
  useEffect(() => {
    const root = rootRef.current
    if (!root) return
    const saved = readSaved()
    const c = mountWorkspace(root, {
      symbols: () => symbolsRef.current,
      onSymbol: (key) => hooksRef.current.setQuery('symbol', key),
      onDay: (d) => hooksRef.current.setQuery('day', d && d !== istDay(Date.now()) ? d : null),
      onTf: (t) => setTf(t),
      initial: { tf: saved.tf, strat: saved.strat, on: saved.on, params: saved.params },
      save: (s) => {
        try {
          localStorage.setItem(STORE_KEY, JSON.stringify(s))
        } catch {
          // private mode: the choice lasts the visit
        }
      },
    })
    ctl.current = c
    // The console's theme switch sets data-theme on <html>: the canvas reads its colours again.
    const watch = new MutationObserver(() => c.theme())
    watch.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] })
    return () => {
      watch.disconnect()
      c.destroy()
      ctl.current = null
    }
  }, [])

  // Hand each answer to the workspace; a new symbol or day is fitted, a refresh keeps the view.
  const shownKey = useRef<string | null>(null)
  useEffect(() => {
    const c = ctl.current
    if (!c) return
    const key = `${symbol}|${day ?? ''}`
    if (data.isError && !data.data) {
      c.setStatus(`Could not load ${symbol}: ${data.error instanceof Error ? data.error.message : String(data.error)}`)
      return
    }
    if (!data.data) {
      c.setStatus(`Loading ${symbol}…`)
      return
    }
    // A new symbol or day shows the last answer under "Loading…" until its own arrives.
    if (data.isPlaceholderData) {
      c.setStatus(`Loading ${symbol}…`)
      return
    }
    const next = { ...data.data, flow: flow.data ?? null }
    setWsData(next)
    const fit = shownKey.current !== key
    shownKey.current = key
    c.setStatus(next.bars.t.length ? null : `No one-minute candles for ${next.symbol.name} up to this day.`)
    c.setData({ fit })
  }, [data.data, data.isPlaceholderData, data.isError, data.error, flow.data, symbol, day])

  return (
    <div className="page ws-page">
      <Shell rootRef={rootRef} />
    </div>
  )
}
