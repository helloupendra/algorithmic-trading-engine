"""
NSE's closing auction, from Dhan's CAS Live Feed, recorded by a process of its own.

From 7 Dec 2026 NSE's cash market ends its continuous session at 15:30 IST and
runs a closing auction to 15:40, closing at a random moment from 15:38 (SEBI
circular of 15 Oct 2026, para 4.2.1). Dhan streams the auction on its market-feed
endpoint (the ₹999 "Pro Traders" plan): per stock a 128-byte packet with the
indicative equilibrium price (IEP), the quantities at it, five levels of depth,
the imbalance and the reference price; per index a 33-byte packet with the
indicative close.

The API starts this at 15:28 IST on NSE trading days (DhanCasScheduler, off
unless Dhan:Cas:Enabled), and it exits by itself at --until (15:42):

    python -m market_data.live.dhan_cas --session 2026-12-07 --until 2026-12-07T10:12:00Z

What it does, in order:
  1. asks the API what to subscribe (GET /api/Dhan/cas/universe: the F&O stocks
     as NSE_EQ instruments, then the NSE indices) and for the day's Dhan token
     (GET /api/Dhan/session, the same as the live feed; .env as the fallback);
  2. opens ONE socket of its own on wss://api-feed.dhan.co and subscribes in CAS
     mode (request code 23), at most 100 instruments a message, the indices last
     and on their own;
  3. parses every frame and posts every packet, with its own bytes, to
     POST /api/Dhan/cas/packets about every two seconds, from a thread of its
     own so the socket is never kept waiting on the API;
  4. at --until sends Dhan's disconnect (code 12) and closes.

The live feed's process and socket are not touched. Dhan allows five sockets per
client id and a sixth disconnects the OLDEST with code 805, which could be the
live feed; this recorder is one socket for fourteen minutes, and it never
reconnects after an 805 or a refused token (docs/modules/dhan_connector.md,
"Closing auction").

The layouts are Dhan's documentation only: no auction had run when this was
written. Every packet is stored with its bytes, and a packet the parser cannot
place is stored as "unknown" with its bytes, so a day can be parsed again.

Exit codes, the contract with DhanCasSchedule.ReadExit (C#):
  0  recorded: auction packets were stored;
  3  nothing streamed: the window passed with no auction packet at all;
  4  refused: Dhan refused the token or the plan, 805, or another recorder runs;
  1  anything else (the API unreachable, packets left unstored, ...).

The token is never printed: every line that could carry text from elsewhere is
redacted first, and the socket's address is only ever shown without its query.
"""

from __future__ import annotations

import argparse
import base64
import json
import math
import os
import queue
import struct
import sys
import threading
import time
from collections import Counter
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from urllib.parse import urlencode

try:                                    # the one-recorder lock; not on Windows
    import fcntl
except ImportError:                     # pragma: no cover - Windows
    fcntl = None

FEED_URL = "wss://api-feed.dhan.co"

#: Request codes, from Dhan's CAS page. (Its annexure lists 23 as "Full Market
#: Depth"; that feed has an endpoint of its own, and on this one 23 is CAS.)
SUBSCRIBE_CAS = 23
UNSUBSCRIBE_CAS = 24
DISCONNECT_FEED = 12

#: Dhan refuses a subscribe message naming more than this many instruments.
MAX_PER_MESSAGE = 100

EXIT_RECORDED = 0
EXIT_FAILED = 1
EXIT_NOTHING = 3
EXIT_REFUSED = 4

#: The exchange segments, by the number a packet carries (as the live feed reads them).
SEGMENT_NAMES = {0: "IDX_I", 1: "NSE_EQ", 2: "NSE_FNO", 3: "NSE_CURRENCY", 4: "BSE_EQ", 5: "MCX_COMM",
                 7: "BSE_CURRENCY", 8: "BSE_FNO"}
SEGMENT_NUMBERS = {name: number for number, name in SEGMENT_NAMES.items()}

# ------------------------------------------------------------------ packets

