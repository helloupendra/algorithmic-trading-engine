# Option chain

One page, **Markets → Option chain**, with a tab per reading, and one table behind them.

* **Chain** (`/markets/chain`) — every strike of one expiry, priced, with the open
  interest written behind it.
* **OI history** (`/markets/chain/oi`) — how one strike moved through a session: the
  newest, or the recorded day and minute the Chain tab's **As of** names.
* **Levels** (`/markets/chain/levels`) — the OI walls, max pain, PCR, IV and the move
  the straddle prices, read off the same chain.
* **Straddle & IV** (`/markets/chain/straddle`) — the ATM straddle through a session
  with up to three other days laid over it by the time of day, the ATM IV through the
  day, and the ATM IV by day with the IV rank and percentile of the value now.
* **Volatility** (`/markets/chain/vol`) — the smile of one expiry at one minute on the
  platform's own IV (Black-76 on the parity forward), with the recorder's call and put
  IV beside it; the term structure across the day's expiries; the ATM IV and the
  25-delta skew through the session; the greeks by strike. Follows the **As of** clock.
* **OI heat-map** (`/markets/chain/heatmap`) — open interest or its change by strike
  and minute through a session, calls or puts, with the index's path and the day's
  straddle band over it and a scrubber that is the **As of** clock.
* **Alerts** (`/markets/chain/alerts`) — the day's chain alerts (straddle band break,
  ATM IV jump, OI surge at a strike, recorder stall) and their rules; an admin
  changes the rules there.

## Where open interest comes from

From a recorder that asks a vendor's option chain and writes every strike to
`option_chain_snapshots`, one row per strike per capture, with the vendor's key.

* **Dhan** (primary since 2026-09-15): the API's chain recorder, once a minute,
  nearest expiry, for NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX,
  CRUDEOIL and NATURALGAS. Each row carries OI, previous OI, volume, IV and all
  four greeks from Dhan. See [Dhan connector](../dhan/).
  Since 2026-10-30 it also records some **later expiries**, every 5 minutes
  (see below). With `DHAN_STOCK_CHAINS_ENABLED` it records the **F&O stocks**
  too, under the stock's name: the near month's ATM±10 strikes, in what each
  minute's index chains leave of Dhan's limit, so about one stock a minute and
  each stock about twice a session. See
  [F&O stock option chains](../dhan/#fo-stock-option-chains).
* **FYERS** (fallback): `market_data/live/option_chain_poller.py`. A FYERS tick
  carries no open interest, so the poller merges it in from a second endpoint.

An MCX chain is priced on the future its options are written on. Dhan's MCX chain
reports an underlying price that is not that future's (CRUDEOIL 9,577 against a
future at 9,971 on 2026-09-14), so the recorder stores the future's own quote.

**This has a consequence that cannot be worked around:** a session where the
poller was not running has no open interest at all, permanently. Not in the
chain, not in the OI curves, and not in any backtest of that day. A strike's
open interest at 10:15 is knowable only because something wrote it down at
10:15. Start the poller with the ingestor, every session.

## Which expiries are recorded

