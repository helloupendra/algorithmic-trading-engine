import { describe, expect, it } from 'vitest'

import {
  BAND_MIN_FUNDS,
  FAMILIES,
  FUND_TYPE_INFO,
  GOAL_RATE_TYPES,
  RISK_LABEL,
  SENTENCE_MIN_FUNDS,
  thinFigure,
  firstDirection,
  fundTypeLine,
  lockInText,
  middleHalf,
  monthSpan,
  monthYearOf,
  pastRate,
  plainTypeName,
  worstYearPhrase,
  worstYearWhen,
  sortTypeRows,
  typeRows,
  typeSentences,
} from './fundTypes'
import { reportWords, type MutualFundType, type MutualFundTypeStats } from './mutualFunds'

function stats(over: Partial<MutualFundTypeStats> = {}): MutualFundTypeStats {
  return {
    funds: 20,
    median1yPct: 8,
    funds1y: 20,
    median3yPct: 9,
    funds3y: 20,
    median5yPct: 10,
    funds5y: 20,
    median10yPct: 11,
    funds10y: 10,
    quartile1_5yPct: 9,
    quartile3_5yPct: 11,
    medianVolatilityPct: 12,
    worstFallPct: -20,
    worstFallFunds: 10,
    worstFallFrom: '2016-01-01',
    worstFallAliveBefore: '2019-07-01',
    quartile1_10yPct: 10,
    quartile3_10yPct: 12,
    typicalFall: null,
    worstYearPct: -10,
    worstYearFunds: 10,
    worstYearStart: '2019-03-23',
    worstYearEnd: '2020-03-23',
    ...over,
  }
}

function type(id: string, family: MutualFundType['family'], over: Partial<MutualFundTypeStats> | null = {}, forBeginners = true): MutualFundType {
  return { id, name: `SEBI ${id}`, family, forBeginners, stats: over == null ? null : stats(over) }
}

const TYPES: MutualFundType[] = [
  type('liquid', 'debt', { median5yPct: 6.47, median10yPct: 6.1, worstYearPct: 3.2, worstYearStart: '2021-03-01', worstYearEnd: '2022-03-01' }),
  type('short-duration', 'debt', { median5yPct: 6.4, median10yPct: 7.0, worstYearPct: 1.2 }),
  type('balanced-advantage', 'hybrid', { median5yPct: 10.2, median10yPct: 11.2, worstYearPct: -12.4 }),
  type('index-nifty-50', 'other', { median5yPct: 9.5, median10yPct: 13.2, worstYearPct: -25.9, worstYearStart: '2019-03-25', worstYearEnd: '2020-03-23' }),
  type('large-cap', 'equity', { median5yPct: 11.1, median10yPct: 12.6, worstYearPct: -24.2 }),
  type('small-cap', 'equity', { median5yPct: 15.1, median10yPct: 17.5, worstYearPct: -38.0, worstYearStart: '2019-03-20', worstYearEnd: '2020-03-23' }),
  // Two funds only: too few to speak for a kind.
  type('etf-silver', 'other', { median5yPct: 25, funds5y: 2, worstYearPct: -45, worstYearFunds: 2 }),
  type('close-ended', 'other', { median5yPct: 30 }, false),
  type('debt-sectoral', 'debt', null),
]

/** Every type FundTypes.cs knows (FundTypesTests checks the C# side holds the same ids). */
const API_IDS = [
  'overnight', 'liquid', 'money-market', 'ultra-short', 'low-duration', 'short-duration', 'medium-duration', 'medium-long-duration',
  'long-duration', 'dynamic-bond', 'corporate-bond', 'credit-risk', 'banking-psu', 'gilt', 'gilt-10y', 'floater', 'debt-sectoral',
  'debt-older', 'conservative-hybrid', 'balanced-hybrid', 'aggressive-hybrid', 'balanced-advantage', 'multi-asset', 'equity-savings',
  'arbitrage', 'hybrid-older', 'large-cap', 'large-mid-cap', 'mid-cap', 'small-cap', 'multi-cap', 'flexi-cap', 'focused', 'value',
  'contra', 'dividend-yield', 'elss', 'sectoral-thematic', 'equity-older', 'index-nifty-50', 'index-equity', 'index-debt',
  'index-hybrid', 'etf-equity', 'etf-debt', 'etf-gold', 'etf-silver', 'etf-overseas', 'etf-hybrid', 'fof-domestic', 'fof-overseas',
  'children', 'retirement', 'life-cycle', 'close-ended', 'interval',
]

