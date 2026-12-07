"""
Every trade-bearing packet of one instrument from Dhan's live market feed, with
no conflation, recorded by a process of its own: the trade half of a footprint
chart.

Why. The live feed (market_data/live/vendors/dhan.py) conflates each contract to
one tick per DHAN_MIN_TICK_INTERVAL_MS (a second), so live_ticks holds about one
row a second, and trades at different prices inside that second collapse into
one. A footprint chart places each bar's traded volume at its price and splits
it into buyer- and seller-initiated: it needs every change of the cumulative
volume, the price it moved at, and the quote around it. The 200-level depth
recorder (dhan_depth.py) keeps the book; this keeps the trades. The live feed,
its conflation and the runners are not touched: this is another socket, in
another process.

The API starts this on NSE trading days (DhanTradesScheduler, off unless
Dhan:Trades:Enabled), on the depth recorder's contract and legs, from fifteen
minutes before the open (to catch the futures' pre-open call auction, if Dhan's
feed carries its trade) to two minutes after the derivatives close:

    python -m market_data.live.dhan_trades --session 2026-12-07 --segment NSE_FNO \\
        --security-id 58875 --symbol NSE:NIFTY26DECFUT --until 2026-12-07T10:17:00Z

What Dhan sends. One socket on the live market feed (wss://api-feed.dhan.co, the
endpoint the live feed and the closing-auction recorder use), one instrument,
subscribed in Full mode (request code 21) because only Full carries the best bid
and ask. Dhan then sends a 162-byte packet (response code 8) whenever anything
about the contract changes, a trade or its five-level book: LTP, last traded
quantity (uint16), last trade time (uint32 epoch seconds), average traded price,
the day's cumulative volume, total buy and sell quantity, OI, the day's OHLC and
five levels a side. The layouts and their decoders are the live feed's, imported
from dhan.py rather than written twice. A Quote packet (code 4, no book) is read
the same way should Dhan send one; the previous-close, OI and market-status
packets carry no trade and are only counted.

What is stored (dhan_trade_packets, through POST /api/Dhan/trades/rows), one row
per packet that changed the LTP, the last traded quantity, the last trade time
or the cumulative volume; a packet that moved only the book is counted, not
stored (the depth recorder keeps the book):
  - "snapshot": the first such packet of every connection, the state Dhan sends
    on subscribe. Its volume delta is empty: the volume before it is not this
    socket's, so it cannot be placed at a price;
  - "trade": every packet after it on the connection that changed one of the
    four. volumeDelta is its cumulative volume less the packet before it on the
    connection (stored or not); empty when the volume fell, a count Dhan
    restarted, which is said once;
  - with each: the price (paise), last quantity, Dhan's trade time as sent and
    read as UTC, the cumulative volume, average price, total buy and sell
    quantity, the best bid and ask with their quantities (Full packets), and the
    best bid and ask of the packet before it on the connection: the quote the
    trades in this packet met, which the quote rule classifies against;
  - "disconnect" and "unknown" rows keep their bytes (at most 50 a process), as
    the depth recorder's do; so does the first packet of every connection.
  - Seq numbers the process's stored rows from 1. A hole means a row was lost
    (it went to a file instead), never a trade the socket did not see.

Nothing is classified here. Which side started a trade is a reading, made later
from these facts (docs/modules/dhan_connector.md, "NIFTY future trades for the
footprint"), and Dhan's feed is not the exchange's tick-by-tick trade feed:
several trades between two packets arrive as one volume delta at the packet's
LTP. The minute line measures how much volume arrives that way.

Trade times. Dhan wrote IST wall-clock time as an epoch until at least 13 Nov
2026 and true UTC by 2 Dec 2026 (dhan.py, ltt_to_utc). A fresh stamp proves its
own reading: within two minutes of its arrival read as UTC, or about 5h30m ahead
of it read as IST. Nearly every trade of the NIFTY future is fresh; a stale one
is read the way the last fresh one was, and left empty before any was. The
number Dhan sent is stored beside it, so nothing depends on the reading.

Sockets. Dhan allows five sockets per client id, shared by every feed, and a sixth
disconnects the OLDEST with 805, which is usually the live feed. This process
opens exactly one, under the depth recorder's rules: never a socket while the last
one's thread is alive, never a reconnect after 805 or 806, after 807-810 only with
a different token, and otherwise 5 s, 10 s, 20 s ... up to 2 minutes apart, at
most MAX_CONNECTS a process. A file lock keeps it to one process.

Exit codes, the contract with DhanTradesSchedule.ReadExit (C#), the depth
recorder's numbers:
  0  recorded: it stayed to --until and Dhan sent the instrument's packets;
  3  nothing streamed: it stayed to --until and Dhan sent no packet for it;
  4  refused: 805, 806, a token Dhan refused with no other to try;
  5  busy: another trades recorder holds the lock;
  1  anything else (no token, the connects used up, rows left unstored, ...).

The token is never printed: every line is redacted first, and the socket's
address is never shown.
"""

