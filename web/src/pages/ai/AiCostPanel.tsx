/**
 * What the AI cost in rupees, on AI → Overview and AI → Calls: each agent day
 * by day (IST), newest day first, and each day's total. On the Claude
 * subscription every figure is ₹0, and the panel says why, so a zero never
 * reads as "not measured".
 */
import { costReason, costText, formatTokens, useAiCosts } from '../../lib/ai'
import type { AiCostDay, AiCosts } from '../../lib/ai'
import { dayMonth } from '../../lib/desk'
import { IconBriefcase } from '../../components/icons'
import { EmptyState, InlineError, Loading, Panel } from '../../components/ui'

const DAYS = 7

/** The one sentence above the table. */
function Lead({ costs }: { costs: AiCosts }) {
  const calls = costs.days.reduce((n, d) => n + d.calls, 0)
  const paid = costs.days.reduce((n, d) => n + d.metered + d.unpriced, 0)
  const onPlan = costs.days.reduce((n, d) => n + d.subscription, 0)
  if (calls === 0) return <p className="ai-flush">No call to a model in the last {costs.days.length} days.</p>
  if (paid === 0)
    return (
      <p className="ai-flush">
        <b>Nothing extra was paid in the last {costs.days.length} days: ₹0.</b>{' '}
        {onPlan > 0 && <>{formatTokens(onPlan)} calls ran on the Claude subscription. Its monthly fee is the same however much the desk asks, and is not in this table.</>}
      </p>
    )
  return (
    <p className="ai-flush">
      <b>{formatTokens(paid)} calls were billed by the token.</b> Their rupees are an estimate from list prices
      {costs.rupeesPerDollar != null && costs.rateDate && ` at ₹${costs.rupeesPerDollar.toFixed(2)} a dollar (${dayMonth(costs.rateDate)})`}; the provider's bill is the last word.
      {onPlan > 0 && ' Calls on the Claude subscription add ₹0.'}
    </p>
  )
}

function DayCell({ day, old }: { day: AiCostDay; old: boolean }) {
  if (day.calls === 0) return <td className={`num faint ${old ? 'ai-hide-s' : ''}`}>—</td>
  return (
    <td className={`num ${old ? 'ai-hide-s' : ''}`} title={`${costReason(day)} ${formatTokens(day.tokens)} tokens.`}>
      {costText(day.rupees, day.unpriced)}
      <span className="cell-sub">
        {formatTokens(day.calls)} call{day.calls === 1 ? '' : 's'}
      </span>
    </td>
  )
}

export function AiCostPanel() {
  const costs = useAiCosts(DAYS)
  const c = costs.data
  return (
    <Panel
      title={
        <>
          <IconBriefcase /> What the AI cost <span className="faint ai-title-note">rupees, last {DAYS} days</span>
        </>
      }
    >
      {costs.isPending ? (
        <Loading label="Adding up the calls…" />
      ) : !c ? (
        <InlineError error={costs.error} />
      ) : (
        <>
          <Lead costs={c} />
          {c.agents.length === 0 ? (
            <EmptyState>No agent has asked a model yet.</EmptyState>
          ) : (
            <div className="tablewrap">
              <table className="table ai-costs">
                <thead>
                  <tr>
                    <th>Agent</th>
                    {c.days.map((d, i) => (
                      <th key={d.date} className={`num ${i > 1 ? 'ai-hide-s' : ''}`}>
                        {i === 0 ? 'Today' : dayMonth(d.date)}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  <tr className="ai-costs__total">
                    <th scope="row">All agents</th>
                    {c.days.map((d, i) => (
                      <DayCell key={d.date} day={d} old={i > 1} />
                    ))}
                  </tr>
                  {c.agents.map((a) => (
                    <tr key={a.key}>
                      <th scope="row">{a.name}</th>
                      {a.days.map((d, i) => (
                        <DayCell key={d.date} day={d} old={i > 1} />
                      ))}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </Panel>
  )
}
