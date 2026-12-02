"""
Warm-up must not need a FYERS token when another connector has already filled
the platform's candle store.

On 2026-09-16 the Dhan feed carried the market from 09:15 — ticks, bars and
quotes all arriving — and Ghost still waited in broker-auth retries until the
owner signed in to FYERS at 09:36. These pin the order: local store first, the
broker only to fill a gap, and never a blocking wait when local bars exist.
"""

import unittest
from datetime import datetime, timedelta, timezone

from datetime import date

from core.warmup_source import (LIVE_WARMUP_BARS, WARMUP_DAYS, canonical_resolution, live_warmup_count,
                                 load_warmup_bars, local_bars, short_sessions, warmup_days_for, IST)


def rows(count, symbol="NSE:NIFTY50-INDEX", start="2026-09-15T03:45:00Z"):
    first = datetime.fromisoformat(start.replace("Z", "+00:00"))
    return [{
        "symbol": symbol, "timestampUtc": (first + timedelta(minutes=5 * i)).isoformat().replace("+00:00", "Z"),
        "open": 100.0 + i, "high": 101.0 + i, "low": 99.0 + i, "close": 100.5 + i, "volume": 1000 + i,
    } for i in range(count)]


class FakeApi:
    def __init__(self, stored=None, error=None):
        self.stored, self.error, self.calls = stored or [], error, []

    def get_local_history(self, symbol, resolution, from_date, to_date):
        self.calls.append((symbol, resolution, from_date, to_date))
        if self.error:
            raise self.error
        return self.stored


class FakeEngine:
    """A broker history client that answers, refuses, or returns nothing."""
    made = 0

    def __init__(self, bars=None, error=None):
        self.bars, self.error = bars, error

    def __call__(self):
        FakeEngine.made += 1
        return self

    def get_historical_bars(self, symbol, resolution, start_date, end_date):
        if self.error:
            raise self.error
        return self.bars or []


def broker_bars(count):
    from core.data_models import BarData
    first = datetime(2026, 9, 15, 3, 45, tzinfo=timezone.utc)
    return [BarData(symbol="NSE:NIFTY50-INDEX", resolution="5m", timestamp_start=first + timedelta(minutes=5 * i),
                    open=1.0, high=2.0, low=0.5, close=1.5, volume=10) for i in range(count)]


AUTH = Exception("API is not authenticated with Broker. Please login.")


class ResolutionTests(unittest.TestCase):
    def test_the_store_keys_candles_without_the_m(self):
        self.assertEqual("5", canonical_resolution("5m"))
        self.assertEqual("15", canonical_resolution("15"))
        self.assertEqual("D", canonical_resolution("d"))


class LocalBarTests(unittest.TestCase):
    def test_rows_become_bars_oldest_first(self):
        bars = local_bars(FakeApi(list(reversed(rows(3)))), "NSE:NIFTY50-INDEX", "5m", "2026-09-01", "2026-09-15")
        self.assertEqual(3, len(bars))
        self.assertEqual(sorted(b.timestamp_start for b in bars), [b.timestamp_start for b in bars])
        self.assertEqual("5m", bars[0].resolution)

    def test_a_broken_row_is_dropped_not_fatal(self):
        bad = rows(2) + [{"open": 1}]
        self.assertEqual(2, len(local_bars(FakeApi(bad), "X", "5m", "2026-09-01", "2026-09-15")))

    def test_an_unreachable_api_answers_with_nothing(self):
        self.assertEqual([], local_bars(FakeApi(error=RuntimeError("500")), "X", "5m", "a", "b"))


