import { describe, expect, it } from 'vitest'
import { candleIndexAt, flowEmpty, istClock, lakh, nearDelta, pickStrikes, rupees, shortVolume, sideOf, strongSide, tradesOf, type FlowCandle } from './optionFlow'
import type { LivePosition, OptionChain, OptionChainLeg } from './types'

const candle = (over: Partial<FlowCandle> = {}): FlowCandle => ({
  startUtc: '2026-12-11T03:45:00Z',
  complete: true,
  open: 100,
  high: 101,
  low: 99,
  close: 100.5,
  futureVolume: null,
  volumeZ: null,
  oiDelta: null,
  volumeDelta: null,
  oiChange: null,
  callWall: null,
  callWallOi: null,
  putWall: null,
  putWallOi: null,
  pcr: null,
  spot: null,
  chainAtUtc: null,
  call: [],
  put: [],
  ...over,
})

const leg = (delta: number, ltp: number): OptionChainLeg =>
  ({ delta, lastTradedPrice: ltp, impliedVolatility: 14 }) as unknown as OptionChainLeg

describe('the score', () => {
  it('names the side a point went to', () => {
    const c = candle({ call: ['oiDelta', 'volDelta'], put: ['volume'] })
    expect(sideOf(c, 'oiDelta')).toBe('CE')
    expect(sideOf(c, 'volume')).toBe('PE')
    expect(sideOf(c, 'fresh')).toBeNull()
  })

  it('calls a side strong only at three points or more', () => {
    expect(strongSide(candle({ call: ['oiDelta', 'volDelta'] }))).toBeNull()
    expect(strongSide(candle({ call: ['volume', 'oiDelta', 'volDelta'] }))).toBe('CE')
    expect(strongSide(candle({ put: ['volume', 'fresh', 'oiDelta', 'volDelta'] }))).toBe('PE')
  })
})

describe('numbers as the owner reads them', () => {
  it('writes lakh with a sign', () => {
    expect(lakh(5_760_000)).toBe('+57.6 L')
    expect(lakh(-1_480_000)).toBe('−14.8 L')
    expect(lakh(null)).toBe('–')
  })
  it('shortens futures volume', () => {
    expect(shortVolume(45_825)).toBe('45.8K')
    expect(shortVolume(298_090)).toBe('2.98 L')
  })
  it('rounds rupees and keeps the sign', () => {
    expect(rupees(12_681.5)).toBe('+₹12,682')
    expect(rupees(-4_114.5)).toBe('−₹4,115')
    expect(rupees((158.05 - 189.7) * 130)).toBe('−₹4,115')
  })
  it('reads the clock in IST', () => {
    expect(istClock('2026-12-11T04:25:00Z')).toBe('09:55')
  })
})

describe('the strike', () => {
  it('is the one whose delta is nearest 0.6 on each side', () => {
    const chain = {
      spotPrice: 25705,
      strikes: [
        { strikePrice: 25600, call: leg(0.66, 250), put: leg(-0.35, 92) },
        { strikePrice: 25650, call: leg(0.61, 218.6), put: leg(-0.4, 110) },
        { strikePrice: 25700, call: leg(0.56, 189.2), put: leg(-0.44, 129) },
        { strikePrice: 25850, call: leg(0.4, 120), put: leg(-0.59, 205) },
      ],
    } as unknown as OptionChain
    const { call, put } = pickStrikes(chain)
    expect(call?.strike).toBe(25650)
    expect(call?.ltp).toBe(218.6)
    expect(put?.strike).toBe(25850)
  })
  it('never goes past the money for a strike whose price is hours old', () => {
    // 8 Dec 2026, an expiry, at 14:20: the 27150 put had not traded for hours, and its delta was worked out from that price.
    const chain = {
      spotPrice: 25963,
      strikes: [
        { strikePrice: 24750, call: leg(0.61, 1201), put: leg(-0.01, 0.05) },
        { strikePrice: 25900, call: leg(0.97, 66), put: leg(-0.05, 1.2) },
        { strikePrice: 25950, call: leg(0.52, 24), put: leg(-0.44, 13) },
        { strikePrice: 26000, call: leg(0.12, 4), put: leg(-0.96, 41) },
        { strikePrice: 27150, call: leg(0.01, 0.05), put: leg(-0.79, 1391.8) },
      ],
    } as unknown as OptionChain
    const { call, put } = pickStrikes(chain)
    expect([call?.strike, put?.strike]).toEqual([25950, 25950])
    expect(call && nearDelta(call)).toBe(true)
    expect(put && nearDelta(put)).toBe(false)
  })
  it('starts from the strike the chain calls at the money, in any order, and passes over one without a delta', () => {
    const chain = {
      spotPrice: 25705,
      strikes: [
        { strikePrice: 25800, isAtTheMoney: false, call: leg(0.45, 140), put: leg(-0.58, 180) },
        { strikePrice: 25700, isAtTheMoney: true, call: leg(0.53, 189), put: leg(-0.47, 129) },
        { strikePrice: 25600, isAtTheMoney: false, call: leg(0.63, 250), put: null },
        { strikePrice: 25650, isAtTheMoney: false, call: { ...leg(0, 0), delta: null }, put: null },
        { strikePrice: 25750, isAtTheMoney: false, call: null, put: { ...leg(0, 0), delta: null } },
      ],
    } as unknown as OptionChain
    const { call, put } = pickStrikes(chain)
    expect([call?.strike, put?.strike]).toEqual([25600, 25800])
  })
  it('stops at an in-the-money price that has no delta, on an expiry afternoon', () => {
    // 8 Dec 2026 at 15:25: every put near the money was at its own worth, and the next one with a delta was 26850.
    const bare = (ltp: number) => ({ ...leg(0, ltp), delta: null })
    const chain = {
      spotPrice: 25924,
      strikes: [
        { strikePrice: 25850, call: leg(0.9, 79), put: leg(-0.01, 0.05) },
        { strikePrice: 25900, call: leg(0.8, 30), put: leg(-0.06, 0.05) },
        { strikePrice: 25950, call: bare(0.05), put: bare(21) },
        { strikePrice: 26000, call: bare(0.05), put: bare(71) },
        { strikePrice: 26850, call: null, put: leg(-0.98, 915) },
      ],
    } as unknown as OptionChain
    const { call, put } = pickStrikes(chain)
    expect([call?.strike, put?.strike, put?.ltp, put?.delta]).toEqual([25900, 25950, 21, null])
    expect(put && nearDelta(put)).toBe(false)
  })
  it('gives nothing without a chain', () => {
    expect(pickStrikes(null)).toEqual({ call: null, put: null })
  })
})

