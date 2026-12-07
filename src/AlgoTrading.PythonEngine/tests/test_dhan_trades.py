"""
The trades recorder (market_data/live/dhan_trades.py): its reading of Dhan's
packets, which packets it stores, the volume delta and the quote before each
trade, the trade time, the writer's batches and bound, and how it holds to one
socket.

The packets are built with struct.pack from the byte table on Dhan's "Live
Market Feed" page, written out field by field below; the live feed's own tests
(test_dhan_feed.py) build them the same way. No packet here was captured from
Dhan during a session.

No test reaches the network, the repository's .env or a real socket: the API,
the credentials and the websocket are fakes.
"""

import base64
import json
import struct
import threading
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

import _bootstrap  # noqa: F401

from market_data.live import dhan_trades
from market_data.live.dhan_recording import BatchWriter
from market_data.live.dhan_trades import (EXIT_BUSY, EXIT_FAILED, EXIT_NOTHING, EXIT_RECORDED, EXIT_REFUSED,
                                          Instrument, Tape, TradeClock, TradesRecorder, batch_body, paise,
                                          parse_frame, subscribe_message, top_of_book)

NIFTY_DEC = 58875
NSE_FNO = 2

SESSION = "2026-12-07"
START = datetime(2026, 12, 7, 3, 30, tzinfo=timezone.utc)        # 09:00 IST
UNTIL = datetime(2026, 12, 7, 10, 17, tzinfo=timezone.utc)       # 15:47 IST
FRESH = int(START.timestamp())                                    # a trade time as true UTC, at START
IST_OFFSET = 19800


def full_packet(ltp, ltq, ltt, volume, bid=(26012.3, 650, 3), ask=(26012.4, 325, 2), atp=26005.15, buy=120_000,
                sell=95_000, segment=NSE_FNO, security_id=NIFTY_DEC):
    """Code 8, 162 bytes, little-endian, as Dhan's page lays it out."""
    body = struct.pack("<BHBI", 8, 162, segment, security_id)      # 0-7    code, length, segment, security id
    body += struct.pack("<f", ltp)                                  # 8-11   last traded price, float32
    body += struct.pack("<H", ltq)                                  # 12-13  last traded quantity, uint16
    body += struct.pack("<I", ltt)                                  # 14-17  last trade time, epoch seconds
    body += struct.pack("<f", atp)                                  # 18-21  average traded price
    body += struct.pack("<I", volume)                               # 22-25  the day's volume
    body += struct.pack("<I", sell)                                 # 26-29  total sell quantity
    body += struct.pack("<I", buy)                                  # 30-33  total buy quantity
    body += struct.pack("<III", 1_500_000, 1_550_000, 1_480_000)    # 34-45  OI, OI high, OI low
    body += struct.pack("<ffff", 25950.0, 0.0, 26050.0, 25900.0)    # 46-61  open, close, high, low
    levels = [(bid[1] if bid else 0, ask[1] if ask else 0, bid[2] if bid else 0, ask[2] if ask else 0,
               bid[0] if bid else 0.0, ask[0] if ask else 0.0)] + [(0, 0, 0, 0, 0.0, 0.0)] * 4
    for level in levels:                                            # 62-161 five levels of 20 bytes:
        body += struct.pack("<IIHHff", *level)                      # bid qty, ask qty, bid orders, ask orders, bid, ask
    return body


def quote_packet(ltp, ltq, ltt, volume, atp=26005.15, buy=120_000, sell=95_000):
    """Code 4, 50 bytes: the same trade fields with no book and no OI."""
    return struct.pack("<BHBIfHIfIIIffff", 4, 50, NSE_FNO, NIFTY_DEC, ltp, ltq, ltt, atp, volume, sell, buy,
                       25950.0, 0.0, 26050.0, 25900.0)


def prev_close_packet(price=25980.0):
    """Code 6, 16 bytes: previous close and previous-day OI, sent on subscribe."""
    return struct.pack("<BHBIfI", 6, 16, NSE_FNO, NIFTY_DEC, price, 1_490_000)


def disconnect_packet(reason):
    """Code 50, 10 bytes: the reason as a uint16 after the header."""
    return struct.pack("<BHBIH", 50, 10, NSE_FNO, NIFTY_DEC, reason)


NIFTY = Instrument("NSE_FNO", NIFTY_DEC, "NSE:NIFTY26DECFUT")


# ------------------------------------------------------------------ packets

