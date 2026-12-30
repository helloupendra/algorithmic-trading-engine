import { describe, expect, it } from 'vitest'

import { GRANT_KEYS, VIEWER_HOME, WORKSPACES, accessFor, allows, homeFor, locate, nameRoute, navFor, routeTitle, tabGroups } from './modules'
import type { Access, NavWorkspace } from './modules'

const admin: Access = accessFor({ role: 'Admin' })
/** A trader whose grants the API has not reported (today's /me). */
const traderUnknown: Access = accessFor({ role: 'Trader' })
const traderWith = (...grants: string[]): Access => accessFor({ role: 'Trader', moduleGrants: grants })

const labels = (nav: NavWorkspace[]) => nav.map((w) => w.label)
const pagesOf = (nav: NavWorkspace[], key: string) => nav.find((w) => w.key === key)?.pages.map((p) => p.label) ?? []
const allUrls = (nav: NavWorkspace[]) => nav.flatMap((w) => w.pages.map((p) => p.to))

describe('the registry', () => {
  it('is the ten workspaces, in order, Today first', () => {
    expect(WORKSPACES.map((w) => w.label)).toEqual(['Today', 'Desk', 'Markets', 'Trade', 'Portfolio', 'Mutual funds', 'Research', 'AI', 'Data', 'System'])
  })

  it('gives Mutual funds to every signed-in user: Start here first, Fund types, the tools and a report under More tools', () => {
    const funds = WORKSPACES.find((w) => w.key === 'funds')!
    expect(funds).toMatchObject({ label: 'Mutual funds', home: '/funds' })
    expect(funds.tabs.map((t) => [t.label, t.home, t.requires])).toEqual([
      ['Start here', '/funds', undefined],
      ['Fund types', '/funds/types', undefined],
      ['More tools', '/funds/tools', undefined],
    ])
    const nav = navFor(traderWith())
    expect(locate('/funds', nav)?.page.label).toBe('Start here')
    // The longest match wins: /funds/types is its own tab, not a scheme under More tools' /funds/.
    expect(locate('/funds/types', nav)?.page.label).toBe('Fund types')
    expect(locate('/funds/tools', nav)?.page.label).toBe('More tools')
    expect(locate('/funds/explore', nav)?.page.label).toBe('More tools')
    expect(locate('/funds/120716', nav)?.page.label).toBe('More tools')
    expect(locate('/funds/compare', nav)?.page.label).toBe('More tools')
    expect(locate('/funds/calculators', nav)?.page.label).toBe('More tools')
  })

  it('keeps Portfolio one page at /portfolio that every signed-in user has', () => {
    const portfolio = WORKSPACES.find((w) => w.key === 'portfolio')!
    expect(portfolio).toMatchObject({ label: 'Portfolio', home: '/portfolio' })
    expect(portfolio.tabs).toHaveLength(1)
    expect(portfolio.tabs[0].requires).toBeUndefined()
    expect(portfolio.tabs[0].pages.map((p) => [p.to, p.only])).toEqual([['/portfolio', undefined]])
  })

  it('keeps Today one admin-only page at /today', () => {
    const today = WORKSPACES[0]
    expect(today).toMatchObject({ key: 'today', label: 'Today', home: '/today' })
    expect(today.tabs).toHaveLength(1)
    expect(today.tabs[0]).toMatchObject({ key: 'today', home: '/today', requires: 'admin' })
    expect(today.tabs[0].pages.map((p) => p.to)).toEqual(['/today'])
  })

  it('uses only the grant keys the server knows', () => {
    const used = WORKSPACES.flatMap((w) => w.tabs.map((t) => t.requires)).filter((r) => r && r !== 'admin')
    expect(used.every((r) => (GRANT_KEYS as readonly string[]).includes(r!))).toBe(true)
  })

  it('has unique tab keys, homes and page URLs', () => {
    const tabs = WORKSPACES.flatMap((w) => w.tabs)
    expect(new Set(tabs.map((t) => t.key)).size).toBe(tabs.length)
    expect(new Set(tabs.map((t) => t.home)).size).toBe(tabs.length)
    const urls = tabs.flatMap((t) => t.pages.map((p) => p.to))
    expect(new Set(urls).size).toBe(urls.length)
  })

  it('keeps every page at its tab home or under it, and every tab under its workspace', () => {
    for (const ws of WORKSPACES) {
      for (const tab of ws.tabs) {
        expect(tab.home === ws.home || tab.home.startsWith(`${ws.home}/`)).toBe(true)
        for (const page of tab.pages) expect(page.to === tab.home || page.to.startsWith(`${tab.home}/`)).toBe(true)
      }
    }
  })

  it('points the landing of each workspace at one of its own tabs', () => {
    for (const ws of WORKSPACES) {
      if (ws.landing) expect(ws.tabs.map((t) => t.key)).toContain(ws.landing)
    }
  })

  it('keeps every Today, System, Data and AI tab admin-only', () => {
    for (const key of ['today', 'system', 'data', 'ai']) {
      const ws = WORKSPACES.find((w) => w.key === key)!
      expect(ws.tabs.every((t) => t.requires === 'admin')).toBe(true)
    }
  })
})