from __future__ import annotations

import argparse
import base64
import json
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
# The live feed's own packet layouts and decoders: one reading of Dhan's bytes.
from market_data.live.vendors.dhan import (_DEFAULT_PRICE_DECIMALS, _HEADER, _KNOWN_CODES, _REASON, DISCONNECT_PACKET,
                                           FEED_URL, FULL, FULL_PACKET, HEADER_SIZE, MAX_STAMP_AHEAD_SECONDS,
                                           PACKET_SIZES, QUOTE_PACKET, SEGMENTS, _decode_full, _decode_quote,
                                           _request, ltt_encodes_ist, ltt_to_utc)

#: Dhan's request code to end the feed (annexure; its SDK sends 12 to disconnect).
DISCONNECT_FEED = 12

#: The packets that carry a trade's facts, and how each is read.
TRADE_PACKETS = {QUOTE_PACKET: ("quote", _decode_quote), FULL_PACKET: ("full", _decode_full)}

#: The segments this records. An index (IDX_I) has no trades, and the currency
#: segments tick in quarter paise, which the paise columns would round away.
TRADED_SEGMENTS = ["BSE_EQ", "BSE_FNO", "MCX_COMM", "NSE_EQ", "NSE_FNO"]

#: The columns are PostgreSQL integers.
INT32_MAX = 2**31 - 1

#: The most bytes of one packet the API keeps (DhanTradesStore.MaxRawBytes).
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

    kind: str                       # "full", "quote", "disconnect", "other" (no trade in it) or "unknown"
    raw: bytes
    code: int | None = None
    segment: int | None = None
    security_id: int | None = None
    fields: dict | None = None      # the live feed's decoding of a full or quote packet
    reason: int | None = None       # a disconnect's code


def parse_frame(data) -> list[Packet]:
    """
    Every packet in one websocket frame, in order. Bytes the parser cannot place
    end the frame as one "unknown" packet holding all of them: nothing is
    dropped, and nothing is guessed. A packet's size is fixed by its code where
    dhan.py pins it, and read from its header otherwise.
    """
    data = bytes(data)
    packets, offset = [], 0
    while offset < len(data):
        rest = len(data) - offset
        if rest < HEADER_SIZE:
            packets.append(Packet("unknown", data[offset:]))
            break
        code, declared, segment, security_id = _HEADER.unpack_from(data, offset)
        size = PACKET_SIZES.get(code)
        if size is None and code in _KNOWN_CODES and HEADER_SIZE <= declared <= rest:
            size = declared
        if size is None or size > rest:
            packets.append(Packet("unknown", data[offset:], code, segment, security_id))
            break
        raw = data[offset:offset + size]
        if code in TRADE_PACKETS:
            kind, decode = TRADE_PACKETS[code]
            packets.append(Packet(kind, raw, code, segment, security_id,
                                  decode(data, offset, size, _DEFAULT_PRICE_DECIMALS)))
        elif code == DISCONNECT_PACKET:
            (reason,) = _REASON.unpack_from(data, offset + HEADER_SIZE)
            packets.append(Packet("disconnect", raw, code, segment, security_id, reason=reason))
        else:
            packets.append(Packet("other", raw, code, segment, security_id))
        offset += size
    return packets


def subscribe_message(instrument) -> dict:
    """The one subscribe message: the instrument in Full mode, as the live feed asks for a contract."""
    return _request(FULL, [instrument])


