# Spark

Source: `strategies/directional/spark.py` (`SparkStrategy`). Every rule below is read from the code. Times are IST
(UTC + 5:30).

## Idea

Spark trades the first break of the morning range on NIFTY, but only after a quiet day. The range is made from the
09:20 and 09:25 five-minute candles together, after the opening candle's rush. Spark trades only when yesterday's
range was narrow against the last ten sessions. A narrow day tends to be followed by a wider one, so a break that
morning has room to run. The break must also reach a little beyond the range (0.15 × ADR10), which keeps out the
pokes that come straight back. Spark then buys an option on that side, a call above the range and a put below it.
Its stop starts at the range's other side and trails NIFTY's best price one range width behind. There is no target.

The first version (29 Nov 2026) was the owner's own reading of two NIFTY charts: a wick through the range, with the
stop at the other side. It failed its check on 17 Aug 2020 – 27 Nov 2025. A pre-registered search on 30 Nov 2026
then looked for the piece that holds:

- **Chosen** on NIFTY 1-minute data from 17 Aug 2020 to 31 Dec 2023, out of 47,328 rules.
- **Checked** on NIFTY from 1 Jan 2024 to 27 Nov 2026, then on BANKNIFTY and SENSEX, where Spark had never been
  tested.
- **What held:** yesterday's range of at most 0.8 × ADR10, an entry 0.15 × ADR10 beyond the range, and a trail one
  range width behind. The rule was positive in every period and in every NIFTY calendar year from 2020 to 2026.
- **Neighbours:** 93% of the nearby rules (yesterday at 0.8 × ADR10, other offsets and exits) were positive in every
  period too. With no day filter, 10% were.
- **Live code check:** the live code was replayed over the same NIFTY minutes and took the same trades. Over
  2 Sep 2020 – 27 Nov 2026 it matched on every one of the 1,538 sessions: the same days, sides, entry minutes and
  exit minutes.

These are research results in simple P&L (sell minus buy), before costs, for 2 lots (130 units) of the ATM option
priced from 1-minute option data. Spark runs on paper.

| Rule | Period | Trades | P&L |
|---|---|---:|---:|
| Current (filter, offset, trail) | 2 Sep 2020 – 31 Dec 2023 (chosen here) | 263 | +₹1,46,998 |
| Current (filter, offset, trail) | 1 Jan 2024 – 27 Nov 2026 (checked) | 241 | +₹1,61,661 |
| First version | 28 Nov 2025 – 27 Nov 2026 | 245 | +₹73,742 |
| First version | 17 Aug 2020 – 27 Nov 2025 | 1,305 | −₹56,160 |

The first version is still there: `max_prev_range: 0`, `entry_offset_adr: 0`, `stop: range`.

## Data it needs

| What | Symbol(s) | Resolution | History before the first signal | Where the platform gets it |
|------|-----------|------------|---------------------------------|----------------------------|
| index candles | NIFTY 50 index | 5m | 10 complete sessions before today; `warmup_bars` is 900 (12 sessions) | backfill (`candles`), the run's warm-up |
| ticks | NIFTY 50 index | tick | none | ingestor |

- **The index candles** (`DataRequirement(symbol_type="index", resolution="5m")`) give today's range. Through the
  run's warm-up they also give the sessions before today, each one's high, low and number of candles.
  - The runner loads the warm-up from the platform store, or from the broker when the store is short.
  - This is the same history TrendRider reads its average range from.
- **ADR10** is the mean high − low of the last ten complete sessions before today. A complete session has at least
  60 of its 75 five-minute candles.
- **The spot on every call** (`StrategyInput.spot_price`). Live, each tick is checked against the break levels and
  the stop. A replay does not use the spot; it reads each closed candle's high and low instead.
- **Two option contracts**, `buy_ce` and `buy_pe` (`get_contract_requirements`): ATM by default, or `itm_steps`
  strikes in the money.

**Without the history, Spark does not trade that day.** It writes why in the run's log and counts the skip. The
history is short when the warm-up holds fewer than ten complete sessions before today (`no_history`), or when
yesterday is a short session (`short_yesterday`). The first version needs no history.

## Timeframe

Spark reads 5-minute candles. It finds the break and the stop live on every tick of the spot, and in a replay on
every closed 5-minute candle.

- **The first call of the day** decides whether today is a trading day (the day filter) and writes the decision in
  the run's log: yesterday's range, ADR10, the ratio, and trade or skip.
- **09:15:** the opening candle. It is not part of the range; `day_filter: 0920` reads it.
- **09:20 and 09:25:** the two candles that make the range. Live, the range is known once the 09:25 candle has
  closed at 09:30.
