import { describe, expect, it } from 'vitest'
import { ApiError } from './api'
import {
  ALL_TRADES,
  LAB_REFERENCE,
  assumptionText,
  balanced,
  barsToLine,
  breakdownColumns,
  chartSeconds,
  checkForm,
  checkPeriod,
  clampPeriod,
  defaultSpec,
  equityPoints,
  filterTrades,
  formToSpec,
  formatPoints,
  formatRate,
  insertAt,
  issuesAt,
  issuesFromFailure,
  isLabRunActive,
  lastDays,
  levelPane,
  monthLabel,
  normalizePath,
  normalizeSpec,
  pageOf,
  parseNumber,
  readLabErrors,
  runnableRange,
  searchReference,
  snapTime,
  specToForm,
  tradeChoices,
  tradesPerDay,
  winRateReading,
  wordsList,
  type LabSpec,
  type LabTradeRow,
} from './lab'

/** The spec in docs/modules/strategy_lab.md, section 2. */
function sparkSpec(): LabSpec {
  return {
    version: 1,
    name: 'Spark three-candle',
    underlying: 'NIFTY',
    timeframe: 5,
    session: { first_candle: '09:20', last_entry: '15:10', square_off: '15:15' },
    day_filter: [],
    setup: {
      long: ['c0.high > c1.high', 'c0.low > c1.low'],
      short: ['c0.low < c1.low', 'c0.high < c1.high'],
    },
    entry: { when: 'next_open' },
    trade: { long: 'CE', short: 'PE', strike: { round_to: 100, itm_steps: 0 }, lots: 2 },
    exit: {
      target: { premium_points: 20 },
      stop: { index_level: { long: 'c0.low', short: 'c0.high' } },
      trail: null,
      exit_when: null,
      max_minutes: null,
    },
    limits: { one_at_a_time: true, max_trades_per_day: null, max_losses_per_day: null, day_loss: null, day_profit: null },
    capital: 30000,
    costs: { charges: true, slippage_percent: 0 },
  }
}

/** A spec that uses every branch the form has. */
function busySpec(): LabSpec {
  return {
    ...sparkSpec(),
    name: 'ORB with a trail',
    underlying: 'BANKNIFTY',
    timeframe: 15,
    day_filter: ['prev_day.range <= 0.8 * adr(10)'],
    entry: { when: 'break', level: { long: 'orb(15).high', short: 'orb(15).low' }, valid_for: 'day' },
    trade: { long: 'CE', short: 'PE', strike: { itm_steps: -1 }, lots: 3 },
    exit: {
      target: { premium_percent: 40 },
      stop: { premium_points: 15 },
      trail: { index_expr: { long: '1.5 * atr(14)', short: '1.5 * atr(14)' } },
      exit_when: { long: ['cross_below(ema(9), ema(21))'], short: [] },
      max_minutes: 45,
    },
    limits: { one_at_a_time: false, max_trades_per_day: 3, max_losses_per_day: 2, day_loss: 5000, day_profit: 8000 },
    capital: 200000,
    costs: { charges: false, slippage_percent: 0.5 },
  }
}

