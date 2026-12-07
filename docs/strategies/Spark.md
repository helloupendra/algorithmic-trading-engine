# Spark

Source: `strategies/directional/spark.py` (`SparkStrategy`). Every rule below is read from the code. Times are IST
(UTC + 5:30).

Spark has two entry modes, chosen by `entry_mode`:

- **`hh_ll`, the default since 2 Dec 2026:** before 10:00, every higher high and every lower low of NIFTY's
  5-minute candles, with stop and reverse.
- **`range`:** the 09:20 range break of 30 Nov 2026, one trade a day. `entry_mode: range` with
  `max_prev_range: 0.8` is that rule exactly, the defaults until 2 Dec.

## Idea

### The higher high / lower low mode (`hh_ll`)

The owner's rule of 2 Dec 2026, read from his NIFTY chart of 1 Dec: "10 baje se phle higher high and lower low jab
bhi tutey toh us side trade lena hai". Before 10:00, whenever NIFTY breaks the previous 5-minute candle's high, buy
the call; whenever it breaks the previous candle's low, buy the put. The morning's first hour is when NIFTY picks its
direction, and each break says which side is winning now. Spark holds one option at a time and turns round when the
other side breaks. From 10:00 it takes no new trade: what it holds is sold at the next break against it, or at 15:15.
There is no day filter and no offset.

