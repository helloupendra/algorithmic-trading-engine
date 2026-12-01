"""
The closing-auction recorder (market_data/live/dhan_cas.py): its parser, its
subscribe messages, what it posts, and how a day's recording ends.

No packet here was captured from Dhan, and none could be: the auction starts on
7 Dec 2026. Every packet is built with struct.pack from the byte tables on Dhan's
"CAS Live Feed" page, written out field by field below, so these tests pin the
reading of that page, not Dhan's behaviour. Every packet is also stored with its
bytes, which is what makes a wrong reading recoverable.

No test reaches the network, the repository's .env or a real socket: the API,
the credentials and the websocket are fakes.
"""

import base64
import json
import struct
import threading
import unittest
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory

import _bootstrap  # noqa: F401

from market_data.live import dhan_cas
from market_data.live.dhan_cas import (EXIT_FAILED, EXIT_NOTHING, EXIT_RECORDED, EXIT_REFUSED, BatchRefused,
                                       CasRecorder, PacketWriter, parse_frame, subscribe_messages, to_wire)

RELIANCE = 2885
NSE_EQ = 1
IDX_I = 0
CAS_CODE = 9          # Dhan's page does not say which code the CAS packet carries; any value must do


def header(code, length, segment, security_id):
    """Bytes 0-7: code (byte), message length (int16), segment (byte), security id (int32)."""
    return struct.pack("<BhBi", code, length, segment, security_id)


def cas_packet(security_id=RELIANCE, iep=1452.6, buy=120_000, sell=95_000, imbalance=25_000, reference=1449.3,
               depth=None, code=CAS_CODE, length=128, segment=NSE_EQ):
    """The 128-byte instrument packet, from the page's table."""
    depth = depth or [(1000 + i, 900 + i, 10 + i, 9 + i, 1452.5 - i * 0.05, 1452.7 + i * 0.05) for i in range(5)]
    body = header(code, length, segment, security_id)
    body += struct.pack("<f", iep)                     # 8-11   IEP, float32
    body += struct.pack("<i", buy)                     # 12-15  total buy qty at IEP, int32
    body += struct.pack("<i", sell)                    # 16-19  total sell qty at IEP, int32
    for bid_qty, ask_qty, bid_orders, ask_orders, bid, ask in depth:   # 20-119, 5 x 20 bytes
        body += struct.pack("<i", bid_qty)             #   0-3   bid quantity, int32
        body += struct.pack("<i", ask_qty)             #   4-7   ask quantity, int32
        body += struct.pack("<h", bid_orders)          #   8-9   bid orders, int16
        body += struct.pack("<h", ask_orders)          #   10-11 ask orders, int16
        body += struct.pack("<f", bid)                 #   12-15 bid price, float32
        body += struct.pack("<f", ask)                 #   16-19 ask price, float32
    body += struct.pack("<i", imbalance)               # 120-123 imbalance qty at IEP, int32
    body += struct.pack("<f", reference)               # 124-127 reference price, float32
    assert len(body) == 128
    return body


def index_packet(name=b"Nifty 50", value=24_512.35, code=CAS_CODE, segment=IDX_I):
    """The 33-byte index packet: length FIRST, then the code (the page warns the order differs)."""
    body = struct.pack("<h", 33)                       # 0-1   message length, int16
    body += struct.pack("<B", code)                    # 2     feed response code, uint8
    body += struct.pack("<B", segment)                 # 3     exchange segment, uint8
    body += name.ljust(21, b"\x00")                    # 4-24  index name, 21 bytes
    body += struct.pack("<d", value)                   # 25-32 indicative close, float64
    assert len(body) == 33
    return body


def disconnect_packet(reason):
    return header(50, 10, NSE_EQ, 0) + struct.pack("<h", reason)