describe('the trades', () => {
  const position = (over: Partial<LivePosition>): LivePosition =>
    ({
      id: 1,
      groupId: 'g',
      symbol: 'NSE:NIFTY25D1525700CE',
      contract: { underlying: 'NIFTY', strike: 25700, optionType: 'CE', expiryDate: '2026-12-15', label: 'NIFTY 25700 CE' },
      side: 'BUY',
      lots: 2,
      lotSize: 65,
      quantity: 130,
      status: 'Closed',
      entryPrice: 189.7,
      exitPrice: 158.05,
      openedUtc: '2026-12-11T04:25:02Z',
      closedUtc: '2026-12-11T04:46:36Z',
      ...over,
    }) as unknown as LivePosition

  it('takes P&L as exit less entry times quantity, nothing else', () => {
    const [t] = tradesOf([position({})])
    expect(t.pnl).toBeCloseTo(-4114.5, 6)
    expect(t.side).toBe('CE')
    expect(t.strike).toBe(25700)
  })
  it('leaves an open leg without P&L, and sorts by entry', () => {
    const out = tradesOf([position({ id: 2, openedUtc: '2026-12-11T06:00:00Z', exitPrice: null, closedUtc: null }), position({})])
    expect(out.map((t) => t.key)).toEqual(['1', '2'])
    expect(out[1].pnl).toBeNull()
  })
})

describe('an empty chart', () => {
  const session = { isTradingDay: true, holidayName: null, sessionOpenUtc: '2026-12-31T03:45:00Z', sessionCloseUtc: '2026-12-31T10:00:00Z' }
  const at = (iso: string) => Date.parse(iso)
  it('says when the market opens, not that nothing was recorded', () => {
    expect(flowEmpty(null, session, at('2026-12-31T02:00:00Z'))).toEqual({
      text: 'The market opens at 09:15. The first candle appears here by itself; an earlier day can be picked above.',
      waiting: true,
    })
  })
  it('waits for the first candle after the open, and stops waiting at the close', () => {
    expect(flowEmpty(null, session, at('2026-12-31T03:45:30Z')).text).toBe("Waiting for today's first candle. It appears here by itself.")
    expect(flowEmpty(null, session, at('2026-12-31T10:00:00Z'))).toEqual({ text: 'No candles were recorded today.', waiting: false })
  })
  it('names the holiday', () => {
    expect(flowEmpty(null, { ...session, isTradingDay: false, holidayName: 'Republic Day' }, at('2026-12-31T05:00:00Z')).text).toBe(
      'The market is closed today (Republic Day). Pick an earlier day above.',
    )
  })
  it('keeps to the plain fact for an earlier day, and claims nothing while the session is unknown', () => {
    expect(flowEmpty('2026-12-25', session, at('2026-12-31T02:00:00Z'))).toEqual({ text: 'No candles were recorded on this day.', waiting: false })
    expect(flowEmpty(null, undefined, 0)).toEqual({ text: 'No candles yet today.', waiting: true })
  })
})

describe('placing a moment on the candles', () => {
  const candles = [candle({ startUtc: '2026-12-11T03:45:00Z' }), candle({ startUtc: '2026-12-11T03:50:00Z' }), candle({ startUtc: '2026-12-11T03:55:00Z' })]
  it('finds the candle a time falls in', () => {
    expect(candleIndexAt(candles, '2026-12-11T03:52:10Z')).toBe(1)
    expect(candleIndexAt(candles, '2026-12-11T04:30:00Z')).toBe(2)
    expect(candleIndexAt(candles, '2026-12-11T03:40:00Z')).toBe(-1)
  })
})
