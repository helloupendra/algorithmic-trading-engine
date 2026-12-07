"""
Index history (D0): candle and option requests go to their own endpoints with the
right segment and instrument, option jobs run in two-day windows, parsing keeps the
window and the session, finished jobs are skipped, and an expired token stops the
run.
"""

import os
import tempfile
import unittest
from datetime import date, datetime, timezone

from research import index_history as ih
from research.equities.intraday import AuthError, Pacer


def stamp(ist):
    return int(datetime.fromisoformat(ist + "+05:30").astimezone(timezone.utc).timestamp())


def block(stamps, extra=()):
    ts = [stamp(s) for s in stamps]
    b = {"timestamp": ts, "open": [1.0] * len(ts), "high": [2.0] * len(ts), "low": [0.5] * len(ts),
         "close": [1.5] * len(ts), "volume": [10] * len(ts)}
    for col in extra:
        b[col] = [7.0] * len(ts)
    return b


class RequestTests(unittest.TestCase):
    def test_candles_and_options_use_their_own_endpoints(self):
        c = ih.candle_jobs(["NIFTY"], ["5"], date(2020, 8, 1), date(2020, 12, 31))
        url, body = ih.request(c[0])
        self.assertEqual(ih.CANDLES_URL, url)
        self.assertEqual(("13", "IDX_I", "INDEX", "5"), (body["securityId"], body["exchangeSegment"], body["instrument"],
                                                          body["interval"]))
        self.assertEqual(2, len(c))                                  # 90-day windows
        url, body = ih.request(ih.Job("options", "SENSEX", "51", "1", date(2024, 3, 4), date(2024, 3, 5), "PE", -5))
        self.assertEqual(ih.OPTIONS_URL, url)
        self.assertEqual(("BSE_FNO", "OPTIDX", "WEEK", 1, "ATM-5", "PUT", 51),
                         (body["exchangeSegment"], body["instrument"], body["expiryFlag"], body["expiryCode"],
                          body["strike"], body["drvOptionType"], body["securityId"]))
        self.assertEqual(("2024-03-04", "2024-03-05"), (body["fromDate"], body["toDate"]))   # toDate inclusive
        with self.assertRaises(ValueError):
            ih.request(ih.Job("options", "INDIAVIX", "21", "1", date(2024, 3, 4), date(2024, 3, 5), "CE", 0))
        with self.assertRaises(ValueError):                         # Dhan refuses a third day (DH-905)
            ih.request(ih.Job("options", "NIFTY", "13", "1", date(2024, 3, 4), date(2024, 3, 6), "CE", 0))

    def test_option_jobs_go_in_two_day_windows_inside_each_month(self):
        # Fri 28 Aug 2020 .. Tue 8 Sep 2020: Fri alone, Mon 31 Aug alone (the month ends),
        # then Tue 1 + Wed 2, Thu 3 + Fri 4, Mon 7 + Tue 8.
        self.assertEqual([(date(2020, 8, 28), date(2020, 8, 28)), (date(2020, 8, 31), date(2020, 8, 31)),
                          (date(2020, 9, 1), date(2020, 9, 2)), (date(2020, 9, 3), date(2020, 9, 4)),
                          (date(2020, 9, 7), date(2020, 9, 8))],
                         ih.option_windows(date(2020, 8, 28), date(2020, 9, 8)))
        jobs = ih.option_jobs(["NIFTY", "BANKNIFTY"], date(2020, 8, 28), date(2020, 9, 8), offsets=(0,))
        self.assertEqual(5 * 2 * 2, len(jobs))
        self.assertEqual([date(2020, 8, 28)] * 4, [j.lo for j in jobs[:4]])
        self.assertEqual(date(2020, 9, 8), jobs[-1].hi)
        self.assertTrue(all((j.hi - j.lo).days <= 1 for j in jobs))

    def test_offsets_parse_ranges_and_stay_within_dhan_limits(self):
        self.assertEqual([-10, -9, -8, -7, -6, 6, 7, 8, 9, 10], ih.parse_offsets("-10:-6, 6:10"))
        self.assertEqual(list(range(-5, 6)), ih.parse_offsets("-5:5"))
        self.assertEqual([0, 3], ih.parse_offsets("3,0,3"))
        jobs = ih.option_jobs(["NIFTY"], date(2024, 3, 4), date(2024, 3, 5), ih.parse_offsets("6:7"))
        self.assertEqual(["ATM+6", "ATM+7"] * 2, [ih.request(j)[1]["strike"] for j in jobs])
        self.assertTrue(ih.path_of("/r", jobs[0]).endswith("NIFTY/2024-03/CE_+6_04.csv.gz"))
        with self.assertRaises(ValueError):
            ih.parse_offsets("-11:-6")

    def test_parse_keeps_window_and_session(self):
        job = ih.Job("candles", "NIFTY", "13", "5", date(2020, 9, 1), date(2020, 9, 30))
        rows = ih.parse(job, block(["2020-08-31 15:25", "2020-09-01 09:10", "2020-09-01 09:15", "2020-09-30 15:25"]))
        self.assertEqual(["2020-09-01 09:15", "2020-09-30 15:25"], [r["bar_start_ist"] for r in rows])
        opt = ih.Job("options", "NIFTY", "13", "1", date(2020, 9, 1), date(2020, 9, 2), "CE", 0)
        rows = ih.parse(opt, {"data": {"ce": block(["2020-09-01 09:15"], extra=("iv", "oi", "strike", "spot")), "pe": None}})
        self.assertEqual((7.0, 7.0), (rows[0]["strike"], rows[0]["spot"]))


class RunTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp()
        self.calls = []

    def post(self, url, body):
        self.calls.append(url)
        if url == ih.CANDLES_URL:
            return 200, block(["2020-09-01 09:15"])
        return 200, {"data": {"ce": block(["2020-09-01 09:15"], extra=("iv", "oi", "strike", "spot")), "pe": None}}

    def test_finished_jobs_are_skipped_and_empties_are_final(self):
        jobs = [ih.Job("candles", "NIFTY", "13", "5", date(2020, 9, 1), date(2020, 9, 30)),
                ih.Job("options", "NIFTY", "13", "1", date(2020, 9, 1), date(2020, 9, 2), "CE", 0),
                ih.Job("options", "NIFTY", "13", "1", date(2020, 9, 1), date(2020, 9, 2), "PE", 0)]
        counts = ih.run(self.root, jobs, self.post, Pacer(spacing=0, sleep=lambda _: None), log=lambda _: None)
        self.assertEqual({"ok": 2, "empty": 1, "error": 0, "skipped": 0}, counts)
        self.assertTrue(os.path.exists(ih.path_of(self.root, jobs[1])))
        self.calls.clear()
        counts = ih.run(self.root, jobs, self.post, Pacer(spacing=0, sleep=lambda _: None), log=lambda _: None)
        self.assertEqual([], self.calls)
        self.assertEqual(3, counts["skipped"])

    def test_a_month_jobs_manifest_line_never_answers_for_a_two_day_window(self):
        month = ih.Job("options", "NIFTY", "13", "1", date(2020, 9, 1), date(2020, 9, 30), "PE", 0)
        manifest = ih.Manifest(self.root)
        manifest.add(month, "empty", 200, 0, "no bars")
        window = ih.Job("options", "NIFTY", "13", "1", date(2020, 9, 1), date(2020, 9, 2), "PE", 0)
        self.assertFalse(ih.Manifest(self.root).done(window))
        self.assertTrue(ih.Manifest(self.root).done(month))

    def test_expired_token_stops(self):
        jobs = ih.candle_jobs(["NIFTY"], ["5"], date(2020, 9, 1), date(2020, 9, 30))
        with self.assertRaises(AuthError):
            ih.run(self.root, jobs, lambda url, body: (401, {}), Pacer(spacing=0, sleep=lambda _: None), log=lambda _: None)


if __name__ == "__main__":
    unittest.main()