describe('the fund types’ words', () => {
  it('describes every type the API knows, and no other', () => {
    expect(Object.keys(FUND_TYPE_INFO).sort()).toEqual([...API_IDS].sort())
  })

  it('gives each a plain name of its own, a risk and a time, all in words of fact', () => {
    const names = Object.values(FUND_TYPE_INFO).map((i) => i.plain)
    expect(new Set(names).size).toBe(names.length)
    for (const [id, info] of Object.entries(FUND_TYPE_INFO)) {
      expect(RISK_LABEL[info.risk], id).toBeTruthy()
      expect(info.what.length, id).toBeGreaterThan(20)
      expect(info.who.length, id).toBeGreaterThan(20)
      expect(info.time, id).toBeTruthy()
      expect(reportWords(`${info.plain} ${info.what} ${info.who} ${info.time}`), id).toEqual([])
    }
    for (const f of FAMILIES) expect(reportWords(`${f.title} ${f.text}`)).toEqual([])
  })

  it('keeps Start here’s names for the five types it uses', () => {
    expect(plainTypeName('liquid')).toBe('Liquid fund')
    expect(plainTypeName('short-duration')).toBe('Short duration debt fund')
    expect(plainTypeName('conservative-hybrid')).toBe('Conservative hybrid fund')
    expect(plainTypeName('balanced-advantage')).toBe('Balanced advantage fund')
    expect(plainTypeName('index-nifty-50')).toBe('Nifty 50 index fund')
    expect(plainTypeName('a-new-amfi-type', 'New Fund')).toBe('New Fund')
    expect(plainTypeName(null, 'Equity Scheme - Large Cap Fund')).toBe('Equity Scheme - Large Cap Fund')
  })

  it('has the four families in the order the page shows them', () => {
    expect(FAMILIES.map((f) => f.key)).toEqual(['debt', 'hybrid', 'equity', 'other'])
    expect(FAMILIES.map((f) => f.title)).toEqual([
      'Safe-ish, for money needed soon',
      'A mix of shares and bonds',
      'Shares, for 5 years or more',
      'Copies of an index, and other wrappers',
    ])
  })
})

describe('the comparison table', () => {
  it('keeps the types for a beginner with figures, in plain names with their usual risk', () => {
    const rows = typeRows(TYPES)
    expect(rows.map((r) => r.id)).toEqual(['liquid', 'short-duration', 'balanced-advantage', 'index-nifty-50', 'large-cap', 'small-cap', 'etf-silver'])
    expect(rows[0]).toMatchObject({ name: 'Liquid fund', risk: 'low', median5yPct: 6.47, worstYearPct: 3.2 })
    expect(rows.find((r) => r.id === 'small-cap')).toMatchObject({ risk: 'very-high', worstYearStart: '2019-03-20' })
  })

  it('sorts by any column, growth highest first on the first click, a figure from too few funds after the rest, a missing one last', () => {
    const rows = typeRows([...TYPES, type('gilt', 'debt', { median5yPct: null, median10yPct: null, worstYearPct: null })])
    expect(firstDirection('median5y')).toBe('desc')
    expect(firstDirection('worstYear')).toBe('asc')
    expect(firstDirection('name')).toBe('asc')
    const by5 = sortTypeRows(rows, 'median5y', 'desc').map((r) => r.id)
    // Silver's 25% rests on two funds: greyed, and after the types whose middle is a middle.
    expect(by5.slice(0, 2)).toEqual(['small-cap', 'large-cap'])
    expect(by5.slice(-2)).toEqual(['etf-silver', 'gilt'])
    expect(sortTypeRows(rows, 'median5y', 'asc').map((r) => r.id).slice(-2)).toEqual(['etf-silver', 'gilt'])
    expect(sortTypeRows(rows, 'worstYear', 'asc')[0].id).toBe('small-cap')
    expect(sortTypeRows(rows, 'name', 'asc')[0].name).toBe('Balanced advantage fund')
    // Low risk first, then by name within a level.
    expect(sortTypeRows(rows, 'risk', 'asc').slice(0, 1).map((r) => r.id)).toEqual(['liquid'])
    expect(sortTypeRows(rows, 'risk', 'desc')[0].risk).toBe('very-high')
  })
})