def paise(price) -> int | None:
    """A decoded price (rupees at two decimals) in paise; None for no price."""
    if price is None:
        return None
    value = round(price * 100)
    return value if 0 < value <= INT32_MAX else None


def top_of_book(fields: dict):
    """(bid, bid quantity, ask, ask quantity) in paise from a Full packet's first level; None for a Quote packet."""
    depth = fields.get("depth")
    if not depth:
        return None
    bid_qty, _, bid, ask, _, ask_qty = depth[0]
    bid, ask = paise(bid), paise(ask)
    # Dhan sends the quantities as uint32; the columns are int32, and one out of
    # range would have the API refuse the whole batch.
    return (bid, (bid_qty if bid is not None and 0 <= bid_qty <= INT32_MAX else None),
            ask, (ask_qty if ask is not None and 0 <= ask_qty <= INT32_MAX else None))


class TradeClock:
    """
    Dhan's last trade time read as UTC. A fresh stamp proves the reading (true
    UTC, or IST wall-clock time written as an epoch) and the reading is kept for
    the stale stamps after it; before any fresh one, a stale stamp is not read.
    """

    def __init__(self):
        self.reading = None             # "utc" or "ist", once a stamp proved it

    def utc(self, ltt, received: datetime) -> str | None:
        if not ltt:
            return None
        if ltt_encodes_ist(ltt, received):
            self.reading = "ist"
        elif abs(ltt - received.timestamp()) <= MAX_STAMP_AHEAD_SECONDS:
            self.reading = "utc"
        if self.reading is None:
            return None
        return ltt_to_utc(ltt, received, ist=self.reading == "ist")


def _utc(moment: datetime) -> str:
    return moment.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


class Tape:
    """
    What the last packet on the connection said, and the rule for what the next
    one becomes: a snapshot (the first on a connection), a trade (it changed the
    price, the last quantity, the trade time or the volume), or nothing (only the
    book moved). Not thread-safe; the recorder holds its lock around it.
    """

    def __init__(self):
        self.connection = None
        self.last = None                # (price, quantity, trade time, volume) of the connection's last packet
        self.quote = (None, None)       # best bid and ask of its last packet that carried a book
        self.restarts = 0               # times the volume fell inside a connection

    def take(self, fields: dict, code: int, received: datetime, connection: int, trade_utc: str | None,
             raw: bytes | None = None, note: str | None = None) -> dict | None:
        """The row this packet becomes (without its seq), or None when only the book moved."""
        price = paise(fields.get("ltp"))
        quantity, ltt, volume = fields.get("ltq"), fields.get("ltt"), fields.get("volume")
        facts = (price, quantity, ltt, volume)
        book = top_of_book(fields)

        if connection != self.connection:
            kind, delta, prior = "snapshot", None, (None, None)
        elif facts == self.last:
            if book is not None:
                self.quote = (book[0], book[2])
            return None
        else:
            kind, prior, before = "trade", self.quote, self.last[3]
            if volume is None or before is None:
                delta = None
            elif volume >= before:
                delta = volume - before
            else:
                delta = None
                self.restarts += 1
                note = note or f"the volume fell from {before} to {volume}: a restarted count, not placed"

        self.connection = connection
        self.last = facts
        if book is not None:
            self.quote = (book[0], book[2])

        row = {
            "receivedUtc": _utc(received), "kind": kind, "connection": connection, "code": code,
            "price": price, "quantity": quantity, "tradeTime": ltt, "tradeUtc": trade_utc,
            "volume": volume, "volumeDelta": delta, "avgPrice": paise(fields.get("atp")),
            "buyQuantity": fields.get("tot_buy_qty"), "sellQuantity": fields.get("tot_sell_qty"),
            "priorBid": prior[0], "priorAsk": prior[1],
        }
        if book is not None:
            row.update(bid=book[0], bidQuantity=book[1], ask=book[2], askQuantity=book[3])
        if raw is not None:
            row["raw"] = base64.b64encode(raw).decode("ascii")
        if note:
            row["note"] = note[:120]
        # Absent is null to the API: a row a third shorter on the wire.
        return {name: value for name, value in row.items() if value is not None}


