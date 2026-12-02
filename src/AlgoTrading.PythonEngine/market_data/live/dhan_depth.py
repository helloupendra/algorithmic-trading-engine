"""
Dhan's 200-level market depth for one instrument, recorded by a process of its own.

Dhan's ₹999 "Pro Traders" plan streams the full order book, 200 price levels a
side, on a socket of its own (wss://full-depth-api.dhan.co/twohundreddepth, one
instrument per socket, NSE equity and F&O only). The desk records the NIFTY
near-month future all session, as the base for a footprint chart and for
order-flow research.

The API starts this on NSE trading days (DhanDepth200Scheduler, off unless
Dhan:Depth200:Enabled), from two minutes before the open to two after the
derivatives close, and on the near month's expiry day once more for the next
month after the expiring contract stops at 15:30:

    python -m market_data.live.dhan_depth --session 2026-12-07 --segment NSE_FNO \\
        --security-id 58875 --symbol NSE:NIFTY26DECFUT --until 2026-12-07T10:17:00Z

What Dhan sends, as seen on the socket on 3 Dec 2026 (market closed) and in
Dhan's "Full Market Depth" page:
  - one subscribe message names one instrument:
    {"RequestCode": 23, "ExchangeSegment": "NSE_FNO", "SecurityId": "58875"};
  - bid (response code 41) and ask (51) come as separate packets: a 12-byte
    header (int16 length of the whole packet, code, segment, int32 security id,
    uint32 row count) and that many 16-byte rows (float64 price, uint32
    quantity, uint32 orders);
  - every packet is its side's whole visible book: 200 rows, empty levels as
    zeros, 3,212 bytes whatever the book holds;
  - no packet carries an exchange time. Every row is stamped with the moment
    its frame arrived here, in UTC, so the question of IST-as-epoch against true
    UTC that the live feed's trade times raised (2 Dec 2026) does not arise.

What is stored (dhan_depth200_updates, through POST /api/Dhan/depth200/rows),
per side:
  - a "snapshot" row, the whole visible book, on the first packet of every
    connection and then at least every --snapshot-every seconds;
  - between snapshots, a "change" row per packet that changed anything: only
    the price levels whose quantity or order count differs from the side's last
    stored book; a level that left the visible book is stored with quantity 0;
  - with every row, the side's book after it in summary: best price and
    quantity, the edge of the visible book, level count, total quantity and
    orders. Top of book and depth totals read straight from SQL, and a reader
    rebuilding the book from a snapshot checks every step against them;
  - Seq numbers each side's stored rows in order. A hole means a row was lost,
    and a reader waits for the next snapshot.

Prices are stored in paise, as integers: NSE prices are whole multiples of the
tick (NIFTY's future ticks in 10 paise), so nothing is rounded away. A packet
whose prices are not whole paise is stored with its bytes, and said.

Why changes and not every packet: a packet is 3,212 bytes, so ten packets a
second a side are 1.5 GB of book a session, nearly all of it the same as the
packet before. Only the levels that moved are new: about 200 MB a session
before compression at that rate. docs/modules/dhan_connector.md, "200-level
depth", has the sizes.

Sockets. Dhan allows five sockets per client id, shared by every feed, and a
sixth disconnects the OLDEST with 805, which is usually the live feed. This
process opens exactly one: it never opens a socket while the last one's thread
is alive, never reconnects after 805 or 806, reconnects after 807-810 only with
a different token, and otherwise waits 5 s, 10 s, 20 s ... up to 2 minutes
between at most MAX_CONNECTS connects. A file lock keeps it to one process.

Exit codes, the contract with DhanDepth200Schedule.ReadExit (C#):
  0  recorded: it stayed to --until and depth packets were stored;
  3  nothing streamed: it stayed to --until and Dhan sent no depth packet;
  4  refused: 805, 806, a token Dhan refused with no other to try;
  5  busy: another depth recorder holds the lock;
  1  anything else (no token, the connects used up, rows left unstored, ...).

The token is never printed: every line is redacted first, and the socket's
address is never shown.
"""

from __future__ import annotations

import argparse
import base64
import json
import math
import struct
import sys
import threading
import time
from collections import Counter
from datetime import date, datetime, timedelta, timezone
from pathlib import Path
from typing import NamedTuple
from urllib.parse import urlencode

from core import market_hours
from market_data.live.dhan_recording import BatchRefused, BatchWriter, dhan_credentials, one_process_lock

