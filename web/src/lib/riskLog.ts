/**
 * The risk log as it is read: today's events by default, and a refusal that
 * repeats as one line with its count. One October week wrote 1,900 refusals
 * that differed only in the rupees, and buried everything else.
 */

import type { RiskEvent } from './types'

const IST_DAY = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Kolkata' })

export interface RiskLogRow {
  /** The newest of them. */
  event: RiskEvent
  count: number
  firstUtc: string
}

/** A person's act (the kill switch, a limit changed) is always its own line. */
const isRefusal = (e: RiskEvent) => e.kind === 'OrderRejected'

/** The reason with its figures taken out, so refusals that differ only in rupees or run are the same. */
const shape = (e: RiskEvent) => `${e.kind}|${(e.reason ?? '').replace(/[-−+]?₹?\d[\d,.]*/g, '#')}`

export function onDay(events: readonly RiskEvent[], day: string): RiskEvent[] {
  return events.filter((e) => IST_DAY.format(new Date(e.occurredUtc)) === day)
}

/** Newest first; refusals of one shape joined into the newest of them. */
export function riskLogRows(events: readonly RiskEvent[]): RiskLogRow[] {
  const rows: RiskLogRow[] = []
  const seen = new Map<string, RiskLogRow>()
  for (const event of [...events].sort((a, b) => Date.parse(b.occurredUtc) - Date.parse(a.occurredUtc))) {
    const known = isRefusal(event) ? seen.get(shape(event)) : undefined
    if (known) {
      known.count += 1
      known.firstUtc = event.occurredUtc
      continue
    }
    const row = { event, count: 1, firstUtc: event.occurredUtc }
    rows.push(row)
    if (isRefusal(event)) seen.set(shape(event), row)
  }
  return rows
}
