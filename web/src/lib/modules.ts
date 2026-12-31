/**
 * Workspace registry: the single source of truth for what this console is made
 * of, where each part lives and who may see it.
 *
 * The console is ten workspaces (Today, Desk, Markets, Trade, Portfolio,
 * Mutual funds, Research, AI, Data, System), each holding tabs. A tab declares what it requires: the Admin role, or one of
 * the module grants the API enforces (PlatformModules on the server). The top
 * bar, the tab strip, the phone's bottom bar and the ⌘K palette all read from
 * here, so a part the user may not use is absent everywhere at once rather
 * than greyed out in one place and linked in another. App.tsx serves exactly
 * these URLs, and a page hidden from traders here sits behind the router's
 * Admin guard there; routeMap.test.ts holds the two together.
 *
 * Hiding is a courtesy, never the control: every endpoint checks the grant
 * itself (RequireModule), so a trader who types a URL still gets a 403.
 *
 * A view-only account (the Viewer role) sees what a trader holding every grant
 * sees, plus the stored research a page marks `viewer: 'show'` (backtests, the
 * Strategy Lab, forecasts), less the pages marked `viewer: 'hide'` whose only
 * purpose is to change something (the order ticket, a new backtest). The API
 * refuses every change it asks for, whatever the console shows.
 *
 * One URL per page for every role. The API already scopes what it answers to
 * the caller, so a page that differs by role picks its view, not its address.
 * The URLs the console had before the workspaces redirect here (routeMap.ts).
 */

import type { ComponentType, SVGProps } from 'react'
import type { MeResponse } from './api'
import {
  IconBriefcase,
  IconCalendar,
  IconCandles,
  IconChip,
  IconDashboard,
  IconDatabase,
  IconFlask,
  IconLayers,
  IconServer,
  IconSwitch,
} from '../components/icons'

/** The module keys the server grants to traders (PlatformModules.cs). */
export const GRANT_KEYS = ['strategies', 'backtesting', 'market-data', 'notebook', 'analysis'] as const
export type GrantKey = (typeof GRANT_KEYS)[number]

/** What a tab needs beyond being signed in: the Admin role, or one grant. */
export type Requirement = 'admin' | GrantKey

export type WorkspaceKey =
  | 'today'
  | 'desk'
  | 'markets'
  | 'trade'
  | 'portfolio'
  | 'funds'
  | 'research'
  | 'ai'
  | 'data'
  | 'system'

/** The two consoles one registry serves. */
export type Side = 'admin' | 'trader'

export interface PageDef {
  label: string
  /** Its URL, the same for every role. */
  to: string
  /**
   * The one console that has this page, when only one does: the admin's run
   * cards, the admin's backtest pages. Unset, both have it.
   */
  only?: Side
  /** Only this exact path, not the routes under it (they may be pages of their own). */
  exact?: boolean
  /**
   * More routes that light this page up, as path prefixes. A prefix ending in
   * "/" claims only the routes under it, not the path itself.
   */
  owns?: string[]
  /** Extra words ⌘K matches on. */
  keywords?: string[]
  /**
   * For a view-only account: 'show' opens a page only the admin's console has
   * (stored results to look at, nothing to start); 'hide' keeps it off a page
   * whose only purpose is to change something. Unset, a Viewer sees what a
   * trader holding every grant sees.
   */
  viewer?: 'show' | 'hide'
}

export interface TabDef {
  key: string
  label: string
  /** The tab's URL: its pages live at it or under it. */
  home: string
  requires?: Requirement
  pages: PageDef[]
}

export interface WorkspaceDef {
  key: WorkspaceKey
  label: string
  home: string
  /** One line: what the workspace is for. */
  description: string
  icon: ComponentType<SVGProps<SVGSVGElement>>
  /** The tab a click on the workspace opens, when the user can see it; otherwise the first tab. */
  landing?: string
  tabs: TabDef[]
}