FEED_URL = "wss://full-depth-api.dhan.co/twohundreddepth"

#: Request codes (annexure; Dhan's SDK sends 12 to disconnect).
SUBSCRIBE_DEPTH = 23
DISCONNECT_FEED = 12

#: Response codes.
BID_PACKET = 41
ASK_PACKET = 51
DISCONNECT_PACKET = 50
SIDES = {BID_PACKET: "bid", ASK_PACKET: "ask"}

#: Little-endian, as Dhan's page and SDK read it.
HEADER = struct.Struct("<hBBiI")            # length of the whole packet, code, segment, security id, rows
HEADER_SIZE = HEADER.size                   # 12
ROW = struct.Struct("<dII")                 # price, quantity, orders
ROW_SIZE = ROW.size                         # 16
MAX_ROWS = 200
FULL_PACKET_SIZE = HEADER_SIZE + MAX_ROWS * ROW_SIZE      # 3212, every packet seen on 3 Dec 2026
REASON = struct.Struct("<h")

#: Dhan serves 200-level depth for NSE only.
SEGMENTS = {"NSE_EQ": 1, "NSE_FNO": 2}
SEGMENT_NAMES = {0: "IDX_I", 1: "NSE_EQ", 2: "NSE_FNO", 3: "NSE_CURRENCY", 4: "BSE_EQ", 5: "MCX_COMM",
                 7: "BSE_CURRENCY", 8: "BSE_FNO"}

#: The columns are PostgreSQL integers.
INT32_MAX = 2**31 - 1

#: The most bytes of one packet the API keeps (DhanDepth200Store.MaxRawBytes).
MAX_RAW_BYTES = 16 * 1024

EXIT_RECORDED = 0
EXIT_FAILED = 1
EXIT_NOTHING = 3
EXIT_REFUSED = 4
EXIT_BUSY = 5

#: Disconnect reasons after which another connect would be refused again, or
#: would knock another of the account's sockets off. Never reconnected.
REFUSING_REASONS = {
    805: "too many sockets on this client id (Dhan disconnects the oldest when a sixth opens)",
    806: "the data plan is not active",
}

#: The token or client id was refused: reconnected only with a different token.
CREDENTIAL_REASONS = {
    807: "the access token expired",
    808: "authentication failed",
    809: "the access token is invalid",
    810: "the client id is invalid",
}

# ------------------------------------------------------------------ packets


class Packet(NamedTuple):
    """One packet of a frame, with its own bytes."""

    kind: str                       # "bid", "ask", "disconnect" or "unknown"
    raw: bytes
    code: int | None = None
    segment: str | None = None
    security_id: int | None = None
    levels: tuple = ()              # ((price in paise, quantity, orders), ...) as sent, empty rows left out
    reason: int | None = None       # a disconnect's code
    odd: str | None = None          # why the packet's bytes are worth keeping (a price off the paisa, ...)


def parse_frame(data) -> list[Packet]:
    """
    Every packet in one websocket frame, in order. Bytes the parser cannot place
    end the frame as one "unknown" packet holding all of them: nothing is ever
    dropped, and nothing is guessed. Dhan stacks packets in a frame "one after
    another"; on 3 Dec 2026 each frame held one.
    """
    data = bytes(data)
    packets, offset = [], 0
    while offset < len(data):
        size, packet = _read(data, offset)
        if packet is None:
            packets.append(Packet("unknown", data[offset:], code=data[offset + 2] if len(data) - offset > 2 else None))
            break
        packets.append(packet)
        offset += size
    return packets


def _read(data: bytes, offset: int):
    """(size, packet) of the packet at offset, or (0, None) when the bytes there are not one."""
    rest = len(data) - offset
    if rest < HEADER_SIZE:
        return 0, None
    length, code, segment, security_id, rows = HEADER.unpack_from(data, offset)
    segment_name = SEGMENT_NAMES.get(segment, str(segment))

    if code in SIDES:
        rows = min(rows, MAX_ROWS)
        need = HEADER_SIZE + rows * ROW_SIZE
        # The length counts the whole packet (3212 for 200 rows on 3 Dec 2026).
        # Should it ever count only the rows, the row count decides.
        size = length if need <= length <= rest else need
        if size > rest:
            return 0, None
        levels, odd = _levels(data, offset + HEADER_SIZE, rows)
        return size, Packet(SIDES[code], data[offset:offset + size], code, segment_name, security_id, levels, odd=odd)

    if code == DISCONNECT_PACKET:
        size = length if HEADER_SIZE <= length <= rest else min(rest, HEADER_SIZE + REASON.size)
        return size, Packet("disconnect", data[offset:offset + size], code, segment_name, security_id,
                            reason=_reason(data, offset, size, rows))
    return 0, None


