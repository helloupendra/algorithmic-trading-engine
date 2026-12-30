/**
 * Under the volume profile chart: the support and resistance zones as a ladder
 * around the price, and in words how to read them, what they are now and what
 * that means. The bands on the chart are the same zones.
 */
import { price0, price2 } from '../../../lib/volumeProfile'
import { awayText, isResistance, istStamp, windowText, zoneFacts, zoneMeaning, zoneRange, type VolumeZone, type VolumeZones } from '../../../lib/volumeZones'

export function VolumeZonesSection({ data, pending, error }: { data: VolumeZones | undefined; pending: boolean; error: string | null }) {
  return (
    <section className="vp__zones" aria-label="Support and resistance zones">
      <h2>
        Support and resistance zones
        {data?.asOfUtc && (
          <span className="muted vp__h2-sub">
            {' '}
            · {windowText(data)} · as of {istStamp(data.asOfUtc)}
          </span>
        )}
      </h2>
      {error && !data ? (
        <p className="vp__note">Could not read the zones: {error}</p>
      ) : !data ? (
        <p className="vp__note">{pending ? 'Reading the zones…' : 'No zones were read.'}</p>
      ) : data.reason ? (
        <p className="vp__note">{data.reason}</p>
      ) : (
        <>
          <Ladder data={data} />
          <div className="vp__zones-words">
            <div className="vp__card">
              <h3>How to read it</h3>
              <ul className="vp__say">
                <li>A zone is a price area where much of the window&apos;s volume traded. R1 to R5 lie above the price, S1 to S5 below; 1 is the nearest.</li>
                <li>Strength: how much its busiest row traded against the busiest row of all (the POC, 100%). Under 45% it is not shown; five a side at most.</li>
                <li>Thickness: the rows around its busiest one that hold at least three quarters as much.</li>
                <li>Thin area: rows with under a quarter of the POC&apos;s volume. Many expect price to cross these quickly; we have not tested that.</li>
              </ul>
            </div>
            <div className="vp__card">
              <h3>The facts</h3>
              <ul className="vp__say">
                {zoneFacts(data).map((s) => (
                  <li key={s}>{s}</li>
                ))}
              </ul>
            </div>
            <div className="vp__card">
              <h3>What it means</h3>
              <ul className="vp__say">
                {zoneMeaning(data).map((s) => (
                  <li key={s}>{s}</li>
                ))}
              </ul>
            </div>
          </div>
        </>
      )}
    </section>
  )
}

function Ladder({ data }: { data: VolumeZones }) {
  const index = (v: number) => (data.basis != null ? price0(v - data.basis) : '–')
  const up = data.zones.filter(isResistance)
  const down = data.zones.filter((z) => !isResistance(z))
  const row = (z: VolumeZone) => (
    <tr key={z.label}>
      <th scope="row">
        <span className={`vp__zone-tag ${isResistance(z) ? 'vp__zone-tag--r' : 'vp__zone-tag--s'}`}>{z.label}</span>
      </th>
      <td>{zoneRange(z)}</td>
      <td>
        ≈ {index(z.low)}–{index(z.high)}
      </td>
      <td>
        <span className="vp__strength">
          <span className="vp__strength-bar" aria-hidden="true">
            <span style={{ width: `${z.strength}%` }} />
          </span>
          {z.strength}%
        </span>
      </td>
      <td>{price0(z.thickness)} points</td>
      <td>{awayText(z)}</td>
    </tr>
  )
  const none = (side: string) => (
    <tr className="vp__zones-none">
      <td colSpan={6}>No zone {side} the price in this window</td>
    </tr>
  )
  return (
    <div className="vp__zones-scroll">
      <table className="vp__levels vp__zones-table">
        <thead>
          <tr>
            <th>Zone</th>
            <th>Price (futures)</th>
            <th title="Futures price minus the day's premium">Index</th>
            <th>Strength (% of POC)</th>
            <th>Thickness</th>
            <th>From the price</th>
          </tr>
        </thead>
        <tbody>
          {up.length ? up.map(row) : none('above')}
          <tr className="vp__zones-now">
            <th scope="row">Price</th>
            <td>{data.price != null ? price2(data.price) : '–'}</td>
            <td>≈ {data.price != null ? index(data.price) : '–'}</td>
            <td colSpan={3} />
          </tr>
          {down.length ? down.map(row) : none('below')}
        </tbody>
      </table>
      {data.gaps.length > 0 && (
        <p className="vp__small">
          Thin areas near the price (hatched on the chart): {data.gaps.map((g) => `${zoneRange(g)}${g.inside ? ' (price is in it)' : ''}`).join(' · ')}.
        </p>
      )}
    </div>
  )
}