export const WORKSPACES: readonly WorkspaceDef[] = [
  {
    // The owner's one page (1 Oct): everything at a glance, read-first,
    // nothing on it that needs a click to keep the desk going. First, so it
    // is where an admin lands (homeFor); admin-only, so a trader's console
    // still opens on the Desk.
    key: 'today',
    label: 'Today',
    home: '/today',
    description: 'The day on one read-only page: what needs a look, trading, the agents, learning, the system and decisions.',
    icon: IconCalendar,
    tabs: [
      {
        key: 'today',
        label: 'Today',
        home: '/today',
        requires: 'admin',
        pages: [{ label: 'Today', to: '/today', exact: true, keywords: ['owner', 'summary', 'attention', 'at a glance', 'decisions'] }],
      },
    ],
  },
  {
    key: 'desk',
    label: 'Desk',
    home: '/desk',
    description: 'Today on one sheet: readiness, runs, P&L, risk and the market around them.',
    icon: IconDashboard,
    tabs: [
      {
        key: 'desk',
        label: 'Desk',
        home: '/desk',
        // The panels check their own grants.
        pages: [{ label: 'Desk', to: '/desk', exact: true, keywords: ['home', 'overview', 'today'] }],
      },
    ],
  },
  {
    key: 'markets',
    label: 'Markets',
    home: '/markets',
    description: 'Read-only market views: the chain, charts, movers, factors and news.',
    icon: IconCandles,
    landing: 'chain',
    tabs: [
      {
        key: 'pulse',
        label: 'Pulse & watchlist',
        home: '/markets',
        requires: 'market-data',
        pages: [
          // Exact: every other Markets tab lives under /markets.
          { label: 'Watchlist', to: '/markets', exact: true, keywords: ['pulse', 'quotes', 'indices'] },
          // MCX is the same feed on another exchange; it becomes the pulse's MCX group.
          { label: 'Commodity', to: '/markets/mcx', only: 'admin', keywords: ['mcx', 'crude', 'gold'] },
        ],
      },
      {
        key: 'chart',
        label: 'Chart',
        home: '/markets/chart',
        requires: 'market-data',
        pages: [{ label: 'Chart', to: '/markets/chart', keywords: ['candles', 'smc', 'smart money', 'structure', 'bos', 'choch'] }],
      },
      {
        // Who is ahead, buyers or sellers, the scene in words and that side's
        // strike, joined from the pages below. Admin-only, as their APIs are.
        key: 'side',
        label: 'Market side',
        home: '/markets/side',
        requires: 'admin',
        pages: [
          {
            label: 'Market side',
            to: '/markets/side',
            keywords: ['buyers', 'sellers', 'strong', 'direction', 'up', 'down', 'scene', 'strike', 'ce', 'pe', 'choppy', 'nifty'],
          },
        ],
      },
      {
        // The NIFTY near-month future's traded volume at each price, split by
        // the side that started it, from the trades recorder. Its API is admin-only.
        key: 'footprint',
        label: 'Footprint',
        home: '/markets/footprint',
        requires: 'admin',
        pages: [
          {
            label: 'Footprint',
            to: '/markets/footprint',
            keywords: ['order flow', 'delta', 'volume at price', 'imbalance', 'point of control', 'poc', 'nifty future', 'bid ask'],
          },
        ],
      },
      {
        // NIFTY candle by candle with the option chain and the future under
        // each candle, a sample four-point score and the delta-0.6 strike.
        // Admin-only while the score is untested.
        key: 'flow',
        label: 'Flow chart',
        home: '/markets/flow',
        requires: 'admin',
        pages: [
          {
            label: 'Flow chart',
            to: '/markets/flow',
            keywords: ['oi', 'open interest', 'delta', 'walls', 'score', 'strike', 'futures volume', 'nifty'],
          },
        ],
      },
      {
        // One chart for any symbol with every indicator we have (moving
        // averages to SMC, the volume profile and the chain), and a strategy's
        // buys, exits and the scene behind each. Admin-only: it reads the
        // admin-only flow and volume-profile endpoints and every user's runs.
        key: 'workspace',
        label: 'Chart workspace',
        home: '/markets/workspace',
        requires: 'admin',
        pages: [
          {
            label: 'Chart workspace',
            to: '/markets/workspace',
            keywords: ['chart', 'indicators', 'smc', 'volume profile', 'vwap', 'ema', 'opener', 'strategy', 'buys', 'exits', 'scene', 'walls', 'pcr'],
          },
        ],
      },
      {
        // The near-month NIFTY future's volume profile (POC, value area) per
        // day, from its one-minute bars. Admin-only: an estimate, untested.
        key: 'volume-profile',
        label: 'Volume profile',
        home: '/markets/volume-profile',
        requires: 'admin',
        pages: [
          {
            label: 'Volume profile',
            to: '/markets/volume-profile',
            keywords: ['poc', 'point of control', 'value area', 'vah', 'val', 'volume at price', 'market profile', 'nifty future'],
          },
        ],
      },
      {
        key: 'chain',
        label: 'Option chain',
        home: '/markets/chain',
        requires: 'market-data',
        pages: [
          {
            label: 'Option chain',
            to: '/markets/chain',
            keywords: [
              'strikes', 'greeks', 'open interest', 'oi history', 'levels', 'max pain', 'walls',
              'straddle', 'iv rank', 'iv percentile', 'implied volatility',
            ],
          },
        ],
      },
      {
        // A multi-leg position read off the chain before it is entered:
        // payoff, breakevens, max profit and loss, greeks. Analysis only,
        // so it needs the chain's grant and nothing more.
        key: 'builder',
        label: 'Strategy builder',
        home: '/markets/builder',
        requires: 'market-data',
        pages: [
          {
            label: 'Strategy builder',
            to: '/markets/builder',
            keywords: ['payoff', 'breakeven', 'max loss', 'straddle', 'strangle', 'iron condor', 'spread', 'what-if', 'option strategy'],
          },
        ],
      },
      {
        key: 'movers',
        label: 'Movers & breadth',
        home: '/markets/movers',
        requires: 'market-data',
        pages: [
          { label: 'Movers', to: '/markets/movers', keywords: ['gainers', 'losers', 'build-up', 'pcr', 'angel', 'futures'] },
        ],
      },
      {
        key: 'factors',
        label: 'Flows & calendar',
        home: '/markets/factors',
        requires: 'market-data',
        pages: [{ label: 'Factors', to: '/markets/factors', keywords: ['fii', 'dii', 'gift', 'global', 'events'] }],
      },
      {
        key: 'news',
        label: 'News & filings',
        home: '/markets/news',
        requires: 'market-data',
        pages: [{ label: 'News', to: '/markets/news', keywords: ['headlines'] }],
      },
      {
        // Each user's own levels: "NIFTY crosses 24,800", "PCR above 1.3".
        key: 'alerts',
        label: 'Alerts',
        home: '/markets/alerts',
        requires: 'market-data',
        pages: [{ label: 'Alerts', to: '/markets/alerts', keywords: ['level', 'price alert', 'pcr', 'crosses', 'breakout', 'notify'] }],
      },
      {
        key: 'patterns',
        label: 'Patterns',
        home: '/markets/patterns',
        // Its API is admin-only.
        requires: 'admin',
        pages: [{ label: 'Patterns', to: '/markets/patterns', keywords: ['candle', 'alerts'] }],
      },
    ],
  },
  {
    key: 'trade',
    label: 'Trade',
    home: '/trade',
    description: 'Everything that places or holds a position: runs, the library, history and orders.',
    icon: IconSwitch,
    tabs: [
      {
        key: 'runs',
        label: 'Runs',
        home: '/trade/runs',
        requires: 'strategies',
        // The run cards, with control over every account's runs. A trader
        // starts runs from the library and follows them in History.
        pages: [
          {
            label: 'Runs',
            to: '/trade/runs',
            only: 'admin',
            // As long as History's claim on a run's page, and earlier, so it wins the tie.
            owns: ['/trade/runs/'],
            keywords: ['live runner', 'run cards'],
          },
        ],
      },
      {
        key: 'library',
        label: 'Library',
        home: '/trade/library',
        requires: 'strategies',
        // The admin's catalogue, a trader's page to deploy from; both open the same spec pages.
        pages: [{ label: 'Library', to: '/trade/library', keywords: ['strategies', 'specs', 'how it works', 'deploy', 'launch'] }],
      },
      {
        key: 'history',
        label: 'History',
        home: '/trade/history',
        requires: 'strategies',
        pages: [
          {
            label: 'History',
            to: '/trade/history',
            // A run's own page belongs here for a trader, who has no Runs tab;
            // for an admin the Runs tab claims it first.
            owns: ['/trade/runs/'],
            keywords: ['my runs', 'run history'],
          },
        ],
      },
      {
        key: 'positions',
        label: 'Positions',
        home: '/trade/positions',
        requires: 'strategies',
        // Every open leg across runs and manual books: an admin's every account, a trader's own.
        pages: [{ label: 'Positions', to: '/trade/positions', keywords: ['open legs', 'carry', 'greeks', 'manual book'] }],
      },
      {
        key: 'orders',
        label: 'Orders',
        home: '/trade/orders',
        requires: 'strategies',
        pages: [{ label: 'Orders', to: '/trade/orders', keywords: ['fills', 'order book'] }],
      },
      {
        key: 'ticket',
        label: 'Ticket',
        home: '/trade/ticket',
        requires: 'strategies',
        pages: [{ label: 'Manual order', to: '/trade/ticket', keywords: ['ticket', 'book'], viewer: 'hide' }],
      },
      {
        key: 'risk',
        label: 'Risk',
        home: '/trade/risk',
        requires: 'admin',
        pages: [{ label: 'Risk', to: '/trade/risk', keywords: ['kill switch', 'limits'] }],
      },
      {
        // Which scripts go to the broker: Off (paper only), Shadow (logged, nothing sent) or Live (Upstox).
        key: 'live',
        label: 'Live',
        home: '/trade/live',
        requires: 'admin',
        pages: [{ label: 'Live', to: '/trade/live', keywords: ['upstox', 'shadow', 'broker', 'real orders', 'live log', 'slippage'] }],
      },
    ],
  },
  {
    // A user's own demat and broker accounts, linked read-only (owner, 18 Oct
    // 2026): facts about what they hold, never advice. Every signed-in user
    // has it, admins too, with no grant: the API answers for the caller alone.
    // After Trade, the other workspace about the user's own money.
    key: 'portfolio',
    label: 'Portfolio',
    home: '/portfolio',
    description: 'Your own demat and broker accounts, read-only: holdings, value, P&L and how they are spread.',
    icon: IconBriefcase,
    tabs: [
      {
        key: 'portfolio',
        label: 'Portfolio',
        home: '/portfolio',
        pages: [
          {
            label: 'Portfolio',
            to: '/portfolio',
            exact: true,
            keywords: ['holdings', 'demat', 'investments', 'allocation', 'angel one', 'dhan', 'fyers', 'funds'],
          },
        ],
      },
    ],
  },
  {
    // Mutual funds for every signed-in person (owner, 7 Dec 2026). Start here
    // first (8 Dec): five questions and a plan for someone new to money, by
    // fixed rules built on AMFI's and SEBI's investor education. The tools
    // behind it (the explorer, a scheme's report, compare, the calculators)
    // are one tab, More tools, so the first thing anyone sees is the simple
    // one. Facts and education only, never advice: nothing here picks, rates
    // or recommends a fund. No grant: the reads are open to every account;
    // collecting the NAVs stays an admin's (Data tab).
    key: 'funds',
    label: 'Mutual funds',
    home: '/funds',
    description: 'Start here: which kind of mutual fund fits your money and how much to put in, then the tools to explore funds.',
    icon: IconLayers,
    tabs: [
      {
        key: 'start',
        label: 'Start here',
        home: '/funds',
        pages: [
          {
            label: 'Start here',
            to: '/funds',
            exact: true,
            keywords: ['mutual funds', 'mf', 'beginner', 'which fund', 'plan', 'sip', 'how much', 'emergency fund', 'hinglish'],
          },
        ],
      },
      {
        // Every kind of fund SEBI allows, in plain words, with how each kind did (8 Dec).
        key: 'types',
        label: 'Fund types',
        home: '/funds/types',
        pages: [
          {
            label: 'Fund types',
            to: '/funds/types',
            keywords: [
              'fund types', 'categories', 'sebi categories', 'liquid fund', 'debt fund', 'hybrid fund', 'equity fund', 'index fund',
              'etf', 'large cap', 'small cap', 'elss', 'riskometer', 'worst year',
            ],
          },
        ],
      },
      {
        key: 'tools',
        label: 'More tools',
        home: '/funds/tools',
        pages: [
          {
            label: 'More tools',
            to: '/funds/tools',
            // The tools it opens, and a scheme's report (/funds/120716), are under this tab.
            owns: ['/funds/explore', '/funds/compare', '/funds/calculators', '/funds/'],
            keywords: [
              'explore', 'schemes', 'nav', 'amfi', 'fund report', 'category', 'direct', 'regular', 'ter', 'compare funds', 'side by side',
              'sip calculator', 'lump sum', 'goal', 'budget', 'xirr', 'mutual funds',
            ],
          },
        ],
      },
    ],
  },
  {
    key: 'research',
    label: 'Research',
    home: '/research',
    description: 'Evidence before money: backtests, the strategy lab, forecasts, the filter lab and notebooks.',
    icon: IconFlask,
    tabs: [
      {
        key: 'backtests',
        label: 'Backtests',
        home: '/research/backtests',
        requires: 'backtesting',
        // Admin pages so far: the API lets a trader read runs, but starting one is admin-only.
        // A view-only account reads the stored runs and starts none.
        pages: [
          { label: 'Backtests', to: '/research/backtests', exact: true, only: 'admin', viewer: 'show' },
          { label: 'New backtest', to: '/research/backtests/new', only: 'admin' },
          { label: 'Runs', to: '/research/backtests/runs', only: 'admin', keywords: ['backtest results'], viewer: 'show' },
          {
            label: 'Compare',
            to: '/research/backtests/compare',
            only: 'admin',
            keywords: ['compare backtests', 'side by side'],
            viewer: 'show',
          },
        ],
      },
      {
        // A strategy written in words, checked and backtested on minute data (docs/modules/strategy_lab.md).
        // Admin only, as the API is: the editor, a saved strategy and a run's report all live under it.
        key: 'strategy-lab',
        label: 'Strategy Lab',
        home: '/research/strategy-lab',
        requires: 'backtesting',
        pages: [
          {
            label: 'Strategy Lab',
            to: '/research/strategy-lab',
            only: 'admin',
            keywords: ['strategy lab', 'write a strategy', 'rules in words', 'new strategy', 'option buying backtest'],
            // The saved strategies and their reports, read; a new one, a run and a trade's chart stay the admin's.
            viewer: 'show',
          },
        ],
      },
      {
        key: 'forecasts',
        label: 'Forecasts',
        home: '/research/forecasts',
        requires: 'analysis',
        pages: [{ label: 'Forecasts', to: '/research/forecasts', only: 'admin', keywords: ['analysis', 'scoreboard'], viewer: 'show' }],
      },
      {
        key: 'lab',
        label: 'Filter lab',
        home: '/research/lab',
        requires: 'strategies',
        // Every look is a run on the desk's box: nothing for a view-only account to read.
        pages: [{ label: 'Filter lab', to: '/research/lab', viewer: 'hide' }],
      },
      {
        key: 'notebook',
        label: 'Notebook',
        home: '/research/notebook',
        requires: 'notebook',
        // A board opens full-window at /notebook/:id, outside the shell.
        pages: [{ label: 'Notebook', to: '/research/notebook', only: 'admin', keywords: ['python', 'cells', 'whiteboards', 'boards'] }],
      },
    ],
  },
  {
    // The desk's hosted language models and the agents that use them, on
    // their own (owner, 30 Sep): which models, from where, what each agent
    // does, when it ran, what it cost. After Research, before Data and
    // System: like Research it is where the owner thinks with the desk, and
    // the two after it are what the desk runs on. Admin-only throughout: the
    // provider's free tier is for development, not for serving traders.
    key: 'ai',
    label: 'AI',
    home: '/ai',
    description: 'The desk\'s AI: the models and where they come from, the agents, every call, and the assistant.',
    icon: IconChip,
    tabs: [
      {
        key: 'ai-overview',
        label: 'Overview',
        home: '/ai',
        requires: 'admin',
        // Exact: the other AI tabs live under /ai.
        pages: [{ label: 'Overview', to: '/ai', exact: true, keywords: ['ai', 'llm', 'nvidia', 'nim', 'usage', 'tokens', 'rate limit'] }],
      },
      {
        // Its own desk: its trades, the scripts it runs and every look, on one page (24 Nov 2026).
        key: 'ai-trader',
        label: 'AI Trader',
        home: '/ai/trader',
        requires: 'admin',
        pages: [{ label: 'AI Trader', to: '/ai/trader', keywords: ['ai trader', 'trades', 'practice', 'replay', 'own account', 'scripts'] }],
      },
      {
        key: 'ai-assistant',
        label: 'Assistant',
        home: '/ai/assistant',
        requires: 'admin',
        pages: [{ label: 'Assistant', to: '/ai/assistant', keywords: ['ask', 'chat', 'nemotron', 'question'] }],
      },
      {
        // What the agents read before every answer: the owner's notes and
        // corrections, and the lessons the owner approved.
        key: 'ai-memory',
        label: 'Memory',
        home: '/ai/memory',
        requires: 'admin',
        pages: [{ label: 'Memory', to: '/ai/memory', keywords: ['memory', 'learning', 'lessons', 'corrections', 'remember', 'feedback'] }],
      },
      {
        key: 'ai-agents',
        label: 'Agents',
        home: '/ai/agents',
        requires: 'admin',
        pages: [{ label: 'Agents', to: '/ai/agents', keywords: ['switch off', 'roadmap', 'planned', 'run now'] }],
      },
      {
        key: 'ai-reports',
        label: 'Reports',
        home: '/ai/reports',
        requires: 'admin',
        // What the scheduled agents wrote: trade reviews, news events, incident explanations.
        pages: [{ label: 'Reports', to: '/ai/reports', keywords: ['trade review', 'journal', 'news analyst', 'incident explainer'] }],
      },
      {
        key: 'ai-models',
        label: 'Models',
        home: '/ai/models',
        requires: 'admin',
        pages: [{ label: 'Models', to: '/ai/models', keywords: ['tiers', 'chain', 'fallback', 'catalog', 'finbert'] }],
      },
      {
        key: 'ai-calls',
        label: 'Calls',
        home: '/ai/calls',
        requires: 'admin',
        pages: [{ label: 'Calls', to: '/ai/calls', keywords: ['api calls', 'prompts', 'answers', 'fallbacks'] }],
      },
    ],
  },
  {
    // Its own workspace, not a System tab (owner, 27 Sep): what the desk
    // records and holds is a subject in itself, not plumbing.
    key: 'data',
    label: 'Data',
    home: '/data',
    description: 'What the desk records and holds: coverage, live feeds, history, instruments and mutual fund NAVs.',
    icon: IconDatabase,
    tabs: [
      {
        key: 'overview',
        label: 'Overview',
        home: '/data',
        requires: 'admin',
        // Exact: the other Data tabs live under /data.
        pages: [{ label: 'Overview', to: '/data', exact: true, keywords: ['data', 'coverage', 'inventory'] }],
      },
      {
        key: 'feeds',
        label: 'Feeds',
        home: '/data/feeds',
        requires: 'admin',
        pages: [{ label: 'Feeds', to: '/data/feeds', keywords: ['live feeds', 'ingestor', 'watchlist'] }],
      },
      {
        key: 'historical',
        label: 'Historical',
        home: '/data/historical',
        requires: 'admin',
        pages: [{ label: 'Historical', to: '/data/historical', keywords: ['backfill', 'candles'] }],
      },
      {
        key: 'instruments',
        label: 'Instruments',
        home: '/data/instruments',
        requires: 'admin',
        pages: [{ label: 'Instruments', to: '/data/instruments', keywords: ['masters', 'symbols', 'lot size'] }],
      },
      {
        // AMFI's scheme master and daily NAVs (1 Nov 2026): what is collected,
        // the sync, the backfill and the report jobs. The funds themselves
        // are read in the Mutual funds workspace (7 Dec 2026).
        key: 'mutual-funds',
        label: 'Fund data',
        home: '/data/mutual-funds',
        requires: 'admin',
        pages: [
          { label: 'Fund data', to: '/data/mutual-funds', keywords: ['mf', 'nav', 'amfi', 'backfill', 'mutual fund data', 'ter sync'] },
        ],
      },
      {
        // Play a recorded day back through the strategy runners (1 Oct): the
        // desk's own recordings, so it lives with the data they come from.
        key: 'replay',
        label: 'Replay',
        home: '/data/replay',
        requires: 'admin',
        pages: [
          { label: 'Replay', to: '/data/replay', keywords: ['market replay', 'recap', 'replay a day', 'play back', 'past day'] },
        ],
      },
    ],
  },
  {
    key: 'system',
    label: 'System',
    home: '/system',
    description: 'Is the platform behaving, and who may use it: health, incidents, the calendar, connectors, people.',
    icon: IconServer,
    tabs: [
      {
        key: 'health',
        label: 'Health',
        home: '/system',
        requires: 'admin',
        pages: [
          {
            label: 'Health',
            to: '/system',
            // Exact: the other System tabs live under /system too.
            exact: true,
            owns: ['/system/checkups'],
            keywords: ['host', 'disk', 'processes', 'checkup', 'sentinel', 'readiness'],
          },
        ],
      },
      {
        key: 'incidents',
        label: 'Incidents',
        home: '/system/incidents',
        requires: 'admin',
        pages: [{ label: 'Incidents', to: '/system/incidents', keywords: ['sentinel'] }],
      },
      {
        key: 'log',
        label: 'Log',
        home: '/system/log',
        requires: 'admin',
        pages: [
          { label: 'Log', to: '/system/log', keywords: ['activity', 'audit', 'alerts', 'deploys', 'deployments', 'risk events'] },
        ],
      },
      {
        key: 'calendar',
        label: 'Calendar',
        home: '/system/calendar',
        requires: 'admin',
        pages: [{ label: 'Calendar', to: '/system/calendar', keywords: ['holidays', 'market calendar'] }],
      },
      {
        key: 'connectors',
        label: 'Connectors',
        home: '/system/connectors',
        requires: 'admin',
        pages: [{ label: 'Connectors', to: '/system/connectors', keywords: ['brokers', 'dhan', 'fyers', 'sign in', 'server ip', 'static ip', 'ip address'] }],
      },
      {
        key: 'people',
        label: 'People',
        home: '/system/people',
        requires: 'admin',
        pages: [{ label: 'People', to: '/system/people', keywords: ['users', 'grants', 'packages', 'invites'] }],
      },
    ],
  },
]