class ParserTests(unittest.TestCase):

    def test_a_full_packet_is_read_with_the_live_feeds_decoder(self):
        raw = full_packet(26012.35, 75, FRESH, 1_234_500)
        self.assertEqual(162, len(raw))

        [packet] = parse_frame(raw)

        self.assertEqual(("full", 8, NSE_FNO, NIFTY_DEC, raw), (packet.kind, packet.code, packet.segment,
                                                                packet.security_id, packet.raw))
        f = packet.fields
        self.assertEqual((26012.35, 75, FRESH, 1_234_500, 26005.15, 120_000, 95_000),
                         (f["ltp"], f["ltq"], f["ltt"], f["volume"], f["atp"], f["tot_buy_qty"], f["tot_sell_qty"]))
        self.assertEqual((2601230, 650, 2601240, 325), top_of_book(f))

    def test_a_quote_packet_has_the_trade_and_no_book(self):
        [packet] = parse_frame(quote_packet(26012.35, 75, FRESH, 1_234_500))
        self.assertEqual("quote", packet.kind)
        self.assertEqual(2601235, paise(packet.fields["ltp"]))
        self.assertIsNone(top_of_book(packet.fields))

    def test_stacked_packets_are_each_read_and_those_without_a_trade_are_other(self):
        frame = prev_close_packet() + full_packet(26012.35, 75, FRESH, 1_000) + disconnect_packet(807)
        self.assertEqual(["other", "full", "disconnect"], [p.kind for p in parse_frame(frame)])
        self.assertEqual(807, parse_frame(frame)[2].reason)

    def test_bytes_the_parser_cannot_place_end_the_frame_as_one_unknown_packet(self):
        strange = struct.pack("<BHBI", 99, 20, NSE_FNO, NIFTY_DEC) + bytes(12)
        frame = full_packet(26012.35, 75, FRESH, 1_000) + strange
        packets = parse_frame(frame)
        self.assertEqual(["full", "unknown"], [p.kind for p in packets])
        self.assertEqual(strange, packets[1].raw)

        truncated = full_packet(26012.35, 75, FRESH, 1_000)[:100]
        [packet] = parse_frame(truncated)
        self.assertEqual(("unknown", truncated), (packet.kind, packet.raw))

    def test_an_empty_side_of_the_book_is_no_price(self):
        [packet] = parse_frame(full_packet(26012.35, 75, FRESH, 1_000, ask=None))
        self.assertEqual((2601230, 650, None, None), top_of_book(packet.fields))

    def test_a_quantity_past_the_columns_range_is_left_out_not_sent(self):
        # Dhan's uint32 can exceed the int32 column; sent, it would get the whole batch refused.
        [packet] = parse_frame(full_packet(26012.35, 75, FRESH, 1_000, bid=(26012.3, 2**31, 3)))
        self.assertEqual((2601230, None, 2601240, 325), top_of_book(packet.fields))

    def test_the_subscribe_message_asks_for_the_instrument_in_full_mode(self):
        self.assertEqual({"RequestCode": 21, "InstrumentCount": 1,
                          "InstrumentList": [{"ExchangeSegment": "NSE_FNO", "SecurityId": "58875"}]},
                         subscribe_message(NIFTY))

    def test_prices_are_whole_paise(self):
        self.assertEqual(2601235, paise(26012.35))
        self.assertIsNone(paise(None))
        self.assertIsNone(paise(0.001))


# --------------------------------------------------------------- the tape

def fields(ltp=26012.35, ltq=75, ltt=FRESH, volume=1_000, bid=26012.3, ask=26012.4, book=True):
    """A decoded packet as dhan.py hands it on: a Full packet's when book, a Quote packet's otherwise."""
    decoded = {"ltp": ltp, "ltq": ltq, "ltt": ltt, "volume": volume, "atp": 26005.15, "tot_buy_qty": 120_000,
               "tot_sell_qty": 95_000}
    if book:
        decoded["depth"] = [(650, 3, bid, ask, 2, 325)] + [(0, 0, None, None, 0, 0)] * 4
    return decoded


AT = START