describe('the spec', () => {
  it('starts from the defaults the design names', () => {
    const spec = defaultSpec()
    expect(spec.timeframe).toBe(5)
    expect(spec.session).toEqual({ first_candle: '09:15', last_entry: '15:10', square_off: '15:15' })
    expect(spec.entry).toEqual({ when: 'next_open' })
    expect(spec.trade).toEqual({ long: 'CE', short: 'PE', strike: { itm_steps: 0 }, lots: 1 })
    expect(spec.exit).toEqual({ target: null, stop: null, trail: null, exit_when: null, max_minutes: null })
    expect(spec.limits.one_at_a_time).toBe(true)
    expect(spec.capital).toBe(30000)
    expect(spec.costs).toEqual({ charges: true, slippage_percent: 0 })
  })

  it('reads a whole spec back as it was sent', () => {
    expect(normalizeSpec(sparkSpec())).toEqual(sparkSpec())
    expect(normalizeSpec(busySpec())).toEqual(busySpec())
  })

  it('fills what a half-read spec left out, and drops what is of the wrong kind', () => {
    const spec = normalizeSpec({
      name: 'Half',
      underlying: 'FINNIFTY',
      timeframe: 7,
      session: { first_candle: '9:20', last_entry: '15:00' },
      setup: { long: 'c0.green' },
      trade: { long: 'XX', lots: '2' },
      exit: { target: { premium_points: 'twenty' }, stop: { index_points: 30 } },
      capital: null,
    })
    expect(spec.underlying).toBe('NIFTY')
    expect(spec.timeframe).toBe(5)
    expect(spec.session).toEqual({ first_candle: '09:15', last_entry: '15:00', square_off: '15:15' })
    expect(spec.setup).toEqual({ long: ['c0.green'], short: [] })
    expect(spec.trade).toEqual({ long: 'CE', short: 'PE', strike: { itm_steps: 0 }, lots: 1 })
    expect(spec.exit.target).toBeNull()
    expect(spec.exit.stop).toEqual({ index_points: 30 })
    expect(spec.capital).toBe(30000)
    expect(normalizeSpec(null)).toEqual(defaultSpec())
  })
})

describe('the spec as a form', () => {
  it('goes to the form and back unchanged', () => {
    expect(formToSpec(specToForm(sparkSpec()))).toEqual(sparkSpec())
    expect(formToSpec(specToForm(busySpec()))).toEqual(busySpec())
  })

  it('shows each exit as a kind and a value', () => {
    const form = specToForm(sparkSpec())
    expect(form.targetKind).toBe('premium_points')
    expect(form.targetValue).toBe('20')
    expect(form.stopKind).toBe('index_level')
    expect([form.stopLong, form.stopShort]).toEqual(['c0.low', 'c0.high'])
    expect(form.trailKind).toBe('none')
    expect(form.roundTo).toBe('100')

    const busy = specToForm(busySpec())
    expect(busy.roundTo).toBe('')
    expect(busy.entryValidFor).toBe('day')
    expect(busy.trailKind).toBe('index_expr')
    expect(busy.stopKind).toBe('premium_points')
  })

  it('drops blank rows, and a side of "exit when" with nothing in it', () => {
    const form = {
      ...specToForm(sparkSpec()),
      setupLong: ['  c0.green ', '', '   '],
      dayFilter: [''],
      exitWhenLong: [' '],
      exitWhenShort: [],
    }
    const spec = formToSpec(form)
    expect(spec.setup.long).toEqual(['c0.green'])
    expect(spec.day_filter).toEqual([])
    expect(spec.exit.exit_when).toBeNull()
  })

  it('reads numbers as typed and leaves out what is not one', () => {
    const form = { ...specToForm(sparkSpec()), capital: '₹2,00,000', lots: 'two', targetKind: 'index_points' as const, targetValue: '' }
    const spec = formToSpec(form)
    expect(spec.capital).toBe(200000)
    expect(spec.trade.lots).toBe(1)
    expect(spec.exit.target).toBeNull()
  })

  it('a break entry reads "day" or a number of candles', () => {
    const form = { ...specToForm(sparkSpec()), entryWhen: 'break' as const, entryLevelLong: 'c0.high', entryLevelShort: 'c0.low', entryValidFor: '3' }
    expect(formToSpec(form).entry).toEqual({ when: 'break', level: { long: 'c0.high', short: 'c0.low' }, valid_for: 3 })
    expect(formToSpec({ ...form, entryValidFor: 'Day' }).entry.valid_for).toBe('day')
  })
})

describe('parseNumber', () => {
  it('reads rupees and commas, says blank is not set and garbage is not a number', () => {
    expect(parseNumber(' 20 ')).toBe(20)
    expect(parseNumber('₹30,000')).toBe(30000)
    expect(parseNumber('-1')).toBe(-1)
    expect(parseNumber('.5')).toBe(0.5)
    expect(parseNumber('')).toBeNull()
    expect(parseNumber('  ')).toBeNull()
    expect(parseNumber('2 lots')).toBeNaN()
    expect(parseNumber('1e3')).toBeNaN()
  })
})

