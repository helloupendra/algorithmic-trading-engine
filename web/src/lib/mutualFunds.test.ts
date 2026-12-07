import { describe, expect, it } from 'vitest'
import {
  tidyName,
  backfillSummary,
  calculatorHref,
  categoryPosition,
  compareAsOfLine,
  compareHref,
  compareSections,
  currentDrawdownText,
  drawdownMissing,
  exploreDirection,
  exploreParams,
  exploreQuery,
  exploreRange,
  lowestCostQuery,
  formatDay,
  formatNav,
  formatPct,
  formatPoints,
  formatReturn,
  freshness,
  groupMissing,
  historyLine,
  jobRequested,
  jobRun,
  lumpSumSentence,
  missingLine,
  navRange,
  ordinal,
  parseCompareCodes,
  periodLabel,
  planGapWords,
  rankText,
  readExploreState,
  recoveryText,
  reportHref,
  reportAsOfLine,
  reportWords,
  rollingAboveText,
  schemeOptionText,
  searchScope,
  sipSentence,
  splitCategory,
  type MutualFundAnalyticsCoverage,
  type MutualFundBackfill,
  type MutualFundNavCoverage,
  type MutualFundRolling,
  type MutualFundTypeStats,
  type MutualFundTypes,
} from './mutualFunds'
import { compareFallNote, compareInShort, inShort, SHORT_SIP, typeFallOf } from './fundReportShort'
import { category, period, report } from './mutualFunds.fixture'

const nav = (over: Partial<MutualFundNavCoverage> = {}): MutualFundNavCoverage => ({
  rows: 14200,
  rowsApproximate: false,
  firstDate: '2018-07-02',
  lastDate: '2026-11-01',
  latestFullDate: '2026-10-30',
  expectedDate: '2026-10-30',
  businessDaysBehind: 0,
  ...over,
})

const backfill = (over: Partial<MutualFundBackfill> = {}): MutualFundBackfill => ({
  enabled: true,
  requested: false,
  running: false,
  state: 'idle',
  now: null,
  from: '2006-04-01',
  top: null,
  cursor: null,
  windowsDone: 0,
  windowsLeft: 0,
  rowsWritten: 0,
  maxWindows: null,
  lastWindow: null,
  lastError: null,
  startedUtc: null,
  updatedUtc: null,
  ...over,
})

describe('tidyName', () => {
  it.each([
    ['BANDHAN LIQUID Fund', 'Bandhan Liquid Fund'],
    ['BARODA BNP PARIBAS LIQUID FUND', 'Baroda BNP Paribas Liquid Fund'],
    ['SBI NIFTY INDEX FUND', 'SBI Nifty Index Fund'],
    ['ICICI Prudential Nifty 50 Index Fund', 'ICICI Prudential Nifty 50 Index Fund'],
    ['HDFC Balanced Advantage Fund', 'HDFC Balanced Advantage Fund'],
    ['UTI NIFTY 50 ETF', 'UTI Nifty 50 ETF'],
    ['DSP NIFTY SDL PLUS G-SEC JUN 2028 30:70 INDEX FUND', 'DSP Nifty SDL Plus G-Sec Jun 2028 30:70 Index Fund'],
    ['Aditya Birla Sun Life CRISIL IBX AAA Jun 2026 Index Fund', 'Aditya Birla Sun Life CRISIL IBX AAA Jun 2026 Index Fund'],
    ['Mirae Asset NYSE FANG+ ETF', 'Mirae Asset NYSE FANG+ ETF'],
    ['LIC MF Fixed Maturity Plan Series II', 'LIC MF Fixed Maturity Plan Series II'],
    ['ICICI PRUDENTIAL ASSET ALLOCATOR FUND OF FUND (FOF)', 'ICICI Prudential Asset Allocator Fund of Fund (FOF)'],
    ['BHARAT BOND ETF - APRIL 2030', 'Bharat Bond ETF - April 2030'],
    ['EMBASSY OFFICE PARKS REITS FOF', 'Embassy Office Parks REITs FOF'],
    ['SBI NIFTY IT INDEX FUND', 'SBI Nifty IT Index Fund'],
    ['UTI FIXED TERM INCOME FUND SERIES XXXVI-IV', 'UTI Fixed Term Income Fund Series XXXVI-IV'],
    ['Navi Nifty 50 Index Fund', 'Navi Nifty 50 Index Fund'],
    ['360 ONE ELSS Tax Saver Nifty 50 Index Fund', '360 One ELSS Tax Saver Nifty 50 Index Fund'],
    ['JM Liquid Fund', 'JM Liquid Fund'],
    ['TRUSTMF LIQUID FUND', 'TrustMF Liquid Fund'],
  ])('%s → %s', (amfi, shown) => {
    expect(tidyName(amfi)).toBe(shown)
  })
})

describe('formatDay', () => {
  it('writes an IST day without moving it through a time zone', () => {
    expect(formatDay('2026-10-30')).toBe('30 Oct 2026')
    expect(formatDay('2006-04-01')).toBe('1 Apr 2006')
    expect(formatDay(null)).toBe('—')
  })
})

