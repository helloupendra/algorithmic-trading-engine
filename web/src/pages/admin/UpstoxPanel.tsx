/**
 * The Upstox connector's own sections: the Test API (and a pasted token), the
 * account read only, and the orders, which stay off unless switched on in the
 * server's .env and send nothing without a person's typed confirmation.
 */

import { useState } from 'react'
import type { Provider } from '../../lib/types'
import {
  useUpstoxAccount,
  useUpstoxCancelOrder,
  useUpstoxContractCheck,
  useUpstoxOrderBook,
  useUpstoxOrderReadiness,
  useUpstoxSaveToken,
  useUpstoxStatus,
  useUpstoxTest,
  useUpstoxTestOrder,
} from '../../lib/queries'
import { formatDateTime, formatInr, formatInrSigned, formatNumber, formatPrice } from '../../lib/format'
import { Advanced, Badge, EmptyState, InlineError, Panel } from '../../components/ui'
import { canSendTestOrder, looksLikeToken, positionsPnl, upstoxStatusView, yesNo } from '../../lib/upstox'
import type { UpstoxProfileCard } from '../../lib/upstox'
import { typedContract, upstoxListText } from '../../lib/liveReady'
import type { ContractCheck } from '../../lib/liveReady'
import { withoutServerNames } from '../../lib/plainWords'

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
        Nothing is sent to Upstox from here: this reads the account the desk would trade in, so you can check it before an order goes. Each read is four calls to Upstox, so it runs only when you press the button.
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

/**
 * Upstox orders: whether they could be sent and under which rules, today's
 * orders with a Cancel on each open one, and the one supervised test order.
 * Nothing here sends an order unless a person types the confirmation words.
 */