def _reason(data: bytes, offset: int, size: int, field_at_8: int) -> int | None:
    """
    A disconnect's code: an int16 at bytes 12-13 on Dhan's page, the uint32 at
    bytes 8-11 in Dhan's SDK. Whichever reads as a Dhan code (8xx) wins.
    """
    at_12 = REASON.unpack_from(data, offset + HEADER_SIZE)[0] if size >= HEADER_SIZE + REASON.size else None
    for candidate in (at_12, field_at_8):
        if candidate is not None and 800 <= candidate <= 899:
            return candidate
    return at_12 if at_12 is not None else field_at_8


def _levels(data: bytes, start: int, rows: int):
    """The non-empty rows as (paise, quantity, orders), in the order sent; and why they are odd, if they are."""
    levels, odd = [], None
    for price, quantity, orders in ROW.iter_unpack(memoryview(data)[start:start + rows * ROW_SIZE]):
        if quantity == 0 or not 0 < price < 1e9:          # an empty level (zeros), or no price at all
            continue
        paise = round(price * 100)
        if abs(price * 100 - paise) > 1e-6:
            odd = odd or f"a price that is not a whole paisa ({price!r})"
        if quantity > INT32_MAX or orders > INT32_MAX or paise > INT32_MAX:
            odd = odd or "a number too large for the table, stored at the largest it holds"
            quantity, orders, paise = min(quantity, INT32_MAX), min(orders, INT32_MAX), min(paise, INT32_MAX)
        levels.append((paise, quantity, orders))
    return tuple(levels), odd


def subscribe_message(segment: str, security_id: int) -> dict:
    """The one subscribe message a 200-level socket takes."""
    return {"RequestCode": SUBSCRIBE_DEPTH, "ExchangeSegment": segment, "SecurityId": str(security_id)}


# --------------------------------------------------------------- the books


def diff(before: dict, after: dict) -> list:
    """
    The price levels that differ between two books ({paise: (quantity, orders)}),
    as (paise, quantity, orders); a level gone from `after` as (paise, 0, 0).
    apply(before, diff(before, after)) == after.
    """
    changes = [(price, level[0], level[1]) for price, level in after.items() if before.get(price) != level]
    changes.extend((price, 0, 0) for price in before.keys() - after.keys())
    return changes


def apply(book: dict, changes) -> dict:
    """A book with changes applied, in place; quantity 0 takes a level out."""
    for price, quantity, orders in changes:
        if quantity == 0:
            book.pop(price, None)
        else:
            book[price] = (quantity, orders)
    return book


def best_first(side: str, levels) -> list:
    """(paise, quantity, orders) rows ordered from the best price outwards."""
    return sorted(levels, key=lambda level: level[0], reverse=(side == "bid"))


def summary(side: str, book: dict) -> dict:
    """The side's book in a few numbers, as every stored row carries them."""
    if not book:
        return {"bestPrice": None, "bestQuantity": None, "edgePrice": None, "levels": 0, "totalQuantity": 0,
                "totalOrders": 0}
    best, edge = (max(book), min(book)) if side == "bid" else (min(book), max(book))
    return {
        "bestPrice": best,
        "bestQuantity": book[best][0],
        "edgePrice": edge,
        "levels": len(book),
        "totalQuantity": sum(level[0] for level in book.values()),
        "totalOrders": sum(level[1] for level in book.values()),
    }


def _utc(moment: datetime) -> str:
    return moment.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


