"""SparkITM: Spark's rules with an in-the-money option, never ATM."""

import contextlib
import io
import unittest
from datetime import timedelta, timezone

import _bootstrap  # noqa: F401
from strategies.base_strategy import StrategyInput
from strategies.directional.spark import SparkStrategy
from strategies.directional.spark_itm import SparkITMStrategy
from strategies.registry import load_strategy_factories
from test_spark import CONTRACTS, NARROW, OPENING, at, frame, past_sessions, warm_up

# A day both trade: the range is 20050 / 19970, ADR10 200, so the call's level is 20080.
PRICES = [("09:30", 20020), ("09:32", 20051), ("09:33", 20081), ("09:34", 20300), ("09:36", 20221), ("09:37", 20219)]


def run_day(strategy, prices=PRICES, ranges=NARROW):
    """The day's signals, live tick by tick, as (type, time, legs, reason without the name)."""
    state, past, out = strategy.initialize_state(), past_sessions(ranges), []
    warm_up(strategy, state, past)
    today = [frame(*row) for row in OPENING]
    for hhmm, spot in prices:
        closed = [f for f in today
                  if f.timestamp_utc <= (at(hhmm) - timedelta(minutes=5)).astimezone(timezone.utc).isoformat()]
        groups = [state["position"]["group_id"]] if state["position"] else []
        with contextlib.redirect_stdout(io.StringIO()):
            signals = strategy.on_bar(state, StrategyInput(
                mode="LivePaper", timestamp_utc=at(hhmm, 5).astimezone(timezone.utc).isoformat(), underlying="NIFTY",
                spot_price=spot, contracts=CONTRACTS, bars={"5m": {"index": past + closed}},
                metadata={"open_groups": groups}))
        for s in signals:
            assert s.strategy_name == strategy.name and s.reason.startswith(strategy.name + ": "), s.reason
            out.append((s.signal_type, hhmm, s.legs, s.reason[len(strategy.name):]))
    return out


class SparkItmTest(unittest.TestCase):
    def test_only_the_strike_differs_from_spark(self):
        changed = {k: v for k, v in SparkITMStrategy.default_params.items() if SparkStrategy.default_params[k] != v}
        self.assertEqual({"itm_steps": 1}, changed)
        self.assertEqual(SparkStrategy.default_params.keys(), SparkITMStrategy.default_params.keys())
        self.assertEqual(0, SparkStrategy.default_params["itm_steps"])

    def test_it_is_launchable_beside_spark(self):
        names = load_strategy_factories()
        for name in ("Spark", "SparkHold", "SparkITM"):
            self.assertIn(name, names)

    def test_it_asks_for_strikes_in_the_money(self):
        for params, steps in ((None, 1), ({}, 1), ({"itm_steps": 2}, 2)):
            with self.subTest(params=params):
                self.assertEqual([("buy_ce", "itm", steps), ("buy_pe", "itm", steps)],
                                 [(c.key, c.moneyness, c.steps) for c in SparkITMStrategy.get_contract_requirements(params)])

    def test_atm_is_refused(self):
        for bad in (0, "0", -1, 6):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                SparkITMStrategy({"itm_steps": bad})
        self.assertEqual(0, SparkStrategy({"itm_steps": 0}).itm_steps)

    def test_it_buys_and_sells_when_spark_does(self):
        spark, itm = run_day(SparkStrategy()), run_day(SparkITMStrategy())
        self.assertEqual(["OPEN_GROUP", "CLOSE_GROUP"], [s[0] for s in itm])
        self.assertEqual(["09:33", "09:37"], [s[1] for s in itm])
        self.assertEqual(spark, itm)

    def test_after_a_wide_day_it_does_not_trade(self):
        self.assertEqual([], run_day(SparkITMStrategy(), ranges=[210] * 10 + [400]))


if __name__ == "__main__":
    unittest.main()
