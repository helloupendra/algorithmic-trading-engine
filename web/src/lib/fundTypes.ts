/**
 * Mutual funds → Fund types: every kind of fund SEBI allows, in plain words.
 * One entry per type the API knows (FundTypes.cs; a C# test checks every id
 * is here): a plain name, what it is, who it is for, its usual risk and how
 * long money usually stays in it. The words follow SEBI's categorisation
 * circular of 6 Oct 2017 (SEBI/HO/IMD/DF3/CIR/P/2017/114) and its later
 * changes, and AMFI's investor education; they describe kinds of funds, never
 * a fund, and say nothing about what one person ought to do.
 *
 * The figures beside them come from the nightly ranking (GET
 * api/MutualFunds/types): past, not promised. typeSentences writes the
 * comparison's few sentences from those figures, never from fixed text.
 */

import { formatInrWhole } from './format'
import type { MutualFundType, MutualFundTypeStats } from './mutualFunds'

export type Family = MutualFundType['family']

/**
 * The riskometer's six steps in four: Low (SEBI's Low and Low to Moderate),
 * Medium (Moderate and Moderately High), High, Very high. The usual level for
 * the type; a fund's own riskometer is on its factsheet and can change month
 * to month.
 */
export type Risk = 'low' | 'medium' | 'high' | 'very-high'

export const RISK_LABEL: Record<Risk, string> = {
  low: 'Low',
  medium: 'Medium',
  high: 'High',
  'very-high': 'Very high',
}

/** For sorting the risk column: low first. */
export const RISK_ORDER: Record<Risk, number> = { low: 0, medium: 1, high: 2, 'very-high': 3 }

export const FAMILIES: readonly { key: Family; title: string; text: string }[] = [
  {
    key: 'debt',
    title: 'Safe-ish, for money needed soon',
    text: 'Debt funds lend your money to the government, banks and companies, and earn the interest. They move far less than shares, but they are not a bank deposit: a borrower can fail to pay, and when interest rates rise, the price of older loans falls.',
  },
  {
    key: 'hybrid',
    title: 'A mix of shares and bonds',
    text: 'Hybrid funds keep part of the money in shares and part in bonds, in a mix the type fixes. The more shares, the more the fund grows over many years and the more it can fall on the way.',
  },
  {
    key: 'equity',
    title: 'Shares, for 5 years or more',
    text: 'Equity funds put most of the money in company shares. Over many years shares have grown more than bonds, but they can fall by a third or more in a few months and stay down for a year or two, so this is money that can wait.',
  },
  {
    key: 'other',
    title: 'Copies of an index, and other wrappers',
    text: 'Index funds and ETFs copy a market index instead of choosing shares, so their yearly cost is low. Here too are funds of funds, gold and silver, and funds for a child or for retirement with a lock-in.',
  },
]

export interface FundTypeInfo {
  /** The name a beginner reads: "Liquid fund". */
  plain: string
  /** What it is, in a sentence or two, with SEBI's rule where there is one. */
  what: string
  /** Why it exists and who it is meant for. */
  who: string
  risk: Risk
  /** How long money usually stays in it: "A few days to a few months". */
  time: string
}

