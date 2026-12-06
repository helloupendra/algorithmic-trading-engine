"""
backtest/lab: the Strategy Lab's condition language, spec, indicators, trade walker and report.

The engine tests build one synthetic session minute by minute, so every fill can be worked out by hand. The last
test runs the Spark three-candle rule against the research files of 6 Dec 2026 when they are on this machine
(LAB_RESEARCH_DIR), and must reproduce the study trade for trade.
"""
import csv
import io
import json
import os
import unittest
from contextlib import redirect_stdout
from unittest import mock

import numpy as np

import _bootstrap  # noqa: F401

from backtest.lab import expr as E
from backtest.lab import series as S
from backtest.lab.data import OptionDay
from backtest.lab.engine import DayBook, LabRunError, run, stt_on
from backtest.lab.report import account, summary
from backtest.lab.spec import check, describe

DAY = "2026-12-03"           # a Thursday


def flat(price=25000.0):
    a = np.full((S.MINUTES, 4), float(price))
    return a


def set_bar(a, m, o=None, h=None, l=None, c=None):
    for col, v in ((0, o), (1, h), (2, l), (3, c)):
        if v is not None:
            a[m, col] = v


class FakeSource:
    underlying = "NIFTY"
    lot_size = 65

    def __init__(self, days, options):
        self.days = days                  # [DayBars]
        self.opts = options               # {day: {(side, strike): array}}

    def index_days(self, start, end):
        return [d for d in self.days if start <= d.date <= end]

    def options(self, day):
        return OptionDay(self.opts.get(day, {}))


def spark_spec(**exit_):
    spec = {"underlying": "NIFTY", "timeframe": 5,
            "session": {"first_candle": "09:20", "last_entry": "15:10", "square_off": "15:15"},
            "setup": {"long": ["c0.high > c1.high", "c0.low > c1.low"],
                      "short": ["c0.low < c1.low", "c0.high < c1.high"]},
            "entry": {"when": "next_open"}, "trade": {"strike": {"round_to": 100}, "lots": 2},
            "exit": {"target": {"premium_points": 20}, "stop": {"index_level": {"long": "c0.low", "short": "c0.high"}}}}
    if exit_:
        spec["exit"] = exit_
    return spec


def long_setup_day():
    """Flat at 25000 to 09:24; the 09:25 candle makes a higher high (25010) and a higher low (25005); 25007 after."""
    idx = flat(25000)
    for m in range(10, 15):
        set_bar(idx, m, 25006, 25010, 25005, 25008)
    idx[15:] = 25007.0
    return idx


def option_bars(price=100.0):
    return flat(price)


def one_day(idx, ce=None, pe=None, strike=25000.0):
    opts = {}
    if ce is not None:
        opts[(0, strike)] = ce
    if pe is not None:
        opts[(1, strike)] = pe
    return FakeSource([S.DayBars(DAY, idx, DAY)], {DAY: opts})