describe('freshness', () => {
  it('is up to date when the newest full NAV day is the one due', () => {
    expect(freshness(nav())).toMatchObject({ tone: 'pos', label: 'Up to date' })
  })

  it('is a warning one business day behind and red from two, as the checkup', () => {
    expect(freshness(nav({ expectedDate: '2026-11-02', businessDaysBehind: 1 }))).toMatchObject({
      tone: 'warn',
      label: '1 business day behind',
    })
    const late = freshness(nav({ expectedDate: '2026-11-03', businessDaysBehind: 2 }))
    expect(late).toMatchObject({ tone: 'neg', label: '2 business days behind' })
    expect(late.detail).toBe("NAVs to 30 Oct 2026; 3 Nov 2026's were due.")
  })

  it('never calls an empty table current', () => {
    expect(freshness(nav({ latestFullDate: null, businessDaysBehind: null }))).toMatchObject({ tone: 'warn', label: 'No NAVs' })
  })
})

describe('splitCategory', () => {
  it("splits AMFI's section line into its type and category", () => {
    expect(splitCategory('Open Ended Schemes(Equity Scheme - Large Cap Fund)')).toEqual({
      type: 'Open Ended',
      name: 'Equity Scheme - Large Cap Fund',
    })
    expect(splitCategory('Open Ended Schemes(Exchange Traded Funds (ETFs) - Gold ETF)').name).toBe(
      'Exchange Traded Funds (ETFs) - Gold ETF',
    )
    expect(splitCategory('Interval Fund Schemes(Income)')).toEqual({ type: 'Interval Fund', name: 'Income' })
    expect(splitCategory('')).toEqual({ type: '', name: '—' })
  })
})

describe('backfillSummary', () => {
  it('says the history is not there until someone starts it', () => {
    expect(backfillSummary(backfill())).toMatchObject({ label: 'Not started' })
  })

  it('counts windows while it runs and names the request', () => {
    const s = backfillSummary(backfill({ state: 'running', windowsDone: 12, windowsLeft: 72, now: 'tp=1 2023-04-02..2023-06-30' }))
    expect(s.label).toBe('Running')
    expect(s.detail).toBe('12 of 84 windows; reading tp=1 2023-04-02..2023-06-30.')
  })

  it('gives the reach once done, and the error when it failed', () => {
    expect(backfillSummary(backfill({ state: 'done', cursor: '2006-04-01', top: '2026-10-31' })).detail).toBe(
      'History from 1 Apr 2006 to 31 Oct 2026.',
    )
    const failed = backfillSummary(backfill({ state: 'failed', windowsDone: 3, windowsLeft: 81, lastError: 'tp=1: timeout' }))
    expect(failed).toMatchObject({ tone: 'neg', label: 'Failed' })
    expect(failed.detail).toContain('tp=1: timeout')
  })
})

// ---------- Phase 2: the fund report ----------

describe('number formats', () => {
  it('signs a return with a true minus and says nothing for a null', () => {
    expect(formatReturn(7.384)).toBe('+7.38%')
    expect(formatReturn(-10.16)).toBe('−10.16%')
    expect(formatReturn(0)).toBe('0.00%')
    expect(formatReturn(-0.001)).toBe('0.00%')
    expect(formatReturn(null)).toBe('—')
    expect(formatReturn(undefined)).toBe('—')
  })

  it('leaves a level unsigned, and points as pp', () => {
    expect(formatPct(15.8)).toBe('15.80%')
    expect(formatPct(-15.91)).toBe('−15.91%')
    expect(formatPct(62.47, 1)).toBe('62.5%')
    expect(formatPct(null)).toBe('—')
    expect(formatPoints(1.284)).toBe('+1.28 pp')
    expect(formatPoints(-0.45)).toBe('−0.45 pp')
    expect(formatPoints(null)).toBe('—')
  })

  it('writes a NAV with up to four decimals and Indian grouping', () => {
    expect(formatNav(45.1234)).toBe('₹45.1234')
    expect(formatNav(1234.5)).toBe('₹1,234.50')
    expect(formatNav(null)).toBe('—')
  })
})

describe('ranks and periods', () => {
  it('gives every ordinal its own suffix', () => {
    const cases: [number, string][] = [
      [1, '1st'], [2, '2nd'], [3, '3rd'], [4, '4th'], [11, '11th'], [12, '12th'], [13, '13th'],
      [21, '21st'], [22, '22nd'], [23, '23rd'], [101, '101st'], [111, '111th'], [112, '112th'], [1001, '1001st'],
    ]
    for (const [n, text] of cases) expect(ordinal(n)).toBe(text)
  })

  it('says a place as "Nth of M", and nothing when there is no place', () => {
    expect(rankText(4, 31)).toBe('4th of 31')
    expect(rankText(1, 1250)).toBe('1st of 1,250')
    expect(rankText(null, 31)).toBe('—')
    expect(rankText(3, 0)).toBe('—')
    expect(rankText(1, 1)).toBe('Only one ranked')
  })

  it('names periods, and the whole history', () => {
    expect(periodLabel(1)).toBe('1 year')
    expect(periodLabel(3)).toBe('3 years')
    expect(periodLabel(null)).toBe('Whole history')
  })
})