export const FUND_TYPE_INFO: Record<string, FundTypeInfo> = {
  // ---------- debt ----------
  overnight: {
    plain: 'Overnight fund',
    what: 'Lends only for one day at a time, mostly to banks against government bonds.',
    who: 'For parking money for a few days with almost no ups and downs. It earns a little less than a liquid fund.',
    risk: 'low',
    time: 'A day to a few weeks',
  },
  liquid: {
    plain: 'Liquid fund',
    what: 'Lends for up to 91 days at a time to the government, banks and large companies.',
    who: 'For emergency money and money needed within a year. Money taken out usually reaches the bank the next working day.',
    risk: 'low',
    time: 'A few days to a year',
  },
  'money-market': {
    plain: 'Money market fund',
    what: 'Lends for up to one year at a time, in money market papers such as treasury bills and bank certificates of deposit.',
    who: 'For money needed in a few months to a year, a little longer than a liquid fund.',
    risk: 'low',
    time: '3 months to a year',
  },
  'ultra-short': {
    plain: 'Ultra short duration fund',
    what: 'Lends so that its loans are repaid in 3 to 6 months on average (SEBI measures this as Macaulay duration).',
    who: 'For money needed in 3 to 6 months or a little more.',
    risk: 'low',
    time: '3 to 6 months',
  },
  'low-duration': {
    plain: 'Low duration fund',
    what: 'Lends so that its loans are repaid in 6 to 12 months on average.',
    who: 'For money needed in 6 months to a year.',
    risk: 'low',
    time: '6 months to a year',
  },
  'short-duration': {
    plain: 'Short duration debt fund',
    what: 'Lends so that its loans are repaid in 1 to 3 years on average.',
    who: 'For money needed in 1 to 3 years, such as a planned purchase or a wedding.',
    risk: 'medium',
    time: '1 to 3 years',
  },
  'medium-duration': {
    plain: 'Medium duration fund',
    what: 'Lends so that its loans are repaid in 3 to 4 years on average.',
    who: 'For money kept 3 years or more. A rise in interest rates pulls it down more than a short duration fund.',
    risk: 'medium',
    time: '3 to 4 years',
  },
  'medium-long-duration': {
    plain: 'Medium to long duration fund',
    what: 'Lends so that its loans are repaid in 4 to 7 years on average.',
    who: 'For money kept 4 years or more, by someone who accepts that its price moves with interest rates.',
    risk: 'medium',
    time: '4 years or more',
  },
  'long-duration': {
    plain: 'Long duration fund',
    what: 'Lends so that its loans are repaid in more than 7 years on average.',
    who: 'For money kept 7 years or more. Its price moves the most of all debt funds when interest rates change.',
    risk: 'medium',
    time: '7 years or more',
  },
  'dynamic-bond': {
    plain: 'Dynamic bond fund',
    what: 'Lends for short or long periods as the fund manager reads interest rates, with no fixed duration.',
    who: 'For money kept 3 years or more, by someone content to let the manager change how long it lends.',
    risk: 'medium',
    time: '3 years or more',
  },
  'corporate-bond': {
    plain: 'Corporate bond fund',
    what: 'Puts at least 80% in bonds of companies rated AA+ or AAA, the two highest credit grades.',
    who: 'For money kept 2 to 3 years or more, earning a little more than government bonds for a small risk of a company not paying.',
    risk: 'medium',
    time: '2 to 3 years or more',
  },
  'credit-risk': {
    plain: 'Credit risk fund',
    what: 'Puts at least 65% in bonds rated AA or lower, below the two highest credit grades, which pay more interest because they are less safe.',
    who: 'For someone who accepts that a borrower may not pay back. Several of these funds lost money when companies failed in 2018–2020.',
    risk: 'high',
    time: '3 years or more',
  },
  'banking-psu': {
    plain: 'Banking and PSU fund',
    what: 'Puts at least 80% in bonds of banks, public sector companies and public financial institutions.',
    who: 'For money kept 2 to 3 years, lending mostly to borrowers backed by the government or regulated as banks.',
    risk: 'medium',
    time: '2 to 3 years',
  },
  gilt: {
    plain: 'Gilt fund',
    what: 'Puts at least 80% in government bonds, of any length.',
    who: 'For money kept 3 years or more with almost no risk of a borrower not paying; its price still moves with interest rates.',
    risk: 'medium',
    time: '3 years or more',
  },
  'gilt-10y': {
    plain: '10-year gilt fund',
    what: 'Puts at least 80% in government bonds and keeps its loans at about 10 years on average.',
    who: 'For money kept many years, by someone who accepts large price swings when interest rates move.',
    risk: 'medium',
    time: '5 years or more',
  },
  floater: {
    plain: 'Floater fund',
    what: 'Puts at least 65% in loans whose interest rate is reset now and then, so it moves less when rates change.',
    who: 'For money kept 1 to 3 years, earning more when interest rates rise.',
    risk: 'medium',
    time: '1 to 3 years',
  },
  'debt-sectoral': {
    plain: 'Debt fund for one sector',
    what: 'Lends mostly to borrowers of one sector, under a category AMFI lists since 2026.',
    who: 'For someone who knows that sector, since its borrowers rise and fall together.',
    risk: 'medium',
    time: '3 years or more',
  },
  'debt-older': {
    plain: 'Debt fund under a pre-2017 category',
    what: 'A debt fund AMFI still files under a category from before SEBI’s 2017 list.',
    who: 'Mostly older schemes; the categories above describe what is offered now.',
    risk: 'medium',
    time: 'Depends on the fund',
  },

  // ---------- hybrid ----------
  'conservative-hybrid': {
    plain: 'Conservative hybrid fund',
    what: 'Keeps 75–90% in bonds and 10–25% in shares.',
    who: 'For money kept 3 years or more by someone who wants a little of the growth of shares with smaller falls.',
    risk: 'medium',
    time: '3 years or more',
  },
  'balanced-hybrid': {
    plain: 'Balanced hybrid fund',
    what: 'Keeps 40–60% in shares and 40–60% in bonds.',
    who: 'For money kept 3 to 5 years or more, half in each.',
    risk: 'high',
    time: '3 to 5 years or more',
  },
  'aggressive-hybrid': {
    plain: 'Aggressive hybrid fund',
    what: 'Keeps 65–80% in shares and 20–35% in bonds.',
    who: 'For money kept 5 years or more; it rises and falls almost as much as a share fund.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'balanced-advantage': {
    plain: 'Balanced advantage fund',
    what: 'Moves money between shares and bonds by a set rule: fewer shares when prices look high, more when they look low.',
    who: 'For money kept 3 years or more by someone who wants smaller falls than a share fund and some of its growth.',
    risk: 'high',
    time: '3 years or more',
  },
  'multi-asset': {
    plain: 'Multi asset fund',
    what: 'Keeps at least 10% each in three or more kinds of asset, such as shares, bonds and gold.',
    who: 'For money kept 5 years or more, spread across things that do not all move together.',
    risk: 'high',
    time: '5 years or more',
  },
  'equity-savings': {
    plain: 'Equity savings fund',
    what: 'Keeps at least 65% in shares, much of it matched by futures so the price risk cancels out, and at least 10% in bonds.',
    who: 'For money kept 3 years or more by someone who wants a steadier fund taxed like a share fund.',
    risk: 'medium',
    time: '3 years or more',
  },
  arbitrage: {
    plain: 'Arbitrage fund',
    what: 'Earns the small gap between a share’s price today and its price in the futures market, taking both sides at once so the share’s own moves cancel out.',
    who: 'For money kept a few months to a year, earning about what a liquid fund earns and taxed like a share fund.',
    risk: 'low',
    time: '3 months to a year',
  },
  'hybrid-older': {
    plain: 'Hybrid fund under a pre-2017 category',
    what: 'A mix of shares and bonds AMFI still files under a category from before SEBI’s 2017 list.',
    who: 'Mostly older schemes; the categories above describe what is offered now.',
    risk: 'high',
    time: 'Depends on the fund',
  },

  // ---------- equity ----------
  'large-cap': {
    plain: 'Large cap fund',
    what: 'Puts at least 80% in shares of India’s 100 biggest listed companies by market value.',
    who: 'For money kept 5 years or more, in the biggest and most established companies.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'large-mid-cap': {
    plain: 'Large and mid cap fund',
    what: 'Puts at least 35% in the 100 biggest companies and at least 35% in the next 150.',
    who: 'For money kept 5 years or more, adding mid-sized companies, which can grow faster and fall harder.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'mid-cap': {
    plain: 'Mid cap fund',
    what: 'Puts at least 65% in companies ranked 101st to 250th by market value.',
    who: 'For money kept 7 years or more; mid-sized companies swing more than large ones.',
    risk: 'very-high',
    time: '7 years or more',
  },
  'small-cap': {
    plain: 'Small cap fund',
    what: 'Puts at least 65% in companies ranked 251st and below by market value.',
    who: 'For money kept 7 years or more; small companies can fall by half and take years to come back.',
    risk: 'very-high',
    time: '7 years or more',
  },
  'multi-cap': {
    plain: 'Multi cap fund',
    what: 'Puts at least 25% each in large, mid and small companies (SEBI’s rule since 2021).',
    who: 'For money kept 5 years or more, spread across company sizes in fixed shares.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'flexi-cap': {
    plain: 'Flexi cap fund',
    what: 'Puts at least 65% in shares of companies of any size, in any mix the manager picks.',
    who: 'For money kept 5 years or more, leaving the mix of company sizes to the manager.',
    risk: 'very-high',
    time: '5 years or more',
  },
  focused: {
    plain: 'Focused fund',
    what: 'Holds shares of at most 30 companies.',
    who: 'For money kept 5 years or more; with fewer companies, each one moves the fund more.',
    risk: 'very-high',
    time: '5 years or more',
  },
  value: {
    plain: 'Value fund',
    what: 'Puts at least 65% in shares that look cheap against the company’s earnings or assets.',
    who: 'For money kept 5 years or more; cheap shares can stay cheap for years before they rise.',
    risk: 'very-high',
    time: '5 years or more',
  },
  contra: {
    plain: 'Contra fund',
    what: 'Puts at least 65% in shares that are out of favour now. A fund house may offer a value fund or a contra fund, not both.',
    who: 'For money kept 5 years or more, going against the market’s current mood.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'dividend-yield': {
    plain: 'Dividend yield fund',
    what: 'Puts at least 65% in shares of companies that pay out a large part of their profit as dividends.',
    who: 'For money kept 5 years or more, in companies that share their profit regularly.',
    risk: 'very-high',
    time: '5 years or more',
  },
  elss: {
    plain: 'Tax saver fund (ELSS)',
    what: 'Puts at least 80% in shares; each investment is locked in for 3 years.',
    who: 'For someone in the old income tax regime, who can deduct up to ₹1.5 lakh a year under section 80C. The new regime gives no deduction.',
    risk: 'very-high',
    time: '3 years locked, 5 years or more',
  },
  'sectoral-thematic': {
    plain: 'Sector or theme fund',
    what: 'Puts at least 80% in one sector (banks, technology, pharma) or one theme (consumption, infrastructure).',
    who: 'For someone who already has a spread-out fund and knows that sector; one sector can fall for years while others rise.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'equity-older': {
    plain: 'Equity fund under a pre-2017 category',
    what: 'A share fund AMFI still files under a category from before SEBI’s 2017 list.',
    who: 'Mostly older schemes; the categories above describe what is offered now.',
    risk: 'very-high',
    time: 'Depends on the fund',
  },

  // ---------- index funds, ETFs and the rest ----------
  'index-nifty-50': {
    plain: 'Nifty 50 index fund',
    what: 'Copies the Nifty 50: the 50 biggest companies on the National Stock Exchange, in the index’s own weights.',
    who: 'For money kept 5 years or more. No manager picks shares, so the yearly cost is among the lowest of any share fund.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'index-equity': {
    plain: 'Index fund (other share indices)',
    what: 'Copies a share index other than the Nifty 50: the Sensex, the Nifty Next 50, the Nifty 500, a mid cap or a sector index.',
    who: 'For money kept 5 years or more, in whatever slice of the market the index covers.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'index-debt': {
    plain: 'Index fund (bond indices)',
    what: 'Copies a bond index, often one that ends on a set date (a target maturity fund), holding government or state bonds until then.',
    who: 'For money needed near the index’s end date: kept till then, the interest is known fairly well at the start.',
    risk: 'medium',
    time: 'Until its end date',
  },
  'index-hybrid': {
    plain: 'Index fund (mixed indices)',
    what: 'Copies an index that mixes shares and bonds.',
    who: 'For money kept 3 years or more, in a fixed mix with a low yearly cost.',
    risk: 'high',
    time: '3 years or more',
  },
  'etf-equity': {
    plain: 'Share ETF',
    what: 'Copies a share index and trades on the stock exchange like a share, at the price of the moment.',
    who: 'For someone with a demat account. The yearly cost is very low, but each trade has a broker’s charge.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'etf-debt': {
    plain: 'Bond ETF',
    what: 'Copies a bond index, or holds overnight or liquid lending, and trades on the stock exchange.',
    who: 'For someone with a demat account who wants bond or liquid money they can trade during the day.',
    risk: 'low',
    time: 'Depends on the index',
  },
  'etf-gold': {
    plain: 'Gold ETF',
    what: 'Holds physical gold of 99.5% purity and trades on the stock exchange at about the price of gold.',
    who: 'For someone who wants gold without storing it; gold often rises when shares fall, and has gone years without rising.',
    risk: 'high',
    time: '5 years or more',
  },
  'etf-silver': {
    plain: 'Silver ETF',
    what: 'Holds physical silver and trades on the stock exchange at about the price of silver.',
    who: 'For a small part of money kept many years; silver swings more than gold.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'etf-overseas': {
    plain: 'Overseas ETF',
    what: 'Copies a foreign share index, such as the US Nasdaq 100, and trades on an Indian stock exchange.',
    who: 'For money kept 5 years or more in foreign companies; the rupee’s moves add to the ups and downs.',
    risk: 'very-high',
    time: '5 years or more',
  },
  'etf-hybrid': {
    plain: 'Mixed ETF',
    what: 'Copies an index of shares and bonds and trades on the stock exchange.',
    who: 'For someone with a demat account who wants a fixed mix at a low yearly cost.',
    risk: 'high',
    time: '3 years or more',
  },
  'fof-domestic': {
    plain: 'Fund of funds (India)',
    what: 'Puts its money in other Indian mutual funds or ETFs, often gold or silver ETFs or a mix of funds.',
    who: 'For someone without a demat account who wants what the funds inside it own. Two layers of cost may apply.',
    risk: 'high',
    time: 'Depends on the funds inside',
  },
  'fof-overseas': {
    plain: 'Fund of funds (overseas)',
    what: 'Puts its money in a fund abroad, usually one that holds foreign shares.',
    who: 'For money kept 5 years or more in foreign companies, without a demat account. SEBI caps how much Indian funds may invest abroad.',
    risk: 'very-high',
    time: '5 years or more',
  },
  children: {
    plain: 'Children’s fund',
    what: 'A fund for a child’s needs, locked in for 5 years or until the child turns 18, whichever is earlier.',
    who: 'For money set aside for a child; the lock-in keeps it from being spent early. Its mix of shares and bonds decides its risk.',
    risk: 'high',
    time: '5 years or more (locked)',
  },
  retirement: {
    plain: 'Retirement fund',
    what: 'A fund for retirement, locked in for 5 years or until retirement age, whichever is earlier.',
    who: 'For money set aside for retirement; the lock-in keeps it from being spent early. Its mix of shares and bonds decides its risk.',
    risk: 'high',
    time: '5 years or more (locked)',
  },
  'life-cycle': {
    plain: 'Life cycle fund',
    what: 'A fund for a target year that moves from shares to bonds as the year comes near.',
    who: 'New, with little history yet; not one Start here uses.',
    risk: 'high',
    time: 'Until its target year',
  },
  'close-ended': {
    plain: 'Close-ended scheme',
    what: 'Open for investment only at launch, then runs for a fixed term; units can be traded only on the stock exchange until it ends.',
    who: 'Not for money that may be needed early: the fund house does not take units back before the end.',
    risk: 'medium',
    time: 'Its fixed term',
  },
  interval: {
    plain: 'Interval scheme',
    what: 'Lets investors put money in or take it out only in set windows, a few days every few months.',
    who: 'Not for money that may be needed between windows.',
    risk: 'medium',
    time: 'Between its windows',
  },
}