| Expiry | Underlyings | How often |
| --- | --- | --- |
| The nearest (on an expiry day, that day's) | all eight above | every minute |
| The one after the nearest | NIFTY, BANKNIFTY, SENSEX | every 5 minutes |
| The nearest monthly, when it is neither of those | NIFTY, SENSEX | every 5 minutes |

A monthly is the last expiry Dhan lists in its month, so a monthly moved earlier
by a holiday still counts (NIFTY's November 2026 monthly is on the 23rd).
BANKNIFTY lists only monthlies: its nearest is this month's and its later one is
next month's. On a monthly's own expiry day the nearest is that monthly, and only
the next weekly is added.

The later expiries never cost the nearest anything. Each round records every
nearest expiry first; the later ones that are due are asked for only in the time
left before the next round, through the same one-chain-every-three-seconds slot,
and only for an underlying whose nearest was recorded in that round. A capture is
not started with less than 10 seconds left, and one still waiting on Dhan when the
next round is due is cut short and tried again after its interval. A round of the
eight nearest takes about 25 seconds, so there is room for the five later ones
(NIFTY 2, BANKNIFTY 1, SENSEX 2), which fall due together every fifth round.
Five extra chains every five minutes against eight every minute is roughly an
eighth more rows: an estimated 60 to 80 MB a trading day at today's row sizes.

Settings (`Dhan:ChainPoller`, defaults in `DhanChainPollerSettings`, so no server
configuration is needed): `LaterExpiryUnderlyings` (`NIFTY,BANKNIFTY,SENSEX`;
empty turns later expiries off) and `LaterExpiryIntervalSeconds` (300, never
less than a round). `GET /api/Dhan/chain-poller` lists them, with each later
expiry's last attempt under `laterOutcomes`, apart from the nearest's `outcomes`.

## Which expiry a read gets

Every read takes an optional `expiry`. Without one, it gets **the nearest
expiry recorded on the day of the capture it reads**: the smallest expiry, not
before that day, with a capture that day. That is the per-minute series, the
only one there was before 30 Oct 2026, and the one ChainFlowBuy, the AI desk,
the market factors page and the chain tabs before an expiry is picked all read.
A later expiry is never
mixed in, even when it was captured a few seconds after the nearest and is
therefore the newest row:

* `GET /api/OptionChain` and `/view`: the nearest expiry's newest capture at or
  before `asOfUtc`.
* `/trend`: that expiry's captures of that session, so totals and PCR are one
  expiry's, never two added together.
* `/series` without an expiry: each day's points are that day's nearest, as
  before. A strike listed only in a later expiry has no point that day rather
  than another contract's.

To read another expiry, name it: `GET /api/OptionChain/view?underlying=NIFTY&expiry=2026-11-10`.
`GET /api/OptionChain/expiries/recorded?underlying=NIFTY&day=2026-10-30` says
which expiries a day has, how many captures each, their usual spacing
(`typicalIntervalSeconds`: about 60 for the nearest, 300 for a later one) and
which is the default. Without `day` it answers for the newest capture's day.

## The advanced chain screen

**Markets → Option chain** (`/markets/chain`, the Chain tab; OI history and Levels are the page's
other tabs, at `/markets/chain/oi` and `/markets/chain/levels`) is laid out like a trader's chain,
and every number on it says where it came from.

* **Header:** spot with its day change, the nearest future and its premium, India
  VIX, PCR and PCR of OI change, max pain and its distance from the spot, the ATM
  strike and ATM IV, support (heaviest put OI) and resistance (heaviest call OI),
  total call and put OI with their change, days to expiry and lot size. The strip
  lays itself out by its own width: one row on a desk screen (from about 1,350px),
  two rows below that (the prices over the chain's readings), four short rows on
  a phone, every row filled. A line too long for its cell ends in an ellipsis and
  shows in full on hover; on a phone it wraps instead.
* **Freshness line:** "live · updated 2 s ago · Dhan · 31/402 legs live", or
  "snapshot 10:41 IST (1 min old)", or "market closed". A capture more than 3
  minutes old during the session warns that the recorder may be behind. A stale
  number is never shown as live.
* **Table:** calls left, strike in the middle, puts right.
  * Each side: build-up, OI with a bar, OI change and %, volume with a bar, IV,
    LTP and %.
  * Toggles: greeks, bid/ask, premium per lot.
  * The in-the-money half of each side is shaded, and the ATM row is highlighted.
  * A spot row sits between the two strikes the price is between.
  * The page opens scrolled to ATM; strike window ±10, ±20 or all.
* **OI analysis:** OI by strike, change in OI by strike, and PCR through the
  session.
* **Expiry:** the expiries recorded on the session shown, the nearest first and
  chosen by default. A later expiry is marked with how often it is recorded
  ("every 5 min", or "one capture so far" before its second). Picking the
  nearest clears the choice, so the page follows the nearest into the next week.
* **As of:** a recorded day and a minute on it, shared with the OI history tab.
  The days offered are the ones the underlying's chain was recorded on
  (`/days/recorded`, newest first, the newest marked "today" or "latest"); the
  expiry picker then lists that day's expiries. A past day without a minute
  shows its last capture. Both travel in the URL, so
  `/markets/chain?u=NIFTY&d=2026-10-14&at=11:00` opens NIFTY's chain as it
  stood at 11:00 IST on 14 Oct; a minute is always written with its day, so
  the link means the same minute tomorrow. With neither, the page is live.
  Rewound to a minute that expiry has no capture by on that day, the page
  shows the last capture before it and says so.

**Live and per-minute.** A strike whose live quote is at most 2 minutes old and
newer than the capture shows the quote's LTP, bid/ask, volume and OI, with its OI
change and build-up recomputed against the capture's baselines (marked with a teal
dot). Those are the ATM ±5 strikes the Dhan feed streams. IV, greeks, every other
strike and the trend come from the per-minute capture. The page polls every 3 s
while the market is open and every 60 s otherwise.

## The table is a time series, not a cache

`option_chain_snapshots` is written eagerly rather than derived on read, and
that is what makes three separate things possible from one query shape:

| Screen | Query |
| --- | --- |
| The chain | the newest row per strike |
| The OI curves | a day of rows for one strike |
| Either, inside a backtest | the same, with the clock moved back |

Live and replay are the same endpoint: `GET /api/OptionChain` returns the newest
capture, and `?asOfUtc=` returns the one that was true then. There is no separate
historical path to drift out of step with the live one.

## What is derived, and how

`OptionChainAnalytics` holds the parts a trader acts on, apart from the data
access so they can be proved against a table of inputs rather than a database.

**Build-up** — the four readings of price direction against open-interest
direction: price up with OI up is new buyers (long build-up); price down with OI
up is new sellers (short build-up); price up with OI down is shorts buying back
(short covering); price down with OI down is longs leaving (long unwinding).
Both changes are measured from the session open. Measuring OI since 09:15 against
a price change since the previous poll would label strikes almost at random.

**PCR** — put open interest over call open interest. Null, never zero, when
there are no calls to divide by: a PCR of 0 reads as an extreme signal, and "no
calls are written here" is not a signal at all.

**Max pain** — the settlement at which option writers pay out least, computed
across every strike. Null on an empty chain rather than the lowest strike.

`AtmStraddle` does the same for the Straddle & IV tab, which `StraddleService`
reads one expiry a day: the nearest on or after the day with captures on it, the
contract the recorder writes every minute. Later expiries recorded beside it never
enter a straddle.

**The ATM straddle** — in each capture, the strike nearest the spot (the lower on
an exact tie, as the chain marks it). Each leg is read at the mid of its bid and
ask when both are quoted and not crossed, otherwise at its last trade, and the
answer says which. A leg missing at that strike leaves the minute without a
straddle rather than borrowing a strike further out.

**ATM IV** — the mean of the call's and put's IV at that strike (either alone when
the other is unpriced), in percent whichever recorder stored it. The history reads
it at the first priced capture five minutes after the open and the last five
minutes before the close (09:20 and 15:25 on NSE; the session's own hours on MCX).

**IV rank and percentile** — of the current value (today's newest capture, or the
newest session's close before the open) against the closes of the sessions before
it in the last year: rank is where it sits between their lowest and highest, the
value included; percentile is the share that closed below it. Both come with the
number of sessions used, and the page says "over N days only" until there are
about 250.

Nothing here scans the table: expiries come from a loose index scan (three seeks
each), a day is one range on `(Underlying, ExpiryDate, CapturedUtc)` with only
strikes within 3% of the spot, an IV reading is one capture, closed sessions are
kept in memory once read, and today is read from its newest capture onward.

## Our own IV and greeks: `option_chain_minutes`

Dhan's chain carries an IV and greeks per strike, and they cannot be read as one
surface: at a strike the call's IV and the put's disagree (on 7 Dec 2026 at 12:59,
NIFTY 25,800 for 8 Dec: 15.28% against 14.41%), and from 15:30 to 15:45 the values
freeze and then jump after the closing auction. So the API prices every capture
itself, once a minute, and keeps the result in `option_chain_minutes`.

**The model.** Black-76 on the forward, with no discounting (r = 0: over days to
expiry the rate moves a premium by less than its spread).

* **Forward** from put-call parity: the median of K + C − P over the six strikes
  nearest the spot where both sides have a mid (bid and ask quoted, not crossed).
  Too few mids: the same on last trades (`parity-ltp`). Neither: the spot
  (`spot`). A pair more than 5% from the spot is not used. The row says which
  (`ForwardBasis`) and how many strikes went into it. On 7 Dec at 12:59 the
  forward was 25,779.4 with the spot at 25,766.1.
* **Time** runs to the contract's last trade: 15:30 IST on expiry day for index
  options, the derivatives close (15:45 from 7 Dec 2026) for stock options, as
  calendar days over 365.
* **IV** by bisection on each leg's mid (else its last trade), to 0.0001. A price
  at or below the option's value with no time left has no IV, not a zero.
* **A strike's IV** is its out-of-the-money side's (the put below the forward,
  the call at or above), the side whose price is mostly time value; the other
  side when that one is unpriced. Both sides' greeks are priced on that one IV,
  so delta, gamma, vega and theta describe one surface. The vendor's IV stays in
  the row beside ours.
* **Greeks**: delta per side; gamma per point; vega per vol point; theta per
  calendar day, in rupees per unit.

On the 7 Dec 12:59 capture the call and put IVs at the four strikes around the
money agree to 0.04 points (16.87/16.86, 16.57/16.56, 16.38/16.39, 16.26/16.29),
where Dhan's differ by up to 0.9.

**The row.** One per underlying, expiry and minute (the first capture of the
minute; a row is never rewritten):

| Field | What |
| --- | --- |
| `SpotPrice`, `Forward`, `ForwardBasis`, `ForwardStrikes`, `YearsToExpiry` | the inputs |
| `AtmStrike` | the strike nearest the forward |
| `AtmIv`, `AtmCallIv`, `AtmPutIv`, `VendorAtmIv` | ATM IV, ours (mean of the two sides) and the vendor's |
| `StraddlePrice`, `StraddleBasis` | the ATM straddle at mids (`mid`, `ltp` or `mixed`) |
| `SpotAtmStrike`, `SpotStraddleLtp` | the strike nearest the spot and its straddle at last trades (the band's fallback when the capture's legs cannot be read) |
| `Skew25` | the 25-delta put's IV less the 25-delta call's |
| `TotalCallOi` … `PcrVolume`, `MaxPain`, `CallWall`, `PutWall` | the whole chain's totals; null on a history row |
| `Strikes` and the per-strike arrays | prices, IVs (ours and the vendor's), greeks, OI and OI change for every strike within 6% of the forward |

The per-strike values are arrays in strike order, so a minute is one row and a
session of the nearest expiry about 375. A TimescaleDB hypertable (7-day chunks,
compressed after 7 days, segmented by underlying and expiry), so a day's smile or
heat-map is one range read. MCX underlyings are left out: their options are priced
on a future the chain does not carry.

**How it fills.** `OptionChainMetricsService`, inside the API:

* Every 20 seconds, the captures written since the last pass (with three minutes
  of overlap for a late commit).
* Then, only outside NSE's derivatives session (from half an hour before the
  open to a quarter hour after the close), the backfill: every recorded day,
  newest first, 15 captures a batch with a pause after each, up to 12 seconds of
  each 20. A minute already written is skipped, so it resumes after a restart. A
  restart in the session looks back 30 minutes live (enough for the alerts) and
  leaves the rest of the morning to the evening.
* Once every recorded day is in, the date is kept in `system_settings`
  (`option_chain.minutes.backfill`) and later plans cover only the last 14 days.
  Delete the key to have every day checked again.
* **Gaps from the option history.** After a past day's captures, the minutes the
  recorder missed are filled from Dhan's 1-minute option history
  (`option_history_bars`: ATM±10, both sides, with OI and spot) for NIFTY,
  BANKNIFTY and SENSEX, from the first day the chain was recorded on, the days it
  missed entirely included. Such a row has `Source = history`: priced on last
  trades, the strikes around the money only, OI change measured from the
  session's first bar, and no whole-chain totals. The page labels it.

`GET /api/OptionChain/metrics/status` says where it is: rows written live and by
backfill, the day being filled, the days left. Settings:
`OptionChainMetrics:Enabled` (true; false for a second API on a database another
already fills) and `OptionChainMetrics:HistoryUnderlyings`
(`NIFTY,BANKNIFTY,SENSEX`).

The table is derived: it can be dropped and refilled from `option_chain_snapshots`
and the option history, so the Drive archive does not export it.

## The straddle band

The one chain reading that held in the research (7 Dec 2026, notebook): from the
09:30 straddle, the index's range for the rest of the day.

```
n = sessions after today up to and including the expiry (0 on expiry day)
E = (ATM call + ATM put at their last trades, 09:30) × √(0.96 ÷ (0.96 + n))
band = the index at 09:30 ± 1.62 × E
```

The index at 09:30 is its 09:29 one-minute bar's close (the capture's spot when
there is no bar). The capture is the last one between 09:25 and 09:30, and the
straddle is the call plus put at their last trades in it at the strike nearest
the index at 09:30, not the capture's own spot: on 7 Dec the capture said
25,741.95, which would have priced the 25,750 straddle. A minute filled from the
option history has no capture behind it and keeps the straddle it was stored
with. The band held the rest of the session
on 80.0% of development sessions and 80.1% of the unseen years. On expiry day the
narrower band breaks too often, and the page adds the wide band at 1.97 × E (1.85
on the development years). On 7 Dec: 25,721.30 at 09:30, the 25,700 straddle
239.85, one session to expiry: E = 167.9, band 25,449 to 25,993.

`GET /api/OptionChain/band` answers `pending` before 09:30, `unavailable` with
the reason when the chain was not recorded at 09:25 to 09:30, and otherwise the
band, the index's high and low since, and the first minute it broke the band
(the wide band on expiry day).

## What a recording is missing

`GET /api/OptionChain/gaps` reads a day's captures of the nearest expiry against
the session's minutes and names every stretch that is:

* **missing**: two minutes or more with no capture (a single late minute is
  counted, not listed);
* **thin**: captures with fewer than 80% of the day's usual number of strikes;
* **stalled**: the session is open and nothing has landed for three minutes.

with the minutes filled from the option history beside them. The page shows the
exact windows above every tab, and never shows a day it has not read as complete.
16 Nov to 4 Dec 2026 is the known hole: 18–25 Nov, 27 Nov, 1 Dec and 3–4 Dec have
no chain at all and 16, 17 and 30 Nov are partial; the history fills the
NIFTY, BANKNIFTY and SENSEX minutes around the money.

## Alerts

`ChainAlertService` scans every 30 seconds while an options market is open and
records each event once a day in `alert_events` (source `option-chain`, key
`chain:{underlying}:{day}:{event}`):

| Alert | Fires when | Event |
| --- | --- | --- |
| Straddle band | the index's one-minute high or low reaches the band (the wide band on expiry day) | once a day each way |
| ATM IV jump | our ATM IV moves by 1.0 vol point or more within 5 minutes, both readings from 09:30 on; not in the last hour of an expiry | once a day each way |
| OI surge | a strike's OI on one side moves by 25% of its own OI and by 4% of its side's OI across the money ±10 strikes within 15 minutes, from 09:30 on; a strike with no OI before is left out | once a day per strike, side and direction |
| Recorder stall | no capture of an index chain for 3 minutes while its market is open | once a day per underlying, to the system channel |

The thresholds were set on recorded days. ATM IV moved one point in five minutes
once in five index-days (NIFTY, 7 Dec 12:20); the OI rule fired at 6 NIFTY
strike-sides a day, 4 SENSEX and none on BANKNIFTY on 7 Dec (at 1% of the side
instead of 4% it was 18 to 27 a day on NIFTY).

The market alerts go to `OptionChainAlerts:TelegramChannel`, else the candle
patterns' channel, at most four messages in five minutes; an event first seen more
than five minutes after it happened (the API was down) is recorded, not sent. The
switches and thresholds are one JSON value in `system_settings`
(`option_chain.alerts`), shown on the Alerts tab and changed there by an admin;
`OptionChainAlerts:Enabled=false` turns the scanner off for a second API.

## On the page

* **In plain words**: the top of the Chain and Levels tabs says the day's chain
  in three to five sentences. They cover:
  * the spot, and the strikes with the most put and call open interest;
  * the move the ATM straddle prices to expiry;
  * the day's straddle band, and whether the index has left it;
  * our ATM IV against the session's first minute;
  * which side's open interest has grown more since the open.

  Each sentence links to the tab with the detail. Facts only: nothing says to
  trade. A missing number is "not recorded", and a reading still loading is
  left out. In replay it reads the minute on the clock.
* **What the recording is missing**: a line above every tab names the day's
  missing, thin or stalled minutes in IST, and which of them are shown from the
  option history. Nothing on a complete day, and nothing while it loads.
* **The straddle band on the price chart**: Markets → Chart draws the band on
  NIFTY, BANKNIFTY and SENSEX at intraday resolutions, from the 09:30 bar to the
  close. The band is dashed and the wide expiry-day band dotted. A caption gives
  the 09:30 level and E.

## Operating it

Start and stop from **Data → Feeds**, beside the ingestor's control. The
panel reports two things and they are not the same:

* **Process** — is it running.
* **Last chain stored** — is it working. A poller that started but cannot reach
  the broker is up, looks healthy, and is recording nothing. An expired daily
  token is the usual reason; it answers 401, and the log says so.

The poller backs off while the broker keeps refusing — the same line every five
seconds for an hour is a log nobody reads — and returns to the normal interval
as soon as anything comes back.

## API

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/api/OptionChain` | the strike ladder; `asOfUtc` for replay, `expiry` for another than the nearest |
| GET | `/api/OptionChain/view` | the ladder with live quotes laid over it and the header block; `asOfUtc` for replay, `expiry` as above |
| GET | `/api/OptionChain/trend` | spot, call and put OI and PCR at each capture of the session, one expiry (`expiry`, or the nearest) |
| GET | `/api/OptionChain/series` | one strike through the session, one expiry a day (`expiry`, or each day's nearest) |
| GET | `/api/OptionChain/expiries` | which expiries have ever been captured |
| GET | `/api/OptionChain/expiries/recorded` | the expiries recorded on one IST day (`day`, or the newest capture's), with captures, usual spacing and which is the default |
| GET | `/api/OptionChain/days/recorded` | the IST days the underlying's chain was recorded on, newest first: a loose walk of the (underlying, expiry, time) index, about one read per day, kept in memory and only its newest end read again every two minutes |
| GET | `/api/OptionChain/positions` | open legs of running runs on the underlying's contracts, the caller's own (an admin's: every account's); `mode` is `LivePaper` (default: strategy runs and manual books, marked at the newer of the live quote and the stored mark) or `OfflineReplay` (backtests, at their own last mark) — never both |
| POST | `/api/OptionChain/snapshots` | the poller's write path; the Service account and admins only |
| POST | `/api/OptionChain/poller/start` · `/stop` | admin only |
| GET | `/api/OptionChain/poller/status` · `/logs` | process state and output |
| GET | `/api/Straddle` | one session's ATM straddle and IV, a point per capture minute; `date` (IST), default today; market-data grant |
| GET | `/api/Straddle/iv-history` | the last year's ATM IV near each session's open and close, and the IV rank and percentile of the value now with the sessions used; market-data grant |
| GET | `/api/OptionChain/volatility` | one minute of `option_chain_minutes`: the smile of one expiry (our IV, the vendor's, greeks, OI by strike), the term structure across the day's expiries, and the day's minutes; `expiry`, `asOfUtc` for replay; market-data grant |
| GET | `/api/OptionChain/heatmap` | OI and OI change by strike and minute through one session of one expiry, with the spot and each minute's source; `day`, `expiry`, `margin` (strikes beyond the day's range, default 10); market-data grant |
| GET | `/api/OptionChain/band` | the day's straddle band (`day`, default today), the index's high and low since 09:30 and the first minute it broke the band; market-data grant |
| GET | `/api/OptionChain/gaps` | the day's missing, thin and stalled stretches of the nearest expiry's recording, and the minutes filled from the option history; market-data grant |
| GET | `/api/OptionChain/metrics/status` | the minute writer and its backfill: rows written, the day being filled, days left |
| GET | `/api/OptionChain/alerts` | the chain alerts' settings and the day's alerts (`day`, default today), with Telegram's state; market-data grant |
| PUT | `/api/OptionChain/alerts/settings` | replace the alerts' settings; admin only |

## Writer health

`GET /api/OptionChain/health` reports the selected writer, both writers' required/enabled states,
and capture freshness for each configured underlying and source. An enabled Dhan recorder selects
Dhan; otherwise FYERS is expected. Sign-in alone does not select the recorder. Both enabled is a
conflict because their captures interleave. System → Health displays this aggregate and each writer.
An unused backup is disabled, a closed market is idle, and an open market without recent selected-source
captures is stale. Dhan's threshold is two configured rounds plus 30 seconds (minimum 120 seconds);
FYERS's is 120 seconds. A fresh capture for one underlying cannot hide a stalled one elsewhere.
The legacy `poller/status`, start, stop and logs routes still describe/control only the Python FYERS
fallback; its last-capture timestamp is now restricted to FYERS within the last 15 minutes.
Health reads are bounded to at least 15 minutes (or twice the stale threshold when longer), so a
stopped source cannot scan months of another provider's Timescale chunks. A null timestamp means
no capture in that window, not that no historical capture exists. Disabled backups need no capture read.