class ExprTests(unittest.TestCase):
    def test_reads_the_documented_forms(self):
        for text in ("c0.high > c1.high", "ema(20) > ema(50) and rsi(14) < 70", "20 < rsi(14) < 80",
                     "cross_above(c0.close, ema(20, ago=1))", "prev_day.range <= 0.8 * adr(10)",
                     'c0.close > window("09:20", "09:30").high', "orb(15).range < 60", "not c0.green",
                     "time >= 930 and weekday != 3", "abs(gap_percent) < 0.5", "supertrend_dir(10, 3) == 1",
                     "max(c0.open, c0.close) < bb_upper(20, 2)", "is_expiry or days_to_expiry > 2"):
            with self.subTest(text=text):
                self.assertEqual(E.parse(text).kind, "bool")

    def test_lookback_is_the_furthest_candle(self):
        self.assertEqual(E.parse("c0.high > c2.high").lookback, 2)
        self.assertEqual(E.parse("ema(20) > 0").lookback, -1)
        self.assertEqual(E.parse("cross_above(c0.close, c1.high)").lookback, 2)

    def test_a_misspelt_name_is_an_error_with_a_suggestion(self):
        with self.assertRaisesRegex(E.ExprError, "did you mean 'ema'"):
            E.parse("emaa(20) > 0")
        with self.assertRaisesRegex(E.ExprError, "did you mean 'close'"):
            E.parse("c0.clos > 1")

    def test_nothing_outside_the_whitelist_is_accepted(self):
        for text in ("__import__('os').system('x') > 0", "c0.__class__ > 0", "open('f') > 0", "[1][0] > 0",
                     "(lambda: 1)() > 0", "c0.high ** 2 > 0", "x if c0.green else y", "ema.__name__ > 0"):
            with self.subTest(text=text):
                with self.assertRaises(E.ExprError):
                    E.parse(text)

    def test_hints_for_common_slips(self):
        with self.assertRaisesRegex(E.ExprError, "=="):
            E.parse("c0.close = c1.close")
        with self.assertRaisesRegex(E.ExprError, "not a true/false"):
            E.parse("c0.close + 1")
        with self.assertRaisesRegex(E.ExprError, "between 1 and 500"):
            E.parse("ema(0) > 1")

    def test_unknown_is_never_true_even_through_not(self):
        idx = flat(100)
        cd = S.Candles([S.DayBars(DAY, idx, None)], 5)
        ctx = E.Context(cd)
        self.assertFalse(E.parse("ema(200) > 0").holds(ctx).any())       # not enough candles yet
        self.assertFalse(E.parse("not (ema(200) > 0)").holds(ctx).any())
        self.assertTrue(E.parse("not (ema(200) > 0) or c0.close > 0").holds(ctx).all())


class SeriesTests(unittest.TestCase):
    def test_candles_from_minutes(self):
        idx = flat(100)
        set_bar(idx, 5, o=101, h=105)
        set_bar(idx, 9, l=97, c=99)
        cd = S.Candles([S.DayBars(DAY, idx, None)], 5)
        self.assertEqual((cd.O[1], cd.H[1], cd.L[1], cd.C[1]), (101, 105, 97, 99))
        self.assertEqual(cd.close_clock[1], 925)
        self.assertEqual(cd.per_day, 75)
        hour = S.Candles([S.DayBars(DAY, idx, None)], 60)
        self.assertEqual(hour.per_day, 7)
        self.assertEqual(hour.close_clock[6], 1530)

    def test_ema_and_sma(self):
        x = np.array([1, 2, 3, 4, 5, 6], dtype=float)
        np.testing.assert_allclose(S.sma(x, 3)[2:], [2, 3, 4, 5])
        e = S.ema(x, 3)
        self.assertTrue(np.isnan(e[1]))
        self.assertAlmostEqual(e[2], 2.0)
        self.assertAlmostEqual(e[3], 2.0 + 0.5 * (4 - 2.0))

    def test_rsi_and_supertrend_on_a_rising_series(self):
        c = np.linspace(100, 200, 120)
        r = S.rsi(c, 14)
        self.assertEqual(r[-1], 100.0)
        _, d = S.supertrend(c + 1, c - 1, c, 10, 3)
        self.assertEqual(d[-1], 1.0)