class ParserTests(unittest.TestCase):

    def test_an_instrument_packet_is_read_field_by_field(self):
        raw = cas_packet()
        [packet] = parse_frame(raw)

        self.assertEqual("instrument", packet["kind"])
        self.assertEqual(CAS_CODE, packet["code"])
        self.assertEqual("NSE_EQ", packet["segment"])
        self.assertEqual(RELIANCE, packet["securityId"])
        self.assertEqual(1452.6, packet["iep"])               # float32 1452.5999755859375, back to the tick
        self.assertEqual(120_000, packet["buyQuantity"])
        self.assertEqual(95_000, packet["sellQuantity"])
        self.assertEqual(25_000, packet["imbalanceQuantity"])
        self.assertEqual(1449.3, packet["referencePrice"])
        self.assertEqual([1000, 900, 10, 9, 1452.5, 1452.7], packet["depth"][0])
        self.assertEqual([1004, 904, 14, 13, 1452.3, 1452.9], packet["depth"][4])
        self.assertEqual(raw, packet["raw"])

    def test_a_sell_side_imbalance_reads_negative(self):
        [packet] = parse_frame(cas_packet(imbalance=-40_000))
        self.assertEqual(-40_000, packet["imbalanceQuantity"])

    def test_no_iep_yet_is_no_price_not_zero(self):
        [packet] = parse_frame(cas_packet(iep=0.0, reference=0.0))
        self.assertIsNone(packet["iep"])
        self.assertIsNone(packet["referencePrice"])

    def test_the_index_packet_is_told_by_its_own_header(self):
        raw = index_packet()
        [packet] = parse_frame(raw)

        self.assertEqual("index", packet["kind"])
        self.assertEqual(CAS_CODE, packet["code"])
        self.assertEqual("IDX_I", packet["segment"])
        self.assertEqual("Nifty 50", packet["indexName"])
        self.assertEqual(24_512.35, packet["indicativeClose"])
        self.assertEqual(raw, packet["raw"])

    def test_a_message_length_of_the_payload_alone_is_read_the_same(self):
        # Should Dhan count the length without the header (120), the packet is the same.
        [packet] = parse_frame(cas_packet(length=120))
        self.assertEqual("instrument", packet["kind"])
        self.assertEqual(1452.6, packet["iep"])

    def test_stacked_packets_in_one_frame_are_each_read_with_their_own_bytes(self):
        first, second, index = cas_packet(), cas_packet(security_id=1333, iep=1700.05), index_packet(b"Nifty Bank", 52_100.4)
        packets = parse_frame(first + second + index)

        self.assertEqual(["instrument", "instrument", "index"], [p["kind"] for p in packets])
        self.assertEqual([RELIANCE, 1333], [p["securityId"] for p in packets[:2]])
        self.assertEqual(1700.05, packets[1]["iep"])
        self.assertEqual([first, second, index], [p["raw"] for p in packets])

    def test_a_disconnect_carries_its_reason(self):
        [packet] = parse_frame(disconnect_packet(805))
        self.assertEqual("disconnect", packet["kind"])
        self.assertEqual(805, packet["reason"])

    def test_bytes_that_fit_no_layout_are_kept_whole_as_unknown(self):
        odd = header(77, 64, NSE_EQ, RELIANCE) + bytes(56)          # 64 bytes, a layout nobody documented
        packets = parse_frame(cas_packet() + odd)

        self.assertEqual(["instrument", "unknown"], [p["kind"] for p in packets])
        self.assertEqual(odd, packets[1]["raw"])
        self.assertEqual(77, packets[1]["code"])

    def test_a_live_feed_packet_on_this_socket_is_stepped_over_not_read_as_an_auction(self):
        prev_close = header(6, 16, NSE_EQ, RELIANCE) + struct.pack("<fI", 1440.0, 0)
        packets = parse_frame(prev_close + cas_packet())
        self.assertEqual(["unknown", "instrument"], [p["kind"] for p in packets])
        self.assertEqual(prev_close, packets[0]["raw"])
        self.assertEqual(6, packets[0]["code"])


