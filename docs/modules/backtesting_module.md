# Backtesting Module — Architecture & Documentation

## Overview
The Backtesting Module replays any strategy from the Strategies catalog over stored history, bar by bar, through the same `BaseStrategy.on_bar` contract the live runner uses. It is deliberately **coverage-first**: the operator is shown which underlyings, resolutions and date ranges actually have candles before choosing anything, can top the store up from FYERS, and then runs the strategy with the same knobs as a live run — lots, rupee stop-loss, rupee target — plus an end-of-day square-off.

Results are **position-based**, exactly like the Live Runner: one row per contract with lots, lot size, quantity, entry, exit, P&L and the reason the leg was closed. A trade the engine could not price (no premium history for that contract) is never dropped silently; it is listed under data notes.

A backtest is persisted as a `SimulationRun` with mode `OfflineReplay`, and its signals, orders, positions and equity snapshots land in the same Simulator tables as paper trading — with **historical** timestamps — so a run survives restarts and can be re-opened at any time.

## Architecture Stack
1. **Python engine (`src/AlgoTrading.PythonEngine`)**
   - `backtest/engine.py` — the replay loop: loads driver bars, builds `StrategyInput` per bar (spot, ATM strike, the contracts the strategy declares in `get_contract_requirements` as of that date, cumulative bars per required resolution), calls `on_bar`, prices legs, updates the ledger, enforces EOD / SL / target, streams results to the API.
   - `backtest/feed.py` — `HistoricalFeed`: index candles from `GET /api/MarketData/history/local`; option candles per contract with an on-demand FYERS sync (`POST /api/MarketData/history/sync`) when the store is empty and the broker is linked; a contract with no history is marked once and never retried.
   - `backtest/contracts.py` — expiry as of a bar date, strike step from the option chain, ATM rounding, exact contract lookup, logical-symbol resolution (`BANKNIFTY_PE_50300`).
   - `backtest/ledger.py` — `PaperLedger`: positions keyed by group + contract, lots × lot size P&L, averaging, reduce-only closes, marks, charges, square-off.
   - `backtest/run_spec.py`, `backtest/timeutil.py` — run-row parsing and IST/UTC helpers. `core/resolutions.py` — the single resolution-code mapper (`"5m"` ↔ `"5"`).
   - `tools/backtest_runner.py` — the process the API spawns (`--run-id`). `tools/run_backtest.py` — a terminal wrapper that creates a run through the API and prints a text ledger (replaces the old hard-coded Ghost script).
   - `tests/` — `unittest` suite for the ledger, EOD/SL/target rules, resolution mapping, contract resolution and an engine smoke test with a fake API.
2. **.NET API (`src/AlgoTrading.Api`)**
   - `Controllers/BacktestController.cs` — coverage, backfill, start, stop, delete, run list, run view, logs.
   - `Services/BacktestProcessRegistry.cs`, `BacktestRunControl.cs` — process registry keyed by run id (drained logs, live progress, exit monitor) and the stop/exit pipeline.
   - `Services/BacktestDataService.cs` — coverage per resolution (bars, IST sessions, source) and chunked FYERS backfill.
   - `Services/BacktestRunViewBuilder.cs`, `PositionViewBuilder.cs` — the results view; `PositionViewBuilder` is shared with the Live Runner so both modules render contracts identically.
   - `Controllers/SimulatorController.cs` — runner-facing endpoints: bulk equity snapshots, marks, progress, complete.
3. **Infrastructure (`src/AlgoTrading.Infrastructure`)**
   - `Services/ResolutionCodes.cs` — one normaliser for candle resolution codes (`"5"`, `"1"`, `"15"`, `"D"`); fixes the old `"1m"` → `"1M"` mismatch.
   - `Services/PaperTradingService.cs` — for `OfflineReplay` runs: order/position timestamps come from the signal, the wall-clock risk gate is skipped, and no mark-to-market from live quotes ever happens.
