/**
 * Test data for the mutual fund tests: one made-up large-cap report in the
 * API's shape, and its pieces, each open to overrides.
 */

import type { MutualFundCategory, MutualFundPeriod, MutualFundReport } from './mutualFunds'

export const period = (years: number, over: Partial<MutualFundPeriod> = {}): MutualFundPeriod => ({
  years,
  start: '2025-10-30',
  end: '2026-10-30',
  cagrPct: 7.38,
  absolutePct: 7.38,
  missing: null,
  benchmarkCagrPct: 6.1,
  excessPct: 1.28,
  benchmarkMissing: null,
  ...over,
})

export const category = (over: Partial<MutualFundCategory> = {}): MutualFundCategory => ({
  peerGroup: 'Equity Scheme - Large Cap Fund (open-ended)',
  plan: 'direct',
  asOf: '2026-10-30',
  computedUtc: '2026-10-30T18:40:00Z',
  periods: [
    { years: 1, rank: 4, peers: 31, returnPct: 7.38, medianPct: 5.2, highestPct: 12.1, lowestPct: -1.4 },
    { years: 3, rank: null, peers: 28, returnPct: null, medianPct: 14.02, highestPct: 19.3, lowestPct: 9.8 },
  ],
  note: 'Peers: direct plans, growth option, of the same AMFI category.',
  missing: null,
  ...over,
})

export function report(code: number, over: Partial<MutualFundReport> = {}): MutualFundReport {
  return {
    scheme: {
      schemeCode: code,
      schemeName: `Fund ${code} - Direct Plan - Growth`,
      amc: 'Some AMC',
      category: 'Open Ended Schemes(Equity Scheme - Large Cap Fund)',
      plan: 'direct',
      option: 'growth',
      optionLabel: null,
      isinGrowth: 'INF000000001',
      isinReinvest: null,
      firstNavDate: '2018-01-03',
      lastNavDate: '2026-10-30',
      lastNav: 45.1234,
      isActive: true,
    },
    categoryName: 'Equity Scheme - Large Cap Fund',
    schemeType: 'Open Ended',
    asOf: '2026-10-30',
    nav: 45.1234,
    history: { firstDate: '2018-01-03', lastDate: '2026-10-30', navs: 2163, complete: true, note: '' },
    sources: [],
    returns: [
      period(1),
      period(3, { cagrPct: null, absolutePct: null, excessPct: null, benchmarkCagrPct: null, missing: 'History starts 3 Jan 2024.' }),
    ],
    calendarYears: [],
    rolling: null,
    rollingMissing: 'Fewer than 3 years stored.',
    examples: [
      {
        years: 1,
        sip: {
          instalment: 10000,
          instalments: 12,
          firstDate: '2025-11-03',
          lastDate: '2026-10-01',
          valuedOn: '2026-10-30',
          invested: 120000,
          units: 2700,
          value: 124500,
          gain: 4500,
          xirrPct: 7.1,
        },
        lumpSum: {
          amount: 200000,
          start: '2025-10-30',
          startNav: 42,
          valuedOn: '2026-10-30',
          endNav: 45.1234,
          value: 214876,
          gain: 14876,
          cagrPct: 7.44,
        },
        missing: null,
      },
      { years: 3, sip: null, lumpSum: null, missing: 'History starts 3 Jan 2024.' },
    ],
    risk: {
      volatility: { years: 3, start: '2023-10-30', end: '2026-10-30', returns: 740, returnsPerYear: 247, annualisedPct: 15.8, sharpe: null, sortino: null },
      volatilityMissing: null,
      riskFree: null,
      sharpeMissing: 'No risk-free rate stored.',
      drawdownsMissing: ['10 years: not enough history (the NAVs start on 3 Jan 2018, after 30 Oct 2016)'],
      drawdowns: [
        { years: 5, start: '2021-10-29', end: '2026-10-30', maxDrawdownPct: -15.91, peak: '2024-09-26', peakNav: 50, trough: '2025-03-03', troughNav: 42.05, recovery: null },
        { years: null, start: '2018-01-03', end: '2026-10-30', maxDrawdownPct: -38.2, peak: '2020-01-17', peakNav: 30, trough: '2020-03-23', troughNav: 18.54, recovery: '2020-11-24' },
      ],
      currentDrawdownPct: -9.75,
      highestNavDate: '2024-09-26',
      highestNav: 50,
    },
    benchmark: {
      index: 'NIFTY 50',
      name: 'NIFTY 50 TRI',
      basis: 'index-name',
      note: 'The scheme name says NIFTY 50.',
      collected: true,
      firstDate: '2006-04-03',
      lastDate: '2026-10-30',
      lastCommonDate: '2026-10-30',
      indexFund: false,
      beta: null,
      trackingError: null,
      capture: null,
      missing: [],
    },
    category: category(),
    cost: {
      ter: { date: '2026-10-31', terSchemeName: 'Fund', regularPct: 1.62, directPct: 0.58, thisPlanPct: 0.58 },
      terMissing: null,
      directCode: code,
      regularCode: code + 1,
      planGap: [],
      planGapMissing: null,
    },
    notes: [],
    disclaimer: 'Past returns are figures about the past.',
    generatedUtc: '2026-10-31T00:10:00Z',
    ...over,
  }
}