/** A page outside the workspaces, reached from the avatar menu (traders only: an admin has no account page). */
export const ACCOUNT_PAGE = { label: 'Account', to: '/account' } as const
/** Where the router sends a user who may not open a page (RequireRole). */
export const FORBIDDEN_PAGE = { label: 'Not permitted', to: '/forbidden' } as const
/** What a route no page claims is called. */
export const NOT_FOUND_LABEL = 'Page not found'

// ---------- who sees what -----------------------------------------------------

export interface Access {
  isAdmin: boolean
  /** A view-only account: a trader's console with every grant, the research marked for it, nothing that only writes. */
  isViewer: boolean
  /**
   * The grants the user holds, or null when the API did not say. /me does not
   * carry grants yet; until it does a grant-gated tab stays visible, as it was
   * in the sidebar, and its page shows the API's refusal. Not knowing is not
   * the same as knowing the grant is missing.
   */
  grants: ReadonlySet<string> | null
}

/** The console-side view of a user's rights. Admins hold every module by role; a Viewer's /me names its own. */
export function accessFor(user: Pick<MeResponse, 'role' | 'moduleGrants'> | null): Access {
  const isAdmin = user?.role === 'Admin'
  const isViewer = user?.role === 'Viewer'
  const grants = user?.moduleGrants
  return { isAdmin, isViewer, grants: isAdmin ? null : Array.isArray(grants) ? new Set(grants) : null }
}