/** A type's plain name, or the API's name for a type this file does not know yet. */
export function plainTypeName(id: string | null | undefined, fallback = ''): string {
  return (id && FUND_TYPE_INFO[id]?.plain) || fallback
}

/** "3-year lock-in", or '' for a fund without one (the API's lockInYears: an ELSS scheme, its index funds included). */
export function lockInText(years: number | null | undefined): string {
  return years ? `${years}-year lock-in` : ''
}

/**
 * One fund's type line: its type in plain words and, when it has one, its
 * lock-in: "Nifty 50 index fund · 3-year lock-in" for an ELSS index fund,
 * which AMFI files with the index funds.
 */
export function fundTypeLine(id: string | null | undefined, lockInYears: number | null | undefined, fallback = ''): string {
  const lock = lockInText(lockInYears)
  return [plainTypeName(id, fallback), lock].filter(Boolean).join(' · ')
}

export const FUND_TYPE_SOURCES: readonly { text: string; href: string }[] = [
  {
    text: 'SEBI circular SEBI/HO/IMD/DF3/CIR/P/2017/114, “Categorization and Rationalization of Mutual Fund Schemes”, 6 Oct 2017, and its later changes',
    href: 'https://www.sebi.gov.in/legal/circulars/oct-2017/categorization-and-rationalization-of-mutual-fund-schemes_36199.html',
  },
  { text: 'AMFI investor education, Mutual Funds Sahi Hai', href: 'https://www.mutualfundssahihai.com/' },
  { text: 'AMFI scheme categories and the riskometer each scheme publishes', href: 'https://www.amfiindia.com/' },
]