**It was tested on 2 Dec 2026, before it ran, and it lost.** The test was pre-registered: the rules, periods and
the verdict rule were committed before the run. The engine's own class was replayed over NIFTY 1-minute data with
two ticks a minute (the minute's high and low), and every trade was priced from the option's 1-minute closes.

- **Prices:** simple P&L (sell minus buy), before costs, for 2 lots (130 units) of the option at the broken level.
- **Not a fresh out-of-sample test.** These years were used before, by the 30 Nov Spark search and by the 28 Nov
  candle and SMC studies. Those studies found no edge in breaks of structure (BOS / CHoCH) on 5-minute to 4-hour
  candles, and this rule, a break of the last candle's high or low, does no better.
- **Checks:** the replay of the range rule reproduced its earlier results to the rupee. The new rule took the same
  trades with the forming candle taken out of its input, so it decides from closed candles and ticks only.

| Rule | Span | Trades | Win rate | P&L | Worst day | Worst fall of a ₹2 lakh account | Days with 2+ trades | Days with 2+ flips |
|---|---|---:|---:|---:|---|---:|---:|---:|
| Range (30 Nov) | 2 Sep 2020 – 31 Dec 2023 | 263 | 46% | +₹1,46,998 | −₹5,304 (14 Feb 2022) | −₹16,354 (8%) | 0 | 0 |
| **HH / LL** | 2 Sep 2020 – 31 Dec 2023 | 3,135 | 36% | **−₹1,00,230** | −₹16,984 (4 Mar 2022) | −₹1,93,511 (97%) | 801 | 695 |
| Range (30 Nov) | 1 Jan 2024 – 27 Nov 2026 | 242 | 44% | +₹1,61,661 | −₹7,312 (5 Aug 2024) | −₹35,808 (18%) | 0 | 0 |
| **HH / LL** | 1 Jan 2024 – 27 Nov 2026 | 2,747 | 33% | **−₹1,90,236** | −₹24,382 (28 May 2025) | −₹3,13,820 (157%) | 699 | 611 |
| Range (30 Nov) | 28 Nov 2025 – 27 Nov 2026 | 76 | 45% | +₹70,954 | −₹5,434 (10 Apr 2026) | −₹21,197 (11%) | 0 | 0 |
| **HH / LL** | 28 Nov 2025 – 27 Nov 2026 | 875 | 36% | **+₹27,534** | −₹14,866 (9 Nov 2026) | −₹76,089 (38%) | 238 | 195 |

- **The ₹2 lakh account:** each span starts at ₹2,00,000. The worst fall is from a high of the running balance to
  the low after it. A fall of more than 100% means the account would have gone below zero: in 2024-26 the new rule
  fell ₹3,13,820 from its high.
- **A flip** is a reversal: a call sold and a put bought at the same break, or the other way round.
- **The verdict (pre-registered):**
  - Against the range rule, the new rule **hurts**: it was below it in both spans.
  - It has no edge of its own: it lost in both spans (t of the P&L per trade −1.10 and −1.46).
  - It made money in 3 of the 7 calendar years.
  - Reading the minute's high and low in the other order, or the adverse one first, did not change the sign of the
    result in either span.

**By calendar year** (2020 from 2 Sep, 2026 to 27 Nov):

| Year | Range: trades | Range: P&L | HH / LL: trades | HH / LL: win rate | HH / LL: P&L | HH / LL: worst day | HH / LL: worst fall of ₹2 lakh | HH / LL: days 2+ trades | HH / LL: days 2+ flips |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 2020 | 32 | +₹23,504 | 314 | 34% | +₹15,119 | −₹5,103 | −₹14,398 | 82 | 67 |
| 2021 | 79 | +₹9,776 | 917 | 39% | +₹48,568 | −₹8,560 | −₹30,088 | 240 | 200 |
| 2022 | 74 | +₹92,476 | 922 | 37% | −₹40,905 | −₹16,984 | −₹93,093 | 238 | 207 |
| 2023 | 78 | +₹21,242 | 982 | 32% | −₹1,23,012 | −₹10,400 | −₹1,49,220 | 241 | 221 |
| 2024 | 98 | +₹93,470 | 981 | 32% | −₹1,14,979 | −₹19,220 | −₹1,51,567 | 241 | 218 |
| 2025 | 76 | +₹4,648 | 979 | 31% | −₹1,23,377 | −₹24,382 | −₹1,23,377 | 242 | 219 |
| 2026 | 68 | +₹63,544 | 787 | 37% | +₹48,119 | −₹14,866 | −₹64,831 | 216 | 174 |

**The variants**, reported beside the rule and not chosen from (P&L; in brackets, the worst fall of a ₹2 lakh
account):

| Variant | 2 Sep 2020 – 31 Dec 2023 | 1 Jan 2024 – 27 Nov 2026 | 28 Nov 2025 – 27 Nov 2026 |
|---|---:|---:|---:|
| (a) with the narrow-day filter (`max_prev_range: 0.8`) | +₹9,107 (−₹47,346) | +₹89,850 (−₹55,809) | +₹31,460 (−₹21,970) |
| (b) from 10:00, Spark's trail instead of the break (`late_exit: trail`) | +₹7,163 (−₹2,75,886) | +₹49,328 (−₹2,66,325) | +₹2,71,577 (−₹54,002) |
| (c) swing levels instead of the last candle (`break_of: swing`) | −₹1,50,521 (−₹2,29,300) | −₹2,03,664 (−₹3,25,611) | +₹52,189 (−₹63,817) |

Variant (b) made +₹2,71,577 in the last year but lost ₹2,11,744 in 2023 and ₹1,52,288 in 2025. None of the variants
came near the range rule over the two spans.

**Many trades.** The new rule traded on every session and averaged about 3.8 trades a day, up to 9. At the five-year
report's average charges of ₹78 a trade, its 5,882 trades in 2020-26 would cost about ₹4.6 lakh more, on top of the
losses above. The range rule's 505 trades would cost about ₹39,000.

### The range mode (`range`)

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
  exit minutes. On 2 Dec the same replay of `entry_mode: range, max_prev_range: 0.8` gave the same totals to the
  rupee.

These are research results in simple P&L (sell minus buy), before costs, for 2 lots (130 units) of the ATM option
priced from 1-minute option data.

| Rule | Period | Trades | P&L |
|---|---|---:|---:|
| Range (filter, offset, trail) | 2 Sep 2020 – 31 Dec 2023 (chosen here) | 263 | +₹1,46,998 |
| Range (filter, offset, trail) | 1 Jan 2024 – 27 Nov 2026 (checked) | 241 | +₹1,61,661 |
| First version | 28 Nov 2025 – 27 Nov 2026 | 245 | +₹73,742 |
| First version | 17 Aug 2020 – 27 Nov 2025 | 1,305 | −₹56,160 |

The first version is still there: `entry_mode: range`, `max_prev_range: 0`, `entry_offset_adr: 0`, `stop: range`.

Spark runs on paper.

## Data it needs

| What | Symbol(s) | Resolution | History before the first signal | Where the platform gets it |
|------|-----------|------------|---------------------------------|----------------------------|
| index candles | NIFTY 50 index | 5m | today's candles; with `max_prev_range` (or the range mode's offset), 10 complete sessions before today; `warmup_bars` is 900 (12 sessions) | backfill (`candles`), the run's warm-up |
| ticks | NIFTY 50 index | tick | none | ingestor |