class TapeTests(unittest.TestCase):

    def take(self, tape, connection=1, code=8, **kwargs):
        return tape.take(fields(**kwargs), code, AT, connection, "2026-12-07T03:30:00Z")

    def test_the_first_packet_of_a_connection_is_a_snapshot_whose_volume_is_not_placed(self):
        row = self.take(Tape())
        self.assertEqual("snapshot", row["kind"])
        self.assertNotIn("volumeDelta", row)
        self.assertNotIn("priorBid", row)
        self.assertEqual((2601235, 75, FRESH, 1_000, 2601230, 650, 2601240, 325),
                         (row["price"], row["quantity"], row["tradeTime"], row["volume"], row["bid"],
                          row["bidQuantity"], row["ask"], row["askQuantity"]))

    def test_a_packet_that_moved_only_the_book_is_not_stored_but_is_the_quote_the_next_trade_met(self):
        tape = Tape()
        self.take(tape)
        self.assertIsNone(self.take(tape, bid=26012.2, ask=26012.5))      # the book moved, no trade

        row = self.take(tape, ltp=26012.5, ltq=150, volume=1_150, bid=26012.4, ask=26012.6)

        self.assertEqual(("trade", 150), (row["kind"], row["volumeDelta"]))
        self.assertEqual((2601220, 2601250), (row["priorBid"], row["priorAsk"]))   # what the trade met
        self.assertEqual((2601240, 2601260), (row["bid"], row["ask"]))             # the book it left

    def test_a_change_of_the_trade_time_or_the_last_quantity_alone_is_stored(self):
        tape = Tape()
        self.take(tape)
        self.assertEqual(0, self.take(tape, ltt=FRESH + 1)["volumeDelta"])
        self.assertEqual(0, self.take(tape, ltt=FRESH + 1, ltq=50)["volumeDelta"])

    def test_several_trades_between_two_packets_arrive_as_one_delta(self):
        tape = Tape()
        self.take(tape)
        row = self.take(tape, ltq=75, volume=1_525)
        self.assertEqual((525, 75), (row["volumeDelta"], row["quantity"]))         # 525 moved, the last trade 75

    def test_a_volume_that_falls_is_not_placed_and_says_why(self):
        tape = Tape()
        self.take(tape, volume=5_000)
        row = self.take(tape, volume=300)
        self.assertEqual("trade", row["kind"])
        self.assertNotIn("volumeDelta", row)
        self.assertIn("fell from 5000 to 300", row["note"])
        self.assertEqual(1, tape.restarts)
        self.assertEqual(75, self.take(tape, volume=375)["volumeDelta"])          # counted from the new start

    def test_a_reconnect_starts_again_from_a_snapshot_and_never_places_the_gap(self):
        tape = Tape()
        self.take(tape, volume=1_000)
        row = self.take(tape, connection=2, volume=9_000)
        self.assertEqual("snapshot", row["kind"])
        self.assertNotIn("volumeDelta", row)
        self.assertNotIn("priorBid", row)
        self.assertEqual(2, row["connection"])
        self.assertEqual("snapshot", self.take(tape, connection=3, volume=9_000)["kind"])   # even unchanged

    def test_a_quote_packet_keeps_the_last_full_packets_quote_as_its_prior(self):
        tape = Tape()
        self.take(tape)
        row = self.take(tape, code=4, volume=1_075, book=False)
        self.assertEqual((2601230, 2601240), (row["priorBid"], row["priorAsk"]))
        self.assertNotIn("bid", row)
        self.assertEqual(4, row["code"])


class TradeClockTests(unittest.TestCase):

    def test_a_fresh_utc_stamp_is_read_as_utc(self):
        self.assertEqual("2026-12-07T03:30:00Z", TradeClock().utc(FRESH, START))

    def test_a_fresh_ist_stamp_is_read_as_ist(self):
        clock = TradeClock()
        self.assertEqual("2026-12-07T03:30:00Z", clock.utc(FRESH + IST_OFFSET, START))
        self.assertEqual("ist", clock.reading)

    def test_a_stale_stamp_is_read_only_once_a_fresh_one_proved_the_reading(self):
        yesterday = int((START - timedelta(hours=17, minutes=45)).timestamp())   # last night's last trade
        clock = TradeClock()
        self.assertIsNone(clock.utc(yesterday, START))
        clock.utc(FRESH, START)
        self.assertEqual("2026-12-06T09:45:00Z", clock.utc(yesterday, START))

    def test_no_stamp_is_no_time(self):
        self.assertIsNone(TradeClock().utc(0, START))
        self.assertIsNone(TradeClock().utc(None, START))


# ------------------------------------------------------------ the recorder

