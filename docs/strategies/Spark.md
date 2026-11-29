# Spark

Source: `strategies/directional/spark.py` (`SparkStrategy`). Every rule below is read from the code. Times are IST
(UTC + 5:30).

## Idea

Spark trades the first break of the morning range on NIFTY. The range is made from the 09:20 and 09:25 five-minute
candles together, after the opening candle's rush. From 09:30, the first time NIFTY trades outside that range, Spark
buys an option on that side: a call above the range, a put below it. The stop is the range's other side. There is no
target, so a day that trends is held to 15:15.

The rule was written on 29 Nov 2026 from the owner's own reading of two NIFTY charts:

- **26 Nov 2026:** the 09:30 candle's wick went above both candles, and the market then rose.
- **27 Nov 2026:** NIFTY fell through the range's low at 10:29, and the market then fell.

On both days a wick through the range was the signal, not a candle's close.

Research on 1-minute NIFTY and option data, 2 lots (130 units), simple P&L (sell minus buy, no costs):

| Period | Sessions | Result |
|---|---:|---:|
| 28 Nov 2025 – 27 Nov 2026 | 245 | +₹73,742 |
| 17 Aug 2020 – 27 Nov 2025 | 1,305 | −₹56,160 |

The second period was looked at only after the rule was fixed. By year it gave +₹24,453 in 2021, +₹65,325 in 2022
and +₹74,087 in 2024, against −₹1,25,106 in 2023 and −₹40,567 in 2025. Spark is not a proven edge, and it runs on
paper to be watched.

## Data it needs

- **NIFTY index candles at 5 minutes** (`DataRequirement(symbol_type="index", resolution="5m")`). The strategy reads
  today's candles only. `warmup_bars` is 150, two sessions, so a late start still sees the morning.
- **The spot on every call** (`StrategyInput.spot_price`). Live, each tick is checked against the range and the
  stop. A replay does not use the spot; it reads each closed candle's high and low instead.
- **Two option contracts**, `buy_ce` and `buy_pe` (`get_contract_requirements`): ATM by default, or `itm_steps`
  strikes in the money.

## Timeframe

Spark reads 5-minute candles. It finds the break and the stop live on every tick of the spot, and in a replay on
every closed 5-minute candle.

- **09:15:** the opening candle. It is not part of the range; `day_filter: 0920` reads it.
- **09:20 and 09:25:** the two candles that make the range. Live, the range is known once the 09:25 candle has
  closed at 09:30.
- **09:30 to `last_entry` (15:10):** the window for an entry.
- **`square_off_ist` (15:15):** what is still open is sold.

## Entry

1. **The range.** Range high = the higher of the two candles' highs; range low = the lower of their lows. A 09:25
   candle that breaks the 09:20 candle only widens the range; it is not a trade.
2. **The break.** From 09:30, the first price above the range high buys the call, and the first price below the
   range low buys the put. A wick is enough.
   - **Live:** the spot tick is compared with the range.
   - **Live, a wick between two ticks:** a closed candle's high or low is read as well.
   - **Replay:** each closed candle's high and low. A candle that goes through both sides counts for the side its
     close is nearer to.
3. **The contract.** `buy_ce` for a call and `buy_pe` for a put. The contract must not have expired before today;
   otherwise the entry is skipped and counted as `no_contract`.
4. **One trade a day.** After the first entry, nothing more that day, whatever happens to the first trade.
5. **A late start.** A live run whose first look comes after a closed candle has already broken the range does not
   trade that day. That break was the day's first, and it has gone. It is counted as `started_after_the_break`.
6. **The day filter** (`day_filter`, off by default):
   - `0920`: the 09:20 candle closed outside the 09:15 candle.
   - `0925`: the 09:25 candle closed outside the 09:20 candle.
   - `either`: one of the two.
   - A day the filter keeps out is counted as `day_filter_<setting>`.

The OPEN_GROUP signal's metadata `spark` carries the range high and low, the width, the stop, the stop kind, the
day filter and whether each candle closed outside its predecessor.

## Position management

- **The stop (`stop: range`).** The range's other side, on NIFTY: the range low for a call, the range high for a
  put.
  - The candle that made the entry does not stop it, even if its wick also went through the other side.
  - Live, the stop starts with the next tick. In a replay it starts with the next closed candle.
- **The trail (`stop: trail`).** The stop starts at the range's other side. After every price it moves to NIFTY's
  best price since entry minus the range width (plus, for a put), and never moves back.

## Exit

The first of these happens:

1. **The stop:** NIFTY trades through the stop (below it for a call, above it for a put). The reason names the
   price, the stop and whether it was the range's other side or the trailing stop.
2. **The square-off:** at `square_off_ist` (15:15), what is open is sold.
3. **The run closes it:** a run-level stop or the platform's square-off frees the strategy (`requires_position_sync`).

There is no target.

## Parameters

| Parameter | Default | Meaning |
|---|---|---|
| `lots` | 1 | Lots per trade (the desk runs 2). |
| `itm_steps` | 0 | Strikes in the money; 0 is ATM, at most 5. |
| `stop` | `range` | `range`: the stop is the range's other side. `trail`: it follows the best price one range width behind. |
| `day_filter` | `off` | `off`, `0920`, `0925` or `either` (see Entry). |
| `last_entry` | `15:10` | No new entry after this time. It must be from 09:30 and before `square_off_ist`. |
| `square_off_ist` | `15:15` | What is open is sold at this time. |

Research on the options, 2020–2025 against 2025–2026 (2 lots, simple P&L):

| Setting | 28 Nov 2025 – 27 Nov 2026 | 17 Aug 2020 – 27 Nov 2025 |
|---|---:|---:|
| `itm_steps: 1` | +₹96,915 | +₹16,913 |
| `stop: trail` | +₹97,844 | +₹3,549 |
| `day_filter: 0925` | +₹1,34,270 | −₹1,83,748 |

None of them made Spark a clear winner on the older years, so all three stay off by default.

## Worked example

27 Nov 2026, NIFTY, 2 lots. The numbers are from the research replay on 1-minute data, not from a platform run:
Spark had not run on the platform before 30 Nov 2026.

| Step | Value |
|---|---|
| 09:20 candle | high 25,894.10, low 25,826.60 |
| 09:25 candle | high 25,848.25, low 25,803.60 |
| Range | high 25,894.10, low 25,803.60, width 90.50 |
| Break | 10:29, NIFTY trades below 25,803.60: buy PE 25800 at ₹168.60 |
| Stop | NIFTY 25,894.10 (the range high); not reached that day |
| Exit | 15:15, PE at ₹278.90 |

P&L = (278.90 − 168.60) × 130 = **+₹14,339**.

## Limitations

- **The edge is not proven.** Spark made money in 2026 and lost over 2020–2025. Most of its 2026 result came in
  October and November.
- **A wide range puts the stop far away.** On 19 Oct 2026 the range was 183.80 points wide, and the call lost
  ₹9,516 before the stop.
- **Expiry days.** The option can lose its time value while NIFTY moves the right way. On 3 Feb 2026 a put fell
  from ₹125.90 to ₹28.40 with NIFTY 46 points in its favour at 15:15.
- **A gap between two ticks** is seen only when the candle closes, up to 5 minutes later.
- **A run started after the first break** waits for the next day.

## Facts (machine-readable)

```yaml
name: Spark
category: Directional
evaluates_on: tick
resolution: 5m
data: index candles, ticks
instruments: NIFTY
default_lots: 1
built_in_exit: true
added: 2026-11-30
spec_version: 1
```