describe('accessFor and allows', () => {
  it('gives an admin every requirement', () => {
    expect(allows(admin, 'admin')).toBe(true)
    for (const g of GRANT_KEYS) expect(allows(admin, g)).toBe(true)
  })

  it('never gives a trader an admin-only part, whatever the grants', () => {
    expect(allows(traderUnknown, 'admin')).toBe(false)
    expect(allows(traderWith(...GRANT_KEYS), 'admin')).toBe(false)
  })

  it('checks a grant only when the grants are known', () => {
    expect(allows(traderWith('market-data'), 'market-data')).toBe(true)
    expect(allows(traderWith('market-data'), 'strategies')).toBe(false)
    expect(allows(traderWith(), 'strategies')).toBe(false)
    // Unknown is not "missing": the tab stays, and the API answers for itself.
    expect(allows(traderUnknown, 'strategies')).toBe(true)
  })

  it('treats a signed-out user as a trader with nothing known', () => {
    expect(accessFor(null)).toEqual({ isAdmin: false, isViewer: false, grants: null })
  })

  it('marks a view-only account, which is never an admin', () => {
    const viewer = accessFor({ role: 'Viewer', moduleGrants: ['market-data'] })
    expect(viewer).toEqual({ isAdmin: false, isViewer: true, grants: new Set(['market-data']) })
    expect(allows(viewer, 'admin')).toBe(false)
  })

  it('ignores grants sent for an admin', () => {
    expect(accessFor({ role: 'Admin', moduleGrants: [] }).grants).toBeNull()
  })
})