class SpecTests(unittest.TestCase):
    def test_defaults_are_filled(self):
        spec, errors = check({"underlying": "nifty", "setup": {"long": ["c0.green"]}})
        self.assertEqual(errors, [])
        self.assertEqual(spec["underlying"], "NIFTY")
        self.assertEqual(spec["trade"]["strike"]["round_to"], 50)
        self.assertEqual(spec["session"]["square_off"], "15:15")
        self.assertEqual(spec["capital"], 30000)
        self.assertTrue(any("No PE trades" in w for w in describe(spec)))

    def test_problems_are_listed_not_guessed(self):
        _, errors = check({"underlying": "FINNIFTY", "timeframe": 7, "setup": {"long": ["c0.closee > 1"]},
                           "trade": {"lots": 0, "long": "FUT"}, "exit": {"stop": {"points": 10}}, "oops": 1})
        text = " | ".join(errors)
        for bit in ("underlying", "timeframe", "c0.closee", "trade.lots", "trade.long", "exit.stop", "oops"):
            self.assertIn(bit, text)

    def test_break_needs_levels(self):
        _, errors = check({"underlying": "NIFTY", "setup": {"long": ["time == 930"]}, "entry": {"when": "break"}})
        self.assertTrue(any("entry.level" in e for e in errors))

    def test_round_to_must_be_a_strike_step(self):
        _, errors = check({"underlying": "BANKNIFTY", "setup": {"long": ["c0.green"]},
                           "trade": {"strike": {"round_to": 50}}})
        self.assertTrue(any("multiple of 100" in e for e in errors))


class EngineTests(unittest.TestCase):
    def run_one(self, spec, source):
        return run(spec, source, DAY, DAY)

    def test_target(self):
        ce = option_bars(100)
        set_bar(ce, 20, h=121)
        r = self.run_one(spark_spec(), one_day(long_setup_day(), ce=ce))
        t = r["trades"][0]
        self.assertEqual((t["side"], t["strike"], t["setup"], t["entry_time"], t["entry_from"]),
                         ("CE", 25000, "09:30", "09:30", "open"))
        self.assertEqual((t["exit_time"], t["exit"], t["result"], t["pnl"]), ("09:35", 120.0, "Target", 2600.0))
        self.assertEqual(t["stop"], 25005.0)

    def test_index_stop_sells_at_that_minutes_close_and_beats_a_target_in_the_same_minute(self):
        idx = long_setup_day()
        set_bar(idx, 18, l=25004)
        ce = option_bars(100)
        set_bar(ce, 18, h=125, c=95)
        r = self.run_one(spark_spec(), one_day(idx, ce=ce))
        t = r["trades"][0]
        self.assertEqual((t["exit_time"], t["exit"], t["result"], t["pnl"]), ("09:33", 95.0, "Stop", -650.0))
        # the 09:30 candle then breaks down (low 25004, high 25007): a PE setup, but no PE in the data
        self.assertEqual(r["skipped"]["by_reason"], {"strike not in data": 1})

    def test_premium_stop_fills_at_the_open_when_it_gaps_through(self):
        ce = option_bars(100)
        set_bar(ce, 17, o=85, l=84, c=86)
        r = self.run_one(spark_spec(target={"premium_points": 20}, stop={"premium_points": 10}),
                         one_day(long_setup_day(), ce=ce))
        t = r["trades"][0]
        self.assertEqual((t["exit_time"], t["exit"], t["result"]), ("09:32", 85.0, "Stop"))

    def test_square_off_at_the_minute_before(self):
        ce = option_bars(100)
        ce[100:, 3] = 110.0
        r = self.run_one(spark_spec(target=None, stop=None), one_day(long_setup_day(), ce=ce))
        t = r["trades"][0]
        self.assertEqual((t["exit_time"], t["exit"], t["result"]), ("15:14", 110.0, "15:15 close"))

    def test_premium_trail_only_tightens(self):
        ce = option_bars(100)
        set_bar(ce, 20, h=130, c=128)
        ce[21:, :] = 125.0
        set_bar(ce, 25, o=124, l=119, c=119)
        r = self.run_one(spark_spec(trail={"premium_points": 10}), one_day(long_setup_day(), ce=ce))
        t = r["trades"][0]
        self.assertEqual((t["exit_time"], t["exit"], t["result"]), ("09:40", 120.0, "Trail"))

    def test_time_exit(self):
        r = self.run_one(spark_spec(max_minutes=5), one_day(long_setup_day(), ce=option_bars(100)))
        t = r["trades"][0]
        self.assertEqual((t["exit_time"], t["result"]), ("09:34", "Time"))

    def test_entry_falls_back_to_the_last_close_and_skips_without_one(self):
        ce = option_bars(100)
        ce[15, 0] = np.nan
        ce[14, 3] = 99.0
        t = self.run_one(spark_spec(), one_day(long_setup_day(), ce=ce))["trades"][0]
        self.assertEqual((t["entry"], t["entry_from"]), (99.0, "last close"))
        ce[:16] = np.nan
        r = self.run_one(spark_spec(), one_day(long_setup_day(), ce=ce))
        self.assertEqual(r["summary"]["trades"], 0)
        self.assertEqual(r["skipped"]["by_reason"], {"no option price": 1})

    def test_itm_steps_move_the_strike(self):
        spec = spark_spec()
        spec["trade"]["strike"]["itm_steps"] = 1
        r = self.run_one(spec, one_day(long_setup_day(), ce=option_bars(100), strike=24900.0))
        self.assertEqual(r["trades"][0]["strike"], 24900)

    def test_break_entry_takes_the_side_that_closed_further_beyond(self):
        idx = flat(25010)
        set_bar(idx, 7, h=25020)
        set_bar(idx, 12, l=25000)
        set_bar(idx, 30, h=25025, l=24990, c=25022)
        ce = option_bars(100)
        set_bar(ce, 30, c=104)
        spec = {"underlying": "NIFTY", "timeframe": 5, "setup": {"long": ["time == 930"], "short": ["time == 930"]},
                "entry": {"when": "break", "valid_for": "day",
                          "level": {"long": 'window("09:20", "09:30").high', "short": 'window("09:20", "09:30").low'}},
                "trade": {"strike": {"round_to": 100}}, "limits": {"max_trades_per_day": 1}}
        r = self.run_one(spec, one_day(idx, ce=ce, pe=option_bars(100)))
        self.assertEqual(r["summary"]["trades"], 1)
        t = r["trades"][0]
        self.assertEqual((t["side"], t["entry_time"], t["entry"], t["entry_from"]), ("CE", "09:46", 104.0, "break close"))

    def test_a_spec_with_errors_never_runs(self):
        with self.assertRaises(LabRunError):
            run({"underlying": "NIFTY"}, one_day(long_setup_day()), DAY, DAY)

    def test_day_limits(self):
        book = DayBook({"max_trades_per_day": None, "max_losses_per_day": 2, "day_loss": 1000, "day_profit": None})
        book.done = [(20, -400.0), (40, -700.0)]
        self.assertTrue(book.allows(40))       # the second loss is not closed yet at 40
        self.assertFalse(book.allows(41))

    def test_stt_by_date(self):
        self.assertEqual((stt_on("2023-01-02"), stt_on("2024-05-01"), stt_on("2025-01-01"), stt_on("2026-05-01")),
                         (0.05, 0.0625, 0.1, 0.15))


