import { renderToStaticMarkup } from 'react-dom/server'
import { MemoryRouter } from 'react-router-dom'
import { describe, expect, it } from 'vitest'

import type { LiveSummary } from '../lib/liveTrading'
import { PaperMarkLine } from './PaperMark'

const none: LiveSummary = { routes: [], held: [], livePnl: 0, liveTrades: 0 }
const text = (summary: LiveSummary | undefined, failed = false, isAdmin = true) =>
  renderToStaticMarkup(
    <MemoryRouter>
      <PaperMarkLine what="These positions" summary={summary} failed={failed} isAdmin={isAdmin} />
    </MemoryRouter>,
  ).replace(/<[^>]+>/g, '')

describe('PaperMarkLine', () => {
  it('always says the page is paper', () => {
    expect(text(none)).toBe('PAPERThese positions are paper trades, not your broker account.')
  })

  it('names the real money beside it, and where to see it', () => {
    const live: LiveSummary = {
      routes: [{ userId: 1, strategyName: 'TrendRider', mode: 'Live', lots: 1 }],
      held: [{ runId: 10, symbol: 'NSE:NIFTY26D2926000CE', mode: 'LIVE', quantity: 65 }],
      livePnl: -320,
      liveTrades: 0,
    }
    expect(text(live)).toContain('LIVE1 script with real money, 1 open at Upstox, today −₹320')
    expect(text(live)).toContain('See Trade → Live')
    expect(text(live, false, false)).not.toContain('Trade → Live') // an admin's page
    expect(text({ ...live, livePnl: null })).not.toContain('today')
  })

  it('names shadow as nothing sent', () => {
    const shadow: LiveSummary = { ...none, routes: [{ userId: 1, strategyName: 'Spark', mode: 'Shadow', lots: 1 }] }
    expect(text(shadow)).toContain('1 script in SHADOW: logged, nothing sent')
  })

  it('does not say "paper only" when real money could not be read', () => {
    expect(text(undefined, true)).toContain('Whether a script also trades real money could not be read.')
    expect(text(undefined)).toBe('PAPERThese positions are paper trades, not your broker account.')
  })
})
