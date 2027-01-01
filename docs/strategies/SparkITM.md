# SparkITM

Source: `strategies/directional/spark_itm.py` (`SparkITMStrategy`, a subclass of `SparkStrategy`). The console shows it
as **Spark ITM**. Times are IST (UTC + 5:30). Read [Spark](Spark.md) first: this page describes what differs. Spark is
unchanged and keeps running as it was.

## Idea

Spark buys the ATM option. SparkITM takes the same trades, at the same minutes and with the same stop, and buys the
option one strike in the money instead. Such an option costs more and moves more with NIFTY: less of its price is time
value, which is what a quiet hour takes away.

| Setting | Spark | SparkITM |
|---|---|---|
| `itm_steps` | 0 (ATM) | **1**, and never 0 |

NIFTY, 1 lot (65 units), minute replay, 17 Aug 2020 – 28 Dec 2026, 516 trades in every row:

| Strike | After charges | 2020 – 24 | 2025 – 26 | Deepest fall | After charges and ₹1 worse on each side | Average premium of a lot |
|---|---:|---:|---:|---:|---:|---:|
| ATM (Spark) | +₹1,33,813 | +₹99,451 | +₹34,361 | −₹19,580 | +₹66,733 | ₹6,117 |
| 1 ITM (the default) | +₹1,65,742 | +₹1,25,376 | +₹40,366 | −₹21,815 | +₹98,662 | ₹7,907 |
| 2 ITM (`itm_steps: 2`) | +₹1,93,608 | +₹1,44,475 | +₹49,133 | −₹21,637 | +₹1,26,528 | ₹10,045 |

It is a class of its own because one account runs a strategy once per underlying. As a second "Spark" run it would be
refused, and the two could not be compared day by day.

## Data it needs

As [Spark](Spark.md#data-it-needs): NIFTY's 5-minute index candles with ten complete sessions before today, and the
spot on every tick. The two option contracts, `buy_ce` and `buy_pe`, are `itm_steps` strikes in the money.

## Timeframe

As [Spark](Spark.md#timeframe).

## Entry

The day filter, the range, the break levels and the number of trades a day are [Spark's](Spark.md#entry). The
**contract** is the nearest expiry, one strike in the money of the strike nearest to NIFTY: 50 points below it for a
call, 50 points above it for a put. `itm_steps` takes it deeper, up to 5 strikes.

A run with `itm_steps: 0` is refused, with a message that Spark is the ATM version.

## Position management

As [Spark](Spark.md#position-management): the stop is on NIFTY, starts at the range's other side and trails NIFTY's best
price one range width behind. The strike does not change it.

## Exit

As [Spark](Spark.md#exit): the stop, the 15:15 square-off, or the run closing the trade. There is no target.

## Parameters

The parameters are [Spark's](Spark.md#parameters). The one that differs:

| Parameter | Default | Meaning | Raise it | Lower it |
|---|---|---|---|---|
| `lots` | 1 | Lots per trade. | More exposure. | Less exposure. |
| `itm_steps` | 1 | Strikes in the money, 1 to 5. | A deeper, dearer option that moves more with NIFTY. | Not below 1: 0 is refused. |

## Worked example

27 Nov 2026, the day of [Spark's example](Spark.md#worked-example), from the research data. These are not numbers from a
platform run.

| Step | Spark | SparkITM |
|---|---|---|
| Entry, 10:35, NIFTY 25,755 | the 25750 put at ₹165.50 | the 25800 put at ₹192.35 |
| Stop on NIFTY | 25,894.10, trailed to 25,656.65 | the same |
| Exit, 15:15, NIFTY 25,593.85 | ₹242.10 | ₹278.70 |
| P&L of 1 lot, before costs | +₹4,979 | **+₹5,613** |

## Limitations

- **More money in each trade.** A lot costs about 29% more than Spark's on average, so a failed break usually loses more.
- **It is not a cure for a choppy market.** April – August 2026 lost ₹7,624 with it against ₹6,363 with ATM, in the same
  38 trades.
- **The comparison is not new data.** These are the same years Spark's rules were studied on.
- **The spread of an in-the-money option is not measured here.** The table's ₹1 a side is the same for every strike.
- Spark's other [limitations](Spark.md#limitations) apply.

## Facts (machine-readable)

```yaml
name: SparkITM
category: Directional
evaluates_on: tick
resolution: 5m
data: index candles, ticks
instruments: NIFTY
default_lots: 1
built_in_exit: true
added: 2027-01-01
spec_version: 1
```