export function allows(access: Access, requirement: Requirement | undefined): boolean {
  if (!requirement) return true
  if (access.isAdmin) return true
  if (requirement === 'admin') return false
  return access.grants === null || access.grants.has(requirement)
}

/** A page as one user sees it. */
export interface NavPage {
  label: string
  to: string
  exact: boolean
  owns: readonly string[]
  keywords: readonly string[]
  tab: TabDef
  workspace: WorkspaceKey
}

export interface NavWorkspace {
  key: WorkspaceKey
  label: string
  icon: ComponentType<SVGProps<SVGSVGElement>>
  /** Where a click on the workspace goes. */
  to: string
  /** The pages it shows, in order; `tab.key` changes mark the group boundaries. */
  pages: NavPage[]
}

/**
 * Whether a page is part of this user's console: its tab's requirement, and its console when only one has it. A
 * Viewer has the trader's console, with the pages marked for it and without the ones marked against it.
 */
function shows(access: Access, tab: TabDef, page: PageDef): boolean {
  if (!allows(access, tab.requires)) return false
  if (access.isViewer && page.viewer) return page.viewer === 'show'
  return !page.only || page.only === (access.isAdmin ? 'admin' : 'trader')
}

/** The registry as a nav, keeping the pages `keep` says to. */
function collect(keep: (tab: TabDef, page: PageDef) => boolean): NavWorkspace[] {
  return WORKSPACES.flatMap((ws) => {
    const pages = ws.tabs.flatMap((tab) =>
      tab.pages
        .filter((p) => keep(tab, p))
        .map((p) => ({ label: p.label, to: p.to, exact: p.exact ?? false, owns: p.owns ?? [], keywords: p.keywords ?? [], tab, workspace: ws.key })),
    )
    if (pages.length === 0) return []
    const landing = pages.find((p) => p.tab.key === ws.landing) ?? pages[0]
    return [{ key: ws.key, label: ws.label, icon: ws.icon, to: landing.to, pages }]
  })
}

