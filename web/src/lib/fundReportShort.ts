/**
 * The fund report's "In short" box: up to five plain lines worked out from the
 * report's own figures, by fixed rules, with no model asked. What the fund is
 * (its type's words, fundTypes.ts); what ₹5,000 a month would have grown to
 * over the last 5 and 10 years; its deepest fall in rupees, with the dates and
 * when it was back, and, for a fund whose NAVs start after its type's typical
 * fund had its deepest fall, that fall too (a young fund's own deepest fall
 * would read as "falls less"); its yearly cost beside its peers'; and for a fund that copies
 * an index, how far it trailed or led that index. Compare shows the same
 * figures as its first rows (compareInShort).
 *
 * Facts about the past only: no line rates the fund or tells anyone what to do.
 * mutualFunds.test.ts scans these words.
 */

import { formatInrWhole } from './format'
import { FUND_TYPE_INFO, RISK_LABEL, lockInText, monthSpan, plainTypeName } from './fundTypes'
import {
  drawdownMissing,
  formatDay,
  formatPoints,
  planLabel,
  type CompareCell,
  type CompareSection,
  type MutualFundReport,
  type MutualFundTypes,
  type MutualFundTypicalFall,
} from './mutualFunds'

/** The monthly instalment the box speaks of. The report's worked examples use their own amount; a SIP's value scales with it. */
export const SHORT_SIP = 5_000

/** The sum the deepest fall is told in. */
export const SHORT_FALL = 1_00_000

/** The SIP periods the box gives, in years. */
const SIP_YEARS = [5, 10] as const

export interface ShortLine {
  key: 'type' | 'sip' | 'fall' | 'cost' | 'tracking'
  label: string
  text: string
}

/** A fund type's typical fall (the types answer's `typicalFall`), by type id; undefined while the types are not known. */
export type TypeFallOf = (typeId: string) => MutualFundTypicalFall | null | undefined

/** The lookup over the types answer, or one that knows none before it arrives. */
export function typeFallOf(types: MutualFundTypes | undefined): TypeFallOf {
  return (id) => types?.types.find((t) => t.id === id)?.stats?.typicalFall
}