describe('the sanity check', () => {
  const fields = (form: ReturnType<typeof specToForm>) => checkForm(form).map((i) => i.field)

  it('passes the design example', () => {
    expect(checkForm(specToForm(sparkSpec()))).toEqual([])
    expect(checkForm(specToForm(busySpec()))).toEqual([])
  })

  it('asks for a name and at least one setup condition', () => {
    const issues = checkForm(specToForm(defaultSpec()))
    expect(issues.map((i) => i.field)).toEqual(['name', 'setup'])
    expect(issues[0].blocksSave).toBe(true)
    expect(issues[1].blocksSave).toBe(false)
  })

  it('wants lots, capital and limits as numbers above zero', () => {
    const base = specToForm(sparkSpec())
    expect(fields({ ...base, lots: '0' })).toEqual(['trade.lots'])
    expect(fields({ ...base, lots: '1.5' })).toEqual(['trade.lots'])
    expect(fields({ ...base, lots: '' })).toEqual(['trade.lots'])
    expect(fields({ ...base, capital: '-5' })).toEqual(['capital'])
    expect(fields({ ...base, dayLoss: 'lots' })).toEqual(['limits.day_loss'])
    expect(fields({ ...base, maxTradesPerDay: '0' })).toEqual(['limits.max_trades_per_day'])
    expect(fields({ ...base, slippagePercent: '-1' })).toEqual(['costs.slippage_percent'])
    expect(fields({ ...base, itmSteps: '-2' })).toEqual([])
    expect(checkForm({ ...base, lots: 'x' })[0].blocksSave).toBe(true)
  })

  it('keeps the times inside the session and in order', () => {
    const base = specToForm(sparkSpec())
    expect(fields({ ...base, firstCandle: '9:20' })).toEqual(['session.first_candle'])
    expect(fields({ ...base, firstCandle: '09:00' })).toEqual(['session.first_candle'])
    expect(fields({ ...base, lastEntry: '09:20' })).toEqual(['session.last_entry'])
    expect(fields({ ...base, squareOff: '15:00' })).toEqual(['session.square_off'])
  })

  it('wants an exit value once a kind is picked, and levels for each side that trades', () => {
    const base = specToForm(sparkSpec())
    expect(fields({ ...base, targetValue: '' })).toEqual(['exit.target'])
    expect(fields({ ...base, stopShort: '' })).toEqual(['exit.stop.index_level.short'])
    // A side with no setup never trades, so its level may be blank.
    expect(fields({ ...base, setupShort: [], stopShort: '' })).toEqual([])
    expect(fields({ ...base, stopKind: 'premium_percent', stopValue: '120' })).toEqual(['exit.stop'])
    expect(fields({ ...base, trailKind: 'index_points', trailValue: '' })).toEqual(['exit.trail'])
    expect(fields({ ...base, entryWhen: 'break', entryLevelLong: 'c0.high', entryLevelShort: '', entryValidFor: '0' })).toEqual([
      'entry.level.short',
      'entry.valid_for',
    ])
  })

  it('names a condition whose brackets are not closed, by its row', () => {
    const base = specToForm(sparkSpec())
    expect(fields({ ...base, setupLong: ['c0.green', 'ema(20 > c0.close'] })).toEqual(['setup.long[1]'])
    expect(balanced('window("09:20", "09:30").high')).toBe(true)
    expect(balanced('min(a, b))')).toBe(false)
    expect(balanced('window("09:20)')).toBe(false)
  })

  it('finds the issues at a field and under it', () => {
    const issues = [
      { field: 'exit.stop.index_level.long', message: 'a' },
      { field: 'exit.stop', message: 'b' },
      { field: 'exit.stopper', message: 'c' },
      { field: 'setup.long[1]', message: 'd' },
      { field: null, message: 'e' },
    ]
    expect(issuesAt(issues, 'exit.stop').map((i) => i.message)).toEqual(['a', 'b'])
    expect(issuesAt(issues, 'exit.stop', true).map((i) => i.message)).toEqual(['b'])
    expect(issuesAt(issues, 'setup.long').map((i) => i.message)).toEqual(['d'])
  })
})