4. **React web (`web/src/pages/backtesting`)**
   - `BacktestOverviewPage.tsx` — data on hand (index × resolution), backfill dialog, recent backtests.
   - `NewBacktestPage.tsx` + `BacktestDialog.tsx` — strategy cards → dialog (underlying, resolution with coverage, bounded date range, lots, SL, target, EOD time, advanced).
   - `BacktestRunsPage.tsx` — history with filters, stop, delete.
   - `BacktestRunPage.tsx` + `charts.tsx` — progress while running, metric tiles, equity curve, daily P&L, positions, activity, data notes, runner output.

---

## Key Workflows

### 1. Choosing what to backtest
`GET /api/Backtest/coverage?underlying=BANKNIFTY&strategyId=…&resolution=5` reports, per resolution, how many bars and IST sessions exist, the first/last date, the source (backfill or live) and whether FYERS can fill it. The dialog builds its resolution control and date bounds from this response; it refuses to start when the chosen range has no sessions. `POST /api/Backtest/backfill` pulls index candles from FYERS in 30-day chunks, skipping chunks already covered.

### 2. Running
`POST /api/Backtest/runs` validates the request, creates the run (IST dates → UTC bounds, `parametersJson` = strategy defaults ⊕ overrides ⊕ `{lots, stop_loss, target, underlying, resolution, eod_square_off_ist, charges_per_lot}`) and spawns `tools/backtest_runner.py`. The runner:
1. Logs a `[CONFIG]` line and warms the strategy up on index candles before the range (same as live).
2. For each driver bar inside 09:15–15:30 IST (also from 7 Dec 2026, when options trade to 15:45: the driver is the index, whose candles end at 15:30, so a backtest ends its day by then; see [the 7 Dec rule](desk_timetable.md#the-1545-derivatives-close-from-7-december-2026)): resolves the expiry, the ATM strike and the contracts the strategy declares as of that date, calls `on_bar`, converts a bare BUY/SELL signal into a one-leg option buy (the ATM call for a BUY, the ATM put for a SELL, or the strike and side the run's `contract` rule picks), prices legs at the option candle close of that bar (last known close the same day as fallback), applies the ledger (with slippage only when the run sets `costs`, see 3b), and posts the signal with its historical timestamp.
3. After each bar: marks open positions and applies the run's risk rules exactly as the live guard does — per-leg (premium points / % of entry, closes that leg), per-group (₹, closes that group), then overall (₹, ends the backtest) — appends an equity point, and posts progress every two seconds. On intraday candles a leg's fixed stop-loss and target are judged first, before the strategy sees the bar, on the option candle's own low and high: a level reached inside the candle fills at that level, a candle that opens beyond it fills at its open, and a candle that reaches both counts as the stop-loss. The candle a leg was entered on never counts. Judged at the close instead, a 20-point target on 5-minute candles was sold about 28 points up on average. A leg without a candle at that minute, trailing stops, and daily candles are still judged at the close.
4. Squares off at the EOD time and at the end of the range, then posts the equity curve and a summary (`BACKTEST_SUMMARY` signal: bars, sessions, trades, skipped entries, EOD square-offs, stop reason, data notes).

The runner reports its pid with its progress, stored in `system_settings`. On startup the API reads each backtest left Pending or Running the way it reads a live run: a runner still alive and verified as that run's is adopted (its Stop works again), a run whose runner is gone is squared off at its last mark and marked Failed ("API restarted while the backtest was running"), and one whose pid is alive but whose command line cannot be read is probed again after 2, 4 and 8 s and, if still unverified, left exactly as it is with its pid kept. If that pid is the runner, the replay ends and closes the run through `/complete`; if not, the next start probes it again, and **Stop** closes it meanwhile.

### 3. Reading results
`GET /api/Backtest/runs/{id}` returns everything the results page needs: header, progress, P&L (realized, unrealized, charges, return %), metrics (win rate, profit factor, average and largest win/loss, expectancy, max drawdown in ₹ and %, profitable days), daily P&L by IST day, positions with exit price and exit reason, activity, data notes and the equity curve. `GET /api/Backtest/runs` lists all backtests with net P&L, trades and win rate.

The compare page (`/research/backtests/compare?ids=…`) puts two to four runs side by side, with each one's leg target, its green days and its longest losing run. The form can start such a set itself: **Compare leg targets** takes up to four targets in points (0 is a run without one), starts one run for each and opens them there. The server replays `MaxConcurrentBacktests` (3) at a time; a run past that waits in the page, which has to stay open until the last one has started.

### 3b. The run's own rules
Besides the strategy's logic, a run carries rules of its own, set in the console and stored in
`parametersJson`. They apply to every strategy, which is what makes two runs comparable, and they
are enforced in the **backtest only** (the live runner applies `filters`, not the rest, yet).

| Block | What it does | Where |
|---|---|---|
| `filters` | When it may trade (windows, weekdays, expiry days), what the market must look like (gap, INDIA VIX, ATR, volume) and which trends it may not fight (VWAP, EMA, EMA order, Supertrend, ADX, move from the open, opening range, recent bars, a vote of them), plus RSI levels/crosses and candle shape | `strategies/signal_filters.py`, shared with the live runner |
| `limits` | Trades a day, per window and open at once; a cooldown after a loss; no repeat of a direction that lost; the day ends after N losses, after N leg targets booked, or at −₹X realised | `backtest/rules.py` |
| `exits` | Exit N minutes after entry; the stop moves to entry after a set gain and then steps up with the profit; exit when the index closes against EMA/VWAP/Supertrend | `backtest/rules.py` |
| `contract` | For a bare BUY/SELL signal: how many strikes in or out of the money, and whether to flip the side | `backtest/rules.py` |
| `costs` | Off unless the run sets it: setting any of its fields turns it on, with the defaults for the rest. On, every fill pays slippage a side, `slippage_percent` of the premium (0.5% by default) and at least ₹0.05 (`min_slippage`); 0.5% is about four times the half-spread measured at the money from the desk's own bid and ask (0.12% NIFTY, 0.15% BANKNIFTY, 0.12% SENSEX, 34 sessions to 30 Oct 2026), the rest standing for latency and a fast market, so a buy fills above the bar's price and a sell below it; and brokerage, STT, exchange, SEBI, stamp duty and GST on its turnover. The flat charge per lot is then ignored. Off, fills pay no slippage (see Data honesty). MCX fills take MCX's own rates: CTT 0.05% (options) or 0.01% (futures) on the sell side, MCX's 0.0418% or 0.0021%, stamp 0.003% or 0.002% on the buy side. NSE and BSE futures and shares take theirs too (table in the strategies module, section 11), shares always as intraday; a run's own STT, exchange or stamp figure applies only to options, as on MCX | `core/charges.py` (`CostModel`), applied in `backtest/ledger.py`; shared with the research harness and, rate for rate, with the live run history (`ChargeSchedule` in `OptionCharges.cs`) |

**The capital is a limit too, for every strategy.** An entry is taken only when the run's free money covers it, all
its legs or none (`backtest/engine.py`, `backtest/ledger.py`). Free money is the starting capital, plus or minus the
closed trades, less charges and what the open positions tie up, as the portfolio's available capital is counted. A
bought option ties up its premium; a sold one the platform's flat margin per lot (NIFTY ₹1,20,000, BANKNIFTY
₹1,50,000), a round figure with no relief for a hedge; a share its full price. A refused entry is a skipped entry
("not enough capital for 5 lots: ₹39,098 needed, ₹30,000 free"), counted as `capitalRefusals`. Runs before
30 Dec 2026 did not check this: run 1294 bought 5 lots for ₹39,098 on ₹30,000.

**Lots by capital** (`lots_by_capital`, on in the console's form, off for a caller that does not send it): an entry the
money cannot pay for in full is taken with as many lots as it can, and `lots` is the most. The lots grow and shrink
with the account, every leg is cut in the same proportion, and an entry is refused only when not even the smallest size
fits. These entries are counted as `capitalSized`. Each one puts nearly all the money into one trade. A strategy that
closes part of a position by its own count (the Fulcrum quantity adjustments) can close more of a cut one than it means
to.

Every blocked entry and every rule-driven exit is counted in the run summary (`limitBlocks`,
`runExits`, `limitDayCloses`) and explained in its data notes, so "it traded less" is never mistaken
for "it traded better". The console edits all of this on `/research/backtests/new`
(`web/src/lib/backtestRules.ts` holds the catalogue).

### 3c. Stocks, and strategies written in the console
- **An equity run** trades the instrument itself. A strategy declares
  `instrument_kind = "equity"`; the API then asks for no option chain, freezes the lot at **one
  share** (so `lots` is the share count) and the runner skips expiries, strikes and contracts
  altogether. A bare BUY buys the stock, a SELL short-sells it, and the run's own rules, risk rules
  and square-off work exactly as they do on options.
- **Which stocks can be replayed** is what has candles: `GET /api/Backtest/equities` lists every
  `NSE:…-EQ` symbol in the candles table with its range, and the console's picker shows only those.
  Load them with `tools/equities_candles_import.py` from the 5-minute stock files (data set D2); it
  writes 5-minute bars and a daily roll-up.
- **SignalBuilder** (`strategies/builder/`) is a strategy the operator writes on the New backtest
  page: two lists of conditions (`close>vwap`, `ema:9>ema:21`, `rsi_cross_up:60`, `body>=0.5`,
  `supertrend:bullish`, `break_high:15`, …), one for a long setup and one for a short. It emits the
  matching BUY/SELL and nothing else, so the run's rules decide everything after the entry. A live or
  recap start is refused: those rules exist only in the backtest engine. A misspelt condition fails the
  run when it starts. Its spec is `docs/strategies/SignalBuilder.md`; the grammar is
  `strategies/builder/conditions.py`.

### 4. Data honesty
- **Option premiums, recent contracts:** from FYERS history per contract. FYERS serves history only for contracts that still exist.
- **Option premiums, expired index contracts (NIFTY from Aug 2020, BANKNIFTY from Aug 2021, SENSEX from May 2023):** from `option_history_bars`, Dhan's expired-options history, which stores the nearest expiry at each strike offset from ATM, 1-minute bars.
  - The expiry each bar belongs to comes from `SeedData/index_option_expiries.json`. The file is built from the NSE and BSE derivative bhavcopies by `tools/option_expiry_calendar.py`, so holiday moves and weekday changes are what the exchanges recorded.
  - The backtest asks for these with `includeHistory=true` on `GET /api/Instruments/derivatives/expiries` and `/contract`. An expired contract is built in the master's symbol grammar (`NSE:NIFTY2131015100CE`, monthly `NSE:NIFTY21MAR15100CE`), and `GET /api/MarketData/history/local` serves its bars rolled up to the run's resolution. Stored broker candles win where both exist.
  - Only strikes near ATM exist: ATM−5…ATM+5 as imported, and Dhan offers at most ±10. A strategy whose legs sit further out (far OTM hedge wings, e.g. Fulcrum2Straddle20 and the FulcrumMulti variants) cannot open on these years, and every such entry is skipped and listed. A held contract the market moves away from keeps its last price of that day.
  - Anything else with no price is skipped and listed — the results say how many.
- **Option chain, past sessions:** `GET /api/OptionChain/view?asOfUtc=…` answers from the platform's own
  minute captures when it has them, and otherwise rebuilds the chain from `option_history_bars`:
  each stored strike with its premium, open interest, IV, the build-up since that session's open and a
  Black-Scholes delta from the stored IV (`OptionMath`). That is what lets a chain-reading strategy
  (ChainFlowBuy) replay years the poller never saw; it asks for the chain **as of the candle it is
  judging**, and a chain from another minute is refused by its own age check. The rebuilt chain reads
  only bars finished by that moment and reports the bar's end as its time: a bar starting at the asked
  moment holds a close and an OI from up to 60 seconds later.
- Index candles for those years come from Dhan's index history (`tools/index_history_import.py`, SourceKey `dhan`); FYERS candles win where both exist.
- Lot sizes are the current master values; historical lot-size changes are not modelled (noted in the run's data notes).
- Fills are at the option candle's close on the signal bar, except a leg's fixed stop-loss and target, which fill at their own price (see Running, step 3). Slippage is applied only when the run sets the `costs` block (3b): a buy then fills `slippage_percent` (0.5% by default, at least ₹0.05) above that close and a sell below it, with the statutory charges on the turnover. A run without it, which is the default, fills at the close itself with no slippage, and its only cost is the dialog's flat charge per lot, per fill (₹0 unless set).

---

## Endpoints
| Method | Route | Purpose |
|---|---|---|
| GET | `/api/Backtest/coverage` | bars/sessions per resolution, required resolutions, option candle inventory, broker state |
| GET | `/api/Backtest/equities` | stocks with stored candles, for an equity strategy's picker (cached) |
| POST | `/api/Backtest/backfill` | FYERS index backfill in chunks (admin) |
| POST | `/api/Backtest/runs` | validate, create the OfflineReplay run, spawn the runner (admin) |
| POST | `/api/Backtest/runs/{id}/stop` | square off at last mark, stop the process (admin) |
| DELETE | `/api/Backtest/runs/{id}` | remove a finished run and its rows (admin) |
| GET | `/api/Backtest/runs` | history with net P&L, trades, win rate, progress |
| GET | `/api/Backtest/runs/{id}` | full results view |
| GET | `/api/Backtest/runs/{id}/logs` | runner output |
| POST | `/api/Simulator/runs/{id}/equity-snapshots`, `/marks`, `/progress`, `/complete` | runner → API |

## Running from the terminal
```
cd src/AlgoTrading.PythonEngine
../../.venv/bin/python tools/run_backtest.py --strategy GhostTangentCrossings --underlying BANKNIFTY \
  --resolution 5m --from 2026-08-19 --to 2026-09-03 --lots 1 --sl 5000 --target 8000
```
The wrapper creates the run through the API, follows its progress and prints the ledger.

## Known limits
- A strategy gets the contracts it declares (`get_contract_requirements`: ATM, OTM or ITM, a number of strikes or points from ATM, resolved on the underlying's strike grid as live), so strangles, butterflies and spreads open their OTM legs. A strike the instrument master or the stored premiums cannot supply is skipped and listed; on expired contracts that is anything beyond ATM±5 (see Data honesty).
- One backtest = one underlying and one driver resolution; multi-symbol portfolios are out of scope.
- The old C# `OfflineReplay` frame counter (`SimulationRunnerService`) is retained but `POST /api/Simulator/runs/{id}/start` now points callers at `/api/Backtest/runs`.


## Replay mark write boundary

`POST /api/Simulator/runs/{id}/marks` is restricted to the engine `Service` role
and administrators. A trader cannot submit marks for their own run or another
account's run. The shared service account remains trusted across runs because
one runner account executes jobs owned by different users.

`PaperTradingService.ApplyMarksAsync` checks the persisted run inside the run's
write lock before touching positions. Only `OfflineReplay` in `Pending` or
`Running` is accepted; `Pending` covers the interval between process launch and
the launcher's status save. `LivePaper` rejects caller marks even for an admin
or service account, including direct service calls. Its existing server quote
marking path remains in use.

Replay marks require an offset-bearing timestamp inside the configured
`FromUtc`–`ToUtc` range and cannot move an open position back to an earlier bar.
A batch contains at most 5000 unique, nonblank symbols with positive prices;
invalid batches write nothing. Only matching open positions belonging to the
requested run are updated. Retries at the same bar are accepted. These checks
bind writes to a trusted runner role and the replay's time range; they do not
independently recompute a trusted runner's submitted historical price.