class SideBook:
    """
    One side's book as last stored, and the rule for what the next packet
    becomes: a snapshot, a change, or nothing. Not thread-safe; the recorder
    holds its lock around it.
    """

    def __init__(self, side: str, snapshot_every: float, min_interval: float):
        self.side = side
        self.snapshot_every = snapshot_every
        self.min_interval = min_interval
        self.stored: dict = {}              # the book as of the last stored row
        self.seq = 0
        self.snapshot_due = True
        self.last_snapshot_at = None        # monotonic seconds
        self.last_stored_at = None
        self.held = None                    # (levels, received, connection, raw, note) not stored yet (conflation)

    def take(self, levels, received: datetime, at: float, connection: int, raw=None, note=None) -> dict | None:
        """The row this packet's book becomes, or None (nothing changed, or held back by --min-interval-ms)."""
        if (not self.snapshot_due and self.min_interval > 0 and self.last_stored_at is not None
                and at - self.last_stored_at < self.min_interval):
            # Held, newest wins; its bytes and note are kept if an earlier held packet had some.
            if self.held is not None:
                raw, note = raw or self.held[3], note or self.held[4]
            self.held = (levels, received, connection, raw, note)
            return None
        self.held = None
        return self._row(levels, received, at, connection, raw, note)

    def release(self, at: float, force: bool = False) -> dict | None:
        """The held book's row, once --min-interval-ms has passed since the last stored row (or now, forced)."""
        if self.held is None:
            return None
        if not force and self.last_stored_at is not None and at - self.last_stored_at < self.min_interval:
            return None
        levels, received, connection, raw, note = self.held
        self.held = None
        return self._row(levels, received, at, connection, raw, note)

    def _row(self, levels, received, at, connection, raw, note) -> dict | None:
        book = {price: (quantity, orders) for price, quantity, orders in levels}
        if len(book) != len(levels):
            note = note or "a price that appears twice in one packet; the last row for it is kept"
        snapshot = self.snapshot_due or self.last_snapshot_at is None or at - self.last_snapshot_at >= self.snapshot_every
        if snapshot:
            rows, kind = [(price, q, o) for price, (q, o) in book.items()], "snapshot"
        else:
            rows, kind = diff(self.stored, book), "change"
            if not rows and raw is None:
                return None
        self.stored = book
        self.seq += 1
        self.last_stored_at = at
        if snapshot:
            self.snapshot_due = False
            self.last_snapshot_at = at
        ordered = best_first(self.side, rows)
        row = {
            "receivedUtc": _utc(received), "kind": kind, "side": self.side, "seq": self.seq, "connection": connection,
            "prices": [level[0] for level in ordered], "quantities": [level[1] for level in ordered],
            "orders": [level[2] for level in ordered], **summary(self.side, book),
        }
        if raw is not None:
            row["raw"] = base64.b64encode(raw).decode("ascii")
        if note:
            row["note"] = note[:120]
        return row


# ------------------------------------------------------------ storage sizing

#: What one stored row costs in an uncompressed chunk, besides its levels: the
#: tuple header and null bitmap, the fixed columns, three array headers, the
#: line pointer, and its primary-key index entry. Worked out from the column
#: types in DhanDepth200UpdateConfiguration; the status endpoint reports the
#: chunks' real size (chunks_detailed_size) once a day is recorded.
ROW_OVERHEAD_BYTES = 250

#: One price level in a row: price, quantity and orders, four bytes each.
LEVEL_BYTES = 12


def stored_bytes(rows: int, levels: int) -> int:
    """Bytes `rows` rows holding `levels` price levels between them take before compression."""
    return rows * ROW_OVERHEAD_BYTES + levels * LEVEL_BYTES


def session_bytes(bytes_per_minute: float, session_minutes: float) -> float:
    """A whole session at the rate of one minute."""
    return bytes_per_minute * session_minutes


# ---------------------------------------------------------------- the recorder

IST = timezone(timedelta(hours=5, minutes=30))


def _ist(moment: datetime) -> str:
    return f"{moment.astimezone(IST):%H:%M:%S} IST"


class Instrument(NamedTuple):
    segment: str
    security_id: int
    symbol: str


class MinuteStats:
    """What one minute of recording did, for the status line."""

    def __init__(self):
        self.frames = 0
        self.bytes = 0
        self.packets = Counter()            # bid, ask, disconnect, unknown, other (another instrument)
        self.rows = Counter()               # snapshot, change, unknown, disconnect
        self.levels = 0                     # price levels in the change rows
        self.stored_levels = 0              # in every row
        self.unchanged = 0                  # packets that changed nothing
        self.parse_seconds = 0.0


