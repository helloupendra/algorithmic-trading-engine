"""Spark: the 09:20 + 09:25 range, a break from 09:30 after a narrow day, a trailing stop, one trade a day."""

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
# The first version (29 Nov): no day filter, a plain wick through the range, the stop at the other side.
BASE = {"max_prev_range": 0, "entry_offset_adr": 0, "stop": "range"}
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
        old = self.call(s, state, at("09:52"), 20100, bars)
        self.assertEqual([(x.signal_type, x.legs) for x in old], [("MISSED_ENTRY", [])])     # an alert, not an order
        self.assertIn("in the 09:35 candle, before this run was started", old[0].reason)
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

    def test_the_defaults_are_the_research_rule(self):
        s = SparkStrategy({})
        self.assertEqual((s.max_prev_range, s.entry_offset, s.stop_kind), (0.8, 0.15, "trail"))
        self.assertEqual(s.warmup_bars, 75 * 12)                  # ten complete sessions before today, and more

    def test_after_a_narrow_day_the_call_needs_the_offset_beyond_the_range(self):
        s = SparkStrategy({"lots": 2})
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
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "09:30", 19980, 19990, 19945, 19950), [])     # under 19970, over 19940
        sig = self.step(s, state, "09:35", 19950, 19960, 19935, 19940)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")
        self.assertEqual(sig[0].metadata["spark"]["stop"], 20050)

    def test_after_a_wide_day_it_does_not_trade(self):
        self.bars = past_sessions([210] * 9 + [400])                # ADR10 229, yesterday 1.75 x
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(self.step(s, state, "09:30", 20020, 20300, 20000, 20290), [])
        self.assertEqual(state["skipped"], {"yesterday_wide": 1})
        self.assertIn("is 1.75 x ADR10 229.00", state["day"]["note"])

    def test_a_day_exactly_at_the_limit_trades(self):
        self.bars = past_sessions([250] * 8 + [300, 200])           # ADR10 250, yesterday 200: 0.8 exactly
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        self.assertEqual(state["day"]["ratio"], 0.8)
        self.assertEqual(len(self.step(s, state, "09:30", 20020, 20100, 20000, 20090)), 1)  # 20050 + 37.5

    def test_the_trail_starts_at_the_other_side_and_follows_from_the_entry_level(self):
        s = SparkStrategy({})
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
        s = SparkStrategy({"max_prev_range": "off", "entry_offset_adr": "0", "stop": "range"})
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
        s = SparkStrategy({})
        state = s.initialize_state()
        warm_up(s, state, past_sessions([210] * 6))
        sig, log = self.first_tick(s, state)
        self.assertEqual(sig, [])
        self.assertIn("[Spark] NIFTY 2026-03-03: only 6 of the 10 complete sessions ADR10 needs", log)
        self.assertIn("not trading today rather than trading blind", log)
        self.assertEqual(state["skipped"], {"no_history": 1})
        self.assertEqual(self.call(s, state, at("09:32"), 20200, [frame(*row) for row in OPENING]), [])

    def test_a_short_yesterday_is_not_read_as_a_narrow_one(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW, last_candles=40))
        sig, log = self.first_tick(s, state)
        self.assertEqual(sig, [])
        self.assertIn("has only 40 of 75 candles", log)
        self.assertEqual(state["skipped"], {"short_yesterday": 1})

    def test_the_warm_up_is_the_history_and_the_decision_is_logged_at_the_first_tick(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        warm_up(s, state, past_sessions(NARROW))
        yesterday = max(state["history"])
        self.assertEqual(state["history"][yesterday], [20055.0, 19945.0, 75])   # its last candle counted too
        sig, log = self.first_tick(s, state, spot=20081)
        self.assertIn("range 110.00 is 0.55 x ADR10 200.00 (at most 0.8 trades): trading today; the break must "
                      "reach 0.15 x ADR10 = 30.00 points beyond the range", log)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_CE")

    def test_a_closed_candle_is_held_to_the_stop_at_its_start(self):
        s = SparkStrategy({})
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
        s = SparkStrategy({})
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
                    {"entry_offset_adr": 2}):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    SparkStrategy(bad)


if __name__ == "__main__":
    unittest.main()