class ReportTests(unittest.TestCase):
    def test_summary_and_account(self):
        trades = [{"day": "2026-01-01", "pnl": 2600.0, "charges": 80.0, "entry": 100.0, "entry_time": "09:30"},
                  {"day": "2026-01-02", "pnl": -1300.0, "charges": 70.0, "entry": 260.0, "entry_time": "09:40"}]
        s = summary(trades)
        self.assertEqual((s["trades"], s["net"], s["charges"], s["net_after_charges"], s["win_rate"]),
                         (2, 1300, 150, 1150, 50.0))
        self.assertEqual(s["break_even_win_rate"], 33.3)
        a = account(trades, 30000, 130)
        self.assertEqual(a["cannot_pay_from"], {"day": "2026-01-02", "time": "09:40", "balance": 32520, "needed": 33800})
        self.assertEqual(a["end_after_charges"], 31150)


class ToolTests(unittest.TestCase):
    def test_check_answers_one_json_object(self):
        from tools import lab_tool
        out = io.StringIO()
        with mock.patch("sys.stdin", io.StringIO(json.dumps({"spec": spark_spec()}))), redirect_stdout(out):
            code = lab_tool.main(["check"])
        self.assertEqual(code, 0)
        answer = json.loads(out.getvalue())
        self.assertTrue(answer["ok"])
        self.assertEqual(answer["spec"]["trade"]["lots"], 2)
        self.assertTrue(answer["words"])

    def test_parse_checks_the_models_draft(self):
        from backtest.lab.parse import parse_text

        class Answer:
            model = "fake"
            data = {"spec": {"underlying": "NIFTY", "setup": {"long": ["c0.hihg > c1.high"]}},
                    "assumptions": ["lots not given: 1"]}

        class Client:
            def ask(self, *_a, **_k):
                return Answer()

        out = parse_text("candle 2 breaks candle 1 high, buy CE", client=Client())
        self.assertEqual(out["assumptions"], ["lots not given: 1"])
        self.assertTrue(any("c0.hihg" in e for e in out["errors"]))