export function UpstoxOrdersPanel({ provider }: { provider: Provider }) {
  const connected = provider.session.isConnected
  const readiness = useUpstoxOrderReadiness()
  const book = useUpstoxOrderBook()
  const test = useUpstoxTestOrder()
  const cancel = useUpstoxCancelOrder()
  const [symbol, setSymbol] = useState('')
  const [price, setPrice] = useState('')
  const [confirm, setConfirm] = useState('')
  const r = readiness.data
  const read = book.data
  const result = test.data

  return (
    <Panel title="Upstox orders">
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}>
        <Badge tone={r?.enabled ? 'warn' : 'neutral'}>{r ? (r.enabled ? 'Orders ON' : 'Orders OFF') : 'Checking…'}</Badge>
        <span className="muted small">
          {r
            ? r.enabled
              ? 'Real orders can be sent to Upstox under the rules below.'
              : 'Nothing can be sent to Upstox. Orders are switched on on the server, not from this page.'
            : ''}
        </span>
      </div>
      {readiness.isError && <InlineError error={readiness.error} />}
      {r && !r.enabled && (
        <Advanced>
          <code>UPSTOX_ORDERS_ENABLED=true</code> in the server's <code>.env</code>, then a restart of the API.
        </Advanced>
      )}

      {r && (
        <div className="kv-grid" style={{ marginTop: 12 }}>
          <div>
            <span>Rules</span>
            <span>
              Limit orders on index options only · up to {r.maxLots} lots · a SELL only closes a long · product {r.product}
            </span>
          </div>
          <div>
            <span>Placed today</span>
            <span>
              {r.placedToday} of {r.maxOrdersPerDay}
            </span>
          </div>
          <div>
            <span>Algo name</span>
            <span>{r.algoNameSet ? 'set' : 'not set (not needed for a regular algo)'}</span>
          </div>
          <div>
            <span>Upstox contract list</span>
            <span>{upstoxListText(r)}. Orders use this list.</span>
          </div>
        </div>
      )}

      <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
        <button className="btn" onClick={() => book.mutate()} disabled={!connected || book.isPending}>
          {book.isPending ? 'Reading…' : "Read today's orders"}
        </button>
      </div>
      {book.isError && <InlineError error={book.error} />}
      {read && !read.ok && (
        <div className="alert alert--error" role="alert" style={{ marginTop: 12 }}>
          {read.error}
        </div>
      )}
      {read?.ok &&
        (read.orders.length === 0 ? (
          <EmptyState>No orders today.</EmptyState>
        ) : (
          <div className="tablewrap" style={{ marginTop: 12 }}>
            <table className="table">
              <thead>
                <tr>
                  <th>Time</th>
                  <th>Symbol</th>
                  <th>Side</th>
                  <th className="num">Qty</th>
                  <th className="num">Price</th>
                  <th className="num">Filled</th>
                  <th>Status</th>
                  <th />
                </tr>
              </thead>
              <tbody>
                {read.orders.map((o) => (
                  <tr key={o.orderId}>
                    <td className="mono small">{o.orderTimestamp}</td>
                    <td className="mono">{o.tradingSymbol}</td>
                    <td>{o.transactionType}</td>
                    <td className="num">{formatNumber(o.quantity)}</td>
                    <td className="num">{formatPrice(o.price)}</td>
                    <td className="num">{formatNumber(o.filledQuantity)}</td>
                    <td title={o.statusMessage}>{o.status}</td>
                    <td>
                      {!o.isFinal && (
                        <button
                          className="btn btn--ghost btn--sm"
                          disabled={cancel.isPending}
                          onClick={() => cancel.mutate(o.orderId, { onSettled: () => book.mutate() })}
                        >
                          Cancel
                        </button>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ))}
      {cancel.data && (
        <p className="small-note muted">{cancel.data.ok ? cancel.data.message : cancel.data.error}</p>
      )}
      {cancel.isError && <InlineError error={cancel.error} />}

      <h3 className="section-title" style={{ marginTop: 16 }}>
        Test order
      </h3>
      <p className="muted small">
        One real limit BUY of one lot, cancelled at once. Pick a price well below the option's current price so it
        rests unfilled. At or above the offer it fills, and the account then holds that lot. Use a symbol in the desk's
        form, e.g. NSE:NIFTY26D2226000CE (weekly) or NSE:NIFTY26DEC26000CE (monthly).
      </p>
      <form
        className="form-row"
        onSubmit={(e) => {
          e.preventDefault()
          if (canSendTestOrder(r, symbol, price, confirm))
            test.mutate({ symbol: symbol.trim(), limitPrice: Number(price), confirm: confirm.trim() })
        }}
      >
        <div className="field">
          <label className="field__label" htmlFor="upx-symbol">
            Option symbol
          </label>
          <input
            id="upx-symbol"
            className="field__input mono"
            placeholder="NSE:NIFTY26D2226000CE"
            value={symbol}
            onChange={(e) => setSymbol(e.target.value)}
            autoComplete="off"
          />
        </div>
        <div className="field">
          <label className="field__label" htmlFor="upx-price">
            Limit price (₹)
          </label>
          <input
            id="upx-price"
            className="field__input"
            inputMode="decimal"
            value={price}
            onChange={(e) => setPrice(e.target.value)}
            autoComplete="off"
          />
        </div>
        <div className="field">
          <label className="field__label" htmlFor="upx-confirm">
            Type {r?.testConfirmation ?? 'the confirmation'}
          </label>
          <input
            id="upx-confirm"
            className="field__input"
            value={confirm}
            onChange={(e) => setConfirm(e.target.value)}
            autoComplete="off"
          />
        </div>
        <button className="btn btn--danger" disabled={test.isPending || !canSendTestOrder(r, symbol, price, confirm)}>
          {test.isPending ? 'Sending…' : 'Send test order'}
        </button>
      </form>
      {test.isError && <InlineError error={test.error} />}
      {result && (
        <div className={`alert ${result.ok ? 'alert--success' : 'alert--error'}`} role="status" style={{ marginTop: 12 }}>
          {result.error && <div>{result.error}</div>}
          <ol style={{ margin: '6px 0 0', paddingLeft: 18 }}>
            {result.steps.map((s, i) => (
              <li key={i}>{s}</li>
            ))}
          </ol>
        </div>
      )}
    </Panel>
  )
}

/** The profile Upstox answered with, as label/value rows. */
export function UpstoxProfileRows({ profile }: { profile: UpstoxProfileCard }) {
  const rows: Array<[string, string]> = [
    ['Name', profile.userName || '—'],
    ['User id', profile.userId || '—'],
    ['Email', profile.email || '—'],
    ['Broker', profile.broker || '—'],
    ['Account type', profile.userType || '—'],
    ['Active', yesNo(profile.isActive)],
    ['POA', yesNo(profile.poa)],
    ['DDPI', yesNo(profile.ddpi)],
    ['Exchanges', profile.exchanges.join(', ') || '—'],
    ['Products', profile.products.join(', ') || '—'],
    ['Order types', profile.orderTypes.join(', ') || '—'],
  ]
  return (
    <div className="kv-grid" style={{ marginTop: 12 }}>
      {rows.map(([label, value]) => (
        <div key={label}>
          <span>{label}</span>
          <span>{value}</span>
        </div>
      ))}
    </div>
  )
}

/** One contract as Upstox lists it: the key an order would carry, and what that key is. */
export function UpstoxContractRow({ check }: { check: ContractCheck }) {
  const c = check.contract
  return (
    <li style={{ display: 'flex', gap: 8, alignItems: 'baseline', flexWrap: 'wrap', marginBottom: 6 }}>
      <Badge tone={check.ok ? 'pos' : 'neg'}>{check.ok ? 'OK' : 'Problem'}</Badge>
      <span>
        <span className="mono">{check.symbol}</span> → <strong>{check.text}</strong>
        {c && (
          <>
            {' '}
            · Upstox key <span className="mono">{c.instrumentKey}</span> · expiry {c.expiry.slice(0, 10)} · lot {c.lotSize} · tick ₹{c.tickSize}
          </>
        )}
      </span>
    </li>
  )
}

/**
 * Test API: checks the app's key and secret and today's token, then reads the
 * account's profile from Upstox, and shows which Upstox contract an order for
 * NIFTY's at-the-money CE and PE would name. Also takes an access token made outside
 * Connect: the API asks Upstox whose it is before saving it.
 */
export function UpstoxTestPanel() {
  const test = useUpstoxTest()
  const contracts = useUpstoxContractCheck()
  const saveToken = useUpstoxSaveToken()
  const [token, setToken] = useState('')
  const [symbol, setSymbol] = useState('')
  const typed = typedContract(symbol)
  const report = test.data
  const saved = saveToken.data

  return (
    <Panel title="Test API">
      <p className="muted small">
        Checks that the Upstox app's key and secret are saved and that there is a token for today, then asks Upstox for
        the account's profile, and finds NIFTY's at-the-money CE and PE in Upstox's contract list. It reads only: nothing is
        changed and no order is sent.
      </p>
      <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
        <button
          className="btn btn--primary"
          onClick={() => {
            test.mutate()
            contracts.mutate(null)
          }}
          disabled={test.isPending}
        >
          {test.isPending ? 'Testing…' : 'Test API'}
        </button>
      </div>
      {test.isError && <InlineError error={test.error} />}

      {report && (
        <>
          <ul className="small" style={{ listStyle: 'none', padding: 0, margin: '12px 0 0' }}>
            {report.steps.map((s) => (
              <li key={s.step} style={{ display: 'flex', gap: 8, alignItems: 'baseline', marginBottom: 6 }}>
                <Badge tone={s.ok ? 'pos' : 'neg'}>{s.ok ? 'OK' : 'Problem'}</Badge>
                <span>
                  <strong>{s.step}</strong>: {withoutServerNames(s.detail)}
                </span>
              </li>
            ))}
          </ul>
          {report.profile && (
            <>
              <p className="small-note muted" style={{ marginTop: 8 }}>
                Profile read {formatDateTime(report.checkedUtc)}. Token valid until {formatDateTime(report.expiresUtc)}.
              </p>
              <UpstoxProfileRows profile={report.profile} />
            </>
          )}
        </>
      )}

      <h3 className="section-title" style={{ marginTop: 16 }}>
        Contract check
      </h3>
      <p className="muted small">
        Which Upstox contract an order would name. Test API checks NIFTY's at-the-money CE and PE; type another in the desk's
        form, e.g. NSE:NIFTY2710525300CE (weekly) or NSE:NIFTY27JAN25300CE (monthly).
      </p>
      <form
        className="form-row"
        onSubmit={(e) => {
          e.preventDefault()
          if (typed) contracts.mutate([typed])
        }}
      >
        <div className="field">
          <label className="field__label" htmlFor="upx-contract">
            Option symbol
          </label>
          <input
            id="upx-contract"
            className="field__input mono"
            value={symbol}
            onChange={(e) => setSymbol(e.target.value)}
            autoComplete="off"
            spellCheck={false}
          />
        </div>
        <button className="btn" disabled={contracts.isPending || !typed}>
          {contracts.isPending ? 'Checking…' : 'Check contract'}
        </button>
      </form>
      {contracts.isError && <InlineError error={contracts.error} />}
      {contracts.data && (
        <ul className="small" style={{ listStyle: 'none', padding: 0, margin: '12px 0 0' }} role="status">
          {contracts.data.map((c) => (
            <UpstoxContractRow key={c.symbol} check={c} />
          ))}
        </ul>
      )}

      <h3 className="section-title" style={{ marginTop: 16 }}>
        Connect with a token
      </h3>
      <p className="muted small">
        Made today's access token yourself, outside Connect? Paste it here. The desk asks Upstox whose it is and saves it
        only if Upstox accepts it. Every Upstox token ends at 03:30 IST.
      </p>
      <form
        className="form-row"
        onSubmit={(e) => {
          e.preventDefault()
          if (looksLikeToken(token)) saveToken.mutate(token.trim(), { onSuccess: (r) => r.ok && setToken('') })
        }}
      >
        <div className="field">
          <label className="field__label" htmlFor="upx-token">
            Access token
          </label>
          <input
            id="upx-token"
            className="field__input mono"
            type="password"
            value={token}
            onChange={(e) => setToken(e.target.value)}
            autoComplete="off"
            spellCheck={false}
          />
        </div>
        <button className="btn" disabled={saveToken.isPending || !looksLikeToken(token)}>
          {saveToken.isPending ? 'Checking…' : 'Check and save'}
        </button>
      </form>
      {saveToken.isError && <InlineError error={saveToken.error} />}
      {saved && !saved.ok && (
        <div className="alert alert--error" role="alert" style={{ marginTop: 12 }}>
          {saved.error}
        </div>
      )}
      {saved?.ok && (
        <>
          <div className="alert alert--success" role="status" style={{ marginTop: 12 }}>
            Saved. Upstox accepted the token for {saved.profile.userName || saved.profile.userId}; it is valid until{' '}
            {formatDateTime(saved.expiresUtc)}.
          </div>
          <UpstoxProfileRows profile={saved.profile} />
        </>
      )}
    </Panel>
  )
}