- **09:30 to `last_entry` (15:10):** the window for an entry.
- **`square_off_ist` (15:15):** what is still open is sold.

## Entry

1. **The day filter.** With $R_{-1}$ yesterday's high − low and $\text{ADR}_{10}$ the mean high − low of the ten
   complete sessions before today,

   $$
   \text{trade today} \iff \frac{R_{-1}}{\text{ADR}_{10}} \le m
   $$

   where $m$ is `max_prev_range` (0.8). In words: Spark trades only the day after a session no wider than 0.8 times
   the recent average. A day the filter keeps out is counted as `yesterday_wide`. `max_prev_range: 0` turns the
   filter off.
2. **The range.** $H$ = the higher of the 09:20 and 09:25 candles' highs; $L$ = the lower of their lows. A 09:25
   candle that breaks the 09:20 candle only widens the range; it is not a trade.
3. **The break levels.** With $k$ = `entry_offset_adr` (0.15):

   $$
   U = H + k \cdot \text{ADR}_{10}, \qquad D = L - k \cdot \text{ADR}_{10}
   $$

   From 09:30, the first price above $U$ buys the call, and the first price below $D$ buys the put. A wick is
   enough. With $k = 0$ the levels are the range itself.
   - **Live:** the spot tick is compared with $U$ and $D$.
   - **Live, a wick between two ticks:** a closed candle's high or low is read as well.
   - **Replay:** each closed candle's high and low. A candle that goes through both levels counts for the side its
     close is nearer to.
4. **The contract.** `buy_ce` for a call and `buy_pe` for a put. The contract must not have expired before today;
   otherwise the entry is skipped and counted as `no_contract`.
5. **One trade a day,** by default. After the first entry, nothing more that day, whatever happens to the first
   trade. `max_trades` allows more, one position at a time and none after `last_entry`:
   - **The other side** counts as soon as the last trade is closed and NIFTY is beyond its level.
   - **The same side** counts again only after NIFTY has come back inside its level. A call that was sold while NIFTY
     is still above $U$ is not bought back there.
   - **Live**, the next tick after the close is the first that can open. **A replay** has only the candle that
     crossed the stop: when that candle also broke the other side's level, it closes one trade and opens the other.
   - **In a backtest**, the form's "Trades a day, at most" (`limits.max_trades_per_day`), when set, is used in place
     of `max_trades`.
   - The research above is for one trade a day.
6. **A late start.** A live run whose first look comes after a closed candle has already crossed $U$ or $D$ does
   not trade that day. That break was the day's first, and it has gone. It is counted as `started_after_the_break`,
   written in the run's log as `OLD SIGNAL, NO ENTRY`, and sent as one alert.
7. **The candle filter** (`day_filter`, off by default):
   - `0920`: the 09:20 candle closed outside the 09:15 candle.
   - `0925`: the 09:25 candle closed outside the 09:20 candle.
   - `either`: one of the two.
   - A day this filter keeps out is counted as `day_filter_<setting>`.

The OPEN_GROUP signal's metadata `spark` carries these fields:

- the range high and low, its width, the entry level and the offset in points;
- the stop and the stop kind;
- ADR10, yesterday's range and their ratio, and `max_prev_range`;
- the candle filter, and whether each candle closed outside its predecessor.

## Position management

- **The stop starts at the range's other side**, on NIFTY: $L$ for a call, $H$ for a put. It is not moved by the
  offset.
- **The trail (`stop: trail`, the default).** NIFTY's best price since entry starts at the entry level ($U$ or $D$).
  After every price the stop moves to that best price minus the range width $H - L$ (plus, for a put), and it never
  moves back:

  $$
  S_t = \max\left(S_{t-1},\; \max(U, P_{\le t}) - (H - L)\right) \quad \text{(a call)}
  $$

  where $S_0 = L$ and $P_{\le t}$ is every NIFTY price read since the entry.
- **Each price is checked against the stop first,** and only then moves the best price and the trail.
  - Live, the stop is read from the next tick after the entry.
  - In a replay, it is read from the next closed candle.
  - The candle that made the entry is never read for the stop. Before the entry, its prices were the market's, not
    the trade's.
- **A closed candle read live is held to the stop of its start.** The live run reads each candle after it closes, to
  catch a wick between two ticks. Its low may have come before the high that has since raised the trail. So the
  candle is checked against the stop that stood when it began, not the stop as it is now.
- **`stop: range`** keeps the stop at the range's other side.
- **The run's risk rules** (leg, group, overall) apply on top if the run sets them. The desk's plan sets none for
  Spark: its stop is its own.

## Exit

The first of these happens:

