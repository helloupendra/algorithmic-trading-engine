/**
 * The volume profile chart: one canvas drawn by hand (lightweight-charts has no
 * volume-at-price), in the console's colours. "One day" shows one session's
 * candles with its profile on the right; "All days" puts the sessions side by
 * side, each with its own profile. Dragging across a day with a mouse draws a
 * fixed-range profile for those minutes; on a touch screen a tap only moves
 * the crosshair, so scrolling or tapping never starts one by accident.
 *
 * The volume zones are bands behind the candles, named at their right end, from
 * the moment they were read for when a candle after it is on the chart (what
 * came after a zone was read is the only fair look at it).
 *
 * Colours: candles --pos / --neg; the POC --warn; value-area rows and VAH/VAL
 * --acct-1; rows outside it and yesterday's levels --text-3; the fixed range
 * in neutral ink (--text) with a shaded box and a label, because the brand
 * violet cannot be told from the value-area blue by colour-blind readers.
 */

import { useEffect, useMemo, useRef, useState, type PointerEvent } from 'react'
import { cssVar } from '../../../lib/chartTheme'
import { useTheme } from '../../../lib/theme'
import {
  SWEEP_SHORT,
  candles,
  clock,
  dayLabel,
  fixedMinutes,
  highOf,
  lowOf,
  minutesOf,
  price0,
  price2,
  profile,
  shortDay,
  volumeText,
  type FixedRange,
  type PrevLevels,
  type Profile,
  type Sweep,
  type VpCandle,
  type VpSession,
} from '../../../lib/volumeProfile'
import { isResistance, istMinute, type VolumeZones } from '../../../lib/volumeZones'

export type VpMode = 'day' | 'all'

const AXIS_W = 76
const TIME_H = 24
const TAG_H = 16
/** On a wide chart the legend's three lines have this strip to themselves; a narrow one has no height to spare. */
const LEGEND_H = 64
const LEGEND_FROM_W = 900

interface Layout {
  w: number
  h: number
  plotW: number
  bodyH: number
  volH: number
  volTop: number
  mainH: number
  /** Where the highest price is drawn: below the legend. */
  top: number
}

function layoutOf(w: number, h: number): Layout {
  const plotW = Math.max(0, w - AXIS_W)
  const bodyH = Math.max(0, h - TIME_H)
  const volH = Math.max(60, Math.round(bodyH * 0.2))
  return { w, h, plotW, bodyH, volH, volTop: bodyH - volH, mainH: bodyH - volH - 1, top: w >= LEGEND_FROM_W ? LEGEND_H : 6 }
}

interface Slot {
  i: number
  cs: VpCandle[]
  x0: number
  w: number
}

interface View {
  per: number
  slotW: number
  slots: Slot[]
  /** Day mode: the profile hangs left from profX1, at most profW wide. */
  profX1: number
  profW: number
}

function viewOf(L: Layout, sessions: VpSession[], mode: VpMode, di: number, tf: number): View {
  const per = Math.ceil(Math.max(...(mode === 'day' ? [sessions[di]] : sessions).map(minutesOf), 1) / tf)
  if (mode === 'day') {
    const s = sessions[di]
    const w = L.plotW * 0.74
    return { per, slotW: w / per, slots: s ? [{ i: di, cs: candles(s, tf), x0: 0, w }] : [], profX1: L.plotW - 6, profW: L.plotW * 0.24 }
  }
  const w = sessions.length ? L.plotW / sessions.length : L.plotW
  return { per, slotW: w / per, slots: sessions.map((s, i) => ({ i, cs: candles(s, tf), x0: i * w, w })), profX1: 0, profW: 0 }
}

interface Scale {
  of: (p: number) => number
  inv: (y: number) => number
  lo: number
  hi: number
}

