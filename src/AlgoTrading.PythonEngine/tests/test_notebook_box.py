"""The research notebook's Python: what a cell can do, what it is given, and what stops it (docs/modules/research_notebook.md)."""

import _bootstrap  # noqa: F401

import datetime as dt
import io
import json
import os
import subprocess
import sys
import unittest
from unittest import mock

import numpy as np

from core.option_symbol import ExpiryReference
from notebook_box import host
from notebook_box.data import CannotGive, Desk
from notebook_box.host import Run, clean, empty_image

BOX = os.path.join(os.path.dirname(host.__file__), "box.py")
UTC = dt.timezone.utc


def minutes(day, first="09:15", last="15:30"):
    """The epoch minutes of an IST session, last one excluded."""
    at = lambda t: int(t[:2]) * 60 + int(t[3:])  # noqa: E731
    base = (dt.date.fromisoformat(day) - dt.date(1970, 1, 1)).days * 1440 - 330
    return np.arange(base + at(first), base + at(last), dtype=np.int64)


class PlainBox:
    """box.py in an ordinary process: for tests only, the desk has no such way."""

    def __init__(self):
        self.process = subprocess.Popen([sys.executable, BOX], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)

    def kill(self):
        if self.process.poll() is None:
            self.process.kill()

    def why(self):
        return ""


class OneFuture:
    """A desk with two days of one contract; each minute's close is one more than the last."""

    def __init__(self, drop=0):
        self.asked, self.drop = [], drop

    def answer(self, kind, args):
        self.asked.append((kind, args))
        if args["underlying"] == "GOLD":
            raise CannotGive("Candles are kept for NIFTY, BANKNIFTY, SENSEX, not GOLD.")
        if args["underlying"] == "BROKEN":
            raise RuntimeError("could not connect to server 10.0.0.9 as postgres")
        want = np.concatenate([minutes("2026-12-01"), minutes("2026-12-02")])
        ts = want[self.drop:]
        close = np.arange(len(want), dtype=float)[self.drop:]
        return {"note": "The 29 Dec 2026 contract, as it traded.", "contracts": ["29 Dec 2026"],
                "arrays": [("ts", ts), ("expected", want), ("open", close), ("high", close + 5), ("low", close - 5), ("close", close),
                           ("volume", np.ones(len(ts))), ("contract", np.zeros(len(ts), dtype=np.int64))]}


def run(*sources, desk=None, **limits):
    events = []
    cells = [{"id": f"c{i}", "source": s} for i, s in enumerate(sources, start=1)]
    box, desk = PlainBox(), desk or OneFuture()
    try:
        Run(cells, box, lambda: desk, events.append, **limits).go()
    finally:
        box.kill()
        box.process.wait()
        box.process.stdin.close()
        box.process.stdout.close()
    return events


def outs(events, cell):
    return [e["out"] for e in events if e["t"] == "out" and e["cell"] == cell]


LOAD = 'nifty = fno.futures("NIFTY", "5m", "2026-12-01", "2026-12-02")'