describe('a figure from too few funds', () => {
  it('is one from fewer than 3 funds, period by period', () => {
    const silver = typeRows(TYPES).find((r) => r.id === 'etf-silver')!
    const small = typeRows(TYPES).find((r) => r.id === 'small-cap')!
    expect(thinFigure(silver, 'median5y')).toBe(true)
    expect(thinFigure(silver, 'worstYear')).toBe(true)
    expect(thinFigure(small, 'median5y')).toBe(false)
    expect(thinFigure({ ...small, median10yPct: null, funds10y: 0 }, 'median10y')).toBe(false)
  })
})

describe('the sentences that read it, from the figures', () => {
  it('names the fastest and slowest growth, the deepest and mildest worst year, and shares against bonds', () => {
    expect(typeSentences(TYPES)).toEqual([
      'Over the last 5 years, of the types with 3 or more funds that old, the middle Small cap fund grew fastest, 15.1% a year, and the middle Short duration debt fund slowest, 6.4%.',
      'The deepest worst 12 months were the middle Small cap fund’s (Mar 2019 to Mar 2020): it lost 38.0%, so ₹1,00,000 became about ₹62,000.',
      'The middle Liquid fund never lost money over any 12 months in a row since 2016: its worst 12 months still gained 3.2%.',
      'Taking the middle type of each family: share funds grew 13.1% a year over 5 years with a worst year of −31.1%; debt funds grew 6.4% with a worst year of 2.2%.',
    ])
  })

  it(`leaves out a type with fewer than ${SENTENCE_MIN_FUNDS} funds, and a sentence it has no figures for`, () => {
    // Silver's 25% and −45% from two funds are in the table, not in the sentences.
    expect(typeSentences(TYPES).join(' ')).not.toContain('Silver')
    expect(typeSentences([type('liquid', 'debt')])).toEqual([])
    const noYears = TYPES.map((t) => (t.stats ? { ...t, stats: { ...t.stats, worstYearPct: null } } : t))
    expect(typeSentences(noYears)).toHaveLength(1)
  })

  it('says so when even the deepest worst year gained, and when the mildest lost', () => {
    const allUp = [type('liquid', 'debt', { worstYearPct: 3.2 }), type('overnight', 'debt', { worstYearPct: 2.9 })]
    expect(typeSentences(allUp)[1]).toBe('Even the deepest worst 12 months among these types, the middle Overnight fund’s (Mar 2019 to Mar 2020), gained 2.9%.')
    const allDown = [type('large-cap', 'equity', { worstYearPct: -24 }), type('mid-cap', 'equity', { worstYearPct: -30 })]
    expect(typeSentences(allDown)[2]).toBe('The mildest worst 12 months were the middle Large cap fund’s, −24.0%.')
  })

  it('writes words of fact only', () => {
    expect(reportWords(typeSentences(TYPES).join(' '))).toEqual([])
  })

  it('names a month as the cards do', () => {
    expect(monthYearOf('2020-03-23')).toBe('Mar 2020')
    expect(monthYearOf('2019-12-01')).toBe('Dec 2019')
  })

  it('tells a span inside one month as that month', () => {
    expect(monthSpan('2019-06-03', '2019-06-28')).toBe('in Jun 2019')
    expect(monthSpan('2020-01-17', '2020-03-23')).toBe('Jan 2020 to Mar 2020')
  })
})

