import { describe, expect, it } from 'vitest'
import { onDay, riskLogRows } from './riskLog'
import type { RiskEvent } from './types'

let id = 0
const ev = (occurredUtc: string, kind: string, reason: string): RiskEvent => ({ id: ++id, occurredUtc, kind, reason, actorUserId: null, actorName: null, detailsJson: null, simulationRunId: 410, symbol: null })
const loss = (at: string, pnl: string) => ev(at, 'OrderRejected', `MAX DAILY LOSS EXCEEDED: Current PnL ${pnl} is below the limit of -50000.0. Exits remain allowed.`)

describe('riskLogRows', () => {
  it('joins refusals that differ only in their figures, and keeps the newest', () => {
    const rows = riskLogRows([
      loss('2026-10-07T05:00:00Z', '-50193.000000'),
      loss('2026-10-09T05:00:00Z', '-50259.000000'),
      ev('2026-10-06T05:00:00Z', 'OrderRejected', 'RATE LIMIT EXCEEDED: More than 50 orders placed in the last minute for run 410 (leg SELL 2).'),
      loss('2026-10-08T05:00:00Z', '-50289.000000'),
    ])
    expect(rows.map((r) => [r.count, r.event.occurredUtc, r.firstUtc])).toEqual([
      [3, '2026-10-09T05:00:00Z', '2026-10-07T05:00:00Z'],
      [1, '2026-10-06T05:00:00Z', '2026-10-06T05:00:00Z'],
    ])
  })

  it('never joins what a person did', () => {
    const pulls = [ev('2026-11-09T05:00:00Z', 'KillSwitchActivated', 'Pulled from console'), ev('2026-11-09T06:00:00Z', 'KillSwitchActivated', 'Pulled from console')]
    expect(riskLogRows(pulls)).toHaveLength(2)
  })

  it('takes a day by the clock in India', () => {
    const late = loss('2026-12-29T19:00:00Z', '-1') // 00:30 on the 30th
    expect(onDay([late], '2026-12-30')).toHaveLength(1)
    expect(onDay([late], '2026-12-29')).toHaveLength(0)
  })
})