- **The index candles** (`DataRequirement(symbol_type="index", resolution="5m")`):
  - In `hh_ll`, today's closed candles are the levels: each candle is compared with the one before it.
  - In `range`, they give the 09:20 + 09:25 range.
  - Through the run's warm-up they also give the sessions before today: each one's high, low and number of candles.
    The runner loads the warm-up from the platform store, or from the broker when the store is short. This is the
    same history TrendRider reads its average range from.
- **ADR10** is the mean high − low of the last ten complete sessions before today. A complete session has at least
  60 of its 75 five-minute candles.
- **The spot on every call** (`StrategyInput.spot_price`).
  - Live, each tick is checked against the levels (and, in `range`, the stop).
  - A replay does not use the spot. It reads each closed candle's high and low instead.
- **Two option contracts**, `buy_ce` and `buy_pe` (`get_contract_requirements`): ATM by default, or `itm_steps`
  strikes in the money. Live, the runner hands the ATM of the moment, so the option is at the money when Spark buys
  it.

**Without the history, a day filter cannot be applied, and Spark does not trade that day.** This only happens when
`max_prev_range` is set (and, in `range`, with an offset). Spark writes why in the run's log and counts the skip.

- `no_history`: the warm-up holds fewer than ten complete sessions before today.
- `short_yesterday`: yesterday is a short session.

The default `hh_ll` mode and the range mode's first version need no history.

## Timeframe

Spark reads 5-minute candles. Live, it acts on every tick of the spot; in a replay, on every closed 5-minute candle.
The first call of the day writes the day's note in the run's log: in `hh_ll` without a filter, "no day filter: every
higher high and lower low against the previous candle before 10:00"; with a filter, yesterday's range, ADR10, the
ratio, and trade or skip.

**`hh_ll`:**
- **09:15:** the first candle. It is the first one compared with, not compared itself.
- **09:20 to 09:59:** the entry window. Every candle from 09:20 is compared with the candle before it, so the last
  entry can come inside the 09:55 candle. `entry_until` (10:00) is the first time with no new entry.
- **10:00 to 15:14:** no new entry. What is open is sold at the next break against it (`late_exit: break`) or on the
  trail (`late_exit: trail`).
- **`square_off_ist` (15:15):** what is still open is sold.

**`range`:**
- **09:15:** the opening candle. It is not part of the range; `day_filter: 0920` reads it.
- **09:20 and 09:25:** the two candles that make the range. Live, the range is known once the 09:25 candle has
  closed at 09:30.
- **09:30 to `last_entry` (15:10):** the window for an entry.
- **`square_off_ist` (15:15):** what is still open is sold.

## Entry

### `entry_mode: hh_ll` (the default)

1. **The levels.** For the candle that starts at time $t$, the levels are the high $H_{t-5}$ and the low $L_{t-5}$
   of the closed candle before it (`break_of: candle`). The 09:20 candle is compared with 09:15, 09:25 with 09:20,
   and so on. If the candle before is missing from the candles, there is nothing to compare with, and nothing
   happens until a candle has its predecessor.
2. **The break.**
   - A price above $H_{t-5}$ is a higher high: Spark buys the call (`buy_ce`).
   - A price below $L_{t-5}$ is a lower low: Spark buys the put (`buy_pe`).
   - A wick is enough; the candle does not have to close beyond the level. A price equal to the level is not a break.
   - **Live:** each tick of the spot is compared with the levels, and Spark buys at that tick. Live reads ticks only.
     A closed candle cannot say whether its high came before its low, and here each break can turn the position
     round.
   - **Replay:** each closed candle's high and low are compared with the levels of the candle before. A candle that
     goes through both counts for the side its close is nearer to.
3. **One position at a time.**
   - A break on the side Spark already holds does nothing.
   - A break on the other side sells what it holds and buys the other option, at the same tick (stop and reverse).
