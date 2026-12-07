import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { describe, expect, it } from 'vitest'

import { exploreQuery, readExploreState, type MutualFundExplore, type MutualFundNavResponse } from '../../lib/mutualFunds'
import { FundsCalculatorsPage } from './FundsCalculatorsPage'
import { FundsExplorerPage } from './FundsExplorerPage'
import { FundsToolsPage } from './FundsToolsPage'
import { StartHerePage } from './StartHerePage'
import { MF_NOT_ADVICE_LINE, MF_RISK_LINE } from './FundsDisclaimer'

/** The page as the server renders it, with the API's answers already in the cache. */
function render(path: string, route: string, page: ReactElement, seed: (client: QueryClient) => void): string {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  seed(client)
  return renderToStaticMarkup(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path={route} element={page} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

const explore: MutualFundExplore = {
  asOf: '2026-12-04',
  computedUtc: '2026-12-04T18:20:00Z',
  total: 2,
  skip: 0,
  take: 50,
  sort: 'name',
  dir: 'asc',
  categories: [{ key: 'equity|large cap fund', label: 'Large Cap Fund (open-ended)', schemes: 2 }],
  notes: ['A rank is the place by past return. Sorting is a choice of column, not a recommendation.'],
  rows: [
    {
      schemeCode: 120716,
      schemeName: 'Steady Large Cap Fund - Direct Plan - Growth',
      amc: 'Steady Mutual Fund',
      category: 'Large Cap Fund (open-ended)',
      categoryKey: 'equity|large cap fund',
      plan: 'direct',
      option: 'growth',
      lastNav: 101.2345,
      lastNavDate: '2026-12-04',
      return1yPct: 7.38,
      return3yPct: 12.5,
      return5yPct: null,
      return10yPct: null,
      rank1y: 4,
      peers1y: 31,
      rank3y: 2,
      peers3y: 28,
      rank5y: null,
      peers5y: null,
      rank10y: null,
      peers10y: null,
      volatilityPct: 13.2,
      volatilityYears: 3,
      terPct: 0.58,
      terDate: '2026-12-01',
      missing: null,
      navNote: "AMFI's NAV went from ₹21.2423 on 30 Jun 2017 to ₹2,124.9916 on 2 Jul 2017 (×100.04): the unit's face value changed.",
    },
    {
      schemeCode: 120717,
      schemeName: 'Steady Large Cap Fund - Direct Plan - IDCW',
      amc: 'Steady Mutual Fund',
      category: 'Large Cap Fund (open-ended)',
      categoryKey: 'equity|large cap fund',
      plan: 'direct',
      option: 'idcw',
      lastNav: 21.5,
      lastNavDate: '2026-12-04',
      return1yPct: null,
      return3yPct: null,
      return5yPct: null,
      return10yPct: null,
      rank1y: null,
      peers1y: null,
      rank3y: null,
      peers3y: null,
      rank5y: null,
      peers5y: null,
      rank10y: null,
      peers10y: null,
      volatilityPct: null,
      volatilityYears: null,
      terPct: null,
      terDate: null,
      missing: "An IDCW option's NAV falls by each payout.",
      navNote: null,
    },
  ],
}

function navs(): MutualFundNavResponse {
  const rows: { date: string; nav: number }[] = []
  for (let t = Date.parse('2019-01-01T00:00:00Z'); t <= Date.parse('2026-12-04T00:00:00Z'); t += 86_400_000) {
    const d = new Date(t)
    if (d.getUTCDay() === 0 || d.getUTCDay() === 6) continue
    rows.push({ date: d.toISOString().slice(0, 10), nav: 10 * Math.pow(1.1, (t - Date.parse('2019-01-01T00:00:00Z')) / 86_400_000 / 365) })
  }
  return {
    scheme: {
      schemeCode: 120716,
      schemeName: 'Steady Large Cap Fund - Direct Plan - Growth',
      amc: 'Steady Mutual Fund',
      category: 'Equity Scheme - Large Cap Fund',
      plan: 'direct',
      option: 'growth',
      optionLabel: 'Growth',
      isinGrowth: null,
      isinReinvest: null,
      firstNavDate: rows[0].date,
      lastNavDate: rows[rows.length - 1].date,
      lastNav: rows[rows.length - 1].nav,
      isActive: true,
    },
    from: null,
    to: null,
    rows,
    jumps: [],
  }
}

describe('the Mutual funds pages', () => {
  it('shows the explorer with its figures, the reasons for blank rows and both legal lines', () => {
    const html = render('/funds', '/funds', <FundsExplorerPage />, (c) =>
      c.setQueryData(['mutualFunds', 'explore', exploreQuery(readExploreState(new URLSearchParams('')))], explore),
    )
    expect(html).toContain('Figures to 4 Dec 2026')
    expect(html).toContain('href="/funds/120716"')
    expect(html).toContain('+7.38%')
    expect(html).toContain('4th of 31')
    expect(html).toContain('0.58%')
    expect(html).toContain('Rows 1–2 of 2')
    expect(html).toContain('An IDCW option&#x27;s NAV falls by each payout.')
    expect(html).toContain('A NAV jump: see below the table')
    expect(html).toContain('the unit&#x27;s face value changed')
    expect(html).toContain(MF_RISK_LINE)
    expect(html).toContain(MF_NOT_ADVICE_LINE)
  })

  it('works a ₹10,000 SIP out on the scheme picked in the address, five years back from its last NAV', () => {
    const html = render('/funds/calculators?code=120716', '/funds/calculators', <FundsCalculatorsPage />, (c) =>
      c.setQueryData(['mutualFunds', 'nav', 120716], navs()),
    )
    expect(html).toContain('Steady Large Cap Fund - Direct Plan - Growth')
    // 4 Dec 2021 is a Saturday: the first instalment is on Monday the 6th.
    expect(html).toContain('₹10,000 on the 4th of each month from 6 Dec 2021: 61 instalments, ₹6,10,000 in all')
    expect(html).toContain('XIRR, a year')
    expect(html).toContain('10.00%')
    expect(html).toContain('Goal: the monthly SIP a target needs')
    expect(html).toContain('Budget: what a month leaves')
    expect(html).toContain(MF_RISK_LINE)
    expect(html).toContain(MF_NOT_ADVICE_LINE)
  })

  it('opens Start here on its first question, in English, with both legal lines', () => {
    const html = render('/funds', '/funds', <StartHerePage />, () => {})
    expect(html).toContain('Start here')
    expect(html).toContain('Question 1 of 5')
    expect(html).toContain('How much money comes into your bank each month?')
    expect(html).toContain('aria-pressed="true">English</button>')
    expect(html).toContain('Hinglish')
    expect(html).toContain('Next</button>')
    expect(html).not.toContain('Back</button>')
    expect(html).toContain(MF_RISK_LINE)
    expect(html).toContain(MF_NOT_ADVICE_LINE)
  })

  it('does not ask its questions at an old explorer address', () => {
    expect(render('/funds?search=nifty', '/funds', <StartHerePage />, () => {})).not.toContain('Question 1 of 5')
  })

  it('lists the other tools, each one a link', () => {
    const html = render('/funds/tools', '/funds/tools', <FundsToolsPage />, () => {})
    expect(html).toContain('href="/funds"')
    expect(html).toContain('href="/funds/explore"')
    expect(html).toContain('href="/funds/calculators"')
    expect(html).toContain('href="/funds/calculators#goal"')
    expect(html).toContain('href="/funds/calculators#budget"')
    expect(html).toContain(MF_RISK_LINE)
  })

  it('asks for a scheme before anything is worked out', () => {
    const html = render('/funds/calculators', '/funds/calculators', <FundsCalculatorsPage />, () => {})
    expect(html).toContain('Type at least two characters')
    expect(html).toContain(MF_RISK_LINE)
  })
})
