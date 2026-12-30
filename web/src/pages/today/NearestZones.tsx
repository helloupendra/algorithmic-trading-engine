/**
 * The nearest volume zone above NIFTY's future and the nearest below, on Today:
 * the same zones as Markets → Volume profile (the last 360 candles of 5 minutes),
 * each with its strength. For looking at; no script reads them.
 */
import { Link } from 'react-router-dom'
import { IconLayers } from '../../components/icons'
import { Panel } from '../../components/ui'
import { useMarketSession, useVolumeZones } from '../../lib/queries'
import { price0 } from '../../lib/volumeProfile'
import { awayText, istStamp, nearestZones, noZoneText, zoneRange, type VolumeZone, type VolumeZones } from '../../lib/volumeZones'
import { errorText } from '../ai/common'

export function NearestZones() {
  const open = useMarketSession('NSE', 'FO').data?.isMarketOpen ?? false
  const zones = useVolumeZones({ underlying: 'NIFTY', day: null, symbol: null, at: null, mode: 'fixed', timeframe: 5 }, { enabled: true, live: open })
  const v = zones.data
  return (
    <Panel
      className="tdy-zones"
      title={
        <>
          <IconLayers /> Nearest support and resistance{' '}
          {v?.asOfUtc && v.price != null && (
            <span className="faint ai-title-note">
              NIFTY future {price0(v.price)}, {istStamp(v.asOfUtc)}
            </span>
          )}
        </>
      }
      actions={
        <Link className="btn btn--sm btn--ghost" to="/markets/volume-profile">
          Volume profile →
        </Link>
      }
    >
      {!v ? (
        <p className="tdy-none">{zones.isError ? `The zones could not be read: ${errorText(zones.error)}` : 'Reading the zones…'}</p>
      ) : v.reason ? (
        <p className="tdy-none">{v.reason}</p>
      ) : (
        <>
          <div className="tdy-zones__pair">
            <Side v={v} zone={nearestZones(v).above} up />
            <Side v={v} zone={nearestZones(v).below} up={false} />
          </div>
          <p className="small-note tdy-flush">Where the most traded in the last {v.candles} candles of 5 minutes. For looking at only: not tested, and no script uses it.</p>
        </>
      )}
    </Panel>
  )
}

function Side({ v, zone, up }: { v: VolumeZones; zone: VolumeZone | null; up: boolean }) {
  return (
    <div className="tdy-zones__side">
      <span className={`tdy-zones__name ${up ? 'neg' : 'pos'}`}>{up ? 'Resistance' : 'Support'}{zone && ` ${zone.label}`}</span>
      {zone ? (
        <>
          <span className="num tdy-strong">{zoneRange(zone)}</span>
          <span className="muted">
            {zone.inside ? awayText(zone) : `${awayText(zone)} ${up ? 'up' : 'down'}`} · strength {zone.strength}% of the POC
          </span>
        </>
      ) : (
        <span className="muted">{noZoneText(v, up)}</span>
      )}
    </div>
  )
}
