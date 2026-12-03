"""
The US stocks recorder (market_data/live/dhan_global.py): its parser, how it
reads the feed's trade times, the minute bars and sessions it builds, and how
it holds to one socket, only at night.

The packets are built with struct.pack from the byte tables on Dhan's "Global
Stocks Live Feed" page, written out field by field below. The numbers in them
are the ones Dhan sent on 4 Dec 2026 at 01:53 IST (US session open), copied as
they arrived, so the trade-time reading is pinned to what the socket really did.

No test reaches the network, the repository's .env or a real socket: the API,
the credentials and the websocket are fakes.
"""

import json
import struct
import threading
import unittest
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

import _bootstrap  # noqa: F401

from market_data.live import dhan_global
from market_data.live.dhan_global import (EXIT_BUSY, EXIT_FAILED, EXIT_NOT_ALLOWED, EXIT_NOTHING, EXIT_RECORDED,
                                          EXIT_REFUSED, GlobalRecorder, Listing, NightBook, batch_body,
                                          listings_from, parse_frame, subscribe_messages, touches_indian_day,
                                          trade_time)
from market_data.live.dhan_recording import BatchWriter

INX_EQ = 14
SPY, QQQ, INDY = 10009619, 10008402, 10005221
LISTINGS = [Listing(SPY, "SPY"), Listing(QQQ, "QQQ"), Listing(INDY, "INDY")]

#: What Dhan sent on 4 Dec 2026 for SPY: LTT is IST wall-clock time as an epoch, LUT true UTC.
SPY_LTT, SPY_LUT = 1796349231, 1796329432          # 2026-12-03 20:23:51 UTC (traded), 20:23:52 UTC (updated)
RECEIVED = 1796329432.4                             # when it arrived here


def header(code, length, security_id=SPY, segment=INX_EQ):
    """Bytes 0-10: segment (uint8), security id (int32), the id again (int32), length (uint8), code (uint8)."""
    return struct.pack("<BiiBB", segment, security_id, security_id, length, code)


def trade(ltp=738.687, volume=25844603, ltt=SPY_LTT, lut=SPY_LUT, security_id=SPY, length=27):
    """Code 1, 27 bytes: last price (float32), day volume (int32), trade time (int32), update time (int32)."""
    return header(1, length, security_id) + struct.pack("<f", ltp) + struct.pack("<i", volume) \
        + struct.pack("<i", ltt) + struct.pack("<i", lut)


def ohlc(open_=733.10, close=738.86, high=740.735, low=732.98, security_id=SPY):
    """Code 3, 27 bytes: open, close, high, low (float32 each), in that order on the wire."""
    return header(3, 27, security_id) + struct.pack("<ffff", open_, close, high, low)


def prev_close(value=738.86, security_id=SPY):
    """Code 32, 15 bytes: the previous close (float32)."""
    return header(32, 15, security_id) + struct.pack("<f", value)


def circuit(upper=960.518, lower=517.202, security_id=SPY):
    """Code 33, 19 bytes: upper and lower band (float32 each)."""
    return header(33, 19, security_id) + struct.pack("<ff", upper, lower)


def week52(high=781.62, low=629.28, security_id=SPY):
    """Code 36, 19 bytes: 52-week high and low (float32 each)."""
    return header(36, 19, security_id) + struct.pack("<ff", high, low)


def status(market=b"US\x00", value=1):
    """Code 29, 18 bytes: market type (3 bytes) and status (int32)."""
    return header(29, 18, 0, segment=0) + struct.pack("<3si", market, value)


def error(reason):
    """Code 50, 13 bytes, alone in its frame: the reason (int16)."""
    return header(50, 13, 0, segment=0) + struct.pack("<h", reason)


def utc(text):
    return datetime.fromisoformat(text.replace("Z", "+00:00"))


def epoch(text):
    return utc(text).timestamp()


def ist_stamp(text):
    """A trade time the way Dhan's LTT carried it on 4 Dec 2026: IST wall-clock time written as an epoch."""
    return int(epoch(text)) + 19800