describe('navFor', () => {
  it('gives an admin all ten workspaces, Today first, opening Markets on the chain', () => {
    const nav = navFor(admin)
    expect(labels(nav)).toEqual(['Today', 'Desk', 'Markets', 'Trade', 'Portfolio', 'Mutual funds', 'Research', 'AI', 'Data', 'System'])
    expect(nav.find((w) => w.key === 'portfolio')!.to).toBe('/portfolio')
    expect(nav.find((w) => w.key === 'ai')!.to).toBe('/ai')
    expect(nav.find((w) => w.key === 'markets')!.to).toBe('/markets/chain')
    expect(nav[0].to).toBe('/today')
    expect(nav[1].to).toBe('/desk')
  })

  it('gives an admin one page per tab, the backtests aside', () => {
    const nav = navFor(admin)
    expect(pagesOf(nav, 'markets')).toEqual(['Watchlist', 'Commodity', 'Chart', 'Market side', 'Footprint', 'Flow chart', 'Chart workspace', 'Volume profile', 'Option chain', 'Strategy builder', 'Movers', 'Factors', 'News', 'Alerts', 'Patterns'])
    expect(pagesOf(nav, 'trade')).toEqual(['Runs', 'Library', 'History', 'Positions', 'Orders', 'Manual order', 'Risk', 'Live'])
    expect(pagesOf(nav, 'research')).toEqual(['Backtests', 'New backtest', 'Runs', 'Compare', 'Strategy Lab', 'Forecasts', 'Filter lab', 'Notebook'])
    expect(pagesOf(nav, 'system')).toEqual(['Health', 'Incidents', 'Log', 'Calendar', 'Connectors', 'People'])
    expect(pagesOf(nav, 'ai')).toEqual(['Overview', 'AI Trader', 'Assistant', 'Memory', 'Agents', 'Reports', 'Models', 'Calls'])
    expect(pagesOf(nav, 'data')).toEqual(['Overview', 'Feeds', 'Historical', 'Instruments', 'Fund data', 'Replay'])
    expect(pagesOf(nav, 'funds')).toEqual(['Start here', 'Fund types', 'More tools'])
  })

  it('never shows a trader Today, System, Data, AI, connectors, feeds or Sentinel pages', () => {
    const nav = navFor(traderWith(...GRANT_KEYS))
    expect(labels(nav)).not.toContain('Today')
    expect(allUrls(nav)).not.toContain('/today')
    expect(labels(nav)).not.toContain('System')
    expect(labels(nav)).not.toContain('Data')
    expect(labels(nav)).not.toContain('AI')
    const urls = allUrls(nav)
    expect(urls.filter((u) => u.startsWith('/system') || u.startsWith('/data') || u.startsWith('/ai'))).toEqual([])
    expect(urls).toContain('/desk')
    for (const hidden of ['Connectors', 'Feeds', 'Health', 'Incidents', 'Patterns', 'Market side', 'Footprint', 'Flow chart', 'Chart workspace', 'Volume profile', 'Risk', 'Live', 'Commodity', 'Runs']) {
      expect(nav.flatMap((w) => w.pages.map((p) => p.label))).not.toContain(hidden)
    }
  })

  it("shows a trader their pages when the grants are not known", () => {
    const nav = navFor(traderUnknown)
    expect(labels(nav)).toEqual(['Desk', 'Markets', 'Trade', 'Portfolio', 'Mutual funds', 'Research'])
    expect(pagesOf(nav, 'markets')).toEqual(['Watchlist', 'Chart', 'Option chain', 'Strategy builder', 'Movers', 'Factors', 'News', 'Alerts'])
    expect(pagesOf(nav, 'trade')).toEqual(['Library', 'History', 'Positions', 'Orders', 'Manual order'])
    expect(pagesOf(nav, 'research')).toEqual(['Filter lab'])
  })

  it('drops a workspace whose every tab needs a grant the trader lacks', () => {
    const nav = navFor(traderWith('strategies'))
    expect(labels(nav)).toEqual(['Desk', 'Trade', 'Portfolio', 'Mutual funds', 'Research'])
    expect(labels(navFor(traderWith('market-data')))).toEqual(['Desk', 'Markets', 'Portfolio', 'Mutual funds'])
  })

  it('leaves a trader with no grants the Desk, their own Portfolio and Mutual funds', () => {
    const nav = navFor(traderWith())
    expect(labels(nav)).toEqual(['Desk', 'Portfolio', 'Mutual funds'])
    expect(nav.flatMap((w) => w.pages.map((p) => p.to))).toEqual(['/desk', '/portfolio', '/funds', '/funds/types', '/funds/tools'])
  })

  it('gives both consoles the same URL for a page both have', () => {
    const adminUrls = new Set(allUrls(navFor(admin)))
    const shared = allUrls(navFor(traderUnknown)).filter((u) => adminUrls.has(u))
    expect(shared).toEqual(['/desk', '/markets', '/markets/chart', '/markets/chain', '/markets/builder', '/markets/movers', '/markets/factors',
      '/markets/news', '/markets/alerts', '/trade/library', '/trade/history', '/trade/positions', '/trade/orders', '/trade/ticket', '/portfolio',
      '/funds', '/funds/types', '/funds/tools', '/research/lab'])
  })
})

