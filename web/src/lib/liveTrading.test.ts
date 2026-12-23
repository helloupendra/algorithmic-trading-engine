import { describe, expect, it } from 'vitest'
import {
  changed,
  downloadPath,
  entrySlip,
  eventTone,
  exitOwed,
  isProblem,
  kindLabel,
  lastId,
  logPath,
  mergeEvents,
  orderTotals,
  parseLots,
  slNote,
  switchText,
} from './liveTrading'
import type { LiveEvent, LivePosition } from './liveTrading'

const line = (id: number, over: Partial<LiveEvent> = {}): LiveEvent => ({
  id,
  atUtc: '2026-12-23T04:30:00Z',
  mode: 'SHADOW',
  kind: 'Signal',
  severity: 'info',
  userId: 1,
  runId: 10,
  strategyName: 'TrendRider',
  display: 'Opener',
  symbol: 'NSE:NIFTY26D2325500CE',
  side: 'BUY',
  lots: 1,
  quantity: 65,
  price: 120,
  bid: 119.9,
  ask: 120,
  ltp: 120,
  indexPrice: 25400,
  attempt: null,
  orderId: null,
  tag: null,
  positionId: null,
  pnl: null,
  message: 'x',
  dataJson: null,
  ...over,
})

describe('the log', () => {
  it('asks for one day, a script, a mode, and only what is new', () => {
    expect(logPath({ day: '2026-12-23', strategy: null, mode: null })).toBe('/api/LiveTrading/log?day=2026-12-23')
    expect(logPath({ day: '2026-12-23', strategy: 'TrendRider', mode: 'SHADOW' }, 41)).toBe(
      '/api/LiveTrading/log?day=2026-12-23&strategy=TrendRider&mode=SHADOW&afterId=41',
    )
    expect(logPath({ day: '2026-12-23', strategy: null, mode: null }, 0)).toBe('/api/LiveTrading/log?day=2026-12-23')
    expect(downloadPath('2026-12-23', 'csv')).toBe('/api/LiveTrading/log/download?day=2026-12-23&format=csv')
  })

  it('adds a tail in order, without repeats, keeping the newest', () => {
    const merged = mergeEvents([line(1), line(2)], [line(2), line(4), line(3)])
    expect(merged.map((e) => e.id)).toEqual([1, 2, 3, 4])
    expect(lastId(merged)).toBe(4)
    expect(lastId([])).toBeNull()
    expect(mergeEvents([line(1), line(2)], [line(3)], 2).map((e) => e.id)).toEqual([2, 3])
    const same = [line(1)]
    expect(mergeEvents(same, [])).toBe(same)
  })

  it('marks every line the owner must read', () => {
    expect(isProblem(line(1))).toBe(false)
    expect(isProblem(line(1, { severity: 'warn', kind: 'Cancel' }))).toBe(true)
    expect(isProblem(line(1, { kind: 'Miss' }))).toBe(true)
    expect(isProblem(line(1, { kind: 'Reconcile', severity: 'error' }))).toBe(true)
    expect(eventTone(line(1, { severity: 'error' }))).toBe('neg')
    expect(eventTone(line(1, { kind: 'Fill' }))).toBe('pos')
    expect(eventTone(line(1, { kind: 'TradeClosed', pnl: -10 }))).toBe('neg')
    expect(eventTone(line(1))).toBeNull()
    expect(kindLabel('OrderSent')).toBe('Order sent')
    expect(kindLabel('Fill')).toBe('Fill')
  })
})

describe('the switch', () => {
  const opener = { display: 'Opener', userName: 'admin', mode: 'Off' as const, lots: 1 }

  it('says what each mode does before it is saved', () => {
    expect(switchText(opener, 'Shadow', 1, false)).toContain('Nothing is sent to Upstox')
    expect(switchText(opener, 'Live', 2, true)).toContain('goes LIVE: 2 lot per trade')
    expect(switchText(opener, 'Live', 1, false)).toContain('switched off on the server')
    expect(switchText({ ...opener, mode: 'Live' }, 'Off', 1, true)).toContain('still closed by its exit')
  })

  it('knows a change from what is saved', () => {
    expect(changed(opener, 'Off', 1)).toBe(false)
    expect(changed(opener, 'Off', 3)).toBe(false)
    expect(changed(opener, 'Shadow', 1)).toBe(true)
    expect(changed({ mode: 'Shadow', lots: 1 }, 'Shadow', 2)).toBe(true)
  })

  it('takes whole lots of 1 or more, with no upper cap', () => {
    expect(parseLots(' 2 ')).toBe(2)
    expect(parseLots('40')).toBe(40)
    expect(parseLots('0')).toBeNull()
    expect(parseLots('1.5')).toBeNull()
    expect(parseLots('-1')).toBeNull()
    expect(parseLots('')).toBeNull()
  })
})

describe('the results', () => {
  it('puts live first and measures the entry against paper', () => {
    expect(
      orderTotals([
        { mode: 'SHADOW', trades: 1, open: 0, netPnl: 5 },
        { mode: 'LIVE', trades: 1, open: 0, netPnl: 3 },
      ]).map((t) => t.mode),
    ).toEqual(['LIVE', 'SHADOW'])
    expect(entrySlip({ entryPrice: 120.05, paperEntryPrice: 120 })).toBe(0.05)
    expect(entrySlip({ entryPrice: 120, paperEntryPrice: null })).toBeNull()
  })
})

describe('an exit that is not finished', () => {
  const held = (over: Partial<LivePosition>) => ({ id: 1, userId: 1, strategyName: 'TrendRider', status: 'Open', exitReason: null, ...over }) as LivePosition
  const script = { userId: 1, strategyName: 'TrendRider' }

  it('is an open position whose exit was asked for, of that script only', () => {
    expect(exitOwed(script, [held({})])).toBeNull()
    expect(exitOwed(script, [held({ status: 'Closed', exitReason: 'target' })])).toBeNull()
    expect(exitOwed(script, [held({ exitReason: 'target', userId: 2 }), held({ exitReason: 'target', strategyName: 'GhostV2' })])).toBeNull()
    expect(exitOwed(script, [held({}), held({ id: 2, exitReason: 'target' })])?.id).toBe(2)
  })
})

describe('slNote', () => {
  const open = { status: 'Open', mode: 'LIVE', slTrigger: 60, exitReason: null } as const

  it('says where the SL order rests, and that shadow only would have one', () => {
    expect(slNote(open, 50)).toEqual({ text: 'SL ₹60.00 at Upstox', missing: false })
    expect(slNote({ ...open, mode: 'SHADOW' }, 50)?.text).toBe('SL ₹60.00 would be at Upstox')
  })

  it('says when an open position has none, unless it is closing or SL orders are off', () => {
    expect(slNote({ ...open, slTrigger: null }, 50)).toEqual({ text: 'no SL at Upstox', missing: true })
    expect(slNote({ ...open, slTrigger: null, exitReason: 'target' }, 50)).toBeNull()
    expect(slNote({ ...open, slTrigger: null }, null)).toBeNull()
    expect(slNote({ ...open, status: 'Closed' }, 50)).toBeNull()
  })
})