RESEARCH = os.environ.get("LAB_RESEARCH_DIR", "")   # the folder holding the Spark study folders; unset: skipped


@unittest.skipUnless(os.path.exists(os.path.join(RESEARCH, "spark-3candle-2026-12-06", "data", "NIFTY_open.npz")),
                     "the Spark research files are not on this machine")
class SparkReproductionTests(unittest.TestCase):
    """The 6 Dec 2026 study (report3, report5) trade for trade, on both of its periods.

    The 10-point premium stop (report4) is held to 99.8%: the research files store prices as float32, so its stop,
    entry - 10, sat a hair below a low that touched it exactly (16.9 - 10 = 6.8999996 against a low of 6.9), and the
    study let the trade run a minute longer. This engine compares prices in 0.01 and takes that stop.
    """

    @classmethod
    def setUpClass(cls):
        from backtest.lab.data import NpzSource
        cls.src = NpzSource(os.path.join(RESEARCH, "spark-hunt-2026-11-30", "data", "NIFTY.npz"),
                            os.path.join(RESEARCH, "spark-3candle-2026-12-06", "data", "NIFTY_open.npz"))

    def compare(self, name, spec, period):
        lo, hi = {"year": ("2025-12-04", "2026-11-27"), "check_2020_2025": ("2020-08-17", "2025-12-03")}[period]
        r = run(spec, self.src, lo, hi)
        with open(os.path.join(RESEARCH, "spark-3candle-2026-12-06", "results", f"{name}-{period}.csv")) as f:
            old = list(csv.DictReader(f))
        mine = {(a["day"], a["entry_time"], a["side"], a["strike"], a["exit_time"], round(a["pnl"], 2)) for a in r["trades"]}
        theirs = {(b["day"], b["entry_t"], b["side"], int(b["strike"]), b["exit_t"], round(float(b["pnl"]), 2)) for b in old}
        return r, old, mine, theirs

    def test_three_candle_and_no_stop_trade_for_trade(self):
        for name, spec in (("three_candle", spark_spec()),
                           ("three_candle_nosl", spark_spec(target={"premium_points": 20}, stop=None))):
            for period in ("year", "check_2020_2025"):
                with self.subTest(name=name, period=period):
                    r, old, mine, theirs = self.compare(name, spec, period)
                    self.assertEqual(len(r["trades"]), len(old))
                    self.assertEqual(mine, theirs)

    def test_ten_point_stop_within_float32_touches(self):
        spec = spark_spec(target={"premium_points": 20}, stop={"premium_points": 10})
        r, old, mine, theirs = self.compare("three_candle_sl10", spec, "year")
        self.assertGreaterEqual(len(mine & theirs), 0.998 * len(old))
        self.assertLess(abs(r["summary"]["net"] - sum(float(b["pnl"]) for b in old)), 0.01 * abs(r["summary"]["net"]))


if __name__ == "__main__":
    unittest.main()
