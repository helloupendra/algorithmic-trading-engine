import { describe, expect, it } from 'vitest'
import {
  bandCaption,
  bandDayFor,
  bandLabel,
  bandLines,
  bandUnderlyingOf,
  bannerDay,
  columnAt,
  gapBanner,
  gapWindowText,
  heatCell,
  heatOpacity,
  heatScaleMax,
  istHm,
  minuteMovers,
  settingsFromForm,
  sideDisagreement,
  smileRows,
  strikeStep,
  termRows,
  utcMs,
} from './chainMetrics'
import type { ChainAlertSettings, ChainGaps, ChainHeatmapColumn, ChainSmileStrike, ChainTermPoint, StraddleBand } from './chainMetrics'

// 7 Dec 2026: 09:15 IST is 03:45 UTC.
const at = (istHmText: string) => {
  const [h, m] = istHmText.split(':').map(Number)
  const minutes = h * 60 + m - 330
  return `2026-12-07T${String(Math.floor(minutes / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}:00Z`
}

const gaps = (over: Partial<ChainGaps> = {}): ChainGaps => ({
  underlying: 'NIFTY',
  date: '2026-12-07',
  expiryDate: '2026-12-08',
  serverUtc: at('16:00'),
  isTradingDay: true,
  marketOpen: false,
  sessionOpenUtc: at('09:15'),
  sessionCloseUtc: at('15:45'),
  captures: 356,
  expectedMinutes: 390,
  recordedMinutes: 356,
  missingMinutes: 34,
  typicalStrikes: 516,
  lastCaptureUtc: at('15:44'),
  stalledSinceUtc: null,
  stalled: false,
  windows: [{ kind: 'missing', fromUtc: at('10:42'), toUtc: at('11:15'), minutes: 34, strikes: null }],
  historyMinutes: 34,
  historyWindows: [{ kind: 'history', fromUtc: at('10:42'), toUtc: at('11:15'), minutes: 34, strikes: null }],
  ...over,
})

describe('instants from the API', () => {
  it('reads a stamp without a zone as UTC, not as the browser’s local time', () => {
    expect(utcMs('2026-12-07T05:12:00')).toBe(Date.parse('2026-12-07T05:12:00Z'))
    expect(utcMs('2026-12-07T05:12:00Z')).toBe(Date.parse('2026-12-07T05:12:00Z'))
    expect(utcMs('2026-12-07T10:42:00+05:30')).toBe(Date.parse('2026-12-07T05:12:00Z'))
    expect(istHm('2026-12-07T05:12:00')).toBe('10:42')
    expect(Number.isNaN(utcMs(null))).toBe(true)
  })
})