describe('locate', () => {
  const adminNav = navFor(admin)
  const traderNav = navFor(traderUnknown)
  const at = (nav: NavWorkspace[], path: string) => {
    const hit = locate(path, nav)
    return hit ? `${hit.workspace.label} / ${hit.page.label}` : null
  }

  it('finds the page for its own URL', () => {
    expect(at(adminNav, '/markets/chain')).toBe('Markets / Option chain')
    expect(at(adminNav, '/system/incidents')).toBe('System / Incidents')
    expect(at(traderNav, '/markets/chain')).toBe('Markets / Option chain')
    expect(at(traderNav, '/markets/builder')).toBe('Markets / Strategy builder')
  })

  it('prefers the longest match, and holds an exact page to its own path', () => {
    expect(at(adminNav, '/markets')).toBe('Markets / Watchlist')
    expect(at(adminNav, '/markets/mcx')).toBe('Markets / Commodity')
    expect(at(adminNav, '/research/backtests')).toBe('Research / Backtests')
    expect(at(adminNav, '/research/backtests/new')).toBe('Research / New backtest')
    expect(at(adminNav, '/research/backtests/compare')).toBe('Research / Compare')
    expect(at(adminNav, '/data')).toBe('Data / Overview')
    expect(at(adminNav, '/data/feeds')).toBe('Data / Feeds')
    expect(at(adminNav, '/data/replay')).toBe('Data / Replay')
    expect(at(adminNav, '/ai')).toBe('AI / Overview')
    expect(at(adminNav, '/ai/calls')).toBe('AI / Calls')
    expect(at(adminNav, '/ai/memory')).toBe('AI / Memory')
  })

  it('lights up the tab a detail page belongs to', () => {
    expect(at(adminNav, '/markets/chain/oi')).toBe('Markets / Option chain')
    expect(at(adminNav, '/trade/library/9')).toBe('Trade / Library')
    expect(at(adminNav, '/research/backtests/runs/31')).toBe('Research / Runs')
    expect(at(adminNav, '/system/connectors/dhan')).toBe('System / Connectors')
    expect(at(adminNav, '/system/people/packages')).toBe('System / People')
    expect(at(adminNav, '/system/checkups')).toBe('System / Health')
    expect(at(adminNav, '/research/strategy-lab/new')).toBe('Research / Strategy Lab')
    expect(at(adminNav, '/research/strategy-lab/12')).toBe('Research / Strategy Lab')
    expect(at(adminNav, '/research/strategy-lab/runs/40')).toBe('Research / Strategy Lab')
  })

  it('keeps the Strategy Lab, its editor and its reports an admin page', () => {
    expect(at(adminNav, '/research/strategy-lab')).toBe('Research / Strategy Lab')
    expect(at(traderNav, '/research/strategy-lab')).toBeNull()
    expect(at(traderNav, '/research/strategy-lab/runs/40')).toBeNull()
  })

  it('gives admins and traders the one Positions and Orders page', () => {
    for (const nav of [adminNav, traderNav]) {
      expect(at(nav, '/trade/positions')).toBe('Trade / Positions')
      expect(at(nav, '/trade/orders')).toBe('Trade / Orders')
    }
  })

  it("files a run's page under Runs for an admin and under History for a trader", () => {
    expect(at(adminNav, '/trade/runs/412')).toBe('Trade / Runs')
    expect(at(traderNav, '/trade/runs/412')).toBe('Trade / History')
    // The run cards themselves are not a trader's page.
    expect(at(traderNav, '/trade/runs')).toBeNull()
  })

  it("finds Today for an admin only, at its exact path", () => {
    expect(at(adminNav, '/today')).toBe('Today / Today')
    expect(at(adminNav, '/today/')).toBe('Today / Today')
    expect(at(adminNav, '/today/nowhere')).toBeNull()
    expect(at(traderNav, '/today')).toBeNull()
  })

  it('finds Portfolio for both consoles, at its exact path', () => {
    for (const nav of [adminNav, traderNav]) {
      expect(at(nav, '/portfolio')).toBe('Portfolio / Portfolio')
      expect(at(nav, '/portfolio/')).toBe('Portfolio / Portfolio')
      expect(at(nav, '/portfolio/nowhere')).toBeNull()
    }
    expect(nameRoute('/portfolio', traderNav)).toEqual({ page: 'Portfolio' })
  })

  it('holds the Desk to its exact path', () => {
    expect(at(adminNav, '/desk')).toBe('Desk / Desk')
    expect(at(traderNav, '/desk/')).toBe('Desk / Desk')
    expect(at(adminNav, '/desk/nowhere')).toBeNull()
    // The old URLs only redirect now; nothing claims them.
    expect(at(adminNav, '/admin')).toBeNull()
    expect(at(traderNav, '/account')).toBeNull()
  })

  it('respects segment boundaries', () => {
    expect(at(adminNav, '/data/feeds')).toBe('Data / Feeds')
    expect(at(adminNav, '/data/feedsx')).toBeNull()
    expect(at(adminNav, '/aircraft')).toBeNull()
  })
})

