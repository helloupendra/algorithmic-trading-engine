import { describe, expect, it } from 'vitest'
import { istDay, istMinute, runRows } from './wsLoad'
import { contractName, dayLabel, hhmm } from './wsLib'
import type { LivePosition, LiveActivity } from '../../../lib/types'

describe('the workspace clock', () => {
  it('reads a UTC moment as IST minutes', () => {
    const t = istMinute('2026-12-16T04:20:00Z')
    expect(hhmm(t)).toBe('09:50')
    expect(dayLabel(t)).toBe('16 Dec')
  })
  it('gives the IST day of a moment', () => {
    expect(istDay(Date.parse('2026-12-15T19:00:00Z'))).toBe('2026-12-16')
    expect(istDay(Date.parse('2026-12-15T18:00:00Z'))).toBe('2026-12-15')
  })
})

describe('contract names', () => {
  it('reads weekly and monthly option symbols', () => {
    expect(contractName('NSE:NIFTY26D2225850PE')).toBe('NIFTY 22 Dec 25850 PE')
    expect(contractName('NSE:NIFTY26DEC25800CE')).toBe('NIFTY Dec 25800 CE')
    expect(contractName('NSE:RELIANCE-EQ')).toBe('RELIANCE-EQ')
  })
})

describe('a run as buys, exits and signals', () => {
  const position = (over: Partial<LivePosition>): LivePosition =>
    ({
      id: 1, groupId: 'g1', symbol: 'NSE:NIFTY26D2225800PE', contract: null, side: 'BUY', lots: 2, lotSize: 65, quantity: 130,
      status: 'Closed', entryPrice: 209.3, exitPrice: 178.1, ltp: null, ltpUpdatedUtc: null, pnl: -4056,
      openedUtc: '2026-12-16T04:20:00Z', closedUtc: '2026-12-16T04:33:18Z', ...over,
    }) as LivePosition
  const activity: LiveActivity[] = [
    { atUtc: '2026-12-16T04:33:18Z', type: 'CLOSE_GROUP', text: 'Stop loss hit: P&L -4,046 <= -4,000', groupId: 'g1' },
    { atUtc: '2026-12-16T04:20:00Z', type: 'OPEN_GROUP', text: 'NIFTY 25725.2 closed under the range', groupId: 'g1', metadataJson: '{"trend_rider":{"adr":278.02,"day_open":25821.25}}' },
    { atUtc: '2026-12-16T04:21:00Z', type: 'RISK_UPDATED', text: 'risk', groupId: '' },
  ]

  it('turns a closed position into a buy and a sell, oldest first', () => {
    const { orders } = runRows({ runId: 1140, strategyName: 'TrendRider', lotSize: 65 }, { positions: [position({})], activity })
    expect(orders.map((o) => [o.side, o.price, o.units, o.at])).toEqual([
      ['BUY', 209.3, 130, '09:50:00'],
      ['SELL', 178.1, 130, '10:03:18'],
    ])
    expect(orders[0].strategyName).toBe('Opener')
  })

  it('keeps an open position open, with its last price', () => {
    const { orders } = runRows({ runId: 1147, strategyName: 'TrendRider', lotSize: 65 }, { positions: [position({ closedUtc: null, exitPrice: null, ltp: 190, status: 'Open' })], activity: [] })
    expect(orders).toHaveLength(1)
    expect(orders[0].ltp).toBe(190)
  })

  it('reads the entry and exit signals, with the reason and the entry metadata', () => {
    const { signals } = runRows({ runId: 1140, strategyName: 'TrendRider', lotSize: 65 }, { positions: [], activity })
    expect(signals.map((s) => s.type)).toEqual(['OPEN_GROUP', 'CLOSE_GROUP'])
    expect(signals[0].meta.trend_rider.adr).toBe(278.02)
    expect(signals[0].meta.reason).toBe('NIFTY 25725.2 closed under the range')
    expect(signals[1].meta.reason).toBe('Stop loss hit: P&L -4,046 <= -4,000')
  })
})