describe('as-of and history lines', () => {
  it("prefers the API's own history sentence", () => {
    const h = { firstDate: '2018-01-03', lastDate: '2026-10-30', navs: 2163, complete: false, note: 'NAVs from 3 Jan 2018 to 30 Oct 2026 (2,163 days).' }
    expect(historyLine(h)).toBe('NAVs from 3 Jan 2018 to 30 Oct 2026 (2,163 days).')
  })

  it('says why longer periods may be empty while the history is not complete', () => {
    const h = { firstDate: '2018-01-03', lastDate: '2026-10-30', navs: 2163, complete: false, note: '' }
    expect(historyLine(h)).toBe(
      'NAVs from 3 Jan 2018 to 30 Oct 2026 (2,163 days). Older NAVs may still arrive, so the longer periods may be empty for that reason.',
    )
    expect(historyLine({ ...h, complete: true })).toBe('NAVs from 3 Jan 2018 to 30 Oct 2026 (2,163 days).')
    expect(historyLine({ ...h, firstDate: null, lastDate: null, navs: 0 })).toBe('No NAVs stored for this scheme.')
  })

  it('puts the as-of day on a report and on a comparison', () => {
    expect(reportAsOfLine('2026-10-30', 45.1234)).toBe('Every figure ends on 30 Oct 2026, when the NAV was ₹45.1234.')
    expect(compareAsOfLine('2026-10-30', 2)).toBe('Every figure ends on 30 Oct 2026, the latest NAV day both schemes have.')
    expect(compareAsOfLine('2026-10-30', 3)).toBe('Every figure ends on 30 Oct 2026, the latest NAV day all 3 schemes have.')
  })

  it('shows what is stored before a search', () => {
    expect(navRange({ firstNavDate: '2006-04-01', lastNavDate: '2026-10-30' })).toBe('1 Apr 2006 – 30 Oct 2026')
    expect(navRange({ firstNavDate: null, lastNavDate: null })).toBe('none stored')
    expect(searchScope({ schemes: 16000, activeSchemes: 14200, nav: nav({ firstDate: '2006-04-01', lastDate: '2026-10-30' }) })).toBe(
      '16,000 schemes (14,200 active) with NAVs from 1 Apr 2006 to 30 Oct 2026',
    )
  })
})

describe('worked examples', () => {
  it('turns a SIP into one sentence', () => {
    expect(
      sipSentence({
        instalment: 10000,
        instalments: 60,
        firstDate: '2021-11-01',
        lastDate: '2026-10-01',
        valuedOn: '2026-10-30',
        invested: 600000,
        units: 12345.678,
        value: 679412.4,
        gain: 79412.4,
        xirrPct: 4.92,
      }),
    ).toBe(
      '₹10,000 a month from 1 Nov 2021 to 1 Oct 2026, 60 instalments, ₹6,00,000 in all, was worth ₹6,79,412 on 30 Oct 2026: an XIRR of 4.92%.',
    )
  })

  it('never invents an XIRR it was not given', () => {
    const s = sipSentence({
      instalment: 10000,
      instalments: 1,
      firstDate: '2026-10-01',
      lastDate: '2026-10-01',
      valuedOn: '2026-10-30',
      invested: 10000,
      units: 221,
      value: 9800,
      gain: -200,
      xirrPct: null,
    })
    expect(s).toBe('₹10,000 a month from 1 Oct 2026 to 1 Oct 2026, 1 instalment, ₹10,000 in all, was worth ₹9,800 on 30 Oct 2026; its XIRR is not known.')
  })

  it('turns a lump sum into one sentence, with a loss said as one', () => {
    const gain = lumpSumSentence({ amount: 200000, start: '2021-11-01', startNav: 45.1234, valuedOn: '2026-10-30', endNav: 58.95, value: 261240, gain: 61240, cagrPct: 5.48 })
    expect(gain).toBe(
      '₹2,00,000 invested on 1 Nov 2021 at a NAV of ₹45.1234 was worth ₹2,61,240 on 30 Oct 2026, at a NAV of ₹58.95: a gain of ₹61,240, a CAGR of 5.48%.',
    )
    const loss = lumpSumSentence({ amount: 200000, start: '2025-10-30', startNav: 50, valuedOn: '2026-10-30', endNav: 47, value: 188000, gain: -12000, cagrPct: -6 })
    expect(loss).toContain('a loss of ₹12,000, a CAGR of −6.00%.')
  })

  it('says which plan a rupee gap favours, in plain words', () => {
    expect(planGapWords(13580.4)).toBe('₹13,580 more in the direct plan')
    expect(planGapWords(-2100)).toBe('₹2,100 more in the regular plan')
    expect(planGapWords(0.2)).toBe('the same in both plans')
    expect(planGapWords(null)).toBe('—')
  })
})

