import { describe, expect, it } from 'vitest'

import { actionText } from './aiTrader'
import {
  SENTINEL_STALE_MINUTES,
  agentTotals,
  agentTrouble,
  agoText,
  attentionCounts,
  attentionKind,
  attentionLevel,
  attentionTone,
  consoleLink,
  dayTotals,
  splitCarried,
  decisionStatus,
  examText,
  istWhen,
  longDate,
  marketText,
  mostSeriousFirst,
  plural,
  readToday,
  readTodayAiTrader,
  recapText,
  runStatus,
  sentinelState,
  sumKnown,
  todayTab,
  worstFirst,
} from './today'
import type { AttentionItem, TodayAgent, TodayRun, TodayTrading } from './today'

/** 11:00 IST on 1 Oct 2026. */
const NOW = Date.parse('2026-10-01T05:30:00Z')

/** GET /api/Today exactly as the contract (private/ai-workspace/TODAY-CONTRACT.md) sends it. */
const body = {
  date: '2026-10-01',
  nowUtc: '2026-10-01T05:30:00Z',
  markets: [
    { exchange: 'NSE', state: 'open', opensUtc: '2026-10-01T03:45:00Z', closesUtc: '2026-10-01T10:00:00Z' },
    { exchange: 'MCX', state: 'open', opensUtc: '2026-10-01T03:30:00Z', closesUtc: '2026-10-01T18:00:00Z' },
  ],
  attention: [
    {
      level: 'critical',
      kind: 'trading',
      title: 'admin is down ₹1,03,383 today',
      detail: 'Fulcrum BANKNIFTY −₹86,804, charges ₹45,662',
      link: '/trade/runs/362',
      atUtc: '2026-10-01T05:20:00Z',
    },
    {
      level: 'high',
      kind: 'incident',
      title: 'Dhan feed stalled twice',
      detail: null,
      link: '/system/incidents?id=206',
      atUtc: '2026-10-01T04:58:00Z',
    },
    {
      level: 'info',
      kind: 'learning',
      title: 'One memory dropped',
      detail: 'did not fix the question it came from',
      link: '/ai/memory',
      atUtc: null,
    },
  ],
  trading: {
    accounts: [
      { userName: 'admin', net: -109156.0, gross: -48986.0, realizedNet: -118992, unrealized: 9836, charges: 70006.0, runsLive: 10, runsStopped: 3, openLegs: 6 },
      { userName: 'coderforchange', net: 2551.0, gross: 4120.0, realizedNet: 2551, unrealized: 0, charges: 1569.0, runsLive: 4, runsStopped: 0, openLegs: 2 },
    ],
    runs: [
      {
        runId: 362,
        userName: 'admin',
        strategy: 'Fulcrum',
        underlying: 'BANKNIFTY',
        status: 'Stopped',
        net: -86804.0,
        realizedNet: -86804, unrealized: 0, charges: 0,
        trades: 266,
        startedUtc: '2026-10-01T03:46:00Z',
        stoppedUtc: '2026-10-01T05:10:00Z',
        stopReason: 'Stop loss hit: P&L −₹86,804 ≤ −₹80,000',
      },
      {
        runId: 371,
        userName: 'coderforchange',
        strategy: 'GhostNifty',
        underlying: 'NIFTY',
        status: 'Running',
        net: 2551.0,
        realizedNet: 2551, unrealized: 0, charges: 1569,
        trades: 12,
        startedUtc: '2026-10-01T03:46:00Z',
        stoppedUtc: null,
        stopReason: null,
      },
    ],
    recapsToday: 0,
  },
  agents: [
    {
      key: 'trade-reviewer',
      name: 'Trade Reviewer',
      on: true,
      callsToday: 5,
      failedCallsToday: 0,
      reportsToday: { ok: 3, invalid: 0, failed: 0 },
      lastActivityUtc: '2026-10-01T05:26:00Z',
      highlights: [{ text: 'Run 299: followed the spec; one runner held to 15:30', link: '/ai/reports?id=43' }],
    },
    {
      key: 'news-analyst',
      name: 'News Analyst',
      on: false,
      callsToday: 0,
      failedCallsToday: 0,
      reportsToday: { ok: 0, invalid: 0, failed: 0 },
      lastActivityUtc: null,
      highlights: [],
    },
  ],
  learning: {
    activeMemories: 3,
    learnedToday: [{ id: 15, agentName: 'Desk Assistant', text: 'Sort the worst run by net after charges.', how: 'verified by the check' }],
    droppedToday: [{ id: 16, agentName: 'Desk Assistant', text: 'Quote gross P&L first.', why: 'did not fix the question it came from' }],
    checkToday: { passed: 11, total: 12 },
    checkDays: [
      { date: '2026-09-29', passed: 9, total: 12 },
      { date: '2026-09-30', passed: 11, total: 12 },
    ],
    latestExam: { reportId: 812, date: '2026-10-04', repeats: 3, questions: 150, practicePassK: 0.8654, holdoutPassK: 0.8 },
  },
  system: {
    sentinelLastUtc: '2026-10-01T05:28:00Z',
    checkup: { verdict: 'action', headline: 'Dhan token expires at 08:00 tomorrow', utc: '2026-10-01T03:25:00Z' },
    deploy: { commit: '83cfd22', utc: '2026-09-30T18:40:00Z', summary: 'engine changed: risk guard on net' },
    openIncidents: 4,
  },
  decisions: [
    {
      date: '2026-10-01',
      title: 'AI Trader setup',
      decided: "₹5 lakh paper account 'ai-trader'; index options buying only",
      by: 'owner',
      status: 'decided',
    },
    { date: '2026-09-30', title: 'Gross daily-loss limit', decided: 'Not set yet', by: 'Claude (default)', status: 'open' },
  ],
  aiTrader: {
    status: 'on',
    mode: 'shadow',
    decisions: 12,
    actions: 3,
    allowed: 2,
    refused: 1,
    noAnswer: 1,
    latest: [
      {
        atUtc: '2026-10-01T05:20:00Z',
        action: 'buy',
        underlying: 'NIFTY',
        option: 'CE',
        allowed: false,
        rule: 'stop',
        reason: 'NIFTY broke the morning high with PCR rising; buy the ATM call.',
        placed: null,
      },
      {
        atUtc: '2026-10-01T05:10:00Z',
        action: 'none',
        underlying: '',
        option: null,
        allowed: true,
        rule: 'ok',
        reason: 'No clear move: VIX flat, range inside the ATR.',
        placed: null,
      },
      {
        atUtc: '2026-10-01T05:00:00Z',
        action: '',
        underlying: '',
        option: null,
        allowed: false,
        rule: 'no-answer',
        reason: 'Timed out after 90 s.',
        placed: null,
      },
    ],
    shadowPositions: 2,
    shadowOpen: 1,
    shadowNet: -1240.5,
    live: null,
    validatorRejected: 0,
    validatorUnavailable: 0,
    riskMemoTightened: 0,
    placed: 0,
  },
}