class Clock:
    def __init__(self, start):
        self.now = start

    def __call__(self):
        return self.now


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


def session_frames():
    """A minute's worth in small: the subscribe snapshot, a book-only packet, two trades, one carrying three."""
    return [prev_close_packet(),
            full_packet(26012.35, 75, FRESH, 1_000),
            full_packet(26012.35, 75, FRESH, 1_000, bid=(26012.2, 650, 3)),             # book only
            full_packet(26012.4, 150, FRESH + 1, 1_150, bid=(26012.3, 65, 1)),
            full_packet(26012.5, 75, FRESH + 1, 1_375, bid=(26012.4, 130, 1), ask=(26012.6, 325, 2))]


class RecorderTests(unittest.TestCase):

    def setUp(self):
        FakeApp.instances, FakeApp.open_now, FakeApp.most_open = [], 0, 0
        FakeApp.release = threading.Event()
        self.addCleanup(lambda: FakeApp.release.set())
        self.lines, self.posted, self.slept = [], [], []
        self.dir = TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)

    def writer(self, post=None, max_pending=None):
        return BatchWriter(post or self.posted.extend, self.lines.append, Path(self.dir.name), f"dhan-trades-{SESSION}",
                           noun="row", sleep=lambda s: None, max_pending=max_pending)

    def recorder(self, apps, credentials=None, clock=None, writer=None):
        """apps: one dict of FakeApp options per connect, in order."""
        plays = iter(apps)
        clock = clock or Clock(START)
        given = iter(credentials or [(CLIENT, TOKEN, "the API (sign-in)")] * 20)

        def factory(url, **handlers):
            options = next(plays)
            return FakeApp(url, frames=options.get("frames", ()), then=options.get("then", "close"), clock=clock, **handlers)

        return TradesRecorder(SESSION, UNTIL, NIFTY, lambda: next(given), writer or self.writer(),
                              app_factory=factory, now=clock, monotonic=lambda: 100.0,
                              sleep=self.slept.append, say=self.lines.append)

    def test_a_session_is_recorded_packet_by_packet_and_ends_with_dhans_disconnect(self):
        recorder = self.recorder([{"frames": session_frames(), "then": "window-ends"}])

        self.assertEqual(EXIT_RECORDED, recorder.run())

        [app] = FakeApp.instances
        self.assertEqual(subscribe_message(NIFTY), app.sent[0])
        self.assertEqual({"RequestCode": 12}, app.sent[-1])
        self.assertTrue(app.url.startswith("wss://api-feed.dhan.co?version=2&"))
        self.assertEqual([("snapshot", 1, None), ("trade", 2, 150), ("trade", 3, 225)],
                         [(r["kind"], r["seq"], r.get("volumeDelta")) for r in self.posted])
        # The book-only packet was not stored, but its bid is what the next trade met.
        self.assertEqual(2601220, self.posted[1]["priorBid"])
        # The first packet of a connection keeps its bytes; the rest do not.
        self.assertEqual(session_frames()[1], base64.b64decode(self.posted[0]["raw"]))
        self.assertNotIn("raw", self.posted[1])
        self.assertEqual((2, 375, 1), (recorder.totals["trade"], recorder.totals["volume"], recorder.totals["other"]))

    def test_the_token_is_never_said(self):
        recorder = self.recorder([{"frames": ["Token " + TOKEN + " for " + CLIENT + " rejected"], "then": "window-ends"}])
        recorder.run()
        said = "\n".join(self.lines)
        self.assertNotIn(TOKEN, said)
        self.assertNotIn(CLIENT, said)
        self.assertIn("***", said)
        self.assertIn(TOKEN, FakeApp.instances[0].url)      # in the socket's address, as Dhan wants it, and nowhere else

    def test_a_window_with_nothing_streamed_says_so(self):
        self.assertEqual(EXIT_NOTHING, self.recorder([{"frames": [prev_close_packet()], "then": "window-ends"}]).run())

    def test_805_and_806_stop_the_day_without_reconnecting(self):
        for reason in (805, 806):
            with self.subTest(reason=reason):
                FakeApp.instances = []
                recorder = self.recorder([{"frames": [disconnect_packet(reason)], "then": "window-ends"}])
                self.assertEqual(EXIT_REFUSED, recorder.run())
                self.assertEqual(1, len(FakeApp.instances))
                self.assertEqual({"RequestCode": 12}, FakeApp.instances[0].sent[-1])
                self.assertTrue(any(str(reason) in line and "Not reconnecting" in line for line in self.lines))
                self.assertEqual([("disconnect", reason)], [(r["kind"], r.get("reason")) for r in self.posted[-1:]])

    def test_a_refused_token_is_tried_again_only_when_another_comes(self):
        same = self.recorder([{"frames": [disconnect_packet(807)]}])
        self.assertEqual(EXIT_REFUSED, same.run())
        self.assertEqual(1, len(FakeApp.instances))

        FakeApp.instances = []
        fresh = self.recorder([{"frames": [disconnect_packet(809)]},
                               {"frames": session_frames()[1:2], "then": "window-ends"}],
                              credentials=[(CLIENT, TOKEN, "the API"), (CLIENT, OTHER_TOKEN, "the API")])
        self.assertEqual(EXIT_RECORDED, fresh.run())
        self.assertEqual(2, len(FakeApp.instances))
        self.assertIn(OTHER_TOKEN, FakeApp.instances[1].url)

    def test_drops_are_reconnected_after_growing_pauses_and_at_most_ten_times(self):
        recorder = self.recorder([{"frames": session_frames()[1:2]} for _ in range(12)])

        self.assertEqual(EXIT_FAILED, recorder.run())

        self.assertEqual(TradesRecorder.MAX_CONNECTS, len(FakeApp.instances))
        self.assertEqual([5, 10, 20, 40, 80, 120, 120, 120, 120], self.slept)
        self.assertTrue(any("connects used up" in line for line in self.lines))

    def test_it_never_has_two_sockets_open(self):
        recorder = self.recorder([{"frames": session_frames()[1:2]} for _ in range(3)]
                                 + [{"frames": session_frames()[1:2], "then": "window-ends"}])
        recorder.run()
        self.assertEqual(4, len(FakeApp.instances))
        self.assertEqual(1, FakeApp.most_open)

    def test_a_socket_that_will_not_close_is_never_followed_by_another(self):
        recorder = self.recorder([{"frames": session_frames()[1:2], "then": "stuck"}, {"then": "window-ends"}])
        recorder.SOCKET_END_SECONDS = 0.2
        clock = recorder._now

        def end_the_window():
            clock.now = UNTIL
        threading.Timer(0.1, end_the_window).start()

        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual(1, len(FakeApp.instances))
        self.assertTrue(any("not opening another" in line for line in self.lines))

    def test_every_connection_starts_from_a_snapshot_and_the_volume_in_the_gap_is_not_placed(self):
        recorder = self.recorder([{"frames": [full_packet(26012.35, 75, FRESH, 1_000),
                                              full_packet(26012.4, 75, FRESH, 1_075)]},
                                  {"frames": [full_packet(26013.0, 75, FRESH + 30, 4_000),
                                              full_packet(26013.1, 150, FRESH + 31, 4_150)], "then": "window-ends"}])
        self.assertEqual(EXIT_RECORDED, recorder.run())
        self.assertEqual([("snapshot", 1, 1, None), ("trade", 1, 2, 75), ("snapshot", 2, 3, None), ("trade", 2, 4, 150)],
                         [(r["kind"], r["connection"], r["seq"], r.get("volumeDelta")) for r in self.posted])

    def test_another_instruments_packet_is_kept_as_unknown_never_as_a_trade(self):
        recorder = self.recorder([{"frames": [full_packet(26012.35, 75, FRESH, 1_000, security_id=54749)],
                                   "then": "window-ends"}])
        self.assertEqual(EXIT_NOTHING, recorder.run())
        [row] = self.posted
        self.assertEqual(("unknown", 8), (row["kind"], row["code"]))
        self.assertEqual(162, len(base64.b64decode(row["raw"])))

    def test_rows_the_api_cannot_take_end_in_a_file_and_the_run_fails(self):
        def down(_rows):
            raise ConnectionError("API down")

        writer = self.writer(post=down)
        writer.RETRY_PAUSE_SECONDS = 0.01
        writer.CLOSE_DEADLINE_SECONDS = 0
        recorder = self.recorder([{"frames": session_frames(), "then": "window-ends"}], writer=writer)

        self.assertEqual(EXIT_FAILED, recorder.run())
        [spilled] = list(Path(self.dir.name).glob("dhan-trades-2026-12-07-unstored-*.jsonl"))
        self.assertEqual(["snapshot", "trade", "trade"],
                         [json.loads(line)["kind"] for line in spilled.read_text(encoding="utf-8").splitlines()])

    def test_the_minute_line_says_packets_rows_volume_and_how_much_came_merged(self):
        recorder = self.recorder([])
        recorder._writer.start()
        recorder.connects = 2
        state = {"credentials": False}
        for frame in session_frames():
            recorder._on_frame(frame, 1, state)

        recorder._say_minute()
        recorder._writer.close()

        line = self.lines[-1]
        for part in ("4 packet(s) (0.1 a second; 4 full, 0 quote, 1 book only)", "3 row(s) (1 snapshot, 2 trade",
                     "volume 375 placed", "60% of it in 1 packet(s) carrying more than their last trade",
                     "390-minute session", "other 1, unknown 0", "connects 2, reconnects 1"):
            self.assertIn(part, line)


