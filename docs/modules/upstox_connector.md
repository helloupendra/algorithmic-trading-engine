# Upstox connector

Upstox is here as a broker, so that the desk can one day trade live through it.
It is its own module: `Infrastructure/Providers/Upstox/` in the API and
`UpstoxController`. Nothing in the FYERS or Dhan code knows it exists.

The work comes in three parts:

1. **Sign-in and a read-only account.** This is part 1, built 2026-12-21.
2. **The order path.** Instruments, placing and cancelling limit orders, the
   order book, and one supervised test order. This is part 2, built 2026-12-21.
   It is **switched off** unless `UPSTOX_ORDERS_ENABLED=true`.
3. **Going live.** Routing a strategy's orders to Upstox, script by script, as
   the owner switches them on Trade → Live: Off, Shadow (worked and logged,
   nothing sent) or Live. This is part 3, built 2026-12-22 to the owner's design
   of that day. Shadow first, then one test order, then live (planned 6 Jan 2027).

Every Upstox fact below comes from Upstox's API documentation, read on
2026-12-21. No call has been made to the live API yet.

## Status

| Piece | State |
| --- | --- |
| Daily sign-in (Connect → Upstox login → callback), bound to the administrator's browser | **Built** 2026-12-21 |
| Token end at 03:30 IST, with a "connect again" prompt from then on | **Built** |
| Read-only account: profile, funds, positions, holdings | **Built**: `GET /api/Upstox/status`, `GET /api/Upstox/account`, and a panel on the connector's page |
| Test API: app set up, today's token, the profile and a NIFTY price from Upstox | **Built**: `GET /api/Upstox/test`, the "Test API" section |
| Backup price: an open position's index and contract while the feed is silent | **Built** 2026-12-24, on by default. Not yet tried against Upstox's real prices. |
| Connect with a pasted access token, checked with Upstox first | **Built**: `POST /api/Upstox/token` |
| Instrument list: the day's index options, read from Upstox's public files | **Built** (part 2) |
| Limit orders: place, cancel, order book, trades, find by tag | **Built** (part 2), off unless `UPSTOX_ORDERS_ENABLED=true` |
| A supervised test order from the console | **Built** (part 2) |
| Strategy orders routed to Upstox, per script: Off, Shadow or Live | **Built** (part 3), Trade → Live. The provider descriptor still says `Orders = false`: no provider binding routes orders here, only Trade → Live. |
| The live log: every signal, try, fill, miss, refusal and owner action; CSV/JSON download | **Built** (part 3) |
| 15:10 square-off, day-end line, broker/desk match every 2 minutes | **Built** (part 3) |
| An SL order at Upstox under every live position | **Built** (part 3, 23 Dec 2026), on by default. Not yet tried against the real Upstox API. |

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
   there is a token for today, the account's profile as Upstox answers it, and
   NIFTY's price as Upstox has it (the [backup price](#the-backup-price)).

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
| GET | `/api/Upstox/test` | the Test API: app set up, today's token, the full profile and a NIFTY price, read now |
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
Upstox allows 50 requests a second, 500 a minute and 2,000 in 30 minutes on
these APIs, prices included.

`UpstoxConnectorTests` keeps the account client read only. It fails if
`UpstoxApiClient.cs` names an order, trade, GTT, convert or exit call, or uses
any method other than GET. It also fails if any file in the folder other than
`UpstoxOrderClient.cs` names an order-placing path.

## The backup price

A script's stop, trail and time exit are decided on the index's ticks, and a
live exit needs an option quote at most 15 s old. When the whole feed stops
(1 Dec 2026: 53 minutes) neither comes, and only the SL order at Upstox is left.
Dhan's option chain is no way out: on 24 Sep it stopped with the feed.

So, while an index option is held (in a paper book, or through Trade → Live),
`SparePriceService` looks every 2 s at the last stored quote of the contract and
of its index. When a quote from the feed is older than **30 s**, that symbol, and
nothing else, is read from Upstox (`GET /v2/market-quote/quotes`, one call for
all) until the feed sends one again. NIFTY's longest gap on an ordinary day of
December 2026 was 23.5 s.