SESSION = "2026-12-03"
OPEN = utc("2026-12-03T14:30:00Z")                 # 09:30 New York, 20:00 IST
CLOSE = utc("2026-12-03T21:00:00Z")                # 16:00 New York, 02:30 IST
UNTIL = utc("2026-12-03T21:10:00Z")                # 02:40 IST


class ParserTests(unittest.TestCase):

    def test_a_trade_is_read_field_by_field(self):
        [packet] = parse_frame(trade())
        self.assertEqual(("trade", 1, SPY), (packet.kind, packet.code, packet.security_id))
        self.assertEqual({"ltp": 738.687, "volume": 25844603, "ltt": SPY_LTT, "lut": SPY_LUT}, packet.fields)
        self.assertIsNone(packet.odd)

    def test_ohlc_comes_open_close_high_low_on_the_wire(self):
        [packet] = parse_frame(ohlc())
        self.assertEqual({"open": 733.1, "high": 740.735, "low": 732.98, "close": 738.86}, packet.fields)

    def test_the_reference_packets_and_the_status_and_the_error(self):
        frames = [prev_close(), circuit(), week52(), status(), error(805)]
        packets = [parse_frame(f)[0] for f in frames]
        self.assertEqual(["prev-close", "circuit", "week52", "status", "error"], [p.kind for p in packets])
        self.assertEqual({"prevClose": 738.86}, packets[0].fields)
        self.assertEqual({"upper": 960.518, "lower": 517.202}, packets[1].fields)
        self.assertEqual({"high": 781.62, "low": 629.28}, packets[2].fields)
        self.assertEqual({"market": "US", "status": 1}, packets[3].fields)
        self.assertEqual({"reason": 805}, packets[4].fields)

    def test_stacked_packets_are_read_in_order(self):
        # Dhan's 108-byte frames on 4 Dec 2026 were four 27-byte packets.
        frame = trade() + ohlc() + trade(security_id=QQQ, ltp=672.252) + ohlc(security_id=QQQ)
        self.assertEqual([("trade", SPY), ("ohlc", SPY), ("trade", QQQ), ("ohlc", QQQ)],
                         [(p.kind, p.security_id) for p in parse_frame(frame)])

    def test_a_length_of_zero_falls_back_to_the_size_table(self):
        [packet, after] = parse_frame(trade(length=0) + prev_close())
        self.assertEqual(("trade", "prev-close"), (packet.kind, after.kind))

    def test_a_packet_longer_than_the_table_is_read_from_its_start_and_stepped_over_whole(self):
        # As if Dhan appended a field: the length byte, Dhan's primary rule, moves the parser on.
        [packet, after] = parse_frame(trade(length=31) + b"\x00" * 4 + prev_close())
        self.assertEqual(("trade", 738.687, "prev-close"), (packet.kind, packet.fields["ltp"], after.kind))
        self.assertIn("31 bytes", packet.odd)

    def test_a_length_shorter_than_the_fields_is_read_by_the_table_and_flagged(self):
        [packet, after] = parse_frame(trade(length=20) + prev_close())
        self.assertEqual(("trade", "prev-close"), (packet.kind, after.kind))
        self.assertIn("20 bytes", packet.odd)

    def test_an_unknown_code_is_stepped_over_by_its_length(self):
        stranger = header(77, 15) + b"\x01\x02\x03\x04"
        packets = parse_frame(stranger + prev_close())
        self.assertEqual(["unknown", "prev-close"], [p.kind for p in packets])
        self.assertEqual(stranger, packets[0].raw)

    def test_bytes_that_cannot_be_placed_end_the_frame_and_the_loop(self):
        for frame in (trade()[:20], header(77, 0) + b"\x00" * 9, b"\x0e\x01"):
            with self.subTest(frame=frame.hex()):
                [packet] = parse_frame(frame)
                self.assertEqual("unknown", packet.kind)
                self.assertEqual(frame, packet.raw)

    def test_a_zero_price_is_no_price(self):
        self.assertIsNone(parse_frame(trade(ltp=0.0))[0].fields["ltp"])
        self.assertIsNone(parse_frame(circuit(0.0, 0.0, security_id=0))[0].fields["upper"])

    def test_subscribe_messages_name_trade_then_ohlc_at_most_a_hundred_each(self):
        messages = subscribe_messages(range(1, 151))
        self.assertEqual([(15, 100), (15, 50), (17, 100), (17, 50)],
                         [(m["requestCode"], m["instrumentCount"]) for m in messages])
        self.assertEqual({"exchangeSegment": "INX_EQ", "securityId": "1"}, messages[0]["instrumentList"][0])