class MessageTests(unittest.TestCase):

    def test_subscriptions_use_code_23_and_at_most_100_instruments_a_message(self):
        instruments = [("NSE_EQ", i) for i in range(1, 251)]
        messages = subscribe_messages(instruments)

        self.assertEqual([100, 100, 50], [m["InstrumentCount"] for m in messages])
        self.assertTrue(all(m["RequestCode"] == 23 for m in messages))
        self.assertEqual({"ExchangeSegment": "NSE_EQ", "SecurityId": "1"}, messages[0]["InstrumentList"][0])
        self.assertTrue(all(len(m["InstrumentList"]) == m["InstrumentCount"] for m in messages))

    def test_what_is_posted_carries_the_bytes_the_time_and_the_symbol(self):
        raw = cas_packet()
        [packet] = parse_frame(raw)
        at = datetime(2026, 12, 7, 10, 1, 2, 500000, tzinfo=timezone.utc)
        wire = to_wire(packet, at, {("NSE_EQ", RELIANCE): "NSE:RELIANCE-EQ"})

        self.assertEqual(raw, base64.b64decode(wire["raw"]))
        self.assertEqual("2026-12-07T10:01:02.500000Z", wire["receivedUtc"])
        self.assertEqual("NSE:RELIANCE-EQ", wire["symbol"])
        self.assertEqual(1452.6, wire["iep"])
        json.dumps(wire)                                            # it must go as JSON

    def test_a_packet_for_something_not_asked_for_has_no_symbol(self):
        [packet] = parse_frame(cas_packet(security_id=99))
        wire = to_wire(packet, datetime(2026, 12, 7, 10, 1, tzinfo=timezone.utc), {("NSE_EQ", RELIANCE): "NSE:RELIANCE-EQ"})
        self.assertNotIn("symbol", wire)


class FakeApp:
    """
    A websocket-client WebSocketApp stand-in. It opens, plays its frames, then
    either Dhan closes it (then="close"), or the clock reaches the end of the
    window and it waits for the recorder to close it (then="window-ends").
    """

    instances = []

    def __init__(self, url, on_open, on_message, on_error, on_close, frames=(), then="close", clock=None):
        self.url, self.on_open, self.on_message, self.on_error, self.on_close = url, on_open, on_message, on_error, on_close
        self.frames, self.then, self.clock = list(frames), then, clock
        self.sent, self.closed = [], threading.Event()
        FakeApp.instances.append(self)

    def send(self, text):
        self.sent.append(json.loads(text))

    def run_forever(self):
        self.on_open(self)
        for frame in self.frames:
            self.on_message(self, frame)
        if self.then == "window-ends":
            self.clock.now = UNTIL
            self.closed.wait(10)
            self.on_close(self, 1000, "closed by us")
        else:
            self.on_close(self, 1000, "bye")

    def close(self):
        self.closed.set()


class FakeApi:
    def __init__(self, instruments=None, warnings=()):
        self.instruments = instruments if instruments is not None else [
            {"symbol": "NSE:RELIANCE-EQ", "segment": "NSE_EQ", "securityId": RELIANCE, "kind": "stock"},
            {"symbol": "NSE:NIFTY50-INDEX", "segment": "IDX_I", "securityId": 13, "kind": "index"},
        ]
        self.warnings = list(warnings)

    def universe(self):
        return {"instruments": self.instruments, "warnings": self.warnings}


class Clock:
    def __init__(self, start):
        self.now = start

    def __call__(self):
        return self.now


SESSION = "2026-12-07"
START = datetime(2026, 12, 7, 9, 58, tzinfo=timezone.utc)        # 15:28 IST
UNTIL = datetime(2026, 12, 7, 10, 12, tzinfo=timezone.utc)       # 15:42 IST
TOKEN = "eyJ.secret-token.sig"
CLIENT = "1100000000"