describe('missing figures', () => {
  it('says each reason once, with the rows it applies to', () => {
    const notes = groupMissing([
      { label: '1 year', reason: null },
      { label: '5 years', reason: 'History starts 3 Jan 2018.' },
      { label: '10 years', reason: 'History starts 3 Jan 2018.' },
      { label: '3 years', reason: 'No benchmark values.' },
      { label: '3 years', reason: '  ' },
    ])
    expect(notes.map(missingLine)).toEqual(['5 years and 10 years: History starts 3 Jan 2018.', '3 years: No benchmark values.'])
  })

  it("gives a category place, or the scheme's own reason, or the category's", () => {
    expect(categoryPosition(category(), period(1), 1)).toEqual({ text: '4th of 31', median: '+5.20%', missing: null })
    const p3 = period(3, { cagrPct: null, missing: 'History starts 3 Jan 2024.' })
    expect(categoryPosition(category(), p3, 3)).toEqual({ text: '—', median: '+14.02%', missing: 'History starts 3 Jan 2024.' })
    expect(categoryPosition(category({ periods: [], missing: 'A pre-2017 category: AMFI names no peer group.' }), period(5), 5)).toEqual({
      text: '—',
      median: '—',
      missing: 'A pre-2017 category: AMFI names no peer group.',
    })
    // The note describes the peers; it is never the reason, even with no ranking and no reason given.
    expect(categoryPosition(category({ periods: [] }), period(5), 5).missing).toBe('No category ranking in this report.')
    // A ranking exists but has no 10-year entry.
    const p10 = period(10, { cagrPct: null, missing: 'NAVs start 3 Jan 2018: fewer than 10 years stored.' })
    expect(categoryPosition(category(), p10, 10).missing).toBe('NAVs start 3 Jan 2018: fewer than 10 years stored.')
    expect(categoryPosition(category(), period(5), 5).missing).toBe('No category ranking for 5 years.')
    expect(categoryPosition(category(), period(3), 3).missing).toBe('Not placed in the category ranking for 3 years.')
  })

  it("gives a left-out drawdown window the API's own line for it", () => {
    const r = report(1)
    expect(drawdownMissing(r.risk, 10)).toBe('10 years: not enough history (the NAVs start on 3 Jan 2018, after 30 Oct 2016)')
    expect(drawdownMissing(r.risk, 3)).toBe('3 years: not in this report.')
    expect(drawdownMissing({ ...r.risk, drawdownsMissing: [] }, null)).toBe('No NAVs to measure a fall on.')
  })

  it('says a drawdown that has not recovered is not recovered, by the as-of day', () => {
    const r = report(1)
    expect(recoveryText(r.risk.drawdowns[0], r.asOf)).toBe('Not recovered by 30 Oct 2026')
    expect(recoveryText(r.risk.drawdowns[1], r.asOf)).toBe('Recovered 24 Nov 2020')
    expect(currentDrawdownText(r.risk)).toBe('−9.75% from its highest NAV stored (₹50.00 on 26 Sep 2024).')
    expect(currentDrawdownText({ ...r.risk, currentDrawdownPct: 0 })).toBe('At its highest NAV stored (₹50.00 on 26 Sep 2024).')
    expect(currentDrawdownText({ ...r.risk, currentDrawdownPct: null })).toBe('—')
  })

  it('counts rolling windows against the benchmark only when there were some', () => {
    const roll: MutualFundRolling = {
      years: 3, windows: 1500, firstEnd: '2021-01-04', lastEnd: '2026-10-30', lowestPct: 2.1, lowestEnd: '2023-03-23',
      highestPct: 25.2, highestEnd: '2024-09-26', medianPct: 12.3, belowZeroPct: 0, benchmarkCompared: 1234, aboveBenchmarkPct: 62.47,
    }
    expect(rollingAboveText(roll)).toBe('62.5% of the 1,234 windows with a benchmark return over the same dates')
    expect(rollingAboveText({ ...roll, benchmarkCompared: 0, aboveBenchmarkPct: null })).toBeNull()
  })
})

describe('compare', () => {
  it('reads codes from the address: each once, at most four', () => {
    expect(parseCompareCodes('120716,100822')).toEqual({ codes: [120716, 100822], dropped: 0 })
    expect(parseCompareCodes(' 1, 2,2,x,-3,0,4,5,6')).toEqual({ codes: [1, 2, 4, 5], dropped: 1 })
    expect(parseCompareCodes(null)).toEqual({ codes: [], dropped: 0 })
    expect(compareHref([120716, 100822])).toBe('/funds/compare?codes=120716,100822')
  })

  it('builds one cell per fund, in the order the funds came, with every reason in text', () => {
    const a = report(120716)
    const b = report(100822, {
      benchmark: { ...a.benchmark, indexFund: true },
      cost: { ...a.cost, ter: null, terMissing: 'Not in the latest TER file.' },
      category: category({ periods: [], missing: 'A pre-2017 category: AMFI names no peer group.' }),
      risk: { ...a.risk, volatility: null, volatilityMissing: 'Volatility needs a year of NAVs.', drawdowns: [a.risk.drawdowns[1]], drawdownsMissing: ['5 years: not enough history (the NAVs start on 3 Jan 2024, after 30 Oct 2021)'] },
    })
    const sections = compareSections([a, b])
    expect(sections.map((s) => s.title)).toEqual([
      'CAGR',
      'Category position by return',
      'Against the benchmark (CAGR difference)',
      '₹10,000 a month SIP: value',
      '₹2,00,000 lump sum: value',
      'Risk',
      'Cost and history',
    ])
    const row = (key: string) => sections.flatMap((s) => s.rows).find((r) => r.key === key)!

    expect(row('cagr-1').cells.map((c) => c.text)).toEqual(['+7.38%', '+7.38%'])
    expect(row('cagr-3').cells[0]).toEqual({ text: '—', missing: 'History starts 3 Jan 2024.' })
    expect(row('rank-1').cells).toEqual([
      { text: '4th of 31', sub: 'median +5.20%' },
      { text: '—', missing: 'A pre-2017 category: AMFI names no peer group.' },
    ])
    expect(row('excess-1').cells[0].sub).toBe('benchmark +6.10%')
    expect(row('excess-1').cells[1].sub).toBe('tracking difference · benchmark +6.10%')
    expect(row('sip-1').cells[0]).toEqual({ text: '₹1,24,500', sub: 'XIRR 7.10% · ₹1,20,000 put in' })
    expect(row('sip-3').cells[0]).toEqual({ text: '—', missing: 'History starts 3 Jan 2024.' })
    expect(row('lump-1').cells[0].text).toBe('₹2,14,876')
    expect(row('dd-5').cells[0]).toMatchObject({ text: '−15.91%', sub: '26 Sep 2024 → 3 Mar 2025' })
    expect(row('dd-5').cells[1]).toEqual({ text: '—', missing: '5 years: not enough history (the NAVs start on 3 Jan 2024, after 30 Oct 2021)' })
    expect(row('volatility').cells[1]).toEqual({ text: '—', missing: 'Volatility needs a year of NAVs.' })
    expect(row('dd-all').cells[0].text).toBe('−38.20%')
    expect(row('ter').cells).toEqual([
      { text: '0.58%', sub: 'on 31 Oct 2026' },
      { text: '—', missing: 'Not in the latest TER file.' },
    ])
    expect(row('history').cells[0]).toEqual({ text: '3 Jan 2018', sub: '2,163 NAVs, complete' })
    // Never a zero for a figure that is not known.
    for (const s of sections) for (const r of s.rows) for (const c of r.cells) if (c.text === '—') expect(c.missing).toBeTruthy()
  })
})

