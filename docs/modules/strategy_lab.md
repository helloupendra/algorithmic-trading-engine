# Strategy Lab

The Strategy Lab lets the desk's owner write an option-buying strategy in his own words, see how the desk read
it, change any rule or indicator, and backtest it on years of NIFTY, BANKNIFTY and SENSEX minute data, with a
full report: every trade, the running total, a starting-capital account, month by month, year by year and costs.

It exists because rules like "the 09:20 candle is candle 1; candle 2 breaks only one side; buy at the open of
candle 3; nearest 100 strike; stop at candle 2's other end" could not be written in the console before: the
Strategies catalogue holds Python classes, and the SignalBuilder judges one bar at a time.

**Buy only.** Every trade buys a call or a put (the desk's rule for its owner: option buyer only).

## 1. The pieces

| Piece | Where | What it does |
|---|---|---|
| Spec | `backtest/lab/spec.py` | The strategy as JSON (section 2): validated, defaults filled, described back in plain words |
| Expressions | `backtest/lab/expr.py` | The small language the conditions are written in (section 3), parsed with `ast` against a whitelist; nothing is `eval`ed |
| Indicators | `backtest/lab/series.py` | Candle series and indicators, vectorised over the whole period so they warm up across days |
| Data | `backtest/lab/data.py` | Index 1-minute bars (`candles`) and option 1-minute bars (`option_history_bars`, ATM ±10), cached per month on disk (`LAB_CACHE_DIR`, default `~/.cache/openfno/lab`; about 2.5 MB a month, fetched again when the month's row count or newest bar changes) |
| Engine | `backtest/lab/engine.py` | Signals on candle closes, then every trade walked minute by minute |
| Report | `backtest/lab/report.py` | The result JSON (section 5) |
| Words → spec | `backtest/lab/parse.py` | The owner's text turned into a spec by the desk's LLM (`core/llm.py`), then validated; never trusted unchecked |
| Tools | `tools/lab_runner.py`, `tools/lab_tool.py` | The run process the API spawns, and a stdin/stdout helper: `lab_tool.py check` `{spec}`, `parse` `{text}`, `chart` `{spec, trade}`; one JSON object in, one out, exit 0 (non-zero: the reason on stderr) |
| API | `Controllers/LabController.cs` | Saved strategies, runs, progress, results, parse and check (section 4) |
| Web | `web/src/pages/lab/` | `/research/strategy-lab`: strategies and runs; the editor; the run report (`/research/lab` stays the Filter lab) |

## 2. The spec (version 1)

```json
{
  "version": 1,
  "name": "Spark three-candle",
  "underlying": "NIFTY",
  "timeframe": 5,
  "session": { "first_candle": "09:20", "last_entry": "15:10", "square_off": "15:15" },
  "day_filter": [],
  "setup": {
    "long":  ["c0.high > c1.high", "c0.low > c1.low"],
    "short": ["c0.low < c1.low", "c0.high < c1.high"]
  },
  "entry": { "when": "next_open" },
  "trade": { "long": "CE", "short": "PE", "strike": { "round_to": 100, "itm_steps": 0 }, "lots": 2 },
  "exit": {
    "target": { "premium_points": 20 },
    "stop": { "index_level": { "long": "c0.low", "short": "c0.high" } },
    "trail": null,
    "exit_when": null,
    "max_minutes": null
  },
  "limits": { "one_at_a_time": true, "max_trades_per_day": null, "max_losses_per_day": null,
              "day_loss": null, "day_profit": null },
  "capital": 30000,
  "costs": { "charges": true, "slippage_percent": 0 }
}
```

| Field | Meaning | Default |
|---|---|---|
| `underlying` | `NIFTY`, `BANKNIFTY` or `SENSEX`; signals come from the index itself | required |
| `timeframe` | Signal candle in minutes: 1, 2, 3, 5, 10, 15, 30 or 60, built from 1-minute bars from 09:15 | 5 |
| `session.first_candle` | The first candle the setup may look at (`09:15` = all). A candle before it is never `c0`, `c1`, … | `09:15` |
| `session.last_entry` | No new trade starts after this time | `15:10` |
| `session.square_off` | Anything open is sold at the option's close of the minute before (15:15 → the 15:14 close) | `15:15` |
| `day_filter` | Conditions (section 3) every setup must also meet; meant for day-level facts such as `prev_day.range <= 0.8 * adr(10)` | `[]` |
| `setup.long` / `setup.short` | Conditions, all of which must hold on a closed candle. A side with no conditions never trades. A candle where both sides hold is skipped | — |
| `entry.when` | `next_open`: at the open of the next candle (the option's 1-minute open, else its last close). `close`: at the setup candle's close. `break`: when the index trades beyond `entry.level` | `next_open` |
| `entry.level` | For `break`: `{ "long": expr, "short": expr }`, fixed when the setup candle closes | — |
| `entry.valid_for` | For `break`: candles the level stays live, or `"day"` (until `last_entry`) | 1 |
| `trade.long` / `trade.short` | The option bought: `CE` or `PE` | `CE` / `PE` |
| `trade.strike.round_to` | The index at entry rounded to this step (100 means never a 50 strike) | the index's own step (NIFTY 50, BANKNIFTY 100, SENSEX 100) |
| `trade.strike.itm_steps` | Steps into the money (negative: out of the money) | 0 |
| `trade.lots` | Lots per trade, × the index's lot size (NIFTY 65, BANKNIFTY 30, SENSEX 20) | 1 |
| `exit.target` | One of `premium_points`, `premium_percent`, `index_points`; or null | null |
| `exit.stop` | One of `premium_points`, `premium_percent`, `index_points`, `index_level` (`{long, short}` expressions fixed at the setup candle); or null for no stop | null |
| `exit.trail` | `index_points`, `index_expr` (a distance in index points, fixed at the setup candle: one expression, or `{long, short}`) or `premium_points`: a stop that follows the best price since entry and only tightens | null |
| `exit.exit_when` | `{ "long": [conditions], "short": [conditions] }` judged at each candle close; exits at that candle's close | null |
| `exit.max_minutes` | Exit after this many minutes in the trade | null |
| `limits.one_at_a_time` | One trade open at a time; a setup while a trade is open is skipped | true |
| `limits.max_trades_per_day`, `max_losses_per_day` | Trades a day; the day ends after this many losing trades | null |
| `limits.day_loss`, `day_profit` | The day ends once realised P&L reaches −₹X / +₹X | null |
| `capital` | Starting money for the account view | 30000 |
| `costs.charges` | Brokerage and statutory charges per trade (`core/charges.py`) | true |
| `costs.slippage_percent` | Of the premium, against each fill | 0 |

**Fills, written once and used everywhere.** Target: filled at exactly the target when the option's 1-minute high
reaches it. Premium stop: at exactly the stop, or at the minute's open when the option opens below it. Index stop
and trail: when the index's 1-minute low (long) or high (short) crosses the level, the option is sold at that
minute's close. Target and stop in the same minute: the stop. `break` entries: at the option's close in the minute
the index crosses the level.

**Settled while building (6 Dec 2026).**

- *One at a time*: a setup counts only if the desk was flat before the setup candle's last minute (a trade that
  exits inside that minute blocks it). This is the Spark studies' rule.
- *`break` entries*: both sides may be live from one setup candle; the first break is taken, and in a minute that
  breaks both, the side the index closed further beyond. Each setup fires once, and the levels waiting when a trade
  opens are dropped. `next_open` and `close` skip a candle where both sides hold.
- *Prices* are compared in 0.01 (quotes come in 0.05 ticks). The research files hold float32, where 129.9 is
  129.8999939 and would miss a 129.9 target; every source rounds on the way in.
- *Charges*: `core/charges.py`, with STT on the sold premium by the trade's date (0.05% before 1 Apr 2023, 0.0625%
  to 30 Sep 2024, 0.1% to 31 Mar 2026, 0.15% after). The Spark studies charged 0.1% throughout, so their charges
  for April to November 2026 are lower than the Lab's.
- *Skipped*, by reason: `strike not in data`, `no option price` (no open and no close in the 10 minutes before),
  `no option data that day`, `no index price`. Setups not taken under the rules (both sides, a trade open, a day
  limit) are counted in `notes`.
- `days_to_expiry` counts calendar days. `time` is the setup candle's close.
- **Checked against the Spark study of 6 Dec 2026**: the three-candle rule gives the same 4,120 trades (−₹1,08,752)
  in the year and the same 19,693 (−₹10,85,884) in 2020–25, trade for trade; the no-stop rule likewise (688 and
  3,312). The 10-point premium stop differs on 4 of 4,143 trades (5 of 17,606 in 2020–25), all exact touches the
  float32 files missed. On the desk's own database, August 2026 gives 272 trades, 271 identical to the study's.

## 3. Conditions

A condition is one expression that is true or false on a closed candle.

| Write | Means |
|---|---|
| `c0.close`, `c1.high`, `c2.low` | `c0` is the candle that just closed, `c1` the one before it, and so on. Fields: `open high low close body range mid upper_wick lower_wick green red` |
| `ema(20)`, `sma(50)`, `rsi(14)`, `atr(14)`, `adx(14)`, `plus_di(14)`, `minus_di(14)` | Indicators on the signal candles, at `c0`. Any indicator takes `ago=n` for `n` candles back: `ema(20, ago=1)` |
| `supertrend(10, 3)`, `supertrend_dir(10, 3)` | Supertrend line; direction +1 (up) / −1 (down) |
| `bb_upper(20, 2)`, `bb_mid(20, 2)`, `bb_lower(20, 2)` | Bollinger bands |
| `macd(12, 26, 9)`, `macd_signal(12, 26, 9)`, `macd_hist(12, 26, 9)` | MACD |
| `stoch_k(14, 3)`, `stoch_d(14, 3)` | Stochastic |
| `highest(10)`, `lowest(10)` | Highest high / lowest low of the last 10 candles up to `c0` |
| `day.open`, `day.high`, `day.low` | Today's open, and the high / low so far |
| `prev_day.open`, `.high`, `.low`, `.close`, `.range` | Yesterday |
| `adr(10)` | Average daily range (high − low) of the previous 10 days |
| `gap`, `gap_percent` | Today's open against yesterday's close |
| `orb(15).high`, `orb(15).low`, `orb(15).range` | The opening range of the first 15 minutes from 09:15 (not known before it ends) |
| `window("09:20", "09:30").high`, `.low`, `.range` | The range of a time window (not known before it ends) |
| `time` | The setup candle's close time as a number: 09:30 is `930` |
| `weekday` | 0 Monday … 4 Friday |
| `is_expiry`, `days_to_expiry` | The nearest weekly expiry |
| `cross_above(a, b)`, `cross_below(a, b)` | `a` crossed `b` on this candle |
| `and`, `or`, `not`, `+ - * /`, `abs()`, `min()`, `max()`, comparisons (also chained: `20 < rsi(14) < 80`) | |

An expression whose input is not known yet (an EMA before its period, `orb(15)` at 09:20) is false, never true by
default. A misspelt name is an error when the spec is checked, not a silent false.

## 4. API

All under `/api/Lab`, admin only (the same policy as `/api/Backtest`).

| Method | Path | Body / result |
|---|---|---|
| GET | `strategies` | `[{id, name, updatedUtc, lastRun}]` |
| POST | `strategies` | `{name, text, spec}` → `{id}` |
| GET / PUT / DELETE | `strategies/{id}` | `{id, name, text, spec, createdUtc, updatedUtc}` |
| POST | `parse` | `{text}` → `{spec, words, assumptions[], errors[]}` (`lab_tool.py parse`, 120 s) |
| POST | `check` | `{spec}` → `{ok, spec (defaults filled), words, errors[]}` (`lab_tool.py check`, 15 s) |
| GET | `coverage?underlying=NIFTY` | `{underlying, indexFrom, indexTo, optionsFrom, optionsTo, sessions}` |
| POST | `runs` | `{strategyId?, name, spec, from, to}` → `{id}`; the spec is checked first; spawns `lab_runner.py --run-id` |
| GET | `runs` | `[{id, name, underlying, from, to, status, progress, net, trades, createdUtc}]` |
| GET | `runs/{id}` | `{id, name, spec, from, to, status, progress, message, error, result, createdUtc, startedUtc, completedUtc}` |
| DELETE | `runs/{id}` | stops a running one, then deletes |
| POST | `runs/{id}/stop` | |
| GET | `runs/{id}/chart?trade=N` | the day's 1-minute index bars and the traded option's bars (`lab_tool.py chart`) |
| runner only | `runs/{id}/progress`, `runs/{id}/complete`, `runs/{id}/fail` | `{progress, message}`, `{result}`, `{error}` |

Tables: `lab_strategies` (Id, Name, Text, SpecJson, UserId, CreatedUtc, UpdatedUtc) and `lab_runs` (Id, StrategyId
null, Name, SpecJson, FromDate, ToDate, Status Pending|Running|Completed|Failed|Stopped, Progress 0–100, Message,
ResultJson jsonb, Error, ProcessId, UserId, CreatedUtc, StartedUtc, CompletedUtc).

## 5. Result

```json
{
  "spec": {}, "words": ["…"], "period": {"from": "2025-12-04", "to": "2026-11-27", "sessions": 241},
  "summary": {"trades": 4120, "net": -108752, "charges": 322386, "net_after_charges": -431138, "win_rate": 36.7,
              "break_even_win_rate": 37.5, "avg_win": 0, "avg_loss": 0, "profit_factor": 0.97,
              "max_drawdown": -211276, "drawdown_from": "…", "drawdown_to": "…", "days_traded": 0,
              "days_up": 0, "days_down": 0, "best_day": ["…", 0], "worst_day": ["…", 0], "months_up": 4, "months": 12},
  "account": {"capital": 30000, "end": 0, "end_after_charges": 0, "low": 0, "low_day": "…",
              "cannot_pay_from": {"day": "…", "time": "…", "balance": 0, "needed": 0} , "zero_on": "…"},
  "equity": [["2025-12-04", 0, 0]],
  "by_year": [{"key": "2026", "trades": 0, "win_rate": 0, "net": 0}],
  "by_month": [], "by_exit": [], "by_side": [], "by_hour": [],
  "trades": [{"n": 1, "day": "…", "side": "CE", "strike": 26000, "entry_time": "09:30", "entry": 130.35,
              "entry_from": "open", "spot": 25994.45, "stop": 25973.35, "exit_time": "10:07", "exit": 150.35,
              "result": "Target", "points": 20.0, "pnl": 2600.0, "charges": 78.1}],
  "skipped": {"total": 0, "by_reason": {"no option price": 0}},
  "notes": ["…"]
}
```

`equity` rows are `[day, running total, running total after charges]`. Money is in rupees, rounded.

## 6. Data honesty

- Option prices are real minute bars, never derived from the index.
- `option_history_bars` holds ATM ±10 strikes. A strike further from the money than that, or a minute with no
  bar, cannot be priced: the trade is skipped and counted under `skipped`, never filled at a guess.
- Lot sizes are today's for every year, so rupees scale but the rule's edge does not.
- The coverage endpoint says which dates have option data; the editor will not start a run outside them.