#: Little-endian throughout, as on the live feed. Signed where Dhan's CAS page
#: says int32/int16: an imbalance may be a sell-side one.
HEADER = struct.Struct("<BHBI")             # response code, message length, segment, security id
HEADER_SIZE = HEADER.size                   # 8
CAS_HEAD = struct.Struct("<fii")            # IEP, total buy qty at IEP, total sell qty at IEP   (8-19)
DEPTH_LEVEL = struct.Struct("<iihhff")      # bid qty, ask qty, bid orders, ask orders, bid, ask (20 bytes)
CAS_TAIL = struct.Struct("<if")             # imbalance qty at IEP, reference price            (120-127)
CAS_PACKET_SIZE = 128
DEPTH_LEVELS = 5

#: The index packet's header is not the usual one: length first, then the code.
INDEX_PACKET = struct.Struct("<HBB21sd")    # length, response code, segment, name, indicative close
INDEX_PACKET_SIZE = INDEX_PACKET.size       # 33

DISCONNECT_CODE = 50
DISCONNECT_SIZE = HEADER_SIZE + 2
REASON = struct.Struct("<H")

#: Live-feed packets of a known size, should Dhan send one on this socket too:
#: stepped over as "unknown" packets with their bytes, not read as auction data.
FEED_PACKET_SIZES = {2: 16, 4: 50, 5: 12, 6: 16, 8: 162}

#: Disconnect reasons after which another connect would be refused again, or
#: would knock another of the account's sockets off (805: the account already
#: has five open). Never reconnected.
REFUSING_REASONS = {
    805: "too many sockets on this client id (Dhan disconnects the oldest when a sixth opens)",
    806: "the data plan is not active",
    807: "the access token expired",
    808: "authentication failed",
    809: "the access token is invalid",
    810: "the client id is invalid",
}

#: Prices arrive as float32 and are multiples of the tick: two decimals recover them.
PRICE_DECIMALS = 2


def _price(value):
    """A float32 price at two decimals; None for zero, negative or not a number (no price)."""
    if value is None or not math.isfinite(value) or value <= 0:
        return None
    return round(value, PRICE_DECIMALS)


def _number(value):
    """A depth price kept as sent, at two decimals, zero included (an empty level)."""
    return round(value, PRICE_DECIMALS) if math.isfinite(value) else None


def _place(data: bytes, offset: int):
    """
    (kind, size) of the packet starting at offset, or (None, 0) when the bytes
    there are not one the parser knows. The index packet is told by its own
    first two bytes, its length (33): no response code is 33, so a regular header
    never reads that way.
    """
    rest = len(data) - offset
    if rest >= INDEX_PACKET_SIZE and int.from_bytes(data[offset:offset + 2], "little") == INDEX_PACKET_SIZE:
        return "index", INDEX_PACKET_SIZE
    if rest >= HEADER_SIZE:
        code, length, _, _ = HEADER.unpack_from(data, offset)
        if code == DISCONNECT_CODE and rest >= DISCONNECT_SIZE:
            return "disconnect", DISCONNECT_SIZE
        # The message length is the whole packet on the live feed; read as
        # the payload alone it would be 120. A frame of exactly 128 bytes is one
        # packet whatever its length field says.
        if rest >= CAS_PACKET_SIZE and (length in (CAS_PACKET_SIZE, CAS_PACKET_SIZE - HEADER_SIZE) or rest == CAS_PACKET_SIZE):
            return "instrument", CAS_PACKET_SIZE
        size = FEED_PACKET_SIZES.get(code)
        if size is not None and rest >= size and length == size:
            return "feed", size
    if rest == INDEX_PACKET_SIZE:
        return "index", INDEX_PACKET_SIZE
    return None, 0


def parse_frame(data: bytes) -> list[dict]:
    """
    Every packet in one websocket frame, in order, each with its own bytes as
    "raw". Bytes the parser cannot place end the frame as one "unknown" packet
    holding all of them: nothing is ever dropped, and nothing is guessed.
    """
    data = bytes(data)
    packets, offset = [], 0
    while offset < len(data):
        kind, size = _place(data, offset)
        if kind is None:
            packets.append(_unknown(data[offset:]))
            break
        chunk = data[offset:offset + size]
        packets.append(_DECODERS[kind](chunk))
        offset += size
    return packets


