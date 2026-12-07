/**
 * The fund report's "In short" box: up to five plain lines worked out from the
 * report's own figures, by fixed rules, with no model asked. What the fund is
 * (its type's words, fundTypes.ts); what ₹5,000 a month would have grown to
 * over the last 5 and 10 years; its deepest fall in rupees, with the dates and
 * when it was back; its yearly cost beside its peers'; and for a fund that copies
 * an index, how far it trailed or led that index.
 *
 * Facts about the past only: no line rates the fund or tells anyone what to do.
 * mutualFunds.test.ts scans these words.
 */

import { formatInrWhole } from './format'
import { FUND_TYPE_INFO, RISK_LABEL, plainTypeName } from './fundTypes'
import { formatDay, planLabel, type MutualFundReport } from './mutualFunds'

/** The monthly instalment the box speaks of. The report's worked examples use their own amount; a SIP's value scales with it. */
export const SHORT_SIP = 5_000

/** The sum the deepest fall is told in. */
export const SHORT_FALL = 1_00_000

export interface ShortLine {
  key: 'type' | 'sip' | 'fall' | 'cost' | 'tracking'
  label: string
  text: string
}

/** Rupees to the nearest ₹100: the box gives sums to read at a glance; the tables below have them exactly. */
const about = (rupees: number) => formatInrWhole(Math.round(rupees / 100) * 100)

const pct2 = (v: number) => `${v.toFixed(2)}%`

/** Whole months between two ISO days, at least 1. */
function monthsBetween(from: string, to: string): number {
  const a = new Date(`${from}T00:00:00Z`)
  const b = new Date(`${to}T00:00:00Z`)
  const months = (b.getUTCFullYear() - a.getUTCFullYear()) * 12 + (b.getUTCMonth() - a.getUTCMonth()) - (b.getUTCDate() < a.getUTCDate() ? 1 : 0)
  return Math.max(1, months)
}

function monthsText(months: number): string {
  if (months < 12) return months === 1 ? '1 month' : `${months} months`
  const years = Math.floor(months / 12)
  const rest = months % 12
  const y = years === 1 ? '1 year' : `${years} years`
  return rest === 0 ? y : `${y} ${rest === 1 ? '1 month' : `${rest} months`}`
}

/**
 * The box's lines, in order; a line whose figures the report does not have is
 * left out. `today` is false for a report as of an earlier day (?asOf=), whose
 * sums are then dated instead.
 */
export function inShort(r: MutualFundReport, { today }: { today: boolean }): ShortLine[] {
  const out: ShortLine[] = []

  const info = r.typeId ? FUND_TYPE_INFO[r.typeId] : undefined
  if (r.typeId && info) {
    out.push({
      key: 'type',
      label: 'What it is',
      text: `${plainTypeName(r.typeId)}, usual risk ${RISK_LABEL[info.risk].toLowerCase()}. ${info.what}`,
    })
  }

  const sips = [5, 10].flatMap((years) => {
    const sip = r.examples.find((e) => e.years === years)?.sip
    return sip && sip.instalment > 0 ? [{ years, sip, k: SHORT_SIP / sip.instalment }] : []
  })
  if (sips.length > 0) {
    const when = today ? 'today' : `on ${formatDay(sips[0].sip.valuedOn)}`
    const [first, ...rest] = sips.map(
      ({ years, sip, k }) => ({ years, invested: formatInrWhole(sip.invested * k), value: about(sip.value * k) }),
    )
    const more = rest.map((s) => `; for the last ${s.years} years, ${s.invested} in all, about ${s.value}`).join('')
    out.push({
      key: 'sip',
      label: `${formatInrWhole(SHORT_SIP)} a month`,
      text: `${formatInrWhole(SHORT_SIP)} a month for the last ${first.years} years, ${first.invested} in all, would be about ${first.value} ${when}${more}.`,
    })
  }

  const deepest = [...r.risk.drawdowns].sort((a, b) => a.maxDrawdownPct - b.maxDrawdownPct)[0]
  if (deepest && deepest.maxDrawdownPct < 0) {
    const back = deepest.recovery
      ? `, and was back by ${formatDay(deepest.recovery)}, ${monthsText(monthsBetween(deepest.trough, deepest.recovery))} after the low`
      : `, and was not back by ${formatDay(r.asOf)}`
    out.push({
      key: 'fall',
      label: 'Deepest fall',
      text: `${formatInrWhole(SHORT_FALL)} in it on ${formatDay(deepest.peak)} showed as ${about(SHORT_FALL * (1 + deepest.maxDrawdownPct / 100))} on ${formatDay(deepest.trough)}${back}.`,
    })
  }

  const own = r.cost.ter?.thisPlanPct
  if (own != null) {
    const peers = r.cost.peerTerMedianPct
    const n = r.cost.peerTerFunds ?? 0
    const plan = r.scheme.plan === 'direct' || r.scheme.plan === 'regular' ? `${planLabel(r.scheme.plan).toLowerCase()}-plan ` : ''
    const group = r.category.peerBasis === 'index' ? 'that copy the same index' : 'of its type'
    const beside = peers != null && n >= 2 ? `, against ${pct2(peers)} for the middle of the ${n} ${plan}funds ${group}` : ''
    out.push({
      key: 'cost',
      label: 'Yearly cost',
      text: `${pct2(own)} of the money in it each year (TER)${beside}.`,
    })
  }

  if (r.benchmark.indexFund && r.benchmark.name) {
    const p = [5, 3, 1, 10].map((y) => r.returns.find((x) => x.years === y)).find((x) => x?.excessPct != null)
    if (p && p.excessPct != null) {
      const gap = Math.abs(p.excessPct)
      const years = p.years === 1 ? 'year' : `${p.years} years`
      out.push({
        key: 'tracking',
        label: 'Against its index',
        text:
          gap < 0.005
            ? `Over the last ${years} it grew as much as the ${r.benchmark.name} it copies.`
            : `Over the last ${years} it grew ${gap.toFixed(2)} points a year ${p.excessPct < 0 ? 'less' : 'more'} than the ${r.benchmark.name} it copies (the tracking difference).`,
      })
    }
  }

  return out
}