// ---------- the comparison ----------

export type TypeSortKey = 'name' | 'median5y' | 'median10y' | 'worstYear' | 'risk'

/** A row of "How each fund type did": a type with its figures. */
export interface TypeRow {
  id: string
  name: string
  family: Family
  risk: Risk | null
  funds: number
  median5yPct: number | null
  /** How many funds the 5-year figure rests on (those 5 years old). */
  funds5y: number
  median10yPct: number | null
  funds10y: number
  worstYearPct: number | null
  worstYearFunds: number
  worstYearStart: string | null
  worstYearEnd: string | null
  worstYearCommonMonth: string | null
  worstYearCommonFunds: number
}

/**
 * The comparison's rows: every type for a beginner with a fund on the day,
 * with its plain name and usual risk. Close-ended, interval, life-cycle and
 * pre-2017 types are left out (they cannot be bought on any day, or are no
 * longer offered).
 */
export function typeRows(types: readonly MutualFundType[]): TypeRow[] {
  return types
    .filter((t) => t.forBeginners && t.stats != null && t.stats.funds > 0)
    .map((t) => ({
      id: t.id,
      name: plainTypeName(t.id, t.name),
      family: t.family,
      risk: FUND_TYPE_INFO[t.id]?.risk ?? null,
      funds: t.stats!.funds,
      median5yPct: t.stats!.median5yPct,
      funds5y: t.stats!.funds5y,
      median10yPct: t.stats!.median10yPct,
      funds10y: t.stats!.funds10y,
      worstYearPct: t.stats!.worstYearPct ?? null,
      worstYearFunds: t.stats!.worstYearFunds ?? 0,
      worstYearStart: t.stats!.worstYearStart ?? null,
      worstYearEnd: t.stats!.worstYearEnd ?? null,
      worstYearCommonMonth: t.stats!.worstYearCommonMonth ?? null,
      worstYearCommonFunds: t.stats!.worstYearCommonFunds ?? 0,
    }))
}