def _decode_instrument(chunk: bytes) -> dict:
    code, _, segment, security_id = HEADER.unpack_from(chunk, 0)
    iep, buy, sell = CAS_HEAD.unpack_from(chunk, HEADER_SIZE)
    depth = []
    for level in range(DEPTH_LEVELS):
        bid_qty, ask_qty, bid_orders, ask_orders, bid, ask = DEPTH_LEVEL.unpack_from(chunk, 20 + level * DEPTH_LEVEL.size)
        depth.append([bid_qty, ask_qty, bid_orders, ask_orders, _number(bid), _number(ask)])
    imbalance, reference = CAS_TAIL.unpack_from(chunk, 120)
    return {
        "kind": "instrument", "code": code, "segment": SEGMENT_NAMES.get(segment, str(segment)),
        "securityId": security_id, "iep": _price(iep), "buyQuantity": buy, "sellQuantity": sell,
        "depth": depth, "imbalanceQuantity": imbalance, "referencePrice": _price(reference),
        "raw": chunk,
    }


def _decode_index(chunk: bytes) -> dict:
    _, code, segment, name, value = INDEX_PACKET.unpack_from(chunk, 0)
    return {
        "kind": "index", "code": code, "segment": SEGMENT_NAMES.get(segment, str(segment)),
        "indexName": name.split(b"\x00", 1)[0].decode("ascii", "replace").strip() or None,
        "indicativeClose": round(value, PRICE_DECIMALS) if math.isfinite(value) and value > 0 else None,
        "raw": chunk,
    }


def _decode_disconnect(chunk: bytes) -> dict:
    code, _, segment, security_id = HEADER.unpack_from(chunk, 0)
    (reason,) = REASON.unpack_from(chunk, HEADER_SIZE)
    return {"kind": "disconnect", "code": code, "segment": SEGMENT_NAMES.get(segment, str(segment)),
            "securityId": security_id, "reason": reason, "raw": chunk}


def _decode_feed(chunk: bytes) -> dict:
    code, _, segment, security_id = HEADER.unpack_from(chunk, 0)
    return {"kind": "unknown", "code": code, "segment": SEGMENT_NAMES.get(segment, str(segment)),
            "securityId": security_id, "raw": chunk}


def _unknown(chunk: bytes) -> dict:
    packet = {"kind": "unknown", "raw": chunk}
    if len(chunk) >= 1:
        packet["code"] = chunk[0]
    return packet


_DECODERS = {"instrument": _decode_instrument, "index": _decode_index, "disconnect": _decode_disconnect,
             "feed": _decode_feed}


def subscribe_messages(instruments, code=SUBSCRIBE_CAS) -> list[dict]:
    """The subscribe (or delete) messages for (segment name, security id) pairs, at most 100 each."""
    items = list(instruments)
    return [{
        "RequestCode": code,
        "InstrumentCount": len(batch),
        "InstrumentList": [{"ExchangeSegment": segment, "SecurityId": str(security_id)} for segment, security_id in batch],
    } for batch in (items[i:i + MAX_PER_MESSAGE] for i in range(0, len(items), MAX_PER_MESSAGE))]


def to_wire(packet: dict, received_utc: datetime, symbols: dict) -> dict:
    """A parsed packet as the API takes it: the bytes in base64, the symbol it was subscribed as."""
    body = {k: v for k, v in packet.items() if k != "raw" and v is not None}
    body["raw"] = base64.b64encode(packet["raw"]).decode("ascii")
    body["receivedUtc"] = received_utc.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")
    segment, security_id = packet.get("segment"), packet.get("securityId")
    if segment in SEGMENT_NUMBERS and security_id is not None:
        symbol = symbols.get((segment, security_id))
        if symbol:
            body["symbol"] = symbol
    return body


# ---------------------------------------------------------------- the recorder

IST = timezone(timedelta(hours=5, minutes=30))


def _ist(moment: datetime) -> str:
    return f"{moment.astimezone(IST):%H:%M:%S} IST"


class BatchRefused(Exception):
    """The API answered a batch with 400: it will never take it as it is."""


