import { describe, expect, it } from 'vitest'

import { ApiError } from './api'
import { describeFeedState, feedDiagnostics, feedsOverview, feedsView, heartbeatView, readinessFeedState, recordingListCount } from './feeds'
import { meaningfulError } from './pulse'
import type { IngestorStatus, LiveFeed } from './types'

/**
 * The feeds panel must never offer Start on a guess.
 *
 * The header of the same page once showed a green Start for ~2 s on a feed
 * that was running, because a query that had not answered yet read as
 * "stopped". These pin the rule for every vendor's row: no control before the
 * first answer, none when the list could not be fetched, and none on an old
 * answer kept on screen after a refresh failed.
 */

const fyers: LiveFeed = {
  key: 'fyers',
  displayName: 'FYERS',
  isRunning: true,
  managed: true,
  processId: 4242,
  source: 'managed',
}

const truedata: LiveFeed = {
  key: 'truedata',
  displayName: 'TrueData',
  isRunning: false,
  managed: false,
  processId: null,
  source: 'none',
}

describe('feedsView', () => {
  it('claims nothing before the API has answered', () => {
    const view = feedsView({ isPending: true, isError: false, error: null, data: undefined })
    expect(view.kind).toBe('checking')
    expect('rows' in view).toBe(false)
  })

  it('offers no feed at all when the first request failed', () => {
    const error = new Error('502')
    const view = feedsView({ isPending: false, isError: true, error, data: undefined })
    expect(view).toEqual({ kind: 'failed', error })
  })

  it('offers Stop on a running feed and Start on a stopped one once answered', () => {
    const view = feedsView({ isPending: false, isError: false, error: null, data: [fyers, truedata] })
    if (view.kind !== 'ready') throw new Error(`expected ready, got ${view.kind}`)
    expect(view.stale).toBe(false)
    expect(view.rows.map((r) => [r.feed.key, r.control])).toEqual([
      ['fyers', 'stop'],
      ['truedata', 'start'],
    ])
  })

  it('offers nothing on a last-known answer after a refresh failed', () => {
    const view = feedsView({ isPending: false, isError: true, error: new Error('timeout'), data: [fyers, truedata] })
    if (view.kind !== 'ready') throw new Error(`expected ready, got ${view.kind}`)
    expect(view.stale).toBe(true)
    expect(view.rows.every((r) => r.control === 'none')).toBe(true)
    expect(view.rows[1].state).toBe('Stopped — last known')
  })
})

describe('describeFeedState', () => {
  it('says how the API holds a running feed', () => {
    expect(describeFeedState(fyers)).toBe('Running (pid 4242)')
    expect(describeFeedState({ ...fyers, managed: false, source: 'adopted' })).toBe('Running (adopted, pid 4242)')
    expect(describeFeedState(truedata)).toBe('Stopped')
  })
})

describe('feedDiagnostics', () => {
  // 2026-09-15 07:50 IST: Dhan running, FYERS stopped, last night's TrueData recap row still in the table.
  const now = Date.parse('2026-09-15T02:20:30Z')
  const beat = (sourceName: string, at: string, extra: Partial<IngestorStatus> = {}): IngestorStatus => ({
    sourceName,
    status: 'Running',
    lastHeartbeatUtc: at,
    lastWatchlistRefreshUtc: at,
    currentSubscribedSymbols: ['A', 'B'],
    lastError: null,
    updatedUtc: at,
    isHealthy: true,
    ...extra,
  })
  const dhan: LiveFeed = { key: 'dhan', displayName: 'Dhan', isRunning: true, managed: true, processId: 222061, source: 'managed' }
  const fyersOff: LiveFeed = { ...fyers, isRunning: false, managed: false, processId: null, source: 'none' }
  const heartbeats = [
    beat('python-dhan-feed', '2026-09-15T02:20:19Z'),
    beat('python-live-ingestor', '2026-09-15T02:17:32Z', { status: 'Disconnected', isHealthy: false, currentSubscribedSymbols: [] }),
    beat('python-truedata-recap', '2026-09-14T09:00:55Z', { status: 'Disconnected', isHealthy: false, lastError: 'None None' }),
  ]

  it('joins each feed to its own heartbeat, never to any healthy one', () => {
    const d = feedDiagnostics([fyersOff, truedata, dhan], heartbeats, now)
    const byKey = Object.fromEntries(d.rows.map((r) => [r.key, r]))
    expect(byKey.dhan).toMatchObject({ process: 'Running (pid 222061)', heartbeat: 'Running', heartbeatTone: 'pos', symbols: 2, note: null })
    // Dhan's healthy heartbeat must not make FYERS look like it runs outside the console.
    expect(byKey.fyers).toMatchObject({ process: 'Stopped', heartbeat: 'Disconnected · quiet', note: null })
    expect(byKey.truedata).toMatchObject({ heartbeat: null, error: null })
  })

  it('moves heartbeats older than half an hour out of the rows', () => {
    const d = feedDiagnostics([fyersOff, truedata, dhan], heartbeats, now)
    expect(d.older.map((o) => o.sourceName)).toEqual(['python-truedata-recap'])
  })

  it('says when a heartbeat arrives with no process behind it', () => {
    const d = feedDiagnostics([fyersOff], [beat('python-live-ingestor', '2026-09-15T02:20:25Z')], now)
    expect(d.rows[0].note).toContain('started outside this console')
  })

  it('drops error text that says nothing', () => {
    expect(meaningfulError('None None')).toBeNull()
    expect(meaningfulError(' null ')).toBeNull()
    expect(meaningfulError('')).toBeNull()
    expect(meaningfulError('DH-901 Invalid_Authentication')).toBe('DH-901 Invalid_Authentication')
  })
})