/** The direction a column runs in when first clicked: growth highest first, the rest lowest (or A) first. */
export function firstDirection(key: TypeSortKey): 'asc' | 'desc' {
  return key === 'median5y' || key === 'median10y' ? 'desc' : 'asc'
}

/**
 * The rows sorted by a column; a row without the figure comes last either
 * way, then by name. The worst year runs from the deepest loss (lowest)
 * first when ascending.
 */
export function sortTypeRows(rows: readonly TypeRow[], key: TypeSortKey, dir: 'asc' | 'desc'): TypeRow[] {
  // A figure from fewer than SENTENCE_MIN_FUNDS funds is one or two funds, not a type's middle: it sorts after the
  // others, though before a type with no figure at all.
  const thin = (r: TypeRow): boolean => {
    switch (key) {
      case 'median5y':
        return thinFigure(r, 'median5y')
      case 'median10y':
        return thinFigure(r, 'median10y')
      case 'worstYear':
        return thinFigure(r, 'worstYear')
      default:
        return false
    }
  }
  const value = (r: TypeRow): number | string | null => {
    switch (key) {
      case 'name':
        return r.name.toLowerCase()
      case 'median5y':
        return r.median5yPct
      case 'median10y':
        return r.median10yPct
      case 'worstYear':
        return r.worstYearPct
      case 'risk':
        return r.risk == null ? null : RISK_ORDER[r.risk]
    }
  }
  const sign = dir === 'asc' ? 1 : -1
  return [...rows].sort((a, b) => {
    const va = value(a)
    const vb = value(b)
    if (va == null && vb == null) return a.name.localeCompare(b.name)
    if (va == null) return 1
    if (vb == null) return -1
    if (thin(a) !== thin(b)) return thin(a) ? 1 : -1
    if (va < vb) return -sign
    if (va > vb) return sign
    return a.name.localeCompare(b.name)
  })
}

