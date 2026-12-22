# Upstox connector

Upstox is here as a broker, so that the desk can one day trade live through it.
It is its own module: `Infrastructure/Providers/Upstox/` in the API and
`UpstoxController`. Nothing in the FYERS or Dhan code knows it exists.

The work comes in three parts:

1. **Sign-in and a read-only account.** This is part 1, built 2026-12-21.
2. **The order path.** Instruments, placing and cancelling limit orders, and
   the static IP and algo name that SEBI's rules require. Not built.
3. **Going live.** Routing a strategy's orders to Upstox behind the desk's risk
   checks, after a period in shadow. Not built.

Every Upstox fact below comes from Upstox's API documentation, read on
2026-12-21. No call has been made to the live API yet.

## Status

| Piece | State |
| --- | --- |
| Daily sign-in (Connect → Upstox login → callback), bound to the administrator's browser | **Built** 2026-12-21 |
| Token end at 03:30 IST, with a "connect again" prompt from then on | **Built** |
| Read-only account: profile, funds, positions, holdings | **Built**: `GET /api/Upstox/status`, `GET /api/Upstox/account`, and a panel on the connector's page |
| Instrument import (`instrument_key` such as `NSE_FO\|36708`) | Not built (part 2) |
| Orders | Not built (part 2). The descriptor says `Orders = false`. |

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
   page with "connected".

`UPSTOX_REDIRECT_URI` is needed only when the redirect is not
`https://openfno.com/api/upstox/callback`. `scripts/_gen_local_settings.py`
writes all four values into the `Upstox` section of `appsettings.Local.json`,
leaving out any that are unset.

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
a fault. That changes by itself once `Orders` becomes true in part 2. The
morning checkup and the pager watch only FYERS and Dhan.

## Reading the account

All admin only. Nothing on these routes can send an order.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/upstox/callback` | Upstox's redirect (open to the browser, checked by state + cookie) |
| GET | `/api/Upstox/status` | whether Upstox accepts the token, until when, and what the account may trade (exchanges, products, order types) |
| GET | `/api/Upstox/account` | funds, positions and holdings, read now |

The answers mask the user id ("••••34") and never include the account's name or
email. Both routes answer `200` with `ok: false` and the reason when Upstox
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
any method other than GET. It also fails if any file in the folder names an
order-placing path before part 2.

## Before part 2: what the owner sets up at Upstox

* **F&O enabled** on the account. The status panel warns when `NFO` is not
  among the account's exchanges.
* **A static IP.** Since 1 Apr 2026, SEBI's rules for retail algo trading say
  order APIs accept calls only from the IP registered on the app. Register the
  desk's IP as the primary IP, and keep that IP reserved (static) at the cloud
  provider. Upstox ends the current token when the registered IP changes.
* **An algo name**, sent with each order as the `X-Algo-Name` header. An
  exchange algo id is needed only above ten orders a second, which the desk
  never reaches.
* Upstox accepts only limit orders from an API app under these rules. The
  desk's option buys are limit orders already.