class WriterTests(unittest.TestCase):

    def test_a_burst_goes_to_the_api_in_bounded_posts(self):
        posts = []
        with TemporaryDirectory() as d:
            writer = BatchWriter(posts.append, lambda line: None, Path(d), "dhan-trades-x", noun="row")
            for seq in range(1, 4_502):
                writer.put({"seq": seq})
            self.assertTrue(writer.flush_once())
        self.assertEqual([2000, 2000, 501], [len(p) for p in posts])
        self.assertEqual(list(range(1, 4_502)), [row["seq"] for post in posts for row in post])

    def test_while_the_api_is_down_what_is_held_is_bounded_and_the_oldest_go_to_a_file(self):
        def down(_rows):
            raise ConnectionError("API down")

        with TemporaryDirectory() as d:
            writer = BatchWriter(down, lambda line: None, Path(d), "dhan-trades-x", noun="row", max_pending=3)
            for seq in range(1, 6):
                writer.put({"seq": seq})
            self.assertFalse(writer.flush_once())
            [spilled] = list(Path(d).glob("*.jsonl"))
            self.assertEqual([1, 2], [json.loads(line)["seq"] for line in spilled.read_text().splitlines()])
        self.assertEqual((2, 3), (writer.unstored, writer.waiting))

    def test_the_recorder_holds_at_most_max_pending_rows(self):
        self.assertEqual(20_000, dhan_trades.MAX_PENDING_ROWS)

    def test_a_post_names_the_instrument_and_the_session_once(self):
        body = batch_body(SESSION, NIFTY, [{"kind": "trade", "seq": 1}])
        self.assertEqual({"session": "2026-12-07", "symbol": "NSE:NIFTY26DECFUT", "segment": "NSE_FNO",
                          "securityId": 58875, "rows": [{"kind": "trade", "seq": 1}]}, body)