describe("the server's errors", () => {
  it('normalises the ways a field path can be written', () => {
    expect(normalizePath('setup.long[0]')).toBe('setup.long[0]')
    expect(normalizePath('setup.long.0')).toBe('setup.long[0]')
    expect(normalizePath('spec.exit.stop')).toBe('exit.stop')
    expect(normalizePath(['exit', 'exit_when', 'long', 2])).toBe('exit.exit_when.long[2]')
    expect(normalizePath('Note')).toBeNull()
    expect(normalizePath(undefined)).toBeNull()
  })

  it('reads a field from a sentence, an object, or an ASP.NET answer', () => {
    expect(readLabErrors(["setup.long[0]: unknown name 'emaa'", 'The period has no option data'])).toEqual([
      { field: 'setup.long[0]', message: "unknown name 'emaa'" },
      { field: null, message: 'The period has no option data' },
    ])
    expect(readLabErrors([{ loc: ['trade', 'lots'], msg: 'must be at least 1' }])).toEqual([{ field: 'trade.lots', message: 'must be at least 1' }])
    expect(readLabErrors({ 'exit.target': ['too small'] })).toEqual([{ field: 'exit.target', message: 'too small' }])
    expect(readLabErrors('Time: 09:30 is not a field')).toEqual([{ field: null, message: 'Time: 09:30 is not a field' }])
    expect(readLabErrors(null)).toEqual([])
  })

  it("reads a failed call's body for errors, else its message", () => {
    const withErrors = new ApiError(400, 'Bad request', { errors: ['capital: must be more than 0'] })
    expect(issuesFromFailure(withErrors)).toEqual([{ field: 'capital', message: 'must be more than 0' }])
    expect(issuesFromFailure(new ApiError(502, 'The parser timed out'))).toEqual([{ field: null, message: 'The parser timed out' }])
  })

  it('reads words and assumptions in either shape', () => {
    expect(wordsList(['Buys a CE', '', 'Stops at c0.low'])).toEqual(['Buys a CE', 'Stops at c0.low'])
    expect(wordsList('Buys a CE\n\nStops at c0.low')).toEqual(['Buys a CE', 'Stops at c0.low'])
    expect(wordsList(undefined)).toEqual([])
    expect(assumptionText('Lots were not given; 1 lot assumed')).toBe('Lots were not given; 1 lot assumed')
    expect(assumptionText({ field: 'trade.strike.round_to', text: 'nearest 100 read as round to 100' })).toBe(
      'trade.strike.round_to: nearest 100 read as round to 100',
    )
    expect(assumptionText({ field: 'capital', assumed: 30000 })).toBe('capital was taken as 30000')
  })
})

describe('the period', () => {
  const coverage = { underlying: 'NIFTY', indexFrom: '2019-01-01', indexTo: '2026-12-04', optionsFrom: '2021-06-01', optionsTo: '2026-12-03', sessions: 1300 }

  it('runs only where the index and the options both have minutes', () => {
    expect(runnableRange(coverage)).toEqual({ from: '2021-06-01', to: '2026-12-03' })
    expect(runnableRange({ ...coverage, optionsFrom: null })).toBeNull()
    expect(runnableRange({ ...coverage, optionsFrom: '2027-01-01', optionsTo: '2027-02-01' })).toBeNull()
    expect(runnableRange(undefined)).toBeNull()
  })

  it('offers the last stretch, and clamps a period into the range', () => {
    const range = { from: '2026-06-01', to: '2026-12-03' }
    expect(lastDays(range, 30)).toEqual({ from: '2026-11-04', to: '2026-12-03' })
    expect(lastDays(range, 365)).toEqual(range)
    expect(clampPeriod({ from: '2025-01-01', to: '2026-09-01' }, range)).toEqual({ from: '2026-06-01', to: '2026-09-01' })
    expect(clampPeriod({}, range)).toEqual(range)
  })

  it('says what is wrong with a period', () => {
    const range = { from: '2026-06-01', to: '2026-12-03' }
    expect(checkPeriod('2026-07-01', '2026-08-01', range)).toEqual([])
    expect(checkPeriod('2026-08-01', '2026-07-01', range)[0].message).toMatch(/after/)
    expect(checkPeriod('2026-05-01', '2026-08-01', range)[0].message).toMatch(/inside/)
    expect(checkPeriod('', '2026-08-01', range)[0].message).toMatch(/both/)
    expect(checkPeriod('2026-07-01', '2026-08-01', null)[0].field).toBe('period')
  })
})