function scaleOf(L: Layout, V: View, near: number[], zones: VolumeZones | null): Scale {
  let lo = Infinity
  let hi = -Infinity
  for (const s of V.slots)
    for (const c of s.cs) {
      lo = Math.min(lo, c.l)
      hi = Math.max(hi, c.h)
    }
  if (!Number.isFinite(lo)) {
    lo = 0
    hi = 1
  }
  // Yesterday's levels join the scale when they are near enough to matter.
  const range = hi - lo
  for (const p of near)
    if (p > lo - range && p < hi + range) {
      lo = Math.min(lo, p)
      hi = Math.max(hi, p)
    }
  // A zone joins only when it is close: ten of them must not flatten the candles.
  for (const z of zones?.zones ?? [])
    if (z.high > lo - range * 0.3 && z.low < hi + range * 0.3) {
      lo = Math.min(lo, z.low)
      hi = Math.max(hi, z.high)
    }
  const pad = (hi - lo) * 0.06 || 10
  lo -= pad
  hi += pad
  const span = Math.max(1, L.mainH - L.top - 6)
  return { lo, hi, of: (p) => L.top + ((hi - p) / (hi - lo)) * span, inv: (y) => hi - ((y - L.top) / span) * (hi - lo) }
}

function niceStep(raw: number): number {
  const p = Math.pow(10, Math.floor(Math.log10(raw)))
  const n = raw / p
  return (n < 1.5 ? 1 : n < 3.5 ? 2.5 : n < 7.5 ? 5 : 10) * p
}

const xOf = (V: View, s: Slot, slot: number) => s.x0 + (slot + 0.5) * V.slotW

function candleAt(V: View, x: number): { s: Slot; c: VpCandle } | null {
  for (const s of V.slots) {
    if (x < s.x0 || x >= s.x0 + s.w) continue
    const k = Math.floor((x - s.x0) / V.slotW)
    const c = s.cs.find((q) => q.k === k)
    return c ? { s, c } : null
  }
  return null
}

interface Tag {
  p: number
  text: string
  bg: string
  fg: string
  strong?: boolean
  y?: number
}

interface Colours {
  grid: string
  line: string
  axis: string
  text: string
  muted: string
  up: string
  down: string
  poc: string
  va: string
  tag: string
  ink: string
}

interface Picture {
  L: Layout
  V: View
  Y: Scale
  sessions: VpSession[]
  profiles: (Profile | null)[]
  mode: VpMode
  tf: number
  prev: Profile | null
  /** Day mode with sweeps on: the previous day's high, low, VAH and VAL, drawn as lines. */
  levels: PrevLevels | null
  zones: VolumeZones | null
  sweepsBy: (Sweep[] | null)[]
  range: FixedRange | null
  rangeProfile: Profile | null
  hover: { x: number; y: number } | null
}

