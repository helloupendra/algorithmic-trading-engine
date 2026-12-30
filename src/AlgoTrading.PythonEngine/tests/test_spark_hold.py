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
from test_spark import CONTRACTS, NARROW, OPENING, at, frame, past_sessions, warm_up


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


if __name__ == "__main__":
    unittest.main()