describe('reading the day', () => {
  it('reads the body as the contract sends it', () => {
    const d = readToday(body)
    expect(d.date).toBe('2026-10-01')
    expect(d.nowUtc).toBe('2026-10-01T05:30:00Z')
    expect(d.markets).toEqual(body.markets)
    expect(d.attention).toEqual(body.attention)
    expect(d.trading).toEqual({ ...body.trading, runs: body.trading.runs })
    expect(d.agents).toEqual(body.agents)
    expect(d.learning).toEqual(body.learning)
    expect(d.system).toEqual(body.system)
    expect(d.decisions).toEqual(body.decisions)
    expect(d.aiTrader).toEqual(body.aiTrader)
  })

  it('refuses a body that is not the day, rather than drawing seven empty sections', () => {
    expect(() => readToday('<!doctype html>')).toThrow(/shape this page cannot read/)
    expect(() => readToday(null)).toThrow(/shape this page cannot read/)
    expect(() => readToday([body])).toThrow(/shape this page cannot read/)
    expect(() => readToday({ date: '2026-10-01' })).toThrow(/shape this page cannot read/)
  })

  it('marks a section the body left out as not known, never as empty', () => {
    const { attention: _a, learning: _l, ...rest } = body
    const d = readToday({ ...rest, system: 'oops', agents: { not: 'a list' } })
    expect(d.attention).toBeNull()
    expect(d.learning).toBeNull()
    expect(d.system).toBeNull()
    expect(d.agents).toBeNull()
    // The rest still reads.
    expect(d.trading?.accounts).toHaveLength(2)
    expect(d.decisions).toHaveLength(2)
  })

  it("reads the AI Trader's day only when the body sends one: null until it has been on or has looked", () => {
    const { aiTrader: _t, ...rest } = body
    expect(readToday(rest).aiTrader).toBeNull()
    expect(readToday({ ...body, aiTrader: null }).aiTrader).toBeNull()
    expect(readToday({ ...body, aiTrader: 'on' }).aiTrader).toBeNull()
    // The rest of the day reads the same without it.
    expect(readToday(rest).attention).toHaveLength(3)
  })

  it("reads the AI Trader's day defensively: counts are counts, a verdict is allowed only in as many words", () => {
    const t = readTodayAiTrader({
      status: 'ON',
      decisions: '12',
      actions: -2,
      allowed: 2.6,
      latest: [
        { atUtc: 'soon', action: 'BUY', underlying: 'nifty', allowed: 'true', rule: 'Size', reason: '  too big  ' },
        'junk',
        {},
        { action: 'none' },
        { action: 'none' },
      ],
    })
    expect(t).toEqual({
      status: 'on',
      mode: null,
      decisions: 0,
      actions: 0,
      allowed: 3,
      refused: 0,
      noAnswer: 0,
      latest: [
        { atUtc: null, action: 'buy', underlying: 'NIFTY', option: null, allowed: false, rule: 'size', reason: 'too big', placed: null },
        { atUtc: null, action: 'none', underlying: '', option: null, allowed: false, rule: '', reason: '', placed: null },
        { atUtc: null, action: 'none', underlying: '', option: null, allowed: false, rule: '', reason: '', placed: null },
      ],
      // An API from before the shadow book sends none of it: no positions, and a net not known (never ₹0).
      shadowPositions: 0,
      shadowOpen: 0,
      shadowNet: null,
      // Nor, from before 10 Oct, a live book or the checks' counts.
      live: null,
      validatorRejected: 0,
      validatorUnavailable: 0,
      riskMemoTightened: 0,
      placed: 0,
    })
    expect(readTodayAiTrader({ shadowPositions: 3.2, shadowOpen: -1, shadowNet: '500' })).toMatchObject({
      shadowPositions: 3,
      shadowOpen: 0,
      shadowNet: null,
    })
    expect(readTodayAiTrader({})?.status).toBe('not known')
    expect(readTodayAiTrader([])).toBeNull()
  })

  it("names the CE or PE of the AI Trader's buy on the card, and nothing it cannot read as one", () => {
    const latest = readTodayAiTrader({
      latest: [
        { atUtc: '2026-10-01T05:20:00Z', action: 'buy', underlying: 'NIFTY', option: 'ce', rule: 'ok', allowed: true },
        { atUtc: '2026-10-01T05:10:00Z', action: 'buy', underlying: 'BANKNIFTY', option: 'PE', rule: 'size' },
        { atUtc: '2026-10-01T05:00:00Z', action: 'buy', underlying: 'SENSEX', option: 'FUT', rule: 'ok' },
      ],
    })!.latest
    expect(latest.map((d) => d.option)).toEqual(['CE', 'PE', null])
    // The card's title is the AI Trader page's own wording.
    expect(latest.map((d) => actionText(d))).toEqual(['Buy NIFTY CE', 'Buy BANKNIFTY PE', 'Buy SENSEX'])
    // An API from before the option was sent: the buy still reads, without it.
    expect(actionText(readTodayAiTrader({ latest: [{ action: 'buy', underlying: 'NIFTY' }] })!.latest[0])).toBe('Buy NIFTY')
  })

  it("reads the AI Trader's live book, what it placed and what the checks did", () => {
    const t = readTodayAiTrader({
      mode: 'live',
      live: { positions: 2, open: 1, net: -332.4, charges: 137 },
      validatorRejected: 1,
      validatorUnavailable: 2,
      riskMemoTightened: 1,
      placed: 3,
      latest: [
        {
          atUtc: '2026-10-01T05:20:00Z',
          action: 'buy',
          underlying: 'NIFTY',
          allowed: true,
          rule: 'ok',
          placed: { kind: 'order', text: 'Order #12: bought 1 lot(s)', link: '/trade/runs/7', orderId: 12, positionId: 45, runId: 7 },
        },
      ],
    })!
    expect(t.live).toEqual({ positions: 2, open: 1, net: -332.4, charges: 137 })
    expect([t.validatorRejected, t.validatorUnavailable, t.riskMemoTightened, t.placed]).toEqual([1, 2, 1, 3])
    expect(t.latest[0].placed?.link).toBe('/trade/runs/7')
    // A live book whose net was not sent shows no net, never ₹0.
    expect(readTodayAiTrader({ live: { positions: 1, open: 1 } })!.live).toEqual({ positions: 1, open: 1, net: null, charges: null })
  })

  it('keeps an empty attention list empty: that is "nothing needs you"', () => {
    expect(readToday({ ...body, attention: [] }).attention).toEqual([])
  })

  it('puts the most serious first and the worst run first, whatever order they came in', () => {
    const d = readToday({
      ...body,
      attention: [body.attention[2], body.attention[1], { ...body.attention[0], level: 'medium' }, body.attention[0]],
      trading: { ...body.trading, runs: [body.trading.runs[1], body.trading.runs[0]] },
    })
    expect(d.attention!.map((a) => a.level)).toEqual(['critical', 'high', 'medium', 'info'])
    expect(d.trading!.runs.map((r) => r.runId)).toEqual([362, 371])
  })

  it('keeps unknown money as unknown, not as ₹0', () => {
    const d = readToday({
      ...body,
      trading: {
        accounts: [{ userName: 'admin', net: null, gross: 'lots', runsLive: 2 }],
        runs: [{ runId: 5, net: null }],
        recapsToday: 2,
      },
    })
    expect(d.trading!.accounts[0]).toEqual({
      userName: 'admin',
      net: null,
      gross: null,
      realizedNet: null,
      unrealized: null,
      charges: null,
      runsLive: 2,
      runsStopped: 0,
      openLegs: 0,
    })
    expect(d.trading!.runs[0]).toMatchObject({ runId: 5, strategy: 'Run 5', net: null, trades: 0, stopReason: null })
    expect(d.trading!.recapsToday).toBe(2)
  })

  it('drops rows it cannot show and keeps words it does not know', () => {
    const d = readToday({
      ...body,
      markets: [{ exchange: 'NSE', state: 'Halted', opensUtc: 'not a time' }, { state: 'open' }],
      attention: [
        { level: 'Urgent', kind: 'Weather', title: '  Rain  ', link: 'javascript:alert(1)' },
        { level: 'high', title: '' },
        'junk',
      ],
      trading: { accounts: [{ net: 5 }], runs: [{ strategy: 'no id' }] },
      agents: [
        { name: 'no key' },
        {
          key: 'desk-assistant',
          highlights: [{ text: '' }, { text: 'a', link: 'https://example.com' }, ...'bcdef'.split('').map((t) => ({ text: t }))],
        },
      ],
      decisions: [
        { date: '2026-10-01', title: '' },
        { title: 'Keep', status: 'Decided' },
      ],
    })
    expect(d.markets).toEqual([{ exchange: 'NSE', state: 'halted', opensUtc: null, closesUtc: null }])
    expect(d.attention).toEqual([{ level: 'urgent', kind: 'weather', title: 'Rain', detail: null, link: null, atUtc: null }])
    expect(d.trading).toEqual({ accounts: [], runs: [], recapsToday: 0 })
    expect(d.agents).toHaveLength(1)
    const agent = d.agents![0]
    expect(agent).toMatchObject({
      key: 'desk-assistant',
      name: 'desk-assistant',
      on: null,
      callsToday: 0,
      reportsToday: { ok: 0, invalid: 0, failed: 0 },
    })
    // At most four highlights, and only console routes become links.
    expect(agent.highlights).toEqual([
      { text: 'a', link: null },
      { text: 'b', link: null },
      { text: 'c', link: null },
      { text: 'd', link: null },
    ])
    expect(d.decisions).toEqual([{ date: '', title: 'Keep', decided: '', by: '', status: 'decided' }])
  })

  it('keeps the last seven days with a check, oldest first, and drops a day it cannot read', () => {
    const days = ['2026-09-21', '2026-09-30', '2026-09-22', '2026-09-23', '2026-09-24', '2026-09-25', '2026-09-26', '2026-09-29'].map(
      (date) => ({
        date,
        passed: 10,
        total: 12,
      }),
    )
    const d = readToday({
      ...body,
      learning: {
        ...body.learning,
        checkDays: [...days, { date: 'yesterday', passed: 1, total: 2 }, { date: '2026-09-28', passed: 1 }],
        checkToday: { passed: 3 },
      },
    })
    expect(d.learning!.checkDays.map((x) => x.date)).toEqual([
      '2026-09-22',
      '2026-09-23',
      '2026-09-24',
      '2026-09-25',
      '2026-09-26',
      '2026-09-29',
      '2026-09-30',
    ])
    expect(d.learning!.checkToday).toBeNull()
  })

  it('reads the learning lists without a row it cannot name', () => {
    const d = readToday({
      ...body,
      learning: {
        activeMemories: 'three',
        learnedToday: [
          { id: 'x', text: 'no id' },
          { id: 17, text: '' },
          { id: 18, text: 'kept' },
        ],
        droppedToday: null,
      },
    })
    expect(d.learning).toEqual({
      activeMemories: null,
      learnedToday: [{ id: 18, agentName: '', text: 'kept', how: '' }],
      droppedToday: [],
      checkToday: null,
      checkDays: [],
      latestExam: null,
    })
  })

  it('says the weekly exam in one line, a dash for a set with nothing scored', () => {
    const d = readToday({
      ...body,
      learning: { ...body.learning, latestExam: { reportId: 9, date: 'soon', repeats: 3, questions: 40, practicePassK: 0.5, holdoutPassK: 7 } },
    })
    expect(d.learning!.latestExam).toEqual({ reportId: 9, date: null, repeats: 3, questions: 40, practicePassK: 0.5, holdoutPassK: null })
    expect(examText(d.learning!.latestExam!)).toBe('pass^3: 50% practice, — held out · 40 questions')
  })

  it('reads a system with nothing reported yet', () => {
    const d = readToday({ ...body, system: { sentinelLastUtc: null, checkup: null, deploy: null } })
    expect(d.system).toEqual({ sentinelLastUtc: null, checkup: null, deploy: null, openIncidents: null })
  })
})

