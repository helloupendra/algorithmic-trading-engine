# Upstox connector

Upstox is here as a broker, so that the desk can one day trade live through it.
It is its own module: `Infrastructure/Providers/Upstox/` in the API and
`UpstoxController`. Nothing in the FYERS or Dhan code knows it exists.

The work comes in three parts:

1. **Sign-in and a read-only account.** This is part 1, built 2026-12-21.
2. **The order path.** Instruments, placing and cancelling limit orders, the
   order book, and one supervised test order. This is part 2, built 2026-12-21.
   It is **switched off** unless `UPSTOX_ORDERS_ENABLED=true`.
3. **Going live.** Routing a strategy's orders to Upstox behind the desk's risk
   checks, after a period in shadow. Not built. Until then no strategy can send
   an order to Upstox: only a person, through the test order on the console.

Every Upstox fact below comes from Upstox's API documentation, read on
2026-12-21. No call has been made to the live API yet.

## Status

| Piece | State |
| --- | --- |
| Daily sign-in (Connect → Upstox login → callback), bound to the administrator's browser | **Built** 2026-12-21 |
| Token end at 03:30 IST, with a "connect again" prompt from then on | **Built** |
| Read-only account: profile, funds, positions, holdings | **Built**: `GET /api/Upstox/status`, `GET /api/Upstox/account`, and a panel on the connector's page |
| Test API: app set up, today's token, and the profile from Upstox | **Built**: `GET /api/Upstox/test`, the "Test API" section |
| Connect with a pasted access token, checked with Upstox first | **Built**: `POST /api/Upstox/token` |
| Instrument list: the day's index options, read from Upstox's public files | **Built** (part 2) |
| Limit orders: place, cancel, order book, trades, find by tag | **Built** (part 2), off unless `UPSTOX_ORDERS_ENABLED=true` |
| A supervised test order from the console | **Built** (part 2) |
| Strategy orders routed to Upstox | Not built (part 3). The descriptor still says `Orders = false`. |

## Setting it up

1. Create an app in Upstox's developer console (https://account.upstox.com/developer/apps).
2. Set the app's redirect URL to `https://<domain>/api/upstox/callback`. The
   connector's page shows this URL as the suggested redirect, and it must match
   character for character.
3. Save the app's **API key** and **API secret** on the connector's page
   (System → Connectors → Upstox). They are kept encrypted like every
   connector's. You can set `UPSTOX_API_KEY` and `UPSTOX_API_SECRET` in the
   server's `.env` instead; the console wins when both are set.
4. Optional: set `UPSTOX_USER_ID` to the account's Upstox user id. A sign-in
   to any other account is then refused and nothing is saved.
5. Press **Connect**, sign in on Upstox, and you land back on the connector's
   page with "connected". If you made today's access token another way, paste
   it under **Connect with a token** instead.
6. Press **Test API**. It shows whether the key and secret are saved, whether
   there is a token for today, and the account's profile as Upstox answers it.

`UPSTOX_REDIRECT_URI` is needed only when the redirect is not
`https://openfno.com/api/upstox/callback`. `scripts/_gen_local_settings.py`
writes all four values into the `Upstox` section of `appsettings.Local.json`,
leaving out any that are unset. It writes the order settings (below) into
`Upstox:Orders` the same way.

## The daily sign-in

Upstox's flow is a standard authorization code flow:

1. **Connect** calls `GET /api/Providers/upstox/auth-url`. The API issues a
   state the same way it does for the FYERS sign-in: single use, at most ten
   minutes old, and tied by an HttpOnly cookie to the administrator and the
   browser that pressed Connect.
2. The API returns Upstox's login dialog,
   `https://api.upstox.com/v2/login/authorization/dialog?response_type=code&client_id=…&redirect_uri=…&state=…`.
3. Upstox redirects to `/api/upstox/callback?code=…&state=…`. The callback
   checks the state and the cookie **before** anything else. A missing, unknown,
   spent or expired state, a state started in another browser, or a state
   started for another connector is refused, and the code is never exchanged.
4. The code is exchanged once (`POST /v2/login/authorization/token`, form-encoded,
   with the API key and secret). The access token is saved as the connector's
   session under the key `upstox`, encrypted like every session.

The connector goes through `IStatefulProviderLoginFlow`, not `IBrokerProvider`.
The broker registry resolves a single broker, and the FYERS sign-in depends on
that, so a second registered broker would break it. Part 2 adds Upstox's orders
through an interface of its own and leaves that registry alone.