class PacketWriter:
    """
    Posts packets to the API from a thread of its own, about every two seconds.
    A post that fails keeps its packets for the next try: nothing is dropped.
    What is still unstored when the process ends, or a batch the API refuses as
    such, is written to a file and named.
    """

    POST_EVERY_SECONDS = 2.0
    MAX_PER_POST = 2000
    RETRY_PAUSE_SECONDS = 5.0

    #: How long the last packets are tried at the end, inside the API's grace
    #: of three minutes past the window.
    CLOSE_DEADLINE_SECONDS = 60.0

    def __init__(self, post, session: str, say, spill_dir: Path, clock=time.monotonic, sleep=time.sleep):
        self._post = post
        self._session = session
        self._say = say
        self._spill_dir = spill_dir
        self._clock = clock
        self._sleep = sleep
        self._queue: queue.Queue = queue.Queue()
        self._pending: list = []
        self._stop = threading.Event()
        self._thread = None
        self.stored = 0
        self.unstored = 0
        self.failures = 0
        self._failing_said = False

    def start(self):
        self._thread = threading.Thread(target=self._run, name="dhan-cas-writer", daemon=True)
        self._thread.start()

    def put(self, wire: dict):
        self._queue.put(wire)

    def _drain(self):
        while True:
            try:
                self._pending.append(self._queue.get_nowait())
            except queue.Empty:
                return

    def flush_once(self) -> bool:
        """Posts what is pending, in batches; False when a post failed (the rest is kept)."""
        self._drain()
        while self._pending:
            batch = self._pending[:self.MAX_PER_POST]
            try:
                self._post({"session": self._session, "packets": batch})
            except BatchRefused as ex:
                # The API will never take this batch (a bug on one side): kept in
                # a file rather than tried for ever, and the rest carries on.
                self._spill(batch, f"refused by the API: {ex}")
                del self._pending[:len(batch)]
                continue
            except Exception as ex:   # the API down, a timeout, a 5xx: kept for the next try
                self.failures += 1
                if not self._failing_said:
                    self._say(f"could not store {len(self._pending)} packet(s) yet ({type(ex).__name__}); "
                              f"they are kept and tried again")
                    self._failing_said = True
                return False
            del self._pending[:len(batch)]
            self.stored += len(batch)
            if self._failing_said:
                self._say("storing works again")
                self._failing_said = False
        return True

    def _run(self):
        while not self._stop.is_set():
            ok = self.flush_once()
            self._stop.wait(self.POST_EVERY_SECONDS if ok else self.RETRY_PAUSE_SECONDS)

    @property
    def waiting(self) -> int:
        """Packets taken but not stored yet."""
        return len(self._pending) + self._queue.qsize()

    def close(self, deadline_seconds: float | None = None) -> int:
        """
        Stops the thread, tries to store the rest until the deadline, and writes
        what is left to a file. Returns how many packets of the day were not stored.
        """
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=10)
        end = self._clock() + (self.CLOSE_DEADLINE_SECONDS if deadline_seconds is None else deadline_seconds)
        while not self.flush_once() and self._clock() < end:
            self._sleep(self.RETRY_PAUSE_SECONDS)
        self._drain()
        if self._pending:
            leftover, self._pending = self._pending, []
            self._spill(leftover, "the API could not be reached in time")
        return self.unstored

    def _spill(self, packets: list, why: str):
        """Writes packets that could not be stored to a file, one JSON line each, and says where."""
        self.unstored += len(packets)
        try:
            self._spill_dir.mkdir(parents=True, exist_ok=True)
            path = self._spill_dir / f"dhan-cas-{self._session}-unstored-{time.time_ns()}.jsonl"
            with path.open("w", encoding="utf-8") as out:
                for wire in packets:
                    out.write(json.dumps(wire) + "\n")
            self._say(f"{len(packets)} packet(s) could not be stored ({why}); they are in {path}")
        except OSError as ex:
            self._say(f"{len(packets)} packet(s) could not be stored ({why}), nor written to {self._spill_dir} "
                      f"({type(ex).__name__})")


