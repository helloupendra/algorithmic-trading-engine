"""
The 200-level depth recorder (market_data/live/dhan_depth.py): its parser, the
books it keeps, what it stores, and how it holds to one socket.

The packets are built with struct.pack from the byte table on Dhan's "Full
Market Depth" page, written out field by field below. One frame is the one Dhan
sent on 3 Dec 2026 (NIFTY's December future, market closed): its header bytes
are copied here as they arrived.

No test reaches the network, the repository's .env or a real socket: the API,
the credentials and the websocket are fakes.
"""

import base64
import json
import random
import struct
import threading
import unittest
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

import _bootstrap  # noqa: F401

from market_data.live import dhan_depth
from market_data.live.dhan_depth import (EXIT_BUSY, EXIT_FAILED, EXIT_NOTHING, EXIT_RECORDED, EXIT_REFUSED,
                                         DepthRecorder, Instrument, SideBook, apply, diff, parse_frame, session_bytes,
                                         stored_bytes, subscribe_message, summary)
from market_data.live.dhan_recording import BatchWriter

NIFTY_DEC = 58875
NSE_FNO = 2
BID, ASK = 41, 51


def header(code, rows=200, length=None, segment=NSE_FNO, security_id=NIFTY_DEC):
    """Bytes 0-11: message length (int16), code (byte), segment (byte), security id (int32), rows (uint32)."""
    length = 12 + rows * 16 if length is None else length
    return struct.pack("<hBBiI", length, code, segment, security_id, rows)


def depth_packet(code, levels, rows=200, **kwargs):
    """A bid (41) or ask (51) packet: the header, then `rows` rows of price (float64), quantity, orders (uint32)."""
    body = header(code, rows=rows, **kwargs)
    filled = list(levels) + [(0.0, 0, 0)] * (rows - len(levels))
    for price, quantity, orders in filled:
        body += struct.pack("<d", price)               # 0-7   price, float64
        body += struct.pack("<I", quantity)            # 8-11  quantity, uint32
        body += struct.pack("<I", orders)              # 12-15 orders, uint32
    return body


def disconnect_packet(reason, sdk_reading=False):
    """Code 50; the reason at bytes 12-13 (Dhan's page) or in bytes 8-11 (how Dhan's SDK reads it)."""
    if sdk_reading:
        return struct.pack("<hBBiI", 12, 50, NSE_FNO, NIFTY_DEC, reason)
    return struct.pack("<hBBiI", 14, 50, NSE_FNO, NIFTY_DEC, 0) + struct.pack("<h", reason)


BIDS = [(26012.3, 650, 3), (26012.2, 1300, 5), (26012.0, 65, 1)]
ASKS = [(26012.4, 325, 2), (26012.5, 975, 4)]


