/**
 * The Upstox connector's own section: is the day's sign-in accepted by Upstox,
 * and what the account holds. Read only: there is no order button here, and the
 * API has no order call for Upstox yet.
 */

import type { Provider } from '../../lib/types'
import { useUpstoxAccount, useUpstoxStatus } from '../../lib/queries'
import { formatDateTime, formatInr, formatInrSigned, formatNumber, formatPrice } from '../../lib/format'
import { Badge, EmptyState, InlineError, Panel } from '../../components/ui'
import { positionsPnl, upstoxStatusView } from '../../lib/upstox'

export function UpstoxPanel({ provider }: { provider: Provider }) {
  const connected = provider.session.isConnected
  const status = useUpstoxStatus(connected)
  const account = useUpstoxAccount()
  const view = upstoxStatusView(status.data, connected)
  const read = account.data

  return (
    <Panel title="Upstox account (read only)">
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
        <Badge tone={view.tone}>{view.label}</Badge>
        <span className="muted small">{view.detail}</span>
      </div>

      {status.data?.ok && (
        <div className="kv-grid" style={{ marginTop: 12 }}>
          <div>
            <span>Token ends</span>
            <span>{formatDateTime(status.data.expiresUtc)}</span>
          </div>
          <div>
            <span>Exchanges</span>
            <span className="mono">{status.data.profile.exchanges.join(', ') || '—'}</span>
          </div>
          <div>
            <span>Products</span>
            <span className="mono">{status.data.profile.products.join(', ') || '—'}</span>
          </div>
          <div>
            <span>Order types</span>
            <span className="mono">{status.data.profile.orderTypes.join(', ') || '—'}</span>
          </div>
        </div>
      )}
      {status.isError && <InlineError error={status.error} />}

      <p className="muted small" style={{ marginTop: 10 }}>
        Nothing is sent to Upstox from here: this reads the account the desk would trade in, so you can see it before
        any order path exists. Each read is four calls to Upstox, so it runs only when you press the button.
      </p>

      <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
        <button
          className="btn"
          onClick={() => account.mutate()}
          disabled={!connected || account.isPending}
          title={connected ? undefined : 'Connect Upstox first'}
        >
          {account.isPending ? 'Reading…' : 'Read account'}
        </button>
      </div>
      {account.isError && <InlineError error={account.error} />}

      {read && !read.ok && (
        <div className="alert alert--error" role="alert" style={{ marginTop: 12 }}>
          {read.error}
        </div>
      )}

      {read?.ok && (
        <>
          <p className="small-note muted" style={{ marginTop: 12 }}>
            Read {formatDateTime(read.readUtc)} for account {read.profile.userId}.
          </p>

          <h3 className="section-title" style={{ marginTop: 16 }}>Funds</h3>
          {read.funds ? (
            <div className="kv-grid">
              <div>
                <span>Available margin</span>
                <span>{formatInr(read.funds.availableMargin)}</span>
              </div>
              <div>
                <span>Used margin</span>
                <span>{formatInr(read.funds.usedMargin)}</span>
              </div>
              <div>
                <span>Pay-in today</span>
                <span>{formatInr(read.funds.payinAmount)}</span>
              </div>
              <div>
                <span>SPAN / exposure</span>
                <span>
                  {formatInr(read.funds.spanMargin)} / {formatInr(read.funds.exposureMargin)}
                </span>
              </div>
            </div>
          ) : (
            <EmptyState>{read.fundsNote ?? 'Upstox sent no funds.'}</EmptyState>
          )}

          <h3 className="section-title" style={{ marginTop: 16 }}>
            Positions{' '}
            {read.positions.length > 0 && (
              <span className="muted small">P&amp;L (Upstox's figure): {formatInrSigned(positionsPnl(read.positions))}</span>
            )}
          </h3>
          {read.positions.length === 0 ? (
            <EmptyState>No positions today.</EmptyState>
          ) : (
            <div className="tablewrap">
              <table className="table">
                <thead>
                  <tr>
                    <th>Symbol</th>
                    <th>Product</th>
                    <th className="num">Net qty</th>
                    <th className="num">Avg</th>
                    <th className="num">LTP</th>
                    <th className="num">P&amp;L</th>
                  </tr>
                </thead>
                <tbody>
                  {read.positions.map((p) => (
                    <tr key={`${p.instrumentToken}-${p.product}`}>
                      <td className="mono">{p.tradingSymbol || p.instrumentToken}</td>
                      <td>{p.product}</td>
                      <td className="num">{formatNumber(p.quantity)}</td>
                      <td className="num">{formatPrice(p.averagePrice)}</td>
                      <td className="num">{formatPrice(p.lastPrice)}</td>
                      <td className="num">{formatInrSigned(p.pnl)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <h3 className="section-title" style={{ marginTop: 16 }}>Holdings</h3>
          {read.holdings.length === 0 ? (
            <EmptyState>No holdings.</EmptyState>
          ) : (
            <div className="tablewrap">
              <table className="table">
                <thead>
                  <tr>
                    <th>Symbol</th>
                    <th className="num">Qty</th>
                    <th className="num">Avg</th>
                    <th className="num">LTP</th>
                    <th className="num">P&amp;L</th>
                  </tr>
                </thead>
                <tbody>
                  {read.holdings.map((h) => (
                    <tr key={h.instrumentToken || h.isin}>
                      <td className="mono">{h.tradingSymbol || h.isin}</td>
                      <td className="num">{formatNumber(h.quantity)}</td>
                      <td className="num">{formatPrice(h.averagePrice)}</td>
                      <td className="num">{formatPrice(h.lastPrice)}</td>
                      <td className="num">{formatInrSigned(h.pnl)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}
    </Panel>
  )
}