describe('links', () => {
  it('lets only a console route become a link', () => {
    expect(consoleLink('/system/incidents?id=206')).toBe('/system/incidents?id=206')
    expect(consoleLink(' /ai/memory#memory-15 ')).toBe('/ai/memory#memory-15')
    for (const bad of ['https://evil.example', '//evil.example', '/\\evil.example', 'javascript:alert(1)', 'ai/memory', '', null, 42]) {
      expect(consoleLink(bad)).toBeNull()
    }
  })
})

describe('the words', () => {
  it('names each attention level with a word and an incident tone, and puts an unknown one last', () => {
    expect(attentionLevel('critical')).toEqual({ key: 'critical', label: 'Critical', tone: 'neg', rank: 0 })
    expect(attentionLevel('high')).toMatchObject({ label: 'High', tone: 'neg' })
    expect(attentionLevel('medium')).toMatchObject({ label: 'Medium', tone: 'warn' })
    expect(attentionLevel('info')).toMatchObject({ label: 'Info', tone: 'neutral' })
    expect(attentionLevel('urgent')).toEqual({ key: null, label: 'Urgent', tone: 'neutral', rank: 4 })
    expect(attentionKind('check')).toBe('Check')
    expect(attentionKind('ai-trader')).toBe('AI Trader')
    expect(attentionKind('data')).toBe('Data')
    expect(attentionKind('compliance')).toBe('Circular')
    expect(attentionKind('weather')).toBe('Weather')
    expect(attentionKind('')).toBe('')
  })

  it('sorts stably within a level', () => {
    const item = (level: string, title: string): AttentionItem => ({ level, kind: '', title, detail: null, link: null, atUtc: null })
    const sorted = mostSeriousFirst([item('info', 'a'), item('high', 'b'), item('odd', 'c'), item('high', 'd'), item('critical', 'e')])
    expect(sorted.map((x) => x.title)).toEqual(['e', 'b', 'd', 'a', 'c'])
  })

  it('puts a run without a net after every run with one', () => {
    const run = (runId: number, net: number | null) => ({ runId, net }) as TodayRun
    expect(worstFirst([run(1, null), run(2, 50), run(3, -10), run(4, null), run(5, -10)]).map((r) => r.runId)).toEqual([3, 5, 2, 1, 4])
  })

  it("says a market's state and its next time in IST", () => {
    const [nse, mcx] = readToday(body).markets!
    expect(marketText(nse, NOW)).toEqual({ text: 'NSE open · closes 15:30', tone: 'pos' })
    expect(marketText(mcx, NOW)).toEqual({ text: 'MCX open · closes 23:30', tone: 'pos' })
    expect(marketText({ exchange: 'NSE', state: 'pre-open', opensUtc: '2026-10-01T03:45:00Z', closesUtc: null }, NOW).text).toBe(
      'NSE pre-open · opens 09:15',
    )
    // Opening on another day names the day: Friday 2 Oct.
    expect(marketText({ exchange: 'NSE', state: 'closed', opensUtc: '2026-10-02T03:45:00Z', closesUtc: null }, NOW).text).toBe(
      'NSE closed · opens Fri 09:15',
    )
    expect(marketText({ exchange: 'NSE', state: 'holiday', opensUtc: null, closesUtc: null }, NOW)).toEqual({
      text: 'NSE holiday',
      tone: 'neutral',
    })
    expect(marketText({ exchange: 'NSE', state: 'halted', opensUtc: null, closesUtc: null }, NOW).text).toBe('NSE halted')
  })

  it('writes IST clock times, with the weekday on another day', () => {
    expect(istWhen('2026-10-01T05:20:00Z', NOW)).toBe('10:50')
    expect(istWhen('2026-09-30T18:40:00Z', NOW)).toBe('00:10')
    expect(istWhen('2026-09-30T10:00:00Z', NOW)).toBe('Wed 15:30')
    expect(istWhen(null, NOW)).toBe('')
  })

  it('writes how long ago, and never a time ahead of the clock', () => {
    expect(agoText('2026-10-01T05:29:30Z', NOW)).toBe('just now')
    expect(agoText('2026-10-01T05:31:00Z', NOW)).toBe('just now')
    expect(agoText('2026-10-01T05:26:00Z', NOW)).toBe('4 min ago')
    expect(agoText('2026-10-01T02:00:00Z', NOW)).toBe('3 h ago')
    expect(agoText('2026-09-30T05:00:00Z', NOW)).toBe('1 day ago')
    expect(agoText('2026-09-27T05:00:00Z', NOW)).toBe('4 days ago')
    expect(agoText(null, NOW)).toBe('')
  })

  it('flags Sentinel once its last round is more than ten minutes old, or when it never reported', () => {
    expect(SENTINEL_STALE_MINUTES).toBe(10)
    expect(sentinelState('2026-10-01T05:28:00Z', NOW)).toEqual({ text: 'last round 2 min ago', late: false })
    expect(sentinelState('2026-10-01T05:20:00Z', NOW).late).toBe(false)
    expect(sentinelState('2026-10-01T05:16:00Z', NOW)).toEqual({ text: 'last round 14 min ago; it may have stopped', late: true })
    expect(sentinelState(null, NOW)).toEqual({ text: 'no round reported yet', late: true })
  })

  it('names run and decision statuses in words', () => {
    expect(runStatus('Running')).toEqual({ label: 'Running', tone: 'live' })
    expect(runStatus('stopped')).toEqual({ label: 'Stopped', tone: 'warn' })
    expect(runStatus('Failed')).toEqual({ label: 'Failed', tone: 'neg' })
    expect(runStatus('Paused')).toEqual({ label: 'Paused', tone: 'neutral' })
    expect(decisionStatus('decided')).toMatchObject({ label: 'Decided', tone: 'pos' })
    expect(decisionStatus('default')).toMatchObject({ label: 'Default', tone: 'accent' })
    expect(decisionStatus('open')).toMatchObject({ label: 'Open', tone: 'warn' })
    expect(decisionStatus('parked')).toMatchObject({ label: 'Parked', tone: 'neutral' })
  })

  it('writes the date in full, and the recap and count lines', () => {
    expect(longDate('2026-10-01')).toBe('Thursday 1 October 2026')
    expect(longDate('2026-02-30')).toBe('2026-02-30')
    expect(longDate('today')).toBe('today')
    expect(recapText(0)).toBe('')
    expect(recapText(1)).toBe('1 recap run today (a test, not counted)')
    expect(recapText(3)).toBe('3 recap runs today (tests, not counted)')
    expect(plural(1, 'call')).toBe('1 call')
    expect(plural(5, 'call')).toBe('5 calls')
    expect(plural(2, 'open leg')).toBe('2 open legs')
  })
})

