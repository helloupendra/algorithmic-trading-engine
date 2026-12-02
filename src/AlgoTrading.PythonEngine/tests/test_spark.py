"""
Spark, both entry modes.

- hh_ll (the default): every higher high / lower low against the previous 5-minute candle before 10:00, stop and
  reverse, then the late exit and 15:15.
- range (`RANGE_RULE`): the 09:20 + 09:25 range, a break from 09:30 after a narrow day, a trailing stop, one trade a
  day. Every range test below ran on the defaults before 2 Dec; they run on RANGE_RULE now, unchanged.
"""

import contextlib
import io
import unittest
from datetime import datetime, timedelta, timezone

import _bootstrap  # noqa: F401
from strategies.base_strategy import BarFrame, OptionContract, StrategyInput
from strategies.directional.spark import SparkStrategy

IST = timezone(timedelta(hours=5, minutes=30))
DAY = datetime(2026, 3, 3, tzinfo=IST)
CONTRACTS = {"buy_ce": OptionContract("NSE:NIFTY_CE", "NIFTY", "2026-03-10", 20000, "CE"),
             "buy_pe": OptionContract("NSE:NIFTY_PE", "NIFTY", "2026-03-10", 20000, "PE")}

# 09:15, then the range: 09:20 (20050 / 19980) and 09:25 (20040 / 19970) -> high 20050, low 19970, width 80.
OPENING = [("09:15", 20000, 20030, 19990, 20010), ("09:20", 20010, 20050, 19980, 20000),
           ("09:25", 20000, 20040, 19970, 20020)]
# The range rule of 30 Nov, the defaults until 2 Dec: after a narrow day, 0.15 x ADR10 beyond the range, a trail.
RANGE_RULE = {"entry_mode": "range", "max_prev_range": 0.8}
# The first version (29 Nov): no day filter, a plain wick through the range, the stop at the other side.
BASE = {"entry_mode": "range", "max_prev_range": 0, "entry_offset_adr": 0, "stop": "range"}
# The sessions before DAY, oldest first, as high - low: an old wide day, nine of 210 and a narrow yesterday of 110.
# ADR10 reads the last ten: (9 x 210 + 110) / 10 = 200, yesterday 110 / 200 = 0.55. The offset is 0.15 x 200 = 30, so
# the call is bought above 20080 and the put below 19940.
NARROW = [1000] + [210] * 9 + [110]


def at(hhmm, second=0):
    h, m = map(int, hhmm.split(":"))
    return DAY.replace(hour=h, minute=m, second=second)


def frame(hhmm, o, h, l, c):
    return BarFrame("NSE:NIFTY50-INDEX", "5m", at(hhmm).astimezone(timezone.utc).isoformat(), o, h, l, c)


def past_sessions(ranges, last_candles=75):
    """Index candles of the weekdays before DAY, one high - low each (oldest first); yesterday can be short."""
    days, d = [], DAY
    while len(days) < len(ranges):
        d -= timedelta(days=1)
        if d.weekday() < 5:
            days.append(d)
    frames = []
    for n, (day, r) in enumerate(zip(reversed(days), ranges)):
        count = last_candles if n == len(ranges) - 1 else 75
        for c in range(count):
            t = day.replace(hour=9, minute=15) + timedelta(minutes=5 * c)
            frames.append(BarFrame("NSE:NIFTY50-INDEX", "5m", t.astimezone(timezone.utc).isoformat(), 20000,
                                   20000 + r / 2, 20000 - r / 2, 20000))
    return frames


def warm_up(s, state, frames):
    """The live runner's warm-up: each stored candle in turn, with the list so far."""
    so_far = []
    for f in frames:
        so_far.append(f)
        s.on_bar(state, StrategyInput(mode="LivePaper", timestamp_utc=f.timestamp_utc, underlying="NIFTY",
                                      spot_price=f.close, contracts={}, bars={"5m": {"index": list(so_far)}},
                                      metadata={"source": "warmup",
                                                "bars_as_of": at("09:05").astimezone(timezone.utc).isoformat()}))