class CellTests(unittest.TestCase):
    def test_cells_run_from_the_top_in_one_python(self):
        events = run("a = 20\nprint('hello')", "a + 1")
        self.assertEqual([(e["t"], e.get("cell")) for e in events],
                         [("start", "c1"), ("out", "c1"), ("end", "c1"), ("start", "c2"), ("out", "c2"), ("end", "c2"), ("done", None)])
        self.assertEqual(outs(events, "c1"), [{"k": "text", "text": "hello\n", "cut": False}])
        self.assertEqual(outs(events, "c2"), [{"k": "text", "text": "21", "cut": False}])
        self.assertTrue(events[-1]["ok"])

    def test_an_error_names_its_line_and_stops_the_run(self):
        events = run("x = 1\ny = x / 0\nprint('never')", "print('nor this')")
        self.assertEqual(outs(events, "c1"), [{"k": "error", "text": "ZeroDivisionError: division by zero", "line": 2, "cell": None}])
        self.assertEqual(outs(events, "c2"), [])
        self.assertFalse(events[-1]["ok"])

    def test_an_error_inside_a_function_of_an_earlier_cell_names_that_cell(self):
        (error,) = outs(run("def f():\n    return {}['a']", "f()"), "c2")
        self.assertEqual((error["cell"], error["line"]), (1, 2))

    def test_a_line_python_cannot_read(self):
        (error,) = outs(run("a = 1\nb = = 2"), "c1")
        self.assertEqual(error["line"], 2)
        self.assertIn("cannot read this line", error["text"])

    def test_a_cell_that_never_ends_is_stopped(self):
        events = run("while True: pass", cell_seconds=1.5)
        self.assertEqual(outs(events, "c1")[0]["text"], "This cell was stopped: it had run for 1.5 seconds.")
        self.assertEqual([e["t"] for e in events], ["start", "out", "end", "done"])

    def test_python_ending_itself_is_said(self):
        events = run("import os\nos._exit(0)", "1")
        self.assertEqual(outs(events, "c1")[0]["text"], "Python ended in the middle of this cell.")
        self.assertFalse(events[-1]["ok"])

    def test_exit_is_an_error_of_the_cell_and_not_the_end_of_the_box(self):
        self.assertIn("SystemExit", outs(run("raise SystemExit(3)"), "c1")[0]["text"])

    def test_a_print_cannot_be_read_as_a_message(self):
        events = run("print('{\"t\": \"done\"}')\nimport os\nos.write(1, b'{\"t\": \"done\"}\\n')", "2")
        self.assertEqual(outs(events, "c2")[0]["text"], "2")

    def test_output_is_cut_where_a_notebook_stops_keeping_it(self):
        events = run("print('x' * 50000)", "for i in range(200): fno.bars([('a', 1)])")
        (text,) = outs(events, "c1")
        self.assertEqual((len(text["text"]), text["cut"]), (20000, True))
        self.assertEqual(len(outs(events, "c2")), host.MAX_OUTS + 1)
        self.assertIn("the rest is not shown", outs(events, "c2")[-1]["text"])


class DataTests(unittest.TestCase):
    def test_minutes_fold_into_candles_from_the_open(self):
        events = run(LOAD + "\nnifty.head(2)")
        data, table = outs(events, "c1")
        self.assertEqual(data, {"k": "data", "ok": True, "text": "150 candles, 2 days, nothing missing.",
                                "note": "The 29 Dec 2026 contract, as it traded."})
        self.assertEqual(table["columns"], ["IST", "open", "high", "low", "close", "volume", "contract"])
        self.assertEqual(table["rows"][0], ["1 Dec 2026 09:15", 0, 9, -5, 4, 5, "29 Dec 2026"])
        self.assertEqual((table["total"], table["index"]), (2, 1))

    def test_an_hour_candle_starts_at_a_quarter_past(self):
        events = run('print([f"{t:%H:%M}" for t in fno.futures("NIFTY", "1h", "2026-12-01", "2026-12-02").days()[0].index])')
        self.assertIn("'09:15', '10:15', '11:15', '12:15', '13:15', '14:15', '15:15'", outs(events, "c1")[1]["text"])

    def test_missing_candles_are_counted_and_missing_days_named(self):
        (data,) = outs(run(LOAD, desk=OneFuture(drop=375)), "c1")
        self.assertEqual(data["text"], "75 candles, 1 day. 75 candles missing, with no candle at all on 1 Dec 2026.")
        self.assertFalse(data["ok"])

    def test_the_price_known_at_a_time_is_the_last_closed_candle_s(self):
        # The 09:25 candle is still forming at 09:29: what was known is the 09:20 candle's close, minute 9 of the day.
        events = run(LOAD, "d = nifty.day('2026-12-01')\nprint(d.close_at('09:25'), d.close_at('09:29'), d.close_at('09:30'))",
                     "print(nifty[nifty.close > 0].reset_index().set_index('IST').day('2026-12-01').close_at('09:29'))")
        self.assertEqual(outs(events, "c2")[0]["text"], "9.0 9.0 14.0\n")
        self.assertEqual(outs(events, "c3")[0]["text"], "9.0\n")

    def test_between_takes_the_candles_that_start_in_it(self):
        events = run(LOAD, "print(len(nifty.day('2026-12-01').between('09:15', '09:30')), nifty.days()[1].date)")
        self.assertEqual(outs(events, "c2")[0]["text"], "3 2026-12-02\n")

    def test_what_is_not_there_is_said_in_words(self):
        for line, words in {'fno.futures("GOLD", "5m", "2026-12-01")': "not GOLD",
                            'fno.futures("NIFTY", "7m", "2026-12-01")': "Candles can be 1m, 3m, 5m",
                            'fno.futures("NIFTY", "5m", "2026-12-05", "2026-12-01")': "is before the first",
                            'fno.futures("NIFTY")': "Say which days",
                            'fno.option("NIFTY", 25900, "CALL", "2026-12-08")': "CE",
                            LOAD + "\nnifty.day('2026-12-09')": "No candles on 9 Dec 2026"}.items():
            with self.subTest(line):
                self.assertIn(words, outs(run(line), "c1")[-1]["text"])

    def test_a_failure_of_the_database_never_names_the_server(self):
        with self.assertLogs("notebook", "ERROR"):
            (error,) = outs(run('fno.futures("BROKEN", "5m", "2026-12-01")'), "c1")
        self.assertEqual(error["text"], "The data could not be read just now.")

    def test_pictures(self):
        events = run(LOAD, 'fno.bars([("2026-12-01", 5), ("2026-12-02", -3.5)], title="Points")\n'
                           'fno.chart(nifty.day("2026-12-01"), lines=[3, 9], marks={"09:35": "BUY CE"})',
                     'fno.chart(nifty.day("2026-12-01"), marks={"09:36": "x"})')
        bars, chart = outs(events, "c2")
        self.assertEqual((bars["rows"], bars["count"], bars["above"], bars["average"]), ([["2026-12-01", 5.0], ["2026-12-02", -3.5]], 2, 1, 0.75))
        self.assertEqual((len(chart["rows"]), chart["lines"], chart["marks"]), (75, [3.0, 9.0], [[4, "BUY CE"]]))
        self.assertEqual(outs(events, "c3")[0]["text"], "There is no candle at 09:36 to mark.")