class TradeTimeTests(unittest.TestCase):

    def test_the_stamps_of_4_dec_2026_read_as_ist(self):
        at, reading = trade_time(SPY_LTT, SPY_LUT, RECEIVED)
        self.assertEqual("ist", reading)
        self.assertEqual("2026-12-03T20:23:51+00:00", datetime.fromtimestamp(at, tz=timezone.utc).isoformat())

    def test_a_stale_snapshot_still_reads_by_its_own_update_time(self):
        # IND on 4 Dec 2026: its last trade was 44 minutes old when subscribed.
        at, reading = trade_time(1796346600, 1796326807, RECEIVED)
        self.assertEqual(("ist", 1796326800.0), (reading, at))

    def test_true_utc_stamps_read_as_utc(self):
        self.assertEqual((float(SPY_LUT - 1), "utc"), trade_time(SPY_LUT - 1, SPY_LUT, RECEIVED))

    def test_the_sample_on_dhans_page_reads_as_seconds_since_1980(self):
        # "LTT=1466625591 LUT=1782158394": LTT is 1980-based, three seconds before its update.
        at, reading = trade_time(1466625591, 1782158394, 1782158394.5)
        self.assertEqual(("since-1980", 1782158391.0), (reading, at))

    def test_an_ltt_no_reading_fits_falls_back_to_the_update_time(self):
        self.assertEqual((float(SPY_LUT), "update-time"), trade_time(12345, SPY_LUT, RECEIVED))

    def test_an_update_time_that_cannot_be_believed_leaves_the_arrival(self):
        for lut in (0, int(RECEIVED) + 3600, int(RECEIVED) - 30 * 86400):
            with self.subTest(lut=lut):
                self.assertEqual((RECEIVED, "arrival"), trade_time(SPY_LTT, lut, RECEIVED))