class DepthRecorder:
    """One instrument's depth until --until: the token, the socket, the books, the writer."""

    #: Connects per process: the first and at most nine more after drops.
    MAX_CONNECTS = 10
    FIRST_PAUSE_SECONDS = 5.0
    MAX_PAUSE_SECONDS = 120.0
    #: A connection that lasted this long was healthy: the next pause starts again from the first.
    HEALTHY_SECONDS = 600.0
    #: No connect is begun with less than this left before --until.
    LAST_CONNECT_SECONDS = 30.0
    #: How long a closed socket's thread is given to end before the process stops instead of reconnecting.
    SOCKET_END_SECONDS = 15.0
    STATS_EVERY_SECONDS = 60.0
    #: Raw bytes kept for unknown and odd packets, per process: enough to fix a parser, not a flood.
    MAX_RAW_KEPT = 50

    def __init__(self, session: str, until: datetime, instrument: Instrument, credentials, writer,
                 snapshot_every: float = 60.0, min_interval: float = 0.0, app_factory=None, now=None,
                 monotonic=time.monotonic, sleep=time.sleep, say=None, feed_url: str = FEED_URL):
        self.session = session
        self.until = until
        self.instrument = instrument
        self._credentials = credentials
        self._writer = writer
        self._app_factory = app_factory
        self._now = now or (lambda: datetime.now(timezone.utc))
        self._monotonic = monotonic
        self._sleep = sleep
        self._say_raw = say or (lambda line: print(f"[dhan-depth200] {line}", flush=True))
        self._feed_url = feed_url
        self._secrets: set = set()
        self._lock = threading.Lock()
        self._books = {side: SideBook(side, snapshot_every, min_interval) for side in ("bid", "ask")}
        self._other_seq = 0
        self._raw_kept = 0
        self._first_seen: set = set()       # (connection, side): the first packet of each keeps its bytes
        self._minute = MinuteStats()
        self.totals = Counter()
        self.refused = None
        self.connects = 0
        self.first_packet_at = None
        day = date.fromisoformat(session)
        open_, close = market_hours.SESSION_OPEN, market_hours.derivatives_close(day)
        self._session_minutes = (close.hour * 60 + close.minute) - (open_.hour * 60 + open_.minute)

    # ------------------------------------------------------------- output

    def say(self, line: str):
        self._say_raw(self.redact(str(line)))

    def redact(self, text: str) -> str:
        for secret in sorted((s for s in self._secrets if s), key=len, reverse=True):
            text = text.replace(secret, "***")
        return text

    def resync(self):
        """Rows were lost (the API could not take them): each side starts again from a snapshot."""
        with self._lock:
            for book in self._books.values():
                book.snapshot_due = True

    # ---------------------------------------------------------------- run

    def run(self) -> int:
        credential = self._credentials()
        if credential is None:
            self.say("no usable Dhan token (the API has no Dhan session and .env none that is valid); nothing recorded")
            return EXIT_FAILED
        client_id, token, where = credential
        self._secrets.update((client_id, token))
        self.say(f"session {self.session}: {self.instrument.symbol} ({self.instrument.segment} "
                 f"{self.instrument.security_id}), 200-level depth until {_ist(self.until)}, with the Dhan token from {where}")

        self._writer.start()
        pause = self.FIRST_PAUSE_SECONDS
        gave_up = None
        while self._left() > self.LAST_CONNECT_SECONDS:
            self.connects += 1
            began = self._monotonic()
            outcome = self._connect_once(client_id, token)
            if outcome in ("until", "refused", "stuck"):
                if outcome == "stuck":
                    gave_up = "the last socket did not close"
                break
            if outcome == "credentials":
                fresh = self._credentials()
                if fresh is None or fresh[1] == token:
                    self.say("no other token to try; not reconnecting today")
                    break
                client_id, token = fresh[0], fresh[1]
                self._secrets.update((client_id, token))
                self.refused = None
                self.say(f"a different Dhan token came from {fresh[2]}; reconnecting with it")
            if self.connects >= self.MAX_CONNECTS:
                gave_up = f"{self.connects} connects used up"
                break
            if self._monotonic() - began >= self.HEALTHY_SECONDS:
                pause = self.FIRST_PAUSE_SECONDS
            wait = min(pause, max(0.0, self._left() - self.LAST_CONNECT_SECONDS))
            if wait <= 0:
                break
            self.say(f"reconnecting in {wait:.0f} s (connect {self.connects + 1} of at most {self.MAX_CONNECTS})")
            self._sleep(wait)
            pause = min(pause * 2, self.MAX_PAUSE_SECONDS)

        self._release_held(force=True)
        left = self._writer.close()
        depth = self.totals["bid"] + self.totals["ask"]
        self.say(f"done: {depth:,} depth packet(s) ({self.totals['bid']:,} bid, {self.totals['ask']:,} ask), "
                 f"{self.totals['unknown']} unknown; {self._writer.stored:,} row(s) stored, {left} unstored; "
                 f"{self.connects} connect(s)" + (f"; stopped early: {gave_up}" if gave_up else ""))
        if self.refused is not None:
            return EXIT_REFUSED
        if left or gave_up:
            return EXIT_FAILED
        return EXIT_RECORDED if depth else EXIT_NOTHING

    def _left(self) -> float:
        return (self.until - self._now()).total_seconds()

    def _connect_once(self, client_id, token) -> str:
        """
        One socket, from connect to close. Returns why it ended: until, refused,
        credentials (807-810), dropped, or stuck (its thread would not end).
        """
        ended = threading.Event()
        state = {"closed": None, "credentials": False}
        connection = self.connects

        def on_open(app):
            message = subscribe_message(self.instrument.segment, self.instrument.security_id)
            app.send(json.dumps(message))
            self.say(f"connected (connect {connection}); subscribed {self.instrument.symbol}")

        def on_message(_, raw):
            if isinstance(raw, str):
                self.totals["text"] += 1
                if self.totals["text"] == 1:
                    self.say(f"a text message from Dhan: {self.redact(raw[:200])}")
                return
            self._on_frame(raw, connection, state)

        def on_error(_, error):
            state["closed"] = state["closed"] or f"{type(error).__name__}: {self.redact(str(error))[:200]}"

        def on_close(_, code, message):
            state["closed"] = state["closed"] or f"closed ({code} {self.redact(str(message or ''))[:120]})".strip()
            ended.set()

        # What the last socket left held back is stored first; then each side
        # starts from a snapshot, because nothing seen before this socket says
        # what its first book changed.
        self._release_held(force=True)
        with self._lock:
            for book in self._books.values():
                book.snapshot_due = True

        query = urlencode({"token": token, "clientId": client_id, "authType": 2})
        factory = self._app_factory
        if factory is None:
            import websocket
            factory = websocket.WebSocketApp
        app = factory(f"{self._feed_url}?{query}", on_open=on_open, on_message=on_message, on_error=on_error,
                      on_close=on_close)
        thread = threading.Thread(target=app.run_forever, name="dhan-depth-socket", daemon=True)
        thread.start()

        last_stats = self._monotonic()
        while not ended.is_set() and self.refused is None and not state["credentials"]:
            left = self._left()
            if left <= 0:
                break
            ended.wait(timeout=min(1.0, left))
            self._release_held()
            if self._monotonic() - last_stats >= self.STATS_EVERY_SECONDS:
                last_stats = self._monotonic()
                self._say_minute()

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
        thread.join(timeout=self.SOCKET_END_SECONDS)
        if thread.is_alive():
            # Another socket now could make two: stop instead.
            self.say("the socket's thread did not end after close; not opening another")
            return "stuck"

        if state["credentials"]:
            return "credentials"
        if self.refused is not None:
            return "refused"
        if self._left() <= 0:
            return "until"
        self.say(f"the socket ended early: {state['closed'] or 'no reason given'}")
        return "dropped"

    # ------------------------------------------------------------- frames

    def _on_frame(self, raw: bytes, connection: int, state: dict):
        received = self._now()
        at = self._monotonic()
        started = time.perf_counter()
        rows = []
        with self._lock:
            minute = self._minute
            minute.frames += 1
            minute.bytes += len(raw)
            for packet in parse_frame(raw):
                row = self._take(packet, received, at, connection, state)
                if row is not None:
                    rows.append(row)
            minute.parse_seconds += time.perf_counter() - started
        for row in rows:
            self._writer.put(row)

    def _take(self, packet: Packet, received: datetime, at: float, connection: int, state: dict) -> dict | None:
        """The row a packet becomes, if any. Called with the lock held."""
        minute = self._minute
        if packet.kind in SIDES.values() and packet.security_id == self.instrument.security_id:
            minute.packets[packet.kind] += 1
            self.totals[packet.kind] += 1
            if self.first_packet_at is None:
                self.first_packet_at = received
                self.say(f"first depth packet at {_ist(received)}: {len(packet.levels)} {packet.kind} level(s), "
                         f"{len(packet.raw):,} bytes")
            book = self._books[packet.kind]
            first = (connection, packet.kind) not in self._first_seen
            self._first_seen.add((connection, packet.kind))
            keep = bool(first or packet.odd) and self._keep_raw()
            note = packet.odd or (f"first packet of connection {connection}" if first else None)
            if packet.odd and self.totals["odd"] == 0:
                self.say(f"an odd {packet.kind} packet: {packet.odd}; kept with its bytes")
            if packet.odd:
                self.totals["odd"] += 1
            row = book.take(packet.levels, received, at, connection, packet.raw if keep else None, note)
            if row is None:
                minute.unchanged += 1
            else:
                self._count(row)
            return row

        if packet.kind == "disconnect":
            reason = packet.reason
            if reason in REFUSING_REASONS:
                self.refused = reason
                self.say(f"Dhan disconnected the recorder: {reason}, {REFUSING_REASONS[reason]}. Not reconnecting today.")
            elif reason in CREDENTIAL_REASONS:
                self.refused = reason
                state["credentials"] = True
                self.say(f"Dhan disconnected the recorder: {reason}, {CREDENTIAL_REASONS[reason]}")
            else:
                self.say(f"Dhan disconnected the recorder with reason code {reason}")
            minute.packets["disconnect"] += 1
            return self._other_row("disconnect", packet, received, connection, raw=packet.raw)

        # Bytes the parser could not place, or another instrument's book on this socket.
        what = "unknown" if packet.kind == "unknown" else "other"
        minute.packets[what] += 1
        self.totals["unknown"] += 1
        if self.totals["unknown"] == 1:
            self.say(f"a packet the parser could not place (code {packet.code}, {len(packet.raw)} bytes, "
                     f"security id {packet.security_id}); kept with its bytes")
        if not self._keep_raw():
            return None
        return self._other_row("unknown", packet, received, connection, raw=packet.raw)

    def _other_row(self, kind: str, packet: Packet, received: datetime, connection: int, raw: bytes) -> dict:
        self._other_seq += 1
        row = {"receivedUtc": _utc(received), "kind": kind, "seq": self._other_seq, "connection": connection,
               "prices": [], "quantities": [], "orders": [], "levels": 0, "totalQuantity": 0, "totalOrders": 0,
               "raw": base64.b64encode(raw[:MAX_RAW_BYTES]).decode("ascii"), "code": packet.code}
        if len(raw) > MAX_RAW_BYTES:
            row["note"] = f"the first {MAX_RAW_BYTES:,} of {len(raw):,} bytes"
        if packet.reason is not None:
            row["reason"] = packet.reason
        self._minute.rows[kind] += 1
        return row

    def _keep_raw(self) -> bool:
        if self._raw_kept >= self.MAX_RAW_KEPT:
            return False
        self._raw_kept += 1
        return True

    def _count(self, row: dict):
        self._minute.rows[row["kind"]] += 1
        self._minute.stored_levels += len(row["prices"])
        if row["kind"] == "change":
            self._minute.levels += len(row["prices"])

    def _release_held(self, force: bool = False):
        """Rows held back by --min-interval-ms whose time has come (all of them, forced)."""
        rows = []
        with self._lock:
            for book in self._books.values():
                row = book.release(self._monotonic(), force=force)
                if row is not None:
                    self._count(row)
                    rows.append(row)
        for row in rows:
            self._writer.put(row)

    def _say_minute(self):
        with self._lock:
            minute, self._minute = self._minute, MinuteStats()
        packets = minute.packets["bid"] + minute.packets["ask"]
        rows = sum(minute.rows.values())
        changes = minute.rows["change"]
        size = stored_bytes(rows, minute.stored_levels)
        self.say(
            f"{self.instrument.symbol}, last minute: {packets:,} depth packet(s) ({minute.packets['bid']:,} bid, "
            f"{minute.packets['ask']:,} ask, {minute.unchanged:,} unchanged), {minute.bytes / 1e6:.2f} MB received; "
            f"{rows:,} row(s) ({minute.rows['snapshot']} snapshot, {changes:,} change, "
            f"{minute.levels / changes if changes else 0:.1f} level(s) a change), ~{size / 1e6:.2f} MB stored "
            f"(a {self._session_minutes}-minute session at this rate ~{session_bytes(size, self._session_minutes) / 1e6:,.0f} MB "
            f"before compression); "
            f"unknown {minute.packets['unknown'] + minute.packets['other']}; "
            f"parse {1000 * minute.parse_seconds / packets if packets else 0:.3f} ms a packet; "
            f"{self._writer.stored:,} stored, {self._writer.waiting:,} waiting; "
            f"connects {self.connects}, reconnects {max(0, self.connects - 1)}")