function paint(ctx: CanvasRenderingContext2D, dpr: number, pic: Picture, C: Colours, font: string) {
  const { L, V, Y, mode, tf, prev, levels, hover } = pic
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
  ctx.clearRect(0, 0, L.w, L.h)
  ctx.font = `11px ${font}`
  ctx.textBaseline = 'middle'
  const line = (x1: number, y1: number, x2: number, y2: number) => {
    ctx.beginPath()
    ctx.moveTo(x1, y1)
    ctx.lineTo(x2, y2)
    ctx.stroke()
  }
  const hline = (p: number, x1: number, x2: number, col: string, dash: number[], width: number) => {
    const y = Math.round(Y.of(p)) + 0.5
    if (y < 0 || y > L.mainH) return
    ctx.strokeStyle = col
    ctx.lineWidth = width
    ctx.setLineDash(dash)
    line(x1, y, x2, y)
    ctx.setLineDash([])
    ctx.lineWidth = 1
  }
  const bars = (p: Profile, x: number, maxW: number, side: 'left' | 'right', alpha: number) => {
    for (let k = p.kmin; k <= p.kmax; k++) {
      const v = p.rows.get(k) ?? 0
      if (!v) continue
      const y1 = Y.of((k + 1) * p.row)
      const y2 = Y.of(k * p.row)
      if (y2 < 0 || y1 > L.mainH) continue
      const w = Math.max(1, (v / p.max) * maxW)
      const h = Math.max(1, y2 - y1 - (y2 - y1 > 3 ? 1 : 0))
      const inside = k >= p.lo && k <= p.hi
      ctx.globalAlpha = k === p.poc ? Math.min(1, alpha + 0.1) : alpha * (inside ? 0.62 : 0.5)
      ctx.fillStyle = k === p.poc ? C.poc : inside ? C.va : C.muted
      ctx.fillRect(side === 'right' ? x - w : x, y1, w, h)
    }
    ctx.globalAlpha = 1
  }

  // Grid.
  const step = niceStep((Y.hi - Y.lo) / Math.max(3, L.mainH / 56))
  const ticks: number[] = []
  for (let p = Math.ceil(Y.lo / step) * step; p <= Y.inv(0); p += step) ticks.push(p)
  ctx.strokeStyle = C.grid
  for (const p of ticks) {
    const y = Math.round(Y.of(p)) + 0.5
    line(0, y, L.plotW, y)
  }
  if (mode === 'all') {
    ctx.setLineDash([3, 4])
    ctx.strokeStyle = C.line
    for (const s of V.slots.slice(1)) line(Math.round(s.x0) + 0.5, 0, Math.round(s.x0) + 0.5, L.bodyH)
    ctx.setLineDash([])
  }

  // The volume zones, behind everything that traded.
  const bands = pic.zones && pic.zones.asOfUtc ? pic.zones : null
  const xAt = (utc: string): number | null => {
    const { day, minute } = istMinute(utc)
    const s = V.slots.find((q) => pic.sessions[q.i].date === day)
    return s ? Math.min(s.x0 + s.w, Math.max(s.x0, s.x0 + (minute / tf) * V.slotW)) : null
  }
  const newestSlot = V.slots[V.slots.length - 1]
  const newestCandle = newestSlot?.cs[newestSlot.cs.length - 1]
  let bandFrom = 0
  if (bands && newestSlot && newestCandle) {
    const read = istMinute(bands.asOfUtc!)
    const newestDay = pic.sessions[newestSlot.i].date
    // Read before the newest candle began: only what came after is behind the band.
    if (read.day < newestDay || (read.day === newestDay && read.minute < newestCandle.m0)) bandFrom = xAt(bands.asOfUtc!) ?? 0
    else if (mode === 'all') bandFrom = (bands.fromUtc && xAt(bands.fromUtc)) || 0
  }
  const bandTo = mode === 'day' ? L.plotW * 0.74 : L.plotW
  if (bands) {
    for (const z of bands.zones) {
      const y1 = Math.max(0, Y.of(z.high))
      const y2 = Math.min(L.mainH, Y.of(z.low))
      if (y2 <= y1) continue
      ctx.fillStyle = ctx.strokeStyle = isResistance(z) ? C.down : C.up
      ctx.globalAlpha = 0.1 + 0.12 * (z.strength / 100)
      ctx.fillRect(bandFrom, y1, bandTo - bandFrom, Math.max(2, y2 - y1))
      ctx.globalAlpha = 0.55
      line(bandFrom, Math.round(y1) + 0.5, bandTo, Math.round(y1) + 0.5)
      line(bandFrom, Math.round(y2) + 0.5, bandTo, Math.round(y2) + 0.5)
      ctx.globalAlpha = 1
    }
    if (bandFrom > 0 && mode === 'day') {
      ctx.strokeStyle = C.axis
      ctx.setLineDash([2, 4])
      line(Math.round(bandFrom) + 0.5, 0, Math.round(bandFrom) + 0.5, L.mainH)
      ctx.setLineDash([])
    }
  }

  // Each session's profile, with its POC and value-area lines.
  const tags: Tag[] = []
  for (const s of V.slots) {
    const p = pic.profiles[s.i]
    if (!p) continue
    if (mode === 'day') bars(p, V.profX1, V.profW, 'right', 0.9)
    else bars(p, s.x0 + 2, s.w * 0.62, 'left', 0.55)
    const xa = mode === 'day' ? 0 : s.x0
    const xb = mode === 'day' ? L.plotW : s.x0 + s.w
    hline(p.pocPrice, xa, xb, C.poc, [], 1.5)
    hline(p.vah, xa, xb, C.va, [5, 4], 1)
    hline(p.val, xa, xb, C.va, [5, 4], 1)
    if (mode === 'day')
      tags.push({ p: p.pocPrice, text: 'POC', bg: C.poc, fg: C.ink }, { p: p.vah, text: 'VAH', bg: C.va, fg: C.ink }, { p: p.val, text: 'VAL', bg: C.va, fg: C.ink })
  }
  if (prev)
    for (const [p, text] of [
      [prev.pocPrice, 'Prev POC'],
      [prev.vah, 'Prev VAH'],
      [prev.val, 'Prev VAL'],
    ] as const) {
      hline(p, 0, L.plotW, C.muted, [2, 3], 1)
      tags.push({ p, text, bg: C.tag, fg: C.text })
    }
  if (levels) {
    const lines: [number, string][] = [
      [levels.high, 'PDH'],
      [levels.low, 'PDL'],
    ]
    if (!prev) lines.push([levels.vah, 'Prev VAH'], [levels.val, 'Prev VAL'])
    for (const [p, text] of lines) {
      hline(p, 0, L.plotW, C.muted, [1, 3], 1)
      tags.push({ p, text, bg: C.tag, fg: C.text })
    }
  }

  // The day's own high and low, so no level needs guessing against them.
  const shownDay = mode === 'day' && V.slots[0] ? pic.sessions[V.slots[0].i] : null
  if (shownDay && shownDay.minutes.length)
    for (const [p, text] of [
      [highOf(shownDay), 'Day high'],
      [lowOf(shownDay), 'Day low'],
    ] as const) {
      hline(p, 0, L.plotW, C.text, [1, 5], 1)
      tags.push({ p, text, bg: C.tag, fg: C.text })
    }

  // The fixed range: a shaded box, its own profile from the left edge, and its levels.
  const slot0 = V.slots[0]
  if (mode === 'day' && pic.range && slot0) {
    const { a, b, m0, m1 } = fixedMinutes(pic.range, tf, minutesOf(pic.sessions[slot0.i]))
    const x1 = xOf(V, slot0, a) - V.slotW / 2
    const x2 = xOf(V, slot0, b) + V.slotW / 2
    ctx.globalAlpha = 0.06
    ctx.fillStyle = C.text
    ctx.fillRect(x1, 0, x2 - x1, L.mainH)
    ctx.globalAlpha = 1
    ctx.strokeStyle = C.text
    ctx.setLineDash([3, 3])
    line(Math.round(x1) + 0.5, 0, Math.round(x1) + 0.5, L.mainH)
    line(Math.round(x2) + 0.5, 0, Math.round(x2) + 0.5, L.mainH)
    ctx.setLineDash([])
    const fp = pic.rangeProfile
    if (fp) {
      bars(fp, x1 + 1, Math.max(24, (x2 - x1) * 0.85), 'left', 0.85)
      hline(fp.pocPrice, x1, x2, C.poc, [], 1.5)
      hline(fp.vah, x1, x2, C.text, [5, 3], 1)
      hline(fp.val, x1, x2, C.text, [5, 3], 1)
      ctx.fillStyle = C.text
      ctx.textAlign = 'left'
      ctx.fillText(`Fixed range ${clock(m0)}–${clock(m1)} · POC ${price0(fp.pocPrice)}`, x1 + 4, L.mainH - 10)
    }
  }

  // Candles and the volume under them.
  let vmax = 0
  for (const s of V.slots) for (const c of s.cs) vmax = Math.max(vmax, c.v)
  const bw = Math.max(1, Math.min(14, V.slotW * 0.72))
  for (const s of V.slots)
    for (const c of s.cs) {
      const x = Math.round(xOf(V, s, c.k))
      const col = c.c >= c.o ? C.up : C.down
      ctx.strokeStyle = col
      ctx.fillStyle = col
      line(x + 0.5, Math.round(Y.of(c.h)), x + 0.5, Math.round(Y.of(c.l)))
      const yo = Y.of(c.o)
      const yc = Y.of(c.c)
      if (bw >= 3) ctx.fillRect(Math.round(x - bw / 2) + 0.5, Math.round(Math.min(yo, yc)), Math.round(bw), Math.round(Math.max(1, Math.abs(yc - yo))))
      if (vmax > 0) {
        const vh = (c.v / vmax) * (L.volH - 22)
        ctx.globalAlpha = 0.55
        ctx.fillRect(Math.round(x - bw / 2) + 0.5, L.volTop + L.volH - vh, Math.max(1, Math.round(bw)), vh)
        ctx.globalAlpha = 1
      }
    }

  // Sweeps: a diamond just past the farthest wick, ringed in the ground colour, with the level's name.
  ctx.textAlign = 'center'
  for (const s of V.slots)
    for (const w of pic.sweepsBy[s.i] ?? []) {
      const x = Math.round(xOf(V, s, w.kx)) + 0.5
      const up = w.dir === 'up'
      const y = Y.of(w.extreme) + (up ? -9 : 9)
      if (y < 4 || y > L.mainH - 4) continue
      const diamond = (r: number) => {
        ctx.beginPath()
        ctx.moveTo(x, y - r)
        ctx.lineTo(x + r, y)
        ctx.lineTo(x, y + r)
        ctx.lineTo(x - r, y)
        ctx.closePath()
        ctx.fill()
      }
      ctx.fillStyle = C.ink
      diamond(7)
      ctx.fillStyle = C.text
      diamond(5)
      ctx.fillStyle = C.axis
      ctx.font = `10px ${font}`
      ctx.fillText(SWEEP_SHORT[w.level], x, y + (up ? -12 : 12))
      ctx.font = `11px ${font}`
    }

  // Thin areas: a hatched strip at the bands' right end. They never share a row with a zone.
  if (bands)
    for (const g of bands.gaps) {
      const y1 = Math.max(0, Y.of(g.high))
      const y2 = Math.min(L.mainH, Y.of(g.low))
      if (y2 - y1 < 3) continue
      ctx.save()
      ctx.beginPath()
      ctx.rect(bandTo - 8, y1, 8, y2 - y1)
      ctx.clip()
      ctx.strokeStyle = C.axis
      ctx.globalAlpha = 0.7
      for (let y = y1 - 8; y < y2 + 8; y += 5) line(bandTo - 8, y + 8, bandTo, y)
      ctx.restore()
      if (y2 - y1 < 14) continue
      ctx.fillStyle = C.axis
      ctx.textAlign = 'right'
      ctx.fillText('thin', bandTo - 12, (y1 + y2) / 2)
      ctx.textAlign = 'left'
    }

  // The zones' names, over the candles, at the bands' right end.
  if (bands)
    for (const z of bands.zones) {
      const y = (Math.max(0, Y.of(z.high)) + Math.min(L.mainH, Y.of(z.low))) / 2
      if (Y.of(z.low) < 0 || Y.of(z.high) > L.mainH) continue
      const text = `${z.label}  ${z.strength}%`
      ctx.font = `600 11px ${font}`
      const tw = ctx.measureText(text).width + 12
      ctx.fillStyle = isResistance(z) ? C.down : C.up
      ctx.fillRect(bandTo - tw - 2, y - TAG_H / 2, tw, TAG_H)
      ctx.fillStyle = C.ink
      ctx.textAlign = 'left'
      ctx.fillText(text, bandTo - tw + 4, y)
      ctx.font = `11px ${font}`
    }

  // Pane edges, the volume scale, the time axis.
  ctx.strokeStyle = C.line
  line(0, L.volTop - 0.5, L.w, L.volTop - 0.5)
  line(L.plotW + 0.5, 0, L.plotW + 0.5, L.bodyH)
  line(0, L.bodyH + 0.5, L.w, L.bodyH + 0.5)
  ctx.fillStyle = C.axis
  ctx.textAlign = 'left'
  if (vmax > 0) ctx.fillText(volumeText(vmax), L.plotW + 8, L.volTop + 18)
  ctx.textAlign = 'center'
  if (mode === 'day' && slot0)
    for (let hr = 10; hr <= 15; hr++) ctx.fillText(`${hr}:00`, slot0.x0 + ((hr * 60 - 555) / tf) * V.slotW, L.bodyH + 13)
  if (mode === 'all') for (const s of V.slots) ctx.fillText(dayLabel(pic.sessions[s.i].date), s.x0 + s.w / 2, L.bodyH + 13)

  // The last price, then the crosshair.
  const lastSlot = V.slots[V.slots.length - 1]
  const last = lastSlot?.cs[lastSlot.cs.length - 1]
  if (last) tags.push({ p: last.c, text: '', bg: last.c >= last.o ? C.up : C.down, fg: C.ink, strong: true })
  if (hover) {
    ctx.strokeStyle = C.muted
    ctx.setLineDash([4, 4])
    line(Math.round(hover.x) + 0.5, 0, Math.round(hover.x) + 0.5, L.bodyH)
    if (hover.y < L.mainH) line(0, Math.round(hover.y) + 0.5, L.plotW, Math.round(hover.y) + 0.5)
    ctx.setLineDash([])
    if (hover.y < L.mainH) tags.push({ p: Y.inv(hover.y), text: '', bg: C.tag, fg: C.text, strong: true })
  }

  // Price tags on the axis, kept apart; tick labels skip the ones a tag covers.
  for (const t of tags) t.y = Y.of(t.p)
  const shown = tags.filter((t) => t.y! > -TAG_H && t.y! < L.mainH + TAG_H).sort((a, b) => a.y! - b.y!)
  for (let i = 1; i < shown.length; i++) if (shown[i].y! - shown[i - 1].y! < TAG_H) shown[i].y = shown[i - 1].y! + TAG_H
  for (let i = shown.length - 1; i >= 0; i--) {
    const lim = i === shown.length - 1 ? L.mainH - TAG_H / 2 : shown[i + 1].y! - TAG_H
    if (shown[i].y! > lim) shown[i].y = lim
  }
  ctx.fillStyle = C.axis
  ctx.textAlign = 'left'
  for (const p of ticks) {
    const y = Y.of(p)
    if (y > 8 && y < L.mainH - 6 && !shown.some((t) => Math.abs(t.y! - y) < 14)) ctx.fillText(price0(p), L.plotW + 8, y)
  }
  for (const t of shown) {
    const y = t.y!
    ctx.fillStyle = t.bg
    ctx.fillRect(L.plotW + 1, y - TAG_H / 2, AXIS_W - 2, TAG_H)
    ctx.fillStyle = t.fg
    ctx.font = `${t.strong ? '600 ' : ''}11px ${font}`
    ctx.fillText(t.strong ? price2(t.p) : price0(t.p), L.plotW + 6, y)
    if (t.text) {
      const tw = ctx.measureText(t.text).width + 10
      ctx.fillStyle = t.bg
      ctx.fillRect(L.plotW - tw, y - TAG_H / 2, tw - 1, TAG_H)
      ctx.fillStyle = t.fg
      ctx.fillText(t.text, L.plotW - tw + 5, y)
    }
  }
  ctx.font = `11px ${font}`
  if (hover) {
    const hc = candleAt(V, hover.x)
    if (hc) {
      const text = `${mode === 'all' ? `${shortDay(pic.sessions[hc.s.i].date)} ` : ''}${clock(hc.c.m0)}`
      const tw = ctx.measureText(text).width + 12
      ctx.fillStyle = C.tag
      ctx.fillRect(hover.x - tw / 2, L.bodyH + 2, tw, 18)
      ctx.fillStyle = C.text
      ctx.textAlign = 'center'
      ctx.fillText(text, hover.x, L.bodyH + 11)
    }
  }
}

