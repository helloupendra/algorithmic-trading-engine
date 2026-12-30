# Dhan connector

Dhan is the platform's third market-data vendor, after FYERS and TrueData. It
is its own module: `Infrastructure/Providers/Dhan/` in the API, and a separate
live-feed adapter in the Python engine. Nothing in FYERS or TrueData code knows
it exists.

It was chosen for the data it adds:
- open interest in quotes and in history;
- an option chain with OI, previous OI, volume, IV and greeks in one call;
- 20- and 200-level market depth;
- history for expired options.

Dhan is also a broker. Only its data side is built; it registers as a data
connector until an order path exists.

Every fact below was checked against the live API on 2026-09-14 (an exchange
holiday, with an active data plan) unless it says otherwise.

## Status

| Piece | State |
| --- | --- |
| History (1, 5, 15, 25, 60-minute and daily bars, with OI) | **Working** |
| Option chain with OI, OI change, volume, IV and greeks | **Working**: indices and MCX (CRUDEOIL, NATURALGAS) |
| Option chain recording (every minute, into the chain history) | **Working**: verified on MCX, 2026-09-14 |
| Live feed (binary websocket): price, 5-level depth, volume, OI | **Working**: verified on MCX, 2026-09-14; first NSE session 2026-09-15 |
| Instrument import (canonical symbol → Dhan security id) | **Working**: 104,114 of 104,355 live instruments matched |
| Token and data-plan status | **Working** |
| Expired options history import (into `option_history_bars`) | **Working**: NIFTY, BANKNIFTY and SENSEX from August 2020 (BANKNIFTY 2021, SENSEX 2023) to 4 Dec 2026, ATM±10, 1-minute. Dhan answers at most two calendar days per request since its change (re-checked 7 Dec 2026); the importer asks one day at a time. From 7 Dec 2026 the evening import keeps it current, off until `DHAN_OPTION_HISTORY_DAILY_ENABLED=true`. See [The evening import](#the-evening-import). |
| Daily sign-in with the API key (Connect, like FYERS) | **Working** |
| Unattended daily sign-in (PIN + TOTP) | **Built** 2026-09-27: runs once `DHAN_PIN` and `DHAN_TOTP_SECRET` are set on the server |
| News headlines with sentiment, and market movers (₹999 plan) | **Built** 2026-12-02, off until `DHAN_NEWS_ENABLED` / `DHAN_MOVERS_ENABLED`. Parsing tested against Dhan's own sample answers; no live call made yet. See [News and market movers](#news-and-market-movers). |
| Technical Data (₹999 plan) and Company Info | **Built** 2026-12-03. `GET /api/Dhan/technical` works whenever Dhan is signed in; the daily indicator cross-check is off until `DHAN_TECHNICAL_ENABLED`, the weekly Company Info snapshot until `DHAN_COMPANY_INFO_ENABLED`. Both answers were read live on 3 Dec 2026 and the parsers are pinned to them. See [Technical data and company info](#technical-data-and-company-info). |
| Closing auction recorder (CAS Live Feed, ₹999 plan) | **Built** 2026-12-02, off until `DHAN_CAS_ENABLED=true`. Parser tested against Dhan's documented layout only: the auction starts on 7 Dec 2026, so nothing could be recorded before it. See [Closing auction](#closing-auction-cas-live-feed). |
| 200-level depth recorder (Full Market Depth, ₹999 plan): the NIFTY near-month future all session | **Built** 2026-12-03, off until `DHAN_DEPTH200_ENABLED=true`. Subscribe and packet layout checked on the socket on 3 Dec 2026 (market closed); the session's update rate not seen yet. See [200-level depth](#200-level-depth-full-market-depth). |
| Trades recorder for the footprint (live market feed, Full mode): every trade-bearing packet of the NIFTY near-month future, unconflated, all session | **Built** 2026-12-07, off until `DHAN_TRADES_ENABLED=true`. Packets read with the live feed's own decoders; tested against built packets only, no session recorded yet, so the trade rate and how often Dhan merges several trades into one packet are not known. Markets → Footprint draws it (`GET /api/Dhan/trades/footprint`, built 2026-12-07). See [NIFTY future trades for the footprint](#nifty-future-trades-for-the-footprint) and [Footprint chart](#footprint-chart). |
| F&O stock option chains (near month, ATM±10), and their contracts' 1-minute bars with OI after the close | **Built** 2026-12-03, off until `DHAN_STOCK_CHAINS_ENABLED=true`. The request and answer shapes were checked against the live API on 3 Dec 2026 (market closed); no session recorded yet. See [F&O stock option chains](#fo-stock-option-chains). |
| Five-year backfill of the F&O stocks: their 1-minute candles, and their expired options' 1-minute bars with OI (nearest and next monthly expiry, ATM±3, CE and PE) | **Built** 2026-12-07, off until `DHAN_STOCK_BACKFILL_ENABLED=true`. Request rules read on the live API on 7 Dec 2026. Runs outside market hours only, behind the desk's own calls. See [Five-year stock backfill](#five-year-stock-backfill). |
| US stocks at night (Global Stocks Live Feed): about twenty US listings as minute bars, and the morning's overnight line | **Built** 2026-12-04, off until `DHAN_GLOBAL_ENABLED=true`. Subscribe, packet layout and trade-time encoding read on the socket on 4 Dec 2026 during the US session. Dhan lists none of the five Indian ADRs. See [US stocks at night](#us-stocks-at-night-global-stocks-live-feed). |
| Orders | Not built |

## What the platform takes from Dhan

Dhan is the primary market-data source whenever it is signed in; FYERS is the
backup. The Dhan connector page shows each of these as on or off, live.

| Data | How | Where it lands |
| --- | --- | --- |
| Ticks: last price, best bid and ask with sizes, 5-level depth, volume, OI, day OHLC | Live feed, Full mode for F&O and MCX, Quote mode for indices and equities | `live_ticks`, `live_quotes_latest`, 1-minute bars, the Redis tick stream |
| Option chain: every strike's OI, previous OI, volume, IV, delta, gamma, theta, vega, bid and ask | Chain recorder, once a minute, nearest expiry; for NIFTY, BANKNIFTY and SENSEX also the next expiry and the nearest monthly, every 5 minutes | `option_chain_snapshots` with source `dhan`: the chain page, OI history and replay read it (the nearest unless an expiry is named) |
| History with OI | History router (fallback behind FYERS and TrueData) | `candles` |
| News headlines: title, summary, Dhan's sentiment, category, publish time, ISIN and NSE/BSE codes | News recorder, every 5 minutes 08:00–16:00 IST on trading days, every 30 minutes otherwise | `dhan_news_items`; Ira's "News" section; the overnight line of Ira's morning briefing |
| Market movers: price gainers and losers, OI gainers and losers, top volume, highest OI, with PCR for options | Movers recorder, every quarter hour of the session, eight rankings | `dhan_market_movers`; Ira's "Movers" section on the hour and at the close |
| Technical indicators: SMA and EMA 5–200, RSI, MACD histogram, Stochastic, ATR, ADX, pivots, for an NSE share or an index on 1/5/15-minute or daily candles | On request (`GET /api/Dhan/technical`), and the 16:30 cross-check of the desk's own indicators | Not stored when read; the cross-check's comparisons in `dhan_technical_checks` |
| Company fundamentals: market cap, sector, PE, PB, ROE, ROCE, debt, dividend, promoter/FII/DII/public holding with the quarter's change | Weekly snapshot of the F&O stocks, Saturday 08:00 IST | `dhan_company_info`, one row per stock per week, with Dhan's answer as JSON |
| NSE's closing auction: IEP, quantities at it, 5-level depth, imbalance, reference price; each index's indicative close | Closing-auction recorder, 15:28–15:42 IST on trading days from 7 Dec 2026, its own socket | `dhan_cas_packets`, every packet with its bytes |
| The NIFTY near-month future's order book, 200 levels a side | Depth recorder, two minutes before the open to two after the derivatives close on trading days, its own socket | `dhan_depth200_updates`: a snapshot a side a minute, and the levels that moved in every packet between |
| The NIFTY near-month future's trades, unconflated: LTP, LTQ, trade time, cumulative volume and its rise, the best bid and ask before and after, for the footprint chart | Trades recorder, fifteen minutes before the open to two after the derivatives close on trading days, its own socket | `dhan_trade_packets`: a row per packet that carried a new trade |
| F&O stock option chains: the near month's ATM±10 strikes, with the same fields as the index chains | The chain recorder, in the chain calls each minute's index chains leave: about one stock a minute | `option_chain_snapshots` under the stock's name (`RELIANCE`), source `dhan` |
| 1-minute bars with OI of every stock-option contract recorded that day | After the derivatives close, one intraday call per contract | `option_contract_bars` |
| US listings (the India 50 fund, SPY, QQQ, large US names; the Indian ADRs if Dhan lists them): trades and Dhan's OHLC, previous close, price band, 52-week range | US stocks recorder, each US session (the Indian night), its own socket | `dhan_global_bars` (a minute bar per listing), `dhan_global_sessions` (a row per listing per session); the overnight line of the 08:45 morning job and Ira's 09:10 briefing |

## Setting it up

Dhan needs an active **Data APIs** subscription, which Dhan charges for
separately from trading, and these values from Dhan's web console (*DhanHQ
Trading APIs*):

| Value | Where it goes | Notes |
| --- | --- | --- |
| Client ID | `Dhan:ClientId` or `DHAN_CLIENT_ID`; editable on the Connectors page | Shown on the Dhan profile. |
| API key | `Dhan:ApiKey` or `DHAN_API_KEY` | Valid 12 months. Generated with the redirect URL below. |
| API secret | `Dhan:ApiSecret` or `DHAN_API_SECRET`; editable on the Connectors page | Stored encrypted when saved from the console. |
| PIN (for the automatic sign-in) | `Dhan:Pin` or `DHAN_PIN` | The account's Dhan PIN. **Server only.** |
| TOTP secret (for the automatic sign-in) | `Dhan:TotpSecret` or `DHAN_TOTP_SECRET` | The base32 secret Dhan shows once when TOTP is set up. **Server only.** |
| Access token (optional) | `Dhan:AccessToken` or `DHAN_ACCESS_TOKEN` | A 24-hour token pasted from the console. Used only while nobody has signed in today, and never once the token's own expiry (read from the JWT) has passed. |

The `Dhan:*` keys go in `appsettings.Local.json`, which is never committed. The
`DHAN_*` names are environment variables. On the server, put them in `.env`:
every deploy regenerates `appsettings.Local.json` from it
(`scripts/_gen_local_settings.py` writes the Dhan section, never the access
token), and every API start, by the desk or by the morning job, loads `.env`
into its environment.

**Redirect URL** registered with the API key: `https://openfno.com/api/dhan/callback`.
It must match character for character.

### The daily sign-in (Connect)

Dhan tokens last 24 hours, so, as with FYERS, someone signs in once a day. It
takes one click and one login:

1. On **Connectors → Dhan**, press **Connect**. The platform asks Dhan for a
   consent with the API key and secret, and opens Dhan's login page. Dhan allows
   25 consents a day.
2. Sign in on Dhan's site with your Dhan login and 2FA.
3. Dhan returns to `/api/dhan/callback` with a one-time `tokenId`. The platform
   exchanges it for the day's access token and saves it encrypted as the
   connector's session. You land back on the Dhan connector page, marked
   connected.

**Safeguards:**
- **Pinned account.** The callback accepts a sign-in only for the configured
  client ID. A sign-in to any other Dhan account is refused and nothing is saved.
- **Token order.** Every Dhan call uses the signed-in session while it is valid,
  and falls back to a pasted token only when there is none.
- **Separate from FYERS.** The platform's broker session (used by the FYERS feed,
  history sync and backtests) is scoped to FYERS. A Dhan sign-in can never be
  handed to them, and a FYERS disconnect no longer signs Dhan out.

### The automatic sign-in (PIN + TOTP)

With the PIN and TOTP secret set, the desk takes the day's token itself, through
Dhan's `POST https://auth.dhan.co/app/generateAccessToken?dhanClientId=…&pin=…&totp=…`.
The token is saved exactly where Connect saves it, so the feed and every call
pick it up the same way. Connect keeps working alongside it.

**One-time setup, by the account holder:**
1. On web.dhan.co, *DhanHQ Trading APIs* → **Setup TOTP**. Dhan shows a QR code
   and the secret behind it. Add it to an authenticator app too, and confirm a
   code, so the account can still be reached by hand.
2. On the server, add to `.env` (never to the Mac's; see below):
   `DHAN_PIN=…` and `DHAN_TOTP_SECRET=…`.
3. Run `python3 scripts/_gen_local_settings.py`. The API reloads the file by
   itself; no restart.
4. On **Connectors → Dhan**, the *Automatic sign-in* panel shows **On**. Press
   **Sign in now** once to prove it end to end.

**When it signs in** (`DhanAutoSignInPolicy`, weekdays IST): at the later of
**08:00** and **two minutes after the last token ends**, and never while a token
is live. The worker looks once a minute and wakes for that exact moment.

On 30 Sep the last token ended at 08:00:02, the sign-in went at 08:00:11, and
Dhan answered "Invalid TOTP" to a code from the same secret that had worked the
day before. The likeliest reading is that Dhan will not issue a token while it
still counts the last one as live. Two older rules signed in while a token was
live (ten minutes before its end, and between 08:00 and 08:40 when it would end
before tonight's close); both are gone. A token that ends in the session (a
Connect pressed at 13:00 ends at 13:00 the next day) is replaced two minutes
after it ends, and the 08:45 job asks for Connect when the token will not last
to the MCX close; the morning job's own sign-in call is held back (409) while
the last token is live.

Each day's token lasts exactly 24 hours, so waiting two minutes past the last
one moves the sign-in about two minutes later each day (08:00, 08:02, 08:04 …);
the weekend, when nothing signs in, puts Monday back at 08:00. Nothing happens
before 08:00, even with no token at all: a token that died at midnight was once
tried for at 00:00:30, which could use up the day's tries before the morning.

**A refused code is tried again; a refused PIN is not.** When Dhan's reason is
about the TOTP code ("Invalid TOTP"), the same sign-in sends up to two more
codes, each read one second into a new 30-second step, so all three go within
about a minute (the console's request must finish inside Cloudflare's 100
seconds). Anything about the PIN, credentials or a lock stops the day at once.
Wording not recognised gets one more code, then stops.

**Three refused codes pause the day; they do not stop it.** After a sign-in whose
three codes were all refused as the code, the machine waits 5 minutes and sends
one code, and so on, up to 6 such codes: at most 9 codes a day. A later code that
Dhan takes clears everything, as any sign-in that works does. A later refusal
about the PIN, or in wording not recognised, stops the day at once with no second
code. A later code that gets no answer from Dhan comes under the rule for an
unreachable Dhan below and does not count. During a pause neither the worker nor
the morning job sends a code; the job's call gets 409, "Not tried: … next try at
HH:mm IST", and the page shows **Paused**. **Sign in now** always tries, up to
three codes as ever, and those count towards the 9 and restart the 5 minutes.

Why: on Tue 3 Nov Dhan answered "Invalid TOTP" to the codes sent at 08:02:02,
08:02:31 and 08:03:01, and that stopped the day, as three refused codes then did,
so the 08:47 job said "Not tried: stopped for today" and nothing recovered until a
person pressed **Sign in now** at 09:06:25, when the first code, from the same PIN
and secret, was accepted. The server's clock was exact, and the same sign-in, two
minutes after the last token, worked on most weekdays in October. The refusal
comes and goes (28 and 30 Sep too) and its cause is not known; Dhan's documentation
says nothing about lockouts or limits. The limit of 9 is there because repeated
refusals could lock the account.

**When it stops:** a refused PIN, 9 refused codes, two refusals with unrecognised
wording, or a value missing or malformed stops the automatic tries for the rest of
the IST day, with one Telegram message. Repeated wrong PINs can lock the account.
Dhan unreachable (no answer, a 5xx, 408 or 429, or a token Dhan issued that could
not be saved) is tried again after 15 minutes, three times a day.

**The 08:10 alert.** On a trading day with no valid token at 08:10 (later when
the last token only let the sign-in start late, by 08:40 for a token that ended
by then; a token ending after 08:40 gets its sign-in first, so one ending at
09:06 is said at about 09:11), one Error
message on Telegram says the automatic sign-in failed and to press Connect
before 08:45, whatever the cause. The same moment, if the clock calls the token
good, Dhan's profile is asked once whether it is: nothing else asks Dhan between
the MCX close and the feeds.

**A token Dhan ends early.** A token made on web.dhan.co, a renewal or a
revocation ends the desk's token before its 24 hours. When a call is refused
(401, DH-901, 807 to 810) and Dhan's profile then refuses the same token too, the
token is blanked on its session row, which needs no new column: every check reads
it as not signed in, the page shows **Dhan refused the token**, and the alert goes
within a minute (from 08:10 on a trading day; a token due to end by 08:40 is
replaced first, and the alert waits for that). The row keeps its issue time, so
the token's due end is still known, and the automatic sign-in still waits two
minutes past that end: it does not ask for another sooner, least of all in the
session, while Dhan may still count that one as live. Connect or **Sign in now**
replaces it at any time. A lapsed data plan (806) is not this; a new token would not fix it. The
feed's own 807 to 810 do not reach this path: the chain recorder's next call, or
the 08:10 question, does.

**Disconnect holds.** After **Disconnect**, the automatic sign-in and the morning
job's call stay off (409) until someone presses Connect or **Sign in now**, on any
later day too. An inactive session row is the hold: any new token makes the row
active again, so there is no second flag to fall out of step. The page shows
**Held after Disconnect**, and each trading morning still gets the 08:10 alert
saying so, since the desk then has no Dhan feed; a Disconnect pressed after that
day's alert fell due is not announced back to the person who pressed it.

The stop **survives API restarts.** It is saved in `system_settings` under
`dhan.autosignin.stopped` as the IST day and a fixed reason
(`2026-09-29: Dhan refused the PIN or the code`, never the PIN). The worker
reads it back at startup, and every automatic try (the worker's or the morning
job's) reads it again first. When it was kept in memory only, the 08:45 restart
and every deploy wiped it, and the next try would have sent the same wrong PIN
again. A stop from an earlier day is ignored. If the setting cannot be read, no
automatic try is made: that costs a morning of pressing Connect, where trying
could lock the account.

The pause and the count **survive API restarts too**, or a restart would buy nine
more codes. They are saved under `dhan.autosignin.codes` as the IST day, the codes
spent and the next try (`2026-11-03: 3 codes, next at 2026-11-03T02:38:01Z`, never a
code). The count is saved before the codes go, not after Dhan answers, so even a
restart with a code on its way cannot start it again, and a machine that cannot
save it does not send (a person's press goes regardless). A first sign-in counts
its three together, so after a crash the count can read high, never low; a restart
in that moment waits the 5 minutes as if they had been refused. The count covers
one IST day, the next morning starts again with three codes, and a sign-in that
works removes the setting. That makes one extra write and one delete on an ordinary
morning, and no migration.

**Sign in now** on the page always tries, whatever is saved, and a sign-in that
works clears the saved stop. To take the automatic sign-in off for longer, set
`Dhan:AutoSignIn:Enabled` to false; the morning job's call then gets 409 too.

**Safeguards:**
- **Server only.** Two hosts holding the PIN would each take the account's token
  on their own schedule.
- **The PIN never reaches a log.** Dhan takes it in the query string, so the
  HTTP client for this call is registered with no request logging at all, and a
  refusal repeats only Dhan's reason fields, never the response body.
- **Pinned account**, as for Connect: a token for any other client ID is refused.
- **One code, one sign-in.** Sign-ins run one at a time. A machine that asks
  within 2 minutes of a sign-in gets that one back without asking Dhan (the
  worker and the morning job can both decide "no token" at the same moment).
  No code is sent from the same 30-second TOTP step as the one before; it waits
  for the next step.
- **Not cancelled by the caller.** The morning job's `curl` gives up after 30
  seconds; the sign-in carries on, so a token Dhan has issued is still saved.
- A sign-in says what it did on Telegram (Connector category), and the panel shows
  the last try and when the token it took ends. Refused codes make few messages: one
  at the first refused sign-in saying it keeps trying until about HH:mm IST, one at
  the final stop, and the usual success message saying how many Dhan refused first.
  A machine's later code sends none; it is in `api.log`. A person's press that fails
  still hears back.
- **Every code is logged** in `api.log` with the IST time it was read, how many
  seconds into its TOTP step, whether the last token was still valid (and for
  how long) or when it ended, and Dhan's reason fields, with the PIN, secret and
  code taken out even if Dhan echoed them.

## Checking it

| Endpoint | What it answers |
| --- | --- |
| `GET /api/Dhan/status` | Token accepted? Where did it come from (sign-in or configuration)? Valid until when? Data plan active? Read from Dhan's own profile, so "configured" is never mistaken for "working". |
| `GET /api/Providers/dhan/auth-url` | Dhan's login page for today's sign-in. The Connect button calls this. |
| `GET /api/dhan/callback?tokenId=` | Where Dhan returns after the sign-in. Open to the browser, pinned to the configured account. |
| `GET /api/Dhan/session` | The client id and token the live feed connects with (admin or Service account only). |
| `GET /api/Dhan/auto-sign-in` | Is the automatic sign-in set up (names what is missing, never a value), its morning window, and what it last did. |
| `POST /api/Dhan/auto-sign-in?trigger=console` | Sign in now with the PIN and a TOTP code. 200 with the token's end; 400 when Dhan refused or a value is missing; 502 when Dhan was not reached. `trigger=morning job` gets 409 without asking Dhan when the automatic sign-in is switched off, stopped for today (including a stop saved before a restart), or pausing after a failure; within 2 minutes of a sign-in it gets 200 with that one. |
| `POST /api/Providers/dhan/test` | History probe: BANKNIFTY index, 15-minute bars, last 7 days. It returned 100 bars in 0.6 s. |
| `GET /api/Dhan/expiries?underlying=NIFTY` | Expiries Dhan lists, nearest first. |
| `GET /api/Dhan/chain?underlying=BANKNIFTY&expiry=2026-09-29` | The whole chain, plus peak call and put OI strikes and put/call OI ratio. |
| `POST /api/Dhan/instruments/import` | Downloads Dhan's instrument master and maps every live instrument. About a minute. |
| `POST /api/Dhan/instruments/resolve` | Dhan ids for canonical symbols; the live feed subscribes with this. |
| `GET /api/Dhan/universe` | What the live feed streams beyond the recording list, with the prices the strikes were centred on and any warnings. |
| `GET /api/Dhan/chain-poller` | Is the chain recorder on, and what each underlying's last round did (recorded, idle because its market is closed, or failed and why). `laterOutcomes` is today's last attempt at each later expiry, kept apart from the nearest's `outcomes`. |
| `POST /api/Dhan/chain-poller/start` and `/stop` | Turns the recorder on or off until the end of the IST day, surviving API restarts. The next day starts from `Dhan:ChainPoller:Enabled` again. |
| `POST /api/Dhan/chain-poller/capture?underlyings=CRUDEOIL` | One round now. Closed markets are skipped unless `evenIfClosed=true`. |
| `GET /api/Dhan/cas` | The closing-auction recorder: on or off, today's window, how many processes started today and what the last one did, and today's stored packets by kind. |
| `GET /api/Dhan/cas/universe` | What the recorder subscribes: the F&O stocks as NSE_EQ instruments, then the NSE indices, with a warning for any stock that has no Dhan id. |
| `POST /api/Dhan/cas/packets` | The recorder's packets, about two seconds' worth a post. A batch with one bad packet is refused whole (400). |
| `GET /api/Dhan/news?limit=50` | The latest headlines recorded, newest first, each with `heardAs`: `watchlist`, `F&O`, `index`, or null when Ira is not told about it. |
| `GET /api/Dhan/movers` | The latest movers snapshot, by query and rank. |
| `GET /api/Dhan/technical?symbol=RELIANCE&interval=D` | Dhan's indicators for an NSE share or an index now, each named, with its parameters, scale and Dhan's reading. `interval` is `D`, `1`, `5` or `15`. 400 for anything but a share or an index, 404 for a share with no Dhan id, 429 past the day's ceiling, 502 when Dhan refuses. |
| `GET /api/Dhan/technical/cross-check?day=2026-12-04` | A day's cross-check (the latest when no day is named): each symbol and candle length with its verdict and every value against its tolerance. |
| `POST /api/Dhan/technical/cross-check` | The cross-check now, for the last session that is over; stored, no alert sent (the answer's `alert` is the text the scheduled run would send). 409 while the session runs. |
| `GET /api/Dhan/company-info?symbol=RELIANCE&weeks=52` | An F&O stock's latest weekly Company Info in full and its history, newest first. From the store; no call to Dhan. |

All of them are admin-only, except `session`, `resolve`, `universe`, `cas/universe`,
`cas/packets`, `technical` and `company-info`, which the Service account (behind the
live feed, the closing-auction recorder and the desk's other machine callers) may
call too.

## Every trading day

`scripts/market-open.sh` runs at 08:45 IST on the server:

1. Holiday check (System → Calendar). On a holiday nothing starts.
2. **Instrument master refresh** from FYERS's symbol masters
   (`POST /api/Instruments/masters/refresh`, the console's Data → Overview →
   Symbol masters → Download latest), so a new weekly series is on the
   platform before step 4 maps it. The script waits up to five minutes (never
   past 09:12) and logs each master's inserted, updated and skipped counts. A
   failure or a timeout is a warning, and the day goes on with the master as it
   is. Until 15 Oct this was done by hand only; on 14 Oct the master was from
   9 Sep, NIFTY ran on the monthly contract and no NIFTY chain was recorded.
3. **Dhan status.** If Dhan is not signed in, the script asks the API for the
   automatic sign-in first (when it is set up). If that fails too, a
   notification asks for Connect, and the script waits until 09:12. If the token
   ends before the MCX close, it takes a fresh one the same way (nothing streams
   on Dhan yet), and otherwise says so.
4. **Instrument import**, so the day's new strikes and expiries have Dhan ids.
5. **Dhan feed** started from Data → Feeds, and the **chain recorder** switched on.
6. FYERS sign-in wait, as before, for the strategies.
7. The FYERS feed and its chain poller are **not** started while Dhan is the
   feed.
8. After the open, the script counts fresh prices. If the Dhan feed delivered
   none, it stops it and starts the FYERS feed instead; Dhan's chain keeps
   recording.
9. It deploys the plan (`config/morning-plan.txt`) into every account, then,
   a minute later, **counts the live runs against the plan** and sends the
   answer to Telegram: `Morning plan 23/23 live`, or `Morning plan SHORT 21/23
   live — <account> <strategy> <underlying>: <why it ended>`. A short or unread
   count exits 2. A runner that dies, or a run that lasts under a minute, is
   also a warning on its own, not an ordinary "stopped" message.

Only one live feed runs at a time. Bars and latest quotes are kept per symbol,
not per vendor, so two feeds on one contract would build a bar from two vendors'
volume counters.

**Operator's one job:** none, once the automatic sign-in is set up; the
Telegram message at about 08:00 says it worked. Without it, press **Connect** on
Connectors → Dhan before 09:00. Either way the feed picks up a new token by
itself; nothing needs restarting.

### When Dhan goes silent during the session (automatic failover)

Step 8 covers the open. For the rest of the session the API's
`FeedFailoverService` does the same job: on 24 Sep the last Dhan tick was
11:27:36 and FYERS took over at 11:34:06 only because someone switched by hand;
unattended, all 26 runs would have stayed blind until the 15:30 square-off.

**It ships as a dry run** (owner's decision, 27 Sep): it watches, logs what it
would do and sends one message per incident, and changes nothing.

- **When it looks.** Every 15 s from 09:20 IST while NSE is open, and only while
  Dhan is the feed: the Dhan feed runs and neither the FYERS nor the Angel One
  feed does.
- **What it measures.** The newest live tick per exchange (NSE with NFO, BSE
  with BFO, MCX) in Redis `market:ticks`, the stream the strategies read. The
  measurement is Sentinel's feed-silent rule: the tick's `receivedUtc`, replays
  ignored, the age taken from the later of the tick and the 09:15 open.
  `live_quotes_latest` is not used: it keeps every symbol's last price forever
  (127 "prices" from the previous evening on 10 Sep).
- **What counts as silent.** NSE, or BSE once it has ticked today, older than
  **150 s on two checks in a row**, with the Dhan process up for more than
  180 s. MCX is reported but never acted on. The thresholds are staged so each
  layer gets its turn: at 90 s Sentinel opens an incident and the runners log
  `FEED STALLED`; at 120 s the feed rebuilds its own connection (`WATCHDOG`); at
  150 s on two checks the failover acts; a runner's stall reaches Telegram at
  180 s.
- **Which backup: Angel One first, then FYERS** (owner, 2 Dec 2026; the morning
  job's order since then, and the session's since 22 Dec). Angel One signs
  itself in, so the switch never waits for a person. It is tried when an Angel
  One feed is registered and its app is set up; otherwise FYERS, as before.
- **FYERS is checked with a real call**: `/api/v3/profile` with the token the
  FYERS feed would be handed. "Authenticated" in our own table is not proof (10 Sep).
- **Dry run.** Logs `FEED FAILOVER (dry run) would switch: Dhan → <Angel One or
  FYERS>; <ages per exchange>; <Dhan pid, uptime>; FYERS: <answer>; at HH:mm:ss IST` and sends **one**
  System-channel message per incident, with Dhan's `/profile` answer and the
  feed's last heartbeat. Writes nothing.
- **Live** (`FeedFailover:DryRun` false). Records `feed.failover.<date>` in
  system settings first, then does what `market-open.sh` does at the open:
  - **With Angel One:** stops the Dhan feed and starts the Angel One feed, and
    expects fresh ticks within 90 s. If none come (or the feed does not start),
    it stops Angel One and starts the FYERS feed and its chain poller when FYERS
    is signed in, and expects FYERS ticks within 90 s. When FYERS is not signed
    in, it starts the Dhan feed again rather than leave nothing running, and
    asks for a FYERS sign-in and a switch by hand.
  - **Without Angel One:** stops the Dhan feed and starts the FYERS feed and the
    FYERS chain poller, and expects fresh FYERS ticks within 90 s.

  Dhan's chain recorder keeps running throughout. It sends one critical alert
  with the cause and the result. Angel One refuses calls from any IP but the one
  registered on its SmartAPI app, so after a server move that IP and
  `ANGEL_STATIC_IP` must be updated, or Angel One sends nothing and the switch
  goes on to FYERS. **At most one
  switch a day**, surviving API restarts; it **never switches back**. Return to
  Dhan by hand on Data → Feeds.
- **FYERS not signed in, and no Angel One.** `Dhan silent and FYERS not signed
  in — sign in to FYERS` every 10 minutes while the silence lasts; a live
  failover switches as soon as the sign-in lands.
- **An incident ends** when the ticks are fresh again: `FEED FAILOVER: recovered
  after Ns` in the log, once. The recovery is not sent.

**Turning the dry run off.** On the server, in
`src/AlgoTrading.Api/appsettings.Local.json`:

```json
"FeedFailover": { "DryRun": false }
```

It is read at every check, so no restart is needed. `"Enabled": false` switches
the service off entirely. To keep it from switching for the rest of one day,
write any value to the `feed.failover.<yyyy-MM-dd>` system setting.

**Judging a dry run.** All lines are in `logs/api.log`, prefixed
`FEED FAILOVER`:

| Line | Meaning |
| --- | --- |
| `FEED FAILOVER: dry run (logs and one message per incident; switches nothing) — checks every 15 s …` | The service started, and in which mode. |
| `FEED FAILOVER: Dhan ticks stale on one check at HH:mm:ss IST — …` | One stale check. Followed by nothing when the feed's own reconnect fixed it. |
| `FEED FAILOVER: Dhan feed silent at HH:mm:ss IST — …` | Two stale checks: an incident. |
| `FEED FAILOVER (dry run) would switch: …` | FYERS answered, so a live run would have switched here. Once per incident. |
| `FEED FAILOVER: Dhan says: …` | Dhan's `/profile` and the feed's last heartbeat at that moment. |
| `FEED FAILOVER: Dhan silent and FYERS not signed in at …` | Would have switched but could not; repeats every 10 minutes. |
| `FEED FAILOVER: recovered after Ns (silent since …, fresh at …)` | The incident's end. A short gap after a `would switch` line means the switch would not have been needed. |
| `FEED FAILOVER: incident closed without a switch — …` | Someone switched by hand, Dhan was restarted, or the session closed. |
| `FEED FAILOVER: not acting — today's one switch was already made (…)` | The day's switch is used. |

## Live feed

The adapter is `market_data/live/vendors/dhan.py`, started from Data → Feeds like
every other vendor.

- **Credentials** come from `GET /api/Dhan/session`, so the daily Connect is
  all it needs. `.env` (`DHAN_CLIENT_ID`, `DHAN_ACCESS_TOKEN`) is the fallback,
  then the environment the feed started with. A token whose own expiry (the
  JWT's `exp`) has passed, or is under a minute away, is skipped from every
  source: Dhan accepts a socket on a dead token and drops it without a reason,
  which on 16 Sep meant 238 reconnects and a blocked client id. A refused token
  is remembered and skipped too. When the feed runs on a fallback, its log says
  why each earlier source was passed over, for example
  `the API has no Dhan session (404: …); the token from .env expired 15 Sep 15:20 IST — using the Dhan credential from …`.
  With nothing usable left it does not connect: it waits, checking every 30 s,
  for a different token.
- **What it streams:** the recording list, plus the universe from
  `GET /api/Dhan/universe`, asked again every 5 minutes so strikes follow the
  market:
  - the six indices;
  - the two nearest futures of each index, CRUDEOIL(M), NATURALGAS, GOLD(M) and
    SILVER(M);
  - five strikes either side of at-the-money for the nearest expiry of each
    index, CRUDEOIL and NATURALGAS; on an expiry day, the next expiry too.
  - Prices for at-the-money come from Dhan's last price. When the exchange is
    closed they fall back to the last recorded quote, candle or chain spot.
- **One update a second per contract** (`DHAN_MIN_TICK_INTERVAL_MS`, default
  1000). Dhan sends about ten a second per contract in Full mode, and the server
  records every update it receives. Each update sent carries the latest merged
  state, and a contract's last change is always sent, even if it then goes quiet.
- **Depth** (five levels) is stored with each tick in the database, but left
  out of the Redis stream that strategies read.
- **Why it reconnected.** Each time the feed's watchdog rebuilds the connection
  (the vendor refused the login, the credential was rejected, the socket stayed
  down, or it stayed up and carried nothing), the cause goes to the System
  channel as well as the feed's log, at most once per cause per 10 minutes
  (`core/live/watchdog_alerts.py`). On 25 Sep the desk got 572 feed alerts and
  none of them said why.

Measured on MCX on 2026-09-14: 66 contracts, about 55 updates a second in total,
with price, bid and ask with sizes, volume, OI and exchange time on every quote.

Settings, all optional, in the `Dhan:Universe` section: `StrikesEachSide` (5),
`FuturesPerUnderlying` (2), `IndexUnderlyings`, `McxFutureUnderlyings`,
`McxOptionUnderlyings` (comma-separated).

## Read path

### What went wrong on 28 Sep 2026

From 09:16 IST, when the 23 strategy runners started, the 2-vCPU server ran at
a load average of 10 to 23. The Dhan feed kept going "connected but silent for
120 s", its watchdog rebuilt the connection, and the runners logged FEED
STALLED for 90 to 130 s every 4 to 6 minutes. At 10:36 the socket's kernel
receive queue grew from 750 KB to 958 KB in 25 s. Dhan was sending; the feed
was not reading fast enough.

The socket thread did everything for every frame. It decoded the packet,
merged and conflated it, priced option greeks, and handed the ticks on, which
included one synchronous Redis write per tick. It also waited on the lock the
conflation flusher held across its own Redis writes. It topped out near 300
frames a second, and each of the 23 runners then decoded every one of the ~300
contracts' ticks only to keep its own index.

Whether Dhan stops sending once our receive window is full, and for how long,
is inferred. It is not proven.

### How it reads now

- **The socket thread only reads.** Per frame it reads the header, looks up the
  instrument, and keeps the frame as that instrument's latest packet of its
  kind (Full, Quote, OI and so on). It takes one lock, held only for that
  store. It never decodes a price, never takes the conflation lock, and never
  prints, publishes or calls the API in normal running. Disconnect,
  market-status and unknown-code packets are still handled on the spot, as
  before.
- **One `dhan-emit` thread hands on.** Every `DHAN_EMIT_PERIOD_MS` (100) it
  swaps the stored packets out. It merges each instrument's packets in the
  order their latest copies arrived and applies the same conflation rule as
  before: one tick per contract per second, the first after a quiet second at
  once. Then it hands the ticks on in one call. A pass that carries several
  packets for one contract sends its merged state once. A packet superseded
  before a pass is never decoded. The only field that can differ is one the
  superseded packet carried and the newest one sends as zero: the value from
  before the pass stays (pinned by a test).
- **Storage first, then one Redis write.** The runner hands every tick to the
  API's pump, then writes the whole batch to `market:ticks` in one pipelined
  round trip, never retried. The stream has its own Redis client that gives up
  after `FEED_REDIS_TIMEOUT_SECONDS` (2) with no retries. redis-py's default
  retries ten times on a 5 s timeout, so one write to a hung Redis could hold
  the feed for about a minute. After a failed write the stream is left alone
  for 5 s. The ticks still reach the API, and are counted as not published.
- **The process favours the socket.** The GIL switch interval is
  `FEED_GIL_SWITCH_MS` (1 ms; Python's is 5 ms). The objects startup made
  (numpy, scipy and vollib for the greeks, loaded at startup now) are frozen
  out of the cyclic GC (`FEED_GC_FREEZE`), so a full collection, which stops
  every thread, has far less to walk. The load test caught one such pass at
  391 ms.
- **The runners read less, and give way.** Each runner keeps only its spot:
  every other entry is passed over on the stream's `symbol` field without
  decoding its JSON (`RUNNER_STREAM_FILTER`). It reads in batches of
  `RUNNER_STREAM_BATCH_MS` (100), and runs at `RUNNER_NICE` (10), set before
  it starts a thread. `market:ticks` itself is unchanged: Sentinel, the pager,
  the feed failover and the Worker read every symbol on it.

Every switch is read when the process starts and restores the old behaviour
for its piece alone. See `.env.example`, where the value that restores 28 Sep
is shown in brackets.

| Switch | Default | 28 Sep behaviour |
| --- | --- | --- |
| `DHAN_INGEST` | `emitter` | `inline` |
| `DHAN_EMIT_PERIOD_MS` | 100 | none needed (the old flusher also woke every 100 ms) |
| `FEED_STREAM_BATCH` | 1 | 0 |
| `FEED_REDIS_TIMEOUT_SECONDS` | 2 | 0 |
| `FEED_GIL_SWITCH_MS` | 1 | 0 |
| `FEED_GC_FREEZE` | 1 | 0 |
| `FEED_FRAME_SILENCE_SECONDS` | 45 | 0 |
| `FEED_BACKLOG_ALERT_KB` | 128 | none needed (an alert threshold only) |
| `RUNNER_STREAM_FILTER` | 1 | 0 |
| `RUNNER_STREAM_BATCH_MS` | 100 | 0 |
| `RUNNER_NICE` | 10 | 0 |

### What the feed's log says about it

- **The stats line, every 60 s**, in this form:

  ```
  [dhan] read path: frames F (F/s), K KB/s, pings P, superseded S%, dropped D,
  socket backlog p99 B KB max M KB | emitted T ticks/s, pass p99 X ms max Y |
  stream batches N, p99 Z ms, errors E
  ```

  - **Frames and KB/s**: what Dhan sent in the minute.
  - **Superseded**: packets replaced by a newer one of their kind before a pass
    could hand them on. This is work saved.
  - **Dropped**: packets for an instrument the socket no longer carries.
  - **Socket backlog**: the kernel's unread bytes, sampled once a second. This
    is the Recv-Q that `ss -tn` shows.
  - **Pass**: how long the emitter's passes took.
  - **Stream**: the Redis writes, and the publish errors since the feed started.
- **`FALLING BEHIND: N KB unread on the socket for 10s (emit pass p99 X ms)`**:
  ten one-second samples in a row at or above `FEED_BACKLOG_ALERT_KB` in open
  session. It is said once per episode, and carried as the heartbeat's
  `lastError` until ten samples in a row fall below the line. It then says
  `socket drained again after Ns`. Nothing is restarted for it: a reconnect
  would lose the unread bytes and serve the same load again. If it shows up
  live, the in-process reader is not enough (see the next steps).
- **`connected but silent for Ns in open session (no frame at all, not even a
  ping)`**: no frame of any kind, including Dhan's own ping every 10 s, for
  `FEED_FRAME_SILENCE_SECONDS` (45). The line is dead, and the watchdog
  rebuilds it without waiting for the 120 s no-tick rule. That rule still
  covers a line that pings but carries no prices, and the time before the
  first frame. Like that rule, it follows NSE's hours, so it does not run in
  the MCX evening session. It starts with "connected but silent", so existing
  log readers still match it.

### Proving it before a session

`tools/feed_loadtest/` (Python engine) runs the real feed, the real Redis
publisher and the real runner reader on two pinned vCPUs of Docker Desktop's
Linux VM. They run against a local fake Dhan that sends TLS websocket frames
(one TLS record per frame, like Dhan) and pings, and they run beside CPU
burners and 23 runner emulators:

```
src/AlgoTrading.PythonEngine/tools/feed_loadtest/matrix.sh            # every case, 3 trials
src/AlgoTrading.PythonEngine/tools/feed_loadtest/matrix.sh L2 G       # some cases
```

- **Baseline and fix.** It runs the baseline (`BASE_REF`, default `ee27219`,
  unpacked with `git archive`) and this tree side by side.
- **Checks per trial.** It prints PASS or FAIL per criterion: the socket's
  unread bytes, the fake Dhan's pong round trip (the lag Dhan itself sees),
  probe lag to a runner, stored ticks, restarts and cutoffs.
- **Local only.** Nothing in it connects to Dhan, FYERS, Angel or TrueData.
- **Run it on a development Mac, never on the live server.** Its absolute
  numbers depend on how busy that Mac is, so compare the baseline and the fix
  from the same run.

### Rolling back

- **During the session.** Set the piece's switch in `.env` and restart only the
  affected process, and only with the owner's go-ahead: the feed for
  `DHAN_*`/`FEED_*`, the runners for `RUNNER_*`. A runner already running
  keeps its nice value until it restarts.
- **After the close.** Revert the commits.

### Next steps, if the live checks fail

- **P1: frame the websocket ourselves** (`DHAN_WS_READER=own`). This is for
  when live Recv-Q p99 stays above 64 KB. It saves about 3 GIL releases per
  frame, since Dhan sends one TLS record per frame.
- **P1: the TickPump flushers wait on a condition** instead of polling.
- **P1: per-symbol spot streams.**
- **P2: a child-process reader.** It must pass kill -9 tests that leave no
  orphan socket on the Dhan account.
- **Owner decisions.** Quote mode for the extras, or a smaller universe. These
  change what gets recorded, so they are the owner's call.

## Option chain recording

The chain recorder runs inside the API. Each round covers every configured
underlying whose exchange is open: the nearest expiry, one call per underlying.
Dhan allows one chain call every three seconds, so a round of eight takes about
25 seconds. The rows are written through the option chain module with source
`dhan`, under the platform's own contract symbols, matched by strike and CE/PE
(never built from a string).

After the nearest expiries, in the time left before the next round, the recorder
takes the later expiries that are due: the expiry after the nearest and the
nearest monthly, for the underlyings in `LaterExpiryUnderlyings`, each once every
`LaterExpiryIntervalSeconds`. They use the same three-second chain slot, start
only with 10 seconds left before the next round, are cut short when Dhan is still
answering as it begins, and are skipped for an underlying whose nearest failed in
that round. Their failures log as information: they are reference chains for the
page, and the nearest's warnings already say when Dhan itself is refusing. See
[Option chain](../option-chain/) for which expiries these are and which one a
read gets.

| Setting (`Dhan:ChainPoller`) | Default | |
| --- | --- | --- |
| `Enabled` | false | On only on the host that records. Dhan's chain limit is per account, so two hosts polling would starve each other. |
| `IntervalSeconds` | 60 | Between the starts of two rounds. |
| `Underlyings` | NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, CRUDEOIL, NATURALGAS | An MCX commodity is chained on the future its options are written on: the first expiring on or after the nearest option expiry. |
| `LaterExpiryUnderlyings` | NIFTY, BANKNIFTY, SENSEX | Also record the next expiry and the nearest monthly. Meant for indices; empty records the nearest only. |
| `LaterExpiryIntervalSeconds` | 300 | Between two captures of the same later expiry; never less than `IntervalSeconds`. |

**On and off across restarts.** `Enabled` is false on the server; the morning
job switches the recorder on with `POST /api/Dhan/chain-poller/start`. A start
or stop is saved in `system_settings` (`dhan.chainpoller.enabled`, e.g.
`true on 2026-09-24`) and holds until the end of that IST day, so an API restart
in the middle of the session carries on recording. The next day starts from
`Enabled` again. If the saved value cannot be read at startup, the recorder
starts as configured; if it cannot be saved, the switch still happens and a
warning is logged.

Before this, every API restart switched the recorder off without a word. On
2026-09-24 a restart at 11:28 ended the day's chain at 11:27:49: ChainFlowBuy
blocked on a stale chain on every candle until the close, and the evening's
CRUDEOIL and NATURALGAS chains were lost. On 22 Sep nothing was recorded after
14:58:40.

As a backstop, while NSE is open and Dhan is signed in, a recorder that is off
without anyone having stopped it today sends one Telegram warning a day
(Process category): "Dhan chain recorder is off".

First MCX capture, 2026-09-14 18:24 IST:
- CRUDEOIL: 402 rows. 24 strikes Dhan lists had no platform contract and were skipped.
- NATURALGAS: 184 rows.

## F&O stock option chains

IV and greeks come only from Dhan's option chain call; the live feed carries
neither. A stock's chain that is not recorded on the day is lost. This records
the F&O stocks' chains during the session, and after the close the minute bars,
with OI, of every contract it recorded.

### What is recorded

- **Which stocks.** Every NSE stock with a future listed: the F&O stocks, 218 on
  3 Dec 2026, of which 216 had a Dhan id after the morning's instrument import.
  A stock with no Dhan id or no option listed is left out and named in the status.
- **Which chain.** The nearest expiry (on its expiry day, that day's), read from
  the instruments table. Asking Dhan's expiry list for 216 stocks would cost 216
  chain-class calls.
- **Which strikes.** The at-the-money strike and ten listed strikes on each side
  of it, by the chain's own underlying price: 21 strikes, 42 rows.
- **Where.** `option_chain_snapshots`, under the stock's name (`RELIANCE`), with
  source `dhan` and the same columns as the index chains: last price, change, bid
  and ask, volume, OI, previous OI, IV, delta, gamma, theta and vega. The chain
  page, OI history and `GET /api/OptionChain?underlying=RELIANCE` read a stock as
  they read an index.
- **How Dhan is asked.** A stock is chained on the stock itself: `UnderlyingSeg`
  `NSE_EQ` with its NSE_EQ id. Checked on 3 Dec 2026: RELIANCE (2885) for 29 Dec
  answered 95 strikes, 68 KB, in 19 ms.

### How it shares Dhan's chain limit

Dhan's page says at most ten unique scrips in any 8 seconds. What it enforces is
stricter:

| When | What was asked | What happened |
| --- | --- | --- |
| 30 Oct 2026, every round of the session | Index chains 3.1 s apart, eleven in a round | The eleventh was refused with 805, about 31 s after the first, 75 rounds of 75. Rounds of ten were all answered. |
| Every day since 31 Oct 2026 | Ten chains a minute | All answered. |
| 2 Dec 2026, 09:15 | Six expiry lists and ten chains in one round | All answered: the expiry list does not seem to count. |
| 3 Dec 2026, 01:20 IST | Ten stock chains 0.9 s apart, then an eleventh at 9.0 s | The ten were answered; the eleventh got HTTP 429 with 805. |

So Dhan counts chain calls over a span longer than 31 s and no longer than a
minute. That is about ten chains a minute for the whole account, and the index
chains use eight of them every minute, plus five later expiries every five
minutes. **What is left for the stocks is about one chain a minute.** A full pass
over 216 stocks takes about three and a half hours, so each stock is recorded
about twice a session (375 rounds; 390 from 7 Dec 2026). The every-three-minutes
sweep the documented limit would allow is not on offer.

The stocks are therefore not a loop of their own. They are the last part of the
chain recorder's round:

1. The nearest expiry of every index and MCX underlying, as before.
2. Their due later expiries, in what is left of `ChainCallsPerRound` (10).
3. The stocks, in what is left after both. A stock chain is asked for only:
   - when the round's chain calls so far leave room in `ChainCallsPerRound`;
   - within the round's ten 3.1-second slots (by about 27 seconds after the
     round started; `DhanStockChainSchedule.LatestStart`);
   - when the chain calls of the last `ChainWindowSeconds` (60) leave room
     (`DhanRateGate.ChainCalls`);
   - and not while a refusal is being waited out.

Each round then has the shape Dhan has answered every minute since 31 Oct: at
most ten calls, all in the first half-minute. In a sliding window, a round's call
in place *n* only ever finds before it the previous round's calls after place
*n*. The stocks only take places after the round's nearest expiries, so they can
never be the call that gets a nearest-expiry capture refused, which is the
capture the strategies read. At worst, if Dhan's window is close to a whole
minute and the calls drift, one later expiry could be refused; it stays due and
goes first in the next round.

**When Dhan refuses.** A stock chain refused as too many requests (429, 805,
`DH-904` or `RL001`) stops the stocks for 5 minutes, then 10, 20 and 40 for each
refusal in a row; one recorded stock chain resets it. An index chain refused that
way pauses the stocks too, before they ask, because they may have caused it. The
index chains never wait for the stocks.

**Order.** The stocks not asked for yet go first, by name, then the one asked for
longest ago: every stock is reached before any is asked for twice. After an API
restart in the session, the stocks already recorded that day go to the back.

### After the close: 1-minute bars with OI

From 20 minutes after the derivatives close (15:50 IST; 16:05 from 7 Dec 2026),
every stock-option contract recorded that day gets its day's 1-minute bars from
`POST /charts/intraday` (`NSE_FNO`, `OPTSTK`, interval 1, `oi` true): one call
per contract, about 10,000 calls. They are stored in `option_contract_bars`, by
the platform's contract symbol, a TimescaleDB hypertable in one-day chunks,
compressed after three days.

Checked on 3 Dec 2026 for 2 Dec: RELIANCE 29 Dec 1350 CE answered 385 bars,
09:15 to 15:39 IST, OI on every one, minutes with no trade included with zero
volume. 20 KB per contract-day.

- **Whole dates.** The request asks from the day to the next day. On 3 Dec 2026
  Dhan did not read a time in `toDate` (see [History rules](#history-rules)).
- **Resumable.** A contract that has bars for the day is not asked for again.
  The pull also covers the last five trading days, so a day the API was down for
  in the evening is pulled on a later evening while its contracts are listed.
- **Empty answers are kept.** About 1,800 of a day's contracts, strikes that did
  not trade, answer with no bars. Each is kept in `dhan_empty_answers` (job
  `stock-option-bars`, the day, the contract's symbol), so neither a later
  evening nor an API restart asks it again. Until 12 Dec 2026 only stored bars
  marked a contract done: every restart asked again the empties of each of the
  five days looked back over, about 1,800 requests apiece, out of the quota the
  five-year backfill shares. From 8 to 12 Dec 2026 those re-asks brought back
  742 rows in all, for three contracts of 8 Dec, a day whose first pull also
  had six failures.
- **When an empty answer is final.** Only when it was given once the day's bars
  were due: the close plus `BarsAfterCloseMinutes`, the moment the pull first
  takes the day (`DhanStockBarSchedule.DueUtc`). An answer given before that,
  for instance before the wait was lengthened or the close moved, is asked again,
  and if it is still empty it takes the new time. A contract that fails is not
  kept, so it is asked again too.
- **When it stops.** 45 minutes before the next session opens (the morning job's
  warm-ups use the same budget from 08:45); when this process's Dhan requests
  for the day reach 90% of `DataRequestsPerDay`; or at a refused token or lapsed
  plan. It tries again after 30 minutes.
- **Throttling.** A call refused as too many requests, a 5xx or a network failure
  is retried after 2, 5, 15, 30 and 60 seconds. It goes through the same data gate
  as everything else (one call every 220 ms), so a history call made meanwhile
  waits at most one slot.

### Request budget and storage (estimates)

| Per trading day | Requests | Rows | Space |
| --- | --- | --- | --- |
| Stock chains | about 380 chain calls, inside the ten a minute the index chains already keep to | about 16,000 in `option_chain_snapshots` (beside about 2.1 million index rows on 2 Dec) | about 5 MB |
| Minute bars | about 10,000 data calls (216 stocks × 21–25 strikes × CE and PE); about 37 minutes at 4.5 a second | about 3.7 million (385 a contract) | about 0.9 GB before compression; about 50–90 MB after |

The whole desk's Dhan requests on a trading day stay under about 20,000 of the
100,000 quota: about 4,500 index chains, 300 news and movers calls, the
history warm-ups and the bars. Per month (21 sessions) the bars are about
1–2 GB compressed, with up to three uncompressed days (about 2.7 GB) on top. The
Drive archive copies `option_contract_bars` a UTC day at a time, about 60–90 MB of
gzipped CSV a day, and the daily database backup leaves those days to it.

### Settings

| Setting | Default | |
| --- | --- | --- |
| `Dhan:StockChains:Enabled` | false | `DHAN_STOCK_CHAINS_ENABLED` in `.env`. Read every round: no restart to turn it on. |
| `Dhan:StockChains:StrikesEachSide` | 10 | ATM±10. |
| `Dhan:StockChains:PullBars` | true | The after-close pull. |
| `Dhan:StockChains:BarsAfterCloseMinutes` | 20 | After the derivatives close. |
| `Dhan:StockChains:BarsCatchUpDays` | 5 | Trading days looked back over. |
| `Dhan:ChainPoller:ChainCallsPerRound` | 10 | Shared by the nearest expiries, the later ones and the stocks, in that order. |
| `Dhan:ChainPoller:ChainWindowSeconds` | 60 | The span `ChainCallsPerRound` is counted over. Lower it only after measuring Dhan's real span outside market hours. |
| `Dhan:DataRequestsPerDay` | 100,000 | Dhan's quota; the bar pull stops at 90% of it. |

### Turning it on (server)

Set `DHAN_STOCK_CHAINS_ENABLED=true` in the server's `.env`. The settings generator
writes `"Dhan": {"StockChains": {"Enabled": true}}`, and the API reads it on its
next round. The migration `OptionContractBars` creates the bar table when the API
starts after the deploy.

### Checking it on the first day

- **The log, once a minute from about 09:16.** A healthy round looks like:
  `Dhan stock chains: ABB 29 Dec 42; pass 1 at 12 of 216; round used 10 of
  10 chain calls; Dhan requests today 1,904 (chain 1,322, data 512).` No
  `Dhan chain NIFTY: ... 805` warning for an index chain, and no
  `Dhan stock chains paused` warning. A round the index chains filled says
  `Dhan stock chains: none this round: the index chains used the round's chain
  calls`, once until that changes.
- **`GET /api/Dhan/stock-chains`** (admin): `sweep.reached` grows by about one a
  minute; `stored.chainStocks` and `stored.chainRows` (42 a stock) for today;
  `requestsToday`; each stock's newest outcome; `lastSkip` and any pause.
- **A stock's chain:** `GET /api/OptionChain?underlying=RELIANCE` once it has been
  reached.
- **After 15:50 (16:05 from 7 Dec):** `Dhan stock option bars for 08 Dec: 9,7xx
  contract(s) to pull of 9,7xx recorded that day`, a progress line every 1,000
  contracts, then `... pulled, 3,7xx,xxx rows, ... in 37 min`. `GET
  /api/Dhan/stock-chains?day=2026-12-08` shows `stored.barContracts` and
  `stored.barRows`; `GET /api/Dhan/stock-options/bars?symbol=NSE:RELIANCE26DEC1350CE&day=2026-12-08`
  one contract's minutes.

## News and market movers

Two of the ₹999 plan's Market Analytics APIs, recorded by the API itself (REST, no
socket). Both go through `DhanApiClient` and its process-wide `DhanRateGate` as data
calls: Dhan allows 5 a second and 100,000 a day per account, shared with history and
the chain. These two make about 100 news and 200 movers calls on a trading day.

### News headlines (`POST /data/newsheadline`)

- **When.** Every 5 minutes from 08:00 to 16:00 IST on an NSE trading day, and every
  30 minutes at every other time (evenings, nights, weekends, holidays), so the
  morning has the night's news. Each poll asks for the latest 50 in every category
  (Dhan's most). `Dhan:News:SessionEveryMinutes` and `OffHoursEveryMinutes` change it.
- **Stored** in `dhan_news_items`, insert-only, like the RSS recorder: title,
  summary, Dhan's sentiment (`positive`, `negative`, `neutral`), category and
  sub-category, the publish time (read as IST), the stock's name, ISIN, NSE security
  id and BSE code. An item seen again (same title, publish time and stock) is
  skipped, so `FirstSeenUtc` stays the first sighting. Kept apart from the RSS
  `news_items`, which the forecasts and the desk's own scorer read.
- **Ira's "News" section**, 08:00–16:00 on trading days, at most one message a poll:
  only the items about an index, an F&O stock or a stock on a watchlist (the
  recording list's active rows and every user's own list). A stock is matched by its
  NSE security id first, then its symbol; market-wide news counts when its title
  names an index. Each line carries the stock, why it is told (`watchlist`, `F&O`,
  `index`), Dhan's sentiment and the time. The message is `warn` when any item in it
  is negative, else `info`. The first message of the day is titled "Overnight news"
  and covers everything since the last one. At most 10 items are listed and the rest
  counted. Where it got to is kept in `system_settings` (`dhan.news.ira.through`), so
  a restart neither repeats nor skips; the first run ever posts nothing and starts
  from there.
- **Ira's morning briefing** (09:10 IST, [AI](ai.md)) ends with one sentence on the
  news since the last NSE close: "Overnight news on F&O stocks and indices (Dhan):
  12, 3 negative (RELIANCE, INFY, SBIN)." It comes last, so a long briefing loses it
  before the plan, and it is left out when the recorder stored nothing overnight.

### Market movers (`POST /data/marketmovers`)

- **When.** On every quarter hour from 09:30 IST to the derivatives close (15:30, or
  15:45 from 7 Dec 2026) on NSE trading days. A slot missed by more than 10 minutes
  (the API down) is not taken late, and one taken before a restart is not taken twice.
- **Eight rankings a snapshot** (`DhanMoverQueries.Default`), `Dhan:Movers:Limit`
  rows each (50; Dhan's most is 100):

  | Query | Asks for |
  | --- | --- |
  | `EQUITY PRICE_GAINERS`, `EQUITY PRICE_LOSERS` | The F&O stocks (`universe: FNO_STOCKS`) by price change |
  | `FUTSTK OI_GAINERS`, `FUTSTK OI_LOSERS`, `FUTSTK TOP_VOLUME` | Stock futures, the nearest expiry |
  | `OPTSTK OI_GAINERS` | Stock options, the nearest (monthly) expiry |
  | `OPTIDX HIGHEST_OI`, `OPTIDX TOP_VOLUME` | Index options, NIFTY's nearest expiry; these rows carry the PCR |

  Dhan wants an expiry for futures and options; it is the nearest one the instrument
  table lists. A query whose expiry is not listed is skipped and said, and one Dhan
  refuses costs only its own rows.
- **Stored** in `dhan_market_movers`, one row per rank with every field Dhan sends
  (LTP, change, volume, traded value, OI and its change, premium or discount, PCR).
- **Ira's "Movers" section**: one compact summary on the hour from 10:00 to 15:00 IST
  and one at the close, seven a day at most, never one per snapshot: gainers, losers,
  OI up and down in stock futures, the most traded futures, OI up in stock options,
  and the index options' PCR with their highest-OI strikes.

### Turning them on (server)

In the server's `.env`, either or both: `DHAN_NEWS_ENABLED=true`,
`DHAN_MOVERS_ENABLED=true`. The next deploy writes `"Dhan": { "News": { "Enabled": true },
"Movers": { "Enabled": true } }` into `appsettings.Local.json`, and both read the setting
every half minute, so no restart is needed. Ira's sections need `IRA_FEED_URL` and
`IRA_FEED_KEY` (set already for the Telegram copy); `Dhan:News:ToIra` and
`Dhan:Movers:ToIra` set to false keep recording without posting.

### Not verified live

The parsing is pinned to Dhan's sample answers on its API pages. No live call was
made: the desk was being moved to a new server. To check after turning them on:
`GET /api/Dhan/news` has items and `heardAs` set on the F&O ones; `GET /api/Dhan/movers`
has eight queries with rows; and the log says nothing like "not taken" for a query.
If Dhan refuses a query (for example a category it does not allow for that
instrument), the log line names it and the others still record.

## Technical data and company info

Two more Market Analytics APIs, both REST data calls through `DhanApiClient` and the
process-wide `DhanRateGate`, like news and movers.

### Technical Data (`POST /data/technical`, ₹999 plan)

Dhan computes SMA and EMA (5, 10, 20, 50, 100, 200), RSI 14, the MACD histogram (12, 26, 9),
Stochastic (K 9, D 6), Stochastic RSI 14, ATR 14, ADX 14, the Ultimate Oscillator, ROC 12,
Williams %R 14 and classic, Fibonacci and Camarilla pivots, for an NSE share (`NSE_EQ`) or an
index (`IDX_I`), on 1, 5 or 15-minute candles or daily ones, "as of the latest closed candle".

**What Dhan really answers.** Dhan's page shows a placeholder and says the fields are "not
documented yet". Read live on 3 Dec 2026, the answer groups by family and does not use the
identifiers it is asked by:

```json
{"securityId":"2885","timeframe":"D","data":{
  "SMA":[{"period":20,"value":1349.98,"action":"Bullish"}],
  "EMA":[{"period":50,"value":1298.2362,"action":"Bullish"}],
  "RSI":{"value":62.453743,"action":"Neutral"},
  "MACD_HIST":{"value":-0.8294268,"action":"Bearish"},
  "PIVOT":{"Classic":{"PP":1374.9333,"R1":1382.1666,"S1":1361.8666}}}}
```

`DhanTechnicalParse` puts each value back under its request identifier (`SMA_20`, `RSI_14`,
`PIVOT_CLASSIC`), and reads the placeholder shape the same way. The answer **names no
candle**. That night the daily values were still on 1 Dec while the 5-minute ones were on 2 Dec's
15:25 candle, and Dhan's history API had nothing of 2 Dec at all. Dhan also took a `60`
timeframe it does not document; the platform keeps to the four it does.

**The read endpoint**, `GET /api/Dhan/technical?symbol=RELIANCE&interval=D`, is for any caller
that wants "the RSI of any stock", Ira among them:

- `symbol` is the platform's symbol (`NSE:RELIANCE-EQ`, `NSE:NIFTY50-INDEX`) or what a person
  says (`RELIANCE`, `NIFTY`, `BANKNIFTY`, `Nifty 50`). An index's Dhan id is the fixed table; a
  share's comes from the instrument import's rows, so every NSE share the import mapped works,
  not only the ones the desk streams.
- `interval` is `D` (the default), `1`, `5` or `15`.
- One call asks Dhan for every indicator: it costs the same as one. The answer is kept about a
  candle's share of time (30 s on 1-minute candles, 1 min on 5, 2 min on 15, 10 min on daily)
  in `DhanTechnicalCache`, and the process makes at most `Dhan:Technical:MaxCallsPerDay` (2,000)
  Technical Data calls an IST day, the cross-check's included; past it the endpoint answers 429
  until midnight. Admins and the Service account may call it.

```json
{
  "symbol": "NSE:RELIANCE-EQ", "name": "RELIANCE", "kind": "stock",
  "interval": "D", "candles": "daily candles",
  "asOf": "Dhan's latest closed candle; Dhan does not say which. ...",
  "priceUnit": "rupees", "source": "Dhan Technical Data (POST /v2/data/technical)",
  "fetchedUtc": "2026-12-04T11:00:02Z", "cached": false,
  "dhan": { "exchangeSegment": "NSE_EQ", "securityId": 2885 },
  "indicators": [
    { "id": "SMA_20", "name": "Simple moving average", "parameters": "20 candles", "scale": "price", "value": 1349.98, "reading": "Bullish" },
    { "id": "RSI_14", "name": "Relative strength index (Wilder)", "parameters": "14 candles", "scale": "0 to 100", "value": 62.45, "reading": "Neutral" }
  ],
  "pivots": [
    { "id": "PIVOT_CLASSIC", "name": "Classic floor pivots", "basis": "the previous session's high, low and close",
      "levels": { "PP": 1374.93, "R1": 1382.17, "R2": 1395.23, "R3": 1402.47, "S1": 1361.87, "S2": 1354.63, "S3": 1341.57 } }
  ]
}
```

`reading` is Dhan's own word for the value ("Bullish", "Oversold", "Strong Trend"); `scale` says
how to read the number (`price` is rupees for a share, points for an index).

### The daily cross-check

After every trading day's close the desk holds its own indicators against Dhan's, so a fault in
its formulas or its candles shows the same day.

- **When.** 16:30 IST on an NSE trading day (`Dhan:Technical:CrossCheckAtIst`), and never sooner
  than 30 minutes after the derivatives close, which also moves it past an evening session
  (Muhurat trading). Once a day; a restart that evening runs it again only if the day is not stored.
- **What.** `Dhan:Technical:CrossCheckSymbols`: NIFTY 50, NIFTY BANK, RELIANCE, HDFCBANK, ICICIBANK,
  INFY and SBIN, each on daily and 5-minute candles, comparing SMA 20, EMA 20, EMA 50, RSI 14 and
  the MACD histogram.
- **The desk's values** come from `IndicatorMath`, the C# port of the strategies'
  `strategies/indicators.py` (the indicator alerts already use it; `Sma` and `MacdHistogram` were
  added, pinned to the Python on the same bars), on the platform's candles, read the way a
  strategy's warm-up reads them: the candle store (`candles`) first, then the platform's history
  sync (Dhan first, then FYERS) when the store is short or misses a trading day. About 270 daily
  candles and 14 sessions of 5-minute ones. The day's own 5-minute candles reach the store only
  with the 23:50 archive, so they come from the store when it has them, else from the desk's live
  1-minute bars (rolled up as the indicator alerts roll them), else from the history sync. A day
  whose 15:25 candle none of these has is **skipped**, not called a mismatch.
- **Which candle.** Dhan names none, so the desk's values are computed on each of its last three
  candles. Of those whose SMA 20 agrees with Dhan's, the one closest over all five values (the sum
  of each difference over its tolerance) is taken as the candle Dhan's values are "as of", and
  judged there. `Lag` says how many candles behind Dhan was.
- **The verdict** for a symbol and candle length: `ok`; `mismatch` (the candles agree, an indicator
  does not); `candles` (the SMA 20, which has no warm-up, disagrees on all three candles: the two
  sides' candles are not the same, from a missing day, a split, a stale side); `skipped` (with why).

#### Tolerances, and why

| Indicator | Daily | 5-minute |
| --- | --- | --- |
| SMA 20, EMA 20, EMA 50 | 0.05% of the price | 0.05% of the price |
| RSI 14 | 1 point | 3 points |
| MACD histogram | 0.02% of the price | 0.02% of the price |

Two things make honest values differ:

- **Warm-up.** EMAs, Wilder's RSI and the MACD remember every candle they have read, so they depend
  a little on where the history starts; an SMA does not. With at least 250 candles (fewer and the
  comparison is skipped), a 50-candle EMA keeps 0.03% of its seed's error and RSI under a millionth
  of a point. Checked on 3 Dec 2026 with Dhan's own daily candles for RELIANCE and NIFTY BANK: the
  desk's SMA 20, EMA 20, RSI 14 and MACD histogram agreed with Dhan's to Dhan's own precision (it
  prints about seven significant digits), and the EMA 50 was within 0.001%. (The EMA 200 was 1.3%
  away: Dhan seeds it on a shorter history. It is not compared.)
- **The candles.** The day's 5-minute candles are built from the desk's own ticks, Dhan's from the
  exchange's, and a candle's last trade can differ by a tick. On NIFTY 50's 2 Dec 5-minute candles
  that moved the SMA 20 by 0.0024%, the EMAs by up to 0.004%, the MACD histogram by 0.0009% of the
  price and RSI by 1.0 point: RSI feels the last candles most, more so on short candles.

The tolerances sit about ten times above the worst of that, and well under what a different formula
gives (Cutler's RSI for Wilder's, a 21 for a 20, a candle read twice or skipped). They are constants
in `DhanTechnicalTolerance`, not settings, so they move only with a reason in a commit.

#### Stored and said

- `dhan_technical_checks`: one row per day, symbol, candle length and indicator, with both values,
  the difference, the tolerance, the verdict, the candle compared on, the lag, how many candles the
  desk read and where they came from (`dhan`, `live`, `fyers`, `live-bars`). Every day is kept; a run
  by hand replaces its day.
- **One alert a day** when anything is `mismatch` or `candles`, through `TelegramSender` to the
  system channel and Ira's System section (`warn`), listing each symbol once:

  ```text
  Indicator cross-check · Fri 4 Dec (Dhan)
  1 of 14 outside tolerance:
  • RELIANCE, 5-minute: RSI 14 ours 57.10, Dhan 61.20 (tolerance 3.00)
  Every value: GET /api/Dhan/technical/cross-check
  ```

  `Dhan:Technical:Alert=false` keeps the check and drops the message.
- The log line, every run: `Dhan technical cross-check 2026-12-04: 13 ok, 1 with an indicator
  outside tolerance, 0 whose candles differ, 0 not compared.`

### Company Info (`POST /data/companyinfo`)

Market cap (₹ crore), sector and industry, EPS, EBITDA, book value, the 52-week range (CO); PE, PB,
debt to equity, PE against the sector's, ROE, ROCE and industry averages (RATIOS); promoter, FII, DII
and public holding with the quarter-on-quarter change in FII and DII (SHP). Read live on 3 Dec 2026,
Dhan sends the figures as JSON numbers, not the strings its annexure lists, and null for one it does
not have (RELIANCE's ROE and the holdings' quarter); both are read, and null stays "not known".

- **When: Saturday 08:00 IST** (`Dhan:CompanyInfo:RunAtIst`), every week. Market cap, PE and PB move
  with the price, so a snapshot after the week's last session is the week's closing picture, and a
  fixed day keeps snapshots seven days apart. The first non-trading day of the week would wander to
  a mid-week holiday and photograph the week half-way through. On a Saturday the desk makes no Dhan
  calls of its own, so the 210 calls share the budget with nothing. When Saturday trades (a special
  session) the snapshot moves to Sunday; a Saturday missed (the API down) is caught up on Sunday,
  never in the next week.
- **What: every F&O stock**, the NSE stocks with a future still listed (`DhanFnoStocks`, about 210),
  one call each with all three sections. A stock with no Dhan id is named in the log and skipped; one
  Dhan refuses costs only its row. A run cut short keeps what it stored, and the next run that week
  asks only for the rest.
- **Stored** in `dhan_company_info`, one row per stock per week (`WeekOf`, the week's Monday), never
  overwritten: the key figures as columns, and Dhan's whole answer in `RawJson` (jsonb), where the
  industry averages are.
- **Read** with `GET /api/Dhan/company-info?symbol=RELIANCE&weeks=52`: `latest` (overview, ratios and
  shareholding, units in the names: `marketCapCr`, `roePercent`, `fiiChangePoints`, and Dhan's
  answer as `dhan`) and `history`, newest first, the key figures a week.
- **The log line**, every run: `Dhan company info, week of 2026-11-30: 209 stored now, 0 stored
  before, of 210 F&O stocks; 1 without a Dhan id (…); 0 refused.`

### Request budget

Dhan allows 5 data calls a second and 100,000 a day per account, shared with history, the chain and
the other recorders. These add, at most:

| Job | Calls | When |
| --- | --- | --- |
| Cross-check | 14 Technical Data calls (7 symbols × 2 candle lengths), plus up to 21 history calls where the candle store is short (2 a symbol for daily, 1 for 5-minute; usually only the daily ones, until Dhan's history has the day) | 16:30 IST, trading days |
| Read endpoint | One per symbol and interval per cache period, at most 2,000 a day with the cross-check's | on request |
| Company Info | About 210 | Saturday 08:00 IST |

So about 35 a trading day and 210 a week, under 0.1% of the daily quota, none of it inside the
session. At 16:30 the stock-option bar pull ([after the close](#after-the-close-1-minute-bars-with-oi))
is usually still running; both go through the same data gate, so the cross-check's calls take turns
with it, one slot each, and count toward the same `DataRequestsPerDay`.

### Turning them on (server)

In the server's `.env`: `DHAN_TECHNICAL_ENABLED=true` for the daily cross-check and
`DHAN_COMPANY_INFO_ENABLED=true` for the weekly snapshot. The next deploy writes them into
`appsettings.Local.json` (`Dhan:Technical:Enabled`, `Dhan:CompanyInfo:Enabled`); both are read every
half minute, so no restart is needed. `GET /api/Dhan/technical` needs neither.

To check after turning them on:

- `GET /api/Dhan/technical?symbol=NIFTY&interval=5` answers with `indicators` and `pivots`.
- `POST /api/Dhan/technical/cross-check` after the close stores a day; `GET
  /api/Dhan/technical/cross-check` shows it, with `summary.ok` near 14. A `candles` or `mismatch`
  row's `note`, `candleSource` and `lag` say why.
- After the first Saturday: `SELECT count(*) FROM dhan_company_info WHERE "WeekOf" = '<Monday>'`
  near 210, and `GET /api/Dhan/company-info?symbol=RELIANCE`.

### What is not verified live yet

- Dhan's two answers were read live on 3 Dec 2026 (RELIANCE, NIFTY 50 and NIFTY BANK, daily and
  5-minute), and the comparisons above were made by hand on that night's numbers. The cross-check
  itself has not run against the server's candle store, nor the Company Info run over all 210 stocks.
- From 7 Dec 2026 the cash market's closing auction runs 15:30–15:40. If Dhan then builds a share's
  last 5-minute candle from the auction while the desk's session still ends at 15:30, the shares'
  5-minute checks come out `candles`; the first evening's `GET /api/Dhan/technical/cross-check`
  shows it, and the indices are not affected.

## Closing auction (CAS Live Feed)

From **7 Dec 2026** NSE's cash market ends its continuous session at 15:30 IST and
runs a closing auction to 15:40, with a random close between 15:38 and 15:40
(SEBI circular of 15 Oct 2026, para 4.2.1; see the [desk timetable](desk_timetable.md)).
Dhan's ₹999 "Data APIs for Pro Traders" plan streams it as the
[CAS Live Feed](https://docs.dhanhq.co/api/v2/cas-live-feed), on the same endpoint as
the live feed. The recorder keeps every packet of it for research: does the
auction's imbalance tell us anything about the next open?

### How it runs

- **A process of its own.** At 15:28 IST on an NSE trading day the API starts
  `python -m market_data.live.dhan_cas` (`DhanCasScheduler`). It opens one socket,
  subscribes, records, and at 15:42 sends Dhan's disconnect (code 12) and exits.
  The live feed's process and socket are not touched.
- **The window** is read from the day's cash close in the session service (CM),
  not written as 15:28/15:42: two minutes before the close to twelve after it, so
  a special session moves it with its own close. Holidays and weekends come from
  the exchange calendar (`market_holidays`). Nothing runs before 7 Dec
  (`EquityMarketHours.ClosingAuctionFrom`).
- **What it subscribes** (`GET /api/Dhan/cas/universe`): every NSE stock with a
  future still listed in the instrument table (about 210), as its NSE_EQ
  instrument with the Dhan id from the morning's import; then the five NSE
  indices (NIFTY 50, NIFTY BANK, FINNIFTY, MIDCPNIFTY, NIFTY NEXT 50), last and in
  a message of their own. Request code 23, at most 100 instruments a message.
  Dhan's page shows a stock being subscribed and says the index packet comes
  "along with" the instrument packets, so whether an index may be named is not
  settled: a socket that closes within 15 s of the index message with no auction
  packet yet is reconnected without them. `Dhan:Cas:SubscribeIndices=false`
  leaves them out from the start.
- **The token** comes the way the live feed takes it: the API's Dhan session
  (`GET /api/Dhan/session`, the day's sign-in), then `.env`. A token past its own
  expiry is passed over. It is never printed: every line is redacted, and the
  socket's address is never logged.
- **Starts and reconnects are bounded.** At most three processes a day, 30 s
  apart, none after 15:39; inside one, at most five connects, 5 s apart. Never
  another connect after a disconnect code 805 (too many sockets), 806 (no data
  plan) or 807–810 (token or client id refused): the process exits 4 and the day
  is not tried again. A file lock (`$DESK_STATE_DIR/dhan-cas.lock`) keeps it to
  one process even if an API died without stopping its child.
- **A day without a recording** is said once to the System channel ("Closing
  auction not recorded"), with the process's last line: Dhan sent nothing (exit
  3), Dhan refused it (exit 4), or it failed (exit 1, after the day's three tries).

### Dhan's socket limit

Dhan allows **five** market-feed sockets per client id, and a sixth disconnects
the **oldest** with code 805. The oldest is usually the live feed. Counted on
2 Dec 2026:

| Socket | Who | When |
| --- | --- | --- |
| 1 | The Python live feed (`run_feed.py --vendor dhan`), one process, held to one by its Redis lock `feed:dhan:lock` | 08:45 to the MCX close |
| 2 | The closing-auction recorder | 15:28–15:42 on trading days, when enabled |
| 3 | The 200-level depth recorder (3 Dec 2026), one process, held to one by its file lock | 09:13 to two minutes after the derivatives close on trading days, when enabled |
| 4 | The trades recorder for the footprint (7 Dec 2026), one process, held to one by its file lock | 09:00 to two minutes after the derivatives close on trading days, when enabled |

Four of five at most, between 15:28 and 15:42. Nothing else in this repository
opens a Dhan socket (the chain recorder, history and the ₹999 analytics calls are
REST). The plan for the 2xlarge server adds stock sockets 2–3 and the global stocks
socket at night: with the depth recorder alone that is five between 15:28 and 15:42,
the limit; with the trades recorder too it is **six**, and the sixth would knock the
live feed off. That plan and both session recorders cannot all be on.

### What is stored

`dhan_cas_packets`, a TimescaleDB hypertable (week-long chunks, compressed after
a week, no retention), one row per packet:

| Column | |
| --- | --- |
| `ReceivedUtc`, `SessionDate` | When the frame arrived; the IST trading day |
| `Kind` | `instrument` (128 bytes), `index` (33 bytes), `disconnect`, or `unknown` |
| `ResponseCode`, `ExchangeSegment`, `SecurityId`, `Symbol` | From the header; `Symbol` is the platform's (`NSE:RELIANCE-EQ`) |
| `Iep`, `BuyQuantity`, `SellQuantity`, `ImbalanceQuantity`, `ReferencePrice` | The instrument packet |
| `DepthJson` | Five rows of `[bidQty, askQty, bidOrders, askOrders, bid, ask]`, best first |
| `IndexName`, `IndicativeClose` | The index packet |
| `ReasonCode` | A disconnect's code |
| `Raw` | The packet's bytes, header included |

**The layout is Dhan's documentation only**: no auction had run when this was
written. That is why `Raw` is kept for every row and why bytes the parser cannot
place are stored whole as `unknown`. If Dhan's real packets differ, the day is
parsed again from `Raw` (`parse_frame` in `dhan_cas.py` is pure: bytes in,
packets out). What the parser does not know and handles defensively:

- the feed response code of the CAS packets (the annexure does not list one): any
  code is accepted for a 128-byte packet;
- whether the header's message length counts the header: 128 and 120 both read
  as a 128-byte packet;
- whether frames stack: each packet in a frame is read with its own bytes;
- the index packet's length-first header (Dhan's page warns the order differs):
  it is told by its first two bytes reading 33.

Packets the API cannot take are not lost: the recorder retries every 5 s, and
what is still unstored at the end is written to
`logs/dhan-cas/dhan-cas-<day>-unstored-<n>.jsonl` (and the run exits 1).

### Turning it on (server)

1. In the server's `.env`: `DHAN_CAS_ENABLED=true`. The next deploy regenerates
   `appsettings.Local.json` with `"Dhan": { "Cas": { "Enabled": true } }`; the
   setting is read on every check, so no restart is needed once it is there.
2. The account needs the ₹999 plan, and the morning's Dhan instrument import must
   have run (it maps the stocks' NSE_EQ ids).
3. On the day: `GET /api/Dhan/cas` at 15:29 shows `running: true`; after 15:42,
   `storedToday` counts the packets and `lastOutcome` the process's own summary.

### Verifying on 7 Dec 2026

The first auction is the first real test. Expected from the documentation: from
15:30 about one instrument packet per stock as the IEP changes, and index packets
for the five indices. To check, in this order:

1. `storedToday` has `instrument` rows. If it has only `unknown` rows, the
   layout differs: read `Raw` and fix `parse_frame`.
2. The `ResponseCode` the packets carry, for the annexure.
3. Whether `index` rows came with the indices subscribed, or only without.
4. One stock's IEP against NSE's published closing price.

## 200-level depth (Full Market Depth)

Dhan's ₹999 plan streams an instrument's whole visible order book, 200 price levels a
side, on a socket of its own: [Full Market Depth](https://docs.dhanhq.co/api/v2/full-market-depth),
`wss://full-depth-api.dhan.co/twohundreddepth`, **one instrument per socket**, NSE
equity and F&O only. The desk records the **NIFTY near-month future** for the whole
session. It is the base for a footprint chart and for order-flow research; for now the
job is to record it reliably and compactly.

### What Dhan sends

Read from Dhan's page and its Python SDK (`fulldepth.py`), and checked on the socket
on 3 Dec 2026 at 01:16 IST, market closed (one socket, 40 s):

- **Subscribe** with one message naming one instrument:
  `{"RequestCode": 23, "ExchangeSegment": "NSE_FNO", "SecurityId": "58875"}`. Dhan
  answered about a second later.
- **Bid and ask arrive as separate packets**, each a 12-byte header (int16 length of
  the whole packet, byte response code: **41 bid, 51 ask**, byte segment, int32
  security id, uint32 row count) and that many 16-byte rows (float64 price, uint32
  quantity, uint32 orders), little-endian.
- **Every packet is the side's whole book**: 200 rows whatever the book holds, empty
  levels as zeros. On 3 Dec both packets were 3,212 bytes, length 3,212, rows 200,
  every row zero (the book after the close). After that one snapshot nothing came
  for 40 s: Dhan sends a side when it changes.
- **No packet carries an exchange time.** Rows are stamped with the moment their
  frame arrived (UTC, the server's clock), so the question of IST-as-epoch against
  true UTC that the live feed's trade times raised on 2 Dec 2026 does not arise here.
- A disconnect is code 50 with its reason, at bytes 12–13 by Dhan's page and in
  bytes 8–11 by Dhan's SDK; the parser takes whichever reads as an 8xx code.

Not verified yet, because the market was closed: how often a side is sent in the
session. The live feed's Full packets come about ten a second per contract (measured
on MCX on 14 Sep 2026), so ten a second a side is the working estimate below. The
recorder's minute line reports the real rate from the first day.

### How it runs

- **A process of its own,** `python -m market_data.live.dhan_depth`, started by the
  API (`DhanDepth200Scheduler`) for each leg of the day's plan and stopping itself at
  the leg's end. The live feed's process and socket are not touched.
- **The plan** (`DhanDepth200Schedule.PlanOn`): the derivatives session from the
  session service (FO), from two minutes before the open to two after the close, so
  09:13–15:32, and 09:13–15:47 from 7 Dec 2026; holidays, weekends and special
  sessions from the exchange calendar. The contract is the nearest NSE future of
  `Dhan:Depth200:Underlying` (NIFTY) with a Dhan id from the morning's instrument
  import.
- **The roll.** On the near month's expiry day the expiring index future stops at the
  cash close (SEBI circular of 15 Oct 2026, para 4.2.4). From 7 Dec, when the
  derivatives trade on to 15:45, that day has two legs: the expiring future to 15:31
  (its last book), then the next month to 15:47. Before 7 Dec everything closes at
  15:30, so the expiring future is recorded to the end and the next month takes over
  the next day. The next leg starts only once the last leg's process has exited.
- **The token** comes the way the live feed and the closing-auction recorder take it:
  the API's Dhan session, then `.env`. It is never printed; the socket's address is
  never logged.

### Dhan's socket limit

Five sockets per client id, shared by every feed, and a sixth disconnects the
**oldest** with 805, usually the live feed. The plan: socket 1 the live feed, the
closing-auction recorder for 14 minutes from 15:28, **this recorder all session**, the
trades recorder all session (from 7 Dec 2026, see
[NIFTY future trades for the footprint](#nifty-future-trades-for-the-footprint)), and a
US-stocks feed at night. So between 15:28 and 15:42 four are open.

This recorder can never be more than one of them:

- **One process.** The API runs one leg at a time, and a file lock
  (`$DESK_STATE_DIR/dhan-depth200.lock`) stops a second process even when an API that
  died hard left its child running (that one exits 5, "busy").
- **One socket in the process.** A socket is opened only after the last one's thread
  has ended; if a closed socket's thread will not end within 15 s, the process stops
  rather than open another.
- **No tight loop.** Inside a process at most 10 connects, 5 s, 10 s, 20 s … up to 2
  minutes apart (back to 5 s after a connection that lasted ten minutes). A leg is
  started at most 6 times, 1, 2, 4, 8 and 16 minutes apart. A day can make at most
  60 connects, never two within 5 s.
- **Never after a refusal.** 805 (too many sockets) and 806 (no data plan) end the day
  at once (exit 4). After 807–810 (token refused) it reconnects only if the API has a
  different token; otherwise it ends the day the same way.

### What is stored, and why this way

A packet is 3,212 bytes, almost all of it the same as the side's packet before. So
each side is stored as:

- a **snapshot** row, the whole visible book, on the first packet of every connection
  and then at least once a minute (`Dhan:Depth200:SnapshotEverySeconds`);
- between snapshots, a **change** row per packet that moved anything: only the price
  levels whose quantity or order count differs from the side's last stored book. A
  level that left the visible book is stored with quantity 0. A packet that moved
  nothing is not stored.

The book at any moment is the last snapshot before it with the changes after it
applied in `Seq` order (`DhanDepth200Book`). Every row also carries its side's book
after it in summary, so top of book and depth totals read straight from SQL, and a
rebuild checks each step against them: a lost row or a wrong step shows as
`verified: false` with the reason, never as a quietly wrong book.

`dhan_depth200_updates`, a TimescaleDB hypertable: one-day chunks, compressed once
two days old (segmented by instrument and side, ordered by time and `Seq`), no
retention. The key `(SecurityId, ReceivedUtc, Side, Seq)` is its only index, in the
order every read asks.

| Column | |
| --- | --- |
| `ReceivedUtc`, `SessionDate` | When the frame reached the recorder (UTC, microseconds); the IST trading day |
| `SecurityId`, `ExchangeSegment`, `Symbol` | The instrument (`58875`, `NSE_FNO`, `NSE:NIFTY26DECFUT`) |
| `Side`, `Kind` | `bid` or `ask`; `snapshot`, `change`, `disconnect` or `unknown` |
| `Seq`, `Connection` | The side's stored rows in order, from 1 in each recorder process; which connect it came on |
| `PricesPaise`, `Quantities`, `Orders` | `integer[]`, best first: the whole book (snapshot) or the levels that moved (change). Prices in paise: NIFTY's future ticks in 10 paise, so nothing is rounded away |
| `BestPricePaise`, `BestQuantity`, `EdgePricePaise`, `Levels`, `TotalQuantity`, `TotalOrders` | The side's book after the row |
| `Raw`, `Note` | The packet's bytes, kept only for the first packet of each side on each connection, an odd packet (a price off the paisa, a repeated price), a disconnect, or bytes the parser could not place (at most 50 a process) |
| `ResponseCode`, `ReasonCode` | Of an unknown or disconnect packet |

**Sizes.** A row costs about 250 bytes before compression (the tuple, the fixed
columns, three array headers and its key entry) plus 12 bytes a level
(`stored_bytes` in `dhan_depth.py`). For a 390-minute session (23,400 s) and two
sides, with a snapshot a minute (780 rows, 2 MB a day):

| Dhan sends, a side | Levels moved a change | Rows a day | Raw from Dhan | Stored before compression | Compressed (estimate) | A month (22 sessions), compressed |
| --- | --- | --- | --- | --- | --- | --- |
| 2 a second | 6 | 94 thousand | 0.30 GB | 32 MB | 8–15 MB | 0.2–0.3 GB |
| **10 a second** | **15** | **468 thousand** | **1.50 GB** | **203 MB** | **65–125 MB** | **1.4–2.7 GB** |
| 25 a second | 30 | 1.17 million | 3.76 GB | 716 MB | 270–520 MB | 6–11 GB |

The middle row is the working estimate: about a seventh of what Dhan sends, before
compression. The compressed range is the uncertain part: TimescaleDB packs the scalar
columns to a few bytes a row, and the arrays at best to half (the upper figure assumes
they do not compress at all). `GET /api/Dhan/depth200` reports the real sizes from the
first day: each day's chunk before and after compression.

If the real rate is far above the estimate, `Dhan:Depth200:MinIntervalMs` caps the
rows: at 100, at most ten a second a side. A row is always the net change since the
last stored one, so the book at every stored moment stays exact; only the states in
between are skipped.

**What it costs the machine.** Parsing a packet and turning it into a row took
103–115 µs on one core (Apple M1, Python 3.12; 55 µs to read the 200 rows, 45 µs to
diff and summarise, 4–7 µs of JSON), the same for 5 or 60 levels moved. At ten
packets a second a side that is 2.2 ms a second, about 0.2% of one core; at 25 a
second, 0.6%. The API takes one post every two seconds (about 40 rows, 25 KB of JSON)
and inserts it in one round trip. Nothing here shares a process, a socket or a lock
with the live feed or the runners.

**The read a footprint chart makes.** One bar of one instrument: each side's book at
the bar's open (the snapshot before it and at most a minute of changes), then every
change inside the bar. At the working estimate a one-minute bar is about 1,200 rows
plus at most 1,200 to rebuild the opening book; both are range scans on the key, and
on a compressed day they read only that instrument and side's batches. A whole session
is one chunk.

Depth is resting liquidity, not trades. The traded volume at each price and who
crossed the spread come from the trade stream, which the live feed records only once
a second per contract (`live_ticks`). A footprint chart needs both; this records the
depth half, and the trades recorder the other
([NIFTY future trades for the footprint](#nifty-future-trades-for-the-footprint)), for
the same contract on the same legs.

### Endpoints

- `GET /api/Dhan/depth200` (admin): whether it is on, today's legs (contract, from and
  until, starts, running, done), why the day stopped if it did, the last process's
  outcome, today's rows by kind and side with the first and last arrival, and the
  table's last 31 days on disk (`totalMb`, `beforeCompressionMb`, `afterCompressionMb`).
- `GET /api/Dhan/depth200/range?securityId=&from=&to=&maxRows=` (admin): each side's
  book at `from` (`verified`, and the `problem` when not), then every row after it up
  to `to`, prices in rupees. Defaults: the last instrument recorded, the last minute,
  5,000 rows (at most 50,000; `truncated` and `nextFromUtc` say when to read on). At
  most a day per read.
- `POST /api/Dhan/depth200/rows` (service account): the recorder's rows. A batch that
  does not validate is refused whole (400) and the recorder writes it to
  `logs/dhan-depth200/`; a batch posted twice stores nothing the second time.

### What the API log says

Once a minute, from the recorder:

```
[dhan-depth200] [dhan-depth200] NSE:NIFTY26DECFUT, last minute: 1,190 depth packet(s) (596 bid, 594 ask, 12 unchanged),
3.82 MB received; 1,180 row(s) (2 snapshot, 1,178 change, 14.2 level(s) a change), ~0.51 MB stored
(a 390-minute session at this rate ~198 MB before compression); unknown 0; parse 0.104 ms a packet;
52,310 stored, 12 waiting; connects 1, reconnects 0
```

(numbers illustrative). Healthy: depth packets every minute from 09:15, `unknown 0`,
`waiting` small, `reconnects 0`. A leg's end says `done: … depth packet(s) …, N row(s)
stored, 0 unstored`. A day that loses depth (refused, nothing sent, or a leg that kept
failing) is said once to the System channel, "Depth not recorded".

### Turning it on (server)

1. In the server's `.env`: `DHAN_DEPTH200_ENABLED=true`. The next deploy regenerates
   `appsettings.Local.json` with `"Dhan": { "Depth200": { "Enabled": true } }`; the
   setting is read every 15 s, so no restart is needed once it is there. Turning it
   off stops a running recorder within 15 s.
2. The account needs the ₹999 plan, and the morning's Dhan instrument import must
   have run (it maps the futures' NSE_FNO ids).

### Verifying on the first live day

1. At 09:14, `GET /api/Dhan/depth200`: the leg `running: true` on the NIFTY near
   month, `starts: 1`.
2. In the API log: `first depth packet at 09:1x IST`, then a minute line each minute
   with `unknown 0`. Note the packets a minute: it is the rate the sizes above guess.
3. `GET /api/Dhan/depth200/range` (no arguments): both books `verified: true`, the
   best bid below the best ask, and both near the live NIFTY future's price.
4. `storedToday.rows` grows through the day; after 15:32 (15:47 from 7 Dec)
   `lastOutcome` starts with `recorded`.
5. Two days later, `disk` shows that day's chunk compressed, with its size before and
   after: put those numbers in place of the estimate above.

## NIFTY future trades for the footprint

A footprint chart places each bar's traded volume at the price it traded and splits
it into buyer- and seller-initiated. The 200-level depth recorder keeps the book; this
recorder keeps the other half, the trades, for the same contract: every packet of the
**NIFTY near-month future** that carries a new trade, with **no conflation**, from 15
minutes before the open to two after the derivatives close.

The live feed cannot serve this. It conflates each contract to one update a second
(`DHAN_MIN_TICK_INTERVAL_MS`, see [Live feed](#live-feed)), so in `live_ticks` the
trades of a second at different prices collapse into one row. That conflation is
right for the runners and stays as it is: this is another socket, in another process,
and nothing in the live feed, its conflation or the runners changed for it.

### What Dhan sends

The ordinary [live market feed](https://docs.dhanhq.co/api/v2/live-market-feed), the
endpoint the live feed and the closing-auction recorder use, one instrument,
subscribed in **Full mode** (request code 21): only Full carries the best bid and ask
the quote rule below needs. Dhan then sends a 162-byte packet (response code 8)
whenever anything about the contract changes, a trade or its five-level book. Each
carries:

- the last traded price (LTP), the last traded quantity (LTQ, 16 bits) and the last
  trade time (epoch seconds);
- the day's **cumulative volume**, the average traded price, and the total resting buy
  and sell quantity;
- OI, the day's OHLC, and five levels of book a side.

The layouts and their decoders are the live feed's (`market_data/live/vendors/dhan.py`),
imported, not written twice. A Quote packet (code 4: the same trade fields, no book) is
read the same way should Dhan send one; previous-close, OI and market-status packets
carry no trade and are only counted.

**Dhan's live feed is not the exchange's tick-by-tick trade feed.** It sends the
contract's state as it changes, not one message per trade. When several trades
happen between two packets, the second packet shows only their sum as a rise in the
cumulative volume, at the LTP and LTQ of the last of them. The trades before the last
one, their prices and their sizes, are not in the feed. How often that happens is not
known until a session has been recorded; the recorder measures it (below).

### How it runs

- **A process of its own,** `python -m market_data.live.dhan_trades`, started by the API
  (`DhanTradesScheduler`) for each leg of the day's plan, stopping itself at the
  leg's end.
- **The plan is the depth recorder's, started earlier** (`DhanTradesSchedule.PlanOn`):
  the same contract (the nearest NSE future of `Dhan:Trades:Underlying`, NIFTY, with a
  Dhan id from the morning's import), the same holidays, special sessions and
  expiry-day roll, from the session service (FO), never written as clock times. Only
  the first leg starts 15 minutes before the open instead of two, so 09:00–15:32, and
  09:00–15:47 from 7 Dec 2026. On the near month's expiry day from 7 Dec: the
  expiring future 09:00–15:31, then the next month 15:31–15:47. The depth recorder's
  own plan is unchanged.
- **Why 09:00.** NSE runs a pre-open call auction for futures before the 09:15 open.
  If Dhan's feed carries the auction's trade, it is recorded as the day's first rows;
  if not, the first packet at the open says so. Which of the two is true has not been
  seen yet.
- **The token** comes the way the other recorders take it: the API's Dhan session, then
  `.env`. It is never printed; the socket's address is never logged.
- **Exit codes** are the depth recorder's (0 recorded, 3 nothing streamed, 4 refused,
  5 busy, 1 anything else), read by the same rules: a leg that keeps failing is
  started at most 6 times, 1, 2, 4, 8 and 16 minutes apart, and a refusal ends the day.

### Dhan's socket limit

Five sockets per client id, shared by every feed, and a sixth disconnects the
**oldest** with 805. The oldest in the day is the live feed. With every recorder on:

| Socket | Who | When |
| --- | --- | --- |
| 1 | The live feed | 08:45 to the MCX close |
| 2 | **This recorder** | 09:00 to two minutes after the derivatives close, trading days |
| 3 | The 200-level depth recorder | 09:13 to two minutes after the derivatives close, trading days |
| 4 | The closing-auction recorder | 15:28–15:42, trading days from 7 Dec 2026 |
| (none) | The US stocks recorder | 19:55–02:40 IST only: never while these are open |

**Four of five at most**, between 15:28 and 15:42; three for the rest of the session.
This recorder can never be more than one of them, under the depth recorder's rules:
one process (a file lock, `$DESK_STATE_DIR/dhan-trades.lock`; a second exits 5), one
socket in the process (a socket is opened only after the last one's thread has
ended), at most 10 connects a process, 5 s, 10 s, 20 s … up to 2 minutes apart, never
again after 805 or 806, and after 807–810 only with a different token.

**What this leaves.** One socket spare in the closing auction's 14 minutes, none if
anything else takes it. The plan for the bigger server (stock sockets 2–3, see
[Closing auction](#dhans-socket-limit)) does not fit beside this recorder: live feed,
two stock sockets, depth, trades and the auction would be **six**, and Dhan would
drop the live feed. Before stock sockets are added, this recorder or the depth
recorder has to be off, or the stock feed has to stay under the count. Nothing in the
API counts sockets across processes today.

### What is stored

One row per packet that **changed the LTP, the LTQ, the last trade time or the
cumulative volume**. A packet that moved only the book is counted, not stored (the
depth recorder keeps the book), but its best bid and ask become the quote the next
trade met.

- **`snapshot`**: the first such packet of every connection, the state Dhan sends on
  subscribe. Its `VolumeDelta` is empty: the volume before it is not this socket's, so
  it cannot be placed at a price.
- **`trade`**: every later packet on the connection that changed one of the four.
  `VolumeDelta` is its cumulative volume less the packet before it on the connection,
  stored or not. It is empty when the volume fell, which the recorder says once in its
  log as a restarted count. On every session from 7 to 30 Dec 2026 the falls after the
  open were late packets instead, 65 to 585 units behind the one before.
- **`disconnect`** and **`unknown`**: a disconnect's reason, or bytes the parser could
  not place, kept with their bytes (as are the first packet of every connection; at
  most 50 a process).

A reconnect always starts again from a snapshot, so the volume traded while the socket
was down is never placed at the price of the first packet after it. It shows as the
jump between one connection's last row and the next one's snapshot.

`dhan_trade_packets`, a TimescaleDB hypertable: one-day chunks, compressed once two
days old (segmented by instrument, ordered by time and `Seq`), no retention, archived
to Drive a day at a time (`scripts/archive_to_drive.py`) and left out of the daily
database dump once archived (`migrate-db.sh dump --leave-archived`). The key
`(SecurityId, ReceivedUtc, Seq)` is its only index: "one instrument, one minute" is
a range scan on it.

| Column | |
| --- | --- |
| `ReceivedUtc`, `SessionDate` | When the frame reached the recorder (UTC, microseconds); the IST trading day |
| `SecurityId`, `ExchangeSegment`, `Symbol` | The instrument (`58875`, `NSE_FNO`, `NSE:NIFTY26DECFUT`) |
| `Kind`, `Seq`, `Connection` | `snapshot`, `trade`, `disconnect` or `unknown`; the process's stored rows in order from 1 (a hole is a row that went to a file, never a packet the socket missed); which connect it came on |
| `ResponseCode` | Dhan's packet code: 8 Full, 4 Quote, 50 disconnect |
| `LastPricePaise`, `LastQuantity` | The LTP in paise (NIFTY's future ticks in 10 paise, so nothing is rounded away) and the LTQ |
| `TradeTimeRaw`, `TradeTimeUtc` | Dhan's last trade time as sent, and read as UTC (below) |
| `Volume`, `VolumeDelta` | The day's cumulative volume; its rise since the packet before on the connection, empty on a snapshot or when the volume fell |
| `AvgPricePaise`, `TotalBuyQuantity`, `TotalSellQuantity` | Dhan's average traded price, and the total resting buy and sell quantity (orders waiting, not trades) |
| `BidPricePaise`, `BidQuantity`, `AskPricePaise`, `AskQuantity` | The best bid and ask in this packet, after its trades (Full packets only) |
| `PriorBidPaise`, `PriorAskPaise` | The best bid and ask of the packet before it on the connection: **the quote this packet's trades met** |
| `Raw`, `ReasonCode`, `Note` | The packet's bytes where kept; a disconnect's reason; why a row is odd |

**Trade times.** Dhan wrote IST wall-clock time as an epoch until at least 13 Nov 2026
and true UTC by 2 Dec 2026 (`ltt_to_utc` in the live feed's `dhan.py`). A fresh stamp proves its reading: within two minutes of its arrival as
UTC, or about 5h30m ahead of it as IST. A stale stamp is read the way the last fresh
one was, and left empty before any was. `TradeTimeRaw` keeps what Dhan sent, so
nothing depends on the reading. A footprint bins by `ReceivedUtc` either way: the
trade time has whole seconds only.

**Classification is not stored.** Which side started a trade is a reading of these
facts, made when the footprint is drawn, so a better rule can replace it without
recording the days again.

### How a footprint reads it

For a bar of one instrument, read its rows in `ReceivedUtc`, `Seq` order
(`GET /api/Dhan/trades/range`, or the key range in SQL), and for each `trade` row:

1. **Volume and price.** Place `VolumeDelta` at `LastPricePaise`. Rows with an empty
   `VolumeDelta` (snapshots, falls) place nothing: their volume is the day's total
   at that moment, not this bar's. A fall to under half the count before is Dhan's
   counter starting again, and the new count is volume with no price; a smaller one is
   a late packet, and adds nothing to the day (`DhanFootprint.Restarted`). A row from
   before 09:15 with no `TradeTimeUtc` is not a trade: until the auction matches (about
   09:09) Dhan repeats the day before's last price with a count that goes up and down
   as orders come and go. The auction's own row, the first with a trade time, places
   the whole `Volume`.
2. **The quote rule**: compare the price with the quote the trades met,
   `PriorBidPaise` and `PriorAskPaise`.
   - At or above the prior ask: **buyer-initiated** (a buy order took the offer).
   - At or below the prior bid: **seller-initiated** (a sell order hit the bid).
   - Between them, the tick rule decides. A price strictly inside the quote the
     packet before showed means the book changed without a packet in between, so
     the last price move says more than a midpoint would (the Ellis, Michaely and
     O'Hara variant of Lee and Ready's rule; the footprint chart uses it).
   The prior quote, not the packet's own bid and ask: those are the book after the
   trade consumed it. The 200-level book from `dhan_depth200_updates` as of just
   before the row's `ReceivedUtc` is the alternative, at the cost of matching two
   sockets' arrival times, which can be out of order by milliseconds; the prior quote
   from this socket is already in order.
3. **The tick rule**, when the price is inside the prior quote, the prior quote is
   locked or crossed, or there is none (a Quote packet with no Full packet before it
   on the connection): above the last different traded price a buy, below it a sell,
   unknown before there is one. A snapshot's last price counts as a traded price.
4. **The pre-open auction** has no side: a trade whose packet came before the 09:15
   open, or whose trade time falls in the fifteen minutes before it, matched in a call
   auction, where nobody crosses a spread.

**The limit, plainly: this footprint is an approximation.** Where a packet carried
several trades (`VolumeDelta` more than `LastQuantity`), the whole delta is placed at
the last trade's price and given one side, the last trade's. Trades inside it at other
prices, or of the other side, cannot be told apart, because Dhan does not send them.
A large order that swept several price levels between two packets shows as one delta
at the last level. The rule itself is a well-known estimate even on the exchange's own
tick data. So the chart's price ladder and buy/sell split are best read in aggregate
(a bar, a price band), not trade by trade.

**How much of it is approximate is measured, not guessed.** A packet whose
`VolumeDelta` is more than its `LastQuantity` carried more than one trade; one whose
delta equals it carried one. The recorder's minute line says what share of the
minute's volume came in such packets, and `GET /api/Dhan/trades` says it for the day
(`mergedShare`, `mergedPackets`), with `placedShare`, the share of the day's volume
that has a price at all. The first session's numbers say how good the footprint can
be: a small merged share means close to trade by trade; a large one means coarse
price ladders on busy bars.

### Sizes and what it costs

Not measured on a session yet: the market was closed while this was built. The live
feed's Full packets come about ten a second per contract (MCX, 14 Sep 2026), counting
book-only changes; how many of those carry a new trade on the NIFTY future is the
unknown. The working estimate is four a second. A row costs about 240 bytes before
compression (the tuple, its fixed columns and its key entry; `ROW_BYTES` in
`dhan_trades.py`), and TimescaleDB packs columns like these to a tenth to a quarter
of that. For a 390-minute session (23,400 s):

| Trade packets a second | Rows a day | Stored before compression | Compressed (estimate) | A month (22 sessions), compressed |
| --- | --- | --- | --- | --- |
| 2 | 47 thousand | 11 MB | 1–3 MB | 25–60 MB |
| **4** | **94 thousand** | **23 MB** | **2–6 MB** | **50–130 MB** |
| 8 | 187 thousand | 45 MB | 5–11 MB | 0.1–0.25 GB |

Even if every one of ten packets a second carried a trade, it would be 234 thousand
rows and 56 MB before compression, a quarter of the depth recorder's working estimate.
Dhan sends about 38 MB a day on this socket (ten 162-byte packets a second).
`GET /api/Dhan/trades` shows each day's chunk before and after compression from the
first day, and the minute line projects the session from each minute.

**What it costs the machine.** Parsing a packet, the change filter and the trade time
took 14 µs on one core (Apple M1, Python 3.12): at ten packets a second, under 0.02%
of a core. The process holds about 33 MB. A row is about 390 bytes of JSON, so a post
every two seconds is about eight rows and 3 KB at the working estimate. While the API
cannot take rows the recorder holds at most 20,000 (`MAX_PENDING_ROWS`: over half an
hour at ten a second, about 20 MB); past that the oldest go to
`logs/dhan-trades/`, and their `Seq` numbers are a hole in the table. A batch the API
refuses goes to the same folder. Nothing here shares a process, a socket or a lock
with the live feed or the runners.

**The read a footprint makes.** One minute of one instrument at the working estimate
is about 240 rows, a range scan on the key; a compressed day reads only that
instrument's batches. A whole session is one chunk.

### Endpoints

- `GET /api/Dhan/trades` (admin): whether it is on, today's legs (contract, from and
  until, starts, running, done), why the day stopped if it did, the last process's
  outcome, today's rows per contract by kind with the first and last arrival, the day's
  volume (`dayVolume`), how much of it has a price (`volumePlaced`, `placedShare`), how
  much came merged (`mergedPackets`, `mergedVolume`, `mergedShare`), trades with no
  delta (`unplacedTrades`), and the table's last 31 days on disk.
- `GET /api/Dhan/trades/footprint?securityId=&date=&from=&to=&barMinutes=&step=` (admin):
  the session as footprint bars, built on the server. See [Footprint chart](#footprint-chart).
- `GET /api/Dhan/trades/range?securityId=&from=&to=&maxRows=` (admin): every row after
  `from` up to `to`, in arrival order, prices in rupees. Defaults: the last instrument
  recorded, the last minute, 5,000 rows (at most 50,000). When `truncated`, read on from
  `nextFromUtc`: a page never ends inside one frame's packets, so nothing is skipped.
  At most a day per read.
- `POST /api/Dhan/trades/rows` (service account): the recorder's rows. A batch that does
  not validate is refused whole (400); a batch posted twice stores nothing the second
  time.

### What the API log says

Once a minute, from the recorder:

```
[dhan-trades] [dhan-trades] NSE:NIFTY26DECFUT, last minute: 598 packet(s) (10.0 a second; 598 full, 0 quote,
361 book only), 0.10 MB received; 237 row(s) (0 snapshot, 237 trade, 4.0 a second); volume 26,250
placed, 41% of it in 52 packet(s) carrying more than their last trade (several trades in one delta);
~0.06 MB stored (a 390-minute session at this rate ~92,430 rows, ~22 MB before compression);
other 0, unknown 0; parse 0.014 ms a packet; 18,420 stored, 8 waiting; connects 1, reconnects 0
```

(numbers illustrative). Healthy: trade rows every minute from 09:15, `unknown 0`,
`waiting` small, `reconnects 0`. A leg's end says `done: … packet(s) of the instrument
(… row(s) …), … volume placed, … stored, 0 unstored`. A day that loses trades (refused,
nothing sent, or a leg that kept failing) is said once to the System channel, "Trades
not recorded".

### Turning it on (server)

1. In the server's `.env`: `DHAN_TRADES_ENABLED=true`. The next deploy regenerates
   `appsettings.Local.json` with `"Dhan": { "Trades": { "Enabled": true } }`; the
   setting is read every 15 s, so no restart is needed once it is there. Turning it off
   stops a running recorder within 15 s. `Dhan:Trades:Underlying` (NIFTY) names the
   future.
2. The morning's Dhan instrument import must have run (it maps the futures' NSE_FNO
   ids). The socket is the live market feed, on the data plan the live feed already
   uses; nothing from the ₹999 plan is needed.
3. Read the socket table above first: with the depth and closing-auction recorders
   also on, four of the five sockets are in use from 15:28 to 15:42.

### Verifying on the first live day

1. At 09:01, `GET /api/Dhan/trades`: the leg `running: true` on the NIFTY near month,
   `starts: 1`. In the API log, `first packet at 09:0x IST`.
2. Between 09:00 and 09:15: did any `trade` rows come (the pre-open auction's trade)?
   Note it here, in place of "has not been seen yet".
3. Trade times: `TradeTimeUtc` within a second or two of `ReceivedUtc` on the rows of
   a busy minute (`GET /api/Dhan/trades/range`). If they are empty, the trade time is
   neither reading and `ltt_to_utc` needs a look.
4. One minute's rows against the live feed's 1-minute bar of the future: the sum of
   `volumeDelta` close to the bar's volume (the two bin by different clocks), and
   every `price` inside the bar's high and low. A high or low the rows never reach is
   a trade hidden inside a merged packet: worth noting how often.
5. After 15:47, `mergedShare` and `placedShare` in `GET /api/Dhan/trades`: write them
   here, with the packets a second from the minute lines, in place of the estimates.
6. Two days later, `disk` shows the chunk compressed: put its sizes in the table above.

### Footprint chart

Markets → Footprint (`/markets/footprint`, admins) draws the recorded trades as a
footprint chart: a column of price rows per bar, the volume sellers started on the
left of each cell and the volume buyers started on the right, a thin candle beside
it, and each bar's delta (buying less selling) and volume under it. The server builds
the bars (`DhanFootprint` in `DhanFootprint.cs`); no raw row reaches the browser.

**How the server reads the rows.** The session's snapshot and trade rows of one
instrument, from the session's start whatever window is drawn (the tick rule and the
volume counter need what came before it), in `ReceivedUtc`, `Seq` order, read as
[How a footprint reads it](#how-a-footprint-reads-it) says. In short:

- A trade row's `VolumeDelta` goes to its price, in the price row of the step chosen.
  A row is named by its lowest price: ₹1 rows hold 26,012.00 to 26,012.95 in 26,012.
- Its side: the quote rule, then the tick rule, then unknown; the pre-open auction's
  trade has none. The response says how much volume each rule decided.
- A packet whose delta is more than its last trade's quantity is **merged**: the whole
  delta goes to the last trade's price and side, and is counted (per bar and for the
  day), so the chart says how much of it is coarse.
- Bars are IST clock buckets by `ReceivedUtc`: 1, 3, 5 or 15 minutes, starting 09:15,
  09:20 … for five. The OHLC are the prices that placed volume. The point of control is
  the row with the most volume (the lowest of a tie). A bar where nothing was placed is
  left out; the page draws a dashed line where two bars are more than a bar apart.
- **Volume with no price.** Dhan's cumulative counter says how much traded; the rows
  place only their deltas. What the counter adds that no row places is `unplaced`: the
  counter at the session's first packet (`unplacedAtStart`), the jump across a
  reconnect, the count after a restart, and rows that went to the recorder's file.
  `placedShare` is placed over placed plus unplaced.

**The endpoint.** `GET /api/Dhan/trades/footprint` (admin). Defaults: today's session,
the instrument recorded last on it, 5-minute bars, and a price row by bar size (₹0.50
for 1 minute, ₹1 for 3 and 5, ₹2 for 15). `step` is any price in whole paise up to
₹100. `from` and `to` instead of `date` draw a window inside one IST day, with exactly
the bars the whole day gives. Prices in rupees, volumes in units as Dhan sends them:

```
{ securityId, symbol, session, fromUtc, toUtc, barMinutes, step, tick, asOfUtc, truncated,
  recorder: { enabled, recordingNow, tradingDay, legs: [{ symbol, securityId, fromIst, untilIst }] },
  sessions: ["2026-12-07", …], contracts: [{ securityId, symbol, firstUtc, lastUtc, rows }],
  totals: { volume, placed, placedShare, unplaced, unplacedAtStart, buy, sell, unknown, delta,
            byQuote, byTick, auction, undecided, packets, mergedPackets, mergedVolume,
            mergedShare, dayVolume, firstUtc, lastUtc },
  bars: [{ startUtc, open, high, low, close, volume, buy, sell, unknown, delta, poc,
           packets, mergedPackets, mergedVolume, levels: [{ price, buy, sell, unknown }] }] }
```

`tick` is the finest step the day's prices moved by (their greatest common divisor).
`sessions` lists the days with rows, newest first, from the hypertable's chunks (one a
UTC day; a session's 09:00–15:47 IST lies inside the UTC day of the same date), so the
list never decompresses a day. `recorder` is today's plan: `recordingNow` while a leg
runs. A read takes at most 500,000 rows; past that, `truncated`.

**The page.** Session (the days with rows), contract (only when a session has two: the
near month's expiry day), bar size, and price row (the tick, then ₹0.50, ₹1, ₹2, ₹5).
Each half cell is tinted by its share of the bar's busiest cell; the point of control
is outlined; a **diagonal imbalance** is set in bold: the buying at a price at least 3
times the selling one row below, or the selling at least 3 times the buying one row
above, both rows inside the bar (a side against an empty row counts). The price axis
and the delta, volume and time rows stay in view while the ladder scrolls; the pointer
shows a row's numbers. While the recorder runs the page asks every 5 seconds and keeps
the newest bar in view unless the reader has scrolled away; on a trading day before
the recorder starts, every 30 seconds; a past day, once. Opened on a day with nothing
recorded and nothing coming (a holiday, or the recorder off), it moves to the newest
session with rows. Under the chart, a note says what is inferred, with the session's
numbers: the share of volume the book decided, the share the price move decided, the
merged share and the volume with no price.

**What it costs.** Each ask reads the session's rows up to now, a range scan on the key
(about 94 thousand rows a session at the working estimate above), and builds the bars
in memory: 250 thousand rows into 1-minute bars of ₹0.50 rows took about 0.1 s (a
debug build, Apple M1). The answer for a session of 5-minute bars at ₹1 is in the
order of 100 KB of JSON. The database read is not measured yet: the first full day's
request time in the API log is the number to note here. A background tab does not ask.

## US stocks at night (Global Stocks Live Feed)

Dhan streams US-listed stocks and funds (segment `INX_EQ`) on a socket of its own, the
[Global Stocks Live Feed](https://docs.dhanhq.co/api/v2/global-stocks/data-apis/broadcast-websocket),
`wss://global-stocks-api-feed.dhan.co`. The US session is the Indian night, when the
day's Indian sockets are closed, so the desk records about twenty US listings through
it: the India funds (and the Indian ADRs, if Dhan ever lists them) for the morning's
"overnight" line, and a handful of large US names and index funds for context. This is
the recording half of the research idea "ADR move → NSE open gap"; there is no
strategy here.

### What Dhan lists, and what is recorded

Dhan's US instrument list
([`us-stock-scrip-master.csv`](https://docs.dhanhq.co/api/v2/instruments), public, no
sign-in) had 11,822 rows on 4 Dec 2026: NYSE, Nasdaq, NYSE Arca and Cboe listings,
`SCRIP_CODE` the security id the feed takes and `SYMBOL` the ticker (the ids run from
10000001 in ticker order).

**None of the five Indian ADRs is in it**: not Infosys (INFY), Wipro (WIT), HDFC Bank
(HDB), ICICI Bank (IBN) or Dr Reddy's (RDY), by ticker, by name or by ISIN, and the
security ids leave no gap where they would sort. Dhan lists what its customers may buy
from India, and no Indian company's ADR is among them. They stay in the catalogue
(`DhanGlobalCatalogue`) with their NSE share and ratio, so the night Dhan lists one it
is recorded and shown with no code change; until then `GET /api/Dhan/global` and the
recorder's first line name them as not listed. MakeMyTrip (MMYT) is listed, but it is
an Indian company's own Nasdaq shares, not an ADR of an NSE-listed company, so it is
left out.

| Role | Listings (Dhan's id) | Set against | In the morning line |
| --- | --- | --- | --- |
| Indian ADRs, not listed by Dhan | INFY, WIT, HDB, IBN, RDY | `NSE:INFY-EQ`, `NSE:WIPRO-EQ`, `NSE:HDFCBANK-EQ`, `NSE:ICICIBANK-EQ`, `NSE:DRREDDY-EQ`; NSE shares per ADS 1, 1, 3, 2, 1 | yes |
| India funds | INDY, iShares India 50 (10005221); INDA, iShares MSCI India (10005211) | NIFTY 50 | INDY |
| US index funds | SPY (10009619), QQQ (10008402), DIA (10002663), IWM (10005457) | — | SPY, QQQ |
| Large US stocks | AAPL, MSFT, NVDA, AMZN, GOOGL, META, TSLA, JPM | — | no |
| US peers of Indian IT | ACN (Accenture), CTSH (Cognizant) | — | no |

Shares per ADS are from the companies' SEC filings: HDFC Bank kept three through its
1:1 bonus of August 2025 (the ADSs doubled instead), and Dr Reddy's kept one through its
5-for-1 split of October 2024. Sixteen listings are subscribed today.

### What Dhan sends

From Dhan's page, and read on the socket on 4 Dec 2026 at 01:53 IST (US session open,
seven listings, 30 s) and again over the US close at 02:29–02:30 IST (five listings, 56 s):

- **Connect** to `wss://global-stocks-api-feed.dhan.co/?clientId=…&token=…&authType=2&version=2`.
- **Subscribe** with JSON, at most 100 instruments a message: request code 15 for
  trades, 17 for OHLC, each listing as `{"exchangeSegment": "INX_EQ", "securityId": "10009619"}`.
  Code 12 disconnects.
- **Packets** are binary, little-endian, several to a frame (108-byte frames, four
  27-byte packets, were the most common). Each starts with an 11-byte header: `uint8`
  segment (14 for `INX_EQ`), `int32` security id, the id again, `uint8` length of the
  packet, `uint8` code.

| Code | Packet | Bytes | Body |
| --- | --- | --- | --- |
| 1 | Trade | 27 | `float32` last price, `int32` day volume, `int32` trade time (LTT), `int32` update time (LUT) |
| 3 | OHLC | 27 | `float32` open, close, high, low, in that order |
| 32 | Previous close | 15 | `float32` |
| 33 | Price band | 19 | `float32` upper, lower |
| 36 | 52-week range | 19 | `float32` high, low |
| 29 | Market status | 18 | three bytes of market type, `int32` status |
| 50 | Error | 13 | `int16` code (805 too many sockets, 806 no plan, 807–809 the token), alone in its frame |

- On subscribing, each listing's last trade, previous close, band and 52-week range
  come at once; then a trade packet and an OHLC packet about once a second for a liquid
  listing (SPY, QQQ, AAPL), less for a thin one (INDY: a few a minute). Seven listings
  sent 100 trade and 99 OHLC packets in 30 s.
- **The OHLC packet's "close" is the previous close** during the session (SPY's read
  738.86, its previous close, all night).
- **At the close Dhan stops.** The last trade packets came at 20:59:59 UTC (15:59:59
  New York); in the 35 s after 16:00:00 nothing came: no closing-auction print, no
  after-hours trade, no market-status packet, no new OHLC packet. So the session's close
  the recorder keeps is the last trade Dhan sent before 16:00, which can differ from the
  official closing-auction price by a few cents; Dhan's previous-close packet on the
  next night carries the official one. Whether an OHLC or status packet comes later in
  the ten minutes the socket stays open is not known yet (the recorder logs any status
  packet it gets).
- The day volume moved in steps, not with every trade (SPY's stayed at 31,062,941
  through the session's last 20 s): read it as Dhan's running figure, not a tape.

**Trade times.** Dhan's page calls LTT a Unix epoch, and its own sample decodes to 2016
unless read as seconds since 1980. On the socket LTT was **IST wall-clock time written
as an epoch**, 5 h 30 m ahead of the clock (as the NSE feed's trade times were until
2 Dec 2026), and LUT a **true UTC epoch**, within a second of the packet's arrival. Each
trade's time is therefore read by what its own LUT proves (`trade_time` in
`dhan_global.py`): LTT less 0, 5 h 30 m or the 1980 offset, whichever puts the trade at
most 15 minutes before its update and not after it. A stale snapshot fits too, since its
LUT travels with it (a thin fund's last trade, 44 minutes old, read correctly). If no
reading fits, the update time stands in, and failing that the arrival. Which reading was
used is counted in the log and kept with each session (`TradeTimeReading`), and every
bar also keeps when its last packet arrived (`LastReceivedUtc`, the server's clock).

### How it runs

- **A process of its own,** `python -m market_data.live.dhan_global`, started by the API
  (`DhanGlobalScheduler`) for each US session and stopping itself at the window's end.
  The Indian feeds are not touched.
- **The window** (`DhanGlobalSchedule`): five minutes before the New York open to ten
  minutes after its close, so the socket is subscribed before the first trade. Nothing
  is written in IST; the US session comes from `UsEquityCalendar`, with New York's
  daylight saving from the operating system's time-zone database:

  | New York | IST window | Example |
  | --- | --- | --- |
  | Standard time (first Sunday of November to second Sunday of March) | 19:55–02:40 | 3 Dec 2026 |
  | Summer time | 18:55–01:40 | 9 Mar 2026, the first session after the change |
  | An early close (13:00) | 19:55–23:40 (18:55–22:40 in summer) | 27 Nov 2026, 24 Dec 2026 |

- **US holidays** are worked out from NYSE's rules, not kept as a list, so they never
  run out of years: New Year's Day (not kept when it falls on a Saturday), Martin Luther
  King Jr. Day, Washington's Birthday, Good Friday, Memorial Day, Juneteenth,
  Independence Day, Labor Day, Thanksgiving and Christmas, a Saturday holiday kept on the
  Friday and a Sunday one on the Monday; early closes on 3 July and 24 December (Monday
  to Thursday) and the day after Thanksgiving. Tests pin 2026 and 2027 to NYSE's
  published calendars. What the rules cannot know is a closure announced at short notice
  (a national day of mourning, as on 9 Jan 2025): that night the recorder connects, no
  trade comes, and it ends as "nothing streamed" (exit 3), said once to the System
  channel.
- **What it subscribes** (`GET /api/Dhan/global/instruments`): the catalogue matched by
  ticker to Dhan's US instrument list, which the API reads at most every six hours
  (about 2 MB; a failed read keeps the last copy).
- **The token** comes the way the live feed takes it: the API's Dhan session, then
  `.env`. It is never printed; the socket's address is never logged.

### Dhan's socket limit

Dhan's global-feed page repeats the rule: five sockets per client id, and a sixth
disconnects the **oldest** with 805. In the day the oldest is the live NSE feed. This
recorder takes a socket at night only:

| Who | When |
| --- | --- |
| The live feed | 08:45 to the MCX close (23:30 or 23:55); `market-close.sh` stops it at 23:58 |
| The closing-auction recorder | 15:28–15:42 |
| The 200-level depth recorder | 09:13 to two minutes after the derivatives close |
| The trades recorder for the footprint | 09:00 to two minutes after the derivatives close |
| **This recorder** | 19:55–02:40 IST (18:55–01:40 in New York's summer) |

So at most two are open at night (the live feed until the MCX close, and this one).
This recorder can never be more than one of them, and never in the Indian day:

- **Never inside 08:30–16:30 IST**, on any date. `DhanGlobalSchedule.WindowFor` refuses a
  window that touches that band (no US session comes near it; the guard is there so no
  change of hours, zone data or code can make it happen), `Due` refuses a start, and the
  Python process refuses to connect (exit 6) and stops before a reconnect that would.
  A test walks every minute of that band through a winter and a summer month.
- **One process.** The API starts the next only after the last has exited, and a file
  lock (`$DESK_STATE_DIR/dhan-global.lock`) stops a second even when an API that died
  hard left its child running (that one exits 5, "busy").
- **One socket in the process.** A socket is opened only after the last one's thread
  has ended; if a closed socket's thread will not end within 15 s, the process stops.
- **No tight loop.** At most 10 connects a process, 5 s, 10 s, 20 s … up to 2 minutes
  apart; at most 6 processes a night, 1, 2, 4, 8 and 16 minutes apart.
- **Never after a refusal.** 805 and 806 end the night at once (exit 4). After 807–810 it
  reconnects only if the API has a different token.

### What is stored, and why minute bars

Two tables:

- `dhan_global_bars`, a TimescaleDB hypertable: **one bar per listing per minute** of
  the regular session, built in the recorder from the trade packets by trade time. Key
  `(SecurityId, BarStartUtc)`; `Open`, `High`, `Low`, `Close` (US dollars, four
  decimals), `DayVolume` (Dhan's day volume at the bar's last trade; a minute's volume is
  the difference from the bar before), `Updates` (trade packets in the minute),
  `LastTradeUtc`, `LastReceivedUtc`, `SessionDate` (the New York date), `Ticker`.
  One-day chunks (a US session falls inside one UTC day), compressed after two days,
  segmented by listing; archived to Drive a day at a time like the other recorded
  tables, and left out of the daily dump once archived. The closing print, stamped at
  the close itself, goes into the last minute; trades before the open or after the
  close (last night's after-hours print in the subscribe snapshot) make no bar and are
  counted. A minute is posted five seconds after it ends, once; a minute posted again,
  or by a second process after a restart, is merged (wider high and low, the later
  close), never doubled.
- `dhan_global_sessions`, a plain table: **one row per listing per US session** with
  the previous close (Dhan's packet), the session's open, high, low and close from its
  trades, the first and last trade times, Dhan's own OHLC packet with when it came, the
  price band, the 52-week range, the trade-time reading, and the NSE pairing (role, NSE
  symbol, shares per ADS) as it stood that night. Posted once a minute and at the end,
  merged the same way.

**Why minute bars, not a quote a second.** The morning needs the session's close and
previous close; the research ahead needs the night's path (did the move come at the US
open, or late?). A minute bar keeps both. Twenty listings over a 390-minute session:

| Kept | Rows a night | Before compression | A year (252 nights), before | A year, compressed (estimate) |
| --- | --- | --- | --- | --- |
| **Minute bars** (the choice) | at most 7,800 | about 1.3 MB (about 165 bytes a row with its key) | about 0.33 GB | 20–40 MB |
| A conflated quote a second | up to 468,000 (about 220,000 at the rate seen on 4 Dec) | 29–61 MB (about 130 bytes a row) | 7–15 GB | 1–3 GB |

The quote a second is up to sixty times the rows (nearly thirty at the 4 Dec rate), for a path nobody reads at that
grain; at Dhan's own rate (about one trade packet a second for a liquid listing) it would
be most of what Dhan sends. The session rows are about twenty a night. Should a study
need seconds, the recorder can keep them without a socket change.

### The morning line

`GET /api/Dhan/global/overnight` and Ira's 09:10 briefing read the same
(`DhanGlobalOvernightReader`):

- **Which night**: the latest US session that has closed, while it is news to NSE, that
  is, it closed after NSE's last close. So from 02:30 IST (01:30 in New York's summer) to
  the next NSE close; a Monday reads Friday's session; after a US holiday there is
  nothing new and nothing is said.
- **The move** is the US close against Dhan's previous close: how an ADR's night is
  quoted ("Infosys ADR up 1.8% overnight").
- **Against the NSE close.** The US session opens about four and a half hours after
  NSE's close, so its move already holds that NSE day; beside it the line puts the
  counterpart's own last NSE move (its close against the close before, from the desk's
  minute bars), and the difference is roughly what the night added. For an ADR, when a
  USD/INR rate is known (the latest daily close of Yahoo's `INR=X` that the
  global-markets recorder keeps in `market_global_daily`), its close is also put in
  rupees for one NSE share, `close × USD/INR ÷ shares per ADS`, against the NSE close.
  That figure carries the ADR's standing premium (HDFC Bank's has been 10–20%), so it is
  shown, never read as a gap. An India fund is compared in per cent only: its price is
  not an index level.
- **Nothing to say, nothing said**: no recorded session, none since NSE's last close,
  or none of the briefing's listings with a close and a previous close.

The 08:45 morning job (`scripts/market-open.sh`, step 6b) says the full line in its log
and adds it to the tally's message, which the trades channel and Ira's feed get:

```
US overnight (Dhan, Thu 3 Dec close): India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%; S&P 500 (SPY) 0.0%, Nasdaq 100 (QQQ) +0.9%.
```

With an ADR listed it would lead: `Infosys ADR +1.8% overnight vs NSE close -0.4% (₹1,628.60 a share at ₹84.20/$, +2.9% vs the NSE close)`.
Ira's briefing, which has about 350 characters for everything, takes the brief form,
after the plan and before the night's news: `US overnight: INDY -0.5% vs NIFTY 50 -0.3%, SPY 0.0%, QQQ +0.9%.`

### Endpoints

- `GET /api/Dhan/global` (admin): whether it is on, tonight's US session and window (IST
  and New York, the early close), or the holiday; the listings recorded and those Dhan
  does not list; starts, running, the last outcome; what the night stored (bars,
  listings, sessions, first and last minute); the bars table's last 31 days on disk
  before and after compression.
- `GET /api/Dhan/global/session?session=&ticker=` (admin): a night's session rows (the
  latest when no date is given) with each listing's change, and one listing's minute
  bars when a ticker is named.
- `GET /api/Dhan/global/overnight` (admin, service account): the morning's moves, the
  line (`text`) and its brief form (`brief`); both null when there is nothing to say.
- `GET /api/Dhan/global/instruments`, `POST /api/Dhan/global/rows` (service account):
  the recorder's. A batch that does not validate is refused whole (400) and the
  recorder writes it to `logs/dhan-global/`.

### What the API log says

Once a minute, from the recorder:

```
[dhan-global] last minute: 1,512 packet(s) (756 trade, 756 OHLC, 0 unknown), 40.8 kB received; 16 of 16 listing(s)
traded; 16 bar(s) posted; night so far: 98,213 session trade(s), 41 outside the session, 0 late; trade times read
as ist; parse 0.004 ms a packet; 2,031 stored, 0 waiting; connects 1, reconnects 0
```

(numbers illustrative). The first lines of a night name the listings and the ones Dhan
does not list, then `first session trade at 20:00:0x IST (…); trade times read as ist`.
The end says `done: … trade packet(s), … in the session …; trade times read as …; N of
16 listing(s) traded; … row(s) stored, 0 unstored`. Healthy: every listing trading,
`unknown 0`, `late` near 0, `waiting` small. A night that loses its bars (nothing
streamed, refused, or a process that kept failing) is said once to the System channel,
"US stocks not recorded".

### Turning it on (server)

1. In the server's `.env`: `DHAN_GLOBAL_ENABLED=true`. The next deploy regenerates
   `appsettings.Local.json` with `"Dhan": { "Global": { "Enabled": true } }`; the
   setting is read every 15 s, so no restart is needed once it is there, and turning it
   off stops a running recorder within 15 s.
2. The account needs a Dhan data plan (the US feed is in the ₹499 plan and above).

### Verifying on the first night

1. Before the window, `GET /api/Dhan/global`: `enabled: true`, tonight's window
   19:55–02:40 IST (winter), sixteen listings, the five ADRs under `notListedByDhan`.
2. At 19:56 IST: `running: true`, `starts: 1`; in the API log `connected (connect 1);
   subscribed trade and OHLC for 16 listing(s)`, then after 20:00 `first session trade
   at 20:00:0x IST … trade times read as ist`, and a minute line each minute.
3. During the night, `GET /api/Dhan/global/session?ticker=SPY`: SPY's bars minute by
   minute, the session rows with `prevClose` and a moving `close`; in SQL,
   `select count(*), count(distinct "SecurityId") from dhan_global_bars where "SessionDate" = '<date>'`.
4. After 02:40 IST: `lastOutcome` starts with `recorded`; `stored.bars` near 16 × 390
   (thin listings skip minutes).
5. At 08:45 the morning job's log has the `US overnight (Dhan, … close): …` line, and the
   tally's message carries it; at 09:10 Ira's briefing says `US overnight: …`. Check the
   numbers against the session rows (`changePercent`).
6. Two days later `disk` shows the night's chunk compressed: put its size in place of
   the estimate above.

### Not verified live yet

- Whether Dhan sends an OHLC or market-status packet in the ten minutes after the close
  (none came in the first 35 s on 4 Dec 2026), and so whether `DhanClose` ever holds the
  session's own close.
- A whole night: the rate over hours, reconnects, and the minute line's real numbers.
- An early close and a daylight-saving change on the socket (both are pinned by tests).

## How symbols are translated

Dhan identifies an instrument by an **exchange segment** and a numeric
**security id**; the platform by its canonical symbol. A mapping row stores
Dhan's side as `SEGMENT:SECURITYID:INSTRUMENT`, for example
`NSE_FNO:47317:OPTIDX` for `NSE:NIFTY2691523950CE`.

- **Indices** are a fixed table: NIFTY 13, BANKNIFTY 25, FINNIFTY 27,
  MIDCPNIFTY 442 (NSE), SENSEX 51, BANKEX 69 (BSE), all in segment `IDX_I`.
- **Everything else** comes from the instrument import, which matches Dhan's
  master to the platform's instruments **by contract, never by building a name**.
  - Options: exchange, underlying, expiry date, strike and CE/PE.
  - Futures: exchange, underlying and expiry.
  - NSE equities: the symbol, series EQ.

Traps in Dhan's master file, all handled:

| Trap | Why it matters |
| --- | --- |
| The derivative rows give NIFTY's underlying id as **26000**, while the index itself, the chain and the feed use **13**. | Matching on that id would pair options with the wrong instrument, so the underlying is matched by symbol. |
| A future's strike is `-0.01`, not zero. | A zero test would not recognise the row as a future. |
| `INSTRUMENT_TYPE` says `OP` on NSE but `OPTIDX` on BSE. | The `INSTRUMENT` column is the consistent one. |
| Expired contracts are still in the file. | They are skipped. |
| The header ends with a trailing comma. | Columns are read by name. |

Of 104,355 live instruments, 104,114 matched. The remaining 235 are NSE shares
outside the EQ series, which Dhan lists under other series.

## History rules

- Timestamps mark the **start** of each bar. A 1-minute session runs 09:15 to
  15:29: 375 bars.
- Dhan's `fromDate` **excludes a bar that starts exactly on it**. Asked from 09:15,
  the 5-minute answer began at 09:20.
- **Intraday requests ask whole IST dates**: from the range's first date to the
  day after its last (`toDate` is exclusive). The result is then trimmed to the
  range asked for. A time in `toDate` is not reliable:

  | When asked | Request | Answer |
  | --- | --- | --- |
  | 2 Dec 2026, during the session | NIFTY, "2 Dec 09:00" to "2 Dec 15:45" | that morning's bars, 09:15 to 10:41 |
  | 3 Dec 2026, 02:15 IST | NIFTY, a NIFTY option, RELIANCE and a stock option, "2 Dec 09:14" to "2 Dec 12:00", "15:30", "15:31" or "15:45" | no bars at all |
  | 3 Dec 2026, 02:15 IST | a stock option, "25 Nov 09:14" to "2 Dec 15:31" | 25 Nov to 1 Dec, nothing of 2 Dec |
  | 3 Dec 2026 | a stock option, "2 Dec" to "3 Dec" | all of 2 Dec; and "2 Dec 12:00" to "3 Dec 09:00" gave 2 Dec from 12:01 |

  Until 3 Dec the requests carried times, so a range ending on a past day could
  come back without that day: the history sync then went to the next vendor, or
  kept a window short of its last day.
- Daily bars are stamped 00:00 IST of their date, and the daily `toDate` is
  exclusive.
- Intraday requests cover at most **90 days**. A window is 89 days, because a
  whole-date request touches one date more than its length when it starts in
  the middle of a day; longer ranges are split automatically. History goes back
  five years intraday, and to inception daily.
- Derivatives and MCX return **open interest** per bar. An OI of zero is reported
  as unknown, not as "every position closed".
- Index bars carry a volume figure. What Dhan aggregates into it is not yet
  documented, so treat it as indicative.
- A stock option's 1-minute day ran 09:15 to 15:39 IST on 2 Dec 2026: 385 bars,
  minutes without a trade included with zero volume.

## Option chain

One call per underlying and expiry. For each strike, calls and puts carry:
- last price, previous close and average price;
- best bid and ask with sizes;
- OI and previous OI, with the change computed;
- volume and previous volume;
- implied volatility;
- delta, theta, gamma and vega;
- the contract's security id.

Greeks or an IV of exactly zero mean Dhan could not price that option (seen on
deep in-the-money puts), and are reported as unknown.

Example, BANKNIFTY 29 Sep 2026, spot 56,606.55, 359 strikes, PCR 0.92:

| 56600 | LTP | OI | OI change | Volume | IV | Delta |
| --- | --- | --- | --- | --- | --- | --- |
| Call | 818.90 | 1,28,520 | +12,870 | 14,35,410 | 14.8 | 0.563 |
| Put | 493.90 | 1,32,990 | +30,840 | 9,21,870 | 13.1 | −0.431 |

## Expired options history

Dhan sells minute bars for option series named by their distance from the
money: "NIFTY, nearest weekly expiry, one strike above ATM, call". Each bar has
premium OHLC, volume, OI, IV, the strike at that moment and the index spot. It
is the platform's only record of option premiums, OI and IV from before its own
chain recording began on 2026-09-14. It exists for researching option-buying
strategies on real history.

The importer fetches these series into **`option_history_bars`**, a TimescaleDB
hypertable (migration `OptionHistoryBars`). Its setup:
- 7-day chunks on `BarStartUtc`;
- compression after 7 days, segmented by `Underlying`;
- no retention policy.

| Column | Meaning |
| --- | --- |
| `Underlying` | `NIFTY`, `BANKNIFTY`, `FINNIFTY`, `MIDCPNIFTY`, `SENSEX`, `BANKEX` |
| `ExpiryFlag`, `ExpiryCode` | `WEEK`/`MONTH`; 1 nearest, 2 next, 3 far |
| `ExpiryDate` | Always null: Dhan does not send it (see below). Backtests take the expiry from the exchange calendar, `SeedData/index_option_expiries.json` |
| `StrikeOffset`, `Strike` | 0 is ATM, +1 one strike above; `Strike` is the strike at that offset during the bar |
| `OptionType` | `CE` / `PE` |
| `Resolution` | `1m`, `5m`, `15m`, `60m` |
| `BarStartUtc` | Bar start |
| `Open`…`Close`, `Volume`, `OpenInterest`, `ImpliedVolatility`, `SpotPrice` | As Dhan sends them. OI, IV or spot of 0 are stored as null. Volume and OI are in units, not lots. IV is in percent. |
| `SourceKey` | `dhan` |

The unique index is (Underlying, ExpiryFlag, ExpiryCode, StrikeOffset,
OptionType, Resolution, BarStartUtc). Inserts use `ON CONFLICT DO NOTHING`, so
a re-import writes nothing twice. This also holds for chunks that are already
compressed (checked on TimescaleDB 2.27).

### Endpoints (admin only)

| Call | What it does |
| --- | --- |
| `POST /api/Dhan/option-history/import` | Queues an import and returns `202` with a `jobId` straight away |
| `GET /api/Dhan/option-history/jobs/{id}` | Progress: windows total/done/remaining, what was skipped, empty or failed, rows, requests, retries, ETA, errors |
| `GET /api/Dhan/option-history/jobs` | Every job this process knows, newest first |
| `POST /api/Dhan/option-history/jobs/{id}/cancel` | Stops a job after the requests already in flight |
| `GET /api/Dhan/option-history/coverage?underlying=NIFTY` | For each series: days, bars, first and last day, and runs of consecutive weekdays (every missing weekday, holidays included, breaks a run) |

```json
POST /api/Dhan/option-history/import
{"underlying":"NIFTY","from":"2025-08-01","to":"2025-09-30",
 "strikeOffsets":"-3..3","optionTypes":["CE","PE"],
 "expiryFlag":"WEEK","expiryCode":1,"interval":"5"}
```

- `strikeOffsets` may be written as `"-3..3"`, as `[-3,-2,-1,0,1,2,3]`, or as a
  single number. It must lie within ±10.
- Defaults: `CE` and `PE`, `WEEK`, code 1, interval `5`.
- `to` must be before today, because a session still in progress would be
  stored half-finished.

### How an import runs

1. **Trading days.** It reads the underlying index's daily bars from Dhan: one
   request per year. This gives the exchange's own calendar, including years
   the holiday table does not cover. If that read fails, every weekday counts
   as a trading day.
2. **Windows.** The range is cut into windows of one day, each asked from that
   day to the next. Since about December 2026 Dhan answers at most two calendar
   days per request, `toDate` included. Each window is asked for once per
   series, where a series is one offset and one option type.
3. **Skipping.** A window is skipped if the series already has bars on every
   trading day in it, or if the window has no trading days at all. So posting
   the same import again resumes it. Jobs live in memory, so an API restart
   loses the job but keeps the data.
4. **Fetching.** Four lanes run at once. All of them share the process-wide
   `DhanRateGate` (one data request per 220 ms).
5. **Retries.** Throttling (429, 805, `DH-904`), Dhan server errors and network
   failures are retried after 2, 5, 15, 30 and 60 s. Other failures are handled
   differently:
   - a refused token or a missing data plan fails the whole job at once;
   - any other refusal fails only that window, which is listed under `errors`,
     and the job carries on.
6. **Empty answers.** If Dhan returns no bars for a window that has trading
   days, the window is counted as done and reported under `windows.empty`.

Estimate (one-day windows): 2 years × 3 underlyings × ATM±3 × CE+PE is about
500 trading days × 14 series × 3, or about 21,000 requests. The gate allows
this in about 80 minutes; with Dhan answering in 0.2–4.5 s per request, expect
1.5–3 hours. That is about a fifth of the 100,000-request daily cap, so a
longer import should be split over nights. At 1-minute bars it is about 7.8
million rows; at 5-minute bars, about 1.6 million. Weekends and holidays cost
nothing: a window with no trading day is skipped.

### The evening import

`DhanOptionHistoryDailyWorker` (`DhanOptionHistoryDaily.cs`, built 6 Dec 2026)
keeps `option_history_bars` current. Before it, the table ended on whatever day
someone last posted an import: on 6 Dec 2026 it ended on 16 Sep, so the
Strategy Lab could not test anything later.

- **When.** 30 minutes after the derivatives close on each trading day
  (`AfterCloseMinutes`). It never runs from 45 minutes before an open: the same
  rule as the stock-option bar pull.
- **What.** One import per underlying (`Underlyings`, default NIFTY, BANKNIFTY,
  SENSEX): ATM±10 (`StrikesEachSide`), calls and puts, WEEK code 1, 1-minute.
  These are the series the Lab reads. They go through the same queue as an
  import from the console, so they appear in `GET /api/Dhan/option-history/jobs`.
- **How much.** Each evening asks for the last ten trading days (`CatchUpDays`).
  Days already stored are skipped without a request, so a normal evening costs
  about 42 requests an underlying plus one calendar read. An evening missed
  (API down, Dhan signed out) is filled on the next one.
- **Retries.** If an import fails or a window fails, it is tried again 30
  minutes later. What it has finished is kept in memory: after a restart it
  asks again, and every stored day is skipped.
- **Dhan signed out.** With no token (a weekend, or before the morning
  sign-in) or a lapsed data plan, an import stops at its first request and logs
  a warning with the reason, not an error, so no incident opens on each
  30-minute try. Until 13 Dec 2026 it logged an error: a restart on a Saturday
  night opened incident #633, which counted 27 tries.
- **Today.** The day's session is in once Dhan's index calendar shows it. If
  the calendar does not show the day yet, that day is filled the next evening.
- **Switch.** `DHAN_OPTION_HISTORY_DAILY_ENABLED=true` in the server's `.env`,
  written into `Dhan:OptionHistoryDaily` by the next deploy. Only the host that
  records turns it on, because the data-API budget is the account's.

### Verified against the live API (2026-09-15)

Where Dhan's answers differ from its documentation, the answers win.

| Fact | Detail |
| --- | --- |
| Timestamps | Epoch seconds, **bar start**. The first bar is 09:15 IST. The 1-minute `spot` equals the NIFTY index's 1-minute **close** for the same stamp, and the 5-minute `spot` equals the index's 5-minute close. |
| `toDate` | **Inclusive** in practice, though documented as exclusive: from 2025-09-01 to 2025-09-01 returned that day's 75 bars. The importer asks for one day past the window and trims, which is correct either way. |
| Range per call | **Two calendar days at most, `toDate` included** (re-checked 7 Dec 2026). In September 2026 it was documented as 30 days, a 44-day request answered, and 60 days was refused with `DH-905`. On 6 Dec 2026, NIFTY ATM CE for 17 Sep alone answered 385 one-minute bars and longer ranges were refused. On 7 Dec 2026, NIFTY 17 to 18 Sep answered 770 bars (both days), TCS 3 to 4 Nov 2025 answered 750, and 3 to 5 Nov 2025, 7 to 10 Nov 2025 and a whole month were refused with `DH-905`. The index importer asks one day per request (that day to the next); the stock backfill asks two. |
| History depth | Data starts in **August 2020**: 2020-08-03 answers, July 2020 is empty. Recent weeks are served too, including today's session after the close. |
| `expiryCode` | **1 is the nearest**, 2 the next, 3 the far. `0` is refused ("expiryCode is required"), although the annexure lists 0 as current. On expiry day, code 1 is still the contract expiring that day: it closed at 0.05 at 15:27 on 2025-09-02. |
| `WEEK` without weeklies | BANKNIFTY and BANKEX `WEEK` answer with the **monthly** series (identical bars to `MONTH`), with no error. |
| Strikes | ATM−10 to ATM+10 answer for index options, weekly and monthly. `ATM+11` answers 200 with empty arrays. A malformed strike such as `"+1"` is silently read as ATM. Lower case `atm+1` works. |
| CE / PE | A CALL request fills `ce` and returns `pe` as null. A PUT request does the reverse. |
| Intervals | 1, 5, 15 and 60 answer. **25 is refused** (`DH-905`) although it is documented. 60-minute bars start at 09:15. |
| BSE | SENSEX (51) and BANKEX (69) need `exchangeSegment` **`BSE_FNO`**. Under `NSE_FNO` or `IDX_I` they answer 200 with no bars. |
| Holidays | 200 with every array empty. The same shape is returned for out-of-range strikes, wrong segments and dates before 2020-08. |
| Extra bars | Some days carry bars after 15:25 (15:30 and 15:35 in September 2026). They are stored as sent. |
| Bar counts | 7,125 one-minute bars for a 30-day window (19 sessions) in September 2026; 385 for one session (09:15–15:39) in December. |

**Traps for research:**
- **Bars coarser than 1 minute mix strikes.** When ATM moves inside a 5-minute
  bar, the bar is built from minutes of two different contracts. For example,
  NIFTY CE at 09:20 on 2025-09-01 shows `strike` 24550, but its open (102.45)
  and high (104.8) are the 24500 strike's prices. `strike` is the strike at
  the bar's end. Use 1-minute bars wherever a premium's path matters.
- **The series rolls.** After an expiry, the same offset and code point to the
  next contract. Dhan does not send the expiry date, and the platform has no
  historical expiry calendar (its holiday table starts in 2026), so
  `ExpiryDate` is left null rather than guessed.

## Five-year stock backfill

`DhanStockBackfillWorker` (`DhanStockBackfill.cs`, built 7 Dec 2026) loads five
years of history for every current F&O stock, for backtests:
- **the stock's own 1-minute candles**, into `candles` as `NSE:<STOCK>-EQ`, resolution `1`;
- **its expired options' 1-minute bars with OI**, into `option_contract_bars`
  under the contract's own symbol (`NSE:TCS25DEC3140CE`).

Before it, the platform had no stock minutes older than a few weeks, and stock
options only from the chain recorder's first day (7 Dec 2026). The only older
copy was 5-minute files on Drive (`archive/research/equities`), so nothing was
loaded from files.

### What Dhan serves (checked 7 Dec 2026)

| Fact | Detail |
| --- | --- |
| Request | `POST /charts/rollingoption`, `exchangeSegment` `NSE_FNO`, `instrument` `OPTSTK`, `securityId` the stock's **NSE cash** id, `expiryFlag` `MONTH`, interval `1` |
| Range per call | Two calendar days at most, `toDate` included. A trading week costs three requests: Mon+Tue, Wed+Thu, Fri. |
| Strikes | ATM−3 to ATM+3. ATM+4, ATM+5, ATM+10 and ATM−6 answer 200 with empty arrays, on an ordinary day and in expiry week. |
| Expiry codes | 1 is the nearest monthly expiry (on its expiry day still the expiring contract), 2 the next, 3 the one after (thin: 18 of 750 bars with OI for RELIANCE). Code 2 is close to empty before late 2025. |
| Depth | Five years back from today, rolling: on 7 Dec 2026, 9 Dec 2021 answered whole days (TCS, HDFCBANK, SBIN) and 7 Dec 2021 nothing. Each day the oldest day is lost, so the backfill goes oldest first. |
| Accuracy | TCS ATM CE on 7 Dec 2026 matched the Dec 2660 CE contract's own `/charts/intraday` bars in OI at all 167 shared minutes, and in close at 153 of them (the rest by 0.05 to 0.45). |
| Splits and bonuses | A stock whose shares were split or given a bonus inside the five years is served badly before the event: RELIANCE (1:1 bonus, Oct 2024) answers strikes near the old price against a spot near the adjusted one, and most days not at all. Bars are stored as Dhan sends them. |
| Not listed yet | A stock before its F&O listing answers every series empty (JIOFIN). |
| Stock candles | `POST /charts/intraday`, `NSE_EQ`, interval 1, at most 89 days per request. Bars outside 09:15–15:29 IST are dropped. From 3 Aug 2026 Dhan's answer ends at 15:14 (360 bars a day; ABB, checked by a direct call on 7 Dec 2026), so those days are stored to 15:14. |

Dhan does not send the expiry date. The backfill names each bar's contract from
the monthly expiry rule:
- the last Thursday of the month before September 2025, the last Tuesday from then on;
- moved back to the trading day before when that day is a holiday (30 Mar 2023
  became the 29th; 24 Nov 2026 became the 23rd);
- months past the exchange calendar's last known day take the listed contracts'
  own date.

On an expiry day, code 1 is still the expiring contract; from the next day it is
the next month's. The rule matched NSE's monthly NIFTY expiry in all 57 months
from December 2021 to August 2026.

### How it runs

1. **Plan, once per IST day.** It reads:
   - the F&O stocks (`DhanFnoStocks`) and their Dhan cash ids;
   - the exchange's trading days from NIFTY's daily bars;
   - the range, from today less five years plus one day, to yesterday.

   Stocks without a Dhan cash id are listed under `stocksWithoutDhanId` and skipped.
2. **Candles first.** For each stock, every 89-day window that still lacks a
   trading day is asked for. Candles already stored (the live feed's, FYERS's)
   are kept: inserts are `ON CONFLICT DO NOTHING`.
3. **Then the options, window by window, oldest first.** A window is one or two
   trading days. For each stock and expiry code, a *unit*:
   - asks for ATM CE and ATM PE first;
   - asks for the twelve wing series only if either ATM call answered bars;
   - stores the unit's rows in one statement, so a unit is stored whole or not at all.

   So a stock with no options that day costs two requests, not fourteen. Two
   units run side by side (`Lanes`).
4. **Skipping.** A unit is skipped when, on every trading day of the window,
   its stock has bars for that expiry or Dhan answered that stock and code with
   none:
   - the bars are the recorder's own days, and anything a stopped run stored;
   - the empty answers are kept a day at a time in `dhan_empty_answers` (job
     `stock-backfill`, key `TCS:1` for TCS code 1). A stock with no options
     listed costs two requests a day, and on the first windows (December 2021)
     616 of 861 units were such stocks. Before 12 Dec 2026 a window cut short
     (market hours, the day's share, the morning archive, a restart) asked them
     all again.

   An empty answer counts once its day is over, because the range ends
   yesterday (`DhanStockBackfillPlan.DueUtc`); one given earlier is asked again.
5. **Compression.** After each window more than four days old, its
   `option_contract_bars` chunks are compressed at once. The compression policy
   would otherwise pack them at its next run, which can fall in market hours.
   The rows and bytes this measures give `bytesPerRowCompressed`.
6. **Cursor.** After each window, `dhan.stock-backfill.cursor` in
   `system_settings` records:
   - the last window done;
   - how far the candles have got;
   - the requests used that IST day.

   A restart or a deploy goes on from there, and inside the window it was on it
   asks only for the units neither stored nor answered empty (step 4).
7. **Windows after the cursor.** Each round pairs the trading days after the
   last window done, not the whole range. Until 13 Dec 2026 it paired the whole
   range and took the windows that start after the cursor. Once the backfill is
   current that drops a day: on Tuesday it asks Monday alone, and on Wednesday
   the range pairs Monday with Tuesday, a window that starts on a day already
   done, so Tuesday was never asked (two days a week). Kept current, it now
   asks each new trading day once; after nights it did not run, it pairs the
   days it missed.

### When it runs, and how much of the quota it takes

- **Not while the morning archive reads.** Every day from 05:45 to 07:30 IST
  nothing is written, so the Drive archive (06:00) and the database backup
  after it see each day as it stays. A window cut at 05:45 is finished after
  07:30, and its day is archived again the next morning.
- **Never in market hours.** On a trading day no request goes out from 08:30
  IST (or 45 minutes before the session opens, if earlier) until 16:00 IST (or
  15 minutes after the session closes, if later). Weekends and holidays run all
  day; a muhurat session is kept clear the same way. A unit in flight at 08:30
  finishes, and nothing new starts.
- **Only while Dhan's token lasts.** The automatic sign-in does not run at
  weekends (signing in then would also stop Monday's sign-in from moving back
  to 08:00). Friday's token ends about 08:00 on Saturday, so the backfill
  stops there and waits, asking again every 30 minutes, until Monday's
  sign-in. That leaves about six days of quota a week, not seven.
- **Behind the desk.** Every request goes through the process-wide
  `DhanRateGate` (one data request per 220 ms) in a background lane. A backfill
  call takes a free slot only when no other caller is waiting. So:
  - the evening's bar pull, the index option import and a console history read
    go first;
  - the backfill fills the gaps between them.
- **A daily share.** At most `RequestsPerDay` (60,000) of its own requests per
  IST day, and none once the whole process has used 85% of Dhan's 100,000. The
  desk's own day is about 20,000 requests.
- **Retries.** Throttling, 5xx and network failures are retried after 2, 5, 15,
  30 and 60 s. A unit that still fails is asked once more a minute after the
  window's other units, because Dhan's throttling (`DH-904`) can outlast those
  retries (one unit in the first 860, at 02:28 on 8 Dec 2026). If it fails again,
  it is listed under `errors` and the window stays open: the cursor does not
  pass it (`heldFrom` and `heldRounds` in the cursor), nothing is asked for 15
  minutes, and then the window's missing units are asked again. After three
  such rounds in a row the window is done without them, so one unit that always
  fails cannot stop the backfill. Until 13 Dec 2026 the window was done at once:
  on 12 Dec three units of 22 Jul 2022 (code 2) failed twice with `DH-904`, and
  the cursor passed that day without them. A refused token or a lapsed plan stops
  everything for 30 minutes.

### Size (estimated 7 Dec 2026, measured where it says so)

| | Requests | Rows | Space |
| --- | --- | --- | --- |
| Candles | 4,536 (216 stocks × 21 windows of 89 days); **measured**: done in under four hours on the night of 7 Dec 2026 (22:00 to between 01:06 and 01:54), about 3 s a request, across four API restarts | **measured**: 94.6 million | **measured**: about 21 GB (the disk's use went from 59 to 80 GB), about 225 bytes a row with the index |
| Options, code 1 | at most about 2.2 million (216 stocks × 742 windows × 14); 2 a unit where a stock had no options | at most about 1.4 billion (14 series × 375 bars a stock-day) | **measured**: 12.6 bytes a row compressed (1.9 million rows in 23.9 MB, the first windows of December 2021), so at most about 18 GB |
| Options, code 2 | about 2 a unit before late 2025 (empty), 14 after: about 0.6 million | far fewer: thin before late 2025 | a fraction of code 1 |

- **Time.** Estimated: roughly 2.9 million requests in all, about 48 days of
  quota at 60,000 a day, which is about eight weeks at six days a week.
  Measured on the first windows (December 2021): 2,174 requests a window, as
  616 of 861 units had no options listed. That gives about 1.6 million
  requests, 27 days of quota. Later years list more stocks, so the measured
  cost will rise toward the estimate. Raising
  `DHAN_STOCK_BACKFILL_REQUESTS_PER_DAY` to 75,000 shortens that to about six
  and a half weeks. `estimate.daysLeft` counts days of quota, not calendar days.
- **Disk.** The server had about 189 GB free on 7 Dec 2026. A window's chunk
  before compression is about 250 MB.
- **The real numbers.** `estimate.requestsPerWindow` is measured from the
  windows done, and `estimate.finishesAroundIst` follows from it.
- **Drive.** Each morning the 06:00 archive counts every day of
  `option_contract_bars` (`ARCHIVE_RECOUNT_TABLES`). It copies each day not on
  Drive yet, and each day that has gained rows since its copy: about 28
  backfilled days a night at the default share, roughly 20–30 MB of gzipped CSV
  each. Without that, the archive would look only at days after its newest
  copy, and the database backup, which leaves to the archive only the days
  whose rows still equal their copy, would carry every backfilled day each
  morning.
- **The database backup.** The candles stay in it: 94.6 million rows more,
  an estimated 2–3 GB more in each morning's dump (30 are kept on Drive).

### Endpoints (admin only)

| Call | What it does |
| --- | --- |
| `GET /api/Dhan/stock-backfill` | Status and what it is waiting for, the range, the cursor, candle and option progress (windows done of total, the window in hand and its units), rows inserted, units stored, empty and failed, requests today against the share, the measured bytes per compressed row, the days left and the expected finish, and the last 50 errors |
| `POST /api/Dhan/stock-backfill/pause` | Stops after the units in flight. Kept in `system_settings`, so it holds across restarts. |
| `POST /api/Dhan/stock-backfill/resume` | Goes on at the next check, within a minute, outside market hours |

On the desk: `cd /home/ubuntu/algorithmic-trading-engine && . scripts/lib/desk-common.sh && api_get /api/Dhan/stock-backfill`.

### Settings

| Setting | Default | |
| --- | --- | --- |
| `Dhan:StockBackfill:Enabled` | false | `DHAN_STOCK_BACKFILL_ENABLED` in `.env`. Read every minute. |
| `Dhan:StockBackfill:RequestsPerDay` | 60,000 | `DHAN_STOCK_BACKFILL_REQUESTS_PER_DAY` in `.env`. The backfill's own requests per IST day. |
| `Dhan:StockBackfill:ExpiryCodes` | `1,2` | 1 the nearest monthly expiry, 2 the next. Changing it starts the options over from the first window; stored units are skipped. |
| `Dhan:StockBackfill:StrikesEachSide` | 3 | Dhan serves no more for stocks. |
| `Dhan:StockBackfill:Candles` | true | The stocks' own minutes, before the options. |
| `Dhan:StockBackfill:Years` | 5 | Dhan keeps five. |
| `Dhan:StockBackfill:QuietFromIst`, `QuietUntilIst` | 08:30, 16:00 | No requests between them on a trading day. |
| `Dhan:StockBackfill:ArchiveQuietFromIst`, `ArchiveQuietUntilIst` | 05:45, 07:30 | No requests between them on any day: the Drive archive and the database backup. |
| `Dhan:StockBackfill:Lanes` | 2 | Units side by side; each request still waits its turn at the gate. |

### What the API log says

- `Dhan stock backfill planned: 2xx F&O stocks (n without a Dhan id), 2021-12-08..2026-12-06, 1,241 trading days, 7xx option windows.` once a day.
- `Dhan stock backfill: candles of 2xx stocks stored through ...` when the candles are done.
- `Dhan stock backfill TCS code 1 2021-12-09..2021-12-09: ...` for a unit that failed.

### Turning it on (server)

Set `DHAN_STOCK_BACKFILL_ENABLED=true` in the server's `.env`. The settings
generator writes it into `Dhan:StockBackfill`, and the API reads it at its next
check. To check the first windows, query `option_contract_bars` for a known day:
TCS on 9 Dec 2021, code 1, should show the December contract's ATM call with
about 375 bars, its strike near the spot of about 3,610.

## Limits Dhan enforces

| Kind | Limit | How the connector keeps to it |
| --- | --- | --- |
| Data APIs (history) | 5 requests/s, 100,000/day | paced to one call per 220 ms; the stock backfill takes a slot only when no other caller waits, and at most its daily share ([Five-year stock backfill](#five-year-stock-backfill)) |
| Market quote | 1 request/s, 1,000 instruments per call | paced to one per 1.1 s |
| Option chain | documented: one request per 3 s per underlying and expiry, ten unique scrips in any 8 s; measured: about ten chain calls a minute per account ([F&O stock option chains](#how-it-shares-dhans-chain-limit)) | paced to one per 3.1 s; at most `ChainCallsPerRound` (10) a round, front-loaded; stock chains only in what the index chains leave, and only while the last `ChainWindowSeconds` (60) leave room |
| Live feed | 5 connections, 5,000 instruments each, 100 per subscribe message; a sixth socket disconnects the oldest with 805 | enforced in the Python adapter; the closing-auction recorder adds one socket for 14 minutes, the trades recorder one all session (at most 10 connects a process); neither reconnects after 805 |
| 200-level depth | 1 instrument per connection, inside the same 5 | the depth recorder holds one socket all session, at most 10 connects a process and 60 a day, none after 805 |
| Orders (not built) | 10/s, static IP required | — |

Pacing is process-wide, because Dhan's limits are per account.

## Errors

The connector reads both of Dhan's error shapes and says which kind of problem it
is.

| Kind | Codes | What the operator must do |
| --- | --- | --- |
| Token or client id | `DH-901`; 807 expired, 808 authentication failed, 809 invalid token, 810 invalid client id | Generate a new token. |
| No data plan | `DH-902`, 806 | Subscribe to the Data APIs; a new token will not help. |
| Too many requests | HTTP 429, 805 on the data APIs, `DH-904`, `RL001` | Nothing: a chain round records it as `rate-limited` and the stock chains pause; the bar pull and the expired-options importer wait and retry. |
| Refused request or symbol | anything else | For history, the caller skips that one symbol and carries on. |

## Next steps

1. **Verify the first NSE session** (2026-09-15):
   - index packets in Quote mode;
   - the tick rate and database growth at about 200 contracts;
   - subscribing new strikes in place as the universe rolls.
2. **Measure the chain window** outside market hours: after ten chains, the
   first second at which an eleventh is answered. A window shorter than a minute
   would let `ChainWindowSeconds` come down and the stocks get more than one call
   a minute, but only with the calls spread across the minute, not front-loaded.
3. **More than one expiry per recorded chain.** The chain read assumes one
   expiry per capture today.
4. **Shadow comparison** against FYERS.

## Code map

| File | Role |
| --- | --- |
| `Providers/Dhan/DhanProvider.cs` | Descriptor: capabilities, limits, credential labels |
| `Providers/Dhan/DhanRegistration.cs` | Registers everything below |
| `Providers/Dhan/DhanApiClient.cs` | Headers, token choice (sign-in, then configuration), pacing (`DhanRateGate`), error reading |
| `Providers/Dhan/DhanLogin.cs` | The daily sign-in: consent, login URL, callback exchange, the PIN + TOTP call, account pin |
| `Providers/Dhan/DhanAutoSignIn.cs` | The automatic sign-in: when (`DhanAutoSignInPolicy`), how often (`DhanAutoSignInState`), the day's saved count of codes (`DhanAutoSignInCodes`), the Telegram message, the hosted worker |
| `Providers/Dhan/DhanHistory.cs` | History request and response rules |
| `Providers/Dhan/DhanMarketDataProvider.cs` | `IMarketDataProvider` for history |
| `Providers/Dhan/DhanOptionChain.cs`, `DhanOptionChainClient.cs` | Chain model and client |
| `Providers/Dhan/DhanChainPoller.cs` | Chain recorder: rows mapping, the strikes around the money, per-underlying rounds, a stock's chain, the hosted loop (index chains, later expiries, then stocks), its state and the saved on/off switch |
| `Providers/Dhan/DhanStockChains.cs` | F&O stock chains: the day's stocks (`DhanStockUniverseBuilder`), how many and which in a round and the pause after a refusal (`DhanStockChainSchedule`), the sweep's state, the round's stock part |
| `Providers/Dhan/DhanStockOptionBars.cs` | The after-close bar pull: request and answer rules (`DhanContractBars`), when it runs (`DhanStockBarSchedule`), the puller and the hosted worker; the `option_contract_bars` insert (`OptionContractBarWriter`); the answers with no bars in `dhan_empty_answers`, for the pull and the backfill (`DhanEmptyAnswerLog`) |
| `Providers/Dhan/DhanStockOptionHistory.cs` | The five-year backfill's rules: two-day windows, the monthly expiry, the request and the bar mapping, the series order (`DhanStockOptionHistory`); the windows after the cursor, the units, the resume rule and when an empty answer is final (`DhanStockBackfillPlan`); quiet hours and the daily share (`DhanStockBackfillClock`) |
| `Providers/Dhan/DhanStockBackfill.cs` | The backfill's cursor (with the window held open for units that keep failing), live state, database work (stocks, stored days, inserts, empty answers, compression) and the hosted worker |
| `tests/AlgoTrading.UnitTests/DhanStockBackfillTests.cs` | Windows, expiries, the request and its limits, the mapping, the empty-ATM rule, resume, the empty answers kept across a restart and the early one asked again, every trading day asked once when kept current (the shipped holiday calendar), the held window, quiet hours, the share, the gate's background lane |
| `Providers/Dhan/DhanApiClient.cs` (`DhanCallWindow`, `DhanRequestCounter`) | The chain calls of the last window, and the day's requests by class |
| `tests/AlgoTrading.UnitTests/DhanStockChainTests.cs` | The chain window under the documented and the measured rule, the day's request count, the stocks' share of a round and their order, the pause after a refusal, the strike window, a stock's chain end to end, whole rounds against a fake Dhan, the bar pull's request, answer, schedule, resume, empty answers kept across a restart and the early one asked again, retry and stops, the wiring and the `.env` switch |
| `Providers/Dhan/DhanRollingOptions.cs` | Expired options request and response rules: strike strings, windows, mapping, offsets, coverage runs |
| `Providers/Dhan/DhanOptionHistoryImporter.cs` | Trading days, stored days, one window fetched with retries, bulk insert, coverage query |
| `Providers/Dhan/DhanOptionHistoryJobs.cs` | Import request validation, the resume plan, job state, the background worker |
| `Providers/Dhan/DhanUniverse.cs` | What the live feed streams beyond the recording list |
| `Providers/Dhan/DhanInstruments.cs`, `DhanInstrumentMaster.cs`, `DhanInstrumentImporter.cs` | Symbol vocabulary, master parsing and matching, bulk import |
| `Providers/Dhan/DhanCas.cs` | Closing-auction recorder, API side: the window and the retry rule (`DhanCasSchedule`), the day's state, the universe, the store |
| `Providers/Dhan/DhanMarketAnalytics.cs` | News and movers: reading Dhan's answers, the recorders, which news the owner hears about, the Ira texts, the schedule |
| `Api/Services/DhanMarketAnalyticsServices.cs` | The hosted loops (news, movers, the indicator cross-check, the Company Info snapshot), and the Ira posts with their mark |
| `Providers/Dhan/DhanTechnical.cs` | Technical Data: the indicator catalog, reading Dhan's answer, symbols and intervals, the cache and its daily ceiling, the reader |
| `Providers/Dhan/DhanTechnicalCrossCheck.cs` | The cross-check: tolerances, the comparison and which candle Dhan's values are on, the desk's candles, the run, the schedule, the alert |
| `Providers/Dhan/DhanCompanyInfo.cs` | Company Info: reading Dhan's answer, the weekly recorder, the Saturday schedule |
| `Patterns/IndicatorMath.cs` | The strategies' indicator formulas in C#, `Sma` and `MacdHistogram` among them |
| `tests/AlgoTrading.UnitTests/DhanTechnicalTests.cs`, `DhanCompanyInfoTests.cs` | Dhan's live answers read, the cache and ceiling, the tolerances against what was seen live, the comparison's verdicts, the candle sources, a day end to end with its alert, both schedules |
| `tests/AlgoTrading.UnitTests/DhanMarketAnalyticsTests.cs` | Dhan's sample answers read, insert-only news, relevance, the watched stocks, the Ira texts, the overnight line, the movers snapshot end to end, the schedule |
| `Api/Services/DhanCasScheduler.cs` | Starts `python -m market_data.live.dhan_cas` in the window; the System message for a day not recorded |
| `market_data/live/dhan_cas.py`, `tests/test_dhan_cas.py` (Python engine) | The recorder: packet parser, subscriptions, the socket, the writer, exit codes |
| `tests/AlgoTrading.UnitTests/DhanCasTests.cs` | The window, holidays, the days before 7 Dec, retries, the command line, the universe, the store |
| `Providers/Dhan/DhanDepth200.cs` | 200-level depth recorder, API side: the day's plan and the expiry-day roll (`DhanDepth200Schedule`), the day's state, the contracts, the store and the range read, the book rebuild (`DhanDepth200Book`) |
| `Api/Services/DhanDepth200Scheduler.cs` | Starts `python -m market_data.live.dhan_depth` for each leg; the switch; the System message for a day that lost depth |
| `market_data/live/dhan_depth.py`, `tests/test_dhan_depth.py` (Python engine) | The depth recorder: packet parser, the books and their changes, the socket rules, the minute line, exit codes |
| `Providers/Dhan/DhanTrades.cs` | Trades recorder, API side: the plan (the depth plan from 15 minutes before the open, `DhanTradesSchedule`), its own day's state, the command line, the store with its validation, the day's counts (volume placed, merged packets) and the range read |
| `Api/Services/DhanTradesScheduler.cs` | Starts `python -m market_data.live.dhan_trades` for each leg; the switch; the System message for a day that lost trades |
| `market_data/live/dhan_trades.py`, `tests/test_dhan_trades.py` (Python engine) | The trades recorder: frames into packets with the live feed's decoders, the change filter and volume delta (`Tape`), the trade time's reading (`TradeClock`), the socket rules, the minute line, exit codes |
| `tests/AlgoTrading.UnitTests/DhanTradesTests.cs`, `tests/AlgoTrading.IntegrationTests/DhanTradesStoreTests.cs` | The plan from 09:00, the roll, holidays, retries, the command line, the switch and wiring, the recorder's JSON read as posted, the store's validation, counts and paging; on TimescaleDB, the hypertable and a compressed day |
| `market_data/live/dhan_recording.py` (Python engine) | What the closing-auction, depth and trades recorders share: the batch writer, the token, the one-process lock |
| `tests/AlgoTrading.UnitTests/DhanDepth200Tests.cs`, `tests/AlgoTrading.IntegrationTests/DhanDepth200StoreTests.cs` | The plan, the roll, holidays, retries, the command line, the contracts, the store, the rebuild; on TimescaleDB, the hypertable and a compressed day |
| `Api/Controllers/DhanController.cs` | The endpoints above, and `GET`/`POST /api/Dhan/auto-sign-in` |
| `tests/AlgoTrading.UnitTests/DhanConnectorTests.cs` | Rules pinned against real answers and master rows |
| `tests/AlgoTrading.UnitTests/DhanLoginTests.cs` | Sign-in, account pin, 24-hour expiry, and the FYERS session guard |
| `tests/AlgoTrading.UnitTests/DhanAutoSignInTests.cs` | The PIN + TOTP call, refusals that never repeat the PIN, when to sign in, the day's tries, the stop across a restart, the pause and the limit of codes across a restart, one code per TOTP step, the morning job's call, expired pasted tokens |
| `tests/AlgoTrading.UnitTests/DhanOptionHistoryTests.cs` | Expired options mapping against real answers, windows, the resume plan, request validation, retry rules |
| `tests/AlgoTrading.UnitTests/DhanChainPollerTests.cs` | Chain rows, expiry choice, closed markets, rejected tokens, the on/off switch across restarts and its warning, at-the-money selection |
| `market_data/live/vendors/dhan.py`, `tests/test_dhan_feed.py` (Python engine) | Live feed adapter: binary packets, subscribe batching, credentials from the API, one update a second per contract, the universe; the store-only socket thread and the `dhan-emit` thread |
| `core/live/feed_runner.py`, `market_data/live/run_feed.py` (Python engine) | Batched stream writes, the frame-silence and FALLING BEHIND watchdogs, the stats line; the GIL switch interval, the bounded stream client, the startup-heap freeze |
| `messaging/redis_subscriber.py`, `core/process_priority.py` (Python engine) | The runners' spot-only, batched read, and their lower CPU priority |
| `tools/feed_loadtest/` (Python engine) | The read path's load test against a local fake Dhan: baseline against fix, pass criteria per trial |
| `scripts/market-open.sh` | The morning: Dhan status, import, feed and recorder; FYERS as the fallback |
| `Api/Services/FeedFailoverService.cs` (+ `FeedFailoverPorts.cs`, `FeedFailoverAdapters.cs`) | The same fallback during the session: tick ages from `market:ticks`, the FYERS profile check, the once-a-day switch; dry run by default (`FeedFailover:DryRun`) |
| `tests/AlgoTrading.UnitTests/FeedFailoverServiceTests.cs` | The failover under a fake clock, stream and feeds: fresh, grace, one stale check, dry run, the switch, the FYERS sign-in reminder, one switch a day across a restart, closed session, before 09:20, per-exchange silence, recovery |

### Request pacing

The process-wide `DhanRateGate` uses monotonic time. It holds each rate class's slot through
HTTP response completion, then waits its configured spacing before the next exchange. This
conservatively includes response time as well as the gap; a delayed send, wall-clock correction,
failed request or concurrent recorder cannot consume a slot early. Data, quote and option-chain
classes have independent gates. This budget is per API process; separate hosts sharing one Dhan
account still need coordinated operation.

A caller can ask for a slot in the background (`DhanApiClient.PostInBackgroundAsync`, used only
by the [five-year stock backfill](#five-year-stock-backfill)). A background call that gets the
slot while any ordinary caller of the same class is waiting gives it back and tries again 50 ms
later, so the desk's own calls wait at most for one exchange already in flight.