describe('the explorer', () => {
  it('reads its state from the address, and drops what it does not know', () => {
    // Direct and growth, with figures: what someone new to funds compares.
    expect(readExploreState(new URLSearchParams(''))).toEqual({
      search: '',
      type: '',
      category: '',
      plan: 'direct',
      option: 'growth',
      allHistory: false,
      sort: 'name',
      dir: '',
      page: 1,
    })
    expect(
      readExploreState(
        new URLSearchParams('q=hdfc&type=liquid&category=large%20cap&plan=regular&option=idcw&history=all&sort=return3y&dir=asc&page=3'),
      ),
    ).toEqual({
      search: 'hdfc',
      type: 'liquid',
      category: 'large cap',
      plan: 'regular',
      option: 'idcw',
      allHistory: true,
      sort: 'return3y',
      dir: 'asc',
      page: 3,
    })
    expect(readExploreState(new URLSearchParams('plan=all&option=all'))).toMatchObject({ plan: '', option: '' })
    expect(readExploreState(new URLSearchParams('plan=both&option=x&history=some&sort=rating&dir=up&page=-2'))).toMatchObject({
      plan: 'direct',
      option: 'growth',
      allHistory: false,
      sort: 'name',
      dir: '',
      page: 1,
    })
  })

  it('writes back only what differs from the defaults, so the plain view has a plain address', () => {
    const plain = readExploreState(new URLSearchParams(''))
    expect(exploreParams(plain).toString()).toBe('')
    expect(exploreParams({ ...plain, search: ' axis ', sort: 'ter', page: 2 }).toString()).toBe('q=axis&sort=ter&page=2')
    expect(exploreParams({ ...plain, plan: '', option: 'idcw', allHistory: true }).toString()).toBe('plan=all&option=idcw&history=all')
    // What it writes, it reads back.
    const both = { ...plain, plan: '', option: '', allHistory: true }
    expect(readExploreState(exploreParams(both))).toEqual(both)
  })

  it('opens by name, and runs a return highest first and a cost or a swing lowest first unless turned round', () => {
    const plain = readExploreState(new URLSearchParams(''))
    expect(exploreDirection(plain)).toBe('asc')
    expect(exploreDirection({ sort: 'return5y', dir: '' })).toBe('desc')
    expect(exploreDirection({ sort: 'ter', dir: '' })).toBe('asc')
    expect(exploreDirection({ sort: 'volatility', dir: 'desc' })).toBe('desc')
    expect(exploreQuery({ ...plain, plan: 'regular', sort: 'return1y', page: 3 })).toBe(
      'plan=regular&option=growth&fullHistory=true&sort=return1y&dir=desc&skip=100&take=50',
    )
    expect(exploreQuery({ ...plain, plan: '', option: '', allHistory: true })).toBe('sort=name&dir=asc&skip=0&take=50')
  })

  it('says which rows are on screen', () => {
    expect(exploreRange(50, 50, 3123)).toBe('Rows 51–100 of 3,123')
    expect(exploreRange(0, 0, 0)).toBe('No rows of 0')
  })

  it('links a scheme to its report and its calculator under /funds', () => {
    expect(reportHref(120716)).toBe('/funds/120716')
    expect(calculatorHref(120716)).toBe('/funds/calculators?code=120716')
  })
})

describe('jobs', () => {
  const analytics: MutualFundAnalyticsCoverage = {
    benchmarks: [],
    benchmarkSync: { trigger: 'nightly', startedUtc: '2026-10-30T18:00:00Z', finishedUtc: '2026-10-30T18:02:00Z', ok: true, message: 'ok', reached: '2026-10-30' },
    terLatestDate: null,
    terSchemes: 0,
    terSync: null,
    statsAsOf: null,
    statsSchemes: 0,
    statsComputedUtc: null,
    statsRun: null,
    requested: ['TER'],
  }

  it("finds each job's last run and whether it waits for its turn", () => {
    expect(jobRun(analytics, 'benchmarks')?.reached).toBe('2026-10-30')
    expect(jobRun(analytics, 'ter')).toBeNull()
    expect(jobRequested(analytics, 'ter')).toBe(true)
    expect(jobRequested(analytics, 'stats')).toBe(false)
  })
})

describe('the report words', () => {
  it('leaves the words of fact alone', () => {
    expect(reportWords('The highest 3-year return was above the benchmark; the lowest below it. Holdings, threshold, stopped, starts.')).toEqual([])
    expect(reportWords('A top pick with a 5-star rating that will outperform; consider it, avoid the rest.')).toEqual([
      'top',
      'star',
      'rating',
      'outperform',
      'consider',
      'avoid',
    ])
  })
})