class LoadTests(unittest.TestCase):
    def setUp(self):
        FakeEngine.made = 0

    def load(self, api, engine, **kw):
        return load_warmup_bars(api=api, make_engine=engine, symbol="NSE:NIFTY50-INDEX", resolution="5m",
                                start_date="2026-09-01", end_date="2026-09-16", label="NIFTY",
                                log=lambda _: None, sleep=lambda _: None, **kw)

    def test_a_full_local_store_is_used_and_the_broker_is_never_called(self):
        engine = FakeEngine(error=AUTH)
        out = self.load(FakeApi(rows(80)), engine)
        self.assertEqual(("local store", 80), (out.source, len(out.bars)))
        self.assertEqual(0, FakeEngine.made)

    def test_an_expired_broker_token_no_longer_blocks_when_local_bars_exist(self):
        # The 16 Sep case: 21 minutes of retries replaced by one try.
        out = self.load(FakeApi(rows(20)), FakeEngine(error=AUTH))
        self.assertEqual("local store", out.source)
        self.assertEqual(20, len(out.bars))
        self.assertIn("rejected the token", out.detail)
        self.assertEqual(1, FakeEngine.made)

    def test_the_broker_fills_a_short_local_store(self):
        out = self.load(FakeApi(rows(10)), FakeEngine(bars=broker_bars(300)))
        self.assertEqual(("broker history", 300), (out.source, len(out.bars)))

    def test_with_nothing_local_the_broker_is_retried_while_someone_signs_in(self):
        out = self.load(FakeApi([]), FakeEngine(error=AUTH))
        self.assertEqual(("none", 0), (out.source, len(out.bars)))
        self.assertGreater(FakeEngine.made, 5)   # it waited for a sign-in
        self.assertIn("no bars", out.detail)

    def test_a_non_auth_failure_still_falls_back_to_local_bars(self):
        out = self.load(FakeApi(rows(12)), FakeEngine(error=RuntimeError("history API 500")))
        self.assertEqual(("local store", 12), (out.source, len(out.bars)))
        self.assertIn("broker failed", out.detail)


class WarmupSizeTest(unittest.TestCase):
    """How much a live warm-up loads and replays, from what the strategy says it needs."""

    class Needs:
        def __init__(self, bars):
            self.warmup_bars = bars

    def test_a_strategy_that_names_no_need_keeps_the_old_window(self):
        self.assertEqual(WARMUP_DAYS, warmup_days_for(object(), "5m"))
        self.assertEqual(LIVE_WARMUP_BARS, live_warmup_count(object()))

    def test_a_small_need_does_not_shrink_the_window(self):
        self.assertEqual(WARMUP_DAYS, warmup_days_for(self.Needs(150), "5m"))
        self.assertEqual(LIVE_WARMUP_BARS, live_warmup_count(self.Needs(150)))

    def test_trend_rider_gets_its_twelve_sessions(self):
        # Ten full sessions before today for its average range: 900 5-minute bars.
        # Cut at 500 it saw six and a half sessions and skipped every live day.
        from strategies.directional.trend_rider import TrendRiderStrategy
        strategy = TrendRiderStrategy()
        self.assertEqual(900, live_warmup_count(strategy))
        days = warmup_days_for(strategy, "5m")
        self.assertGreaterEqual(days * 5 / 7 - 2, 12)   # 12 sessions even with two holidays


def ist_rows(day, first_hm="09:15", count=75, high=100.0):
    """`count` 5-minute rows from `first_hm` IST on `day`, as the store answers them."""
    h, m = map(int, first_hm.split(":"))
    first = datetime.fromisoformat(f"{day}T{h:02d}:{m:02d}:00+05:30").astimezone(timezone.utc)
    return [{"symbol": "NSE:NIFTY50-INDEX",
             "timestampUtc": (first + timedelta(minutes=5 * i)).isoformat().replace("+00:00", "Z"),
             "open": 1.0, "high": high, "low": 0.5, "close": 1.0, "volume": 1} for i in range(count)]


def ist_bars(day, first_hm="09:15", count=75, high=100.0):
    from core.data_models import BarData
    return [BarData(symbol=r["symbol"], resolution="5m",
                    timestamp_start=datetime.fromisoformat(r["timestampUtc"].replace("Z", "+00:00")),
                    open=r["open"], high=r["high"], low=r["low"], close=r["close"], volume=1)
            for r in ist_rows(day, first_hm, count, high)]


