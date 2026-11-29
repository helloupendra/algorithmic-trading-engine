"""Spark: the 09:20 + 09:25 range, a break by a wick from 09:30, the stop at the other side, one trade a day."""

import unittest
from datetime import datetime, timedelta, timezone

import _bootstrap  # noqa: F401
from strategies.base_strategy import BarFrame, OptionContract, StrategyInput
from strategies.directional.spark import SparkStrategy

IST = timezone(timedelta(hours=5, minutes=30))
DAY = datetime(2026, 3, 3, tzinfo=IST)
CONTRACTS = {"buy_ce": OptionContract("NSE:NIFTY_CE", "NIFTY", "2026-03-10", 20000, "CE"),
             "buy_pe": OptionContract("NSE:NIFTY_PE", "NIFTY", "2026-03-10", 20000, "PE")}

# 09:15, then the range: 09:20 (20050 / 19980) and 09:25 (20040 / 19970) -> high 20050, low 19970.
OPENING = [("09:15", 20000, 20030, 19990, 20010), ("09:20", 20010, 20050, 19980, 20000),
           ("09:25", 20000, 20040, 19970, 20020)]


def at(hhmm, second=0):
    h, m = map(int, hhmm.split(":"))
    return DAY.replace(hour=h, minute=m, second=second)


def frame(hhmm, o, h, l, c):
    return BarFrame("NSE:NIFTY50-INDEX", "5m", at(hhmm).astimezone(timezone.utc).isoformat(), o, h, l, c)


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
        s = SparkStrategy({"lots": 2})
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
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        sig = self.step(s, state, "09:30", 20020, 20030, 19960, 19980)
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_PE")
        self.assertEqual(sig[0].metadata["spark"]["stop"], 20050)

    def test_the_0925_candle_breaking_the_0920_candle_is_part_of_the_range_not_a_trade(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.step(s, state, "09:15", 20000, 20030, 19990, 20010)
        self.step(s, state, "09:20", 20010, 20050, 19980, 20000)
        self.assertEqual(self.step(s, state, "09:25", 20000, 20080, 19990, 20070), [])
        self.assertEqual(state["range"]["high"], 20080)

    def test_the_stop_is_the_other_side_and_there_is_one_trade_a_day(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)                            # call
        self.assertEqual(self.step(s, state, "09:35", 20055, 20058, 19975, 19980), [])     # above 19970
        sig = self.step(s, state, "09:40", 19980, 19985, 19960, 19965)                      # below 19970
        self.assertEqual(sig[0].signal_type, "CLOSE_GROUP")
        self.assertIn("range's other side", sig[0].reason)
        self.assertEqual(self.step(s, state, "09:45", 19965, 19970, 19900, 19910), [])     # no second trade

    def test_the_breaking_candle_itself_does_not_stop_the_trade(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        sig = self.step(s, state, "09:30", 20020, 20060, 19965, 20055)                      # wick both ways
        self.assertEqual(sig[0].legs[0]["symbol"], "NSE:NIFTY_CE")                         # closed nearer the top
        self.assertEqual(self.step(s, state, "09:35", 20055, 20070, 20040, 20065), [])

    def test_what_is_open_is_sold_at_1515(self):
        s = SparkStrategy({})
        state = s.initialize_state()
        self.opening(s, state)
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)
        self.assertEqual(self.step(s, state, "15:10", 20100, 20110, 20090, 20100), [])
        sig = self.step(s, state, "15:15", 20100, 20110, 20090, 20100)
        self.assertEqual(sig[0].signal_type, "CLOSE_GROUP")
        self.assertIn("15:15 square-off", sig[0].reason)

    def test_the_trail_follows_the_best_price_one_range_width_behind(self):
        s = SparkStrategy({"stop": "trail"})
        state = s.initialize_state()
        self.opening(s, state)                                                              # width 80
        self.step(s, state, "09:30", 20020, 20060, 20010, 20055)
        self.assertEqual(self.step(s, state, "09:35", 20055, 20200, 20150, 20190), [])
        self.assertEqual(state["position"]["stop"], 20120)                                  # 20200 - 80
        sig = self.step(s, state, "09:40", 20190, 20195, 20110, 20115)
        self.assertIn("trailing stop", sig[0].reason)

    def test_the_day_filter_keeps_out_a_day_whose_0925_candle_closed_inside(self):
        s = SparkStrategy({"day_filter": "0925"})
        state = s.initialize_state()
        self.opening(s, state)                                                              # 09:25 closed inside
        self.assertEqual(self.step(s, state, "09:30", 20020, 20060, 20010, 20055), [])
        self.assertEqual(state["skipped"], {"day_filter_0925": 1})

    def test_a_new_day_starts_fresh(self):
        s = SparkStrategy({})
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
        return s.on_bar(state, StrategyInput(mode="LivePaper", timestamp_utc=now.astimezone(timezone.utc).isoformat(),
                                             underlying="NIFTY", spot_price=spot, contracts=CONTRACTS,
                                             bars={"5m": {"index": bars}}, metadata={}))

    def test_a_tick_through_the_range_buys_and_a_tick_through_the_other_side_sells(self):
        s = SparkStrategy({})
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
        s = SparkStrategy({})
        state = s.initialize_state()
        bars = [frame(*row) for row in OPENING] + [frame("09:30", 20020, 20030, 20000, 20010),
                                                   frame("09:35", 20010, 20070, 20000, 20060)]
        self.assertEqual(self.call(s, state, at("09:52"), 20100, bars), [])
        self.assertEqual(state["skipped"], {"started_after_the_break": 1})
        self.assertEqual(self.call(s, state, at("09:53"), 20120, bars), [])


class SparkParamsTest(unittest.TestCase):
    def test_itm_steps_asks_for_in_the_money_contracts(self):
        reqs = SparkStrategy.get_contract_requirements({"itm_steps": 1})
        self.assertEqual([(r.key, r.moneyness, r.steps) for r in reqs], [("buy_ce", "itm", 1), ("buy_pe", "itm", 1)])
        reqs = SparkStrategy.get_contract_requirements({})
        self.assertEqual({r.moneyness for r in reqs}, {"atm"})

    def test_bad_settings_are_refused(self):
        for bad in ({"stop": "tight"}, {"day_filter": "0930"}, {"itm_steps": 9}, {"last_entry": "15:20"},
                    {"square_off_ist": "3pm"}):
            with self.subTest(bad=bad):
                with self.assertRaises(ValueError):
                    SparkStrategy(bad)


if __name__ == "__main__":
    unittest.main()