describe('when a type’s worst year was', () => {
  // Balanced advantage on 8 Dec 2026: −15.8%, the middle fund's 12 months to Sep 2025; 15 of 16 funds' worst ended Mar 2020.
  const baf = stats({ worstYearPct: -15.8, worstYearFunds: 16, worstYearStart: '2024-09-26', worstYearEnd: '2025-09-26', worstYearCommonMonth: '2020-03-01', worstYearCommonFunds: 15 })

  it('names the month most of its funds’ worst 12 months ended beside the middle fund’s, when the two differ', () => {
    expect(worstYearWhen(baf)).toEqual({ middle: 'Sep 2024 to Sep 2025', common: '15 of 16 funds’ worst 12 months ended Mar 2020' })
    expect(worstYearPhrase(baf)).toBe('middle fund Sep 2024 to Sep 2025; 15 of 16 funds’ worst 12 months ended Mar 2020')
    const deep = typeSentences([type('balanced-advantage', 'hybrid', baf), type('liquid', 'debt', { worstYearPct: 3 })])
    expect(deep[1]).toContain('the middle Balanced advantage fund’s (middle fund Sep 2024 to Sep 2025; 15 of 16 funds’ worst 12 months ended Mar 2020)')
  })

  it('gives only the middle fund’s months when most funds’ ended in the same month, or no month holds two', () => {
    expect(worstYearWhen(stats({ worstYearCommonMonth: '2020-03-01', worstYearCommonFunds: 9 }))).toEqual({ middle: 'Mar 2019 to Mar 2020', common: null })
    expect(worstYearWhen({ ...baf, worstYearCommonFunds: 1 })!.common).toBeNull()
    // An answer from before the API gave the month.
    expect(worstYearPhrase(stats())).toBe('Mar 2019 to Mar 2020')
    expect(worstYearWhen(stats({ worstYearStart: null }))).toBeNull()
  })
})

describe('the middle half of a type’s funds', () => {
  it(`is told from ${BAND_MIN_FUNDS} funds or more only: of one fund it would read “5.8% to 5.8%”`, () => {
    expect(middleHalf(stats(), 5)).toEqual([9, 11])
    expect(middleHalf(stats(), 10)).toEqual([10, 12])
    expect(middleHalf(stats({ funds5y: 1, quartile1_5yPct: 5.8, quartile3_5yPct: 5.8 }), 5)).toBeNull()
    expect(middleHalf(stats({ funds10y: 3 }), 10)).toBeNull()
    expect(middleHalf(stats({ quartile3_5yPct: null }), 5)).toBeNull()
  })
})

describe('a fund’s type line', () => {
  it('adds the lock-in of an ELSS scheme, its index funds included', () => {
    expect(fundTypeLine('index-nifty-50', 3)).toBe('Nifty 50 index fund · 3-year lock-in')
    expect(fundTypeLine('index-nifty-50', null)).toBe('Nifty 50 index fund')
    expect(fundTypeLine(null, 3, 'Index Funds')).toBe('Index Funds · 3-year lock-in')
    expect(fundTypeLine(null, undefined)).toBe('')
    expect(lockInText(3)).toBe('3-year lock-in')
  })
})

describe('the goal calculator’s past rate for a type', () => {
  it('is the middle fund’s 10-year growth to one decimal, or its 5-year one when too few funds are 10 years old', () => {
    expect(pastRate(stats({ median10yPct: 13.24 }))).toEqual({ pct: 13.2, years: 10 })
    expect(pastRate(stats({ funds10y: 2, median5yPct: 7.04 }))).toEqual({ pct: 7, years: 5 })
    expect(pastRate(stats({ funds10y: 2, funds5y: 2 }))).toBeNull()
    expect(pastRate(stats({ median10yPct: null, median5yPct: null }))).toBeNull()
    expect(pastRate(null)).toBeNull()
  })

  it('offers the four types Start here names, slowest first, each one the API knows', () => {
    expect(GOAL_RATE_TYPES).toEqual(['liquid', 'short-duration', 'balanced-advantage', 'index-nifty-50'])
    for (const id of GOAL_RATE_TYPES) expect(API_IDS).toContain(id)
    expect(TYPES.filter((t) => (GOAL_RATE_TYPES as readonly string[]).includes(t.id)).map((t) => pastRate(t.stats)?.pct)).toEqual([6.1, 7, 11.2, 13.2])
  })
})