describe('reading a result', () => {
  it('formats rates and points', () => {
    expect(formatRate(36.666)).toBe('36.7%')
    expect(formatRate(null)).toBe('—')
    expect(formatPoints(20)).toBe('+20.0')
    expect(formatPoints(-12.5)).toBe('−12.5')
    expect(formatPoints(0)).toBe('0.0')
  })

  it('counts trades per session', () => {
    expect(tradesPerDay(4120, 241)).toBeCloseTo(17.1, 1)
    expect(tradesPerDay(10, 0)).toBeNull()
  })

  it('reads the win rate against break-even', () => {
    expect(winRateReading({ win_rate: 36.7, break_even_win_rate: 37.5 })).toEqual({
      tone: 'neg',
      words: '0.8% short of the 37.5% it needs to break even',
    })
    expect(winRateReading({ win_rate: 52, break_even_win_rate: 40 }).tone).toBe('pos')
  })

  it('keeps one equity point a day, oldest first', () => {
    expect(
      equityPoints([
        ['2025-12-05', 300, 200],
        ['2025-12-04', 100, 50],
        ['2025-12-05', 400, 280],
        ['bad' as unknown as string, Number.NaN, 0],
      ]),
    ).toEqual([
      { day: '2025-12-04', total: 100, afterCharges: 50 },
      { day: '2025-12-05', total: 400, afterCharges: 280 },
    ])
    expect(equityPoints(null)).toEqual([])
  })

  it('labels months and finds the columns a breakdown has', () => {
    expect(monthLabel('2026-01')).toBe('Jan 2026')
    expect(monthLabel('2026')).toBe('2026')
    const cols = breakdownColumns([
      { key: 'Target', trades: 10, win_rate: 100, net: 26000, avg_points: 20, charges: 780 },
      { key: 'Stop', trades: 12, win_rate: 0, net: -30000, avg_points: -25, charges: 936 },
    ])
    expect(cols.map((c) => [c.key, c.kind])).toEqual([
      ['trades', 'number'],
      ['win_rate', 'rate'],
      ['net', 'money'],
      ['charges', 'money'],
      ['avg_points', 'money'],
    ])
    expect(cols[4].label).toBe('Avg points')
  })
})

describe('the trades', () => {
  const trade = (n: number, day: string, side: string, result: string): LabTradeRow => ({
    n, day, side, strike: 26000, entry_time: '09:30', entry: 130, entry_from: 'open', spot: 25994, stop: 25973,
    exit_time: '10:07', exit: 150, result, points: 20, pnl: 2600, charges: 78,
  })
  const trades = [
    trade(1, '2025-12-04', 'CE', 'Target'),
    trade(2, '2025-12-04', 'PE', 'Stop'),
    trade(3, '2026-01-02', 'CE', 'Stop'),
    trade(4, '2026-01-05', 'PE', 'Square off'),
  ]

  it('filters by side, result and month', () => {
    expect(filterTrades(trades, ALL_TRADES)).toHaveLength(4)
    expect(filterTrades(trades, { side: 'CE', result: '', month: '' }).map((t) => t.n)).toEqual([1, 3])
    expect(filterTrades(trades, { side: '', result: 'Stop', month: '2026-01' }).map((t) => t.n)).toEqual([3])
  })

  it('offers each side, result and month once', () => {
    expect(tradeChoices(trades)).toEqual({
      sides: ['CE', 'PE'],
      results: ['Square off', 'Stop', 'Target'],
      months: ['2025-12', '2026-01'],
    })
  })

  it('pages a list and clamps the page', () => {
    const list = Array.from({ length: 120 }, (_, i) => i)
    expect(pageOf(list, 1)).toMatchObject({ page: 1, pages: 3 })
    expect(pageOf(list, 3).rows).toEqual(list.slice(100))
    expect(pageOf(list, 9).page).toBe(3)
    expect(pageOf(list, 0).page).toBe(1)
    expect(pageOf([], 1)).toEqual({ rows: [], page: 1, pages: 1 })
  })
})