/** Only a type with this many funds over a period speaks for its kind in the sentences; one or two funds are one or two funds. */
export const SENTENCE_MIN_FUNDS = 3

/** Whether a row's figure rests on fewer than SENTENCE_MIN_FUNDS funds: shown greyed with its count, sorted after the rest. */
export function thinFigure(r: TypeRow, figure: 'median5y' | 'median10y' | 'worstYear'): boolean {
  switch (figure) {
    case 'median5y':
      return r.median5yPct != null && r.funds5y < SENTENCE_MIN_FUNDS
    case 'median10y':
      return r.median10yPct != null && r.funds10y < SENTENCE_MIN_FUNDS
    case 'worstYear':
      return r.worstYearPct != null && r.worstYearFunds < SENTENCE_MIN_FUNDS
  }
}

const pct1 = (v: number) => `${v < 0 ? '−' : ''}${Math.abs(v).toFixed(1)}%`

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']

/** "Mar 2020" from "2020-03-23". */
export function monthYearOf(iso: string): string {
  return `${MONTHS[Number(iso.slice(5, 7)) - 1]} ${iso.slice(0, 4)}`
}

/** The types the goal calculator offers a past rate for, slowest-growing first: Start here's types, one per horizon. */
export const GOAL_RATE_TYPES = ['liquid', 'short-duration', 'balanced-advantage', 'index-nifty-50'] as const