class ArgumentTests(unittest.TestCase):

    ARGS = ["--session", SESSION, "--segment", "NSE_FNO", "--security-id", "58875", "--symbol", "NSE:NIFTY26DECFUT"]

    def test_until_needs_a_zone(self):
        with self.assertRaises(ValueError):
            dhan_trades._parse_until("2026-12-07T10:17:00")
        self.assertEqual(UNTIL, dhan_trades._parse_until("2026-12-07T10:17:00Z"))

    def test_a_window_already_over_opens_nothing(self):
        # Returns before the lock, the API or a socket is touched.
        self.assertEqual(EXIT_NOTHING, dhan_trades.main(self.ARGS[:1] + ["2020-01-01"] + self.ARGS[2:]
                                                        + ["--until", "2020-01-01T10:17:00Z"]))

    def test_nonsense_is_refused_before_anything_opens(self):
        self.assertEqual(EXIT_FAILED, dhan_trades.main(self.ARGS[:5] + ["0"] + self.ARGS[6:] + ["--until", "2030-01-01T10:17:00Z"]))

    def test_an_index_or_a_currency_contract_is_not_offered(self):
        self.assertNotIn("IDX_I", dhan_trades.TRADED_SEGMENTS)
        self.assertNotIn("NSE_CURRENCY", dhan_trades.TRADED_SEGMENTS)

    def test_the_exit_codes_match_the_api(self):
        # DhanTradesSchedule.ReadExit (C#) reads these numbers, the depth recorder's.
        self.assertEqual((0, 1, 3, 4, 5), (EXIT_RECORDED, EXIT_FAILED, EXIT_NOTHING, EXIT_REFUSED, EXIT_BUSY))


if __name__ == "__main__":
    unittest.main()