4. **The window.** New entries only before `entry_until` (10:00).
5. **The contract.** The contract must not have expired before today; otherwise the entry is skipped and counted as
   `no_contract`. Spark tries again on the next tick that breaks.
6. **The day filter** (`max_prev_range`, off by default): with it set, Spark trades only after a narrow day, as in
   the range mode (step 1 below).
7. **`break_of: swing`.** Instead of the last candle:
   - the level above is the highest high since the last lower-low candle;
   - the level below is the lowest low since the last higher-high candle;
   - both are counted since 09:15 before there is such a candle.

   A higher-high candle is one whose high is above the previous candle's high, and a lower-low candle one whose low
   is below the previous candle's low.
8. **A late start.** A live run whose first look comes after closed candles that already broke their predecessor
   cannot trade those breaks. It counts them once as `started_after_the_break`, says so in the log, and takes the
   next break.

The OPEN_GROUP signal's metadata `spark` carries:

- the mode, `break_of`, the broken level, and the high and low it was compared with;
- the trade's number that day and, for a flip, the option it reversed from;
- `entry_until`, `late_exit`, `max_prev_range`, and ADR10, yesterday's range and their ratio when the filter is on.

### `entry_mode: range`

1. **The day filter.** With $R_{-1}$ yesterday's high − low and $\text{ADR}_{10}$ the mean high − low of the ten
   complete sessions before today,

   $$
   \text{trade today} \iff \frac{R_{-1}}{\text{ADR}_{10}} \le m
   $$

   where $m$ is `max_prev_range` (0.8 in the 30 Nov rule). In words: Spark trades only the day after a session no
   wider than 0.8 times the recent average. A day the filter keeps out is counted as `yesterday_wide`.
   `max_prev_range: 0` turns the filter off.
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
5. **One trade a day.** After the first entry, nothing more that day, whatever happens to the first trade.
6. **A late start.** A live run whose first look comes after a closed candle has already crossed $U$ or $D$ does
   not trade that day. That break was the day's first, and it has gone. It is counted as `started_after_the_break`.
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

### `hh_ll`

- **There is no stop before 10:00 other than the break against the position.** A call is held until a lower low,
  which sells it and buys the put; a put until a higher high.
- **From `entry_until` (10:00):**
  - `late_exit: break` (the default): a break against the position sells it, and nothing is bought.
  - `late_exit: trail`: the breaks no longer matter. The stop is on NIFTY, one width of the 09:20 + 09:25 range
    behind NIFTY's best price since the entry level, and it never moves back. It is followed from the entry and
    enforced from 10:00. For a call:

    $$
    S_t = \max\left(S_{t-1},\; \max(\text{level}, P_{\le t}) - (H - L)\right)
    $$

    where the level is the broken high and $P_{\le t}$ is every NIFTY price read since the entry.