class NightBookTests(unittest.TestCase):

    def book(self):
        return NightBook(OPEN, CLOSE, LISTINGS)

    def take_trade(self, book, at, price, volume=1000, security_id=SPY, received=None):
        packet = parse_frame(trade(ltp=price, volume=volume, ltt=ist_stamp(at), lut=int(epoch(at)), security_id=security_id))[0]
        return book.take(packet, received or utc(at))

    def test_trades_make_one_bar_a_minute_by_trade_time(self):
        book = self.book()
        self.take_trade(book, "2026-12-03T20:23:05Z", 738.50, 100)
        self.take_trade(book, "2026-12-03T20:23:40Z", 739.00, 300)
        self.take_trade(book, "2026-12-03T20:23:20Z", 738.20, 200, received=utc("2026-12-03T20:23:41Z"))   # late to arrive
        self.take_trade(book, "2026-12-03T20:24:01Z", 738.90, 400)

        [bar] = book.due_bars(epoch("2026-12-03T20:24:05Z"))
        self.assertEqual({"kind": "bar", "securityId": SPY, "ticker": "SPY", "barStartUtc": "2026-12-03T20:23:00Z",
                          "open": 738.5, "high": 739.0, "low": 738.2, "close": 739.0, "dayVolume": 300, "updates": 3,
                          "lastTradeUtc": "2026-12-03T20:23:40Z", "lastReceivedUtc": "2026-12-03T20:23:40Z"}, bar)
        self.assertEqual([], book.due_bars(epoch("2026-12-03T20:25:04Z")))     # not settled yet
        self.assertEqual(["2026-12-03T20:24:00Z"], [b["barStartUtc"] for b in book.due_bars(epoch("2026-12-03T20:25:05Z"))])

    def test_the_closing_print_goes_into_the_last_minute_and_after_hours_into_none(self):
        book = self.book()
        self.take_trade(book, "2026-12-03T20:59:59Z", 740.00)
        self.assertEqual("bar", self.take_trade(book, "2026-12-03T21:00:00Z", 740.25, 5000))
        self.assertEqual("extended", self.take_trade(book, "2026-12-03T21:00:01Z", 740.40, 5100))
        self.assertEqual("extended", self.take_trade(book, "2026-12-03T14:29:59Z", 735.00))     # before the open
        [bar] = book.due_bars(0, force=True)
        self.assertEqual(("2026-12-03T20:59:00Z", 740.25, 5000), (bar["barStartUtc"], bar["close"], bar["dayVolume"]))
        self.assertEqual(740.25, book.session_of(SPY)["close"])
        self.assertEqual((2, 2), (book.counts["extended"], book.counts["bar-trade"]))

    def test_a_trade_for_a_minute_already_posted_is_late_and_makes_no_second_bar(self):
        book = self.book()
        self.take_trade(book, "2026-12-03T20:23:10Z", 738.0)
        self.assertEqual(1, len(book.due_bars(epoch("2026-12-03T20:24:06Z"))))
        self.assertEqual("late", self.take_trade(book, "2026-12-03T20:23:50Z", 741.0))
        self.assertEqual([], book.due_bars(0, force=True))
        self.assertEqual(741.0, book.session_of(SPY)["high"])          # the session still sees it

    def test_the_session_is_open_high_low_close_by_trade_time_whatever_the_arrival_order(self):
        book = self.book()
        for at, price in (("2026-12-03T15:00:00Z", 735.0), ("2026-12-03T14:30:00Z", 734.0),
                          ("2026-12-03T20:59:30Z", 739.5), ("2026-12-03T18:00:00Z", 741.0), ("2026-12-03T16:00:00Z", 733.0)):
            self.take_trade(book, at, price)
        session = book.session_of(SPY)
        self.assertEqual((734.0, 741.0, 733.0, 739.5), (session["open"], session["high"], session["low"], session["close"]))
        self.assertEqual(("2026-12-03T14:30:00Z", "2026-12-03T20:59:30Z", "ist"),
                         (session["firstTradeUtc"], session["lastTradeUtc"], session["tradeTimeReading"]))

    def test_reference_packets_fill_the_session_and_zero_filled_ones_are_passed_over(self):
        book = self.book()
        at = utc("2026-12-03T20:23:52Z")
        for frame in (prev_close(), circuit(), week52(), ohlc(), circuit(0.0, 0.0, security_id=0), week52(0.0, 0.0, security_id=0)):
            book.take(parse_frame(frame)[0], at)
        session = book.session_of(SPY)
        self.assertEqual((738.86, 960.518, 517.202, 781.62, 629.28),
                         (session["prevClose"], session["upperCircuit"], session["lowerCircuit"],
                          session["high52Week"], session["low52Week"]))
        self.assertEqual((733.1, 740.735, 732.98, 738.86, "2026-12-03T20:23:52Z"),
                         (session["dhanOpen"], session["dhanHigh"], session["dhanLow"], session["dhanClose"],
                          session["dhanOhlcReceivedUtc"]))
        self.assertEqual(2, book.counts["other"])

    def test_a_session_is_handed_on_only_when_it_changed_and_all_of_them_at_the_end(self):
        book = self.book()
        book.take(parse_frame(prev_close())[0], utc("2026-12-03T20:23:52Z"))
        self.assertEqual([("SPY", 738.86)], [(s["ticker"], s["prevClose"]) for s in book.changed_sessions()])
        self.assertEqual([], book.changed_sessions())
        book.take(parse_frame(prev_close())[0], utc("2026-12-03T20:24:52Z"))          # the same value again
        self.assertEqual([], book.changed_sessions())
        self.assertEqual(["SPY"], [s["ticker"] for s in book.changed_sessions(force=True)])
        self.assertNotIn("open", book.changed_sessions(force=True)[0])                 # only what was seen

    def test_another_instruments_packet_is_not_taken(self):
        book = self.book()
        self.assertEqual("other", book.take(parse_frame(trade(security_id=42))[0], utc("2026-12-03T20:23:52Z")))
        self.assertEqual([], book.due_bars(0, force=True))


