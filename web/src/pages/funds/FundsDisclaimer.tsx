/**
 * The two lines every Mutual funds page carries wherever a fund is shown: the
 * statutory market-risk line, and what these pages are and are not. The
 * explorer, a fund report, a comparison, the calculators and the admin's fund
 * data page all show it, so no page shows a fund without it.
 */

import '../data/data.css'

export const MF_RISK_LINE = 'Mutual fund investments are subject to market risks, read all scheme related documents carefully.'
export const MF_NOT_ADVICE_LINE =
  'Information and calculators only, not investment advice. For a personal plan, consult a SEBI-registered investment adviser.'

export function FundsDisclaimer() {
  return (
    <div className="mf-disclaimer mf-disclaimer--legal" role="note" aria-label="Disclaimer">
      <p>{MF_RISK_LINE}</p>
      <p>{MF_NOT_ADVICE_LINE}</p>
    </div>
  )
}