class ParserTests(unittest.TestCase):

    def test_a_bid_packet_is_read_row_by_row_and_its_empty_levels_left_out(self):
        raw = depth_packet(BID, BIDS)
        self.assertEqual(3212, len(raw))

        [packet] = parse_frame(raw)

        self.assertEqual(("bid", 41, "NSE_FNO", NIFTY_DEC), (packet.kind, packet.code, packet.segment, packet.security_id))
        self.assertEqual(((2601230, 650, 3), (2601220, 1300, 5), (2601200, 65, 1)), packet.levels)
        self.assertEqual(raw, packet.raw)
        self.assertIsNone(packet.odd)

    def test_the_frame_dhan_sent_on_3_dec_2026_is_an_empty_book(self):
        # Received for NIFTY's December future after the close: 3212 bytes, header
        # 8c0c 29 02 fbe50000 c8000000, then 200 rows of zeros.
        raw = bytes.fromhex("8c0c2902fbe50000c8000000") + bytes(3200)
        [packet] = parse_frame(raw)
        self.assertEqual(("bid", NIFTY_DEC, ()), (packet.kind, packet.security_id, packet.levels))
        [packet] = parse_frame(bytes.fromhex("8c0c3302fbe50000c8000000") + bytes(3200))
        self.assertEqual("ask", packet.kind)

    def test_stacked_packets_are_read_in_order(self):
        frame = depth_packet(BID, BIDS) + depth_packet(ASK, ASKS)
        self.assertEqual(["bid", "ask"], [p.kind for p in parse_frame(frame)])

    def test_a_short_packet_is_read_by_its_row_count(self):
        [packet] = parse_frame(depth_packet(ASK, ASKS, rows=2))
        self.assertEqual(((2601240, 325, 2), (2601250, 975, 4)), packet.levels)
        self.assertEqual(12 + 32, len(packet.raw))

    def test_a_length_that_counts_only_the_rows_still_reads_one_packet(self):
        frame = depth_packet(BID, BIDS, length=3200) + depth_packet(ASK, ASKS)
        self.assertEqual(["bid", "ask"], [p.kind for p in parse_frame(frame)])

    def test_bytes_that_cannot_be_placed_are_kept_whole_as_unknown(self):
        truncated = depth_packet(BID, BIDS)[:1000]
        [packet] = parse_frame(truncated)
        self.assertEqual(("unknown", truncated), (packet.kind, packet.raw))

        frame = depth_packet(BID, BIDS) + struct.pack("<hBBiI", 20, 99, 2, 1, 0) + b"12345678"
        bid, unknown = parse_frame(frame)
        self.assertEqual(("bid", "unknown", 99, 20), (bid.kind, unknown.kind, unknown.code, len(unknown.raw)))

    def test_a_disconnect_reason_is_read_from_either_place(self):
        [doc] = parse_frame(disconnect_packet(805))
        [sdk] = parse_frame(disconnect_packet(806, sdk_reading=True))
        self.assertEqual(("disconnect", 805), (doc.kind, doc.reason))
        self.assertEqual(("disconnect", 806), (sdk.kind, sdk.reason))

    def test_a_price_off_the_paisa_or_a_number_too_large_is_flagged_not_dropped(self):
        [packet] = parse_frame(depth_packet(BID, [(26012.333, 650, 3)]))
        self.assertEqual(((2601233, 650, 3),), packet.levels)
        self.assertIn("not a whole paisa", packet.odd)

        [packet] = parse_frame(depth_packet(BID, [(26012.3, 2**32 - 1, 3)]))
        self.assertEqual(((2601230, 2**31 - 1, 3),), packet.levels)
        self.assertIn("too large", packet.odd)

    def test_the_subscribe_message_names_one_instrument(self):
        self.assertEqual({"RequestCode": 23, "ExchangeSegment": "NSE_FNO", "SecurityId": "58875"},
                         subscribe_message("NSE_FNO", NIFTY_DEC))


class BookTests(unittest.TestCase):

    def test_a_diff_applied_to_the_book_before_gives_the_book_after(self):
        rng = random.Random(7)
        for _ in range(200):
            before = {2601000 + 10 * rng.randrange(60): (65 * rng.randint(1, 30), rng.randint(1, 9)) for _ in range(40)}
            after = dict(before)
            for price in rng.sample(sorted(after), 5):
                del after[price]
            for _ in range(5):
                after[2601000 + 10 * rng.randrange(60)] = (65 * rng.randint(1, 30), rng.randint(1, 9))
            self.assertEqual(after, apply(dict(before), diff(before, after)))

    def test_a_level_that_left_is_a_quantity_of_zero_and_an_unmoved_one_is_not_there(self):
        before = {2601230: (650, 3), 2601220: (1300, 5)}
        after = {2601230: (325, 2), 2601210: (65, 1)}
        self.assertEqual({(2601230, 325, 2), (2601210, 65, 1), (2601220, 0, 0)}, set(diff(before, after)))
        self.assertEqual([], diff(after, dict(after)))

    def test_the_summary_is_the_side_after_the_row(self):
        book = {2601230: (650, 3), 2601220: (1300, 5), 2601200: (65, 1)}
        self.assertEqual({"bestPrice": 2601230, "bestQuantity": 650, "edgePrice": 2601200, "levels": 3,
                          "totalQuantity": 2015, "totalOrders": 9}, summary("bid", book))
        self.assertEqual((2601200, 2601230), (summary("ask", book)["bestPrice"], summary("ask", book)["edgePrice"]))
        self.assertEqual(0, summary("ask", {})["levels"])


AT = datetime(2026, 12, 7, 3, 45, 0, 250000, tzinfo=timezone.utc)      # 09:15:00.25 IST


def levels(rows):
    return tuple((round(p * 100), q, o) for p, q, o in rows)