class ShortSessionTests(unittest.TestCase):
    """
    17 Nov 2026: TrendRider V2 warmed up at 09:18 while the store held 16 Nov
    only from 13:49, and read yesterday's high as 25,291.1 instead of 25,337.6.
    A short earlier session is now filled from the broker before the strategy
    sees it, and said out loud when it cannot be.
    """

    def setUp(self):
        FakeEngine.made = 0

    def load(self, stored, engine):
        logs = []
        out = load_warmup_bars(api=FakeApi(stored), make_engine=engine, symbol="NSE:NIFTY50-INDEX", resolution="5m",
                               start_date="2026-11-01", end_date="2026-11-17", label="NIFTY",
                               log=logs.append, sleep=lambda _: None)
        return out, logs

    def test_a_short_yesterday_is_filled_from_the_broker_once(self):
        # 13 Nov whole; 16 Nov only from 13:50 (20 candles), its morning high missing.
        stored = ist_rows("2026-11-13") + ist_rows("2026-11-16", "13:50", 20, high=25291.1)
        broker = (ist_bars("2026-11-13", high=1.0) + ist_bars("2026-11-16", count=55, high=25337.6)
                  + ist_bars("2026-11-16", "13:50", 20, high=25291.1) + ist_bars("2026-11-17", count=1))
        out, logs = self.load(stored, FakeEngine(bars=broker))
        self.assertEqual(1, FakeEngine.made)
        self.assertEqual("local store + broker", out.source)
        nov16 = [b for b in out.bars if b.timestamp_start.date() == date(2026, 11, 16)]
        self.assertEqual(75, len(nov16))
        self.assertEqual(25337.6, max(b.high for b in nov16))
        # Only the short day is filled: 13 Nov keeps the store's own bars, today gets nothing from here.
        self.assertTrue(all(b.high == 100.0 for b in out.bars if b.timestamp_start.date() == date(2026, 11, 13)))
        self.assertFalse(any(b.timestamp_start.astimezone(IST).date() == date(2026, 11, 17) for b in out.bars))
        self.assertIn("16 Nov 20/75", logs[0])
        self.assertIn("+ 55 from the broker", out.detail)

    def test_a_refused_broker_keeps_the_store_and_says_the_levels_may_be_wrong(self):
        stored = ist_rows("2026-11-13") + ist_rows("2026-11-16", "13:50", 20)
        out, _ = self.load(stored, FakeEngine(error=AUTH))
        self.assertEqual(("local store", 95), (out.source, len(out.bars)))
        self.assertEqual(1, FakeEngine.made)   # one try, no wait for a sign-in
        self.assertIn("not filled", out.detail)
        self.assertIn("may be wrong", out.detail)

    def test_full_sessions_and_today_never_call_the_broker(self):
        stored = ist_rows("2026-11-13") + ist_rows("2026-11-16") + ist_rows("2026-11-17", count=2)
        out, logs = self.load(stored, FakeEngine(error=AUTH))
        self.assertEqual(0, FakeEngine.made)
        self.assertEqual(("local store", 152), (out.source, len(out.bars)))
        self.assertEqual([], logs)

    def test_a_short_session_the_broker_lacks_too_is_named(self):
        # 8 Nov 2026, the Muhurat hour: 14 candles wherever you look.
        stored = ist_rows("2026-11-06") + ist_rows("2026-11-08", "13:45", 14)
        out, _ = self.load(stored, FakeEngine(bars=ist_bars("2026-11-08", "13:45", 14)))
        self.assertEqual("local store", out.source)
        self.assertIn("08 Nov 14/75", out.detail)

    def test_short_sessions_counts_slots_inside_the_session_only(self):
        bars = ist_bars("2026-11-16") + ist_bars("2026-11-16", "15:30", 3)
        self.assertEqual([], short_sessions(bars, "5m", date(2026, 11, 17)))
        self.assertEqual([(date(2026, 11, 16), 20, 75)],
                         short_sessions(ist_bars("2026-11-16", "13:50", 20), "5", date(2026, 11, 17)))
        self.assertEqual([], short_sessions(ist_bars("2026-11-16", "13:50", 20), "D", date(2026, 11, 17)))


def minute_rows(day, first_hm="09:15", count=375, symbol="NSE:NIFTY50-INDEX"):
    """`count` 1-minute rows from `first_hm` IST on `day`; each bar's open, high and low say which minute it is."""
    h, m = map(int, first_hm.split(":"))
    first = datetime.fromisoformat(f"{day}T{h:02d}:{m:02d}:00+05:30").astimezone(timezone.utc)
    return [{"symbol": symbol,
             "timestampUtc": (first + timedelta(minutes=i)).isoformat().replace("+00:00", "Z"),
             "open": 1000.0 + i, "high": 2000.0 + i, "low": 500.0 - i, "close": 1000.5 + i, "volume": 1}
            for i in range(count)]


class ByResolutionApi(FakeApi):
    """A store that answers per resolution: it holds 1, 5 and 15 minutes, never 60."""

    def __init__(self, by_resolution):
        super().__init__()
        self.by_resolution = by_resolution

    def get_local_history(self, symbol, resolution, from_date, to_date):
        self.calls.append((symbol, resolution, from_date, to_date))
        return self.by_resolution.get(resolution, [])


