/**
 * The volume zones (GET /api/OptionChain/volume-zones): the price areas of one
 * future where the most traded, above (R) and below (S) its price at one moment,
 * worked out on the server from the minutes closed by then. Here only the words:
 * what the zones are, and what they mean and do not mean.
 */
import { price0 } from './volumeProfile'

export type ZoneMode = 'fixed' | 'session'

export interface VolumeZone {
  /** R1 is the nearest above the price, S1 the nearest below. */
  label: string
  low: number
  high: number
  peak: number
  /** Its fullest row as a percentage of the POC row. */
  strength: number
  thickness: number
  /** Points from the price to its nearer edge; 0 with the price inside. */
  distance: number
  inside: boolean
}
export interface VolumeGap {
  low: number
  high: number
  distance: number
  inside: boolean
}
export interface VolumeZones {
  futureSymbol: string
  mode: ZoneMode
  day: string
  timeframeMinutes: number
  candlesAsked: number
  candles: number
  rows: number
  rowSize: number
  fromUtc: string | null
  asOfUtc: string | null
  price: number | null
  basis: number | null
  poc: number | null
  low: number | null
  high: number | null
  reason: string | null
  /** Highest price first: R5 to R1, then S1 to S5. */
  zones: VolumeZone[]
  gaps: VolumeGap[]
}

/** The moments the page offers besides the latest. */
export const ZONE_TIMES = ['09:15', '10:00', '11:00', '12:00', '13:00', '14:00', '15:00']

export const isResistance = (z: VolumeZone) => z.label.startsWith('R')
/** The nearest zone above the price and the nearest below. */
export const nearestZones = (v: VolumeZones) => ({ above: v.zones.find((z) => z.label === 'R1') ?? null, below: v.zones.find((z) => z.label === 'S1') ?? null })

export const zoneRange = (z: { low: number; high: number }) => `${price0(z.low)}–${price0(z.high)}`
export const awayText = (z: { distance: number; inside: boolean }) => (z.inside ? 'price is inside' : `${price0(z.distance)} points`)

const IST = 19_800_000
/** "30 Dec 14:45", IST. */
export function istStamp(utc: string): string {
  const d = new Date(Date.parse(utc) + IST)
  return `${d.toLocaleDateString('en-GB', { day: '2-digit', month: 'short', timeZone: 'UTC' })} ${d.toISOString().slice(11, 16)}`
}
/** The IST day and the minutes after 09:15 of an instant. */
export function istMinute(utc: string): { day: string; minute: number } {
  const d = new Date(Date.parse(utc) + IST)
  return { day: d.toISOString().slice(0, 10), minute: d.getUTCHours() * 60 + d.getUTCMinutes() - 555 }
}

export function windowText(v: VolumeZones): string {
  const candles = `${v.candles} candles of ${v.timeframeMinutes} ${v.timeframeMinutes === 1 ? 'minute' : 'minutes'}`
  return v.mode === 'session' ? `the day alone, ${candles}` : v.candles < v.candlesAsked ? `${candles} (all there are; ${v.candlesAsked} asked)` : `the last ${candles}`
}

/** What was read and what was found, in numbers. */
export function zoneFacts(v: VolumeZones): string[] {
  if (v.price == null || v.poc == null || v.low == null || v.high == null) return []
  const above = v.zones.filter(isResistance).length
  const below = v.zones.length - above
  const count = (n: number) => (n === 0 ? 'none' : String(n))
  const near = nearestZones(v)
  const one = (z: VolumeZone) => `${z.label} at ${zoneRange(z)}, ${z.inside ? 'with the price inside it' : `${awayText(z)} away`}, ${z.strength}% of the POC`
  return [
    `Read from ${v.futureSymbol.replace(/^[A-Z]+:/, '')}: ${windowText(v)}${v.fromUtc && v.asOfUtc ? `, ${istStamp(v.fromUtc)} to ${istStamp(v.asOfUtc)}` : ''}.`,
    `Price then ${price0(v.price)}. Everything traded between ${price0(v.low)} and ${price0(v.high)}, most of all at ${price0(v.poc)} (this window's POC).`,
    `Read in ${v.rows} rows of ${v.rowSize.toFixed(1)} points, so this POC can differ from the one on the chart, which has rows of its own.`,
    `Zones above the price: ${count(above)}. Below: ${count(below)}.`,
    ...(near.above ? [`Nearest above: ${one(near.above)}.`] : []),
    ...(near.below ? [`Nearest below: ${one(near.below)}.`] : []),
  ]
}

/** Why there is no zone on a side of the price. */
export function noZoneText(v: VolumeZones, up: boolean): string {
  if (v.price == null || v.low == null || v.high == null) return ''
  const side = up ? 'above' : 'below'
  const edge = up ? v.high - v.price : v.price - v.low
  return edge < (v.high - v.low) * 0.25
    ? `No zone ${side}: price is near the ${up ? 'top' : 'bottom'} of everything that traded in this window, so there is little ${up ? 'over' : 'under'} it to read.`
    : `No zone ${side}: nothing there holds 45% of what the POC holds.`
}

/** The same in plain words, with what it does not say. */
export function zoneMeaning(v: VolumeZones): string[] {
  if (v.price == null || v.low == null || v.high == null) return []
  const out: string[] = []
  const { above, below } = nearestZones(v)
  const side = (z: VolumeZone | null, up: boolean) => {
    if (z?.inside) out.push(`Price is inside ${z.label} now: a price area where much has already traded.`)
    else if (z) out.push(`If price ${up ? 'rises' : 'falls'}, the first busy area it meets is ${zoneRange(z)}, ${awayText(z)} ${up ? 'up' : 'down'}.`)
    else out.push(noZoneText(v, up))
  }
  side(above, true)
  side(below, false)
  const gap = v.gaps.find((g) => g.inside) ?? null
  if (gap) out.push(`Price is in a thin area now (${zoneRange(gap)}): little has traded there.`)
  out.push('A zone marks where trading was heavy, not where price will turn. This has not been tested on our data yet, and no script uses it.')
  return out
}