class RecorderTests(unittest.TestCase):

    def setUp(self):
        FakeApp.instances = []
        self.lines = []
        self.posted = []
        self.dir = TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)

    def writer(self, post=None):
        return PacketWriter(post or (lambda body: self.posted.extend(body["packets"])), SESSION, self.lines.append,
                            Path(self.dir.name), sleep=lambda s: None)

    def recorder(self, apps, api=None, credentials=(CLIENT, TOKEN, "the API (sign-in)"), clock=None, writer=None):
        """apps: one dict of FakeApp options per connect, in order."""
        plays = iter(apps)
        clock = clock or Clock(START)

        def factory(url, **handlers):
            options = next(plays)
            return FakeApp(url, frames=options.get("frames", ()), then=options.get("then", "close"), clock=clock, **handlers)

        return CasRecorder(SESSION, UNTIL, api or FakeApi(), lambda: credentials, writer or self.writer(),
                           app_factory=factory, now=clock, sleep=lambda s: None, say=self.lines.append)

    def test_a_window_with_auction_packets_is_recorded_and_ends_with_dhans_disconnect(self):
        recorder = self.recorder([{"frames": [cas_packet(), index_packet()], "then": "window-ends"}])

        self.assertEqual(EXIT_RECORDED, recorder.run())

        [app] = FakeApp.instances
        self.assertEqual(23, app.sent[0]["RequestCode"])
        self.assertEqual([{"ExchangeSegment": "NSE_EQ", "SecurityId": str(RELIANCE)}], app.sent[0]["InstrumentList"])
        self.assertEqual([{"ExchangeSegment": "IDX_I", "SecurityId": "13"}], app.sent[1]["InstrumentList"])
        self.assertEqual({"RequestCode": 12}, app.sent[-1])
        self.assertEqual(["instrument", "index"], [p["kind"] for p in self.posted])
        self.assertEqual("NSE:RELIANCE-EQ", self.posted[0]["symbol"])

    def test_the_token_is_never_said(self):
        recorder = self.recorder([{"frames": ["Token " + TOKEN + " rejected"], "then": "window-ends"}])
        recorder.run()
        said = "\n".join(self.lines)
        self.assertNotIn(TOKEN, said)
        self.assertNotIn(CLIENT, said)
        self.assertIn("***", said)
        # It is in the socket's address, as Dhan wants it, and nowhere else.
        self.assertIn(TOKEN, FakeApp.instances[0].url)

    def test_a_window_with_nothing_streamed_says_so(self):
        recorder = self.recorder([{"frames": [], "then": "window-ends"}])
        self.assertEqual(EXIT_NOTHING, recorder.run())

    def test_805_stops_the_day_without_reconnecting(self):
        recorder = self.recorder([{"frames": [disconnect_packet(805)]}])
        self.assertEqual(EXIT_REFUSED, recorder.run())
        self.assertEqual(1, len(FakeApp.instances))
        self.assertTrue(any("805" in line and "Not reconnecting" in line for line in self.lines))

    def test_an_expired_token_stops_the_day_too(self):
        recorder = self.recorder([{"frames": [disconnect_packet(807)]}])
        self.assertEqual(EXIT_REFUSED, recorder.run())
        self.assertEqual(1, len(FakeApp.instances))

    def test_a_drop_right_after_the_indices_reconnects_without_them(self):
        recorder = self.recorder([
            {"frames": []},                                            # closes at once, nothing streamed
            {"frames": [cas_packet()], "then": "window-ends"},
        ])
        self.assertEqual(EXIT_RECORDED, recorder.run())

        first, second = FakeApp.instances
        self.assertEqual(2, len([m for m in first.sent if m.get("RequestCode") == 23]))
        self.assertEqual(1, len([m for m in second.sent if m.get("RequestCode") == 23]))
        self.assertEqual("NSE_EQ", second.sent[0]["InstrumentList"][0]["ExchangeSegment"])

    def test_reconnects_are_bounded(self):
        recorder = self.recorder([{"frames": [cas_packet()]} for _ in range(10)])
        recorder.run()
        self.assertEqual(CasRecorder.MAX_CONNECTS, len(FakeApp.instances))

    def test_no_token_records_nothing_and_opens_no_socket(self):
        recorder = self.recorder([], credentials=None)
        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual([], FakeApp.instances)

    def test_an_empty_universe_opens_no_socket(self):
        recorder = self.recorder([], api=FakeApi(instruments=[], warnings=["no F&O stock is listed"]))
        self.assertEqual(EXIT_FAILED, recorder.run())
        self.assertEqual([], FakeApp.instances)
        self.assertTrue(any("no F&O stock is listed" in line for line in self.lines))

    def test_packets_the_api_cannot_take_end_in_a_file_and_the_run_fails(self):
        def down(_body):
            raise ConnectionError("API down")

        writer = self.writer(post=down)
        writer.RETRY_PAUSE_SECONDS = 0.01
        writer.CLOSE_DEADLINE_SECONDS = 0
        recorder = self.recorder([{"frames": [cas_packet()], "then": "window-ends"}], writer=writer)

        self.assertEqual(EXIT_FAILED, recorder.run())
        [spilled] = list(Path(self.dir.name).glob("dhan-cas-2026-12-07-unstored-*.jsonl"))
        [line] = spilled.read_text(encoding="utf-8").splitlines()
        self.assertEqual(cas_packet(), base64.b64decode(json.loads(line)["raw"]))