**Connect with a token.** An access token made outside Connect can be pasted
in the Test API section. The API first asks Upstox whose it is
(`GET /v2/user/profile` with that token), and saves it as the day's session only
if Upstox accepts it and it belongs to the pinned account (`UPSTOX_USER_ID`),
when one is pinned. A token Upstox refuses is not saved and leaves the current
session alone. The token is never shown again, never logged, and never part of
an answer. The page takes it in a password field. A leading `Bearer ` is
dropped. Text with spaces or line breaks inside, or under 20 characters, is
refused before any call.

**Token life.** Upstox issues no refresh token. A token works until **03:30 IST
the next morning**, whatever time it was issued. One issued at 02:00 ends at
03:30 the same night. From 03:30 the connector reads "not connected", and an
operator presses Connect again.

**A token Upstox refuses early** (HTTP 401 or `UDAPI100050`) is blanked in the
session store, so every page asks for Connect rather than retrying a dead token.
Changing the app's static IP at Upstox is one way to end a token early.

**No alarm while it delivers nothing.** The desk's connector pill lists Upstox,
but it does not count it and never turns red over an Upstox sign-in. A connector
with no data and no orders feeds the desk nothing, so missing its sign-in is not
a fault. That changes by itself once `Orders` becomes true in part 3, when a
strategy can route to Upstox. The morning checkup and the pager watch only
FYERS and Dhan.

## Reading the account

All admin only. Nothing on these routes can send an order.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/upstox/callback` | Upstox's redirect (open to the browser, checked by state + cookie) |
| GET | `/api/Upstox/status` | whether Upstox accepts the token, until when, and what the account may trade (exchanges, products, order types) |
| GET | `/api/Upstox/account` | funds, positions and holdings, read now |
| GET | `/api/Upstox/test` | the Test API: app set up, today's token, and the full profile, read now |
| POST | `/api/Upstox/token` | connects with a pasted access token, after Upstox accepts it |

The answers mask the user id ("••••34"). Only the Test API and a pasted token's
answer carry the account holder's name and a masked email ("so•••@example.com"),
so the operator can see it is the right account. No answer carries the full
email. These routes answer `200` with `ok: false` and the reason when Upstox
refuses or cannot be reached: the problem is the answer. `authFailure: true`
means press Connect.

The account read makes four calls:

* `GET /v2/user/profile`
* `GET /v2/user/get-funds-and-margin`, reading the `equity` block. Since
  19 Jul 2025 that block carries every segment.
* `GET /v2/portfolio/short-term-positions`
* `GET /v2/portfolio/long-term-holdings`

Upstox serves no funds from 00:00 to 05:30 IST (`UDAPI100072`). In that window
the read still returns positions and holdings, with a note saying why funds are
missing. The console reads the account only when **Read account** is pressed,
never on a timer. The status check runs once a minute while the page is open.
Upstox allows 50 requests a second and 500 a minute on these APIs.

`UpstoxConnectorTests` keeps the account client read only. It fails if
`UpstoxApiClient.cs` names an order, trade, GTT, convert or exit call, or uses
any method other than GET. It also fails if any file in the folder other than
`UpstoxOrderClient.cs` names an order-placing path.

## Orders (part 2)

`UpstoxOrderClient` is the only code that sends an order. Every order passes
`UpstoxOrderGuard` first, and the guard holds the owner's rules in one place:

* **Switched off by default.** With `Orders.Enabled` false nothing is sent:
  the client stops before it reads a token or the instrument list.
* **Limit orders only**, at a price above zero on the contract's tick. A test
  fails if the client's source names `MARKET`, `SL` or `SL-M`. Upstox refuses
  market orders from an API app anyway (`UDAPI1158`).
* **Index options only**: NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX and
  BANKEX calls and puts. Never a future, never a stock.
* **Whole lots, 1 to `MaxLots`** (default 2), and never above the exchange's
  freeze quantity. Upstox takes the quantity in units, so 2 NIFTY lots go as
  130.
* **A SELL only closes a long.** Before a sell the client reads the account's
  positions and refuses to sell more than it holds in that contract. The owner
  buys options and never sells them short.
* **At most `MaxOrdersPerDay`** (default 40) in an IST day, counted before
  each order is sent. The count lives in memory, so a restart starts it again.
* **Never retried.** If the request leaves and no answer comes back, the order
  may or may not be at Upstox. The client raises `UpstoxOrderUnknownException`
  with the order's tag and does not send it again. Every order carries a tag
  (`ofno-` and 12 hex characters), and `FindByTagAsync` finds it from
  `GET /v2/order/history?tag=`.
* **Cancel always works**, with orders on or off: it only takes risk away.

Orders go to Upstox's order host, `https://api-hft.upstox.com`:
`POST /v3/order/place` and `DELETE /v3/order/cancel?order_id=`. Orders are
read back from `https://api.upstox.com`: `GET /v2/order/details`,
`/v2/order/history`, `/v2/order/retrieve-all` and
`/v2/order/trades/get-trades-for-day`. Upstox takes orders from 05:30 to 24:00
IST (`UDAPI100074` outside that), and at most 10 a second, 500 a minute and
2000 in 30 minutes.