describe('nameRoute', () => {
  const adminNav = navFor(admin)
  const traderNav = navFor(traderWith('strategies'))

  it('names a page by its tab and its workspace, and the Desk once', () => {
    expect(nameRoute('/trade/runs', adminNav)).toEqual({ page: 'Runs', workspace: 'Trade' })
    expect(routeTitle(nameRoute('/trade/runs/412', adminNav))).toBe('Runs · Trade')
    expect(nameRoute('/desk', adminNav)).toEqual({ page: 'Desk' })
    expect(routeTitle(nameRoute('/desk', adminNav))).toBe('Desk')
    expect(nameRoute('/today', adminNav)).toEqual({ page: 'Today' })
    expect(routeTitle(nameRoute('/today', adminNav))).toBe('Today')
  })

  it('still names a page the user has no tab for, rather than calling it missing', () => {
    expect(locate('/markets/chain', traderNav)).toBeNull()
    expect(nameRoute('/markets/chain', traderNav)).toEqual({ page: 'Option chain', workspace: 'Markets' })
  })

  it('names the pages outside the workspaces, and only a route nobody claims as not found', () => {
    expect(nameRoute('/account', traderNav)).toEqual({ page: 'Account' })
    expect(nameRoute('/forbidden/', adminNav)).toEqual({ page: 'Not permitted' })
    expect(nameRoute('/nope', adminNav)).toEqual({ page: 'Page not found' })
    expect(nameRoute('/desk/nowhere', adminNav)).toEqual({ page: 'Page not found' })
  })
})

describe('homeFor', () => {
  it('lands an admin on Today and a trader on the Desk', () => {
    expect(homeFor({ role: 'Admin' })).toBe('/today')
    expect(homeFor({ role: 'Admin', moduleGrants: [] })).toBe('/today')
    expect(homeFor({ role: 'Trader' })).toBe('/desk')
    expect(homeFor({ role: 'Trader', moduleGrants: [...GRANT_KEYS] })).toBe('/desk')
    expect(homeFor({ role: 'Trader', moduleGrants: [] })).toBe('/desk')
  })

  it('sends someone not known yet to the Desk, never to an admin page', () => {
    expect(homeFor(null)).toBe('/desk')
  })

  it('lands a view-only account on Mutual funds → Start here, whatever its grants', () => {
    expect(VIEWER_HOME).toBe('/funds')
    expect(homeFor({ role: 'Viewer' })).toBe('/funds')
    expect(homeFor({ role: 'Viewer', moduleGrants: [...GRANT_KEYS] })).toBe('/funds')
    expect(homeFor({ role: 'Viewer', moduleGrants: [] })).toBe('/funds')
    // Start here is the Mutual funds workspace's first page, so the brand and the sidebar agree.
    expect(navFor(accessFor({ role: 'Viewer', moduleGrants: [...GRANT_KEYS] })).find((w) => w.key === 'funds')?.to).toBe(VIEWER_HOME)
  })
})

describe('tabGroups', () => {
  it('keeps a tab of several pages together and every other page on its own', () => {
    const research = navFor(admin).find((w) => w.key === 'research')!
    expect(tabGroups(research.pages).map((g) => g.map((p) => p.label))).toEqual([
      ['Backtests', 'New backtest', 'Runs', 'Compare'],
      ['Strategy Lab'],
      ['Forecasts'],
      ['Filter lab'],
      ['Notebook'],
    ])
    const trade = navFor(admin).find((w) => w.key === 'trade')!
    expect(tabGroups(trade.pages).every((g) => g.length === 1)).toBe(true)
  })
})