1. **The stop:** NIFTY trades through the stop (below it for a call, above it for a put). The reason names the
   price, the stop and whether it was the range's other side or the trailing stop.
2. **The square-off:** at `square_off_ist` (15:15), what is open is sold.
3. **The run closes it:** a run-level stop or the platform's square-off frees the strategy (`requires_position_sync`).

There is no target.

## Parameters

| Parameter | Default | Meaning | Raise it | Lower it |
|---|---|---|---|---|
| `lots` | 1 | Lots per trade (the desk runs 2). | More exposure. | Less exposure. |
| `max_prev_range` | 0.8 | Trade only when yesterday's range is at most this × ADR10. `0` or `off` turns it off. | More days, wider yesterdays. | Fewer days. |
| `entry_offset_adr` | 0.15 | How far beyond the range the break must reach, in ADR10. `0` is the plain wick. At most 1. | Later, fewer entries. | Earlier entries, more false breaks. |
| `stop` | `trail` | `trail`: from the range's other side, one range width behind the best price. `range`: fixed at the other side. | — | — |
| `itm_steps` | 0 | Strikes in the money; 0 is ATM, at most 5. | A deeper option. | — |
| `day_filter` | `off` | `off`, `0920`, `0925` or `either` (see Entry). | — | — |
| `last_entry` | `15:10` | No new entry after this time. It must be from 09:30 and before `square_off_ist`. | — | — |
| `square_off_ist` | `15:15` | What is open is sold at this time. | — | — |
| `max_trades` | 1 | Trades a day (see Entry). | More trades, on the days the first one failed. | — |

The first version is `max_prev_range: 0`, `entry_offset_adr: 0`, `stop: range`. In the 30 Nov 2026 search the plain
wick entry with only the day filter was positive in every period too. The offset and the trail complete the rule
the search carried forward.

## Worked example

From the research replay on 1-minute NIFTY data, in index points. These are not numbers from a platform run.

**27 Nov 2026: a trading day.**

| Step | Value |
|---|---|
| Yesterday (26 Nov) | high 25,974.95, low 25,733.50, range 241.45 |
| ADR10 (12–26 Nov) | 316.30 |
| Day filter | 241.45 / 316.30 = 0.76 ≤ 0.8: trade |
| Range (09:20 + 09:25) | high 25,894.10, low 25,803.60, width 90.50 |
| Offset | 0.15 × 316.30 = 47.45 points |
| Break levels | call above 25,941.55, put below 25,756.15 |
| Entry | 10:35, NIFTY 25,755.15: buy the ATM put (25750) at ₹165.50 |
| Stop | starts at 25,894.10; by the close it had trailed to 25,656.65 (the day's low 25,566.15 + 90.50) |
| Exit | 15:15 square-off, NIFTY 25,593.85, put at ₹242.10 |

P&L = (242.10 − 165.50) × 130 = **+₹9,958**.

The first version, with no offset, bought its put at 10:29 when NIFTY first traded below 25,803.60.

**30 Nov 2026: a day the filter skips.**

| Step | Value |
|---|---|
| Yesterday (27 Nov) | high 25,909.10, low 25,566.15, range 342.95 |
| ADR10 (13–27 Nov; 24 Nov was a holiday) | 327.55 |
| Day filter | 342.95 / 327.55 = 1.05 > 0.8: no trade |

The run's log says: `yesterday's (2026-11-27) range 342.95 is 1.05 x ADR10 327.55 (at most 0.8 trades): skipping
today`. The first version ran on paper that day (run 1068). It bought the call 25850 at ₹121.30 at 09:30 and was
stopped at the range's other side at 10:03, the call at ₹93.65: (93.65 − 121.30) × 130 = **−₹3,594.50**.

## Limitations

- **Simple P&L, before costs.** The research did not include brokerage, taxes or slippage. It is not a live track
  record.
- **Many rules were searched.** The search tried 47,328 rules to find this one. The checks on later NIFTY years,
  BANKNIFTY and SENSEX were run after the choice. SENSEX moves almost with NIFTY, so BANKNIFTY is the more
  independent check.
- **BANKNIFTY had losing years** (2021 and 2025), though its whole span was positive.
- **Fewer trading days.** Only about a third of the sessions pass the day filter.
- **A wide range puts the stop far away.** The first stop is the range's other side.
- **Expiry days.** The option can lose its time value while NIFTY moves the right way.
- **A gap between two ticks** is seen only when the candle closes, up to 5 minutes later.
- **A run started after the first break** waits for the next day.
- **A missing session is not detected.** If the store lacks a whole session, Spark reads the session before it as
  yesterday. A short session is detected.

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
spec_version: 2
```