* **For exits only.** The tick goes out marked `isSpare`. Every script holds an
  entry decided on one (`strategies/tick_gate.py`) and exits on it as usual.
* **Only a price that moves.** Upstox's documentation does not say what the time
  in its answer means for an index, so no time is taken from it. The answer is
  used only while something on that exchange has changed within the last 20 s;
  otherwise a halted exchange's last price would pass for this moment's.
* **Not the feed.** The stored quote says `sourceKey: "upstox"` and the stream
  entry `isSpare: true`. The failover, Sentinel, the pager, the session keeper
  and `switch-feed.sh` leave both out, so a silent feed is still seen as silent.
  Anything new that judges the feed by its newest tick must do the same.
* **Alerts:** when an index goes over to the backup, when the feed is back, and
  when there is no price at all (not signed in, Upstox does not answer, or its
  prices stand still). At most one a minute. A contract that is quiet on its own
  is read the same way without an alert.
* **Without the day's sign-in** there is no backup: the alert says so, and it
  takes over by itself within 10 s of a sign-in.
* The day's volume, OI, high and low stay the feed's. Not covered: MCX, shares and
  futures, and an index after 15:30 (its options have a backup to 15:45).

One call every 2 s is 900 in 30 minutes. `SparePrice:Enabled=false` turns it off.
The index names are in `UpstoxIndices.cs`, read from Upstox's public files.

## Orders (part 2)

`UpstoxOrderClient` is the only code that sends an order. Every order passes
`UpstoxOrderGuard` first, and the guard holds the owner's rules in one place:

* **Switched off by default.** With `Orders.Enabled` false nothing is sent:
  the client stops before it reads a token or the instrument list.
* **Limit orders only**, at a price above zero on the contract's tick: plain
  (`LIMIT`) or stop-loss limit (`SL`). A test fails if the client's source names
  `MARKET` or `SL-M`. Upstox refuses market orders from an API app anyway
  (`UDAPI1158`), and NSE and BSE take no `SL-M` in options.
* **An SL order is a SELL** with its limit under its trigger, both on the tick.
  It never takes the day's last 10 orders: those are for exits.
* **Index options only**: NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX and
  BANKEX calls and puts. Never a future, never a stock.
* **Whole lots, 1 to `MaxLots`** (default 2), and never above the exchange's
  freeze quantity. Upstox takes the quantity in units, so 2 NIFTY lots go as
  130.
* **A SELL only closes a long.** Before a sell the client reads the order book
  and the account's positions, and refuses to sell more than the account holds
  in that contract less what its open SELL orders (an SL order too) would sell.
  The owner buys options and never sells them short.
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
looks in `BSE_FO`. The files' server answers HTTP 403 to a request that carries
no `User-Agent`, so the desk sends one (`UpstoxInstruments.UserAgent`).