describe('the gap banner', () => {
  it('words a missing stretch with both minutes and its length', () => {
    expect(gapWindowText({ kind: 'missing', fromUtc: at('10:42'), toUtc: at('11:15'), minutes: 34, strikes: null })).toBe(
      '10:42–11:15 IST · 34 min missing',
    )
    expect(gapWindowText({ kind: 'missing', fromUtc: at('10:42'), toUtc: at('10:42'), minutes: 1, strikes: null })).toBe(
      '10:42 IST · 1 min missing',
    )
  })

  it('words a thin stretch with the strikes it carried against the usual', () => {
    expect(gapWindowText({ kind: 'thin', fromUtc: at('12:30'), toUtc: at('12:32'), minutes: 3, strikes: 120 }, 516)).toBe(
      '12:30–12:32 IST · 3 min thin (120 of usually 516 strikes)',
    )
  })

  it('says nothing about a complete day, a holiday or a day not begun', () => {
    expect(gapBanner(gaps({ windows: [], missingMinutes: 0, historyWindows: [] }))).toBeNull()
    expect(gapBanner(gaps({ isTradingDay: false }))).toBeNull()
    expect(gapBanner(gaps({ expectedMinutes: 0, windows: [] }))).toBeNull()
    expect(gapBanner(undefined)).toBeNull()
  })

  it('lists the missing windows and the minutes the option history fills', () => {
    const banner = gapBanner(gaps())!
    expect(banner.headline).toBe('NIFTY chain on Mon 7 Dec: 34 of 390 minutes missing.')
    expect(banner.windows).toEqual(['10:42–11:15 IST · 34 min missing'])
    expect(banner.history).toEqual(['10:42–11:15 IST (34 min)'])
    expect(banner.tone).toBe('warn')
  })

  it('says a day with no capture at all was not recorded, rather than one window from open to close', () => {
    const banner = gapBanner(
      gaps({
        date: '2026-11-23',
        captures: 0,
        recordedMinutes: 0,
        missingMinutes: 390,
        windows: [{ kind: 'missing', fromUtc: at('09:15'), toUtc: at('15:44'), minutes: 390, strikes: null }],
        historyWindows: [],
      }),
    )!
    expect(banner.headline).toBe('No NIFTY chain was recorded on Mon 23 Nov.')
    expect(banner.windows).toEqual([])
  })

  it('names a stalled recorder while the market is open', () => {
    const banner = gapBanner(
      gaps({
        marketOpen: true,
        missingMinutes: 8,
        stalled: true,
        stalledSinceUtc: at('14:02'),
        windows: [{ kind: 'stalled', fromUtc: at('14:03'), toUtc: at('14:10'), minutes: 8, strikes: null }],
        historyWindows: [],
      }),
    )!
    expect(banner.tone).toBe('stalled')
    expect(banner.headline).toContain('the recorder has written nothing since 14:02 IST')
    expect(banner.windows[0]).toBe('14:03 IST on · 8 min with no capture, still quiet')
  })

  it('reads the day the URL names, else the newest session, else today', () => {
    const now = Date.parse('2026-12-07T06:00:00Z')
    expect(bannerDay('2026-11-23', '2026-12-07', now)).toBe('2026-11-23')
    expect(bannerDay(null, '2026-12-04', now)).toBe('2026-12-04')
    expect(bannerDay(null, null, now)).toBe('2026-12-07')
  })
})

const strike = (k: number, iv: number | null, call: number | null, put: number | null, ours?: [number, number]): ChainSmileStrike => ({
  strike: k,
  iv,
  callIv: ours?.[0] ?? null,
  putIv: ours?.[1] ?? null,
  callVendorIv: call,
  putVendorIv: put,
  callPrice: null,
  putPrice: null,
  callDelta: null,
  putDelta: null,
  gamma: null,
  vega: null,
  theta: null,
  callOi: null,
  putOi: null,
})

describe('the smile', () => {
  // 7 Dec 2026 12:59, NIFTY for 8 Dec: ours agree across the sides, Dhan's do not.
  const smile = [
    strike(25_850, 16.27, 15.9, 15.1, [16.255, 16.292]),
    strike(25_700, 16.86, 16.2, 15.6, [16.866, 16.857]),
    strike(25_800, 16.38, 15.28, 14.41, [16.378, 16.387]),
    strike(25_750, 16.56, 15.8, 15.2, [16.568, 16.555]),
    strike(26_500, null, null, null),
  ]

  it('keeps the strikes with any IV, ascending', () => {
    const rows = smileRows(smile)
    expect(rows.map((r) => r.strike)).toEqual([25_700, 25_750, 25_800, 25_850])
    expect(rows[2]).toEqual({ strike: 25_800, ours: 16.38, vendorCall: 15.28, vendorPut: 14.41 })
  })

  it('measures how far the call and put disagree around the money, ours against the vendor’s', () => {
    const gap = sideDisagreement(smile, 25_800)
    expect(gap.vendor).toBeCloseTo(0.87, 6)
    expect(gap.ours).toBeCloseTo(0.037, 6)
    expect(sideDisagreement(smile, null)).toEqual({ vendor: null, ours: null })
  })

  it('orders the term structure by days to expiry and drops an expiry without an IV', () => {
    const t = (expiryDate: string, days: number, atmIv: number | null) => ({ expiryDate, daysToExpiry: days, atmIv }) as ChainTermPoint
    expect(termRows([t('2026-12-29', 22.1, 14.2), t('2026-12-08', 1.1, 16.4), t('2026-12-15', 8.1, null)]).map((r) => r.expiryDate)).toEqual([
      '2026-12-08',
      '2026-12-29',
    ])
  })
})

