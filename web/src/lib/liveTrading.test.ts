import { describe, expect, it } from 'vitest'
import {
  brokerSaleNote,
  changed,
  disconnectQuestion,
  downloadPath,
  entrySlip,
  eventTone,
  exitOwed,
  goLiveQuestion,
  isProblem,
  kindLabel,
  lastId,
  logPath,
  mergeEvents,
  orderTotals,
  parseLots,
  positionPnl,
  realMoney,
  slNote,
  startsAs,
  switchText,
} from './liveTrading'
import type { LiveEvent, LivePosition, LiveSummary } from './liveTrading'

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
        { mode: 'SHADOW', trades: 1, open: 0, netPnl: 5, grossPnl: 0, charges: 0, openPnl: null },
        { mode: 'LIVE', trades: 1, open: 0, netPnl: 3, grossPnl: 0, charges: 0, openPnl: null },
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

describe('real money beside paper', () => {
  const call = 'NSE:NIFTY26D2926000CE'
  const none: LiveSummary = { routes: [], held: [], livePnl: 0, liveTrades: 0 }
  const live: LiveSummary = {
    routes: [
      { userId: 1, strategyName: 'TrendRider', mode: 'Live', lots: 1 },
      { userId: 1, strategyName: 'Spark', mode: 'Shadow', lots: 1 },
    ],
    held: [
      { runId: 10, symbol: call, mode: 'LIVE', quantity: 65 },
      { runId: 11, symbol: call, mode: 'SHADOW', quantity: 65 },
    ],
    livePnl: -320,
    liveTrades: 0,
  }
  const name = () => 'NIFTY 26000 CE'

  it('says on a sell button that the real position goes too', () => {
    expect(brokerSaleNote(live, 10, call, name)).toBe('REAL MONEY: 65 units of NIFTY 26000 CE at Upstox are sold too, at the bid.')
    expect(brokerSaleNote(live, 10, null, name)).toContain('REAL MONEY')
  })

  it('says paper only for another leg, another run, or shadow', () => {
    for (const [run, symbol] of [[10, 'NSE:NIFTY26D2925900PE'], [12, call], [11, call]] as const) {
      expect(brokerSaleNote(live, run, symbol, name)).toMatch(/^Paper only/)
    }
  })

  it('never calls it paper when the API did not answer', () => {
    expect(brokerSaleNote(undefined, 10, call, name)).toContain('could not be read')
    expect(startsAs(undefined, 1, 'TrendRider')).toBeNull()
    expect(realMoney(undefined)).toBeNull()
  })

  it('knows how a start will trade, by account and script', () => {
    expect(startsAs(live, 1, 'TrendRider')).toBe('Live')
    expect(startsAs(live, 2, 'TrendRider')).toBe('Off')
    expect(startsAs(live, 1, 'Spark')).toBe('Shadow')
  })

  it('counts only real money', () => {
    expect(realMoney(live)).toEqual({ scripts: 1, open: 1, pnl: -320, trades: 0 })
    expect(realMoney(none)).toBeNull()
    // Switched off since, with a real trade closed today: still shown.
    expect(realMoney({ ...none, livePnl: 500, liveTrades: 1 })).toEqual({ scripts: 0, open: 0, pnl: 500, trades: 1 })
  })

  it('asks before Upstox is disconnected, and says what is open there', () => {
    const upstox = { key: 'upstox', displayName: 'Upstox' }
    expect(disconnectQuestion(upstox, live)).toContain('REAL MONEY: 1 position is open at Upstox. Without the sign-in the desk cannot sell it.')
    expect(disconnectQuestion(upstox, none)).not.toContain('REAL MONEY')
    expect(disconnectQuestion(upstox, undefined)).toContain('could not be read')
    expect(disconnectQuestion({ key: 'fyers', displayName: 'FYERS' }, live)).not.toContain('Upstox')
  })
})

describe('goLiveQuestion', () => {
  const s = { display: 'Opener', userName: 'owner', mode: 'Shadow', lots: 1 } as const

  it('names the script, the account and the lots before real money', () => {
    const text = goLiveQuestion(s, 'Live', 2, true)
    for (const part of ['Go LIVE with real money?', 'Script: Opener', 'Account: owner', 'Lots per trade: 2 (now: Shadow)', 'real orders go to Upstox']) expect(text).toContain(part)
    expect(goLiveQuestion(s, 'Live', 2, false)).toContain('switched off on the server')
  })

  it('asks for new lots on a live script, and for nothing else', () => {
    expect(goLiveQuestion({ ...s, mode: 'Live' }, 'Live', 3, true)).toContain('Lots per trade: 3 (now: 1 lot)')
    expect(goLiveQuestion(s, 'Shadow', 3, true)).toBeNull()
    expect(goLiveQuestion({ ...s, mode: 'Live' }, 'Off', 1, true)).toBeNull()
  })
})

describe('positionPnl', () => {
  it('is exit − entry once closed, and at the last price while open, marked when that is old', () => {
    expect(positionPnl({ status: 'Closed', grossPnl: 900, openPnl: null, lastPriceAgeSeconds: null }, 15)).toEqual({ value: 900, stale: false })
    expect(positionPnl({ status: 'Open', grossPnl: null, openPnl: -65, lastPriceAgeSeconds: 3 }, 15)).toEqual({ value: -65, stale: false })
    expect(positionPnl({ status: 'Open', grossPnl: null, openPnl: -65, lastPriceAgeSeconds: 90 }, 15)).toEqual({ value: -65, stale: true })
    expect(positionPnl({ status: 'Open', grossPnl: null, openPnl: null, lastPriceAgeSeconds: null }, 15)).toEqual({ value: null, stale: false })
  })
})