describe('the report’s In short box', () => {
  const sip = (years: number, instalment: number, invested: number, value: number) => ({
    years,
    sip: {
      instalment,
      instalments: years * 12,
      firstDate: '2016-11-01',
      lastDate: '2026-10-01',
      valuedOn: '2026-10-30',
      invested,
      units: 1,
      value,
      gain: value - invested,
      xirrPct: 12,
    },
    lumpSum: null,
    missing: null,
  })

  it('says what the fund is, what ₹5,000 a month became, its deepest fall in rupees and its cost beside its type', () => {
    const r = report(101, {
      typeId: 'large-cap',
      examples: [sip(5, 10000, 600000, 824600), sip(10, 10000, 1200000, 2211200)],
      cost: { ...report(101).cost, peerTerMedianPct: 0.21, peerTerFunds: 4 },
    })
    expect(inShort(r, { today: true })).toEqual([
      {
        key: 'type',
        label: 'What it is',
        text: 'Large cap fund, usual risk very high. Puts at least 80% in shares of India’s 100 biggest listed companies by market value.',
      },
      {
        key: 'sip',
        label: '₹5,000 a month',
        text: '₹5,000 a month for the last 5 years, ₹3,00,000 in all, would be about ₹4,12,300 today; for the last 10 years, ₹6,00,000 in all, about ₹11,05,600.',
      },
      {
        key: 'fall',
        label: 'Deepest fall',
        text: '₹1,00,000 in it on 17 Jan 2020 showed as ₹61,800 on 23 Mar 2020, and was back by 24 Nov 2020, 8 months after the low.',
      },
      {
        key: 'cost',
        label: 'Yearly cost',
        text: '0.58% of the money in it each year (TER), against 0.21% for the middle of the 4 direct-plan funds of its type.',
      },
    ])
    expect(SHORT_SIP).toBe(5000)
  })

  it('for an index fund, compares with funds of the same index and gives the tracking difference', () => {
    const r = report(102, {
      typeId: 'index-nifty-50',
      examples: [sip(5, 5000, 300000, 401234)],
      returns: [period(1, { excessPct: -0.2 }), period(5, { excessPct: -0.418 })],
      benchmark: { ...report(102).benchmark, indexFund: true },
      category: category({ peerBasis: 'index' }),
      cost: { ...report(102).cost, ter: { ...report(102).cost.ter!, thisPlanPct: 0.18 }, peerTerMedianPct: 0.2, peerTerFunds: 27 },
      risk: { ...report(102).risk, drawdowns: [report(102).risk.drawdowns[0]] },
    })
    const lines = inShort(r, { today: false })
    expect(lines.map((l) => l.key)).toEqual(['type', 'sip', 'fall', 'cost', 'tracking'])
    expect(lines[1].text).toBe('₹5,000 a month for the last 5 years, ₹3,00,000 in all, would be about ₹4,01,200 on 30 Oct 2026.')
    expect(lines[2].text).toBe('₹1,00,000 in it on 26 Sep 2024 showed as ₹84,100 on 3 Mar 2025, and was not back by 30 Oct 2026.')
    expect(lines[3].text).toBe('0.18% of the money in it each year (TER), against 0.20% for the middle of the 27 direct-plan funds that copy the same index.')
    expect(lines[4].text).toBe('Over the last 5 years it grew 0.42 points a year less than the NIFTY 50 TRI it copies (the tracking difference).')
  })

  it('leaves out a line it has no figures for, and gives no comparison against a single peer', () => {
    const r = report(103, {
      returns: [period(1, { excessPct: 0.001 })],
      benchmark: { ...report(103).benchmark, indexFund: true },
      cost: { ...report(103).cost, peerTerMedianPct: 0.5, peerTerFunds: 1 },
      risk: { ...report(103).risk, drawdowns: [] },
    })
    const lines = inShort(r, { today: true })
    expect(lines.map((l) => l.key)).toEqual(['cost', 'tracking'])
    expect(lines[0].text).toBe('0.58% of the money in it each year (TER).')
    expect(lines[1].text).toBe('Over the last year it grew as much as the NIFTY 50 TRI it copies.')
    expect(inShort(report(104, { typeId: 'no-such-type', cost: { ...report(104).cost, ter: null } }), { today: true }).map((l) => l.key)).toEqual(['fall'])
  })

  it('gives Compare the same figures as rows, one cell a fund, each blank with its reason', () => {
    const active = report(201, {
      typeId: 'large-cap',
      examples: [sip(5, 10000, 600000, 824600)],
      cost: { ...report(201).cost, peerTerMedianPct: 0.21, peerTerFunds: 4 },
    })
    const index = report(202, {
      typeId: 'index-nifty-50',
      examples: [sip(5, 10000, 600000, 802468), sip(10, 10000, 1200000, 2233698)],
      returns: [period(5, { excessPct: -0.25 })],
      benchmark: { ...report(202).benchmark, indexFund: true },
      category: category({ peerBasis: 'index' }),
      risk: { ...report(202).risk, drawdowns: [report(202).risk.drawdowns[0]] },
    })
    const section = compareInShort([active, index])
    expect(section.title).toBe('In short')
    const row = (key: string) => section.rows.find((r) => r.key === key)!.cells
    expect(section.rows.map((r) => r.key)).toEqual(['short-type', 'short-sip-5', 'short-sip-10', 'short-fall', 'short-cost', 'short-tracking'])
    expect(row('short-type')).toEqual([
      { text: 'Large cap fund', sub: 'usual risk very high' },
      { text: 'Nifty 50 index fund', sub: 'usual risk very high' },
    ])
    expect(row('short-sip-5')).toEqual([
      { text: '₹4,12,300', sub: '₹3,00,000 put in' },
      { text: '₹4,01,200', sub: '₹3,00,000 put in' },
    ])
    expect(row('short-sip-10')[0]).toEqual({ text: '—', missing: 'Not in this report.' })
    expect(row('short-sip-10')[1]).toEqual({ text: '₹11,16,800', sub: '₹6,00,000 put in' })
    expect(row('short-fall')).toEqual([
      { text: '₹61,800', sub: 'on 23 Mar 2020; back by 24 Nov 2020' },
      { text: '₹84,100', sub: 'on 3 Mar 2025; not back by 30 Oct 2026' },
    ])
    expect(row('short-cost')).toEqual([
      { text: '0.58%', sub: 'middle of its 4: 0.21%' },
      { text: '0.58%', sub: undefined },
    ])
    expect(row('short-tracking')).toEqual([
      { text: '—', missing: 'Not an index fund.' },
      { text: '−0.25 pp', sub: 'over 5 years, against NIFTY 50 TRI' },
    ])
    // Without an index fund there is no tracking row.
    expect(compareInShort([active, report(203)]).rows.map((r) => r.key)).not.toContain('short-tracking')
  })

  it('says an ELSS index fund’s money is locked in for 3 years, on its type line', () => {
    const elss = report(151165, { typeId: 'index-nifty-50', scheme: { ...report(151165).scheme, lockInYears: 3 } })
    expect(inShort(elss, { today: true })[0].text).toBe(
      'Nifty 50 index fund, usual risk very high. Copies the Nifty 50: the 50 biggest companies on the National Stock Exchange, in the index’s own weights. Money put in it cannot be taken out for 3 years: a tax-saver (ELSS) lock-in.',
    )
    expect(compareInShort([elss, report(204, { typeId: 'index-nifty-50' })]).rows[0].cells.map((c) => c.sub)).toEqual([
      'usual risk very high · 3-year lock-in',
      'usual risk very high',
    ])
  })
})