/**
 * A type's past yearly growth for the goal calculator, to one decimal as it
 * is shown and used: the middle fund's over 10 years, or over 5 when fewer than
 * SENTENCE_MIN_FUNDS funds are 10 years old; null when neither is known.
 */
export function pastRate(s: MutualFundTypeStats | null | undefined): { pct: number; years: 5 | 10 } | null {
  const one = (v: number) => Math.round(v * 10) / 10
  if (s?.median10yPct != null && s.funds10y >= SENTENCE_MIN_FUNDS) return { pct: one(s.median10yPct), years: 10 }
  if (s?.median5yPct != null && s.funds5y >= SENTENCE_MIN_FUNDS) return { pct: one(s.median5yPct), years: 5 }
  return null
}

/** "Jun 2019 to Mar 2020", or "in Jun 2019" when both days fall in one month. */
export function monthSpan(from: string, to: string): string {
  return from.slice(0, 7) === to.slice(0, 7) ? `in ${monthYearOf(from)}` : `${monthYearOf(from)} to ${monthYearOf(to)}`
}

/** A middle half (the 25th to the 75th percentile) is told only from this many funds: of one fund it reads "5.8% to 5.8%". */
export const BAND_MIN_FUNDS = 4

/** The middle half of a type's funds' 5 or 10-year growth, a year; null when not known or from fewer than BAND_MIN_FUNDS funds. */
export function middleHalf(s: MutualFundTypeStats, years: 5 | 10): [number, number] | null {
  const [low, high, funds] = years === 10 ? [s.quartile1_10yPct, s.quartile3_10yPct, s.funds10y] : [s.quartile1_5yPct, s.quartile3_5yPct, s.funds5y]
  return low != null && high != null && funds >= BAND_MIN_FUNDS ? [low, high] : null
}

/**
 * When a type's worst year was. The figure is the middle of the funds' own
 * worst 12 months, and its dates are the middle fund's, which need not be
 * when most of the type's funds had theirs: balanced advantage's middle fund
 * lost most from Sep 2024 to Sep 2025, while 15 of its 16 funds had their
 * worst ending in Mar 2020. Then both are told: "middle fund Sep 2024 to
 * Sep 2025; 15 of 16 funds' worst 12 months ended Mar 2020".
 */
export function worstYearWhen(s: {
  worstYearStart: string | null
  worstYearEnd: string | null
  worstYearFunds: number
  worstYearCommonMonth?: string | null
  worstYearCommonFunds?: number
}): { middle: string; common: string | null } | null {
  if (!s.worstYearStart || !s.worstYearEnd) return null
  const middle = monthSpan(s.worstYearStart, s.worstYearEnd)
  const month = s.worstYearCommonMonth
  const funds = s.worstYearCommonFunds ?? 0
  const elsewhere = month != null && month.slice(0, 7) !== s.worstYearEnd.slice(0, 7) && funds >= 2
  return {
    middle,
    common: elsewhere ? `${funds} of ${s.worstYearFunds} funds’ worst 12 months ended ${monthYearOf(month)}` : null,
  }
}

