/**
 * The Market side readings of one day (lib/marketSide.ts), gathered from the
 * future's minutes, the recorded buyers and sellers and the option chain. The
 * Market side page and the Footprint page's signal both read this, so the two
 * never disagree.
 */
import { useMemo } from 'react'
import { READ_EVERY, sideReadings, type SideReading } from '../../../lib/marketSide'
import { useFootprint, useOptionChainView, useOptionFlow, useVolumeProfile } from '../../../lib/queries'
import { profile } from '../../../lib/volumeProfile'
import { istMinute } from '../../../lib/volumeZones'

export const NIFTY = 'NIFTY'
const OPEN_MINUTE = 555

/** Minutes from 09:15 IST of an instant. */
export const minuteOf = (utc: string) => istMinute(utc).minute
const utcAt = (day: string, minute: number) => new Date(Date.parse(`${day}T00:00:00+05:30`) + (OPEN_MINUTE + minute) * 60_000).toISOString()

/** `asked`: "yyyy-mm-dd", or null for the newest day. */
export function useMarketSide(asked: string | null, enabled = true) {
  const vp = useVolumeProfile(enabled ? NIFTY : '', asked, 2)
  const sessions = vp.data?.sessions ?? []
  const session = sessions[sessions.length - 1]
  const before = sessions[sessions.length - 2]
  const day = session?.date ?? null
  const on = enabled && day != null

  // The recorder holds two contracts around an expiry: the one it recorded most of.
  const ask = { date: day, barMinutes: READ_EVERY, step: 100 }
  const first = useFootprint({ ...ask, securityId: null }, on)
  const busiest = first.data?.session === day ? [...first.data.contracts].sort((a, b) => b.rows - a.rows)[0] : undefined
  const other = busiest && busiest.securityId !== first.data?.securityId ? busiest.securityId : null
  const second = useFootprint({ ...ask, securityId: other }, enabled && other != null)
  const footprint = (other != null ? second : first).data
  const flow = useOptionFlow(on ? NIFTY : '', day, 5)

  const live = Boolean(vp.data?.live && session && !session.complete)
  const readings = useMemo(() => {
    if (!session) return []
    const p = before ? profile(before, 10) : null
    const delta = footprint?.session === session.date ? footprint.bars.map((b) => ({ m0: minuteOf(b.startUtc), buy: b.buy, sell: b.sell })) : []
    const oi =
      flow.data?.sessionDate === session.date
        ? flow.data.candles.flatMap((c) => (c.oiDelta == null ? [] : [{ m1: minuteOf(c.startUtc) + 5, oiDelta: c.oiDelta }]))
        : []
    const all = sideReadings(session, p, delta, oi)
    if (session.complete || !vp.data) return all
    // A minute still trading is not read.
    const now = minuteOf(vp.data.serverUtc)
    return all.filter((r) => r.minute <= now)
  }, [session, before, footprint, flow.data, vp.data])

  return { vp, session, day, live, readings, days: first.data?.sessions ?? (day ? [day] : []), latestDay: first.data?.sessions[0] ?? day }
}

/** The option chain as it stood at a reading; the live one for the newest reading of the latest day. */
export function useChainAt(day: string | null, latestDay: string | null, reading: SideReading | undefined, newest: boolean, enabled = true) {
  return useOptionChainView(enabled && day ? NIFTY : '', undefined, reading && day && !(newest && day === latestDay) ? utcAt(day, reading.minute) : undefined)
}