describe('the overview', () => {
  const run = (net: number | null, status = 'Running'): TodayRun => ({
    runId: 1,
    userName: 'admin',
    strategy: 'X',
    underlying: 'NIFTY',
    status,
    net,
    realizedNet: net,
    unrealized: 0,
    charges: 0,
    trades: 1,
    startedUtc: null,
    stoppedUtc: null,
    stopReason: null,
  })

  it('opens on the overview, and on a tab only when the address names one it has', () => {
    expect(todayTab(null)).toBe('overview')
    expect(todayTab('trading')).toBe('trading')
    expect(todayTab('decisions')).toBe('decisions')
    expect(todayTab('nonsense')).toBe('overview')
  })

  it('adds the known figures only: an unknown is never ₹0, and none known is unknown', () => {
    expect(sumKnown([100, -40.5])).toEqual({ sum: 59.5, partial: false })
    expect(sumKnown([100, null])).toEqual({ sum: 100, partial: true })
    expect(sumKnown([null, null])).toEqual({ sum: null, partial: false })
    expect(sumKnown([])).toEqual({ sum: null, partial: false })
  })

  it("totals the accounts' day and counts the failed runs among the stopped", () => {
    const t: TodayTrading = {
      accounts: [
        { userName: 'admin', net: -8765, gross: -3844, realizedNet: -8765, unrealized: 0, charges: 4921, runsLive: 7, runsStopped: 3, openLegs: 8 },
        { userName: 'coderforchange', net: 5092, gross: 8217, realizedNet: 5092, unrealized: 0, charges: 3125, runsLive: 7, runsStopped: 3, openLegs: 5 },
      ],
      runs: [run(-10, 'Failed'), run(5, 'Stopped'), run(1), run(null, 'failed')],
      recapsToday: 0,
    }
    expect(dayTotals(t)).toEqual({
      net: -3673,
      gross: 4373,
      realizedNet: -3673,
      unrealized: 0,
      charges: 8046,
      partial: false,
      accounts: 2,
      live: 14,
      stopped: 6,
      failed: 2,
      openLegs: 13,
    })
    const oneUnknown = dayTotals({ ...t, accounts: [t.accounts[0], { ...t.accounts[1], net: null }] })
    expect(oneUnknown.net).toBe(-8765)
    expect(oneUnknown.partial).toBe(true)
    expect(dayTotals({ accounts: [], runs: [], recapsToday: 0 }).net).toBeNull()
  })

  it('keeps realized net distinct from open losses and does not add unrealized twice', () => {
    const trading = readToday({ ...body, trading: {
      accounts: [
        { userName: 'admin', gross: 0, charges: 30, realizedNet: -30, unrealized: -10000, net: -10030 },
        { userName: 'trader', gross: 500, charges: 20, realizedNet: 480, unrealized: 100, net: 580 },
      ],
      runs: [{ runId: 1, net: 580, realizedNet: 480, unrealized: 100, charges: 20 },
             { runId: 2, net: -10030, realizedNet: -30, unrealized: -10000, charges: 30 }],
    } }).trading!
    expect(trading.runs.map(r => r.runId)).toEqual([2, 1])
    expect(trading.runs[0]).toMatchObject({ net: -10030, realizedNet: -30, unrealized: -10000 })
    expect(dayTotals(trading)).toMatchObject({ net: -9450, realizedNet: 450, unrealized: -9900, gross: 500, charges: 50 })
  })

  it('leaves missing P&L breakdowns unknown instead of silently assuming zero open exposure', () => {
    const trading = readToday({ ...body, trading: { accounts: [{ userName: 'admin', net: -30 }], runs: [] } }).trading!
    expect(dayTotals(trading)).toMatchObject({ net: -30, realizedNet: null, unrealized: null })
  })

  it('counts what needs a look by level, most serious first, and takes the strongest tone', () => {
    const item = (level: string): AttentionItem => ({ level, kind: 'system', title: level, detail: null, link: null, atUtc: null })
    const items = [item('info'), item('medium'), item('high'), item('medium'), item('critical')]
    expect(attentionCounts(items)).toEqual([
      { label: 'Critical', tone: 'neg', n: 1 },
      { label: 'High', tone: 'neg', n: 1 },
      { label: 'Medium', tone: 'warn', n: 2 },
      { label: 'Info', tone: 'neutral', n: 1 },
    ])
    expect(attentionTone(items)).toBe('neg')
    expect(attentionTone([item('medium'), item('info')])).toBe('warn')
    expect(attentionTone([item('info')])).toBe('neutral')
    expect(attentionTone([])).toBe('neutral')
  })

  it("names an agent on the overview only for a failed call or a bad report, and totals the agents' day", () => {
    const agent = (on: boolean | null, calls: number, failed: number, invalid = 0, bad = 0): TodayAgent => ({
      key: 'k',
      name: 'K',
      on,
      callsToday: calls,
      failedCallsToday: failed,
      reportsToday: { ok: 1, invalid, failed: bad },
      lastActivityUtc: null,
      highlights: [],
    })
    expect(agentTrouble(agent(true, 10, 0))).toBe(false)
    expect(agentTrouble(agent(true, 10, 1))).toBe(true)
    expect(agentTrouble(agent(true, 10, 0, 1))).toBe(true)
    expect(agentTrouble(agent(true, 10, 0, 0, 1))).toBe(true)
    expect(agentTotals([agent(true, 10, 1, 2), agent(false, 0, 0), agent(null, 4, 0, 0, 1)])).toEqual({
      built: 3,
      on: 1,
      calls: 14,
      failedCalls: 1,
      badReports: 3,
    })
  })
})