class IndianDayTests(unittest.TestCase):

    def test_us_hours_never_touch_it_winter_or_summer_early_close_or_not(self):
        for start, end in (("2026-12-03T14:25:00Z", "2026-12-03T21:10:00Z"),     # winter, 19:55-02:40 IST
                           ("2026-07-01T13:25:00Z", "2026-07-01T20:10:00Z"),     # summer, 18:55-01:40 IST
                           ("2026-11-27T14:25:00Z", "2026-11-27T18:10:00Z")):    # early close, 19:55-23:40 IST
            with self.subTest(start=start):
                self.assertFalse(touches_indian_day(utc(start), utc(end)))

    def test_anything_inside_08_30_to_16_30_ist_does(self):
        for start, end in (("2026-12-04T03:30:00Z", "2026-12-04T03:31:00Z"),     # 09:00 IST
                           ("2026-12-03T21:10:00Z", "2026-12-04T03:01:00Z"),     # 02:40 to 08:31 IST
                           ("2026-12-04T10:59:00Z", "2026-12-04T14:00:00Z"),     # 16:29 to 19:30 IST
                           ("2026-12-02T14:00:00Z", "2026-12-04T14:00:00Z")):    # longer than a day
            with self.subTest(start=start):
                self.assertTrue(touches_indian_day(utc(start), utc(end)))

    def test_the_edges_are_free(self):
        self.assertFalse(touches_indian_day(utc("2026-12-04T11:00:00Z"), utc("2026-12-04T11:30:00Z")))    # 16:30 IST on
        self.assertFalse(touches_indian_day(utc("2026-12-03T21:00:00Z"), utc("2026-12-04T03:00:00Z")))    # to 08:30 IST


class Clock:
    def __init__(self, start):
        self.now = start

    def __call__(self):
        return self.now


START = utc("2026-12-03T20:23:50Z")                # 01:53 IST, US session open
TOKEN = "eyJ.secret-token.sig"
OTHER_TOKEN = "eyJ.another-token.sig"
CLIENT = "1100000000"


class FakeApp:
    """
    A websocket-client WebSocketApp stand-in. It opens, plays its frames, then
    Dhan closes it (then="close"), the window ends and it waits for the recorder
    to close it (then="window-ends"), or it never ends at all (then="stuck").
    """

    instances = []
    open_now = 0
    most_open = 0
    lock = threading.Lock()
    release = threading.Event()

    def __init__(self, url, on_open, on_message, on_error, on_close, frames=(), then="close", clock=None):
        self.url, self.on_open, self.on_message, self.on_error, self.on_close = url, on_open, on_message, on_error, on_close
        self.frames, self.then, self.clock = list(frames), then, clock
        self.sent, self.closed = [], threading.Event()
        FakeApp.instances.append(self)

    def send(self, text):
        self.sent.append(json.loads(text))

    def run_forever(self):
        with FakeApp.lock:
            FakeApp.open_now += 1
            FakeApp.most_open = max(FakeApp.most_open, FakeApp.open_now)
        self.on_open(self)
        for frame in self.frames:
            self.on_message(self, frame)
        if self.then == "stuck":
            FakeApp.release.wait(30)
            return
        if self.then == "window-ends":
            self.clock.now = UNTIL
            self.closed.wait(10)
        with FakeApp.lock:
            FakeApp.open_now -= 1
        self.on_close(self, 1000, "bye")

    def close(self):
        self.closed.set()


