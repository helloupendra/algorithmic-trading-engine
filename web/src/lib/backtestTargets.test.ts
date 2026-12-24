import { describe, expect, it } from 'vitest'
import { ApiError } from './api'
import { parseTargets, startAll, withLegTarget } from './backtestTargets'
import type { StartBacktestRequest } from './types'

const BODY: StartBacktestRequest = {
  strategyId: 7, underlying: 'NIFTY', resolution: '1', fromDate: '2026-09-24', toDate: '2026-12-23', lots: 2,
  stopLoss: null, target: null, eodSquareOffIst: '15:15', chargesPerLot: 0, parameters: {}, initialCapital: 1_000_000,
  risk: { overall: { stopLoss: 4_000, scope: 'day' }, leg: { stopLossPoints: 15, targetPoints: 25, targetPercent: 10 } },
}

describe('the targets to compare', () => {
  it('reads points in the order typed, each once, with 0 for no target', () => {
    expect(parseTargets('20, 10 30,20')).toEqual({ targets: [20, 10, 30], error: null })
    expect(parseTargets('0,12.5')).toEqual({ targets: [0, 12.5], error: null })
    expect(parseTargets('  ')).toEqual({ targets: [], error: null })
  })

  it('refuses what is not a number, a single target and more than four', () => {
    expect(parseTargets('10, abc').error).toContain('“abc”')
    expect(parseTargets('10, -5').error).toContain('“-5”')
    expect(parseTargets('20').error).toContain('at least 2')
    expect(parseTargets('10,20,30,40,50').error).toContain('At most 4')
  })

  it('replaces only the leg target', () => {
    const run = withLegTarget(BODY, 20)
    expect(run.risk).toEqual({
      overall: { stopLoss: 4_000, scope: 'day' },
      leg: { stopLossPoints: 15, targetPoints: 20, targetPercent: null },
    })
    expect(withLegTarget(BODY, 0).risk?.leg).toEqual({ stopLossPoints: 15, targetPoints: null, targetPercent: null })
    expect(BODY.risk?.leg?.targetPoints).toBe(25)
  })
})

describe('starting them', () => {
  const bodies = [10, 20, 30, 50].map((points) => withLegTarget(BODY, points))

  it('waits for a free place when the server is full, and starts every run once', async () => {
    const asked: Array<number | null | undefined> = []
    const waits: boolean[] = []
    let full = 2
    const result = await startAll(bodies, {
      start: async (body) => {
        const points = body.risk?.leg?.targetPoints
        if (points === 50 && full-- > 0) throw new ApiError(429, 'Concurrent backtest limit reached (3)')
        asked.push(points)
        return { runId: 100 + asked.length, message: '' }
      },
      onProgress: (_, waiting) => waits.push(waiting),
      cancelled: () => false,
      pause: async () => {},
    })
    expect(result).toEqual({ started: [101, 102, 103, 104], error: null })
    expect(asked).toEqual([10, 20, 30, 50])
    expect(waits).toEqual([false, false, false, true, true, false])
  })

  it('stops at a refusal and says which runs had started', async () => {
    const refusal = new ApiError(400, 'No sessions in range')
    let n = 0
    const result = await startAll(bodies, {
      start: async () => {
        if (++n === 3) throw refusal
        return { runId: n, message: '' }
      },
      onProgress: () => {},
      cancelled: () => false,
    })
    expect(result).toEqual({ started: [1, 2], error: refusal })
  })

  it('starts nothing more once the form is gone', async () => {
    let gone = false
    const result = await startAll(bodies, {
      start: async () => {
        gone = true
        return { runId: 1, message: '' }
      },
      onProgress: () => {},
      cancelled: () => gone,
    })
    expect(result.started).toEqual([1])
  })
})