class SideBookTests(unittest.TestCase):

    def test_the_first_packet_is_a_snapshot_then_only_what_moved_then_a_snapshot_a_minute_on(self):
        book = SideBook("bid", snapshot_every=60.0, min_interval=0.0)

        first = book.take(levels(BIDS), AT, 0.0, 1)
        self.assertEqual(("snapshot", 1, [2601230, 2601220, 2601200]), (first["kind"], first["seq"], first["prices"]))
        self.assertEqual("2026-12-07T03:45:00.250000Z", first["receivedUtc"])

        self.assertIsNone(book.take(levels(BIDS), AT, 0.2, 1))          # the same book: nothing stored

        moved = levels([(26012.4, 130, 1), (26012.3, 325, 2), (26012.2, 1300, 5)])
        change = book.take(moved, AT, 0.4, 1)
        self.assertEqual("change", change["kind"])
        self.assertEqual(2, change["seq"])
        # best first: the new best bid, the old best partly taken, the edge level gone
        self.assertEqual([2601240, 2601230, 2601200], change["prices"])
        self.assertEqual([130, 325, 0], change["quantities"])
        self.assertEqual((2601240, 3, 1755), (change["bestPrice"], change["levels"], change["totalQuantity"]))
        json.dumps(change)                                               # it must go as JSON

        again = book.take(moved, AT, 60.4, 1)
        self.assertEqual(("snapshot", 3), (again["kind"], again["seq"]))

    def test_an_ask_book_is_stored_best_first_from_the_lowest_price(self):
        row = SideBook("ask", 60.0, 0.0).take(levels(list(reversed(ASKS))), AT, 0.0, 1)
        self.assertEqual([2601240, 2601250], row["prices"])

    def test_a_minimum_interval_holds_the_newest_book_and_stores_the_net_change_later(self):
        book = SideBook("bid", snapshot_every=60.0, min_interval=0.5)
        book.take(levels(BIDS), AT, 0.0, 1)
        self.assertIsNone(book.take(levels([(26012.3, 700, 4)] + BIDS[1:]), AT, 0.1, 1))
        self.assertIsNone(book.take(levels([(26012.3, 800, 5)] + BIDS[1:]), AT, 0.2, 1))
        self.assertIsNone(book.release(0.3))                             # not yet

        row = book.release(0.6)

        self.assertEqual(("change", [2601230], [800]), (row["kind"], row["prices"], row["quantities"]))
        self.assertIsNone(book.release(5.0))

    def test_a_forced_release_stores_what_is_held_at_once(self):
        book = SideBook("bid", 60.0, 0.5)
        book.take(levels(BIDS), AT, 0.0, 1)
        book.take(levels(BIDS[:2]), AT, 0.1, 1)
        self.assertEqual([2601200], book.release(0.1, force=True)["prices"])


class Clock:
    def __init__(self, start):
        self.now = start

    def __call__(self):
        return self.now


SESSION = "2026-12-07"
START = datetime(2026, 12, 7, 3, 43, tzinfo=timezone.utc)        # 09:13 IST
UNTIL = datetime(2026, 12, 7, 10, 17, tzinfo=timezone.utc)       # 15:47 IST
TOKEN = "eyJ.secret-token.sig"
OTHER_TOKEN = "eyJ.another-token.sig"
CLIENT = "1100000000"
NIFTY = Instrument("NSE_FNO", NIFTY_DEC, "NSE:NIFTY26DECFUT")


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