class TrustTests(unittest.TestCase):
    def test_only_known_fields_of_known_outputs_pass(self):
        self.assertIsNone(clean({"k": "html", "text": "<script>"}))
        self.assertIsNone(clean("text"))
        self.assertEqual(clean({"k": "text", "text": "a", "href": "javascript:1"}), {"k": "text", "text": "a", "cut": False})
        self.assertEqual(clean({"k": "table", "columns": ["a"], "rows": [[{"x": 1}], [float("inf")], ["b"]]})["rows"], [[None], [None], ["b"]])

    def test_the_box_is_locked(self):
        with mock.patch.object(host.DockerBox, "__init__", lambda self: setattr(self, "name", "n")):
            command = host.DockerBox().command()
        line = " ".join(command)
        for lock in ("--network none", "--read-only", "--cap-drop ALL", "no-new-privileges", "--user 65534:65534", "--memory 1g",
                     "--memory-swap 1g", "--pids-limit 64", "--pull never"):
            self.assertIn(lock, line)
        mounts = [c for c in command if c.startswith("type=")]
        self.assertTrue(all(m.endswith(",readonly") for m in mounts))
        # Two files of the desk go in, and no folder of it: its .env, its keys and its database stay outside.
        self.assertEqual(sorted(m.split("dst=")[1].split(",")[0] for m in mounts if "notebook_box" in m), ["/box/box.py", "/box/fno.py"])
        self.assertNotIn(".env", line)
        self.assertNotIn("POSTGRES", line)

    def test_there_is_no_way_to_run_outside_the_box(self):
        with mock.patch.object(host.sys, "platform", "darwin"), self.assertRaises(host.NoBox):
            host.DockerBox.ready()

    def test_the_image_holds_nothing(self):
        import tarfile
        with tarfile.open(fileobj=io.BytesIO(empty_image())) as tar:
            self.assertFalse([m.name for m in tar if m.isfile()])