describe('a young fund’s deepest fall', () => {
  // The Nifty 50 type's typical fall, as the types answer gives it (mf_type_stats).
  const NIFTY_FALL = { schemeCode: 120307, schemeName: 'Typical Nifty 50 Fund', fallPct: -38.11, peak: '2020-01-14', trough: '2020-03-23', recovered: '2020-11-09' }
  const typeFall = (id: string) => (id === 'index-nifty-50' ? NIFTY_FALL : null)
  const lastFall = report(1).risk.drawdowns[0]
  /** An index fund whose NAVs start on `start`, its deepest fall the one in 2022. */
  const young = (code: number, name: string, start: string) =>
    report(code, {
      typeId: 'index-nifty-50',
      scheme: { ...report(code).scheme, schemeName: name, firstNavDate: start },
      history: { ...report(code).history, firstDate: start },
      risk: {
        ...report(code).risk,
        drawdowns: [{ ...lastFall, years: null, start, maxDrawdownPct: -16.6, peak: '2022-01-17', trough: '2022-06-17', recovery: '2022-11-28' }],
      },
    })
  const old = report(118482, {
    typeId: 'index-nifty-50',
    scheme: { ...report(118482).scheme, schemeName: 'Bandhan Nifty 50 Index Fund', firstNavDate: '2013-01-02' },
    history: { ...report(118482).history, firstDate: '2013-01-02' },
  })
  const navi = young(149039, 'Navi Nifty 50 Index Fund', '2021-07-16')
  const kotak = young(148978, 'Kotak Nifty 50 Index Fund', '2021-06-24')

  it('in the report, adds the fall a typical fund of its type had before its NAVs start', () => {
    const fall = inShort(navi, { today: true, typeFall }).find((l) => l.key === 'fall')!
    expect(fall.text).toBe(
      '₹1,00,000 in it on 17 Jan 2022 showed as ₹83,400 on 17 Jun 2022, and was back by 28 Nov 2022, 5 months after the low. ' +
        'Its NAVs start on 16 Jul 2021, after a typical fund of its type fell from ₹1,00,000 to about ₹61,900 (Jan 2020 to Mar 2020).',
    )
    // A fund that was there for it, a type with no typical fall, or the types not known yet: its own fall alone.
    for (const [r, tf] of [[old, typeFall], [navi, () => null], [navi, undefined]] as const)
      expect(inShort(r, { today: true, typeFall: tf }).find((l) => l.key === 'fall')!.text).not.toContain('NAVs start')
    // With no fall of its own stored, the type's still says what it missed.
    const none = { ...navi, risk: { ...navi.risk, drawdowns: [] } }
    expect(inShort(none, { today: true, typeFall }).find((l) => l.key === 'fall')!.text).toMatch(/^Its NAVs start on 16 Jul 2021, after/)
  })

  it('in Compare, puts it in the fund’s cell, and says in one line that the deepest falls cover different dates', () => {
    const cells = compareInShort([navi, kotak, old], typeFall).rows.find((r) => r.key === 'short-fall')!.cells
    expect(cells.map((c) => c.text)).toEqual(['₹83,400', '₹83,400', '₹61,800'])
    expect(cells[0].note).toBe('Its NAVs start on 16 Jul 2021, after a typical fund of its type fell from ₹1,00,000 to about ₹61,900 (Jan 2020 to Mar 2020).')
    expect(cells[1].note).toMatch(/^Its NAVs start on 24 Jun 2021, after/)
    expect(cells[2].note).toBeUndefined()
    expect(compareFallNote([navi, kotak, old])).toBe(
      'The deepest falls cover different dates: the NAVs of Navi Nifty 50 Index Fund (from 16 Jul 2021) and Kotak Nifty 50 Index Fund (from 24 Jun 2021) ' +
        'start after Bandhan Nifty 50 Index Fund’s deepest fall began on 17 Jan 2020, so that fall is not in their figures.',
    )
    expect(compareFallNote([navi, old])).toMatch(/Navi Nifty 50 Index Fund \(from 16 Jul 2021\) start after .* so that fall is not in its figure\.$/)
    // Funds that were all there for every deepest fall among them: no line.
    expect(compareFallNote([navi, kotak])).toBeNull()
    expect(compareFallNote([old, report(2)])).toBeNull()
  })

  it('reads the typical falls from the types answer, none before it arrives', () => {
    const types: MutualFundTypes = { asOf: '2026-12-07', computedUtc: '2026-12-07T23:16:07Z', notes: [], types: [
      { id: 'index-nifty-50', name: 'Nifty 50 index fund', family: 'other' as const, forBeginners: true, stats: { typicalFall: NIFTY_FALL } as MutualFundTypeStats },
      { id: 'liquid', name: 'Liquid fund', family: 'debt' as const, forBeginners: true, stats: null },
    ] }
    expect(typeFallOf(types)('index-nifty-50')).toEqual(NIFTY_FALL)
    expect(typeFallOf(types)('liquid')).toBeUndefined()
    expect(typeFallOf(undefined)('index-nifty-50')).toBeUndefined()
  })
})