SNAPSHOT = [trade() + prev_close() + circuit() + week52(), ohlc()]


class RecorderTests(unittest.TestCase):

    def setUp(self):
        FakeApp.instances, FakeApp.open_now, FakeApp.most_open = [], 0, 0
        FakeApp.release = threading.Event()
        self.addCleanup(lambda: FakeApp.release.set())
        self.lines, self.posted, self.slept = [], [], []
        self.dir = TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)

    def writer(self, post=None):
        return BatchWriter(post or self.posted.extend, self.lines.append, Path(self.dir.name), f"dhan-global-{SESSION}",
                           noun="row", sleep=lambda s: None)

    def recorder(self, apps, credentials=None, clock=None, writer=None, listings=LISTINGS):
        """apps: one dict of FakeApp options per connect, in order."""
        plays = iter(apps)
        clock = clock or Clock(START)
        given = iter(credentials or [(CLIENT, TOKEN, "the API (sign-in)")] * 20)

        def factory(url, **handlers):
            options = next(plays)
            return FakeApp(url, frames=options.get("frames", ()), then=options.get("then", "close"), clock=clock, **handlers)

        return GlobalRecorder(SESSION, OPEN, CLOSE, UNTIL, listings, lambda: next(given), writer or self.writer(),
                              app_factory=factory, now=clock, monotonic=lambda: 100.0,
                              sleep=self.slept.append, say=self.lines.append)

    def test_a_night_is_recorded_as_bars_and_sessions_and_ends_with_dhans_disconnect(self):
        recorder = self.recorder([{"frames": SNAPSHOT, "then": "window-ends"}])

        self.assertEqual(EXIT_RECORDED, recorder.run())

        [app] = FakeApp.instances
        self.assertEqual([15, 17], [m["requestCode"] for m in app.sent[:2]])
        self.assertEqual(["10009619", "10008402", "10005221"], [i["securityId"] for i in app.sent[0]["instrumentList"]])
        self.assertEqual({"requestCode": 12}, app.sent[-1])
        self.assertTrue(app.url.startswith("wss://global-stocks-api-feed.dhan.co/?"))
        self.assertIn("authType=2", app.url)
        self.assertIn("version=2", app.url)
        bars = [r for r in self.posted if r["kind"] == "bar"]
        sessions = [r for r in self.posted if r["kind"] == "session"]
        self.assertEqual([("SPY", "2026-12-03T20:23:00Z", 738.687)], [(b["ticker"], b["barStartUtc"], b["close"]) for b in bars])
        spy = [s for s in sessions if s["ticker"] == "SPY"][-1]
        self.assertEqual((738.86, 738.687, "ist"), (spy["prevClose"], spy["close"], spy["tradeTimeReading"]))
        self.assertTrue(any("first session trade at 01:53:50 IST (SPY 738.687); trade times read as ist" in line
                            for line in self.lines))

    def test_the_token_is_never_said(self):
        recorder = self.recorder([{"frames": ["Token " + TOKEN + " for " + CLIENT + " rejected"], "then": "window-ends"}])
        recorder.run()
        said = "\n".join(self.lines)
        self.assertNotIn(TOKEN, said)
        self.assertNotIn(CLIENT, said)
        self.assertIn("***", said)
        self.assertIn(TOKEN, FakeApp.instances[0].url)      # in the socket's address, as Dhan wants it, and nowhere else

    def test_a_night_with_no_session_trade_says_so(self):
        # A US holiday the rules did not know: the snapshot comes, then nothing.
        stale = trade(ltt=ist_stamp("2026-12-02T21:00:00Z"), lut=int(epoch("2026-12-02T21:00:00Z")))
        self.assertEqual(EXIT_NOTHING, self.recorder([{"frames": [stale + prev_close()], "then": "window-ends"}]).run())
        self.assertTrue(any("0 of 3 listing(s) traded" in line for line in self.lines))

    def test_805_and_806_stop_the_night_without_reconnecting(self):
        for reason in (805, 806):
            with self.subTest(reason=reason):
                FakeApp.instances = []
                recorder = self.recorder([{"frames": [error(reason)], "then": "window-ends"}])
                self.assertEqual(EXIT_REFUSED, recorder.run())
                self.assertEqual(1, len(FakeApp.instances))
                self.assertEqual({"requestCode": 12}, FakeApp.instances[0].sent[-1])
                self.assertTrue(any(str(reason) in line and "Not reconnecting" in line for line in self.lines))

    def test_a_refused_token_is_tried_again_only_when_another_comes(self):
        same = self.recorder([{"frames": [error(807)]}])
        self.assertEqual(EXIT_REFUSED, same.run())
        self.assertEqual(1, len(FakeApp.instances))

        FakeApp.instances = []
        fresh = self.recorder([{"frames": [error(809)]}, {"frames": SNAPSHOT, "then": "window-ends"}],
                              credentials=[(CLIENT, TOKEN, "the API"), (CLIENT, OTHER_TOKEN, "the API")])
        self.assertEqual(EXIT_RECORDED, fresh.run())
        self.assertEqual(2, len(FakeApp.instances))
        self.assertIn(OTHER_TOKEN, FakeApp.instances[1].url)

    def test_drops_are_reconnected_after_growing_pauses_and_at_most_ten_times(self):
        recorder = self.recorder([{"frames": SNAPSHOT} for _ in range(12)])

        self.assertEqual(EXIT_FAILED, recorder.run())

        self.assertEqual(GlobalRecorder.MAX_CONNECTS, len(FakeApp.instances))
        self.assertEqual([5, 10, 20, 40, 80, 120, 120, 120, 120], self.slept)
        self.assertTrue(any("connects used up" in line for line in self.lines))

    def test_it_never_has_two_sockets_open(self):
        recorder = self.recorder([{"frames": SNAPSHOT} for _ in range(3)] + [{"frames": SNAPSHOT, "then": "window-ends"}])
        recorder.run()
        self.assertEqual(4, len(FakeApp.instances))
        self.assertEqual(1, FakeApp.most_open)

    def test_a_socket_that_will_not_close_is_never_followed_by_another(self):
        recorder = self.recorder([{"frames": SNAPSHOT, "then": "stuck"}, {"then": "window-ends"}])
        recorder.SOCKET_END_SECONDS = 0.2
        clock = recorder._now

        def end_the_window():
            clock.now = UNTIL
        threading.Timer(0.1, end_the_window).start()

        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual(1, len(FakeApp.instances))
        self.assertTrue(any("not opening another" in line for line in self.lines))

    def test_inside_the_indian_day_it_opens_nothing(self):
        # 15:00 IST with a window to 16:00 IST: the day's feeds hold the sockets.
        clock = Clock(utc("2026-12-04T09:30:00Z"))
        recorder = GlobalRecorder(SESSION, OPEN, CLOSE, utc("2026-12-04T10:30:00Z"), LISTINGS,
                                  lambda: (CLIENT, TOKEN, "the API"), self.writer(), app_factory=lambda *a, **k: 1 / 0,
                                  now=clock, say=self.lines.append)
        self.assertEqual(EXIT_NOT_ALLOWED, recorder.run())
        self.assertEqual([], FakeApp.instances)
        self.assertTrue(any("touches the Indian day" in line for line in self.lines))

    def test_no_token_or_no_listing_opens_no_socket(self):
        for credentials, listings in ((lambda: None, LISTINGS), (lambda: (CLIENT, TOKEN, "the API"), [])):
            recorder = GlobalRecorder(SESSION, OPEN, CLOSE, UNTIL, listings, credentials, self.writer(),
                                      app_factory=None, now=Clock(START), sleep=self.slept.append, say=self.lines.append)
            self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual([], FakeApp.instances)

    def test_rows_the_api_cannot_take_end_in_a_file_and_the_run_fails(self):
        def down(_rows):
            raise ConnectionError("API down")

        writer = self.writer(post=down)
        writer.RETRY_PAUSE_SECONDS = 0.01
        writer.CLOSE_DEADLINE_SECONDS = 0
        recorder = self.recorder([{"frames": SNAPSHOT, "then": "window-ends"}], writer=writer)

        self.assertEqual(EXIT_FAILED, recorder.run())
        [spilled] = list(Path(self.dir.name).glob("dhan-global-2026-12-03-unstored-*.jsonl"))
        kinds = {json.loads(line)["kind"] for line in spilled.read_text(encoding="utf-8").splitlines()}
        self.assertEqual({"bar", "session"}, kinds)

    def test_the_minute_line_says_packets_listings_bars_and_reconnects(self):
        recorder = self.recorder([])
        recorder._writer.start()
        recorder.connects = 2
        state = {"credentials": False}
        for frame in SNAPSHOT:
            recorder._on_frame(frame, state)
        recorder._say_minute()
        recorder._writer.close()

        line = self.lines[-1]
        for part in ("5 packet(s) (1 trade, 1 OHLC, 0 unknown)", "1 of 3 listing(s) traded",
                     "1 session trade(s)", "trade times read as ist", "connects 2, reconnects 1"):
            self.assertIn(part, line)


