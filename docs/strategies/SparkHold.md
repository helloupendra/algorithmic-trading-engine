# SparkHold

Source: `strategies/directional/spark_hold.py` (`SparkHoldStrategy`, a subclass of `SparkStrategy`). Every rule below
is read from the code. Times are IST (UTC + 5:30). Read [Spark](Spark.md) first: this page describes what differs.
Spark is unchanged and keeps running as it was.

## Idea

Spark leaves a trade early: its stop follows NIFTY one range width behind, so a normal pullback ends the trade even
when the day then trends. SparkHold takes the same break on the same narrow days, but enters on the break itself, and
leaves the stop at the range's other side until 15:15. It keeps the trend days in full and accepts a larger loss when
the break fails.

| Setting | Spark | SparkHold |
|---|---|---|
| `entry_offset_adr` | 0.15 | **0** |
| `stop` | `trail` | **`range`** |
| `itm_steps` | 0 (ATM) | **1** |
| `last_entry` | 15:10 | **12:30** |

It comes from the owner's question of 30 Dec 2026: which settings of Spark stay positive in a choppy market, tested
first on April – August 2026. The rules of the search were written before it was run:

- **Chosen** among 11,520 settings on April – August 2026, as the one whose neighbours did best too.
- **Then read once** on the other months, back to August 2020.

NIFTY, 1 lot (65 units), minute replay, after charges:

| Period | Spark | SparkHold |
|---|---:|---:|
| April – August 2026 (chosen here) | −₹6,363 | +₹27,021 |
| The other months, August 2024 – December 2026 | +₹54,071 | +₹1,12,646 |
| August 2020 – July 2024 | +₹1,00,489 | +₹1,02,752 |
| All of it: deepest fall | −₹19,580 | −₹35,502 |
| All of it: worst trade | −₹3,390 | −₹6,175 |

It is a class of its own because one account runs a strategy once per underlying. As a second "Spark" run it would be
refused, and the two could not be compared day by day.

## Data it needs

As [Spark](Spark.md#data-it-needs): NIFTY's 5-minute index candles with ten complete sessions before today, and the
spot on every tick. The two option contracts, `buy_ce` and `buy_pe`, are one strike in the money. Without the
history it does not trade that day, and says so in the run's log.

## Timeframe

As [Spark](Spark.md#timeframe), except that the window for an entry is **09:30 to 12:30**.

## Entry

1. **The day filter** is Spark's: yesterday's range is at most 0.8 × ADR10.
2. **The range** is Spark's: the higher high $H$ and the lower low $L$ of the 09:20 and 09:25 candles.
3. **The break is the range itself.** With `entry_offset_adr` at 0 the levels are $U = H$ and $D = L$. From 09:30,
   the first price above $H$ buys the call and the first price below $L$ buys the put. A wick is enough.
4. **The contract** is one strike in the money, the nearest expiry.
5. **One trade a day** by default, and none after 12:30. `max_trades` allows more.

A run started after the day's first break does not trade that day, as with Spark. It logs the old break and sends
one alert.

### More than one trade a day

The rules are [Spark's](Spark.md#entry). Here the stop is the range's other side, and that side is also the other
option's break. So a call that is stopped below $L$ is followed by the put at once, and a put stopped above $H$ by the
call, until `max_trades` trades are made or 12:30 has passed.

- **In a backtest:** set "Trades a day, at most" under "How often it may trade", or `max_trades` under Parameters.
  When both are set, the first is used.
- **On paper:** set `max_trades` in the run's parameters, or `max_trades=2` on its line of `config/morning-plan.txt`.

NIFTY, 1 lot, minute replay, after charges. It was looked at after the settings were chosen, so it is not a separate
check:

| Trades a day | April – August 2026 | August 2020 – December 2026 | Deepest fall |
|---|---:|---:|---:|
| 1 (the default) | +₹27,021 | +₹2,42,419 | −₹35,502 |
| 2 | +₹19,311 | +₹3,50,183 | −₹39,763 |
| 3 | +₹7,742 | +₹3,53,323 | −₹40,174 |

The second trade of the day made +₹1,07,764 over 287 trades; the third made +₹3,140 over 122.

## Position management

- **The stop is on NIFTY, at the range's other side**: $L$ for a call, $H$ for a put. It does not move.
- **The run's risk rules** apply on top if the run sets them. The desk's plan sets none.

## Exit

The first of these happens:

1. **The stop:** NIFTY trades below $L$ (a call) or above $H$ (a put).
2. **The square-off:** at `square_off_ist` (15:15), what is open is sold.
3. **The run closes it:** a run-level stop or the platform's square-off.

There is no target.

## Parameters

The parameters are [Spark's](Spark.md#parameters). The defaults that differ:

| Parameter | Default | Meaning | Raise it | Lower it |
|---|---|---|---|---|
| `lots` | 1 | Lots per trade (the desk runs 1). | More exposure. | Less exposure. |
| `entry_offset_adr` | 0 | The break is the first price beyond the range. | Later, fewer entries. | — |
| `stop` | `range` | Fixed at the range's other side. `trail` is Spark's stop. | — | — |
| `itm_steps` | 1 | One strike in the money. | A deeper option. | ATM. |
| `last_entry` | `12:30` | No new entry after this time. | More late entries. | Fewer entries. |

`max_trades` is 1, as Spark's. It is the setting for more trades a day (see
[More than one trade a day](#more-than-one-trade-a-day)).

## Worked example

13 April 2026, from the research replay on 1-minute data. These are not numbers from a platform run.

| Step | Value |
|---|---|
| Yesterday (10 Apr) | high 24,074.05, low 23,856.35, range 217.70 |
| ADR10 (25 Mar – 10 Apr) | 374.87 |
| Day filter | 217.70 / 374.87 = 0.58 ≤ 0.8: trade |
| Range (09:20 + 09:25) | high 23,609.85, low 23,573.00, width 36.85 |
| Entry | 09:32, NIFTY trades above 23,609.85: buy the 23550 call at ₹106.90 |
| Stop | 23,573.00 all day; the lowest NIFTY after the entry was 23,580.35 |
| Exit | 15:15 square-off, NIFTY 23,845.40, the call at ₹288.05 |

P&L = (288.05 − 106.90) × 65 = **+₹11,775**, or +₹11,689 after charges.

Spark bought the 23650 call at 09:55, above 23,666.08, and its trailing stop sold it at 10:15: −₹1,136 after charges.

## Limitations

- **It is not a cure for a choppy market.** June (−₹9,508) and August 2026 (−₹4,666) lost more than Spark did. April
  alone made +₹25,640 of the five months, and without the three best trades they come to −₹3,157.
- **Choosing on five months is weak evidence.** Of the 100 best settings of April – August 2026, 6 beat Spark on the
  other months since August 2024.
- **Losing years.** 2021 (−₹21,049) and 2023 (−₹25,718) lost, where Spark gained.
- **Larger losses.** The stop never tightens, so a failed break costs the whole range. The deepest fall was almost
  twice Spark's.
- **No slippage in the research.** One point worse on each side takes April – August 2026 from +₹27,021 to +₹21,951.
- Spark's other [limitations](Spark.md#limitations) apply: expiry days, gaps between ticks and a missing session.

## Facts (machine-readable)

```yaml
name: SparkHold
category: Directional
evaluates_on: tick
resolution: 5m
data: index candles, ticks
instruments: NIFTY
default_lots: 1
built_in_exit: true
added: 2026-12-30
spec_version: 1
```