/**
 * The workspaces and pages this user can reach. A tab with no page left and a
 * workspace with no tab left are dropped, never shown empty.
 */
export function navFor(access: Access): NavWorkspace[] {
  return collect((tab, page) => shows(access, tab, page))
}

/** Where a view-only account lands: Mutual funds → Start here, the part of the console made for someone who is not trading. */
export const VIEWER_HOME = '/funds'

/**
 * Where a signed-in user lands (after signing in, or on /login with a
 * session): the first workspace they can reach. Today for an admin, the Desk
 * for a trader, who has no Today, and Mutual funds → Start here for a
 * view-only account, whose Desk would only show buttons that are off.
 */
export function homeFor(user: Pick<MeResponse, 'role' | 'moduleGrants'> | null): string {
  const access = accessFor(user)
  const nav = navFor(access)
  if (access.isViewer && nav.some((w) => w.to === VIEWER_HOME)) return VIEWER_HOME
  return nav[0]?.to ?? '/desk'
}

/**
 * Where the sign-in page sends someone once they are in: back to the place a
 * guard remembered in the navigation state (`{ from: location }`: RequireAuth
 * for the console, the Ira app's own gate for /ira), with its search and hash,
 * so /markets/chart?symbol=NIFTY or /ira survives the detour. Null when nothing
 * was remembered: then it is their home.
 */