class RecorderTests(unittest.TestCase):

    def setUp(self):
        FakeApp.instances, FakeApp.open_now, FakeApp.most_open = [], 0, 0
        FakeApp.release = threading.Event()
        self.addCleanup(lambda: FakeApp.release.set())
        self.lines, self.posted, self.slept = [], [], []
        self.dir = TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)

    def writer(self, post=None):
        return BatchWriter(post or self.posted.extend, self.lines.append, Path(self.dir.name), f"dhan-depth200-{SESSION}",
                           noun="row", sleep=lambda s: None)

    def recorder(self, apps, credentials=None, clock=None, writer=None):
        """apps: one dict of FakeApp options per connect, in order."""
        plays = iter(apps)
        clock = clock or Clock(START)
        given = iter(credentials or [(CLIENT, TOKEN, "the API (sign-in)")] * 20)

        def factory(url, **handlers):
            options = next(plays)
            return FakeApp(url, frames=options.get("frames", ()), then=options.get("then", "close"), clock=clock, **handlers)

        return DepthRecorder(SESSION, UNTIL, NIFTY, lambda: next(given), writer or self.writer(),
                             app_factory=factory, now=clock, monotonic=lambda: 100.0,
                             sleep=self.slept.append, say=self.lines.append)

    def test_a_session_is_recorded_and_ends_with_dhans_disconnect(self):
        moved = [(26012.3, 325, 2)] + BIDS[1:]
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS), depth_packet(ASK, ASKS),
                                              depth_packet(BID, moved), depth_packet(ASK, ASKS)],
                                   "then": "window-ends"}])

        self.assertEqual(EXIT_RECORDED, recorder.run())

        [app] = FakeApp.instances
        self.assertEqual({"RequestCode": 23, "ExchangeSegment": "NSE_FNO", "SecurityId": "58875"}, app.sent[0])
        self.assertEqual({"RequestCode": 12}, app.sent[-1])
        self.assertTrue(app.url.startswith("wss://full-depth-api.dhan.co/twohundreddepth?"))
        self.assertEqual([("snapshot", "bid", 1), ("snapshot", "ask", 1), ("change", "bid", 2)],
                         [(r["kind"], r["side"], r["seq"]) for r in self.posted])
        # The first packet of each side on a connection keeps its bytes; the rest do not.
        self.assertEqual(depth_packet(BID, BIDS), base64.b64decode(self.posted[0]["raw"]))
        self.assertNotIn("raw", self.posted[2])
        self.assertEqual(([2601230], [325]), (self.posted[2]["prices"], self.posted[2]["quantities"]))

    def test_the_token_is_never_said(self):
        recorder = self.recorder([{"frames": ["Token " + TOKEN + " for " + CLIENT + " rejected"], "then": "window-ends"}])
        recorder.run()
        said = "\n".join(self.lines)
        self.assertNotIn(TOKEN, said)
        self.assertNotIn(CLIENT, said)
        self.assertIn("***", said)
        self.assertIn(TOKEN, FakeApp.instances[0].url)      # in the socket's address, as Dhan wants it, and nowhere else

    def test_a_window_with_nothing_streamed_says_so(self):
        self.assertEqual(EXIT_NOTHING, self.recorder([{"then": "window-ends"}]).run())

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
                               {"frames": [depth_packet(BID, BIDS)], "then": "window-ends"}],
                              credentials=[(CLIENT, TOKEN, "the API"), (CLIENT, OTHER_TOKEN, "the API")])
        self.assertEqual(EXIT_RECORDED, fresh.run())
        self.assertEqual(2, len(FakeApp.instances))
        self.assertIn(OTHER_TOKEN, FakeApp.instances[1].url)

    def test_drops_are_reconnected_after_growing_pauses_and_at_most_ten_times(self):
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS)]} for _ in range(12)])

        self.assertEqual(EXIT_FAILED, recorder.run())

        self.assertEqual(DepthRecorder.MAX_CONNECTS, len(FakeApp.instances))
        self.assertEqual([5, 10, 20, 40, 80, 120, 120, 120, 120], self.slept)
        self.assertTrue(any("connects used up" in line for line in self.lines))

    def test_it_never_has_two_sockets_open(self):
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS)]} for _ in range(3)]
                                 + [{"frames": [depth_packet(BID, BIDS)], "then": "window-ends"}])
        recorder.run()
        self.assertEqual(4, len(FakeApp.instances))
        self.assertEqual(1, FakeApp.most_open)

    def test_a_socket_that_will_not_close_is_never_followed_by_another(self):
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS)], "then": "stuck"}, {"then": "window-ends"}])
        recorder.SOCKET_END_SECONDS = 0.2
        clock = recorder._now

        def end_the_window():
            clock.now = UNTIL
        threading.Timer(0.1, end_the_window).start()

        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual(1, len(FakeApp.instances))
        self.assertTrue(any("not opening another" in line for line in self.lines))

    def test_every_connection_starts_each_side_from_a_snapshot(self):
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS), depth_packet(ASK, ASKS)]},
                                  {"frames": [depth_packet(BID, BIDS), depth_packet(ASK, ASKS)], "then": "window-ends"}])
        self.assertEqual(EXIT_RECORDED, recorder.run())
        self.assertEqual([("snapshot", "bid", 1, 1), ("snapshot", "ask", 1, 1), ("snapshot", "bid", 2, 2), ("snapshot", "ask", 2, 2)],
                         [(r["kind"], r["side"], r["seq"], r["connection"]) for r in self.posted])

    def test_no_token_opens_no_socket(self):
        recorder = DepthRecorder(SESSION, UNTIL, NIFTY, lambda: None, self.writer(), app_factory=None,
                                 now=Clock(START), sleep=self.slept.append, say=self.lines.append)
        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual([], FakeApp.instances)

    def test_rows_the_api_cannot_take_end_in_a_file_and_the_run_fails(self):
        def down(_rows):
            raise ConnectionError("API down")

        writer = self.writer(post=down)
        writer.RETRY_PAUSE_SECONDS = 0.01
        writer.CLOSE_DEADLINE_SECONDS = 0
        recorder = self.recorder([{"frames": [depth_packet(BID, BIDS)], "then": "window-ends"}], writer=writer)

        self.assertEqual(EXIT_FAILED, recorder.run())
        [spilled] = list(Path(self.dir.name).glob("dhan-depth200-2026-12-07-unstored-*.jsonl"))
        [line] = spilled.read_text(encoding="utf-8").splitlines()
        self.assertEqual("snapshot", json.loads(line)["kind"])

    def test_the_minute_line_says_packets_bytes_rows_and_reconnects(self):
        recorder = self.recorder([])
        recorder._writer.start()
        recorder.connects = 2
        state = {"credentials": False}
        recorder._on_frame(depth_packet(BID, BIDS), 1, state)
        recorder._on_frame(depth_packet(BID, BIDS), 1, state)
        recorder._on_frame(depth_packet(ASK, ASKS), 1, state)

        recorder._say_minute()
        recorder._writer.close()

        line = self.lines[-1]
        for part in ("3 depth packet(s) (2 bid, 1 ask, 1 unchanged)", "0.01 MB received", "2 row(s) (2 snapshot, 0 change",
                     "390-minute session", "connects 2, reconnects 1"):
            self.assertIn(part, line)