class RollupTests(unittest.TestCase):
    """
    2 Dec 2026: Ghost V2 on 60-minute candles found none in the store (it holds
    1, 5 and 15 minutes), waited 20 minutes for FYERS and started with no history.
    Its candles are now built from the stored 1-minute ones, cut like the live bars.
    """

    def setUp(self):
        FakeEngine.made = 0

    def test_only_lengths_the_store_lacks_are_built(self):
        from core.warmup_source import rollup_minutes
        self.assertEqual(60, rollup_minutes("60m"))
        self.assertEqual(60, rollup_minutes("60"))
        self.assertEqual(25, rollup_minutes("25m"))
        for stored in ("1m", "5m", "15", "D", "1D"):
            self.assertIsNone(rollup_minutes(stored), stored)

    def test_hours_are_cut_on_the_utc_clock_as_the_live_bars_are(self):
        from core.warmup_source import rollup
        one_minute = local_bars(FakeApi(minute_rows("2026-12-01")), "NSE:NIFTY50-INDEX", "1", "x", "y")
        hours = rollup(one_minute, 60, "60m")

        starts = [b.timestamp_start.astimezone(IST).strftime("%H:%M") for b in hours]
        # LiveDataService.FloorToBucket: 09:15-09:29 is the bucket of 08:30 IST (03:00 UTC), then every :30.
        self.assertEqual(["08:30", "09:30", "10:30", "11:30", "12:30", "13:30", "14:30"], starts)
        first, second, last = hours[0], hours[1], hours[-1]
        self.assertEqual((1000.0, 2014.0, 486.0, 1014.5, 15), (first.open, first.high, first.low, first.close, first.volume))
        self.assertEqual((1015.0, 2074.0, 426.0, 1074.5, 60), (second.open, second.high, second.low, second.close, second.volume))
        self.assertEqual((1315.0, 1374.5, 60), (last.open, last.close, last.volume))
        self.assertTrue(all(b.resolution == "60m" for b in hours))

    def test_a_60_minute_warm_up_is_built_from_the_store_and_never_asks_the_broker(self):
        days = ["2026-11-19", "2026-11-20", "2026-11-23", "2026-11-25", "2026-11-26",
                "2026-11-27", "2026-11-30", "2026-12-01", "2026-12-02", "2026-12-03"]
        api = ByResolutionApi({"1": [r for d in days for r in minute_rows(d)]})

        out = load_warmup_bars(api=api, make_engine=FakeEngine(error=RuntimeError("Could not authenticate the user")),
                               symbol="NSE:NIFTY50-INDEX", resolution="60m", start_date="2026-11-15",
                               end_date="2026-12-04", label="NIFTY", log=lambda _: None, sleep=lambda _: None)

        self.assertEqual(0, FakeEngine.made)
        self.assertEqual("local store", out.source)
        self.assertEqual(70, len(out.bars))
        self.assertEqual(["1"], [c[1] for c in api.calls])
        self.assertIn("70 60-minute bars built from 3750 1-minute bars", out.detail)

    def test_too_few_stored_minutes_ask_the_broker_once_for_1_minute_bars(self):
        api = ByResolutionApi({"1": minute_rows("2026-12-01")})
        asked = []

        class Engine(FakeEngine):
            def get_historical_bars(self, symbol, resolution, start_date, end_date):
                asked.append(resolution)
                return []

        out = load_warmup_bars(api=api, make_engine=Engine(), symbol="NSE:NIFTY50-INDEX", resolution="60m",
                               start_date="2026-11-15", end_date="2026-12-02", label="NIFTY",
                               log=lambda _: None, sleep=lambda _: None)

        self.assertEqual(["1"], asked)
        self.assertEqual(("local store", 7), (out.source, len(out.bars)))


class ApiHistoryTests(unittest.TestCase):
    """The broker fallback goes through the platform's history sync (Dhan first), not FYERS directly."""

    def test_sync_rows_become_bars_oldest_first(self):
        from core.warmup_source import ApiHistory

        class SyncApi:
            def __init__(self):
                self.calls = []

            def sync_history(self, symbol, resolution, from_date, to_date):
                self.calls.append((symbol, resolution, from_date, to_date))
                return list(reversed(minute_rows("2026-12-01", count=3))) + [{"timestampUtc": None}]

        api = SyncApi()
        bars = ApiHistory(api).get_historical_bars("NSE:NIFTY50-INDEX", "1m", "2026-11-20", "2026-12-02")

        self.assertEqual([("NSE:NIFTY50-INDEX", "1", "2026-11-20", "2026-12-02")], api.calls)
        self.assertEqual([1000.0, 1001.0, 1002.0], [b.open for b in bars])
        self.assertEqual("1m", bars[0].resolution)