# ------------------------------------------------------------ storage sizing

#: What one stored row costs in an uncompressed chunk: the tuple header and null
#: bitmap, about 150 bytes of columns, the line pointer, and its primary-key
#: index entry. Worked out from the column types in DhanTradePacketConfiguration;
#: the status endpoint reports the chunks' real size once a day is recorded.
ROW_BYTES = 240


def session_rows(rows_per_minute: float, session_minutes: float) -> float:
    """A whole session's rows at the rate of one minute."""
    return rows_per_minute * session_minutes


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
        self.packets = Counter()            # full, quote, other, disconnect, unknown, foreign (another instrument)
        self.rows = Counter()               # snapshot, trade, disconnect, unknown
        self.book_only = 0                  # packets that moved only the book
        self.volume = 0                     # volume placed: the trade rows' deltas
        self.merged = 0                     # trade rows whose delta is more than their last quantity
        self.merged_volume = 0
        self.parse_seconds = 0.0


class TradesRecorder:
    """One instrument's trade-bearing packets until --until: the token, the socket, the tape, the writer."""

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
    #: Raw bytes kept for first, unknown and disconnect packets, per process: enough to fix a parser, not a flood.
    MAX_RAW_KEPT = 50

    def __init__(self, session: str, until: datetime, instrument: Instrument, credentials, writer, app_factory=None,
                 now=None, monotonic=time.monotonic, sleep=time.sleep, say=None, feed_url: str = FEED_URL):
        self.session = session
        self.until = until
        self.instrument = instrument
        self._credentials = credentials
        self._writer = writer
        self._app_factory = app_factory
        self._now = now or (lambda: datetime.now(timezone.utc))
        self._monotonic = monotonic
        self._sleep = sleep
        self._say_raw = say or (lambda line: print(f"[dhan-trades] {line}", flush=True))
        self._feed_url = feed_url
        self._key = (SEGMENTS[instrument.segment], instrument.security_id)
        self._secrets: set = set()
        self._lock = threading.Lock()
        self._tape = Tape()
        self._clock = TradeClock()
        self._seq = 0
        self._raw_kept = 0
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

    # ---------------------------------------------------------------- run

    def run(self) -> int:
        credential = self._credentials()
        if credential is None:
            self.say("no usable Dhan token (the API has no Dhan session and .env none that is valid); nothing recorded")
            return EXIT_FAILED
        client_id, token, where = credential
        self._secrets.update((client_id, token))
        self.say(f"session {self.session}: {self.instrument.symbol} ({self.instrument.segment} "
                 f"{self.instrument.security_id}), every trade-bearing packet until {_ist(self.until)}, "
                 f"with the Dhan token from {where}")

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

        left = self._writer.close()
        packets = self.totals["full"] + self.totals["quote"]
        self.say(f"done: {packets:,} packet(s) of the instrument ({self.totals['rows']:,} row(s): "
                 f"{self.totals['trade']:,} trade, {self.totals['snapshot']} snapshot), "
                 f"{self.totals['volume']:,} volume placed, {self.totals['unknown']} unknown; "
                 f"{self._writer.stored:,} row(s) stored, {left} unstored; {self.connects} connect(s)"
                 + (f"; stopped early: {gave_up}" if gave_up else ""))
        if self.refused is not None:
            return EXIT_REFUSED
        if left or gave_up:
            return EXIT_FAILED
        return EXIT_RECORDED if packets else EXIT_NOTHING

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
            app.send(json.dumps(subscribe_message(self.instrument)))
            self.say(f"connected (connect {connection}); subscribed {self.instrument.symbol} in Full mode")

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

        query = urlencode({"version": 2, "token": token, "clientId": client_id, "authType": 2})
        factory = self._app_factory
        if factory is None:
            import websocket
            factory = websocket.WebSocketApp
        app = factory(f"{self._feed_url}?{query}", on_open=on_open, on_message=on_message, on_error=on_error,
                      on_close=on_close)
        thread = threading.Thread(target=app.run_forever, name="dhan-trades-socket", daemon=True)
        thread.start()

        last_stats = self._monotonic()
        while not ended.is_set() and self.refused is None and not state["credentials"]:
            left = self._left()
            if left <= 0:
                break
            ended.wait(timeout=min(1.0, left))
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
        started = time.perf_counter()
        rows = []
        with self._lock:
            minute = self._minute
            minute.frames += 1
            minute.bytes += len(raw)
            for packet in parse_frame(raw):
                row = self._take(packet, received, connection, state)
                if row is not None:
                    self._seq += 1
                    row["seq"] = self._seq
                    rows.append(row)
            minute.parse_seconds += time.perf_counter() - started
        for row in rows:
            self._writer.put(row)

    def _take(self, packet: Packet, received: datetime, connection: int, state: dict) -> dict | None:
        """The row a packet becomes, if any (without its seq). Called with the lock held."""
        minute = self._minute
        if packet.kind in ("full", "quote") and (packet.segment, packet.security_id) == self._key:
            minute.packets[packet.kind] += 1
            self.totals[packet.kind] += 1
            if self.first_packet_at is None:
                self.first_packet_at = received
                self.say(f"first packet at {_ist(received)}: {packet.kind}, {len(packet.raw)} bytes")
            first = connection != self._tape.connection
            keep = first and self._keep_raw()
            restarts = self._tape.restarts
            row = self._tape.take(packet.fields, packet.code, received, connection,
                                  self._clock.utc(packet.fields.get("ltt"), received),
                                  raw=packet.raw if keep else None,
                                  note=f"first packet of connection {connection}" if first else None)
            if self._tape.restarts > restarts and self._tape.restarts == 1:
                self.say(f"the cumulative volume fell inside connection {connection}: {row.get('note')}; "
                         f"that packet's volume is not placed")
            if row is None:
                minute.book_only += 1
                return None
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
            return self._other_row("disconnect", packet, received, connection)

        if packet.kind == "other":
            # The previous close, OI, market status: nothing about a trade.
            minute.packets["other"] += 1
            self.totals["other"] += 1
            return None

        # Bytes the parser could not place, or another instrument's packet on this socket.
        what = "unknown" if packet.kind == "unknown" else "foreign"
        minute.packets[what] += 1
        self.totals["unknown"] += 1
        if self.totals["unknown"] == 1:
            self.say(f"a packet the parser could not place or did not ask for (code {packet.code}, "
                     f"{len(packet.raw)} bytes, security id {packet.security_id}); kept with its bytes")
        if not self._keep_raw():
            return None
        return self._other_row("unknown", packet, received, connection)

    def _other_row(self, kind: str, packet: Packet, received: datetime, connection: int) -> dict:
        row = {"receivedUtc": _utc(received), "kind": kind, "connection": connection, "code": packet.code,
               "raw": base64.b64encode(packet.raw[:MAX_RAW_BYTES]).decode("ascii")}
        if len(packet.raw) > MAX_RAW_BYTES:
            row["note"] = f"the first {MAX_RAW_BYTES:,} of {len(packet.raw):,} bytes"
        if packet.reason is not None:
            row["reason"] = packet.reason
        self._minute.rows[kind] += 1
        self.totals["rows"] += 1
        return row

    def _keep_raw(self) -> bool:
        if self._raw_kept >= self.MAX_RAW_KEPT:
            return False
        self._raw_kept += 1
        return True

    def _count(self, row: dict):
        minute = self._minute
        minute.rows[row["kind"]] += 1
        self.totals[row["kind"]] += 1
        self.totals["rows"] += 1
        delta = row.get("volumeDelta")
        if delta:
            minute.volume += delta
            self.totals["volume"] += delta
            if delta > (row.get("quantity") or 0):
                minute.merged += 1
                minute.merged_volume += delta

    def _say_minute(self):
        with self._lock:
            minute, self._minute = self._minute, MinuteStats()
        packets = minute.packets["full"] + minute.packets["quote"]
        rows = sum(minute.rows.values())
        trades = minute.rows["trade"]
        merged_share = 100.0 * minute.merged_volume / minute.volume if minute.volume else 0.0
        self.say(
            f"{self.instrument.symbol}, last minute: {packets:,} packet(s) ({packets / 60:.1f} a second; "
            f"{minute.packets['full']:,} full, {minute.packets['quote']:,} quote, {minute.book_only:,} book only), "
            f"{minute.bytes / 1e6:.2f} MB received; {rows:,} row(s) ({minute.rows['snapshot']} snapshot, "
            f"{trades:,} trade, {trades / 60:.1f} a second); volume {minute.volume:,} placed, "
            f"{merged_share:.0f}% of it in {minute.merged:,} packet(s) carrying more than their last trade "
            f"(several trades in one delta); ~{rows * ROW_BYTES / 1e6:.2f} MB stored "
            f"(a {self._session_minutes}-minute session at this rate ~{session_rows(rows, self._session_minutes):,.0f} "
            f"rows, ~{session_rows(rows, self._session_minutes) * ROW_BYTES / 1e6:,.0f} MB before compression); "
            f"other {minute.packets['other']}, unknown {minute.packets['unknown'] + minute.packets['foreign']}; "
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
        response = self._http.post(f"{self._base}/api/Dhan/trades/rows", json=body, verify=self._verify, timeout=30)
        if response.status_code == 400:
            # A batch the API will never take: kept in a file, not retried for ever.
            raise BatchRefused(response.text[:200])
        response.raise_for_status()


#: Rows held while the API cannot take them, at most: well over half an hour at
#: ten trade packets a second, about 20 MB of Python dicts. Past it the oldest go
#: to a file (logs/dhan-trades/), and their seqs are a hole in the table.
MAX_PENDING_ROWS = 20_000


def batch_body(session: str, instrument: Instrument, rows: list[dict]) -> dict:
    """One post: the rows of one instrument and session (DhanTradesBatch in C#)."""
    return {"session": session, "symbol": instrument.symbol, "segment": instrument.segment,
            "securityId": instrument.security_id, "rows": rows}


def _parse_until(text: str) -> datetime:
    moment = datetime.fromisoformat(text.strip().replace("Z", "+00:00"))
    if moment.tzinfo is None:
        raise ValueError("--until needs a time zone, e.g. 2026-12-07T10:17:00Z")
    return moment.astimezone(timezone.utc)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Record one instrument's trade-bearing packets from Dhan's live feed.")
    parser.add_argument("--session", required=True, help="the IST trading day, yyyy-mm-dd")
    parser.add_argument("--until", required=True, help="when to disconnect, ISO 8601 with a zone (UTC)")
    parser.add_argument("--segment", required=True, choices=TRADED_SEGMENTS, help="Dhan's exchange segment")
    parser.add_argument("--security-id", required=True, type=int, help="Dhan's security id")
    parser.add_argument("--symbol", required=True, help="the platform's symbol, e.g. NSE:NIFTY26DECFUT")
    args = parser.parse_args(argv)

    def say(line):
        print(f"[dhan-trades] {line}", flush=True)

    try:
        session = date.fromisoformat(args.session).isoformat()
        until = _parse_until(args.until)
        if args.security_id <= 0 or not args.symbol.strip():
            raise ValueError("the security id and the symbol must be given")
    except ValueError as ex:
        say(f"bad arguments: {ex}")
        return EXIT_FAILED
    if datetime.now(timezone.utc) >= until:
        say(f"the window ended at {_ist(until)}; nothing to do")
        return EXIT_NOTHING

    lock = one_process_lock("dhan-trades")
    if lock is None:
        say("another trades recorder is running; this one stops")
        return EXIT_BUSY

    instrument = Instrument(args.segment, args.security_id, args.symbol.strip())
    api = PlatformApi()
    from core.config import REPO_ROOT
    writer = BatchWriter(lambda rows: api.post_rows(batch_body(session, instrument, rows)), say,
                         REPO_ROOT / "logs" / "dhan-trades", f"dhan-trades-{session}", noun="row",
                         thread_name="dhan-trades-writer", max_pending=MAX_PENDING_ROWS)
    recorder = TradesRecorder(session, until, instrument, lambda: dhan_credentials(api, say=say), writer, say=say)
    return recorder.run()


if __name__ == "__main__":
    # Absolute imports from the engine root, however this file was launched.
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
    sys.exit(main())