class SparkReplayTest(unittest.TestCase):
    """A replay hands each closed 5-minute candle; the strategy reads its high and low."""

    def setUp(self):
        self.bars = []

    def step(self, strategy, state, hhmm, o, h, l, c):
        self.bars.append(frame(hhmm, o, h, l, c))
        groups = [state["position"]["group_id"]] if state["position"] else []
        inp = StrategyInput(mode="OfflineReplay", timestamp_utc=at(hhmm).astimezone(timezone.utc).isoformat(),
                            underlying="NIFTY", spot_price=c, contracts=CONTRACTS,
                            bars={"5m": {"index": list(self.bars)}}, metadata={"open_groups": groups})
        return strategy.on_bar(state, inp)

    def opening(self, strategy, state):
        for row in OPENING:
            self.assertEqual(self.step(strategy, state, *row), [], f"no trade inside the range ({row[0]})")

    def test_the_range_is_the_0920_and_0925_candles_and_a_wick_above_buys_the_call(self):
        s = SparkStrategy({**BASE, "lots": 2})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "09:30", 20020, 20045, 20000, 20030), [])     # inside: nothing
        sig = self.step(s, state, "09:35", 20030, 20056, 20020, 20040)                     # wick above 20050
        self.assertEqual(len(sig), 1)
        self.assertEqual(sig[0].signal_type, "OPEN_GROUP")
        self.assertEqual(sig[0].legs, [{"symbol": "NSE:NIFTY_CE", "side": "BUY", "quantity": 2}])
        ctx = sig[0].metadata["spark"]
        self.assertEqual((ctx["range_high"], ctx["range_low"], ctx["stop"]), (20050, 19970, 19970))
        self.assertIn("09:35 candle's high 20056", sig[0].reason)

    def test_a_break_below_buys_the_put_with_the_stop_at_the_range_high(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        sig = self.step(s, state, "09:30", 20020, 20030, 19960, 19980)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")
        self.assertEqual(sig[0].metadata["spark"]["stop"], 20050)

    def test_the_0925_candle_breaking_the_0920_candle_is_part_of_the_range_not_a_trade(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.step(s, state, "09:15", 20000, 20030, 19990, 20010)
        self.step(s, state, "09:20", 20010, 20050, 19980, 20000)
        self.assertEqual(self.step(s, state, "09:25", 20000, 20080, 19990, 20070), [])
        self.assertEqual(state["range"]["high"], 20080)

    def test_the_stop_is_the_other_side_and_there_is_one_trade_a_day(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)                            # call
        self.assertEqual(self.step(s, state, "09:35", 20055, 20058, 19975, 19980), [])     # above 19970
        sig = self.step(s, state, "09:40", 19980, 19985, 19960, 19965)                      # below 19970
        self.assertEqual(sig[0].signal_type, "CLOSE_GROUP")
        self.assertIn("range's other side", sig[0].reason)
        self.assertEqual(self.step(s, state, "09:45", 19965, 19970, 19900, 19910), [])     # no second trade

    def test_the_breaking_candle_itself_does_not_stop_the_trade(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        sig = self.step(s, state, "09:30", 20020, 20060, 19965, 20055)                      # wick both ways
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_CE")                         # closed nearer the top
        self.assertEqual(self.step(s, state, "09:35", 20055, 20070, 20040, 20065), [])

    def test_what_is_open_is_sold_at_1515(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)
        self.assertEqual(self.step(s, state, "15:10", 20100, 20110, 20090, 20100), [])
        sig = self.step(s, state, "15:15", 20100, 20110, 20090, 20100)
        self.assertEqual(sig[0].signal_type, "CLOSE_GROUP")
        self.assertIn("15:15 square-off", sig[0].reason)

    def test_the_trail_follows_the_best_price_one_range_width_behind(self):
        s = SparkStrategy({**BASE, "stop": "trail"})
        state = s.initialize_state()
        self.opening(s, state)                                                              # width 80
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)
        self.assertEqual(self.step(s, state, "09:35", 20055, 20200, 20150, 20190), [])
        self.assertEqual(state["position"]["stop"], 20120)                                  # 20200 - 80
        sig = self.step(s, state, "09:40", 20190, 20195, 20110, 20115)
        self.assertIn("trailing stop", sig[0].reason)

    def test_the_day_filter_keeps_out_a_day_whose_0925_candle_closed_inside(self):
        s = SparkStrategy({**BASE, "day_filter": "0925"})
        state = s.initialize_state()
        self.opening(s, state)                                                              # 09:25 closed inside
        self.assertEqual(self.step(s, state, "09:30", 20020, 20060, 20010, 20055), [])
        self.assertEqual(state["skipped"], {"day_filter_0925": 1})

    def test_a_new_day_starts_fresh(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)
        self.step(s, state, "15:15", 20100, 20110, 20090, 20100)
        global DAY
        saved, DAY = DAY, DAY + timedelta(days=1)
        try:
            self.bars = []
            self.opening(s, state)
            self.assertEqual(len(self.step(s, state, "09:30", 20020, 20060, 20010, 20055)), 1)
        finally:
            DAY = saved


class SparkLiveTest(unittest.TestCase):
    """Live hands every tick of the spot, with the forming candle among the bars."""

    def call(self, s, state, now, spot, bars):
        with contextlib.redirect_stdout(io.StringIO()):     # the day's note, printed once
            return s.on_bar(state, StrategyInput(mode="LivePaper",
                                                 timestamp_utc=now.astimezone(timezone.utc).isoformat(),
                                                 underlying="NIFTY", spot_price=spot, contracts=CONTRACTS,
                                                 bars={"5m": {"index": bars}}, metadata={}))

    def test_a_tick_through_the_range_buys_and_a_tick_through_the_other_side_sells(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        bars = [frame(*row) for row in OPENING] + [frame("09:30", 20020, 20030, 19990, 20000)]   # 09:30 forming
        self.assertEqual(self.call(s, state, at("09:29", 50), 20045, bars), [])                # before 09:30
        self.assertEqual(self.call(s, state, at("09:31"), 20049, bars), [])                     # inside
        sig = self.call(s, state, at("09:31", 20), 19969.5, bars)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")
        self.assertIn("NIFTY 19969.5", sig[0].reason)
        self.assertEqual(self.call(s, state, at("09:32"), 20040, bars), [])
        sig = self.call(s, state, at("09:33"), 20050.5, bars)
        self.assertEqual(sig[0].signal_type, "CLOSE_GROUP")

    def test_a_run_started_after_the_first_break_waits_for_tomorrow(self):
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        bars = [frame(*row) for row in OPENING] + [frame("09:30", 20020, 20030, 20000, 20010),
                                                   frame("09:35", 20010, 20070, 20000, 20060)]
        self.assertEqual(self.call(s, state, at("09:52"), 20100, bars), [])
        self.assertEqual(state["skipped"], {"started_after_the_break": 1})
        self.assertEqual(self.call(s, state, at("09:53"), 20120, bars), [])


class SparkRuleTest(unittest.TestCase):
    """The defaults: after a narrow day, a break 0.15 x ADR10 beyond the range, a stop that trails one width."""

    def setUp(self):
        self.bars = past_sessions(NARROW)

    def step(self, strategy, state, hhmm, o, h, l, c):
        self.bars.append(frame(hhmm, o, h, l, c))
        groups = [state["position"]["group_id"]] if state["position"] else []
        inp = StrategyInput(mode="OfflineReplay", timestamp_utc=at(hhmm).astimezone(timezone.utc).isoformat(),
                            underlying="NIFTY", spot_price=c, contracts=CONTRACTS,
                            bars={"5m": {"index": list(self.bars)}}, metadata={"open_groups": groups})
        return strategy.on_bar(state, inp)

    def opening(self, strategy, state):
        for row in OPENING:
            self.assertEqual(self.step(strategy, state, *row), [], f"no trade inside the range ({row[0]})")

    def test_the_range_rule_is_the_research_rule(self):
        s = SparkStrategy(RANGE_RULE)
        self.assertEqual((s.entry_mode, s.max_prev_range, s.entry_offset, s.stop_kind, s.day_filter, s.last_entry),
                         ("range", 0.8, 0.15, "trail", "off", "15:10"))
        self.assertTrue(s.needs_history)
        self.assertEqual(s.warmup_bars, 75 * 12)                  # ten complete sessions before today, and more

    def test_the_hh_ll_settings_do_not_touch_the_range_rule(self):
        # entry_until is the hh_ll window: the range rule still enters at 10:35, and takes one trade a day.
        s = SparkStrategy({**RANGE_RULE, "entry_until": "09:45", "late_exit": "trail", "break_of": "swing"})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "10:30", 20020, 20075, 20000, 20060), [])
        sig = self.step(s, state, "10:35", 20060, 20085, 20040, 20070)
        self.assertEqual(sig[0].metadata["spark"]["entry_level"], 20080)
        self.assertEqual(self.step(s, state, "10:40", 20070, 20090, 19900, 19910)[0].signal_type, "CLOSE_GROUP")
        self.assertEqual(self.step(s, state, "10:45", 19910, 19915, 19800, 19810), [])      # no second trade

    def test_after_a_narrow_day_the_call_needs_the_offset_beyond_the_range(self):
        s = SparkStrategy({**RANGE_RULE, "lots": 2})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertAlmostEqual(state["day"]["adr10"], 200)
        self.assertAlmostEqual(state["day"]["ratio"], 0.55)
        self.assertEqual(self.step(s, state, "09:30", 20020, 20075, 20000, 20060), [])     # above 20050, under 20080
        sig = self.step(s, state, "09:35", 20060, 20085, 20040, 20070)
        self.assertEqual(sig[0].legs, [{"symbol": "NSE:NIFTY_CE", "side": "BUY", "quantity": 2}])
        ctx = sig[0].metadata["spark"]
        self.assertEqual((ctx["entry_level"], ctx["offset_points"], ctx["stop"]), (20080, 30, 19970))
        self.assertEqual((ctx["adr10"], ctx["prev_range_adr"]), (200, 0.55))
        self.assertIn("broke above 20080, 30.00 points above the 09:20-09:30 range", sig[0].reason)

    def test_below_the_range_the_put_needs_the_same_offset(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "09:30", 19980, 19990, 19945, 19950), [])     # under 19970, over 19940
        sig = self.step(s, state, "09:35", 19950, 19960, 19935, 19940)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")
        self.assertEqual(sig[0].metadata["spark"]["stop"], 20050)

    def test_after_a_wide_day_it_does_not_trade(self):
        self.bars = past_sessions([210] * 9 + [400])                # ADR10 229, yesterday 1.75 x
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "09:30", 20020, 20300, 20000, 20290), [])
        self.assertEqual(state["skipped"], {"yesterday_wide": 1})
        self.assertIn("is 1.75 x ADR10 229.00", state["day"]["note"])

    def test_a_day_exactly_at_the_limit_trades(self):
        self.bars = past_sessions([250] * 8 + [300, 200])           # ADR10 250, yesterday 200: 0.8 exactly
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(state["day"]["ratio"], 0.8)
        self.assertEqual(len(self.step(s, state, "09:30", 20020, 20100, 20000, 20090)), 1)  # 20050 + 37.5

    def test_the_trail_starts_at_the_other_side_and_follows_from_the_entry_level(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        self.opening(s, state)                                                              # width 80
        self.step(s, state, "09:35", 20060, 20085, 20040, 20070)                            # call at 20080
        self.assertEqual(state["position"]["stop"], 19970)
        # The next candle is held to the range's other side first: 19990 is below 20080 - 80 but above 19970.
        self.assertEqual(self.step(s, state, "09:40", 20070, 20090, 19990, 20080), [])
        self.assertEqual(state["position"]["stop"], 20010)                                  # 20090 - 80
        sig = self.step(s, state, "09:45", 20080, 20085, 20005, 20010)
        self.assertIn("crossed the stop 20010 (the trailing stop)", sig[0].reason)

    def test_the_first_version_reads_no_history(self):
        self.bars = []
        s = SparkStrategy(BASE)
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(len(self.step(s, state, "09:30", 20020, 20056, 20000, 20040)), 1)

    def test_plan_style_settings_give_the_first_version(self):
        s = SparkStrategy({"entry_mode": "range", "max_prev_range": "off", "entry_offset_adr": "0", "stop": "range"})
        self.assertFalse(s.needs_history)


class SparkHistoryTest(unittest.TestCase):
    """Live: the sessions before today come from the warm-up; without them Spark says so and stays out."""

    def call(self, s, state, now, spot, bars, groups=None):
        meta = {} if groups is None else {"open_groups": groups}
        return s.on_bar(state, StrategyInput(mode="LivePaper", timestamp_utc=now.astimezone(timezone.utc).isoformat(),
                                             underlying="NIFTY", spot_price=spot, contracts=CONTRACTS,
                                             bars={"5m": {"index": bars}}, metadata=meta))

    def first_tick(self, s, state, spot=20100):
        bars = [frame(*row) for row in OPENING]
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            sig = self.call(s, state, at("09:31"), spot, bars)
        return sig, out.getvalue()

    def test_without_ten_sessions_it_logs_why_and_skips_the_day(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        warm_up(s, state, past_sessions([210] * 6))
        sig, log = self.first_tick(s, state)
        self.assertEqual(sig, [])
        self.assertIn("[Spark] NIFTY 2026-03-03: only 6 of the 10 complete sessions ADR10 needs", log)
        self.assertIn("not trading today rather than trading blind", log)
        self.assertEqual(state["skipped"], {"no_history": 1})
        self.assertEqual(self.call(s, state, at("09:32"), 20200, [frame(*row) for row in OPENING]), [])

    def test_a_short_yesterday_is_not_read_as_a_narrow_one(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW, last_candles=40))
        sig, log = self.first_tick(s, state)
        self.assertEqual(sig, [])
        self.assertIn("has only 40 of 75 candles", log)
        self.assertEqual(state["skipped"], {"short_yesterday": 1})

    def test_the_warm_up_is_the_history_and_the_decision_is_logged_at_the_first_tick(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW))
        yesterday = max(state["history"])
        self.assertEqual(state["history"][yesterday], [20055.0, 19945.0, 75])   # its last candle counted too
        sig, log = self.first_tick(s, state, spot=20081)
        self.assertIn("range 110.00 is 0.55 x ADR10 200.00 (at most 0.8 trades): trading today; the break must "
                      "reach 0.15 x ADR10 = 30.00 points beyond the range", log)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_CE")

    def test_a_closed_candle_is_held_to_the_stop_at_its_start(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW))
        sig, _ = self.first_tick(s, state, spot=20081)                       # call at 09:31, stop 19970
        group = [sig[0].metadata["group_id"]]
        bars = [frame(*row) for row in OPENING] + [frame("09:30", 20040, 20081, 20030, 20075)]
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(self.call(s, state, at("09:36"), 20010, bars, group), [])   # stop to 20080 - 80
            self.assertEqual(self.call(s, state, at("09:38"), 20150, bars, group), [])   # best 20150: stop 20070
            self.assertEqual(state["position"]["stop"], 20070)
            # 09:35 has closed: its low 20010 came before the high that raised the stop, and was above 19970 then.
            bars.append(frame("09:35", 20075, 20150, 20010, 20120))
            self.assertEqual(self.call(s, state, at("09:40", 5), 20120, bars, group), [])
            # A wick under the stop between two ticks is still caught when its candle closes.
            bars.append(frame("09:40", 20120, 20140, 20060, 20110))
            sig = self.call(s, state, at("09:45", 5), 20110, bars, group)
        self.assertIn("the 09:40 candle crossed the stop 20070 (the trailing stop)", sig[0].reason)

    def test_the_entry_candle_before_the_entry_is_not_read_for_the_stop(self):
        s = SparkStrategy(RANGE_RULE)
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW))
        bars = [frame(*row) for row in OPENING]
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(self.call(s, state, at("09:30", 30), 19950, bars), [])       # under 19970, over 19940
            sig = self.call(s, state, at("09:32"), 20081, bars)
            group = [sig[0].metadata["group_id"]]
            bars.append(frame("09:30", 20020, 20085, 19950, 20080))                      # holds the 19950 above
            self.assertEqual(self.call(s, state, at("09:35", 5), 20082, bars, group), [])
        self.assertIsNotNone(state["position"])