/** The worst year's dates as one phrase, for a card or a sentence: "Mar 2019 to Mar 2020", or both readings when they differ. */
export function worstYearPhrase(s: Parameters<typeof worstYearWhen>[0]): string {
  const w = worstYearWhen(s)
  if (!w) return ''
  return w.common ? `middle fund ${w.middle}; ${w.common}` : w.middle
}

function median(values: readonly number[]): number | null {
  if (values.length === 0) return null
  const s = [...values].sort((a, b) => a - b)
  const mid = Math.floor(s.length / 2)
  return s.length % 2 ? s[mid] : (s[mid - 1] + s[mid]) / 2
}

/**
 * Three or four sentences that read the comparison, written from the
 * figures: the fastest and slowest growth over 5 years, the deepest and the
 * mildest worst year, and shares against bonds. A sentence whose figures are
 * not known is left out. Types with fewer than SENTENCE_MIN_FUNDS funds over
 * the period are not used.
 */
export function typeSentences(types: readonly MutualFundType[]): string[] {
  const rows = types.filter((t) => t.forBeginners && t.stats)
  const named = (t: MutualFundType) => plainTypeName(t.id, t.name)
  const out: string[] = []

  const five = rows.filter((t) => t.stats!.median5yPct != null && t.stats!.funds5y >= SENTENCE_MIN_FUNDS)
  if (five.length >= 2) {
    const sorted = [...five].sort((a, b) => b.stats!.median5yPct! - a.stats!.median5yPct!)
    const fast = sorted[0]
    const slow = sorted[sorted.length - 1]
    out.push(
      `Over the last 5 years, of the types with ${SENTENCE_MIN_FUNDS} or more funds that old, the middle ${named(fast)} grew fastest, ${pct1(fast.stats!.median5yPct!)} a year, and the middle ${named(slow)} slowest, ${pct1(slow.stats!.median5yPct!)}.`,
    )
  }

  const years = rows.filter((t) => t.stats!.worstYearPct != null && t.stats!.worstYearFunds >= SENTENCE_MIN_FUNDS)
  if (years.length >= 2) {
    const sorted = [...years].sort((a, b) => a.stats!.worstYearPct! - b.stats!.worstYearPct!)
    const deep = sorted[0]
    const mild = sorted[sorted.length - 1]
    const phrase = worstYearPhrase(deep.stats!)
    const when = phrase ? ` (${phrase})` : ''
    const deepPct = deep.stats!.worstYearPct!
    out.push(
      deepPct < 0
        ? `The deepest worst 12 months were the middle ${named(deep)}’s${when}: it lost ${pct1(-deepPct)}, so ₹1,00,000 became about ${formatInrWhole(Math.max(0, Math.round(1000 * (1 + deepPct / 100)) * 100))}.`
        : `Even the deepest worst 12 months among these types, the middle ${named(deep)}’s${when}, gained ${pct1(deepPct)}.`,
    )
    const mildPct = mild.stats!.worstYearPct!
    out.push(
      mildPct >= 0
        ? `The middle ${named(mild)} never lost money over any 12 months in a row since 2016: its worst 12 months still gained ${pct1(mildPct)}.`
        : `The mildest worst 12 months were the middle ${named(mild)}’s, ${pct1(mildPct)}.`,
    )
  }

  const familyFigures = (family: Family) => {
    const of = rows.filter((t) => t.family === family)
    return {
      growth: median(of.filter((t) => t.stats!.median5yPct != null && t.stats!.funds5y >= SENTENCE_MIN_FUNDS).map((t) => t.stats!.median5yPct!)),
      year: median(of.filter((t) => t.stats!.worstYearPct != null && t.stats!.worstYearFunds >= SENTENCE_MIN_FUNDS).map((t) => t.stats!.worstYearPct!)),
    }
  }
  const shares = familyFigures('equity')
  const bonds = familyFigures('debt')
  if (shares.growth != null && bonds.growth != null && shares.year != null && bonds.year != null) {
    out.push(
      `Taking the middle type of each family: share funds grew ${pct1(shares.growth)} a year over 5 years with a worst year of ${pct1(shares.year)}; debt funds grew ${pct1(bonds.growth)} with a worst year of ${pct1(bonds.year)}.`,
    )
  }
  return out
}