class CasRecorder:
    """One day's recording: the universe, the token, the socket, the writer."""

    #: Connects in one window at most: the first, and a few after a drop. Never
    #: after a refusal (REFUSING_REASONS).
    MAX_CONNECTS = 5
    RECONNECT_PAUSE_SECONDS = 5.0

    #: A socket that closes this soon after the indices were subscribed is
    #: taken as Dhan refusing them, and the next connect leaves them out.
    INDEX_REFUSAL_SECONDS = 15.0

    #: No connect is begun with less than this left of the window.
    LAST_CONNECT_SECONDS = 20.0

    STATS_EVERY_SECONDS = 60.0

    def __init__(self, session: str, until: datetime, api, credentials, writer: PacketWriter,
                 app_factory=None, now=None, sleep=time.sleep, say=None, feed_url: str = FEED_URL):
        self.session = session
        self.until = until
        self._api = api
        self._credentials = credentials
        self._writer = writer
        self._app_factory = app_factory
        self._now = now or (lambda: datetime.now(timezone.utc))
        self._sleep = sleep
        self._say_raw = say or (lambda line: print(f"[dhan-cas] {line}", flush=True))
        self._feed_url = feed_url
        self._secrets: set = set()
        self.counts: Counter = Counter()
        self.instruments_seen: set = set()
        self.first_packet_at = None
        self.refused = None

    # ------------------------------------------------------------- output

    def say(self, line: str):
        self._say_raw(self.redact(str(line)))

    def redact(self, text: str) -> str:
        for secret in sorted((s for s in self._secrets if s), key=len, reverse=True):
            text = text.replace(secret, "***")
        return text

    # ---------------------------------------------------------------- run

    def run(self) -> int:
        try:
            universe = self._api.universe()
        except Exception as ex:
            self.say(f"could not read what to subscribe from the API ({self.redact(str(ex))[:200]}); nothing recorded")
            return EXIT_FAILED
        stocks = [(i["segment"], int(i["securityId"]), i["symbol"]) for i in universe.get("instruments", []) if i.get("kind") != "index"]
        indices = [(i["segment"], int(i["securityId"]), i["symbol"]) for i in universe.get("instruments", []) if i.get("kind") == "index"]
        for warning in universe.get("warnings", []):
            self.say(f"universe: {warning}")
        if not stocks and not indices:
            self.say("the API named nothing to subscribe; nothing recorded")
            return EXIT_FAILED
        symbols = {(segment, security_id): symbol for segment, security_id, symbol in stocks + indices}

        credential = self._credentials()
        if credential is None:
            self.say("no usable Dhan token (the API has no Dhan session and .env none that is valid); nothing recorded")
            return EXIT_FAILED
        client_id, token, where = credential
        self._secrets.update((client_id, token))
        self.say(f"session {self.session}: {len(stocks)} stock(s) and {len(indices)} index(es) to subscribe until "
                 f"{_ist(self.until)}, with the Dhan token from {where}")

        self._writer.start()
        with_indices = bool(indices)
        connects = 0
        while self._now() < self.until - timedelta(seconds=self.LAST_CONNECT_SECONDS) and connects < self.MAX_CONNECTS:
            connects += 1
            outcome = self._connect_once(client_id, token, stocks, indices if with_indices else [], symbols)
            if outcome in ("refused", "until"):
                break
            if outcome == "indices-refused" and with_indices:
                with_indices = False
                self.say("the socket closed right after the indices were subscribed; reconnecting without them")
            if self._now() < self.until - timedelta(seconds=self.LAST_CONNECT_SECONDS):
                self._sleep(self.RECONNECT_PAUSE_SECONDS)

        left = self._writer.close()
        auction = self.counts["instrument"] + self.counts["index"]
        self.say(f"done: {self.counts['instrument']} instrument packet(s) for {len(self.instruments_seen)} "
                 f"instrument(s), {self.counts['index']} index packet(s), {self.counts['unknown']} unknown, "
                 f"{self._writer.stored} stored, {left} unstored, {connects} connect(s)")
        if self.refused is not None:
            return EXIT_REFUSED
        if left:
            return EXIT_FAILED
        return EXIT_RECORDED if auction else EXIT_NOTHING

    def _connect_once(self, client_id, token, stocks, indices, symbols) -> str:
        """One socket, from connect to close. Returns why it ended: until, refused, indices-refused or dropped."""
        ended = threading.Event()
        state = {"indices_at": None, "closed": None}

        def on_open(app):
            sent = 0
            for message in subscribe_messages([(s, i) for s, i, _ in stocks]):
                app.send(json.dumps(message))
                sent += message["InstrumentCount"]
            for message in subscribe_messages([(s, i) for s, i, _ in indices]):
                app.send(json.dumps(message))
                state["indices_at"] = time.monotonic()
                sent += message["InstrumentCount"]
            self.say(f"connected; subscribed {sent} instrument(s) in CAS mode")

        def on_message(_, raw):
            if isinstance(raw, str):
                self.counts["text"] += 1
                if self.counts["text"] == 1:
                    self.say(f"a text message from Dhan: {self.redact(raw[:200])}")
                return
            received = self._now()
            for packet in parse_frame(raw):
                self._take(packet, received, symbols)

        def on_error(_, error):
            state["closed"] = state["closed"] or f"{type(error).__name__}: {self.redact(str(error))[:200]}"

        def on_close(_, code, message):
            state["closed"] = state["closed"] or f"closed ({code} {self.redact(str(message or ''))[:120]})".strip()
            ended.set()

        query = urlencode({"version": 2, "token": token, "clientId": client_id, "authType": 2})
        factory = self._app_factory
        if factory is None:
            import websocket
            factory = websocket.WebSocketApp
        app = factory(f"{self._feed_url}?{query}", on_open=on_open, on_message=on_message, on_error=on_error,
                      on_close=on_close)
        thread = threading.Thread(target=app.run_forever, name="dhan-cas-socket", daemon=True)
        thread.start()

        last_stats = time.monotonic()
        while not ended.is_set() and self.refused is None:
            left = (self.until - self._now()).total_seconds()
            if left <= 0:
                break
            ended.wait(timeout=min(1.0, left))
            if time.monotonic() - last_stats >= self.STATS_EVERY_SECONDS:
                last_stats = time.monotonic()
                self.say(f"so far: {self.counts['instrument']} instrument, {self.counts['index']} index, "
                         f"{self.counts['unknown']} unknown packet(s); {self._writer.stored} stored, "
                         f"{self._writer.waiting} waiting")

        if not ended.is_set():
            # The window is over, or Dhan refused us and left the socket open:
            # Dhan's own disconnect, then the socket.
            try:
                app.send(json.dumps({"RequestCode": DISCONNECT_FEED}))
            except Exception:
                pass
            try:
                app.close()
            except Exception:
                pass
        thread.join(timeout=5)

        if self.refused is not None:
            return "refused"
        if self._now() >= self.until:
            return "until"
        self.say(f"the socket ended early: {state['closed'] or 'no reason given'}")
        if state["indices_at"] is not None and time.monotonic() - state["indices_at"] < self.INDEX_REFUSAL_SECONDS \
                and self.counts["instrument"] + self.counts["index"] == 0:
            return "indices-refused"
        return "dropped"

    def _take(self, packet: dict, received: datetime, symbols: dict):
        kind = packet["kind"]
        self.counts[kind] += 1
        if kind in ("instrument", "index") and self.first_packet_at is None:
            self.first_packet_at = received
            self.say(f"first auction packet at {_ist(received)}")
        if kind == "instrument":
            self.instruments_seen.add((packet.get("segment"), packet.get("securityId")))
        if kind == "unknown" and self.counts["unknown"] == 1:
            self.say(f"a packet the parser could not place (code {packet.get('code')}, {len(packet['raw'])} bytes); "
                     f"kept with its bytes")
        if kind == "disconnect":
            reason = packet.get("reason")
            if reason in REFUSING_REASONS:
                self.refused = reason
                self.say(f"Dhan disconnected the recorder: {reason}, {REFUSING_REASONS[reason]}. Not reconnecting today.")
            else:
                self.say(f"Dhan disconnected the recorder with reason code {reason}")
        self._writer.put(to_wire(packet, received, symbols))