**Settings** (`Upstox:Orders` in `appsettings`, or the server's `.env`):

| `.env` | Setting | Default | Meaning |
| --- | --- | --- | --- |
| `UPSTOX_ORDERS_ENABLED` | `Enabled` | `false` | `true` lets orders be sent. Anything else leaves them off. |
| `UPSTOX_ORDER_PRODUCT` | `Product` | `I` | `I` intraday (Upstox squares it off near the close if the desk has not) or `D` delivery. |
| `UPSTOX_ORDER_MAX_LOTS` | `MaxLots` | `2` | The most lots in one order. |
| `UPSTOX_ALGO_NAME` | `AlgoName` | empty | Sent as `X-Algo-Name` only when set. See below. |
| `UPSTOX_ORDERS_PER_DAY` | `MaxOrdersPerDay` | `40` | The most orders in an IST day. |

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

## Going live (part 3)

The owner's design of 22 Dec 2026, built the same day. The code is
`Api/Services/LiveTrading/`; the page is **Trade → Live** (admin only).

### What it does

* **Any script can be routed.** Each script (account + strategy) is **Off**
  (paper only, the default), **Shadow** or **Live**, with its own lots. Several
  can be routed at once. Every change is a log line: who, when, which script,
  the mode and lots before and after.
* **Paper is never changed.** A routed script still runs on paper exactly as
  before. The router hears each paper fill after it is booked
  (`PaperTradingService.PublishBooked` → `ILiveOrderSink`) and works its own
  order from it. Replays and recap runs are never routed. A failure in the
  router never undoes a paper fill.
* **Shadow** goes through every step of live (checks, price, tries, fills,
  ledger, P&L, alerts) and sends nothing. An order "would fill" when the quote
  crosses its limit. Its log lines and positions are marked `SHADOW`. It needs
  no Upstox sign-in: a missing sign-in is a warning line ("in live this order
  would stop here"), and shadow goes on.
* **Live** sends a limit order through `UpstoxOrderClient`, so every rule of
  `UpstoxOrderGuard` still holds (limit only, index options, a SELL only closes
  a long, never retried, the tag). The router adds its own rules on top and
  weakens none.

### The order path

1. **The paper fill** of a routed script arrives. A BUY opens; a SELL closes.
2. **Checks** for an entry: the script is not stopped, the kill switch is off,
   it is before 15:10 IST, the market is open, the quote is fresh (at most 15 s
   old), Upstox is signed in and orders are on (live), the margin covers it
   (live). If any fails, **no order**: a Problem line, and an alert where the
   owner must act. An exit skips the kill switch and the 15:10 rule: exits
   always go.
3. **The price**: a BUY at the ask (rounded up to the tick), a SELL at the bid
   (rounded down). With no ask or bid, the last trade one tick through.
4. **Ten seconds to fill**, read every 2 s. Not filled: cancelled (the cancel is
   confirmed), and tried again at a fresh price. **Three tries in all.**
5. **Results.** An entry that fills in part keeps what filled and cancels the
   rest. An exit that fills in part keeps selling the rest. An entry not filled
   after three tries is a **missed trade** (a line, nothing held). An exit not
   filled after three tries is an **EXIT MISSED** error and an alert, and it
   goes again: see *An exit is owed until it is closed*.
6. **A refusal** (by the desk's guard or by Upstox) is logged and alerted. An
   entry is never sent again; an exit is, 30 s later. **An unknown outcome** is no answer, a server error (any
   HTTP 5xx, or a timeout) or an answer that cannot be read: the order may be at
   the exchange. It is looked up by its tag for a few seconds. Found, it is
   worked like any other. Not found, it is never sent again: the script is
   **stopped** for new orders until the owner clears it on the page, with an
   alert; its exits still go.
   **A cancel** is sent even when the order cannot be read, and again until
   Upstox takes it. One that cannot be confirmed stops the script too, with an
   alert; what is known to have filled goes in the ledger. Any other failure
   while an order is worked does the same.
7. **One order at a time per script.** Scripts run side by side.
8. **A part close on paper** sells the same share of the live position, in
   whole lots. A paper SELL that would open a short is never sent.

The lots come from the route, not from paper: paper may trade 2 lots while the
broker gets 1.

### The SL order at Upstox

Right after an entry fills, an SL order for the same units goes to Upstox: a
stop-loss limit SELL, triggered **50% under the entry**, its limit 20% under the
trigger (bought at 120: trigger 60, limit 48). It is there for when the desk,
its server or its line is down. It is far away on purpose, so the script's own
exits come first: in the 60 days to 23 Dec 2026 no paper exit of a routed script
was more than 38% under its entry.

* **What it is not.** It is a limit order: when the price falls past the limit
  at once, it does not fill, and with the desk down nobody sells. It does not
  follow a strategy's trailing stop. The kill switch and every exit rule work as
  before.
* **Never sold twice.** Every exit cancels the SL order first and sells only when
  Upstox confirms the cancel; what the SL order sold until then is booked and
  taken off. A cancel that is not confirmed makes the exit wait (alert, again
  every 10 s), with the SL order still under the position. An exit therefore
  takes a little longer. The order client's own check (above) stands behind this.
* **After a part close or an added entry** it is replaced by one for the new
  units and the new average price. An exit that must wait (refused, no price) gets one again
  meanwhile.
* **Looked at at every tick of the clock** (15 s, or 5 s while an exit is owed):
  * it sold: booked, logged and alerted; paper goes on by its own rules;
  * it was triggered and did not fill: cancelled, and the desk sells at the bid
    like any owed exit, round after round;
  * it is missing, or Upstox cancelled or refused it: alerted, placed again after 1 minute and then every
    5 minutes, 5 times at most;
  * Upstox holds fewer units than it would sell, two looks in a row (closed by
    hand): cancelled, because it would open a short.
* **Its answer was lost**: its tag is in the ledger before it is sent, so it is
  looked for and never sent beside itself. No exit goes while it may still turn
  up; when Upstox does not know the tag after 1 minute it was never taken.
* **A restart** keeps it: the start cancels the desk's leftover orders except the
  SL orders in the ledger, and the match does not report those.
* **None is placed** after 15:10, or when the price is already at its level
  (alerted). It is good for the day only.
* **In shadow** nothing is sent: the log says where it would be, and it "would
  have sold" when the quote reaches it. What happened between two looks is not seen.

### An exit is owed until it is closed

An exit whose three tries fail is not left for 15:10. The clock looks at the
ledger every 5 s while an exit is owed (every 15 s otherwise) and queues another
round of three tries at a fresh price, until the position is closed or the
market is.

* **What is owed**: an exit that was asked for and is not finished (the open
  position carries its reason in `ExitReason`), a position whose paper leg is
  closed (seen twice in a row: the signal was lost), and after 15:10 IST every
  open position. It is read from the database, so a restart loses none. A part
  close is the exception: only its share is owed, and that is kept in memory;
  after a restart the rest goes with the paper run's own full close.
* **How soon**: at the next look when it did not fill; 10 s after it could not
  be sent (stale quote, no sign-in); 30 s after a refusal. A reason that does
  not change is written and alerted every 5 minutes.
* **No new entry** of that script goes while its exit is owed, in Shadow too.
  Nothing has to be cleared: it goes on by itself when the position is closed,
  with an "exit done" alert.
* **Never twice**: a sell with an unknown outcome, a cancel that could not be
  confirmed, or a failure with an order out is not sent again until the owner
  clears the stop. Only the 15:10 square-off and *Close all* still go then,
  once. Before each new round (live) Upstox is asked what the account
  holds; what other scripts hold in the same contract is left alone, and when
  Upstox does not answer nothing is sold. After a restart no round goes before
  the desk's leftover orders at Upstox are cancelled.
* **Closed by hand at Upstox**: when three looks in a row show none of it left,
  the script is stopped with an alert. *Clear the stop* looks once more and then
  closes the desk's record, without a P&L (its price is at Upstox).

### The day

* **From 08:45 IST** (a trading day), if a script is Live and Upstox is not ready,
  a warning line and an alert once, with time left to sign in before the open.
* **From 09:15 IST**, if a script is Live and Upstox is not ready (no sign-in
  today, or orders off), a Problem line and an alert once a day, before any
  order is blocked by it.
* **15:10 IST square-off**: every open routed position closes, by the same
  price rule, tried until it is closed; no new entry after it. Product `I` means Upstox
  also squares off near the close if the desk has not.
* **15:40 IST day end**: one line per script and mode (trades, net after
  charges, orders, fills, misses, problems). A position still open is an error
  line and an alert.
* **Every 2 minutes** (live only) the whole Upstox account is matched against
  the live ledger, also when the ledger is empty: see *The match*.
* **On restart** the queue in memory is lost, the ledger is not: exits still
  find their positions. At start, if any script is Live and Upstox is ready,
  the desk cancels its own orders (`ofno-` tags) still open at Upstox, except the
  SL orders of open positions. Nothing
  is sent blind: an order in flight at the restart shows up in the match.
* **The kill switch** stops every run, closes its paper positions **and every
  open position in the live record**, whether or not its paper close went
  through (at the bid, until it is closed). A sell whose result is not known
  still waits for the owner. The answer comes after up to 20 s and is taken
  from the records, not from the steps: when a run, a paper position or a real
  position is still open, the page, an alert and (for a real position) an error
  line in the live log name it, and the desk goes on closing it. No new entry
  goes while it is on, and an entry order resting at the broker is cancelled at
  once (at its next read, within 2 s), not when its 10 s are up; whatever part
  of it filled is kept and sold. Pulling and releasing it
  are owner lines in the live log, with who and why. The Risk page says this
  beside the switch. Trade → Live also has **Close all** per mode (type
  `CLOSE ALL`), which closes the routed positions without stopping the runs.

* **A Stop that cannot close the paper position** does not say "Stopped": the
  run stays *Stopping*, an alert goes out, its live positions are sold without
  waiting for paper, and the desk tries again every 10 s.

### The match

`LiveMatch` compares the account's positions and its order book with the ledger,
contract by contract. It runs while a script is Live, a live position is open or
from today, or a live order was sent today. The desk's orders carry the `ofno-`
tag, so what the desk traded is told from what the owner traded by hand.

| Found | What happens |
| --- | --- |
| Upstox holds less than the desk | error, alert, the contract's scripts are stopped for new orders |
| Upstox holds more, bought by a desk order the ledger does not have (an unknown outcome that did fill, a crash at the wrong moment) | the same. The script is found by the order's tag in the log; when it is not there, every Live script stops. No script sells these units: close them by hand |
| A desk order is still open at Upstox and no script is working it (an SL order in the ledger is not one) | the same; a sell of that contract is not sent beside it |
| Units or contracts traded by hand | one info line a day; nothing is stopped, and exits sell only the desk's own units |

* **Two looks in a row** must show the same difference, the second at the clock's
  next tick. A contract with an order out is left for the next look: its fill is
  at Upstox a moment before it is in the ledger.
* A difference that stays is alerted again every 10 minutes, and a line says when
  it is gone. The stop is set once: cleared by the owner, it is not set again for
  the same difference.
* When the account cannot be read for 5 minutes in market hours with a live
  position open, that is a Problem line and an alert.

### The log

Table `live_trade_events`: one line per step, never deleted. Kinds: Signal,
OrderSent (in shadow, "would send"), Attempt, Fill, Cancel, Miss, Reject,
Error, Exit, SL (the SL order placed), TradeClosed (gross, charges, net, paper on the same units,
slippage), Problem, OwnerAction, Reconcile, DayEnd. Lines carry the bid, ask
and last price at the time where known (a Signal line the index too), the try
number, the order id and the tag. Text is cleaned before it is written: anything shaped like a
JWT, a long token or an IP address is masked. No token, secret or account
number is written.

The page tails the day's log every 5 s, filters by script and mode, colours
problem lines, and downloads a day as CSV (formula-safe) or JSON. Alerts go
through the desk's alert path (Telegram and the alerts table), titled
`SHADOW ·` or `LIVE ·`, the same alert quiet for 2 minutes. Alerts are sent on:
a missed exit and its end, a refusal, an unknown outcome, a Live script with Upstox not
ready, a sign-in or stale feed that stops an order, a broker/desk difference,
an account that cannot be read, a position open at day end.

Tables: `live_routes` (one row per account + strategy), `live_positions` (the
ledger, per mode), `live_trade_events` (the log). Migration
`20261222155553_LiveTrading` only adds them; `20261223113000_LiveSlOrder` adds
the SL order's columns to `live_positions`.

### Routes

All admin only.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/LiveTrading/summary` | not admin only: which of the caller's scripts are Shadow or Live, what they hold, and today's real P&L before charges (an admin: every account's; a Viewer is refused) |
| GET | `/api/LiveTrading/overview` | scripts and their mode, today's positions and totals, orders on, Upstox readiness, the kill switch and what it does, the rules |
| PUT | `/api/LiveTrading/routes` | `{userId, strategyName, mode, lots}`: sets a script's mode (Off, Shadow, Live) and lots (1 or more) |
| POST | `/api/LiveTrading/routes/clear-halt` | clears a script's stop |
| POST | `/api/LiveTrading/close-all` | `{mode, confirm: "CLOSE ALL"}`: closes every open position of that mode |
| GET | `/api/LiveTrading/log?day=&strategy=&mode=&afterId=` | the day's lines (up to 5,000), or only those after `afterId` |
| GET | `/api/LiveTrading/log/days` | the days that have lines |
| GET | `/api/LiveTrading/log/download?day=&format=csv\|json` | one day as a file |

### In the console

* **Going Live asks first**, naming the script, the account and the lots; so does
  changing the lots of a script that is Live.
* **Positions** on Trade → Live show an open position's last price and running
  P&L, marked old when the price is. P&L there is exit − entry; charges stand in
  their own column.
* **Paper pages say so.** Today, the Desk, Positions and Risk carry a PAPER mark,
  with the real money beside it: scripts Live, positions open at Upstox, today's
  real P&L. When that cannot be read the mark says so.
* **Every sell button of a paper run** (Square off, Sell, Stop) says in its
  question whether a real position is sold too, and the Start button of a script
  that is Live says real money.
* **The kill switch can be pulled when its state cannot be read**, on the Risk page
  and in the top bar. Releasing it waits for a known state.
* **Disconnect asks first**, and names the positions open at Upstox.

### Settings

`LiveTrading` in `appsettings` (none needs setting):

| Setting | Default | Meaning |
| --- | --- | --- |
| `FillWaitSeconds` | `10` | how long a try waits for its fill |
| `PollSeconds` | `2` | how often a try reads its order |
| `Attempts` | `3` | tries per round: an entry gets one round, an exit as many as it needs |
| `SquareOffIst` | `15:10` | the square-off, and no new entry after it |
| `DayEndIst` | `15:40` | the day's summary line |
| `SignInReminderIst` | `08:45` | the first alert when a Live script has no Upstox sign-in |
| `ReconcileMinutes` | `2` | how often the account is matched with the desk |
| `BrokerSl` | `true` | the SL order at Upstox under every position |
| `BrokerSlPercent` | `50` | how far under the entry it is triggered |
| `BrokerSlGapPercent` | `20` | how far its limit is under its trigger |
| `MaxQuoteAgeSeconds` | `15` | an older quote sends nothing |
| `AlertsInShadow` | `true` | shadow problems alert too, marked SHADOW |

### Decided on 22 Dec, and open before live

* **The SL order at Upstox** was open on 22 Dec and decided on 23 Dec: every live
  entry gets one (see *The SL order at Upstox*). Open before live: one small real
  order with its SL order, watched by the owner, because Upstox does not document
  how an SL order reads once it is triggered, whether a second SELL needs margin,
  or what its own square-off does to an open one.
* **There is no day stop.** The scripts' −₹4,000 day stop was taken off the
  morning plan on 24 Dec, on the owner's word, so live has none either. What
  limits a bad day: the script's own exits, the SL order at Upstox and the kill
  switch.
* **The guard's caps are set high on the desk** (22 Dec 2026, as the design
  says, so they never stop a size the owner chose): `UPSTOX_ORDER_MAX_LOTS=100`
  and `UPSTOX_ORDERS_PER_DAY=1000` in the server's `.env`. The guard's code and
  its other rules are unchanged, and the exchange's freeze quantity (from
  Upstox's instrument list) still caps one order. The code's defaults stay 2 and 40 for any other
  install.
* **Upstox setup**: redirect `https://openfno.com/api/upstox/callback`, the
  static IP registered, F&O enabled, the daily sign-in (the token ends 03:30
  IST), `UPSTOX_ORDER_PRODUCT=I`, `UPSTOX_ALGO_NAME` empty.
* **The plan**: shadow first; then one test order (part 2's); then live, 1 lot,
  planned for 6 Jan 2027.