export function returnTarget(state: unknown): string | null {
  const from = (state as { from?: { pathname?: unknown; search?: unknown; hash?: unknown } } | null)?.from
  if (!from || typeof from.pathname !== 'string' || !from.pathname.startsWith('/')) return null
  // Only a path on this site: never "//elsewhere.example" from a crafted state.
  if (from.pathname.startsWith('//')) return null
  return `${from.pathname}${typeof from.search === 'string' ? from.search : ''}${typeof from.hash === 'string' ? from.hash : ''}`
}

/** Every page of every console, for naming a route this user has no tab for. */
const EVERY_PAGE: readonly NavWorkspace[] = collect(() => true)

/** Whether `path` is `prefix` or a route under it, on a segment boundary. */
function under(path: string, prefix: string): boolean {
  return path === prefix || path.startsWith(prefix.endsWith('/') ? prefix : `${prefix}/`)
}

/**
 * The workspace and page the current URL belongs to: the longest matching
 * page URL or owned prefix wins, so /research/backtests/runs beats
 * /research/backtests and a run's page lights up the tab it belongs to.
 * Null for a route no visible page claims (the account page, say).
 */
export function locate(pathname: string, nav: readonly NavWorkspace[]): { workspace: NavWorkspace; page: NavPage } | null {
  const path = pathname.length > 1 ? pathname.replace(/\/+$/, '') : pathname
  let best: { workspace: NavWorkspace; page: NavPage; length: number } | null = null
  for (const workspace of nav) {
    for (const page of workspace.pages) {
      const base = page.to.split('?')[0]
      const candidates = page.exact ? page.owns : [base, ...page.owns]
      const length = Math.max(
        page.exact && path === base ? base.length : -1,
        ...candidates.map((prefix) => (under(path, prefix) ? prefix.length : -1)),
      )
      if (length >= 0 && (!best || length > best.length)) best = { workspace, page, length }
    }
  }
  return best ? { workspace: best.workspace, page: best.page } : null
}