/** The figures behind the lines, each null (or empty) when the report does not have it. */
export interface ShortFigures {
  /** With the scheme's lock-in in years, null for none (an ELSS index fund is typed by its index). */
  type: { id: string; plain: string; risk: string; what: string; lockInYears: number | null } | null
  /** ₹5,000 a month over 5 and 10 years: the worked SIP examples scaled. */
  sips: { years: number; invested: number; value: number; valuedOn: string }[]
  /** ₹1,00,000 at the deepest fall the report measures. */
  fall: { peak: string; trough: string; recovery: string | null; value: number } | null
  /**
   * The typical fall of the fund's type, when the fund's NAVs start after it
   * began, so its own deepest fall cannot include it: ₹1,00,000 at that
   * fund's high, at its low.
   */
  missedFall: { start: string; peak: string; trough: string; value: number } | null
  /** The TER, and the middle TER of the peers when 2 or more have one. */
  cost: { own: number; median: number | null; funds: number; plan: string; sameIndex: boolean } | null
  /** An index fund's return less its index's, a year, over 5 years (else 3, 1 or 10). */
  tracking: { years: number; excessPct: number; benchmark: string } | null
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

export function shortFigures(r: MutualFundReport, typeFall?: TypeFallOf): ShortFigures {
  const info = r.typeId ? FUND_TYPE_INFO[r.typeId] : undefined
  const type =
    r.typeId && info
      ? {
          id: r.typeId,
          plain: plainTypeName(r.typeId),
          risk: RISK_LABEL[info.risk].toLowerCase(),
          what: info.what,
          lockInYears: r.scheme.lockInYears ?? null,
        }
      : null

  const sips = SIP_YEARS.flatMap((years) => {
    const sip = r.examples.find((e) => e.years === years)?.sip
    if (!sip || sip.instalment <= 0) return []
    const k = SHORT_SIP / sip.instalment
    return [{ years, invested: sip.invested * k, value: sip.value * k, valuedOn: sip.valuedOn }]
  })

  const deepest = [...r.risk.drawdowns].sort((a, b) => a.maxDrawdownPct - b.maxDrawdownPct)[0]
  const fall =
    deepest && deepest.maxDrawdownPct < 0
      ? { peak: deepest.peak, trough: deepest.trough, recovery: deepest.recovery, value: SHORT_FALL * (1 + deepest.maxDrawdownPct / 100) }
      : null

  // The first NAV the figures rest on, and the type's typical fall when that came after it began.
  const start = r.history.firstDate ?? r.scheme.firstNavDate
  const typical = r.typeId && typeFall ? typeFall(r.typeId) : null
  const missedFall =
    start && typical && start > typical.peak
      ? { start, peak: typical.peak, trough: typical.trough, value: SHORT_FALL * (1 + typical.fallPct / 100) }
      : null

  const own = r.cost.ter?.thisPlanPct
  const n = r.cost.peerTerFunds ?? 0
  const cost =
    own == null
      ? null
      : {
          own,
          median: r.cost.peerTerMedianPct != null && n >= 2 ? r.cost.peerTerMedianPct : null,
          funds: n,
          plan: r.scheme.plan,
          sameIndex: r.category.peerBasis === 'index',
        }

  let tracking: ShortFigures['tracking'] = null
  if (r.benchmark.indexFund && r.benchmark.name) {
    const p = [5, 3, 1, 10].map((y) => r.returns.find((x) => x.years === y)).find((x) => x?.excessPct != null)
    if (p && p.excessPct != null) tracking = { years: p.years, excessPct: p.excessPct, benchmark: r.benchmark.name }
  }

  return { type, sips, fall, missedFall, cost, tracking }
}

/** "Its NAVs start on 16 Jul 2021, after a typical fund of its type fell from ₹1,00,000 to about ₹61,900 (Jan 2020 to Mar 2020)." */
function missedFallText(m: NonNullable<ShortFigures['missedFall']>): string {
  return `Its NAVs start on ${formatDay(m.start)}, after a typical fund of its type fell from ${formatInrWhole(SHORT_FALL)} to about ${about(m.value)} (${monthSpan(m.peak, m.trough)}).`
}

/**
 * The box's lines, in order; a line whose figures the report does not have is
 * left out. `today` is false for a report as of an earlier day (?asOf=), whose
 * sums are then dated instead.
 */
export function inShort(r: MutualFundReport, { today, typeFall }: { today: boolean; typeFall?: TypeFallOf }): ShortLine[] {
  const f = shortFigures(r, typeFall)
  const out: ShortLine[] = []

  if (f.type) {
    const lock = f.type.lockInYears ? ` Money put in it cannot be taken out for ${f.type.lockInYears} years: a tax-saver (ELSS) lock-in.` : ''
    out.push({ key: 'type', label: 'What it is', text: `${f.type.plain}, usual risk ${f.type.risk}. ${f.type.what}${lock}` })
  }

  if (f.sips.length > 0) {
    const when = today ? 'today' : `on ${formatDay(f.sips[0].valuedOn)}`
    const [first, ...rest] = f.sips
    const more = rest.map((s) => `; for the last ${s.years} years, ${formatInrWhole(s.invested)} in all, about ${about(s.value)}`).join('')
    out.push({
      key: 'sip',
      label: `${formatInrWhole(SHORT_SIP)} a month`,
      text: `${formatInrWhole(SHORT_SIP)} a month for the last ${first.years} years, ${formatInrWhole(first.invested)} in all, would be about ${about(first.value)} ${when}${more}.`,
    })
  }

  if (f.fall || f.missedFall) {
    const own = f.fall
      ? `${formatInrWhole(SHORT_FALL)} in it on ${formatDay(f.fall.peak)} showed as ${about(f.fall.value)} on ${formatDay(f.fall.trough)}${
          f.fall.recovery
            ? `, and was back by ${formatDay(f.fall.recovery)}, ${monthsText(monthsBetween(f.fall.trough, f.fall.recovery))} after the low`
            : `, and was not back by ${formatDay(r.asOf)}`
        }.`
      : ''
    out.push({
      key: 'fall',
      label: 'Deepest fall',
      text: [own, f.missedFall ? missedFallText(f.missedFall) : ''].filter(Boolean).join(' '),
    })
  }

  if (f.cost) {
    const c = f.cost
    const plan = c.plan === 'direct' || c.plan === 'regular' ? `${planLabel(c.plan).toLowerCase()}-plan ` : ''
    const group = c.sameIndex ? 'that copy the same index' : 'of its type'
    const beside = c.median != null ? `, against ${pct2(c.median)} for the middle of the ${c.funds} ${plan}funds ${group}` : ''
    out.push({ key: 'cost', label: 'Yearly cost', text: `${pct2(c.own)} of the money in it each year (TER)${beside}.` })
  }

  if (f.tracking) {
    const t = f.tracking
    const gap = Math.abs(t.excessPct)
    const years = t.years === 1 ? 'year' : `${t.years} years`
    out.push({
      key: 'tracking',
      label: 'Against its index',
      text:
        gap < 0.005
          ? `Over the last ${years} it grew as much as the ${t.benchmark} it copies.`
          : `Over the last ${years} it grew ${gap.toFixed(2)} points a year ${t.excessPct < 0 ? 'less' : 'more'} than the ${t.benchmark} it copies (the tracking difference).`,
    })
  }

  return out
}

const NOT_IN_REPORT = 'Not in this report.'

/**
 * Compare's first section: the In short figures, one cell per fund in the
 * funds' order. The tracking row is there only when one of the funds copies an
 * index. Sums are rounded to ₹100, as in the box.
 */
export function compareInShort(funds: readonly MutualFundReport[], typeFall?: TypeFallOf): CompareSection {
  const figures = funds.map((r) => shortFigures(r, typeFall))
  const sip = formatInrWhole(SHORT_SIP)

  const rows: CompareSection['rows'] = [
    {
      key: 'short-type',
      label: 'What it is',
      hint: 'The fund type in plain words, and its usual risk',
      cells: funds.map((r, i): CompareCell => {
        const t = figures[i].type
        if (t) return { text: t.plain, sub: [`usual risk ${t.risk}`, lockInText(t.lockInYears)].filter(Boolean).join(' · ') }
        return r.categoryName ? { text: r.categoryName, sub: 'AMFI category' } : { text: '—', missing: 'No fund type for its category.' }
      }),
    },
    ...SIP_YEARS.map((years) => ({
      key: `short-sip-${years}`,
      label: `${sip} a month, ${years} years`,
      hint: `What ${sip} on the first NAV day of each month over the last ${years} years was worth on the last day`,
      cells: funds.map((r, i): CompareCell => {
        const s = figures[i].sips.find((x) => x.years === years)
        if (!s) return { text: '—', missing: r.examples.find((e) => e.years === years)?.missing ?? NOT_IN_REPORT }
        return { text: about(s.value), sub: `${formatInrWhole(s.invested)} put in` }
      }),
    })),
    {
      key: 'short-fall',
      label: `${formatInrWhole(SHORT_FALL)} at the deepest fall`,
      hint: `What ${formatInrWhole(SHORT_FALL)} put in at the high before the deepest fall showed at its low`,
      cells: funds.map((r, i): CompareCell => {
        const d = figures[i].fall
        const m = figures[i].missedFall
        const note = m ? missedFallText(m) : undefined
        if (!d) return { text: '—', missing: r.risk.drawdowns.length > 0 ? 'No fall in the stored NAVs.' : drawdownMissing(r.risk, null), note }
        const back = d.recovery ? `back by ${formatDay(d.recovery)}` : `not back by ${formatDay(r.asOf)}`
        return { text: about(d.value), sub: `on ${formatDay(d.trough)}; ${back}`, note }
      }),
    },
    {
      key: 'short-cost',
      label: 'Yearly cost (TER)',
      hint: 'The TER of this plan, and the middle TER of the funds it is ranked with',
      cells: funds.map((r, i): CompareCell => {
        const c = figures[i].cost
        if (!c) return { text: '—', missing: r.cost.terMissing ?? NOT_IN_REPORT }
        return { text: pct2(c.own), sub: c.median != null ? `middle of its ${c.funds}: ${pct2(c.median)}` : undefined }
      }),
    },
  ]

  if (funds.some((r) => r.benchmark.indexFund)) {
    rows.push({
      key: 'short-tracking',
      label: 'Tracking difference, a year',
      hint: "An index fund's yearly return less its index's: what the copying cost",
      cells: funds.map((r, i): CompareCell => {
        if (!r.benchmark.indexFund) return { text: '—', missing: 'Not an index fund.' }
        const t = figures[i].tracking
        if (!t) return { text: '—', missing: 'Not known for any period.' }
        return { text: formatPoints(t.excessPct), sub: `over ${t.years === 1 ? '1 year' : `${t.years} years`}, against ${t.benchmark}` }
      }),
    })
  }

  return { title: 'In short', rows }
}

/**
 * Compare's line for deepest falls that cover different dates: the funds
 * whose NAVs start after the earliest of the others' deepest falls began, so
 * that fall is not in their figure. Null when every fund was there for every
 * one of them.
 */
export function compareFallNote(funds: readonly MutualFundReport[]): string | null {
  const figures = funds.map((r) => shortFigures(r))
  const starts = funds.map((r) => r.history.firstDate ?? r.scheme.firstNavDate)
  const first = figures
    .map((f, i) => ({ i, peak: f.fall?.peak ?? null }))
    .filter((x): x is { i: number; peak: string } => x.peak != null)
    .sort((a, b) => a.peak.localeCompare(b.peak))[0]
  if (!first) return null
  const late = funds.flatMap((r, i) => {
    const start = starts[i]
    return i !== first.i && start && start > first.peak ? [`${r.scheme.schemeName} (from ${formatDay(start)})`] : []
  })
  if (late.length === 0) return null
  const list = late.length === 1 ? late[0] : `${late.slice(0, -1).join(', ')} and ${late[late.length - 1]}`
  return (
    `The deepest falls cover different dates: the NAVs of ${list} start after ${funds[first.i].scheme.schemeName}’s deepest fall began on ` +
    `${formatDay(first.peak)}, so that fall is not in ${late.length === 1 ? 'its' : 'their'} figure${late.length === 1 ? '' : 's'}.`
  )
}
