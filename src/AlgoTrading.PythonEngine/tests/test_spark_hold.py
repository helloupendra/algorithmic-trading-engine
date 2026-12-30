"""SparkHold: Spark entered on the plain break, one strike in the money, the stop left at the range's other side."""

import contextlib
import io
import unittest
from datetime import timedelta, timezone

import _bootstrap  # noqa: F401
from strategies.base_strategy import StrategyInput
from strategies.directional.spark import SparkStrategy
from strategies.directional.spark_hold import SparkHoldStrategy
from strategies.registry import load_strategy_factories
from test_spark import BASE, CONTRACTS, NARROW, OPENING, at, frame, past_sessions, warm_up


class SparkHoldTest(unittest.TestCase):
    """The range is 20050 / 19970 (width 80), ADR10 200, yesterday 0.55 x ADR10: a day both versions trade."""

    def day(self, strategy, ranges=NARROW):
        """A live run past its warm-up with the opening candles closed; returns (state, tick)."""
        state = strategy.initialize_state()
        past = past_sessions(ranges)
        warm_up(strategy, state, past)
        today = [frame(*row) for row in OPENING]

        def tick(hhmm, spot, second=5):
            closed = [f for f in today if f.timestamp_utc <= (at(hhmm) - timedelta(minutes=5)).astimezone(
                timezone.utc).isoformat()]
            groups = [state["position"]["group_id"]] if state["position"] else []
            with contextlib.redirect_stdout(io.StringIO()):
                return strategy.on_bar(state, StrategyInput(
                    mode="LivePaper", timestamp_utc=at(hhmm, second).astimezone(timezone.utc).isoformat(),
                    underlying="NIFTY", spot_price=spot, contracts=CONTRACTS,
                    bars={"5m": {"index": past + closed}}, metadata={"open_groups": groups}))

        self.assertEqual([], tick("09:30", 20020))
        return state, tick

    def test_only_four_defaults_differ_from_spark(self):
        changed = {k: v for k, v in SparkHoldStrategy.default_params.items() if SparkStrategy.default_params[k] != v}
        self.assertEqual({"entry_offset_adr": 0, "stop": "range", "itm_steps": 1, "last_entry": "12:30"}, changed)
        self.assertEqual(SparkStrategy.default_params.keys(), SparkHoldStrategy.default_params.keys())

    def test_both_are_launchable_under_their_own_names(self):
        names = load_strategy_factories()
        self.assertIn("Spark", names)
        self.assertIn("SparkHold", names)

    def test_it_asks_for_the_strike_one_in_the_money(self):
        for params in (None, {}):
            self.assertEqual([("buy_ce", "itm", 1), ("buy_pe", "itm", 1)],
                             [(c.key, c.moneyness, c.steps) for c in SparkHoldStrategy.get_contract_requirements(params)])

    def test_the_plain_break_buys_where_spark_still_waits(self):
        _, hold = self.day(SparkHoldStrategy())
        _, spark = self.day(SparkStrategy())
        self.assertEqual([], hold("09:32", 20050))
        signal = hold("09:32", 20051, 20)[0]
        self.assertEqual("SparkHold", signal.strategy_name)
        self.assertEqual("NSE:NIFTY_CE", signal.legs[0]["symbol"])
        self.assertTrue(signal.reason.startswith("SparkHold: "), signal.reason)
        self.assertEqual(19970, signal.metadata["spark"]["stop"])
        self.assertEqual([], spark("09:32", 20051, 20))

    def test_the_stop_does_not_follow_a_winning_trade(self):
        state, tick = self.day(SparkHoldStrategy())
        tick("09:32", 20051)
        self.assertEqual([], tick("09:33", 20300))
        self.assertEqual([], tick("09:34", 19971))
        self.assertEqual(19970, state["position"]["stop"])
        out = tick("09:34", 19969, 30)[0]
        self.assertEqual("CLOSE_GROUP", out.signal_type)
        self.assertIn("range's other side", out.reason)

    def test_what_is_open_is_sold_at_1515(self):
        _, tick = self.day(SparkHoldStrategy())
        tick("09:32", 19969)
        self.assertEqual([], tick("15:14", 19900))
        out = tick("15:15", 19900)[0]
        self.assertEqual(("CLOSE_GROUP", "SparkHold: 15:15 square-off"), (out.signal_type, out.reason))

    def test_no_entry_after_1230(self):
        _, tick = self.day(SparkHoldStrategy())
        self.assertEqual([], tick("12:31", 20100))
        _, tick = self.day(SparkHoldStrategy())
        self.assertEqual(1, len(tick("12:30", 20100)))

    def test_after_a_wide_day_it_does_not_trade(self):
        _, tick = self.day(SparkHoldStrategy(), [210] * 10 + [400])
        self.assertEqual([], tick("09:32", 20100))

    # ------------------------------------------------------- trades a day --
    def test_one_trade_a_day_unless_it_is_told_more(self):
        self.assertEqual(1, SparkHoldStrategy().max_trades)
        self.assertEqual(2, SparkHoldStrategy({"max_trades": 2}).max_trades)
        state, tick = self.day(SparkHoldStrategy())
        tick("09:32", 20051)
        self.assertEqual("CLOSE_GROUP", tick("09:34", 19969)[0].signal_type)
        self.assertEqual([], tick("09:34", 19968, 30))
        self.assertTrue(state["traded"])

    def test_the_backtests_trades_a_day_field_is_the_number(self):
        # The form sends the strategy's own max_trades (1) beside the rule the owner typed.
        self.assertEqual(2, SparkHoldStrategy({"max_trades": 1, "limits": {"max_trades_per_day": 2}}).max_trades)
        self.assertEqual(1, SparkHoldStrategy({"max_trades": 3, "limits": {"max_trades_per_day": 1}}).max_trades)
        self.assertEqual(3, SparkHoldStrategy({"max_trades": 3, "limits": {"stop_after_losses": 2}}).max_trades)

    def test_bad_trade_counts_are_refused(self):
        for bad in (0, -1, "many"):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                SparkHoldStrategy({"max_trades": bad})

    def test_live_a_stopped_call_is_followed_by_the_put_on_the_next_tick(self):
        state, tick = self.day(SparkHoldStrategy({"max_trades": 2}))
        first = tick("09:32", 20051)[0].metadata["group_id"]
        self.assertEqual(["CLOSE_GROUP"], [s.signal_type for s in tick("09:34", 19969)])
        second = tick("09:34", 19968, 30)[0]
        self.assertEqual(("OPEN_GROUP", "NSE:NIFTY_PE"), (second.signal_type, second.legs[0]["symbol"]))
        self.assertEqual(20050, second.metadata["spark"]["stop"])
        self.assertNotEqual(first, second.metadata["group_id"])
        self.assertEqual("CLOSE_GROUP", tick("09:50", 20051)[0].signal_type)
        self.assertEqual([], tick("09:50", 20060, 30))                        # two made: done for the day
        self.assertEqual(2, state["trades"])

    def test_no_second_entry_after_the_last_entry_time(self):
        _, tick = self.day(SparkHoldStrategy({"max_trades": 2}))
        tick("12:29", 20051)
        self.assertEqual("CLOSE_GROUP", tick("12:35", 19969)[0].signal_type)
        self.assertEqual([], tick("12:35", 19960, 30))

    def test_the_same_side_needs_nifty_back_inside_first(self):
        # The run's own rule sells the call while NIFTY is still above the range: that is not a new break.
        state, tick = self.day(SparkHoldStrategy({"max_trades": 2}))
        tick("09:32", 20051)
        state["position"] = {**state["position"], "group_id": "SOLD_BY_THE_RUN"}
        strategy_sees = tick("09:33", 20090)                                   # its group is still open here
        self.assertEqual([], strategy_sees)
        self.close_outside(state, tick, 20090)
        self.assertEqual([], tick("09:36", 20095))
        self.assertEqual([], tick("09:37", 20040))                             # back inside
        again = tick("09:38", 20051)[0]
        self.assertEqual(("OPEN_GROUP", "NSE:NIFTY_CE"), (again.signal_type, again.legs[0]["symbol"]))

    def close_outside(self, state, tick, spot):
        """A tick whose open groups no longer hold the position: the run closed it."""
        strategy = SparkHoldStrategy({"max_trades": 2})
        strategy._sync(state, StrategyInput(
            mode="LivePaper", timestamp_utc=at("09:35").astimezone(timezone.utc).isoformat(), underlying="NIFTY",
            spot_price=spot, contracts=CONTRACTS, bars={}, metadata={"open_groups": []}))
        self.assertIsNone(state["position"])

    def replay(self, strategy, rows):
        """Closed 5-minute candles, as the backtest hands them; the signals as (time, type, symbol)."""
        state, bars, out = strategy.initialize_state(), [], []
        for row in OPENING + rows:
            bars.append(frame(*row))
            groups = [state["position"]["group_id"]] if state["position"] else []
            for s in strategy.on_bar(state, StrategyInput(
                    mode="OfflineReplay", timestamp_utc=at(row[0]).astimezone(timezone.utc).isoformat(),
                    underlying="NIFTY", spot_price=row[4], contracts=CONTRACTS, bars={"5m": {"index": list(bars)}},
                    metadata={"open_groups": groups})):
                out.append((row[0], s.signal_type, s.legs[0]["symbol"][-2:]))
        return out

    ROWS = [("09:30", 20020, 20060, 20010, 20055), ("09:35", 20055, 20090, 20040, 20060),
            ("09:40", 20060, 20062, 19960, 19965), ("09:45", 19965, 19980, 19940, 19950),
            ("09:50", 19950, 20055, 19945, 20052), ("09:55", 20052, 20080, 20040, 20070)]

    def test_a_backtest_turns_round_on_the_candle_that_crossed_the_stop(self):
        first = [("09:30", "OPEN_GROUP", "CE"), ("09:40", "CLOSE_GROUP", "CE")]
        second = [("09:40", "OPEN_GROUP", "PE"), ("09:50", "CLOSE_GROUP", "PE")]
        params = {**BASE, "limits": {"max_trades_per_day": 2}}
        self.assertEqual(first, self.replay(SparkHoldStrategy(BASE), self.ROWS))
        self.assertEqual(first + second, self.replay(SparkHoldStrategy(params), self.ROWS))
        self.assertEqual(first + second + [("09:50", "OPEN_GROUP", "CE")],
                         self.replay(SparkHoldStrategy({**BASE, "max_trades": 3}), self.ROWS))

    def test_a_trailed_out_call_is_not_bought_again_above_the_range(self):
        rows = [("09:30", 20020, 20060, 20010, 20055), ("09:35", 20055, 20300, 20050, 20290),
                ("09:40", 20290, 20295, 20210, 20230), ("09:45", 20230, 20240, 20200, 20210),   # stop 20220
                ("09:50", 20210, 20215, 20045, 20049), ("09:55", 20049, 20070, 20040, 20060)]
        self.assertEqual([("09:30", "OPEN_GROUP", "CE"), ("09:40", "CLOSE_GROUP", "CE"), ("09:55", "OPEN_GROUP", "CE")],
                         self.replay(SparkHoldStrategy({**BASE, "stop": "trail", "max_trades": 2}), rows))


if __name__ == "__main__":
    unittest.main()
