import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { describe, expect, it } from 'vitest'

import {
  exploreQuery,
  lowestCostQuery,
  readExploreState,
  type MutualFundExplore,
  type MutualFundNavResponse,
  type MutualFundTypeFund,
  type MutualFundTypeFunds,
  type MutualFundTypeStats,
  type MutualFundTypes,
} from '../../lib/mutualFunds'
import { report as fundReport } from '../../lib/mutualFunds.fixture'
import { planFor, planInputOf, startHereState, type Answers } from '../../lib/startHere'
import { START_TEXT } from '../../lib/startHereText'
import { EXAMPLE_SCHEME, FundsCalculatorsPage } from './FundsCalculatorsPage'
import { FundsExplorerPage } from './FundsExplorerPage'
import { FundsToolsPage } from './FundsToolsPage'
import { FundTypeCard } from './FundTypeCard'
import { FundTypesPage } from './FundTypesPage'
import { MutualFundComparePage } from './MutualFundComparePage'
import { MutualFundReportPage } from './MutualFundReportPage'
import { StartHerePage } from './StartHerePage'
import { PlanView } from './StartHerePlan'
import { MF_NOT_ADVICE_LINE, MF_RISK_LINE } from './FundsDisclaimer'

/** The page as the server renders it, with the API's answers already in the cache; a path may carry a link's state. */
function render(
  path: string | { pathname: string; state: unknown },
  route: string,
  page: ReactElement,
  seed: (client: QueryClient) => void,
): string {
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
  types: [
    {
      id: 'liquid',
      name: 'Liquid Fund',
      family: 'debt',
      forBeginners: true,
      schemes: 3,
      amfiNames: ['Debt Scheme - Liquid Fund (open-ended)', 'Income/Debt Oriented Schemes - Liquid Fund (open-ended)'],
    },
    { id: 'large-cap', name: 'Large Cap Fund', family: 'equity', forBeginners: true, schemes: 2, amfiNames: ['Equity Scheme - Large Cap Fund (open-ended)'] },
  ],
  notes: ['A rank is the place by past return. Sorting is a choice of column, not a recommendation.'],
  rows: [
    {
      schemeCode: 120716,
      schemeName: 'Steady Large Cap Fund - Direct Plan - Growth',
      amc: 'Steady Mutual Fund',
      category: 'Large Cap Fund (open-ended)',
      categoryKey: 'equity|large cap fund',
      typeId: 'large-cap',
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
      typeId: 'large-cap',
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

  it('opens the explorer on direct growth funds with figures, in plain words, the rest a click away', () => {
    const state = readExploreState(new URLSearchParams(''))
    expect(exploreQuery(state)).toBe('plan=direct&option=growth&fullHistory=true&sort=name&dir=asc&skip=0&take=50')
    const html = render('/funds/explore', '/funds/explore', <FundsExplorerPage />, (c) =>
      c.setQueryData(['mutualFunds', 'explore', exploreQuery(state)], { ...explore, shortHistory: 312, shortHistoryHidden: true }),
    )
    expect(html).toMatch(/aria-pressed="true"[^>]*>Direct</)
    expect(html).toMatch(/aria-pressed="true"[^>]*>Growth</)
    expect(html).toContain('<b>Direct</b>: bought straight from the fund house, lower yearly cost. <b>Regular</b>: through an agent, paid out of your')
    expect(html).toContain('<b>Growth</b>: profits stay invested. <b>IDCW</b>: part is paid out now and then.')
    expect(html).toContain('Show funds with too little history')
    expect(html).toContain('312 funds with less than a year of NAVs or not in the nightly ranking, left out')
    expect(html).not.toMatch(/type="checkbox" checked=""[^>]*\/>\s*<span>Show funds/)
    // The plain words lead each header; the term stays in brackets and in the tooltip.
    for (const header of ['Avg yearly growth', 'Ups and downs (volatility)', 'Yearly cost (TER)', 'Price of 1 unit (NAV)']) expect(html).toContain(header)
    expect(html).toContain('title="TER, the total expense ratio')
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
    expect(html).toContain('Question 1 of 6')
    expect(html).toContain('How much money comes into your bank each month?')
    expect(html).toContain('aria-pressed="true">English</button>')
    expect(html).toContain('Hinglish')
    expect(html).toContain('Next</button>')
    expect(html).not.toContain('Back</button>')
    expect(html).toContain(MF_RISK_LINE)
    expect(html).toContain(MF_NOT_ADVICE_LINE)
  })

  it('does not ask its questions at an old explorer address', () => {
    expect(render('/funds?search=nifty', '/funds', <StartHerePage />, () => {})).not.toContain('Question 1 of 6')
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

  it('asks for a scheme once the example is left', () => {
    const html = render('/funds/calculators?code=', '/funds/calculators', <FundsCalculatorsPage />, () => {})
    expect(html).toContain('Type at least two characters')
    expect(html).toContain(MF_RISK_LINE)
  })

  it('offers Compare a search to add a fund and an example to start from, the lowest-cost funds with a TER', () => {
    const cheapest: MutualFundExplore = {
      ...explore,
      rows: [
        { ...explore.rows[0], schemeCode: 1001, typeId: 'index-nifty-50', terPct: 0.1 },
        { ...explore.rows[0], schemeCode: 1002, typeId: 'index-nifty-50', terPct: 0.12 },
        { ...explore.rows[0], schemeCode: 1003, typeId: 'index-nifty-50', terPct: null },
      ],
    }
    const html = render('/funds/compare', '/funds/compare', <MutualFundComparePage />, (c) =>
      c.setQueryData(['mutualFunds', 'explore', lowestCostQuery('index-nifty-50', 3)], cheapest),
    )
    expect(html).toContain('Add a fund')
    expect(html).toContain('No schemes picked yet.')
    expect(html).toContain('placeholder="Scheme name, AMC, scheme code or ISIN…"')
    // A fund without a TER is not one of "the lowest-cost".
    expect(html).toContain('<a href="/funds/compare?codes=1001,1002" data-discover="true">the 2 lowest-cost Nifty 50 index funds</a>')
    expect(html).toContain(MF_NOT_ADVICE_LINE)

    // Before the list answers, the example opens the explorer sorted the same way.
    const waiting = render('/funds/compare?codes=120716', '/funds/compare', <MutualFundComparePage />, () => {})
    expect(waiting).toContain('Scheme 120716 is picked; one more is needed.')
    expect(waiting).toContain('href="/funds/explore?type=index-nifty-50&amp;sort=ter&amp;dir=asc"')
  })

  it('puts the In short rows first in Compare', () => {
    const funds = [fundReport(120716, { typeId: 'large-cap' }), fundReport(100822, { typeId: 'large-cap' })]
    const html = render('/funds/compare?codes=120716,100822', '/funds/compare', <MutualFundComparePage />, (c) =>
      c.setQueryData(['mutualFunds', 'compare', '120716,100822'], { asOf: '2026-10-30', funds, notes: [], disclaimer: 'The API’s own disclaimer.' }),
    )
    const at = (text: string) => {
      const i = html.indexOf(text)
      expect(i, text).toBeGreaterThan(-1)
      return i
    }
    expect(at('>In short<')).toBeLessThan(at('>CAGR<'))
    expect(at('₹1,00,000 at the deepest fall')).toBeLessThan(at('>CAGR<'))
    expect(html).toContain('₹61,800')
    expect(html).not.toContain('Add a fund')
    // One disclaimer, the footer: the API's own sentence is not repeated above it.
    expect(html.match(/class="mf-disclaimer\b/g)).toHaveLength(1)
    expect(html).not.toContain('The API’s own disclaimer.')
  })

  it('tells a young fund’s deepest fall beside the fall its type had before its NAVs start, in Compare and in its report', () => {
    const late = fundReport(149039, {
      typeId: 'index-nifty-50',
      scheme: { ...fundReport(149039).scheme, schemeName: 'Navi Nifty 50 Index Fund', firstNavDate: '2021-07-16', optionLabel: 'GROWTH Option' },
      history: { ...fundReport(149039).history, firstDate: '2021-07-16' },
      risk: { ...fundReport(149039).risk, drawdowns: [fundReport(149039).risk.drawdowns[0]] },
    })
    const early = fundReport(118482, { typeId: 'index-nifty-50' })
    const types = (c: QueryClient) => c.setQueryData(['mutualFunds', 'types'], fundTypes)
    const compare = render('/funds/compare?codes=149039,118482', '/funds/compare', <MutualFundComparePage />, (c) => {
      c.setQueryData(['mutualFunds', 'compare', '149039,118482'], { asOf: '2026-10-30', funds: [late, early], notes: [], disclaimer: '' })
      types(c)
    })
    // The type's typical fall in the fixture: −37.948% from 14 Jan 2020 to 23 Mar 2020.
    expect(compare).toContain(
      '<span class="cell-sub mf-cell-note">Its NAVs start on 16 Jul 2021, after a typical fund of its type fell from ₹1,00,000 to about ₹62,100 (Jan 2020 to Mar 2020).</span>',
    )
    expect(compare).toContain('Read with these')
    expect(compare).toContain('The deepest falls cover different dates: the NAVs of Navi Nifty 50 Index Fund (from 16 Jul 2021) start after')
    // AMFI's "GROWTH Option" reads Growth, as everywhere else.
    expect(compare).not.toContain('GROWTH Option')

    const page = render('/funds/149039', '/funds/:code', <MutualFundReportPage />, (c) => {
      c.setQueryData(['mutualFunds', 'report', 149039, null], late)
      types(c)
    })
    expect(page).toContain('after a typical fund of its type fell from ₹1,00,000 to about ₹62,100 (Jan 2020 to Mar 2020).')
    expect(page).not.toContain('GROWTH Option')
    expect(page).toMatch(/Direct · Growth/)
  })

  it('opens a fund report on its In short box, with the ratios folded away under Detailed figures', () => {
    const html = render('/funds/120716', '/funds/:code', <MutualFundReportPage />, (c) =>
      c.setQueryData(['mutualFunds', 'report', 120716, null], fundReport(120716, { typeId: 'large-cap' })),
    )
    const at = (text: string) => {
      const i = html.indexOf(text)
      expect(i, text).toBeGreaterThan(-1)
      return i
    }
    expect(at('In short')).toBeLessThan(at('Trailing returns'))
    expect(html).toContain('Large cap fund, usual risk very high.')
    expect(html).toContain('₹1,00,000 in it on 17 Jan 2020 showed as ₹61,800 on 23 Mar 2020')
    expect(html).toContain('href="/funds/types#large-cap"')
    // Folded: a details element without the open attribute, holding the ratios.
    expect(html).toMatch(/<details class="mf-details"><summary>Detailed figures/)
    expect(at('<details class="mf-details">')).toBeLessThan(at('Return for the ups and downs'))
    expect(at('Return for the ups and downs')).toBeLessThan(at('</details>'))
    expect(html).not.toContain('In plain words')
    expect(html).toContain(MF_NOT_ADVICE_LINE)
    expect(html.match(/class="mf-disclaimer\b/g)).toHaveLength(1)
    expect(html).not.toContain('not promised')
  })
})

// ---------- Start here's plan, as the server renders it with the API's answers in the cache ----------

function typeStats(over: Partial<MutualFundTypeStats>): MutualFundTypeStats {
  return {
    funds: 26,
    median1yPct: 9.1,
    funds1y: 26,
    median3yPct: 12.2,
    funds3y: 24,
    median5yPct: 9.55,
    funds5y: 20,
    median10yPct: 13.24,
    funds10y: 12,
    quartile1_5yPct: 9.2,
    quartile3_5yPct: 9.9,
    medianVolatilityPct: 15,
    worstFallPct: -37.95,
    worstFallFunds: 9,
    worstFallFrom: '2016-01-01',
    worstFallAliveBefore: '2019-07-01',
    quartile1_10yPct: 12.8,
    quartile3_10yPct: 13.5,
    typicalFall: null,
    worstYearPct: null,
    worstYearFunds: 0,
    worstYearStart: null,
    worstYearEnd: null,
    ...over,
  }
}

const fundTypes: MutualFundTypes = {
  asOf: '2026-12-04',
  computedUtc: '2026-12-04T18:20:00Z',
  notes: [],
  types: [
    {
      id: 'liquid',
      name: 'Liquid fund',
      family: 'debt',
      forBeginners: true,
      stats: typeStats({
        median5yPct: 6.47,
        median10yPct: 6.1,
        quartile1_5yPct: 6.3,
        quartile3_5yPct: 6.6,
        quartile1_10yPct: 6.06,
        quartile3_10yPct: 6.08,
        worstFallPct: -0.16,
        typicalFall: { schemeCode: 101, schemeName: 'Steady Liquid Fund', fallPct: -0.16, peak: '2019-06-03', trough: '2019-06-05', recovered: '2019-06-20' },
      }),
    },
    {
      id: 'index-nifty-50',
      name: 'Nifty 50 index fund',
      family: 'equity',
      forBeginners: true,
      stats: typeStats({
        typicalFall: { schemeCode: 201, schemeName: 'Steady Nifty 50', fallPct: -37.948, peak: '2020-01-14', trough: '2020-03-23', recovered: '2020-11-05' },
      }),
    },
  ],
}

function typeFund(code: number, name: string, terPct: number, firstNavDate: string): MutualFundTypeFund {
  return { schemeCode: code, schemeName: name, amc: 'Steady Mutual Fund', terPct, terDate: '2026-12-01', return5yPct: 9.4, firstNavDate, ageYears: 7 }
}

const typeFunds: Record<string, MutualFundTypeFunds> = {
  liquid: {
    typeId: 'liquid',
    asOf: '2026-12-04',
    rule: 'Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first',
    funds: 46,
    matching: 30,
    rows: [typeFund(101, 'STEADY LIQUID FUND - DIRECT PLAN - GROWTH', 0.1, '2013-01-01')],
  },
  'index-nifty-50': {
    typeId: 'index-nifty-50',
    asOf: '2026-12-04',
    rule: 'Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first',
    funds: 26,
    matching: 14,
    rows: [
      typeFund(201, 'Steady Nifty 50 Index Fund - Direct Plan - Growth', 0.1, '2019-01-01'),
      typeFund(202, 'Other Nifty 50 Index Fund - Direct Plan - Growth', 0.2, '2019-01-01'),
    ],
  },
}

/** A NAV of ₹10 every weekday from `from` to 4 Dec 2026: the replay's value is then what was put in. */
function steadyNavs(code: number, from: string): MutualFundNavResponse {
  const base = navs()
  const rows: { date: string; nav: number }[] = []
  for (let t = Date.parse(`${from}T00:00:00Z`); t <= Date.parse('2026-12-04T00:00:00Z'); t += 86_400_000) {
    const d = new Date(t)
    if (d.getUTCDay() !== 0 && d.getUTCDay() !== 6) rows.push({ date: d.toISOString().slice(0, 10), nav: 10 })
  }
  return { ...base, scheme: { ...base.scheme, schemeCode: code, firstNavDate: rows[0].date }, rows }
}

const WORKED: Answers = { income: 50_000, spending: 35_000, debt: 'no', emergency: 'none', kept: null, horizon: '5y-plus', reaction: 'wait' }

function renderPlan(a: Answers, lang: 'en' | 'hi' = 'en'): string {
  const input = planInputOf(a)
  const result = input && planFor(input)
  const t = START_TEXT[lang]
  const view = <PlanView t={t} answers={a} set={() => {}} plan={result?.kind === 'plan' ? result : null} onBack={() => {}} onAgain={() => {}} />
  return render('/funds', '/funds', view, (c) => {
    c.setQueryData(['mutualFunds', 'types'], fundTypes)
    for (const [id, d] of Object.entries(typeFunds)) c.setQueryData(['mutualFunds', 'typeFunds', id, 5], d)
    c.setQueryData(['mutualFunds', 'nav', 101], steadyNavs(101, '2013-01-01'))
    c.setQueryData(['mutualFunds', 'nav', 201], steadyNavs(201, '2019-01-01'))
  })
}

describe("Start here's plan", () => {
  it('shows the answers as chips and the monthly lines', () => {
    const html = renderPlan(WORKED)
    expect(html).toContain('Salary ₹50,000')
    expect(html).toContain('Need it: 5+ years')
    expect(html).toContain('After a fall: wait')
    expect(html).toContain('₹6,000 every month → Liquid fund (your emergency money), until it reaches ₹2,10,000, about 35 months.')
    expect(html).toContain('₹6,000 every month → Nifty 50 index fund.')
    expect(html).toContain('After that, put the full ₹12,000 in the Nifty 50 index fund.')
    expect(html).toContain('₹3,000 every month stays in your bank')
    expect(html).not.toContain('Pay this off first')
  })

  it('takes every risk and return sentence from the type’s past figures', () => {
    const html = renderPlan(WORKED)
    expect(html).toContain('From Jan 2020 to Mar 2020, a typical fund of this type fell from ₹1,00,000 to ₹62,052. It was back by Nov 2020.')
    expect(html).toContain('The middle half of the funds grew between 9.2% and 9.9% a year over the last 5 years.')
    expect(html).toContain('The middle half of the funds grew between 12.8% and 13.5% a year over the last 10 years.')
    expect(html).toContain('the funds listed here cost 0.10% to 0.20% a year')
    expect(html).toContain('back at its old high 8 months after the low')
    expect(html).toContain('over 10 years its middle fund grew 6.1% a year, against 13.2% for a Nifty 50 index fund.')
    // The middle fund's fall, the same figure the type's own section gives; the rupee story is the typical fund's.
    expect(html).toContain('Since 2016 the biggest fall of its middle fund was −0.2%.')
    expect(html).toContain('In Jun 2019, a typical fund of this type fell from ₹1,00,000 to ₹99,840. It was back 15 days later.')
    // Two places when one would make both ends the same.
    expect(html).toContain('The middle half of the funds grew between 6.06% and 6.08% a year over the last 10 years.')
    expect(html).toContain('Its biggest fall from a high since January 2016: −38.0%.')
    // An all-capitals AMFI name is tidied.
    expect(html).toContain('Steady Liquid Fund - Direct Plan - Growth')
  })

  it('replays the plan on past NAVs, and says when no listed fund is old enough', () => {
    const html = renderPlan(WORKED)
    // 60 instalments, the last in December 2026, like the fund report: 1 Jan 2022 is a Saturday, so the first is on 3 Jan.
    expect(html).toContain('Started 5 years ago (3 Jan 2022)')
    // 60 months of ₹12,000 at a steady NAV.
    expect(html).toContain('Put in ₹7,20,000; worth ₹7,20,000 on 4 Dec 2026.')
    expect(html).toContain('It was never worth less than what had been put in by then.')
    expect(html).toContain('Started 10 years ago (1 Jan 2017)')
    expect(html).toContain('No listed fund of this type has 10 years of prices.')
    expect(html).toContain('The money that goes into the Nifty 50 index fund could be about')
  })

  it('puts a costly loan first and the plan after it', () => {
    const html = renderPlan({ ...WORKED, debt: 'yes' })
    expect(html).toContain('Pay this off first. It costs 18–40% a year, more than any fund has grown.')
    expect(html).toContain('The fastest-growing type here, Nifty 50 index fund, grew 13.2% a year over 10 years (its middle fund).')
    expect(html).toContain('₹9,600 every month → your credit card bill or personal loan, until it is cleared.')
    expect(html).toContain('₹2,400 every month → Liquid fund, a small start on your emergency money.')
    expect(html).toContain('After the loan is cleared:')
    expect(html).toContain('Until the loan is cleared, pay it each month first')
    expect(html).toContain('Costly loan: yes')
    // The bank's share holds during the loan too, so it is with the first lines.
    expect(html.indexOf('stays in your bank')).toBeLessThan(html.indexOf('After the loan is cleared:'))
    expect(html).toContain('This is the plan for after the loan is cleared.')
  })

  it('keeps a goal within a year in one liquid line, without the "after a fall" chip', () => {
    const html = renderPlan({ ...WORKED, horizon: 'within-1y', reaction: null })
    expect(html).toContain('₹12,000 every month → Liquid fund. It keeps your emergency money and the money you need within a year in one place.')
    expect(html).not.toContain('After a fall:')
    expect(html).toContain('Funds used: Steady Liquid Fund - Direct Plan - Growth.')
  })

  it('does not say "after that" when the emergency money is still filling at the goal’s date', () => {
    // 1–3 years (2 years) while the emergency money takes 35 months.
    const html = renderPlan({ ...WORKED, horizon: '1-3y', reaction: null })
    expect(html).toContain('₹6,000 every month → Short duration debt fund.')
    expect(html).toContain('Your emergency money will still be filling when this goal comes due; when the goal is done, start a new plan.')
    expect(html).not.toContain('After that, put the full')
    expect(renderPlan({ ...WORKED, horizon: '1-3y', reaction: null }, 'hi')).toContain('goal poora hone ke baad naya plan banaiye.')
  })

  it('opens the answer a change made necessary', () => {
    const html = renderPlan({ ...WORKED, emergency: 'some', kept: null })
    expect(html).toContain('One more answer and your plan is ready:')
    expect(html).toContain('About how much is kept aside?')
    expect(html).not.toContain('every month →')
  })

  it('stops kindly when too little is left, with three ways to free up money', () => {
    const html = renderPlan({ ...WORKED, spending: 49_600 })
    expect(html).toContain('About ₹400 is left each month.')
    expect(html).toContain('Write down every rupee you spend for one month.')
    expect(html).not.toContain('Need it:')
  })

  it('shows the plan in Hinglish', () => {
    const html = renderPlan(WORKED, 'hi')
    expect(html).toContain('Aapka plan')
    expect(html).toContain('Kab chahiye: 5+ saal')
    expect(html).toContain('Jan 2020 se Mar 2020 ke beech is type ka ek aam fund ₹1,00,000 se girkar ₹62,052 par aa gaya. Nov 2020 tak woh wapas aa gaya.')
  })

  it('links each type to its card on Fund types', () => {
    const html = renderPlan(WORKED)
    expect(html).toContain('href="/funds/types#index-nifty-50" data-discover="true">Why this type? See how it did</a>')
    expect(html).toContain('href="/funds/types#liquid"')
  })
})

// ---------- Fund types, and the explorer filtered by one ----------

const typesWithYears: MutualFundTypes = {
  ...fundTypes,
  notes: ['Each figure is the median fund’s.'],
  types: [
    ...fundTypes.types.map((t) =>
      t.id === 'index-nifty-50'
        ? { ...t, family: 'other' as const, stats: { ...t.stats!, worstYearPct: -25.94, worstYearFunds: 9, worstYearStart: '2019-03-25', worstYearEnd: '2020-03-23' } }
        : { ...t, stats: { ...t.stats!, worstYearPct: 3.21, worstYearFunds: 30, worstYearStart: '2021-03-01', worstYearEnd: '2022-03-01' } },
    ),
    { id: 'close-ended', name: 'Close-ended scheme (fixed term)', family: 'other', forBeginners: false, stats: null },
  ],
}

describe('Fund types', () => {
  const html = render('/funds/types', '/funds/types', <FundTypesPage />, (c) => c.setQueryData(['mutualFunds', 'types'], typesWithYears))

  it('compares the types in a sortable table, 5-year growth highest first, with sentences written from the figures', () => {
    expect(html).toContain('How each fund type did')
    for (const head of ['Fund type', 'Avg yearly growth 5y', '10y', 'Worst year', 'Risk']) expect(html).toContain(`${head}<span class="ft-sort__arrow"`)
    expect(html).toContain('aria-sort="descending"')
    // Nifty 50 (9.55%) above Liquid (6.47%).
    expect(html.indexOf('href="#index-nifty-50"')).toBeLessThan(html.indexOf('href="#liquid"'))
    expect(html).toContain('−25.9%')
    expect(html).toContain('Mar 2019 to Mar 2020')
    expect(html).toContain('Very high')
    expect(html).toContain(
      'Over the last 5 years, of the types with 3 or more funds that old, the middle Nifty 50 index fund grew fastest, 9.6% a year, and the middle Liquid fund slowest, 6.5%.',
    )
    expect(html).toContain('The middle Liquid fund never lost money over any 12 months in a row since 2016: its worst 12 months still gained 3.2%.')
  })

  it('shows a card a type in four families, with its words, figures and funds', () => {
    expect(html).toContain('Safe-ish, for money needed soon')
    expect(html).toContain('Copies of an index, and other wrappers')
    expect(html).toContain('id="liquid"')
    expect(html).toContain('SEBI: Liquid fund')
    expect(html).toContain('Lends for up to 91 days at a time')
    expect(html).toContain('A few days to a year')
    expect(html).toContain('href="/funds/explore?type=index-nifty-50&amp;plan=direct&amp;option=growth"')
    expect(html).toContain('See its 26 direct growth funds')
    expect(html).toContain('Biggest fall since 2016')
    // Not for a beginner: on its card, but out of the comparison.
    expect(html).toContain('id="close-ended"')
    expect(html).not.toContain('href="#close-ended"')
    expect(html).toContain('Not for someone new to funds')
  })

  it('tells a one-month fall as that month, and no middle half from one fund', () => {
    // The close-ended card on 8 Dec 2026: one fund 5 years old, its biggest fall inside June 2019.
    const card = renderToStaticMarkup(
      <MemoryRouter>
        <FundTypeCard
          type={{
            id: 'close-ended',
            name: 'Close Ended',
            family: 'other',
            forBeginners: false,
            stats: typeStats({
              funds: 3,
              funds5y: 1,
              quartile1_5yPct: 5.8,
              quartile3_5yPct: 5.8,
              typicalFall: { schemeCode: 1, schemeName: 'A Fund', fallPct: -3.1, peak: '2019-06-03', trough: '2019-06-28', recovered: '2019-09-02' },
              worstYearPct: -15.8,
              worstYearFunds: 16,
              worstYearStart: '2024-09-26',
              worstYearEnd: '2025-09-26',
              worstYearCommonMonth: '2020-03-01',
              worstYearCommonFunds: 15,
            }),
          }}
        />
      </MemoryRouter>,
    )
    expect(card).toContain('(in Jun 2019)')
    expect(card).not.toContain('Middle half of the funds')
    expect(card).toContain('(middle fund Sep 2024 to Sep 2025; 15 of 16 funds’ worst 12 months ended Mar 2020)')
  })

  it('says where its words come from, with both legal lines', () => {
    expect(html).toContain('SEBI/HO/IMD/DF3/CIR/P/2017/114')
    expect(html).toContain('Mutual Funds Sahi Hai')
    expect(html).toContain(MF_RISK_LINE)
    expect(html).toContain(MF_NOT_ADVICE_LINE)
  })

  it('filters the explorer by a type, in families, with its AMFI names and its card above the list', () => {
    const state = readExploreState(new URLSearchParams('type=liquid'))
    const page = render('/funds/explore?type=liquid', '/funds/explore', <FundsExplorerPage />, (c) => {
      c.setQueryData(['mutualFunds', 'explore', exploreQuery(state)], explore)
      c.setQueryData(['mutualFunds', 'types'], typesWithYears)
    })
    expect(exploreQuery(state)).toContain('type=liquid')
    expect(page).toContain('<optgroup label="Safe-ish, for money needed soon">')
    expect(page).toContain('<option value="liquid" title="AMFI: Debt Scheme - Liquid Fund (open-ended); Income/Debt Oriented Schemes - Liquid Fund (open-ended)" selected="">Liquid fund (3)</option>')
    expect(page).toContain('AMFI files these under: Debt Scheme - Liquid Fund (open-ended); Income/Debt Oriented Schemes - Liquid Fund (open-ended).')
    expect(page).toContain('Lends for up to 91 days at a time')
    // The table names the plain type, AMFI's category under it.
    expect(page).toContain('Large cap fund<span class="cell-sub muted">Large Cap Fund (open-ended)</span>')
  })
})

// ---------- the calculators, and their way into Start here ----------

describe('the calculators', () => {
  it('opens the SIP on an example scheme when the address names none, and says it is one', () => {
    const html = render('/funds/calculators', '/funds/calculators', <FundsCalculatorsPage />, (c) =>
      c.setQueryData(['mutualFunds', 'nav', EXAMPLE_SCHEME], navs()),
    )
    expect(EXAMPLE_SCHEME).toBe(120716)
    expect(html).toContain('Steady Large Cap Fund - Direct Plan - Growth')
    expect(html).toContain('An example to start from: change it to any scheme.')
    expect(html).toContain('61 instalments, ₹6,10,000 in all')
    expect(render('/funds/calculators?code=120716', '/funds/calculators', <FundsCalculatorsPage />, (c) =>
      c.setQueryData(['mutualFunds', 'nav', 120716], navs()),
    )).not.toContain('An example to start from')
  })

  it('takes the goal’s rate from a fund type’s past, a typed rate as the last choice', () => {
    const html = render('/funds/calculators', '/funds/calculators', <FundsCalculatorsPage />, (c) =>
      c.setQueryData(['mutualFunds', 'types'], fundTypes),
    )
    expect(html).toContain('How much money do you want? (₹)')
    expect(html).toContain('In how many years?')
    expect(html).not.toContain('Assumed rate')
    expect(html).toContain('<option value="liquid">Liquid fund: 6.1%, past 10 years</option>')
    expect(html).toContain('<option value="index-nifty-50" selected="">Nifty 50 index fund: 13.2%, past 10 years</option>')
    // A type with no past figures cannot be picked.
    expect(html).toMatch(/<option value="short-duration" disabled="">[^<]*: not known<\/option>/)
    expect(html).toContain('<option value="custom">Custom: a rate you type</option>')
    expect(html).toContain('At 13.2% a year, the middle Nifty 50 index fund’s growth over the past 10 years')
    expect(html).toContain('At the edges of the middle half of its funds, 12.8% and 13.5%')
  })

  it('has one disclaimer, the footer', () => {
    const html = render('/funds/calculators', '/funds/calculators', <FundsCalculatorsPage />, (c) => {
      c.setQueryData(['mutualFunds', 'nav', EXAMPLE_SCHEME], navs())
      c.setQueryData(['mutualFunds', 'types'], fundTypes)
    })
    expect(html.split(MF_RISK_LINE).length - 1).toBe(1)
    expect(html.match(/class="mf-disclaimer\b/g)).toHaveLength(1)
    expect(html).not.toContain('not promised')
  })

  it('opens Start here on question 3 when the budget helper hands it the pay and the expenses', () => {
    const html = render({ pathname: '/funds', state: startHereState(80_000, 50_000) }, '/funds', <StartHerePage />, () => {})
    expect(html).toContain('Question 3 of')
    expect(html).toContain('₹30,000')
    expect(html).not.toContain('How much money comes into your bank each month?')
  })
})

// ---------- a phone ----------

describe('the Mutual funds pages on a phone', () => {
  const pages = import.meta.glob(['./*.tsx', '!./*.test.tsx'], { query: '?raw', import: 'default', eager: true }) as Record<string, string>

  it('give every table a first column that stays while the rest scrolls, or one card a row', () => {
    const tables = Object.entries(pages).flatMap(([file, text]) =>
      [...text.matchAll(/<table className="([^"]*)"/g)].map((m) => ({ file, classes: m[1].split(' ') })),
    )
    // A scanner that found no tables would pass vacuously.
    expect(tables.length).toBeGreaterThanOrEqual(12)
    expect(tables.filter((t) => !t.classes.includes('table--sticky') && !t.classes.includes('sh-table'))).toEqual([])
    // A table without a class would slip past the check above.
    expect(Object.values(pages).join('\n')).not.toMatch(/<table(?! className=)/)
  })
})