# ------------------------------------------------------------ the API and Dhan

class PlatformApi:
    """The three calls the recorder makes to the platform's API, as the engine's service account."""

    def __init__(self, base_url: str | None = None):
        from core.api_client import build_session
        from core.config import API_BASE_URL, VERIFY_SSL
        self._base = (base_url or API_BASE_URL).rstrip("/")
        self._verify = VERIFY_SSL
        self._http = build_session(base_url=self._base)

    def universe(self) -> dict:
        response = self._http.get(f"{self._base}/api/Dhan/cas/universe", verify=self._verify, timeout=30)
        response.raise_for_status()
        return response.json()

    def session(self):
        return self._http.get(f"{self._base}/api/Dhan/session", verify=self._verify, timeout=15)

    def post_packets(self, body: dict):
        response = self._http.post(f"{self._base}/api/Dhan/cas/packets", json=body, verify=self._verify, timeout=30)
        if response.status_code == 400:
            # A batch the API will never take: kept in a file, not retried for ever.
            raise BatchRefused(response.text[:200])
        response.raise_for_status()


def dhan_credentials(api: PlatformApi, now=None, say=print):
    """
    (client id, token, where) the way the live feed takes it: the API's Dhan
    session first (the day's sign-in), then .env. A token past its own expiry is
    passed over. None when neither has one. Nothing here prints a token.
    """
    from market_data.live.vendors.dhan import _credentials_from_env_file, token_expiry
    now = now or datetime.now(timezone.utc)

    def usable(token):
        end = token_expiry(token)
        return end is None or (end - now).total_seconds() > 60

    try:
        response = api.session()
        if response.status_code == 200:
            body = response.json() or {}
            client_id, token = str(body.get("clientId") or "").strip(), str(body.get("accessToken") or "").strip()
            if client_id and token and usable(token):
                return client_id, token, f"the API ({body.get('source') or 'unknown source'})"
            if client_id and token:
                say("the API's Dhan token has expired")
        else:
            say(f"the API has no Dhan session (HTTP {response.status_code})")
    except Exception as ex:
        say(f"the API could not be asked for the Dhan session ({type(ex).__name__})")

    from_file = _credentials_from_env_file()
    if from_file and usable(from_file[1]):
        return from_file[0], from_file[1], ".env"
    return None