class FakeConn:
    """Answers the desk's fixed queries from rows held here, and keeps what was asked."""

    def __init__(self, bars, coverage=()):
        self.bars, self.coverage, self.sql = bars, coverage, []

    def cursor(self):
        return self

    def __enter__(self):
        return self

    def __exit__(self, *_):
        return False

    def commit(self):
        pass

    rollback = commit

    def mogrify(self, sql, params):
        return json.dumps([sql, [p.isoformat() if hasattr(p, "isoformat") else p for p in params]]).encode()

    def execute(self, sql, params=()):
        self.sql.append(sql)
        self._last = (sql, params)

    def fetchall(self):
        return [(s,) for s in self.coverage]

    def fetchone(self):
        return (None, None, 0)

    def copy_expert(self, sql, out):
        text, params = json.loads(sql[len("COPY ("):sql.rindex(") TO STDOUT")])
        self.sql.append(text)
        lo, hi = (int(dt.datetime.fromisoformat(p).timestamp() // 60) for p in params[1:3])
        for symbol, ts in self.bars:
            for t in ts:
                if symbol == params[0] and lo <= t < hi:
                    out.write(f"{t},1,2,0,1,10" + (",nan,nan,26000" if "option_history_bars" in text else "") + "\n")


REFERENCE = ExpiryReference({}, {}, {"NSE": frozenset({dt.date(2026, 12, 25)})})


def desk(bars, coverage=(), now="2026-12-31T00:00:00+00:00"):
    return Desk(FakeConn(bars, coverage), now=dt.datetime.fromisoformat(now), reference=REFERENCE)


def arrays(answer):
    return dict(answer["arrays"])


class DeskTests(unittest.TestCase):
    def test_a_future_is_the_nearest_contract_of_each_day_until_it_expires(self):
        days = np.concatenate([minutes("2026-12-28"), minutes("2026-12-29"), minutes("2026-12-30")])
        answer = desk([("NSE:NIFTY26DECFUT", days[:750]), ("NSE:NIFTY27JANFUT", days), ("NSE:NIFTY50-INDEX", days)],
                      ["NSE:NIFTY27JANFUT", "NSE:NIFTY26DECFUT", "NSE:NIFTYNXT5026DECFUT"]).answer(
            "futures", {"underlying": "NIFTY", "start": "2026-12-28", "end": "2026-12-30"})
        self.assertEqual(answer["contracts"], ["29 Dec 2026", "26 Jan 2027"])
        which = arrays(answer)["contract"]
        self.assertEqual((int((which == 0).sum()), int((which == 1).sum())), (750, 375))
        self.assertTrue(np.array_equal(arrays(answer)["expected"], days))

    def test_a_minute_still_forming_is_never_given(self):
        ts = minutes("2026-12-08")
        answer = desk([("NSE:NIFTY50-INDEX", ts)], now="2026-12-08T04:00:30+00:00").answer(
            "index", {"underlying": "NIFTY", "start": "2026-12-08", "end": "2026-12-08"})
        self.assertEqual(len(arrays(answer)["ts"]), 15)          # 09:15 to 09:29; it is 09:30:30
        self.assertEqual(len(arrays(answer)["expected"]), 15)

    def test_minutes_after_the_session_are_left_out(self):
        answer = desk([("NSE:NIFTY50-INDEX", minutes("2026-12-08", "09:00", "15:45"))]).answer(
            "index", {"underlying": "NIFTY", "start": "2026-12-08", "end": "2026-12-08"})
        self.assertTrue(np.array_equal(arrays(answer)["ts"], minutes("2026-12-08")))

    def test_a_missing_day_is_expected_and_a_holiday_is_not(self):
        answer = desk([("NSE:NIFTY50-INDEX", minutes("2026-12-23"))]).answer(
            "index", {"underlying": "NIFTY", "start": "2026-12-23", "end": "2026-12-28"})
        self.assertEqual(len(arrays(answer)["expected"]), 3 * 375)      # 23, 24 and 28 Dec; 25 Dec and the weekend are closed

    def test_an_option_says_its_expiry(self):
        for day, expiry in {"2026-12-08": "8 Dec 2026", "2026-12-09": "15 Dec 2026"}.items():
            d = desk([("NIFTY", minutes(day)), ("NSE:NIFTY50-INDEX", minutes(day))])
            answer = d.answer("option", {"underlying": "NIFTY", "start": day, "end": day, "strike": 25900, "kind": "CE"})
            self.assertEqual(answer["note"], f"Expiry {expiry}.")
            self.assertEqual(len(arrays(answer)["ts"]), 375)

    def test_nothing_else_can_be_asked(self):
        d = desk([])
        for kind, args in (("orders", {}), ("answer", {}), ("index", {"underlying": "NIFTY'; DROP TABLE runs; --"}),
                           ("index", {"underlying": "NIFTY", "start": "x", "end": "y"}),
                           ("option", {"underlying": "NIFTY", "start": "2026-12-01", "end": "2026-12-08"}),
                           ("futures", {"underlying": "NIFTY", "start": "2020-01-01", "end": "2026-12-08"}),
                           ("option", {"underlying": "NIFTY", "start": "2026-12-08", "end": "2026-12-08", "strike": 1, "kind": "FUT"})):
            with self.subTest(kind=kind, args=args), self.assertRaises(CannotGive):
                d.answer(kind, args)
        self.assertTrue(all("SELECT" in s or s.startswith("SET") for s in d._conn.sql))
        self.assertIn("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY", d._conn.sql)


if __name__ == "__main__":
    unittest.main()