/** What a route is called: the page's word, and its workspace when that adds something. */
export interface RouteName {
  /** "Runs", "Account", "Page not found". */
  page: string
  /** "Trade"; absent for the Desk (whose page and workspace share a name) and for pages outside the workspaces. */
  workspace?: string
}

/**
 * The one name a route goes by, for the tab strip's title, the browser tab
 * and any page heading the shell draws. This user's nav first; then the whole
 * registry, so a page the user has no tab for (a grant the API will refuse)
 * is still called what it is rather than "not found"; then the pages outside
 * the workspaces; and "Page not found" only for a route no page claims,
 * which is the router's fallback.
 */
export function nameRoute(pathname: string, nav: readonly NavWorkspace[]): RouteName {
  const hit = locate(pathname, nav) ?? locate(pathname, EVERY_PAGE)
  if (hit) return hit.page.label === hit.workspace.label ? { page: hit.page.label } : { page: hit.page.label, workspace: hit.workspace.label }
  const path = pathname.length > 1 ? pathname.replace(/\/+$/, '') : pathname
  if (path === ACCOUNT_PAGE.to) return { page: ACCOUNT_PAGE.label }
  if (path === FORBIDDEN_PAGE.to) return { page: FORBIDDEN_PAGE.label }
  return { page: NOT_FOUND_LABEL }
}

/** "Runs · Trade", "Desk", "Account": one line for the strip and the browser tab. */
export function routeTitle(name: RouteName): string {
  return name.workspace ? `${name.page} · ${name.workspace}` : name.page
}

/**
 * A workspace's pages grouped by the tab they share, in order. Most groups
 * are one page; the strip brackets the few that are more (the Backtests tab).
 */
export function tabGroups(pages: readonly NavPage[]): NavPage[][] {
  const groups: NavPage[][] = []
  for (const page of pages) {
    const last = groups[groups.length - 1]
    if (last && last[0].tab.key === page.tab.key) last.push(page)
    else groups.push([page])
  }
  return groups
}