class SparkParamsTest(unittest.TestCase):
    def test_itm_steps_asks_for_in_the_money_contracts(self):
        reqs = SparkStrategy.get_contract_requirements({"itm_steps": 1})
        self.assertEqual([(r.key, r.moneyness, r.steps) for r in reqs], [("buy_ce", "itm", 1), ("buy_pe", "itm", 1)])
        reqs = SparkStrategy.get_contract_requirements({})
        self.assertEqual({r.moneyness for r in reqs}, {"atm"})

    def test_bad_settings_are_refused(self):
        for bad in ({"stop": "tight"}, {"day_filter": "0930"}, {"itm_steps": 9}, {"last_entry": "15:20"},
                    {"square_off_ist": "3pm"}, {"max_prev_range": -1}, {"max_prev_range": "wide"},
                    {"entry_offset_adr": 2}, {"entry_mode": "orb"}, {"break_of": "pivot"}, {"late_exit": "never"},
                    {"entry_until": "09:20"}, {"entry_until": "15:30"}, {"entry_until": "10am"}):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    SparkStrategy(bad)


# ----------------------------------------------------------------------------------------------- hh_ll --
DEC1 = datetime(2026, 12, 1, tzinfo=IST)
DEC_CONTRACTS = {"buy_ce": OptionContract("NSE:NIFTY_CE", "NIFTY", "2026-12-01", 26000, "CE"),
                 "buy_pe": OptionContract("NSE:NIFTY_PE", "NIFTY", "2026-12-01", 26000, "PE")}