const column = (minute: string, callChange: (number | null)[], over: Partial<ChainHeatmapColumn> = {}): ChainHeatmapColumn => ({
  minuteUtc: at(minute),
  source: 'dhan',
  spotPrice: 25_766,
  forward: 25_779,
  callOi: callChange.map((v) => (v == null ? null : 1_000_000 + v)),
  putOi: callChange.map(() => 500_000),
  callOiChange: callChange,
  putOiChange: callChange.map(() => 0),
  ...over,
})

describe('the heat-map', () => {
  it('saturates at the 98th percentile so one outlier does not wash the rest out', () => {
    const values = Array.from({ length: 99 }, (_, i) => i + 1)
    const max = heatScaleMax([column('10:00', [...values, 1_000_000])], 'calls', 'change')
    expect(max).toBe(98)
    expect(heatScaleMax([column('10:00', [null, null])], 'calls', 'change')).toBe(1)
  })

  it('colours OI change on two poles with nothing at zero, and OI on one', () => {
    expect(heatCell(400, 400, 'change')).toEqual({ pole: 'build', strength: 1 })
    expect(heatCell(-100, 400, 'change')).toEqual({ pole: 'unwind', strength: 0.5 })
    expect(heatCell(0, 400, 'change')).toEqual({ pole: 'build', strength: 0 })
    expect(heatCell(900, 400, 'oi')).toEqual({ pole: 'oi', strength: 1 })
    expect(heatCell(null, 400, 'change')).toBeNull()
    expect(heatOpacity(0)).toBe(0)
    expect(heatOpacity(1)).toBeCloseTo(0.9, 6)
  })

  it('stands the scrubber on the last minute at or before the clock, the newest when live', () => {
    const cols = [column('10:00', []), column('10:01', []), column('10:03', [])]
    expect(columnAt(cols, undefined)).toBe(2)
    expect(columnAt(cols, at('10:02'))).toBe(1)
    expect(columnAt(cols, at('09:59'))).toBe(0)
    expect(columnAt([], at('10:00'))).toBe(-1)
  })

  it('reads the strike step as the most common gap', () => {
    expect(strikeStep([25_600, 25_650, 25_700, 25_750, 25_800, 25_900])).toBe(50)
    expect(strikeStep([25_600])).toBe(0)
  })

  it('names a minute’s largest build-ups and unwinds', () => {
    const movers = minuteMovers([25_700, 25_750, 25_800, 25_850], [120_000, -50_000, 400_000, null], 2)
    expect(movers.build).toEqual([
      { strike: 25_800, value: 400_000 },
      { strike: 25_700, value: 120_000 },
    ])
    expect(movers.unwind).toEqual([{ strike: 25_750, value: -50_000 }])
  })
})

const band = (over: Partial<StraddleBand> = {}): StraddleBand => ({
  underlying: 'NIFTY',
  date: '2026-12-07',
  expiryDate: '2026-12-08',
  state: 'set',
  reason: null,
  setAtUtc: at('09:29'),
  source: 'dhan',
  spotAtSet: 25_721.3,
  spotBasis: 'bar',
  atmStrike: 25_700,
  straddle: 239.85,
  sessionsToExpiry: 1,
  expectedMove: 167.86,
  multiple: 1.62,
  upper: 25_993.23,
  lower: 25_449.37,
  expiryDay: false,
  wideMultiple: null,
  wideUpper: null,
  wideLower: null,
  highSinceSet: 25_855.4,
  lowSinceSet: 25_702.1,
  barsThroughUtc: at('15:30'),
  ...over,
})