describe('splitCarried', () => {
  const run = (runId: number, startedUtc: string | null, net: number | null, realizedNet: number, unrealized: number, charges: number): TodayRun => ({
    runId,
    userName: 'admin',
    strategy: 'X',
    underlying: 'NIFTY',
    status: 'Running',
    net,
    realizedNet,
    unrealized,
    charges,
    trades: 0,
    startedUtc,
    stoppedUtc: null,
    stopReason: null,
  })

  it('keeps a book carried from an earlier day out of today', () => {
    // 22 Dec: a Manual book open since 30 Oct, and two runs started this morning.
    const runs = [
      run(1, '2026-10-30T04:00:00Z', -87_947, -87_947, 0, 137),
      run(2, '2026-12-22T03:50:00Z', 34_500, 0, 34_600, 100),
      run(3, '2026-12-22T03:51:00Z', 34_506, 0, 34_600, 94),
    ]
    const { today, carried } = splitCarried(runs, '2026-12-22')
    expect(today).toMatchObject({ runs: 2, net: 69_006, realizedNet: 0, unrealized: 69_200, charges: 194, partial: false, since: '2026-12-22' })
    expect(carried).toMatchObject({ runs: 1, net: -87_947, since: '2026-10-30' })
  })

  it('reads the start in IST: 21 Dec 23:00 UTC is 22 Dec', () => {
    const { today, carried } = splitCarried([run(1, '2026-12-21T23:00:00Z', 10, 0, 10, 0)], '2026-12-22')
    expect(today.runs).toBe(1)
    expect(carried.runs).toBe(0)
  })

  it('counts a run with no start time as today, and flags a net not known', () => {
    const { today, carried } = splitCarried([run(1, null, null, 0, 0, 0), run(2, '2026-12-22T04:00:00Z', 50, 50, 0, 0)], '2026-12-22')
    expect(today).toMatchObject({ runs: 2, net: 50, partial: true })
    expect(carried).toMatchObject({ runs: 0, net: null, since: null })
  })
})