- **A position the run closed itself** (its stop-loss, the platform's square-off) ends Spark's day: it takes no new
  entry, so its own breaks do not buy back what the run's rules just sold. It says so in the run's log.
- **Every trade has a line in the run's log:** `[Spark] NIFTY <date> <HH:MM>: OPEN_GROUP ...` or `CLOSE_GROUP ...`,
  with the reason: the price, the level it broke, the candle the level came from, and the trade's number that day.

### `range`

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

In both modes, the run's risk rules (leg, group, overall) apply on top if the run sets them. The desk's plan sets
none for Spark: its exits are its own.

## Exit

The first of these happens.

**`hh_ll`:**
1. **A flip, before 10:00:** a break against the position sells it, and the other option is bought at the same tick.
   The reason names the price, the level and the candle it came from.
2. **The late exit, from 10:00:** the next break against the position (`late_exit: break`), with nothing bought; or
   the trailing stop (`late_exit: trail`).
3. **The square-off:** at `square_off_ist` (15:15), what is open is sold.
4. **The run closes it:** a run-level stop or the platform's square-off frees the strategy (`requires_position_sync`)
   and ends its day.

**`range`:**
1. **The stop:** NIFTY trades through the stop (below it for a call, above it for a put). The reason names the
   price, the stop and whether it was the range's other side or the trailing stop.
2. **The square-off:** at `square_off_ist` (15:15), what is open is sold.
3. **The run closes it:** a run-level stop or the platform's square-off frees the strategy (`requires_position_sync`).

There is no target in either mode.

## Parameters

| Parameter | Mode | Default | Meaning | Raise it | Lower it |
|---|---|---|---|---|---|
| `lots` | both | 1 | Lots per trade (the desk runs 2). | More exposure. | Less exposure. |
| `entry_mode` | both | `hh_ll` | `hh_ll`: every higher high / lower low before `entry_until`, stop and reverse. `range`: the 09:20 range break, one trade a day. | — | — |
| `entry_until` | hh_ll | `10:00` | No new entry at or after this time. After 09:20 and at most `square_off_ist`. | Flips later into the day. | A shorter window. |
| `break_of` | hh_ll | `candle` | `candle`: the previous candle's high and low. `swing`: the highest high since the last lower-low candle and the lowest low since the last higher-high candle. | — | — |
| `late_exit` | hh_ll | `break` | From `entry_until`: `break` sells at the next break against the position; `trail` sells one 09:20 + 09:25 range width behind NIFTY's best price. | — | — |
| `max_prev_range` | both | 0 (off) | Trade only when yesterday's range is at most this × ADR10. `0` or `off` turns it off. The range rule of 30 Nov is 0.8. | More days, wider yesterdays. | Fewer days. |
| `entry_offset_adr` | range | 0.15 | How far beyond the range the break must reach, in ADR10. `0` is the plain wick. At most 1. | Later, fewer entries. | Earlier entries, more false breaks. |
| `stop` | range | `trail` | `trail`: from the range's other side, one range width behind the best price. `range`: fixed at the other side. | — | — |
| `day_filter` | range | `off` | `off`, `0920`, `0925` or `either` (see Entry). | — | — |
| `last_entry` | range | `15:10` | No new entry after this time. It must be from 09:30 and before `square_off_ist`. | — | — |
| `itm_steps` | both | 0 | Strikes in the money; 0 is ATM, at most 5. | A deeper option. | — |
| `square_off_ist` | both | `15:15` | What is open is sold at this time. | — | — |

- **The range rule of 30 Nov** (the defaults until 2 Dec) is `entry_mode: range`, `max_prev_range: 0.8`. Its other
  settings are the defaults.
- **The first version of 29 Nov** is `entry_mode: range`, `max_prev_range: 0`, `entry_offset_adr: 0`,
  `stop: range`.
- A plan line sets them as `entry_mode=range max_prev_range=0.8`.

## Worked example

### The owner's chart: 1 Dec 2026 (`hh_ll`)

NIFTY's 5-minute candles, as the owner read them from his chart. The research data ends on 27 Nov 2026 and the desk
did not trade on 1 Dec, so there are no option prices for this day.

| Candle | High | Low | Compared with | What Spark does |
|---|---:|---:|---|---|
| 09:15 | 26,037.30 | 25,933.20 | — | The first candle: only compared with. |
| 09:20 | 25,983.75 | 25,949.65 | 09:15: 26,037.30 / 25,933.20 | Inside: nothing. |
| 09:25 | 26,044.40 | 25,962.05 | 09:20: 25,983.75 / 25,949.65 | A higher high: buys the call the moment NIFTY trades above 25,983.75. |
| 09:30 | 26,077.15 | 26,022.05 | 09:25: 26,044.40 / 25,962.05 | Another higher high: it already holds the call. |
| 09:35 | 26,057.05 | 26,024.35 | 09:30: 26,077.15 / 26,022.05 | Inside: nothing. |
| 09:40 | 26,055.70 | 26,019.55 | 09:35: 26,057.05 / 26,024.35 | A lower low: below 26,024.35 it sells the call and buys the put. |
| 09:45 | 26,039.60 | 25,992.90 | 09:40: 26,055.70 / 26,019.55 | A lower low: it already holds the put. |
| 09:50 | 26,001.05 | 25,968.40 | 09:45: 26,039.60 / 25,992.90 | A lower low: it already holds the put. |
| 09:55 | 26,002.30 | 25,971.10 | 09:50: 26,001.05 / 25,968.40 | A higher high: above 26,001.05 it sells the put and buys the call. |
| 10:00 | — | below 25,971.10 | 09:55: 26,002.30 / 25,971.10 | A lower low after 10:00: it sells the call and buys nothing. |

Three trades and two flips. The run's log reads, for the second trade:
`Spark: NIFTY 26024.3 broke below the 09:35 candle's low 26024.35, a lower low: buying the put (trade 2 today,
reversed from the call)`. The walk-through is a unit test (`SparkHigherHighLowerLowTest`).

### A priced day: 27 Nov 2026 (`hh_ll`)

From the research replay on 1-minute NIFTY and option data, 2 lots (130 units). These are not numbers from a
platform run.

| Trade | Option | Bought | Why | Sold | Why | P&L |
|---|---|---|---|---|---|---:|
| 1 | PE 25850 | 09:25, ₹188.00 | below the 09:20 candle's low 25,826.60 | 09:33, ₹168.95 | above the 09:25 candle's high 25,848.25: a flip | −₹2,476.50 |
| 2 | CE 25850 | 09:33, ₹173.30 | the same flip | 09:45, ₹171.25 | below the 09:40 candle's low 25,857.40: a flip | −₹266.50 |
| 3 | PE 25850 | 09:45, ₹165.20 | the same flip | 10:00, ₹176.50 | above the 09:55 candle's high 25,844.85, after 10:00: nothing bought | +₹1,469.00 |

The day: −₹2,476.50 − ₹266.50 + ₹1,469.00 = **−₹1,274**. On the same day the range rule bought one put at 10:35
and made +₹9,958 (below).

### The range rule: 27 Nov 2026, a trading day

From the research replay on 1-minute NIFTY data, in index points. These are not numbers from a platform run.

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

### The range rule: 30 Nov 2026, a day the filter skips

| Step | Value |
|---|---|
| Yesterday (27 Nov) | high 25,909.10, low 25,566.15, range 342.95 |
| ADR10 (13–27 Nov; 24 Nov was a holiday) | 327.55 |
| Day filter | 342.95 / 327.55 = 1.05 > 0.8: no trade |

The run's log says: `yesterday's (2026-11-27) range 342.95 is 1.05 x ADR10 327.55 (at most 0.8 trades): skipping
today`. The first version ran on paper that day (run 1068). It bought the call 25850 at ₹121.30 at 09:30 and was
stopped at the range's other side at 10:03, the call at ₹93.65: (93.65 − 121.30) × 130 = **−₹3,594.50**.

## Limitations

- **The default lost in the 2020-26 replay.** See Idea: −₹1,00,230 in 2020-23 and −₹1,90,236 in 2024-26, where the
  range rule made +₹1,46,998 and +₹1,61,661. It runs on paper because the owner asked for it, not as a tested edge.
- **Simple P&L, before costs.** No brokerage, taxes or slippage. The `hh_ll` mode trades about four times a day,
  so costs weigh on it far more than on the range rule.
- **Minute closes.** The research priced each entry and exit at the option's 1-minute close, not at the tick.
- **The order inside a minute.** The research fed each minute's high and low as two ticks in an assumed order. The
  other orders tested gave results of the same sign.
- **Whipsaw.** Each flip sells at the price of the break and buys again there. On a choppy morning Spark traded up
  to nine times before 10:00, and 64% to 67% of its trades made no money.
- **Live reads ticks only in `hh_ll`.** A break that lasts less than the gap between two ticks is not traded.
- **Many rules were searched for the range rule.** The search tried 47,328 rules to find it. The checks on later
  NIFTY years, BANKNIFTY and SENSEX were run after the choice. SENSEX moves almost with NIFTY, so BANKNIFTY is the
  more independent check. BANKNIFTY had losing years (2021 and 2025), though its whole span was positive.
- **The range rule trades on fewer days.** Only about a third of the sessions pass the day filter.
- **A wide range puts the range rule's stop far away.** The first stop is the range's other side.
- **Expiry days.** The option can lose its time value while NIFTY moves the right way.
- **A gap between two ticks** is seen in the range mode only when the candle closes, up to 5 minutes later.
- **A run started late** misses the breaks before it: in the range mode the whole day, in `hh_ll` only those
  breaks.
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
spec_version: 3
```
