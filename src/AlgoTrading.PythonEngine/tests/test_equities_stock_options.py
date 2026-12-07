"""
Stock option history (D3): the request names the stock option series exactly,
rows outside the window or the session are dropped, a finished window is not
fetched again, a changed security id fetches it again, and an expired token
stops the run instead of recording errors.
"""

import os
import tempfile
import unittest
from datetime import date, datetime, timezone

from research.equities import stock_options as so
from research.equities.intraday import AuthError, Pacer


def stamp(ist: str) -> int:
    dt = datetime.fromisoformat(ist + "+05:30")
    return int(dt.astimezone(timezone.utc).timestamp())


def payload(side="ce", stamps=("2025-03-03 09:15", "2025-03-03 09:20")):
    ts = [stamp(s) for s in stamps]
    block = {"timestamp": ts, "open": [10.0] * len(ts), "high": [11.0] * len(ts), "low": [9.5] * len(ts),
             "close": [10.5] * len(ts), "iv": [22.0] * len(ts), "volume": [500] * len(ts), "oi": [1000] * len(ts),
             "strike": [1200.0] * len(ts), "spot": [1199.6] * len(ts)}
    return {"data": {"ce": block if side == "ce" else None, "pe": block if side == "pe" else None}}


MON, TUE = date(2025, 3, 3), date(2025, 3, 4)


class RequestTests(unittest.TestCase):
    def test_body_names_the_monthly_stock_option_series_over_two_days_with_to_date_inclusive(self):
        body = so.request_body(so.Series("RELIANCE", "2885", MON, TUE, "PE", -3))
        self.assertEqual(("NSE_FNO", "OPTSTK", "MONTH", 1, 2885), (body["exchangeSegment"], body["instrument"],
                                                                   body["expiryFlag"], body["expiryCode"],
                                                                   body["securityId"]))
        # Dhan answered 3 Nov to 4 Nov 2025 with both days' bars, and refused three days (DH-905).
        self.assertEqual(("ATM-3", "PUT", "2025-03-03", "2025-03-04"),
                         (body["strike"], body["drvOptionType"], body["fromDate"], body["toDate"]))
        self.assertEqual("ATM", so.strike_argument(0))
        self.assertEqual("ATM+2", so.strike_argument(2))
        self.assertEqual(("2024-12-01", "2024-12-31"), tuple(d.isoformat() for d in so.month_bounds("2024-12")))

    def test_a_window_longer_than_two_days_is_never_asked(self):
        with self.assertRaises(ValueError):
            so.request_body(so.Series("RELIANCE", "2885", MON, date(2025, 3, 5), "CE", 0))
        with self.assertRaises(ValueError):
            so.request_body(so.Series("RELIANCE", "2885", TUE, MON, "CE", 0))

    def test_windows_pair_consecutive_weekdays_and_leave_friday_alone(self):
        # March 2025: Sat 1, Sun 2, then Mon 3 .. Mon 31.
        w = so.windows("2025-03")
        self.assertEqual((MON, TUE), w[0])
        self.assertEqual((date(2025, 3, 5), date(2025, 3, 6)), w[1])
        self.assertEqual((date(2025, 3, 7), date(2025, 3, 7)), w[2])
        self.assertEqual((date(2025, 3, 31), date(2025, 3, 31)), w[-1])
        self.assertTrue(all((b - a).days <= 1 for a, b in w))
        self.assertEqual(21, sum((b - a).days + 1 for a, b in w))          # every weekday once
        # A holiday on Tue 4 Mar leaves Mon alone and pairs Wed with Thu.
        w = so.windows("2025-03", is_trading_day=lambda d: d.weekday() < 5 and d != TUE)
        self.assertEqual([(MON, MON), (date(2025, 3, 5), date(2025, 3, 6))], w[:2])

    def test_parse_keeps_the_window_and_the_session_only(self):
        s = so.Series("RELIANCE", "2885", MON, TUE, "CE", 0)
        rows = so.parse(payload(stamps=("2025-02-28 15:25", "2025-03-03 09:10", "2025-03-03 09:15", "2025-03-04 15:25",
                                        "2025-03-04 15:30", "2025-03-05 09:15")), s)
        self.assertEqual(["2025-03-03 09:15", "2025-03-04 15:25"], [r["bar_start_ist"] for r in rows])
        self.assertEqual((1200.0, 1199.6, 22.0), (rows[0]["strike"], rows[0]["spot"], rows[0]["iv"]))
        # A CALL request answers "ce" with "pe" null: asking the PE block of it finds nothing.
        self.assertEqual([], so.parse(payload(side="ce"), so.Series("RELIANCE", "2885", MON, TUE, "PE", 0)))

    def test_plan_is_month_by_month_window_by_window_and_has_no_duplicates(self):
        series = so.plan([("B", "2", "2025-02"), ("A", "1", "2025-03"), ("B", "2", "2025-02")], offsets=(0, 1))
        # February 2025: 20 weekdays in 12 windows; March: 21 in 13. Four series a window.
        self.assertEqual((12 + 13) * 4, len(series))
        self.assertEqual(["2025-02"] * 48 + ["2025-03"] * 52, [s.month for s in series])
        self.assertEqual(len(series), len({s.key for s in series}))


