/**
 * One form, several targets: the same backtest started once per leg target, so
 * "what if it booked 10, 20, 30 or 50 points?" is answered side by side on the
 * compare page instead of by filling the form in four times.
 *
 * The server replays a few backtests at a time and refuses the next one with a
 * 429. The ones past that wait here and are asked for again, so the page that
 * started them has to stay open until the last one has begun.
 */

import { ApiError } from './api'
import { MAX_COMPARE, MIN_COMPARE } from './backtestCompare'
import type { StartBacktestRequest, StartBacktestResponse } from './types'

export type ParsedTargets = { targets: number[]; error: null } | { targets: null; error: string }

/** "10, 20 30" as points, each once, in the order typed; 0 is a run without a target. Blank is an empty list. */
export function parseTargets(text: string): ParsedTargets {
  const parts = text.split(/[\s,]+/).filter(Boolean)
  const targets: number[] = []
  for (const part of parts) {
    const points = Number(part)
    if (!/^\d+(\.\d+)?$/.test(part) || !Number.isFinite(points)) {
      return { targets: null, error: `“${part}” is not a number of points. Write the targets as 10, 20, 30.` }
    }
    if (!targets.includes(points)) targets.push(points)
  }
  if (targets.length > 0 && targets.length < MIN_COMPARE) {
    return { targets: null, error: `Give at least ${MIN_COMPARE} targets to compare. For one, use Target points above.` }
  }
  if (targets.length > MAX_COMPARE) {
    return { targets: null, error: `At most ${MAX_COMPARE} targets can be compared at once.` }
  }
  return { targets, error: null }
}

/** The same run with this leg target in place of the form's own (points and percent); 0 takes the target away. */
export function withLegTarget(body: StartBacktestRequest, points: number): StartBacktestRequest {
  return {
    ...body,
    risk: {
      ...body.risk,
      leg: { ...body.risk?.leg, targetPoints: points > 0 ? points : null, targetPercent: null },
    },
  }
}

export interface StartAllOptions {
  start: (body: StartBacktestRequest) => Promise<StartBacktestResponse>
  /** Called with the ids started so far, each time one starts and when the next has to wait. */
  onProgress: (started: number[], waiting: boolean) => void
  /** True once the form is gone: nothing more is started. */
  cancelled: () => boolean
  pause?: () => Promise<void>
}

export interface StartAllResult {
  started: number[]
  /** What stopped it before the last one, when something did. */
  error: unknown
}

const RETRY_MS = 5_000

/** Starts the runs in order, waiting for a free place whenever the server is full. */
export async function startAll(bodies: readonly StartBacktestRequest[], options: StartAllOptions): Promise<StartAllResult> {
  const { start, onProgress, cancelled, pause = () => new Promise((done) => setTimeout(done, RETRY_MS)) } = options
  const started: number[] = []
  for (const body of bodies) {
    for (;;) {
      if (cancelled()) return { started, error: null }
      try {
        started.push((await start(body)).runId)
        onProgress([...started], false)
        break
      } catch (error) {
        if (!(error instanceof ApiError && error.status === 429)) return { started, error }
        onProgress([...started], true)
        await pause()
      }
    }
  }
  return { started, error: null }
}