describe('readinessFeedState', () => {
  const healthy = { isHealthy: true }
  const dead = { isHealthy: false }

  it('is live when any one feed is healthy, not only when all are', () => {
    // 16 Sep 2026: Dhan carried the day, FYERS and TrueData were idle, and the
    // strategy page still said the live feed was not running.
    expect(readinessFeedState([dead, healthy, dead], false, true)).toBe('live')
    expect(readinessFeedState([healthy], false, true)).toBe('live')
  })

  it('is degraded when a feed process runs but none is healthy yet', () => {
    expect(readinessFeedState([dead], true, true)).toBe('degraded')
    expect(readinessFeedState([], true, true)).toBe('degraded')
  })

  it('is stopped when nothing runs', () => {
    expect(readinessFeedState([dead, dead], false, true)).toBe('stopped')
    expect(readinessFeedState([], false, true)).toBe('stopped')
  })

  it('says nothing until an answer arrives', () => {
    expect(readinessFeedState(undefined, undefined, false)).toBeNull()
  })
})

describe('heartbeatView', () => {
  const now = Date.parse('2026-12-22T07:00:00Z') // 12:30 IST
  const row = (at: string, extra: Partial<IngestorStatus> = {}): IngestorStatus => ({
    sourceName: 'python-angel-feed',
    status: 'Running',
    lastHeartbeatUtc: at,
    lastWatchlistRefreshUtc: null,
    currentSubscribedSymbols: [],
    lastError: null,
    updatedUtc: at,
    isHealthy: false,
    ...extra,
  })

  it('says a row that stopped beating long ago is stopped, in grey, whatever it last wrote', () => {
    // Angel One's row still said "Running" three weeks after its last beat.
    const v = heartbeatView(row('2026-12-02T05:08:00Z'), now)
    expect(v).toMatchObject({ tone: 'neutral', stopped: true })
    expect(v.label).toMatch(/^Stopped · last seen /)
    expect(v.label).not.toContain('(Running)')
    expect(heartbeatView(row('2026-10-14T06:42:00Z', { status: 'Refused' }), now).label).toContain('(Refused)')
  })

  it('keeps a live row green and a row that just went quiet amber', () => {
    expect(heartbeatView(row('2026-12-22T06:59:58Z', { isHealthy: true }), now)).toEqual({ label: 'Running', tone: 'pos', stopped: false })
    expect(heartbeatView(row('2026-12-22T06:55:00Z'), now)).toEqual({ label: 'Running · quiet', tone: 'warn', stopped: false })
    expect(heartbeatView(row('2026-12-22T06:55:00Z', { status: 'Refused' }), now).tone).toBe('neg')
  })
})

describe('feedsOverview', () => {
  const now = Date.parse('2026-12-22T07:00:00Z')
  const row = (sourceName: string, at: string, isHealthy = false): IngestorStatus => ({
    sourceName,
    status: 'Running',
    lastHeartbeatUtc: at,
    lastWatchlistRefreshUtc: null,
    currentSubscribedSymbols: [],
    lastError: null,
    updatedUtc: at,
    isHealthy,
  })

  it('reads one live feed as healthy and the rest as idle backups, newest row per feed only', () => {
    // 22 Dec 2026: "1/5 sources healthy" on a good Dhan day.
    const o = feedsOverview(
      [
        row('python-dhan-feed', '2026-12-22T06:59:59Z', true),
        row('python-live-ingestor', '2026-12-01T18:25:00Z'),
        row('python-angel-feed', '2026-12-02T05:08:00Z'),
        row('python-truedata-feed', '2026-10-14T06:42:00Z'),
        row('python-truedata-recap', '2026-09-14T13:00:00Z'),
      ],
      now,
    )
    expect(o).toEqual({ live: ['Dhan'], idle: 3, newestUtc: '2026-12-22T06:59:59Z' })
  })

  it('has nothing live when no row is beating', () => {
    expect(feedsOverview([row('python-angel-feed', '2026-12-02T05:08:00Z')], now)).toMatchObject({ live: [], idle: 1 })
    expect(feedsOverview(undefined, now)).toEqual({ live: [], idle: 0, newestUtc: null })
  })
})

describe('recordingListCount', () => {
  it('counts a list that came back, and never calls a missing one empty', () => {
    expect(recordingListCount(new Array(48).fill({}), null)).toEqual({ value: '48', note: null })
    expect(recordingListCount([], null)).toEqual({ value: '0', note: null })
    expect(recordingListCount(undefined, null)).toEqual({ value: '…', note: null })
    expect(recordingListCount(undefined, new ApiError(403, 'Forbidden'))).toEqual({ value: 'not known', note: 'your role cannot read the recording list' })
    expect(recordingListCount(undefined, new Error('network'))).toEqual({ value: 'not known', note: 'the recording list did not come back' })
  })
})