# The owner's chart, NIFTY on 1 Dec 2026 (high and low as he read them; open and close are filled in between, and
# no candle here goes through both sides of the one before it). The chart stops at 09:55: the 10:00 candle is made up
# for the exit after 10:00.
DEC1_CANDLES = [("09:15", 25990, 26037.30, 25933.20, 25960), ("09:20", 25960, 25983.75, 25949.65, 25975),
                ("09:25", 25975, 26044.40, 25962.05, 26040), ("09:30", 26040, 26077.15, 26022.05, 26050),
                ("09:35", 26050, 26057.05, 26024.35, 26040), ("09:40", 26040, 26055.70, 26019.55, 26030),
                ("09:45", 26030, 26039.60, 25992.90, 26000), ("09:50", 26000, 26001.05, 25968.40, 25985),
                ("09:55", 25985, 26002.30, 25971.10, 25990), ("10:00", 25990, 25995, 25950, 25960),
                ("10:05", 25960, 26100, 25900, 26090)]


def dec1(hhmm, second=0):
    h, m = map(int, hhmm.split(":"))
    return DEC1.replace(hour=h, minute=m, second=second)


def dec1_frame(hhmm, o, h, l, c):
    return BarFrame("NSE:NIFTY50-INDEX", "5m", dec1(hhmm).astimezone(timezone.utc).isoformat(), o, h, l, c)