class WriterTests(unittest.TestCase):

    def test_a_failed_post_keeps_its_packets_for_the_next(self):
        calls = []

        def flaky(body):
            calls.append(len(body["packets"]))
            if len(calls) == 1:
                raise ConnectionError("blip")

        with TemporaryDirectory() as d:
            lines = []
            writer = PacketWriter(flaky, SESSION, lines.append, Path(d))
            writer.put({"kind": "instrument", "raw": "AA=="})
            self.assertFalse(writer.flush_once())
            writer.put({"kind": "index", "raw": "AA=="})
            self.assertTrue(writer.flush_once())

        self.assertEqual([1, 2], calls)
        self.assertEqual(2, writer.stored)
        self.assertEqual(["could not store 1 packet(s) yet (ConnectionError); they are kept and tried again",
                          "storing works again"], lines)

    def test_a_batch_the_api_refuses_is_written_out_not_retried_for_ever(self):
        def refuse(body):
            raise BatchRefused("kind is not one of ...")

        with TemporaryDirectory() as d:
            writer = PacketWriter(refuse, SESSION, lambda line: None, Path(d))
            writer.put({"kind": "instrument", "raw": "AA=="})
            self.assertTrue(writer.flush_once())
            self.assertEqual(1, writer.unstored)
            self.assertEqual(1, len(list(Path(d).glob("*.jsonl"))))


class ArgumentTests(unittest.TestCase):

    def test_until_needs_a_zone(self):
        with self.assertRaises(ValueError):
            dhan_cas._parse_until("2026-12-07T10:12:00")
        self.assertEqual(UNTIL, dhan_cas._parse_until("2026-12-07T10:12:00Z"))

    def test_a_window_already_over_opens_nothing(self):
        # Returns before the lock, the API or a socket is touched.
        self.assertEqual(EXIT_NOTHING, dhan_cas.main(["--session", "2020-01-01", "--until", "2020-01-01T10:12:00Z"]))

    def test_the_exit_codes_match_the_api(self):
        # DhanCasSchedule.ReadExit (C#) reads these numbers.
        self.assertEqual((0, 1, 3, 4), (EXIT_RECORDED, EXIT_FAILED, EXIT_NOTHING, EXIT_REFUSED))


if __name__ == "__main__":
    unittest.main()
