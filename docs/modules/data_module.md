# Data Module Architecture & Documentation

## Overview
The Data Module is the foundational component of the Algorithmic Trading Engine. It is responsible for subscribing to live market data streams (via the vendors' WebSockets), persisting raw ticks and aggregated bars into the PostgreSQL database, and broadcasting real-time updates to the web frontend using SignalR.

Everything the trading strategies rely on—live pricing, historical data, and order execution signals—is fueled by this module.

**Which vendor serves what.** Each vendor is a connector ([Connectors](connectors_module.md)), and the desk uses two:

| Job | Vendor |
| :--- | :--- |
| Live ticks on a normal day | **Dhan** ([Dhan connector](dhan_connector.md)), whose daily token can be taken without a person (PIN and TOTP) |
| Option chain recording | **Dhan**, once a minute (the FYERS chain poller when FYERS is the feed); see [Option chain](option_chain.md) |
| Live ticks when Dhan is silent | **Angel One, then FYERS**, the backups: the morning job switches when Dhan delivers nothing after the open (`scripts/market-open.sh`), and `FeedFailoverService` during the NSE session, in the same order. Angel One signs itself in (its app's static IP must be the server's). FYERS needs a sign-in every morning: its token ends at 06:00 IST and its refresh is switched off under SEBI's rules |
| History backfills (candles) | **FYERS**, the history router's first vendor; Dhan's index history fills older years by import (`tools/index_history_import.py`) |
| Instrument masters | FYERS's public symbol files; Dhan's security ids are mapped onto them |

## Architecture Stack
The Data Module spans across all layers of the trading engine:
1. **Python feeds (`market_data/live/run_feed.py --vendor dhan|fyers|truedata`)**: one process per vendor, started and supervised by the API (`FeedSupervisor`). The vendor's socket is an adapter (`market_data/live/vendors/`); everything else is the runner every vendor shares, `core/live/feed_runner.py`: subscriptions, every tick posted to the API in batches and published to the Redis stream the strategies read, greeks, the heartbeat and the watchdogs. The feeds never write to the database themselves; the API stores what they post. `fyers_streamer.py` is the FYERS feed by its old name.
2. **.NET API (`AlgoTrading.Api`)**: Serves as the middle layer. It stores the ticks the feeds post, provides REST endpoints for managing the watchlist and a SignalR Hub (`LiveFeedHub`) for broadcasting real-time data to connected clients.
3. **React Frontend (`web`)**: Provides a user interface to visualize data health, manage the database recording list (watchlist), and view real-time incoming ticks and bars.
4. **PostgreSQL Database**: Persistent storage for `live_ticks`, `live_bars`, `live_ingestor_status`, and `live_watchlist`.
5. **Redis Pub/Sub**: Acts as the communication bridge between the .NET API and the Python feeds.

---

## Key Features & Workflows

### 1. Database Recording List (Watchlist)
The core logic of the data module revolves around the "Database Recording List" (formerly known as the Watchlist).
- Users add symbols (Equities, Indices, F&O) from the UI.
- The `.NET API` saves the symbol to the `live_watchlist` table in PostgreSQL.
- The `.NET API` immediately publishes a `watchlist_updates` message to a Redis channel.
- The running feed (Dhan's, or FYERS's when it is the backup) listens to this Redis channel, detects the signal, and resyncs its vendor WebSocket subscriptions without needing a full restart; it also reconciles with the list periodically.

### 2. High-Frequency Data Ingestion
Once subscribed, the feed receives a continuous stream of market ticks and posts them to the API in batches (`POST /api/LiveData/ticks/upsert-batch`) as well as to the Redis stream the strategies read. For every tick the API stores:
- **Raw Ticks**: the raw tick data, in the `live_ticks` table.
- **1-Minute Bars**: ticks folded into continuous 1-minute OHLCV (Open, High, Low, Close, Volume) bars in the `live_bars` table, with an `UPSERT`—creating a new bar if the minute has rolled over, or updating the existing bar's High, Low, Close, and Volume if it's within the same minute. A minute its exchange was not open gets no bar.

### 3. Real-Time UI Broadcasting (SignalR)
The console's websocket is the hub at `/hubs/livefeed` (`LiveFeedHub`), signed-in callers only; the browser sends its token as `?access_token=`. A connection is closed when that token expires (`CloseOnAuthenticationExpiration`), and the console reconnects with a fresh one; admin, and whether the account is active at all, are read from the account row at each connect, not from the token. Until 28 Sep a demoted or disabled admin's open socket kept every account's desk events for as long as it stayed up. Each connection is sent the prices it asked for and nothing else. Until 28 Sep every tick batch went to every signed-in browser, so a page following three contracts was sent every strike of every chain on the feed.

**Asking for prices** (client → server):

| Method | Returns | What it does |
|---|---|---|
| `Subscribe(string[] symbols)` | `int` | Adds symbols to this connection's set and returns how many it follows. Symbols are trimmed, blanks dropped and case ignored. At most 400 per connection: a call that would go past that adds nothing and fails with a `HubException` whose message can be shown as it is. |
| `Unsubscribe(string[] symbols)` | `int` | Removes symbols; returns how many are left. |
| `SubscribeAll()` | `bool` | Every symbol on the feed, for the pages that show the whole feed. Only for an admin or an account with the market-data module, decided exactly as the market-data endpoints decide it (`ModuleAccess`); `false` otherwise, and nothing changes. |
| `UnsubscribeAll()` | `bool` | Back to the connection's own symbols. |

A connection's set lives in memory (`LiveFeedSubscriptions`) and ends with the connection: after a reconnect the page subscribes again.

A console built from 28 Sep connects as `/hubs/livefeed?v=2`. **Temporary, for one release:** a connection without `v=2` is a console built before 28 Sep, which never calls `Subscribe`; it is given the whole feed as before, if its account may have it (the `SubscribeAll` rule), and nothing otherwise, leaving it to its polls. Remove the branch in `LiveFeedHub.OnConnectedAsync` once no such tab can still be open.

**Receiving them** (server → client): `ReceiveTicks`, an array of `{ symbol, lastTradedPrice, bidPrice, askPrice, volume, openInterest, impliedVolatility, exchangeTimestampUtc }`, `symbol` spelled as the feed spells it. The ingest endpoints only queue each tick (`LiveTickDispatcher`, the newest tick of a symbol wins by exchange stamp, as in `live_quotes_latest`: a live tick older than one already queued for its symbol, pending or pushed, is dropped; a replay never is); every `LiveFeed:PushIntervalMs` (default 250, never under 50) the dispatcher sends each connection at most one message, with its symbols that changed since the last one, or every changed symbol after `SubscribeAll`. A connection with nothing new is sent nothing. A browser whose previous message is still being written is not sent another on top: what it is owed waits, one price per symbol, until the first is through, so a slow tab never delays the others, and a failed send is logged and forgotten. The singular `ReceiveTick` message is gone.

**Desk events** (server → client): `DeskEvent`, an object `{ kind, runId, userId, symbol, atUtc, detail }` saying that something on the desk changed, so a page fetches again instead of polling fast. `kind` is `order`, `fill`, `run`, `risk`, `position` or `carry`; `runId`, `userId` and `symbol` may be null; `atUtc` is ISO UTC; `detail` is a short line a person can read, or null, and never a secret. On connecting, each connection joins `user:{id}` and an admin's also `role:admin`; an event is sent to the admins and to its run's owner, and an admin who owns the run is told once. Where each kind comes from is in the strategies module (section 13).

The React frontend keeps one connection to `/hubs/livefeed?v=2` (`web/src/lib/live.ts`) and asks it only for the symbols on screen, reference-counted across panels, matched as the hub matches them (trimmed, any case) and asked for again after a reconnect. Pushed prices are laid over the polled answers (positions, run cards and the Live P&L tiles above them, the market pulse, the watchlist, the option chain, the chart's forming candle, which moves only inside the regular session) when they reached the browser after the answer's request was sent (`web/src/lib/asOf.ts`), and desk events (orders, fills, runs, risk trips, carry changes) invalidate the queries they make stale. Polling stays as a slow safety net while the socket is up, and returns to its old pace while it is down; the top bar says "Live" or "Reconnecting" (its tooltip says prices may be behind), and the connection retries at once when the API's status check is healthy again. Every (re)connect sends an access token refreshed first if it has expired or is about to, since the API closes a connection when its token expires. Each connection first calls `Unsubscribe([])`: an API from before 28 Sep has no such method, and against it the console is in a "legacy" state, polling at the old pace, folding the old API's broadcast to everyone into the quotes list, and saying "Prices only — fills polled" instead of "Live".

### 4. Automatic Expired Contract Cleanup
Since F&O (Futures & Options) contracts expire frequently, leaving them in the database can bloat storage and cause subscription failures.
- The Data Module includes a dynamic regex-based parsing mechanism in `LiveDataService.cs`.
- Whenever the watchlist is fetched or synced, the system identifies expired derivative contracts based on their symbol nomenclature and automatically deletes them from the `live_watchlist` table.

### 5. Ingestor Health & State Management
Because each feed is a standalone Python process, its health must be tracked carefully:
- **Heartbeats**: Every feed posts a heartbeat to the API every 15 seconds (`HEARTBEAT_SECONDS`, `POST /api/LiveData/heartbeat`), which keeps it in the `live_ingestor_status` table, one row per feed.
- **Dynamic Status Detection**: The `.NET API` checks the last heartbeat timestamp. If the heartbeat is at most **15 seconds** old and its status is `Running`, the feed is considered `Healthy`.
- **External Runs vs API Runs**: 
  - If the ingestor is started via the Web UI, the API tracks its internal OS Process ID and captures its `stdout`/`stderr` logs.
  - If started externally via the terminal (`python3 start-engine.py`), the UI smartly detects it via heartbeats, labels it as "Running externally", and disables the "Stop" button in the UI to prevent zombie processes.

---

### 5a. The Market Pulse (the trader's first screen)

A trader's overview opens on the market, not on the platform's whole watchlist: three index
levels (NIFTY 50, BANK NIFTY, SENSEX), twelve large caps by index weight, and three commodities
(crude oil, gold, silver as the nearest unexpired MCX future). `MarketPulseService` owns that
universe, keeps every symbol on the live feed (`MarketPulseSubscriptionService`, on boot and
hourly), resolves each commodity from the instrument master and rolls it when the contract
expires — retiring the old contract from the feed unless a trader has it on their own list.
`GET /api/MarketPulse` returns the groups with the last saved quote, change and day range per row.

The per-user watchlist (`/api/Watchlist/me`, stored against the user id) is separate and starts
empty; it is for whatever a trader wants on top of the pulse, and it scrolls in place past eight
rows.

- **What it takes:** a live instrument from the master, or a symbol the feed already carries. A
  trader holds at most 50.
- **The recording list:** a trader's new symbol goes on at priority 1
  (`WatchlistPriorities.PersonRequested`), and a trader adds at most 25 new symbols a day. The
  manual-order ticket's lookup follows the same rules.
- **How the feed treats them:** it offers priority-1 symbols last. On FYERS's 100-symbol socket
  such a symbol gives up its place to a run's contract that does not fit (`feed_runner.py`,
  `REQUESTED_MAX_PRIORITY`).
- **What is not touched:** a symbol already on the list keeps its priority.

### 6. What Is Kept, and For How Long

Everything the platform sees during a session is written down; the only thing with a shelf life is the raw tick table.

| Data | Where | Retention |
| :--- | :--- | :--- |
| Every tick (price, bid/ask, sizes, OHLC, volume, raw payload) | `live_ticks` hypertable | 90 days, compressed after 2 (`LiveTicksRetention90Days` migration). `TickRetentionService` deletes rows only from a table the catalog says is plain, at 90 days too (`TickRetention:RetentionDays`); if it cannot read the catalog it skips the sweep and logs a warning |
| 1-minute bars folded from ticks | `live_bars` | Permanent |
| 1/5/15-minute candles | `candles` | Permanent. Backfills carry their vendor's source (`fyers` from FYERS, `dhan` from Dhan's index history import); the nightly archive writes source `live` and never overwrites a broker row |
| Option chain, every strike: price, bid/ask, volume, OI, previous-day OI, IV, delta/gamma/theta/vega. Dhan's recorder once a minute; the FYERS poller every ~5 s when FYERS is the feed. The F&O stocks' near month, ATM±10, about twice a session each, when `DHAN_STOCK_CHAINS_ENABLED` | `option_chain_snapshots`, with the vendor's source | Permanent |
| The chain priced once a minute: forward, our IV and greeks per strike, ATM IV, straddle, skew, totals; minutes the recorder missed filled from the option history (NIFTY, BANKNIFTY, SENSEX) | `option_chain_minutes` (derived; see [Option chain](option_chain.md#our-own-iv-and-greeks-option_chain_minutes)) | Permanent, refillable |
| 1-minute bars with OI of every F&O stock-option contract the chain recorder saw that day, pulled from Dhan after the close | `option_contract_bars` hypertable, by contract symbol; one-day chunks, compressed after 3 days, archived to Drive a day at a time | Permanent |
| Five years of every F&O stock's 1-minute candles and of its expired options' 1-minute bars with OI (nearest and next monthly expiry, ATM±3, calls and puts), loaded from Dhan outside market hours when `DHAN_STOCK_BACKFILL_ENABLED` ([five-year stock backfill](dhan_connector.md#five-year-stock-backfill)) | The candles in `candles` as `NSE:<STOCK>-EQ`, resolution `1`, source `dhan`; the options in `option_contract_bars` beside the recorder's own days, each window compressed as soon as it is stored | Permanent |
| Which Dhan requests answered with no bars, and when they were asked: the evening pull's stock-option contracts (about 1,800 a trading day) and the five-year backfill's stock and expiry-code days, so a restart does not ask them again ([Dhan connector](dhan_connector.md#after-the-close-1-minute-bars-with-oi)) | `dhan_empty_answers` | Permanent |
| Latest quote per symbol with IV and greeks | `live_quotes_latest` | Overwritten on every tick (the history is in the chain snapshots) |

**The nightly candle archive** (`NightlyArchiveService`) runs once the day's last session has closed: at 23:50 IST (`Archive:RunAtIst`), or 20 minutes after the last exchange that traded that day closed, whichever is later, with the closes from the session service (`ArchiveSchedule.DueAtIst`). MCX closes at 23:30 while New York is on daylight saving and at 23:55 while it is on standard time, so from November to March a day is archived at 00:15 the next morning; until 1 Oct 2026 it ran at 23:50 all year, and MCX's last five minutes of a winter day stayed in `live_bars` only. It turns the day's live 1-minute bars into 1, 5 and 15-minute candles for every symbol that ticked, and asks the broker for its own candles of the index symbols (`Archive:BrokerSymbols`, default NIFTY 50, BANKNIFTY, SENSEX, FINNIFTY). The last archived day is kept in `system_settings` (`archive.candles.lastDay`), so a night the API was down is caught up on its next tick, up to seven days back. Options are the reason this matters: the broker serves no history for an expired contract, so the bars captured live are the only record of what a strike did.

A day whose archive fails (its `live_bars` query timing out on the small server, say) is tried again after 5 minutes, then 15, then every hour (`ArchiveSchedule.RetryAfter`); the days after it wait behind it, because the marker is the last day done in order. Until 1 Oct 2026 a failing day was retried every minute, so a query that timed out ran every minute, with an error each time. Now the first failure is an error in `logs/api.log`, and later ones are a warning at most once an hour (the tries in between are information lines). The waits are kept in memory: a restart tries the day at once and logs a new error, and a success clears them. Each day is archived in a database context of its own, and the archive clears the context's change tracker after each symbol is saved, so a save never scans the thousands of candles of the symbols before it, and one symbol whose save failed cannot fail the saves of the symbols after it.

Run it by hand for any day with `POST /api/Backfill/archive?day=YYYY-MM-DD` (admin; add `&broker=false` to skip the broker calls). The response lists what was inserted, updated, or left to the broker.

**Backfilling one symbol** (`POST /api/Backfill/history`, admin; the backfill panel on Data → Historical) asks the history router's first vendor, FYERS, for the trading days the symbol's stored candles miss, and only those. FYERS needs a sign-in every morning: its token ends at 06:00 IST and its refresh is switched off under SEBI's rules. With no FYERS session the endpoint answers **409** with `{ message, provider: "fyers" }`, the message "No valid FYERS session: FYERS serves history only after today's sign-in. Sign in on Connectors → FYERS, then try again.", and the panel shows that line with a link to the connector (`VendorNotConnectedException`). Until 29 Oct 2026 it was a 500, "An unexpected error occurred".

#### Stored-history coverage

The Data pages (overview and Historical), the chart's resolution and range buttons and the backtest overview read one inventory, `GET /api/MarketData/coverage`: for every (symbol, resolution), the first and last candle and how many there are, with `source` `backfill` (the `candles` table) or `live` (the 1-minute `live_bars`). The answer is kept for a minute.

The candles' half is read from `candle_coverage`, one row per pair, which `CandleCoverageService` keeps (the rules in `CandleCoveragePlan`, the SQL in `CandleCoverageStore`). Until 12 Dec 2026 the endpoint grouped every candle on each request; at about 95 million rows (five years of the F&O stocks' minutes, the indices, the archive's options) that passed the 30-second command timeout, the pages showed an error and Sentinel opened incident #623.

- **Every minute, at any hour.** The candles added since the last look are found by their Id (the primary key only grows), and each (symbol, resolution) they belong to is counted again on its slice of the unique index (`Symbol`, `Resolution`, `TimeStampUtc`): about 0.2 s for five years of one stock's minutes, about 3 s for the 1,500 pairs a night's archive writes. Every Id is read by two looks in a row, so a writer that took its Ids just before one look and committed after it is still counted; a recount is exact, so nothing is counted twice. A minute with nothing new costs one probe of the primary key. This sees every writer, the API's and the Python importers', without a trigger and without a change to any of them. A look reads at most a million new Ids; a bigger import is read over the next minutes.
- **Every night from 02:30 IST, and the first time.** Every pair is counted again, 25 at a time, the pairs listed by a skip scan of the unique index (one probe a pair). This catches what an Id cannot show: deleted candles (the archive's removal of its own outside-session rows), and a transaction left open across two looks. A pair whose candles are all gone loses its row. It reads the whole unique index (about 9 GB on the desk), so it runs only at quiet hours, 01:00–08:30 IST on a weekday or any time at the weekend (a `candles` table under 256 MB, a new install, at any hour), for at most 30 seconds a minute, and its place is saved after every batch, so a restart goes on from there.

So a backfill shows on the Data page within two or three minutes (the look, then the answer's minute), and a deletion by the next morning. Until the first full count has finished, the endpoint answers **503** with a message, never a partial list read as the whole inventory. The counter's place is in `system_settings` (`coverage.candles.state`: the Ids read, the count in progress, when the last full count began and ended and what it found). A failing minute is an error in `logs/api.log` the first time and a warning at most hourly after that; the endpoint keeps serving the last counted figures.

Nothing waits on the counter. Its reads are plain SELECTs on indexes, and the only rows it writes are `candle_coverage`'s own and its place: not the tick writers (they write `live_ticks` and `live_bars`, never `candles`), not the archive, not the backfills. `candles` is a plain table, not a compressed hypertable, so the TimescaleDB 2.28 fault with DISTINCT on a varchar column cannot arise; the pairs are cast to `::text` all the same.

The live half still groups `live_bars` per request (5.4 million rows, about 0.7 s on 12 Dec 2026), because it holds today's bars, which a count kept in a table would show a minute late.

#### India VIX

**The nightly India VIX check** runs right after the archive, in the same tick, when at least one day the archive has just done was an NSE trading day in the exchange calendar (`market_holidays`; a weekday holiday such as Gandhi Jayanti does not count). So it runs right after a trading day's archive (23:50 IST, or 00:15 in the US winter), and after the catch-up of a missed one. The forecasts need it: `range.har-vix` and the logits read India VIX's previous close, and on 1 Oct 2026 VIX was found missing for 22, 23 and 24 Sep (incident #204). VIX came only from the live feed, it was off the watchlist, and unlike the index symbols no broker backfill covered it. It is on the watchlist now; this check is the net under it.

What it does (`VixBackfillService`, `VixBackfillPlan` in `Infrastructure/Services/VixBackfill.cs`):

1. Takes the last 20 trading days through the day just archived (`Archive:VixLookbackTradingDays`, at most 60).
2. For `NSE:INDIAVIX-INDEX` at 1, 5 and 15 minutes, reads the stored bar times and compares them with each day's session from the exchange calendar: 375, 75 and 25 bars on a normal day, a special session's own hours, nothing on a holiday.
3. Asks the history vendors for every missing bar: the history router's chain (FYERS first, then by rank, or the bindings on the Data Sources page), skipping the `replay` connector, which reads this table. Consecutive trading days with missing bars are one request per resolution; a vendor that fails is noted and the next one asked, only while bars are still missing.
4. Writes only bars that are missing, under the vendor's source key. A stored bar (the archive's `live` one, or an earlier backfill's) is never replaced, so a rerun writes nothing.
5. Logs one line with what it found and fetched (`India VIX check through …` in `logs/api.log`).

A day is a **gap** when the forecasts would drop it: fewer than 90% of its bars (the coverage rule every backfill uses), or no bar in its first five minutes or its last fifteen (the analysis module's rule, because the session's open and close are what it reads). A gap left after the vendors were asked is an error in `logs/api.log` (Sentinel opens an incident from it) and one **"India VIX gap not filled"** message on the System channel, naming each day, how many bars each resolution has, what each vendor answered, and a reminder that a day the calendar wrongly calls a trading day looks the same. The message is escaped for Telegram, which reads it as HTML and refuses a whole message for a bare `<` or `&` or past 4,096 characters: a vendor's error can be its proxy's HTML error page. So each vendor's answer is cut to 200 characters (the full answers are in the check's log line), and past ten days the rest are listed by date alone. Each gap day is sent once (`system_settings` key `archive.vix.reportedGaps`); on later nights it is asked for again and logged as a warning, until it is filled or leaves the 20-day window. A day short of only a few bars is logged, not sent, and asked for again the next night. If the check itself throws, that is an error in the log and an **"India VIX check failed"** message; the archive is never affected. `Archive:VixCheckEnabled=false` switches it off.

It is light on purpose, because it shares the box with the live desk: three queries of one symbol's timestamps, and on a night with nothing missing no request at all.

Run it by hand with `POST /api/Backfill/vix?through=YYYY-MM-DD&days=20` (admin; both optional, `through` defaults to the latest NSE session that has closed, by the exchange calendar: on a Muhurat evening, not before that session ends). The response lists each day and resolution after the fetches, the vendors' answers and any gap days. It sends nothing to the System channel.

If no vendor has the bars, fill them from Dhan's index history the way incident #204 was fixed, into a separate folder so the import reads only those days:

```sh
cd src/AlgoTrading.PythonEngine
python tools/index_history_download.py --what candles --from 2026-09-22 --to 2026-09-24 --root /tmp/vix-fill
python tools/index_history_import.py candles --names INDIAVIX --root /tmp/vix-fill
```

The download fetches every index in its list for those days (twelve small requests for three days); the import takes only VIX. It needs a live Dhan token in `DHAN_CLIENT_ID` and `DHAN_ACCESS_TOKEN`; on 1 Oct the saved ones were stale and the token came from the API's Dhan session. The import adds only rows that are not there (source `dhan`).

**Not kept yet:** a live run's equity curve (the `equity-snapshots` endpoint is backtest-only; live P&L is reconstructed from positions and ticks), and OI for underlyings no chain recorder covers ([Option chain](option_chain.md) lists the ones each covers).

### 7. When a Tick Does Not Arrive

The rule: live data must never stop reaching a running strategy without something saying so. A tick takes two roads out of the feed (`core/live/feed_runner.py`), and each failure on either road is counted, logged, or kept.

1. **Redis stream `market:ticks`**, which the strategy runners read.
2. **`POST /api/LiveData/ticks/upsert-batch`**, which stores it: `live_ticks`, the 1-minute `live_bars`, and `live_quotes_latest`, the quote the runners price legs from.

| Where | What can go wrong | What says so |
| :--- | :--- | :--- |
| Feed | The API refuses a batch or does not answer | `ticksNotStored` in the heartbeat, and for ten minutes after the last failure the heartbeat's error (Data overview) reads "N tick(s) not stored…" when the connection has no error of its own |
| Feed | A tick the feed cannot handle (neither published nor stored) | `ticksRejected` in the heartbeat, and a printed line with the running count |
| Feed | The buffer in front of the API is full and sheds the oldest ticks | `queueDepth` and `ticksDropped` in the heartbeat |
| Feed | The Black-Scholes library does not load, so no option gets IV or greeks | `GREEKS UNAVAILABLE` once on stderr, `greeksUnavailable` in the heartbeat, and the heartbeat's error |
| Runner | A stream entry whose payload is not JSON | Counted; a line at the 1st, 100th, 1000th and every 10,000th |
| Runner | The strategy raises on a tick | A traceback per tick, `tick_errors=N` on the `[STATUS]` line, `algotrading_tick_errors_total` |

The heartbeat counts are the feed's own, since it started. The API used to drop `queueDepth` and `ticksDropped` on the floor — its heartbeat DTO did not have them — and now mirrors all of them per feed on `/metrics`: `algotrading_feed_queue_depth`, `algotrading_feed_ticks_dropped`, `algotrading_feed_ticks_not_stored`, `algotrading_feed_ticks_rejected` and `algotrading_feed_greeks_available` (label `source`, the feed key). They are not stored, so there is no table for them.

**One writer for the latest quote.** The API is the only writer of `live_quotes_latest`, and it refuses a tick whose exchange stamp is older than the stored one — unless the tick is a replay, which runs behind the live stamps on purpose.

**Who may write.** `ticks/upsert-batch`, `ticks/upsert`, `latest/upsert` and `heartbeat` answer 403 to anyone but the Service account the feeds sign in as (`core/api_client.py`, `build_session`) and an admin. Until 28 Sep any signed-in trader could post a price every account's fills were priced from. The feed gauges above take at most 16 distinct feed names, in the shape the feeds write them; a heartbeat past that is counted on `algotrading_feed_heartbeat_sources_refused_total` instead. `market_ticks`, the second copy of every tick, has not been written by the API since 15 Sep; `live_ticks` is the record.

**What a runner does not replay.** A runner reads the stream from `$`: ticks published before it started are not fed to the strategy, because a strategy treats every tick as now and catching up on stale prices would pick stale strikes. This costs nothing in practice — every launch is a new run, a runner that dies has its run closed by the API, and a Redis reconnect inside one runner resumes from the last entry it read. Waiting for option prices before booking a signal takes at most 10 s for all legs together (`SIGNAL_PRICE_WAIT_SECONDS`), and none for a closing signal; the runner's status and feed-stall checks keep running while it waits.

**Fabricated ticks.** `ENABLE_MOCK_TICKS` (off by default) invents prices for symbols no feed can carry, never for a real dated contract or index. Each one carries `rawPayload` `{"mock": true}` and source key `mock`.

**The optional market-data worker** (`AlgoTrading.Worker.MarketData`, not run on the desk) drains the stream into `market_ticks` through a Redis consumer group. It delivers at least once and drops nothing silently: an entry left unacknowledged for `Redis:ClaimMinIdleMs` (60 s) is claimed back and retried, the last of `Redis:MaxDeliveries` (5) tries is made one entry at a time, and then the entry is copied with its reason to `Redis:DeadLetterStreamName` (`market:ticks:dead`; read it with `redis-cli XRANGE market:ticks:dead - +`). A payload that is not JSON goes there at once. A redelivered batch skips ticks already archived. It writes `live_quotes_latest` only with `Redis:ProjectLatestQuotes=true` — for a `db_replayer.py` replay, which publishes to Redis and never reaches the API — and then under the API's ordering rule.

## Module Components

### Python Scripts
- `src/AlgoTrading.PythonEngine/market_data/live/run_feed.py`: The entry point of every live feed (`--vendor dhan`, `fyers` or `truedata`); the API's `FeedSupervisor` starts it. `fyers_streamer.py` runs it for FYERS, under the old name.
- `src/AlgoTrading.PythonEngine/core/live/feed_runner.py`: What every feed does besides its vendor's socket (batches to the API, the Redis stream, greeks, the watchlist, the heartbeat, the watchdogs).
- `src/AlgoTrading.PythonEngine/market_data/live/vendors/`: One adapter per vendor (`dhan.py`, `fyers.py`, `truedata.py`).
- `src/AlgoTrading.PythonEngine/market_data/live/option_chain_poller.py`: The FYERS chain poller, for when FYERS is the feed (Dhan's chain recorder runs in the API).

### .NET C# Services & Controllers
- `src/AlgoTrading.Api/Controllers/LiveDataController.cs`: Handles REST endpoints for live data.
- `src/AlgoTrading.Api/Hubs/LiveFeedHub.cs`: The SignalR Hub for WebSockets; `LiveFeedSubscriptions.cs` (who follows what), `LiveTickDispatcher.cs` (the coalesced push) and `SignalRDeskEventPublisher.cs` (desk events) beside it.
- `src/AlgoTrading.Infrastructure/Services/LiveDataService.cs`: Contains business logic for fetching quotes, calculating staleness, and auto-expiring contracts.

### React UI Pages
- `web/src/pages/data/DataOverviewPage.tsx`: High-level dashboard showing ingestor health, stored history counts, and stale quotes warnings.
- `web/src/pages/data/LiveFeedsPage.tsx`: The granular control page. Allows adding/removing symbols from the Database Recording List, viewing real-time LTPs, and inspecting raw DB entries.
- `web/src/lib/live.ts`: The one hub connection: symbol subscriptions, reconnects, desk events, and the `useLivePrices` / `useLiveAll` / `useLiveConnection` hooks.
- `web/src/lib/liveMarks.ts`: Lays pushed prices over polled answers with the server's own arithmetic.

---

## Summary
The Data Module is fully decoupled, scalable, and self-healing. By leveraging Redis for IPC (Inter-Process Communication), SignalR for UI reactivity, and PostgreSQL for robust time-series aggregation, it is fully capable of driving advanced algorithmic strategies.