describe('a scheme’s option', () => {
  it('reads Growth or IDCW whatever AMFI calls it, and AMFI’s own words for another option', () => {
    expect(schemeOptionText({ option: 'growth', optionLabel: 'GROWTH Option' })).toBe('Growth')
    expect(schemeOptionText({ option: 'idcw', optionLabel: 'Dividend Payout Option' })).toBe('IDCW')
    expect(schemeOptionText({ option: 'other', optionLabel: 'Bonus Option' })).toBe('Bonus Option')
    expect(schemeOptionText({ option: 'unknown', optionLabel: null })).toBe('Not stated')
  })
})

describe("Compare's example", () => {
  it('asks the explorer for a type’s lowest-cost direct growth funds with figures', () => {
    expect(lowestCostQuery('index-nifty-50', 3)).toBe(
      'type=index-nifty-50&plan=direct&option=growth&fullHistory=true&sort=ter&dir=asc&skip=0&take=3',
    )
  })
})

describe("the mutual fund pages' own words", () => {
  const sources = import.meta.glob(
    [
      '../pages/data/MutualFund*.tsx',
      '../pages/funds/*.tsx',
      '!../pages/funds/*.test.tsx',
      './mutualFunds.ts',
      './fundCalc.ts',
      './startHere.ts',
      './startHereText.ts',
      './fundTypes.ts',
      './fundReportShort.ts',
    ],
    {
      query: '?raw',
      import: 'default',
      eager: true,
    },
  ) as Record<string, string>

  /**
   * The text a reader can see: string and template literals and JSX text,
   * after comments and the word list are taken out. A template's ${…} is
   * code, not text (`b.top` is a field).
   */
  function uiText(source: string): string[] {
    const code = source
      .replace(/\/\/ report-words:start[\s\S]*?\/\/ report-words:end/g, '')
      .replace(/\/\*[\s\S]*?\*\//g, ' ')
      .replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1')
    const literals = [...code.matchAll(/(?<![A-Za-z])'((?:[^'\\\n]|\\.)*)'|"((?:[^"\\\n]|\\.)*)"|`((?:[^`\\]|\\.)*)`/g)].map(
      (m) => m[1] ?? m[2] ?? (m[3] ?? '').replace(/\$\{[^}]*\}/g, ' '),
    )
    const jsx = [...code.matchAll(/>([^<>{}]*[A-Za-z][^<>{}]*)</g)].map((m) => m[1])
    return [...literals, ...jsx]
  }

  it('reads the files it means to', () => {
    const files = Object.keys(sources)
    expect(files.filter((f) => f.includes('pages/data/MutualFund')).length).toBe(1)
    expect(files.filter((f) => f.includes('pages/funds/')).length).toBe(12)
    expect(files.filter((f) => f.endsWith('fundTypes.ts')).length).toBe(1)
    expect(files.filter((f) => f.includes('startHere')).length).toBe(2)
    const all = Object.values(sources).flatMap(uiText).join('\n')
    // A scanner that stopped finding text would pass vacuously.
    expect(all).toContain('Trailing returns')
    expect(all).toContain('Compare funds')
    expect(all).toContain('Report data')
    expect(all).toContain('Not recovered by')
    expect(all).toContain('Avg yearly growth, past 10 years')
    expect(all).toContain('Growth a year, past')
    expect(all).toContain('subject to market risks')
    expect(all).toContain('What can go wrong')
    expect(all).toContain('How each fund type did')
    expect(all).toContain('Safe-ish, for money needed soon')
  })

  it('catches a planted word, so the scan is not vacuous', () => {
    expect(reportWords(uiText('const x = <p className="a">The best fund to buy</p>').join(' '))).toEqual(['best', 'buy'])
    expect(reportWords(uiText('const y = `${b.top} is the worst`').join(' '))).toEqual(['worst'])
    // "Worst year" names a measured figure; "the worst fund" is a verdict.
    expect(reportWords('Worst year −25.9%; in its worst 12 months it lost 38%.')).toEqual([])
    expect(reportWords('The worst fund of the year')).toEqual(['worst'])
  })

  it('never ranks, rates or advises', () => {
    const found = Object.entries(sources).flatMap(([file, text]) =>
      uiText(text).flatMap((t) => reportWords(t).map((w) => `${file.replace(/^.*\//, '')}: "${w}" in ${JSON.stringify(t.trim().slice(0, 80))}`)),
    )
    expect(found).toEqual([])
  })
})