# ------------------------------------------------------------ the API and Dhan

class PlatformApi:
    """The two calls the recorder makes to the platform's API, as the engine's service account."""

    def __init__(self, base_url: str | None = None):
        from core.api_client import build_session
        from core.config import API_BASE_URL, VERIFY_SSL
        self._base = (base_url or API_BASE_URL).rstrip("/")
        self._verify = VERIFY_SSL
        self._http = build_session(base_url=self._base)

    def session(self):
        return self._http.get(f"{self._base}/api/Dhan/session", verify=self._verify, timeout=15)

    def post_rows(self, body: dict):
        response = self._http.post(f"{self._base}/api/Dhan/depth200/rows", json=body, verify=self._verify, timeout=30)
        if response.status_code == 400:
            # A batch the API will never take: kept in a file, not retried for ever.
            raise BatchRefused(response.text[:200])
        response.raise_for_status()


#: Rows held while the API cannot take them, at most: about twenty minutes at
#: ten packets a second a side. Past it the oldest go to a file and each side
#: starts again from a snapshot.
MAX_PENDING_ROWS = 20_000


def _parse_until(text: str) -> datetime:
    moment = datetime.fromisoformat(text.strip().replace("Z", "+00:00"))
    if moment.tzinfo is None:
        raise ValueError("--until needs a time zone, e.g. 2026-12-07T10:17:00Z")
    return moment.astimezone(timezone.utc)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Record one instrument's 200-level depth from Dhan.")
    parser.add_argument("--session", required=True, help="the IST trading day, yyyy-mm-dd")
    parser.add_argument("--until", required=True, help="when to disconnect, ISO 8601 with a zone (UTC)")
    parser.add_argument("--segment", required=True, choices=sorted(SEGMENTS), help="Dhan's exchange segment")
    parser.add_argument("--security-id", required=True, type=int, help="Dhan's security id")
    parser.add_argument("--symbol", required=True, help="the platform's symbol, e.g. NSE:NIFTY26DECFUT")
    parser.add_argument("--snapshot-every", type=float, default=60.0, help="seconds between snapshots of a side")
    parser.add_argument("--min-interval-ms", type=int, default=0,
                        help="store at most one row a side per this many ms (0: every packet that changed the book)")
    args = parser.parse_args(argv)

    def say(line):
        print(f"[dhan-depth200] {line}", flush=True)

    try:
        session = date.fromisoformat(args.session).isoformat()
        until = _parse_until(args.until)
        if args.security_id <= 0 or not args.symbol.strip() or args.snapshot_every <= 0 or args.min_interval_ms < 0:
            raise ValueError("the security id, the symbol, --snapshot-every and --min-interval-ms must be sensible")
    except ValueError as ex:
        say(f"bad arguments: {ex}")
        return EXIT_FAILED
    if datetime.now(timezone.utc) >= until:
        say(f"the window ended at {_ist(until)}; nothing to do")
        return EXIT_NOTHING

    lock = one_process_lock("dhan-depth200")
    if lock is None:
        say("another depth recorder is running; this one stops")
        return EXIT_BUSY

    instrument = Instrument(args.segment, args.security_id, args.symbol.strip())
    api = PlatformApi()
    from core.config import REPO_ROOT
    envelope = {"session": session, "symbol": instrument.symbol, "segment": instrument.segment,
                "securityId": instrument.security_id}
    recorder = None
    writer = BatchWriter(lambda rows: api.post_rows({**envelope, "rows": rows}), say,
                         REPO_ROOT / "logs" / "dhan-depth200", f"dhan-depth200-{session}", noun="row",
                         thread_name="dhan-depth-writer", max_pending=MAX_PENDING_ROWS,
                         on_spill=lambda: recorder.resync() if recorder is not None else None)
    recorder = DepthRecorder(session, until, instrument, lambda: dhan_credentials(api, say=say), writer,
                             snapshot_every=args.snapshot_every, min_interval=args.min_interval_ms / 1000, say=say)
    return recorder.run()


if __name__ == "__main__":
    # Absolute imports from the engine root, however this file was launched.
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
    sys.exit(main())