class SparkHigherHighLowerLowTest(unittest.TestCase):
    """The default mode: every higher high / lower low against the previous candle before 10:00, stop and reverse."""

    def replay(self, s, candles=DEC1_CANDLES):
        """Each closed candle in turn, as a replay hands them: (HH:MM, [(signal type, reason)])."""
        state, bars, out = s.initialize_state(), [], []
        for row in candles:
            bars.append(dec1_frame(*row))
            groups = [state["position"]["group_id"]] if state["position"] else []
            sig = s.on_bar(state, StrategyInput(mode="OfflineReplay", underlying="NIFTY", spot_price=row[4],
                                                timestamp_utc=dec1(row[0]).astimezone(timezone.utc).isoformat(),
                                                contracts=DEC_CONTRACTS, bars={"5m": {"index": list(bars)}},
                                                metadata={"open_groups": groups}))
            out.append((row[0], [(g.signal_type, g.reason) for g in sig]))
        return state, dict(out)

    def live(self, s, state, hhmm, second, spot, groups=None):
        """One tick, with the candles closed by then and the forming one (which Spark does not read)."""
        now = dec1(hhmm, second)
        bars = [dec1_frame(*row) for row in DEC1_CANDLES if dec1(row[0]) <= now]
        meta = {} if groups is None else {"open_groups": groups}
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            sig = s.on_bar(state, StrategyInput(mode="LivePaper", underlying="NIFTY", spot_price=spot,
                                                timestamp_utc=now.astimezone(timezone.utc).isoformat(),
                                                contracts=DEC_CONTRACTS, bars={"5m": {"index": bars}}, metadata=meta))
        return sig, out.getvalue()

    def test_the_defaults_are_the_owners_rule(self):
        s = SparkStrategy({})
        self.assertEqual((s.entry_mode, s.break_of, s.entry_until, s.late_exit, s.max_prev_range),
                         ("hh_ll", "candle", "10:00", "break", 0.0))
        self.assertFalse(s.needs_history)                          # no day filter, no offset

    def test_1_dec_the_owners_example(self):
        state, out = self.replay(SparkStrategy({"lots": 2}))
        self.assertEqual(out["09:20"], [])                                       # inside the 09:15 candle
        self.assertEqual(out["09:25"], [("OPEN_GROUP", "Spark: the 09:25 candle broke above the 09:20 candle's high "
                                                       "25983.75, a higher high: buying the call (trade 1 today)")])
        self.assertEqual(out["09:30"], [])                                       # a higher high again: still the call
        self.assertEqual(out["09:35"], [])
        self.assertEqual(out["09:40"], [
            ("CLOSE_GROUP", "Spark: the 09:40 candle broke below the 09:35 candle's low 26024.35, a lower low: selling "
                            "the call to buy the put"),
            ("OPEN_GROUP", "Spark: the 09:40 candle broke below the 09:35 candle's low 26024.35, a lower low: buying "
                           "the put (trade 2 today, reversed from the call)")])
        self.assertEqual((out["09:45"], out["09:50"]), ([], []))                 # lower lows: still the put
        self.assertEqual([t for t, _ in out["09:55"]], ["CLOSE_GROUP", "OPEN_GROUP"])
        self.assertIn("broke above the 09:50 candle's high 26001.05, a higher high: buying the call (trade 3 today, "
                      "reversed from the put)", out["09:55"][1][1])
        self.assertEqual(out["10:00"], [("CLOSE_GROUP", "Spark: the 10:00 candle broke below the 09:55 candle's low "
                                                        "25971.1, a lower low after 10:00: selling the call; no new "
                                                        "entry from 10:00")])
        self.assertEqual(out["10:05"], [])                                       # breaks both ways: no entry now
        self.assertEqual((state["trades"], state["flips"], state["position"]), (3, 2, None))

    def test_1_dec_live_buys_at_the_tick_that_breaks(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.assertEqual(self.live(s, state, "09:19", 50, 26050)[0], [])         # nothing before 09:20
        self.assertEqual(self.live(s, state, "09:25", 10, 25983.75)[0], [])      # at the high is not above it
        sig, log = self.live(s, state, "09:25", 20, 25984)
        self.assertEqual(sig[0].legs, [{"symbol": "NSE:NIFTY_CE", "side": "BUY", "quantity": 1}])
        self.assertIn("NIFTY 25984 broke above the 09:20 candle's high 25983.75", sig[0].reason)
        self.assertEqual(sig[0].metadata["spark"]["break_level"], 25983.75)
        self.assertIn("[Spark] NIFTY 2026-12-01 09:25: OPEN_GROUP Spark: NIFTY 25984 broke above", log)
        self.assertEqual(self.live(s, state, "09:40", 0, 26024.35)[0], [])       # at the low is not below it
        sig, log = self.live(s, state, "09:40", 5, 26024.30)
        self.assertEqual([(g.signal_type, g.legs[0]["symbol"]) for g in sig],
                         [("CLOSE_GROUP", "NSE:NIFTY_CE"), ("OPEN_GROUP", "NSE:NIFTY_PE")])
        self.assertEqual(log.count("[Spark]"), 2)                                # a line for each
        self.assertEqual(self.live(s, state, "09:47", 0, 25990)[0], [])          # a lower low: still the put
        sig, _ = self.live(s, state, "09:59", 59, 26001.10)                      # the 09:55 candle, before 10:00
        self.assertEqual([g.legs[0]["symbol"] for g in sig], ["NSE:NIFTY_PE", "NSE:NIFTY_CE"])
        self.assertEqual(self.live(s, state, "10:00", 1, 26003)[0], [])          # own side after 10:00: kept
        sig, _ = self.live(s, state, "10:00", 30, 25971)
        self.assertEqual([g.signal_type for g in sig], ["CLOSE_GROUP"])         # against it: sold, nothing bought
        self.assertEqual(self.live(s, state, "10:03", 0, 25800)[0], [])

    def test_what_is_open_after_10_with_no_break_is_sold_at_1515(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.live(s, state, "09:25", 20, 25984)                                  # the call
        self.assertEqual(self.live(s, state, "10:05", 0, 26080)[0], [])
        sig, _ = self.live(s, state, "15:15", 0, 26080)
        self.assertEqual(sig[0].reason, "Spark: 15:15 square-off")

    def test_late_exit_trail_ignores_the_breaks_after_10_and_trails_one_range_width(self):
        s = SparkStrategy({"late_exit": "trail"})
        state = s.initialize_state()
        self.live(s, state, "09:55", 30, 26001.10)                               # the call above 26001.05
        width = 26044.40 - 25949.65                                              # the 09:20-09:30 range: 94.75
        self.assertAlmostEqual(state["range"]["width"], width)
        self.assertAlmostEqual(state["position"]["stop"], 26001.05 - width)      # 25906.30
        self.assertEqual(self.live(s, state, "10:00", 30, 25971)[0], [])         # a lower low, above the stop
        self.assertEqual(self.live(s, state, "10:01", 0, 26100)[0], [])          # best 26100: stop 26005.25
        self.assertAlmostEqual(state["position"]["stop"], 26100 - width)
        sig, _ = self.live(s, state, "10:02", 0, 26005)
        self.assertIn("crossed the trailing stop 26005.25, one range width behind NIFTY's best price 26100",
                      sig[0].reason)

    def test_before_10_the_trail_does_not_stop_the_flips(self):
        s = SparkStrategy({"late_exit": "trail"})
        state, out = self.replay(s)
        self.assertEqual(state["trades"], 3)                                     # the same three entries
        self.assertEqual(out["10:00"], [])                                       # the break after 10:00 is not the exit
        self.assertEqual([t for t, _ in out["10:05"]], ["CLOSE_GROUP"])          # the trail is: 10:05 low 25900
        self.assertIn("trailing stop", out["10:05"][0][1])

    def test_swing_breaks_the_highest_high_since_the_last_lower_low(self):
        state, out = self.replay(SparkStrategy({"break_of": "swing"}))
        self.assertIn("broke above 26037.3, the highest high since 09:15", out["09:25"][0][1])
        self.assertIn("broke below 26022.05, the lowest low since 09:30", out["09:40"][1][1])
        self.assertIn("broke above 26001.05, the highest high since 09:50", out["09:55"][1][1])
        self.assertIn("broke below 25971.1, the lowest low since 09:55", out["10:00"][0][1])
        self.assertEqual(state["trades"], 3)

    def test_the_narrow_day_filter_is_an_option(self):
        s = SparkStrategy({"max_prev_range": 0.8})
        self.assertTrue(s.needs_history)
        state = s.initialize_state()
        warm_up(s, state, past_sessions([210] * 9 + [400]))                     # a wide yesterday, before 3 Mar
        sig = s.on_bar(state, StrategyInput(mode="OfflineReplay", underlying="NIFTY", spot_price=20000,
                                            timestamp_utc=at("09:20").astimezone(timezone.utc).isoformat(),
                                            contracts=CONTRACTS, metadata={},
                                            bars={"5m": {"index": [frame("09:15", 20000, 20010, 19990, 20000),
                                                                   frame("09:20", 20000, 20100, 19995, 20090)]}}))
        self.assertEqual(sig, [])
        self.assertEqual(state["skipped"], {"yesterday_wide": 1})

    def test_no_entry_from_10_00(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.assertEqual(self.live(s, state, "10:00", 0, 25900)[0], [])          # below 25971.10, but 10:00
        self.assertIsNone(state["position"])

    def test_without_the_candle_before_there_is_nothing_to_compare_with(self):
        candles = [row for row in DEC1_CANDLES if row[0] != "09:20"]             # the 09:20 candle is missing
        _, out = self.replay(SparkStrategy({}), candles[:2])
        self.assertEqual(out["09:25"], [])

    def test_a_position_the_run_closed_ends_the_day(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        sig, _ = self.live(s, state, "09:25", 20, 25984)
        _, log = self.live(s, state, "09:26", 0, 25990, groups=[])               # the run sold it
        self.assertIn("the run closed the call", log)
        self.assertEqual(self.live(s, state, "09:40", 5, 26000, groups=[])[0], [])   # a lower low: not bought
        self.assertTrue(state["halted"])

    def test_a_run_started_after_breaks_counts_them_and_takes_the_next(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        sig, log = self.live(s, state, "09:37", 0, 26040)                       # breaks in 09:25 and 09:30 have gone
        self.assertEqual(sig, [])
        self.assertEqual(state["skipped"], {"started_after_the_break": 1})
        self.assertIn("started after the break(s) in the 09:25, 09:30 candle(s)", log)
        sig, _ = self.live(s, state, "09:41", 0, 26019)                          # the next break: the put
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")


if __name__ == "__main__":
    unittest.main()