def _one_recorder_lock():
    """
    Held for the life of the process, so two recorders never run at once: an
    orphan from an API that died hard keeps it until its own --until. None when
    another holds it; a no-op handle where there is no fcntl.
    """
    if fcntl is None:   # pragma: no cover - Windows
        return object()
    state_dir = Path(os.environ.get("DESK_STATE_DIR") or Path.home() / ".local" / "state" / "algotrading")
    state_dir.mkdir(parents=True, exist_ok=True)
    handle = open(state_dir / "dhan-cas.lock", "w")
    try:
        fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        handle.close()
        return None
    handle.write(str(os.getpid()))
    handle.flush()
    return handle


def _parse_until(text: str) -> datetime:
    moment = datetime.fromisoformat(text.strip().replace("Z", "+00:00"))
    if moment.tzinfo is None:
        raise ValueError("--until needs a time zone, e.g. 2026-12-07T10:12:00Z")
    return moment.astimezone(timezone.utc)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Record NSE's closing auction from Dhan's CAS feed.")
    parser.add_argument("--session", required=True, help="the IST trading day, yyyy-mm-dd")
    parser.add_argument("--until", required=True, help="when to disconnect, ISO 8601 with a zone (UTC)")
    args = parser.parse_args(argv)

    def say(line):
        print(f"[dhan-cas] {line}", flush=True)

    try:
        session = date.fromisoformat(args.session).isoformat()
        until = _parse_until(args.until)
    except ValueError as ex:
        say(f"bad arguments: {ex}")
        return EXIT_FAILED
    if datetime.now(timezone.utc) >= until:
        say(f"the window ended at {_ist(until)}; nothing to do")
        return EXIT_NOTHING

    lock = _one_recorder_lock()
    if lock is None:
        say("another closing-auction recorder is running; this one stops")
        return EXIT_REFUSED

    api = PlatformApi()
    from core.config import REPO_ROOT
    writer = PacketWriter(api.post_packets, session, say, REPO_ROOT / "logs" / "dhan-cas")
    recorder = CasRecorder(session, until, api, lambda: dhan_credentials(api, say=say), writer, say=say)
    return recorder.run()


if __name__ == "__main__":
    # Absolute imports from the engine root, however this file was launched.
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
    sys.exit(main())
