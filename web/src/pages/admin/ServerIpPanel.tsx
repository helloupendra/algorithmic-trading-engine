/**
 * System → Connectors: the server's public IP, the address every broker sees when
 * this server calls it, and so the one to register as an app's static IP. Beside
 * it, the static IPs the broker settings name and whether each matches.
 * Owner, 22 Dec 2026: "system mai ek section ... jaha static ip dkh saku mai server ki".
 */
import { useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { api } from '../../lib/api'
import { formatAge } from '../../lib/format'
import { useServerIp } from '../../lib/queries'
import { agreementLine, registeredLine, type ServerIpReport } from '../../lib/system'
import { Advanced, Badge, InlineError, Panel, WaitText } from '../../components/ui'
import { CopyButton } from '../ai/parts'

export function ServerIpPanel() {
  const query = useServerIp()
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)

  const refresh = async () => {
    setBusy(true)
    setError(null)
    try {
      const fresh = await api.get<ServerIpReport>('/api/System/server-ip?refresh=true')
      qc.setQueryData(['system', 'server-ip'], fresh)
    } catch (e) {
      setError(e)
    } finally {
      setBusy(false)
    }
  }

  const report = query.data
  return (
    <Panel
      title="Server IP"
      actions={
        <button type="button" className="btn btn--ghost btn--sm" onClick={() => void refresh()} disabled={busy || query.isLoading}>
          {busy ? 'Checking…' : 'Check again'}
        </button>
      }
    >
      <p className="muted" style={{ marginTop: 0 }}>
        The address this server calls brokers from. Register it as the static IP on a broker app that asks for one:
        Angel One's SmartAPI is one.
      </p>
      {query.isLoading && <p className="muted" role="status"><WaitText label="Asking…" /></p>}
      {query.isError && <InlineError error={query.error} />}
      {error != null && <InlineError error={error} />}
      {report && (
        <>
          <div style={{ display: 'flex', alignItems: 'center', gap: 12, flexWrap: 'wrap' }}>
            <span className="mono" style={{ fontSize: '1.6rem', fontWeight: 600 }} data-testid="server-ip">
              {report.ip ?? 'not known'}
            </span>
            {report.ip && <CopyButton text={report.ip} label="Copy" className="btn btn--ghost btn--sm" />}
          </div>
          <p className="muted" style={{ marginBottom: 12 }}>
            {agreementLine(report)} · checked {formatAge(report.checkedUtc)}
          </p>
          {/* A line to each broker: its state is a sentence long when something is wrong, too long for a grid cell. */}
          <div className="reg-ips">
            {report.registered.map((row) => {
              const line = registeredLine(row, report.ip)
              return (
                <div key={row.setting} className="reg-ips__row">
                  <span>{row.name}</span>
                  {row.ip && <span className="mono">{row.ip}</span>}
                  <Badge tone={line.tone}>{line.text}</Badge>
                  {line.help && <span className="reg-ips__help">{line.help}</span>}
                </div>
              )
            })}
          </div>
          <Advanced>
            Saved in the server's <code>.env</code>: <span className="mono">{report.registered.map((row) => row.setting).join(', ')}</span>.
          </Advanced>
        </>
      )}
    </Panel>
  )
}
