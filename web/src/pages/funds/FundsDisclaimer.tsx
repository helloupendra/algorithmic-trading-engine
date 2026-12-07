/**
 * The one disclaimer every Mutual funds page carries, as its footer: the
 * statutory market-risk sentence, and what these pages are and are not. The
 * explorer, a fund report, a comparison, the calculators, Fund types, Start
 * here and the admin's fund data page all show it, so no page shows a fund
 * without it, and no page repeats it in its panels.
 */

import '../data/data.css'

export const MF_RISK_LINE = 'Mutual fund investments are subject to market risks, read all scheme related documents carefully.'
export const MF_NOT_ADVICE_LINE =
  'Information and calculators only, not investment advice. For a personal plan, consult a SEBI-registered investment adviser.'

export function FundsDisclaimer() {
  return (
    <div className="mf-disclaimer mf-disclaimer--legal" role="note" aria-label="Disclaimer">
      <p>
        {MF_RISK_LINE} {MF_NOT_ADVICE_LINE}
      </p>
    </div>
  )
}
