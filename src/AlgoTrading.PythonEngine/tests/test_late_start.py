"""A run started late takes no entry on a signal that came before its start: a log line and an alert, no order."""

import unittest
from datetime import datetime, timedelta, timezone

import _bootstrap  # noqa: F401

from strategies.base_strategy import MISSED_ENTRY, OptionContract, StrategyInput, StrategySignal
from strategies.directional.trend_rider import TrendRiderStrategy
from strategies.directional.trend_rider_v2 import TrendRiderV2Strategy
from strategies.directional.trend_rider_v2_be import TrendRiderV2BEStrategy
from strategies.directional.trend_rider_v2_ob import TrendRiderV2OBStrategy
from strategies.execution_runner import mark_live_since, tell_missed_entry
from test_trend_rider import FIRST_DAY, IST, flat_day, session

CONTRACTS = {"buy_ce": OptionContract("NSE:NIFTY_CE", "NIFTY", "2026-03-31", 19950, "CE"),
             "buy_pe": OptionContract("NSE:NIFTY_PE", "NIFTY", "2026-03-31", 20050, "PE")}
FAMILY = (TrendRiderStrategy, TrendRiderV2Strategy, TrendRiderV2BEStrategy, TrendRiderV2OBStrategy)
QUIET = (20000, 20010, 19990, 20000)
#: Beyond the opening range (19990-20010) and yesterday's 19975-20025, closing on 20060.
UP = (20050, 20062, 20040, 20060)
DOWN = (19950, 19960, 19938, 19940)


def days():
    out, d = [], FIRST_DAY
    while len(out) < 12:
        if d.weekday() < 5:
            out.append(d)
        d += timedelta(days=1)
    return out


class LateStartTest(unittest.TestCase):
    def setUp(self):
        self.days = days()
        self.history = [b for i, day in enumerate(self.days[:11]) for b in flat_day(day, 20000, 50 if i == 10 else 100)]

    def play(self, cls, prices, started, params=None):
        """The day as a live runner sees it when it is started at `started`: [(HH:MM, signal)]."""
        strategy = cls(params or {})
        state = strategy.initialize_state()
        hour, minute = map(int, started.split(":"))
        start = self.days[11].replace(hour=hour, minute=minute).astimezone(timezone.utc)
        bars, out, live = list(self.history), [], False
        for frame in session(self.days[11], prices):
            bars.append(frame)
            closes = datetime.fromisoformat(frame.timestamp_utc) + timedelta(minutes=5)
            warm = closes <= start
            if not warm and not live:
                live, state["live_since"] = True, start.isoformat()
            groups = [state["position"]["group_id"]] if state["position"] else []
            signals = strategy.on_bar(state, StrategyInput(
                mode="LivePaper", timestamp_utc=closes.isoformat(), underlying="NIFTY", spot_price=frame.close,
                contracts={} if warm else CONTRACTS, bars={"5m": {"index": list(bars)}},
                metadata={"source": "warmup"} if warm else {"source": "live-api", "open_groups": groups}))
            out += [(f"{closes.astimezone(IST):%H:%M}", s) for s in signals]
        return out, state

    @staticmethod
    def kinds(out):
        return [(at, s.signal_type, s.metadata.get("direction")) for at, s in out]

    def test_an_old_break_is_reported_once_and_never_entered(self):
        # The break closes at 09:55; the run is started at 11:02 and NIFTY never comes back.
        prices = [QUIET] * 7 + [UP] * 40
        for cls in FAMILY:
            with self.subTest(cls.name):
                out, state = self.play(cls, prices, "11:02")
                self.assertEqual(self.kinds(out), [("11:05", MISSED_ENTRY, "BUY")])
                self.assertEqual(out[0][1].legs, [])
                self.assertIn("at 09:55, before this run was started at 11:02", out[0][1].reason)
                self.assertIsNone(state["position"])
                self.assertEqual(state["skipped"], {"signal_before_start": 1})

    def test_a_run_started_before_the_open_enters_the_same_break(self):
        prices = [QUIET] * 7 + [UP] * 4
        for cls in FAMILY:
            with self.subTest(cls.name):
                out, _ = self.play(cls, prices, "08:46")
                self.assertEqual(self.kinds(out), [("09:55", "OPEN_GROUP", "BUY")])

    def test_a_new_break_after_the_start_is_entered(self):
        # Beyond the level at 09:55, back inside it at 11:10, out again at 11:20.
        prices = [QUIET] * 7 + [UP] * 15 + [QUIET] * 2 + [UP] * 3
        for cls in FAMILY:
            with self.subTest(cls.name):
                out, _ = self.play(cls, prices, "11:02")
                self.assertEqual(self.kinds(out), [("11:05", MISSED_ENTRY, "BUY"), ("11:20", "OPEN_GROUP", "BUY")])

    def test_the_other_side_breaking_after_the_start_is_entered(self):
        prices = [QUIET] * 7 + [UP] * 15 + [DOWN] * 3
        for cls in FAMILY:
            with self.subTest(cls.name):
                out, _ = self.play(cls, prices, "11:02")
                self.assertEqual(self.kinds(out), [("11:05", MISSED_ENTRY, "BUY"), ("11:10", "OPEN_GROUP", "SELL")])

    def test_a_break_that_only_met_the_day_rules_after_the_start_is_new(self):
        # Beyond the range from 09:55, but the day's range passes 0.4 x ADR (40 points) only at 11:10.
        small, wide = (20012, 20014, 20008, 20012), (20020, 20040, 20016, 20036)
        prices = [QUIET] * 7 + [small] * 15 + [wide] * 3
        out, _ = self.play(TrendRiderStrategy, prices, "11:02", {"day_filters": "on"})
        self.assertEqual(self.kinds(out), [("11:10", "OPEN_GROUP", "BUY")])
        out, _ = self.play(TrendRiderStrategy, prices, "11:02", {"day_filters": "off"})
        self.assertEqual(self.kinds(out), [("11:05", MISSED_ENTRY, "BUY")])

    def test_a_state_without_a_start_is_left_as_it_was(self):
        strategy = TrendRiderStrategy()
        state = strategy.initialize_state()
        day = session(self.days[11], [QUIET] * 7 + [UP] * 3)
        self.assertIsNone(strategy._signal_before_start(state, True, day, 6, 20010, 0.5, 100, 0.0))


class RunnerTest(unittest.TestCase):
    def test_the_start_is_written_for_a_live_run_only(self):
        live, recap = {}, {}
        mark_live_since(live, False)
        mark_live_since(recap, True)
        self.assertLess(abs((datetime.now(timezone.utc) - datetime.fromisoformat(live["live_since"])).total_seconds()), 5)
        self.assertEqual(recap, {})

    def test_the_alert_is_sent_and_a_failure_is_not_fatal(self):
        sent = []

        class Api:
            def report_missed_entry(self, run_id, message):
                sent.append((run_id, message))
                raise ConnectionError("down")

        sig = StrategySignal("TrendRider", MISSED_ENTRY, "2026-12-31T05:32:00Z", "NIFTY closed above ...")
        tell_missed_entry(Api(), 7, "NIFTY", sig)
        tell_missed_entry(Api(), None, "NIFTY", sig)
        self.assertEqual(sent, [(7, "NIFTY closed above ...")])


if __name__ == "__main__":
    unittest.main()
