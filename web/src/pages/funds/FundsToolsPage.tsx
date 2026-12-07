/**
 * Mutual funds → More tools (/funds/tools): the tools behind Start here, for
 * a reader who wants to look further. Every scheme with its past figures, a
 * scheme's report, a side-by-side comparison, and the calculators. One link
 * each, in plain words. mutualFunds.test.ts scans this page's words.
 */

import { Link } from 'react-router-dom'
import { FundsDisclaimer } from './FundsDisclaimer'
import '../data/data.css'
import './funds.css'

const TOOLS = [
  {
    to: '/funds/explore',
    title: 'All funds, with their past figures',
    text: 'Search every scheme AMFI lists. See each one’s average yearly growth, its ups and downs and its yearly cost, and open its full report.',
  },
  {
    to: '/funds/explore',
    title: 'Compare 2 to 4 funds side by side',
    text: 'In the list of all funds, tick 2 to 4 funds, then press Compare.',
  },
  {
    to: '/funds/calculators',
    title: 'SIP or lump sum on real past prices',
    text: 'What a monthly SIP or a one-time amount in a fund was worth, worked out on the fund’s real NAVs (price of one unit) day by day.',
  },
  {
    to: '/funds/calculators#goal',
    title: 'Goal: the monthly SIP a target needs',
    text: 'How much a month grows to a target in a number of years, at a yearly rate you choose.',
  },
  {
    to: '/funds/calculators#budget',
    title: 'Budget: what a month’s pay leaves',
    text: 'Your take-home pay less the month’s spending, line by line.',
  },
] as const

export function FundsToolsPage() {
  return (
    <div className="page data-page funds-page">
      <header className="page__header">
        <div>
          <h1 className="page__title">More tools</h1>
          <p className="page__subtitle">
            New to mutual funds? <Link to="/funds">Start here</Link> first: five questions and a plan. These tools are for looking further.
          </p>
        </div>
      </header>

      <ul className="funds-tools">
        {TOOLS.map((tool) => (
          <li key={tool.title}>
            <Link className="funds-tool" to={tool.to}>
              <b>{tool.title}</b>
              <span>{tool.text}</span>
            </Link>
          </li>
        ))}
      </ul>

      <FundsDisclaimer />
    </div>
  )
}