class WriterTests(unittest.TestCase):

    def test_past_its_bound_the_oldest_rows_go_to_a_file_and_the_books_resync(self):
        resyncs = []

        def down(_rows):
            raise ConnectionError("API down")

        with TemporaryDirectory() as d:
            writer = BatchWriter(down, lambda line: None, Path(d), "dhan-depth200-x", noun="row", max_pending=3,
                                 on_spill=lambda: resyncs.append(1))
            for i in range(5):
                writer.put({"seq": i})
            self.assertFalse(writer.flush_once())
            [spilled] = list(Path(d).glob("*.jsonl"))
            self.assertEqual([0, 1], [json.loads(line)["seq"] for line in spilled.read_text().splitlines()])
        self.assertEqual((1, 2, 3), (len(resyncs), writer.unstored, writer.waiting))

    def test_a_resync_makes_each_side_start_again_from_a_snapshot(self):
        recorder = DepthRecorder(SESSION, UNTIL, NIFTY, lambda: None, None, now=Clock(START), say=lambda line: None)
        for book in recorder._books.values():
            book.snapshot_due = False
        recorder.resync()
        self.assertTrue(all(book.snapshot_due for book in recorder._books.values()))


class SizingTests(unittest.TestCase):

    def test_a_row_costs_its_overhead_and_twelve_bytes_a_level(self):
        self.assertEqual(250, stored_bytes(1, 0))
        self.assertEqual(10 * 250 + 150 * 12, stored_bytes(10, 150))
        self.assertEqual(390 * 1_000_000, session_bytes(1_000_000, 390))

    def test_changes_are_far_smaller_than_what_dhan_sends(self):
        # Ten packets a second a side, fifteen levels moved in each: a change row
        # against two 3,212-byte packets.
        raw = 2 * 10 * dhan_depth.FULL_PACKET_SIZE
        rows = stored_bytes(2 * 10, 2 * 10 * 15)
        self.assertLess(rows * 7, raw)


class ArgumentTests(unittest.TestCase):

    ARGS = ["--session", SESSION, "--segment", "NSE_FNO", "--security-id", "58875", "--symbol", "NSE:NIFTY26DECFUT"]

    def test_until_needs_a_zone(self):
        with self.assertRaises(ValueError):
            dhan_depth._parse_until("2026-12-07T10:17:00")
        self.assertEqual(UNTIL, dhan_depth._parse_until("2026-12-07T10:17:00Z"))

    def test_a_window_already_over_opens_nothing(self):
        # Returns before the lock, the API or a socket is touched.
        self.assertEqual(EXIT_NOTHING, dhan_depth.main(self.ARGS[:1] + ["2020-01-01"] + self.ARGS[2:]
                                                       + ["--until", "2020-01-01T10:17:00Z"]))

    def test_nonsense_is_refused_before_anything_opens(self):
        self.assertEqual(EXIT_FAILED, dhan_depth.main(self.ARGS[:5] + ["0"] + self.ARGS[6:] + ["--until", "2030-01-01T10:17:00Z"]))

    def test_the_exit_codes_match_the_api(self):
        # DhanDepth200Schedule.ReadExit (C#) reads these numbers.
        self.assertEqual((0, 1, 3, 4, 5), (EXIT_RECORDED, EXIT_FAILED, EXIT_NOTHING, EXIT_REFUSED, EXIT_BUSY))


if __name__ == "__main__":
    unittest.main()