class PosterTests(unittest.TestCase):
    def test_the_poster_asks_the_rolling_option_endpoint_not_the_stock_bars_one(self):
        # Found on the first trial: posting these bodies to charts/intraday answers 200 with empty
        # arrays, which read as "no bars" and marked every series finished.
        from unittest import mock
        import requests
        seen = []

        class Response:
            status_code = 200

            def json(self):
                return {}

        def fake_post(self, url, json=None, timeout=None):
            seen.append(url)
            return Response()

        with mock.patch.dict(os.environ, {"DHAN_CLIENT_ID": "1", "DHAN_ACCESS_TOKEN": "t"}), \
                mock.patch.object(requests.Session, "post", fake_post):
            so.dhan_poster()({"x": 1})
        self.assertEqual([so.URL], seen)
        self.assertTrue(so.URL.endswith("/charts/rollingoption"))


class DownloadTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp()
        self.calls = []

    def post(self, body):
        self.calls.append(body)
        side = "ce" if body["drvOptionType"] == "CALL" else "pe"
        return 200, payload(side=side)

    def test_finished_windows_are_not_fetched_again_but_a_new_id_is(self):
        pacer = Pacer(spacing=0, sleep=lambda _: None)
        series = [s for s in so.plan([("RELIANCE", "2885", "2025-03")], offsets=(0,)) if s.start == MON]
        counts = so.download(self.root, series, self.post, pacer, log=lambda _: None)
        self.assertEqual(2, counts["ok"])
        self.assertTrue(os.path.exists(so.series_path(self.root, series[0])))
        self.assertTrue(so.series_path(self.root, series[0]).endswith("RELIANCE/2025-03/CE_+0_03.csv.gz"))
        self.calls.clear()
        so.download(self.root, series, self.post, pacer, log=lambda _: None)
        self.assertEqual([], self.calls)
        so.download(self.root, [so.Series("RELIANCE", "9999", s.start, s.end, s.option_type, s.offset) for s in series],
                    self.post, pacer, log=lambda _: None)
        self.assertEqual(2, len(self.calls))

    def test_a_manifest_of_the_month_per_request_layout_counts_nothing_as_finished(self):
        os.makedirs(self.root, exist_ok=True)
        with open(os.path.join(self.root, "manifest.jsonl"), "w") as fh:
            fh.write('{"symbol": "RELIANCE", "security_id": "2885", "month": "2025-03", "option_type": "CE", "offset": 0, '
                     '"status": "empty", "http": 200, "rows": 0, "detail": "no bars in the month", '
                     '"fetched_utc": "2026-09-17T00:00:00+00:00"}\n')
        series = [s for s in so.plan([("RELIANCE", "2885", "2025-03")], offsets=(0,)) if s.start == MON]
        so.download(self.root, series, self.post, Pacer(spacing=0, sleep=lambda _: None), log=lambda _: None)
        self.assertEqual(2, len(self.calls))

    def test_an_expired_token_stops_the_run(self):
        series = so.plan([("RELIANCE", "2885", "2025-03")], offsets=(0,))
        with self.assertRaises(AuthError):
            so.download(self.root, series, lambda body: (401, {"errorCode": "DH-901"}),
                        Pacer(spacing=0, sleep=lambda _: None), log=lambda _: None)

    def test_the_time_limit_stops_before_the_next_request(self):
        series = so.plan([("RELIANCE", "2885", "2025-03")], offsets=(0, 1))
        counts = so.download(self.root, series, self.post, Pacer(spacing=0, sleep=lambda _: None),
                             stop_at=lambda: len(self.calls) >= 1, log=lambda _: None)
        self.assertEqual(1, len(self.calls))
        self.assertEqual(1, counts.get("stopped"))


if __name__ == "__main__":
    unittest.main()