describe('the trade chart', () => {
  const day = '2025-12-04'
  const at0930 = Date.UTC(2025, 11, 4, 9, 30) / 1000

  it('reads every time as the IST wall clock', () => {
    expect(chartSeconds('09:30', day)).toBe(at0930)
    expect(chartSeconds('2025-12-04T09:30:00', day)).toBe(at0930)
    expect(chartSeconds('2025-12-04 09:30', day)).toBe(at0930)
    expect(chartSeconds('2025-12-04T04:00:00Z', day)).toBe(at0930)
    expect(chartSeconds('2025-12-04T09:30:00+05:30', day)).toBe(at0930)
    expect(chartSeconds(at0930 - 19_800, day)).toBe(at0930)
    expect(chartSeconds((at0930 - 19_800) * 1000, day)).toBe(at0930)
    expect(chartSeconds('soon', day)).toBeNull()
    expect(chartSeconds(null, day)).toBeNull()
  })

  it('turns bars into a close line, sorted, one point a minute', () => {
    const line = barsToLine(
      [
        ['09:31', 1, 2, 0, 11],
        ['09:30', 1, 2, 0, 10],
        ['09:31', 1, 2, 0, 12],
        ['bad', 1, 2, 0, 1],
        [1, 2],
      ],
      day,
    )
    expect(line).toEqual([
      { time: at0930, value: 10 },
      { time: at0930 + 60, value: 12 },
    ])
    expect(barsToLine(undefined, day)).toEqual([])
  })

  it('snaps a mark to the nearest point and puts a level on the line it belongs to', () => {
    expect(snapTime([60, 120, 180], 130)).toBe(120)
    expect(snapTime([], 130)).toBeNull()
    const option = [{ time: 1, value: 120 }, { time: 2, value: 135 }, { time: 3, value: 150 }]
    const index = [{ time: 1, value: 25990 }, { time: 2, value: 26010 }, { time: 3, value: 26030 }]
    expect(levelPane(150.35, option, index)).toBe('option')
    expect(levelPane(25973.35, option, index)).toBe('index')
    expect(levelPane(25973.35, [], index)).toBe('index')
    expect(levelPane(0, option, index)).toBeNull()
    expect(levelPane(10, [], [])).toBeNull()
  })
})

describe('the expression boxes', () => {
  it('inserts with a space where words would run together', () => {
    expect(insertAt('c0.close >', 10, 10, 'ema(20)')).toEqual({ value: 'c0.close > ema(20)', caret: 18 })
    expect(insertAt('', 0, 0, 'rsi(14)')).toEqual({ value: 'rsi(14)', caret: 7 })
    expect(insertAt('max(, 5)', 4, 4, 'c0.high')).toEqual({ value: 'max(c0.high, 5)', caret: 11 })
    expect(insertAt('a > b', 4, 5, 'ema(9)')).toEqual({ value: 'a > ema(9)', caret: 10 })
    expect(insertAt('x', 9, 9, 'y')).toEqual({ value: 'x y', caret: 3 })
  })

  it('searches the reference by every word typed', () => {
    expect(searchReference('')).toHaveLength(LAB_REFERENCE.length)
    expect(searchReference('bollinger').map((r) => r.write)).toEqual(['bb_upper(20, 2)', 'bb_mid(20, 2)', 'bb_lower(20, 2)'])
    expect(searchReference('opening range').some((r) => r.write === 'orb(15).high')).toBe(true)
    expect(searchReference('nothing like this')).toEqual([])
  })
})

describe('run status', () => {
  it('is live while it waits or runs', () => {
    expect(isLabRunActive('Pending')).toBe(true)
    expect(isLabRunActive('Running')).toBe(true)
    expect(isLabRunActive('Completed')).toBe(false)
    expect(isLabRunActive(undefined)).toBe(false)
  })
})