describe('the straddle band', () => {
  it('maps the chart’s index symbols to their chains', () => {
    expect(bandUnderlyingOf('NSE:NIFTY50-INDEX')).toBe('NIFTY')
    expect(bandUnderlyingOf('nse:niftybank-index')).toBe('BANKNIFTY')
    expect(bandUnderlyingOf('BSE:SENSEX-INDEX')).toBe('SENSEX')
    expect(bandUnderlyingOf('NSE:SBIN-EQ')).toBeNull()
  })

  it('reads the day of the newest bar as the band’s day', () => {
    expect(bandDayFor([{ timeUtc: at('09:15') }, { timeUtc: '2026-12-08T04:00:00Z' }])).toBe('2026-12-08')
    expect(bandDayFor([])).toBeNull()
  })

  it('puts a point on every bar of the day from 09:30 to before 15:30, and none on another day', () => {
    const candles = ['09:25', '09:30', '09:35', '15:25', '15:30'].map((t) => ({ timeUtc: at(t) }))
    candles.unshift({ timeUtc: '2026-12-04T05:00:00Z' })
    const lines = bandLines(candles, band())
    expect(lines.upper.map((p) => istHm(p.timeUtc))).toEqual(['09:30', '09:35', '15:25'])
    expect(lines.upper[0].value).toBe(25_993.23)
    expect(lines.lower[0].value).toBe(25_449.37)
    expect(lines.wideUpper).toEqual([])
  })

  it('adds the wide band on expiry day, and draws nothing until the band is set', () => {
    const expiry = band({ expiryDay: true, sessionsToExpiry: 0, wideMultiple: 1.97, wideUpper: 26_000, wideLower: 25_400 })
    expect(bandLines([{ timeUtc: at('10:00') }], expiry).wideUpper).toEqual([{ timeUtc: at('10:00'), value: 26_000 }])
    expect(bandLines([{ timeUtc: at('10:00') }], band({ state: 'pending', upper: null, lower: null })).upper).toEqual([])
    expect(bandLines([{ timeUtc: at('10:00') }], null).upper).toEqual([])
  })

  it('says the band in a line, as the report does', () => {
    expect(bandCaption(band())).toBe('Straddle band 25,449–25,993 (09:30 25,721 ± 1.62 × E 167.9)')
    expect(bandCaption(band({ brokeAboveUtc: at('11:42') }))).toBe(
      'Straddle band 25,449–25,993 (09:30 25,721 ± 1.62 × E 167.9) · broke above at 11:42 IST',
    )
    expect(bandCaption(band({ state: 'unavailable' }))).toBeNull()
    expect(bandLabel(1.62, true)).toBe('+1.62E')
    expect(bandLabel(1.97, false)).toBe('−1.97E')
  })
})

describe('the alert settings form', () => {
  const settings: ChainAlertSettings = {
    bandBreak: true,
    ivJump: true,
    ivJumpPoints: 1,
    ivJumpMinutes: 5,
    oiSurge: true,
    oiSurgePercent: 25,
    oiSurgeSidePercent: 4,
    oiSurgeMinutes: 15,
    oiSurgeStrikes: 10,
    recorderStall: true,
    recorderStallMinutes: 3,
    telegram: true,
    underlyings: ['NIFTY', 'BANKNIFTY', 'SENSEX'],
  }

  it('turns the typed numbers and names back into settings', () => {
    const next = settingsFromForm(settings, { ivJumpPoints: '1.5', underlyings: 'nifty, sensex  NIFTY' })
    expect(next).toEqual({ ...settings, ivJumpPoints: 1.5, underlyings: ['NIFTY', 'SENSEX'] })
  })

  it('refuses a number that is not one', () => {
    expect(settingsFromForm(settings, { oiSurgePercent: 'abc' })).toEqual({ error: 'oiSurgePercent must be a number above zero.' })
    expect(settingsFromForm(settings, { ivJumpMinutes: '0' })).toHaveProperty('error')
  })
})