class ApiShapeTests(unittest.TestCase):

    def test_a_post_carries_the_bars_and_the_sessions_apart(self):
        body = batch_body(SESSION, [{"kind": "bar", "ticker": "SPY"}, {"kind": "session", "ticker": "SPY"},
                                    {"kind": "bar", "ticker": "QQQ"}])
        self.assertEqual({"session": SESSION, "bars": [{"ticker": "SPY"}, {"ticker": "QQQ"}],
                          "sessions": [{"ticker": "SPY"}]}, body)

    def test_the_instruments_answer_is_read_and_a_bad_row_skipped(self):
        listings, missing = listings_from({"instruments": [{"ticker": "spy", "securityId": 10009619},
                                                           {"ticker": "BAD"}, {"ticker": "QQQ", "securityId": "x"}],
                                           "notListed": ["INFY", "WIT"]})
        self.assertEqual([Listing(10009619, "SPY")], listings)
        self.assertEqual(["INFY", "WIT"], missing)


class ArgumentTests(unittest.TestCase):

    ARGS = ["--session", "2020-01-02", "--open", "2020-01-02T14:30:00Z", "--close", "2020-01-02T21:00:00Z"]
    LATER = ["--session", "2040-01-03", "--open", "2040-01-03T14:30:00Z", "--close", "2040-01-03T21:00:00Z"]

    def test_a_window_already_over_opens_nothing(self):
        # Returns before the lock, the API or a socket is touched.
        self.assertEqual(EXIT_NOTHING, dhan_global.main(self.ARGS + ["--until", "2020-01-02T21:10:00Z"]))

    def test_a_window_inside_the_indian_day_opens_nothing(self):
        # 15:00-16:00 IST: refused before the lock, the API or a socket is touched.
        late = ["--session", "2040-01-03", "--open", "2040-01-03T09:00:00Z", "--close", "2040-01-03T10:00:00Z",
                "--until", "2040-01-03T10:30:00Z"]
        self.assertEqual(EXIT_NOT_ALLOWED, dhan_global.main(late))

    def test_nonsense_is_refused_before_anything_opens(self):
        self.assertEqual(EXIT_FAILED, dhan_global.main(self.LATER + ["--until", "2040-01-03T20:00:00Z"]))   # before the close
        self.assertEqual(EXIT_FAILED, dhan_global.main(self.LATER + ["--until", "2040-01-03T21:10:00"]))    # no zone

    def test_the_exit_codes_match_the_api(self):
        # DhanGlobalSchedule.ReadExit (C#) reads these numbers.
        self.assertEqual((0, 1, 3, 4, 5, 6),
                         (EXIT_RECORDED, EXIT_FAILED, EXIT_NOTHING, EXIT_REFUSED, EXIT_BUSY, EXIT_NOT_ALLOWED))


if __name__ == "__main__":
    unittest.main()