export function VolumeProfileChart({
  sessions,
  profiles,
  mode,
  di,
  tf,
  row,
  showPrev,
  levelsBy,
  sweepsBy,
  zones,
  fixed,
  onFixed,
}: {
  sessions: VpSession[]
  /** Each session's whole-day profile at the current row size, parallel to sessions. */
  profiles: (Profile | null)[]
  mode: VpMode
  /** The session shown in "One day". */
  di: number
  tf: number
  row: number
  showPrev: boolean
  /** With sweeps on: each session's previous-day levels and its sweeps, parallel to sessions (null when off or unknown). */
  levelsBy: (PrevLevels | null)[]
  sweepsBy: (Sweep[] | null)[]
  /** The volume zones to draw as bands; null for none. */
  zones: VolumeZones | null
  fixed: FixedRange | null
  onFixed: (range: FixedRange) => void
}) {
  const boxRef = useRef<HTMLDivElement | null>(null)
  const canvasRef = useRef<HTMLCanvasElement | null>(null)
  const [size, setSize] = useState({ w: 0, h: 0 })
  const [hover, setHover] = useState<{ x: number; y: number } | null>(null)
  const [drag, setDrag] = useState<FixedRange | null>(null)
  const { theme } = useTheme()

  useEffect(() => {
    const el = boxRef.current
    if (!el) return
    const measure = () => {
      const r = el.getBoundingClientRect()
      setSize((old) => (old.w === Math.floor(r.width) && old.h === Math.floor(r.height) ? old : { w: Math.floor(r.width), h: Math.floor(r.height) }))
    }
    measure()
    const ro = new ResizeObserver(measure)
    ro.observe(el)
    return () => ro.disconnect()
  }, [])

  const L = useMemo(() => layoutOf(size.w, size.h), [size])
  const V = useMemo(() => viewOf(L, sessions, mode, di, tf), [L, sessions, mode, di, tf])
  const prev = mode === 'day' && showPrev && di > 0 ? (profiles[di - 1] ?? null) : null
  const levels = mode === 'day' ? (levelsBy[di] ?? null) : null
  const Y = useMemo(() => {
    const near: number[] = []
    if (prev) near.push(prev.pocPrice, prev.vah, prev.val)
    if (levels) near.push(levels.high, levels.low, levels.vah, levels.val)
    return scaleOf(L, V, near, zones)
  }, [L, V, prev, levels, zones])
  const range = mode === 'day' ? (drag ?? fixed) : null
  const rangeProfile = useMemo(() => {
    const s = sessions[di]
    if (!range || !s) return null
    const { m0, m1 } = fixedMinutes(range, tf, minutesOf(s))
    return profile(s, row, m0, m1)
  }, [range, sessions, di, tf, row])

  useEffect(() => {
    const cv = canvasRef.current
    const ctx = cv?.getContext('2d')
    if (!cv || !ctx || !L.w || !L.h) return
    const dpr = window.devicePixelRatio || 1
    cv.width = Math.round(L.w * dpr)
    cv.height = Math.round(L.h * dpr)
    cv.style.width = `${L.w}px`
    cv.style.height = `${L.h}px`
    const C: Colours = {
      grid: cssVar('--line-soft'),
      line: cssVar('--line'),
      axis: cssVar('--text-2'),
      text: cssVar('--text'),
      muted: cssVar('--text-3'),
      up: cssVar('--pos'),
      down: cssVar('--neg'),
      poc: cssVar('--warn'),
      va: cssVar('--acct-1'),
      tag: cssVar('--surface3'),
      ink: cssVar('--bg0'),
    }
    paint(ctx, dpr, { L, V, Y, sessions, profiles, mode, tf, prev, levels, zones, sweepsBy, range, rangeProfile, hover }, C, getComputedStyle(cv).fontFamily || 'sans-serif')
  }, [L, V, Y, sessions, profiles, mode, tf, prev, levels, zones, sweepsBy, range, rangeProfile, hover, theme])

  const point = (e: PointerEvent<HTMLCanvasElement>) => {
    const r = e.currentTarget.getBoundingClientRect()
    return { x: e.clientX - r.left, y: e.clientY - r.top }
  }
  const slotAt = (x: number) => {
    const s = V.slots[0]
    return s ? Math.max(0, Math.min(V.per - 1, Math.floor((x - s.x0) / V.slotW))) : 0
  }
  const onMove = (e: PointerEvent<HTMLCanvasElement>) => {
    const { x, y } = point(e)
    setHover(x < L.plotW && y < L.bodyH ? { x, y } : null)
    if (drag) setDrag({ a: drag.a, b: slotAt(x) })
  }
  const onDown = (e: PointerEvent<HTMLCanvasElement>) => {
    const { x, y } = point(e)
    // A finger shows the crosshair where it lands and leaves it there; only a mouse drag makes a fixed range.
    if (e.pointerType !== 'mouse') {
      setHover(x < L.plotW && y < L.bodyH ? { x, y } : null)
      return
    }
    const s = V.slots[0]
    if (mode !== 'day' || !s) return
    if (x >= s.w || y > L.mainH) return
    setDrag({ a: slotAt(x), b: slotAt(x) })
    try {
      e.currentTarget.setPointerCapture(e.pointerId)
    } catch {
      // A pointer that is already gone cannot be captured; the drag still works.
    }
  }
  const onUp = () => {
    if (!drag) return
    if (Math.abs(drag.b - drag.a) >= 1) onFixed(drag)
    setDrag(null)
  }

  // The legend describes the candle under the pointer, else the newest one.
  const lastSlot = V.slots[V.slots.length - 1]
  const hc = (hover && candleAt(V, hover.x)) || (lastSlot?.cs.length ? { s: lastSlot, c: lastSlot.cs[lastSlot.cs.length - 1] } : null)
  const p = hc ? profiles[hc.s.i] : null
  const change = hc ? hc.c.c - hc.c.o : 0
  const dir = change >= 0 ? 'up' : 'down'
  let atPrice: { lo: number; hi: number; v: number; where: string } | null = null
  if (hover && hover.y < L.mainH && p) {
    const k = Math.floor(Y.inv(hover.y) / p.row)
    const v = p.rows.get(k) ?? 0
    atPrice = { lo: k * p.row, hi: (k + 1) * p.row, v, where: k === p.poc ? 'POC' : k >= p.lo && k <= p.hi ? 'inside the value area' : 'outside the value area' }
  }

  return (
    <div className="vp__chart-box" ref={boxRef}>
      <canvas
        ref={canvasRef}
        className="vp__canvas"
        aria-label="NIFTY futures candles with the volume profile"
        onPointerMove={onMove}
        onPointerLeave={(e) => (e.pointerType === 'mouse' ? setHover(null) : undefined)}
        onPointerDown={onDown}
        onPointerUp={onUp}
        onPointerCancel={() => setDrag(null)}
      />
      {hc && (
        <div className="vp__legend">
          <div className="vp__legend-row vp__legend-row--big">
            <b>NIFTY FUT · {tf}m</b>
            <span className="muted">
              {dayLabel(sessions[hc.s.i].date)} {clock(hc.c.m0)}
            </span>
            <span>
              O <i className={dir}>{price2(hc.c.o)}</i>
            </span>
            <span>
              H <i className={dir}>{price2(hc.c.h)}</i>
            </span>
            <span>
              L <i className={dir}>{price2(hc.c.l)}</i>
            </span>
            <span>
              C <i className={dir}>{price2(hc.c.c)}</i>
            </span>
            <i className={dir}>
              {change >= 0 ? '+' : ''}
              {price2(change)}
            </i>
          </div>
          <div className="vp__legend-line">
            {p && (
              <div className="vp__legend-row">
                <span className="vp__sw vp__sw--poc" />
                POC <i>{price0(p.pocPrice)}</i>
                <span className="vp__sw vp__sw--va" />
                Value area{' '}
                <i>
                  {price0(p.val)}–{price0(p.vah)}
                </i>{' '}
                <span className="muted">(70% of volume)</span>
                {prev && (
                  <>
                    <span className="vp__sw vp__sw--prev" />
                    <span className="muted">Previous day</span>
                  </>
                )}
              </div>
            )}
            <div className="vp__legend-row muted">
              <span className="vp__box vp__box--va" />
              value-area row
              <span className="vp__box vp__box--out" />
              outside row
              <span className="vp__box vp__box--poc" />
              most volume (POC)
            </div>
          </div>
          <div className="vp__legend-line">
            {sweepsBy.some((w) => w) && (
              <div className="vp__legend-row muted">
                <span className="vp__diamond" />
                sweep: went past the previous day&apos;s high (PDH), low (PDL), VAH (pVAH) or VAL (pVAL) and closed back
              </div>
            )}
            {atPrice && p && (
              <div className="vp__legend-row">
                <span className="muted">
                  At {price0(atPrice.lo)}–{price0(atPrice.hi)}:
                </span>{' '}
                <i>{volumeText(atPrice.v)}</i>{' '}
                <span className="muted">
                  volume · {((atPrice.v / p.total) * 100).toFixed(1)}% of the day ·{' '}
                  {atPrice.where === 'POC' ? <b className="vp__poc-word">POC</b> : atPrice.where}
                </span>
              </div>
            )}
          </div>
        </div>
      )}
      {hc && (
        <div className="vp__vol-legend" style={{ top: L.volTop + 4 }}>
          <b>Volume (by time)</b> {volumeText(hc.c.v)} in this candle
        </div>
      )}
      {mode === 'day' && !fixed && !drag && V.slots[0] && <div className="vp__hint">Drag across the chart for a fixed-range profile of those minutes</div>}
    </div>
  )
}