**The instrument list.** An order names Upstox's `instrument_key`
(`NSE_FO|36708`), not the desk's symbol. `UpstoxInstruments` reads Upstox's
public `NSE.json.gz` and `BSE.json.gz` on the first order of the day, keeps only
the index options, and reads them again after 06:30 IST the next day (Upstox
rebuilds the files about 06:00). A weekly desk symbol
(`NSE:NIFTY26D2226000CE`) must match an expiry exactly. A monthly one
(`NSE:NIFTY26DEC26000CE`) takes the last expiry in its month. A `BSE:` symbol
looks in `BSE_FO`.

**Settings** (`Upstox:Orders` in `appsettings`, or the server's `.env`):

| `.env` | Setting | Default | Meaning |
| --- | --- | --- | --- |
| `UPSTOX_ORDERS_ENABLED` | `Enabled` | `false` | `true` lets orders be sent. Anything else leaves them off. |
| `UPSTOX_ORDER_PRODUCT` | `Product` | `I` | `I` intraday (Upstox squares it off near the close if the desk has not) or `D` delivery. |
| `UPSTOX_ORDER_MAX_LOTS` | `MaxLots` | `2` | The most lots in one order. |
| `UPSTOX_ALGO_NAME` | `AlgoName` | empty | Sent as `X-Algo-Name` only when set. See below. |
| (none) | `MaxOrdersPerDay` | `40` | The most orders in an IST day. |

### Routes

All admin only.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/Upstox/orders/readiness` | whether orders are on, signed in, the rules, today's count. Makes no call to Upstox. |
| GET | `/api/Upstox/instruments/resolve?symbol=` | the Upstox contract a desk symbol maps to (key, lot size, tick, freeze, expiry) |
| GET | `/api/Upstox/orders` | today's orders and trades, read now |
| POST | `/api/Upstox/orders/{orderId}/cancel` | cancels one open order |
| POST | `/api/Upstox/orders/test` | the test order, below |

### The test order

The test order proves the whole path with one real order while someone watches.
On the connector's page an operator gives an option symbol and a limit price,
and types `SEND A REAL ORDER`. The API then:

1. places a limit **BUY of one lot** at that price;
2. waits two seconds and reads the order;
3. if it is still open, cancels it, waits a second and reads it again;
4. reports each step, the tag and the final status.

Choose a price well below the option's current price so the order rests
unfilled and is cancelled. At or above the offer it fills, the account then
holds that lot, and the answer says so: sell it yourself on Upstox. The test
order is the only way part 2 sends an order.

## What the owner sets up at Upstox

* **F&O enabled** on the account. The status panel warns when `NFO` is not
  among the account's exchanges.
* **A static IP.** Since 1 Apr 2026, SEBI's rules for retail algo trading say
  order APIs accept calls only from the IP registered on the app. Register the
  desk's IP as the primary IP, and keep that IP reserved (static) at the cloud
  provider. A call from any other IP is refused (`UDAPI1154`). Upstox ends the
  current token when the registered IP changes, so connect again after.
* **No algo name is needed** for a regular algo. `X-Algo-Name` is for an algo
  the exchange has approved and Upstox has listed on the app. Upstox refuses a
  name it does not list (`UDAPI1156`), so leave `UPSTOX_ALGO_NAME` empty unless
  that applies. (An earlier version of this page said to set one; that was
  wrong.) Above ten orders a second an exchange algo id is required, which the
  desk never reaches.
* Upstox accepts only limit orders from an API app under these rules. Every
  desk order to Upstox is a limit order.
