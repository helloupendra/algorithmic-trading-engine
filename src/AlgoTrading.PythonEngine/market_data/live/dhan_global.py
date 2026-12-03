"""
US stocks at night, from Dhan's Global Stocks Live Feed, recorded as minute bars.

Dhan streams US-listed stocks and funds (segment INX_EQ) on a socket of its own,
wss://global-stocks-api-feed.dhan.co. The desk records about twenty of them
through the US session, which is the Indian night: the India funds (and the
Indian ADRs, should Dhan ever list them) for the morning briefing's "overnight"
line, and a handful of large US names and index funds for context.

The API starts this for each US session (DhanGlobalScheduler, off unless
Dhan:Global:Enabled), from five minutes before the open to ten after the close,
New York time with its daylight saving (19:55-02:40 IST in winter, 18:55-01:40
in New York's summer):

    python -m market_data.live.dhan_global --session 2026-12-03 \\
        --open 2026-12-03T14:30:00Z --close 2026-12-03T21:00:00Z --until 2026-12-03T21:10:00Z

What Dhan sends, from its "Global Stocks Live Feed" page and read on the socket
on 4 Dec 2026 (01:53 IST, US session open; 7 listings, 30 s):
  - subscribe messages are JSON, at most 100 instruments each:
    {"requestCode": 15 (trade) or 17 (OHLC), "instrumentCount": n,
     "instrumentList": [{"exchangeSegment": "INX_EQ", "securityId": "10009619"}]};
  - packets are binary and little-endian, several to a frame. An 11-byte header
    (uint8 segment, 14 for INX_EQ; int32 security id, twice; uint8 length of
    the packet; uint8 code), then the body:
      1 trade (27 bytes): float32 last price, int32 day volume, int32 trade
        time (LTT), int32 update time (LUT);
      3 OHLC (27): float32 open, close, high, low, in that order;
      32 previous close (15), 33 price band (19: upper, lower), 36 52-week (19:
        high, low): each once, on subscribing;
      29 market status (18: three bytes of market type, int32 status), on a
        change of the session's state;
      50 error (13: int16 code), alone in its frame, then Dhan closes;
  - trades came about once a second per liquid listing, OHLC packets as often;
  - during the session the OHLC packet's "close" is the previous close;
  - at the close Dhan stopped: the last trades were stamped 15:59:58 New York,
    and in the 35 s after 16:00 nothing came (no closing-auction print, no
    after-hours trade, no status packet). So a session's close here is the last
    trade Dhan sent, which can be a few cents off the official close.

Trade times. Dhan's page calls LTT a Unix epoch, and its sample decodes to 2016
unless read as seconds since 1980. On the socket, LTT was IST wall-clock time
written as an epoch (5h30m ahead of the clock, as the NSE feed's were until
2 Dec 2026) and LUT a true UTC epoch, within a second of the moment the packet
arrived. So each trade's time is read by what its own LUT proves: LTT less 0,
5h30m or the 1980 offset, whichever puts the trade at most 15 minutes before
its update and not after it. Should none fit, the update time stands in, and
failing that the arrival. The reading is counted and stored with the session
(TradeTimeReading), and every bar keeps when its last packet arrived here (UTC,
the server's clock).

What is stored (POST /api/Dhan/global/rows):
  - a one-minute bar per listing per minute of the regular session, by trade
    time: open, high, low, close, Dhan's day volume at the bar's last trade, the
    packets that made it (dhan_global_bars). The closing print, stamped at the
    close itself, goes into the last minute. Trades before the open or after the
    close (the snapshot of last night's after-hours print, after-hours trades)
    make no bar and are only counted;
  - per listing per session (dhan_global_sessions): the previous close, the
    session's open, high, low and close from its trades, Dhan's own OHLC
    packet, the price band and the 52-week range.
A minute is posted five seconds after it ends, once. Twenty listings make about
7,800 bars a night, against about 470,000 rows for a quote a second each: the
bars keep the night's path, its open and its close, which is all the briefing
and the research ahead ask (docs/modules/dhan_connector.md, "US stocks at night").

Sockets. Dhan allows five per client id, shared by every feed (its global-feed
page says so as well), and a sixth disconnects the OLDEST with 805: in the day
that is the live NSE feed. This process opens exactly one, only at night: it
refuses to connect inside 08:30-16:30 IST on any day (exit 6), never opens a
socket while the last one's thread is alive, never reconnects after 805 or 806,
reconnects after 807-810 only with a different token, and otherwise waits 5 s,
10 s, 20 s ... up to 2 minutes between at most MAX_CONNECTS connects. A file lock
keeps it to one process.

Exit codes, the contract with DhanGlobalSchedule.ReadExit (C#):
  0  recorded: it stayed to --until and stored bars;
  3  nothing streamed: it stayed to --until and no regular-session trade came;
  4  refused: 805, 806, a token Dhan refused with no other to try;
  5  busy: another global recorder holds the lock;
  6  not allowed: the window touches the Indian day; nothing was opened;
  1  anything else (no token, no instrument, the connects used up, rows left unstored, ...).

The token is never printed: every line is redacted first, and the socket's
address is never shown.
"""

from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import threading
import time
from collections import Counter
from datetime import date, datetime, time as clock_time, timedelta, timezone
from pathlib import Path
from typing import NamedTuple
from urllib.parse import urlencode

from market_data.live.dhan_recording import BatchRefused, BatchWriter, dhan_credentials, one_process_lock

FEED_URL = "wss://global-stocks-api-feed.dhan.co/"
SEGMENT = "INX_EQ"
SEGMENT_CODE = 14

#: Request codes.
SUBSCRIBE_TRADE = 15
SUBSCRIBE_OHLC = 17
DISCONNECT_FEED = 12
MAX_PER_MESSAGE = 100

#: Message codes (byte 10 of the header), and each packet's whole size.
TRADE, OHLC, MARKET_STATUS, PREV_CLOSE, CIRCUIT, WEEK52, ERROR = 1, 3, 29, 32, 33, 36, 50
SIZES = {TRADE: 27, OHLC: 27, MARKET_STATUS: 18, PREV_CLOSE: 15, CIRCUIT: 19, WEEK52: 19, ERROR: 13}
KINDS = {TRADE: "trade", OHLC: "ohlc", MARKET_STATUS: "status", PREV_CLOSE: "prev-close", CIRCUIT: "circuit",
         WEEK52: "week52", ERROR: "error"}

HEADER = struct.Struct("<BiiBB")            # segment, security id, security id again, length, code
HEADER_SIZE = HEADER.size                   # 11
_TRADE = struct.Struct("<fiii")             # last price, day volume, trade time, update time
_FOUR_FLOATS = struct.Struct("<ffff")       # OHLC: open, close, high, low
_TWO_FLOATS = struct.Struct("<ff")
_ONE_FLOAT = struct.Struct("<f")
_STATUS = struct.Struct("<3si")
_ERROR = struct.Struct("<h")

EXIT_RECORDED = 0
EXIT_FAILED = 1
EXIT_NOTHING = 3
EXIT_REFUSED = 4
EXIT_BUSY = 5
EXIT_NOT_ALLOWED = 6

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

IST = timezone(timedelta(hours=5, minutes=30))

#: The Indian day no global socket may touch, IST (DhanGlobalSchedule.IndianDayFrom/Until in C#).
INDIAN_DAY_FROM = clock_time(8, 30)
INDIAN_DAY_UNTIL = clock_time(16, 30)


def touches_indian_day(start: datetime, end: datetime) -> bool:
    """True when any moment from start to end falls inside 08:30-16:30 IST on any date."""
    if end < start:
        start, end = end, start
    day = start.astimezone(IST).date()
    last = end.astimezone(IST).date()
    while day <= last:
        band_from = datetime.combine(day, INDIAN_DAY_FROM, tzinfo=IST)
        band_until = datetime.combine(day, INDIAN_DAY_UNTIL, tzinfo=IST)
        if start < band_until and end > band_from:
            return True
        day += timedelta(days=1)
    return False


# ------------------------------------------------------------------ packets


class Packet(NamedTuple):
    """One packet of a frame, decoded; `fields` holds its numbers by name."""

    kind: str                       # one of KINDS' values, or "unknown"
    raw: bytes
    code: int | None = None
    security_id: int | None = None
    fields: dict | None = None
    odd: str | None = None          # why the packet read oddly, if it did


def _price(value) -> float | None:
    """A float32 price to four decimals (US ticks are cents, a hundredth of a cent below $1). Zero is "none"."""
    if value is None or not math.isfinite(value) or value <= 0:
        return None
    return round(value, 4)


def parse_frame(data) -> list[Packet]:
    """
    Every packet in one websocket frame, in order. A packet is advanced by its
    own length byte, with Dhan's size table as the fallback and the check, as
    Dhan's page asks: a known packet longer than the table (fields Dhan added)
    is read from its first bytes and stepped over whole; one that says it is
    shorter than its fields is read by the table. Either is flagged. Bytes that
    cannot be placed end the frame as one "unknown" packet holding all of them:
    nothing is guessed, and the loop cannot spin.
    """
    data = bytes(data)
    packets, offset = [], 0
    while offset < len(data):
        rest = len(data) - offset
        if rest < HEADER_SIZE:
            packets.append(Packet("unknown", data[offset:]))
            break
        segment, security_id, _again, length, code = HEADER.unpack_from(data, offset)
        size = length or SIZES.get(code, 0)
        odd = None
        if code in SIZES and length != SIZES[code]:
            if length:
                odd = f"code {code} said {length} bytes where Dhan's table says {SIZES[code]}"
            size = max(size, SIZES[code])
        if size < HEADER_SIZE or size > rest:
            packets.append(Packet("unknown", data[offset:], code=code, security_id=security_id))
            break
        raw = data[offset:offset + size]
        packets.append(_decode(code, security_id, raw, segment, odd))
        offset += size
    return packets


def _decode(code: int, security_id: int, raw: bytes, segment: int, odd: str | None) -> Packet:
    kind = KINDS.get(code)
    if kind is None or len(raw) < SIZES[code]:
        return Packet("unknown", raw, code=code, security_id=security_id, odd=odd)
    if segment not in (SEGMENT_CODE, 0):
        odd = odd or f"segment {segment}, not INX_EQ ({SEGMENT_CODE})"
    body = HEADER_SIZE
    if code == TRADE:
        ltp, volume, ltt, lut = _TRADE.unpack_from(raw, body)
        fields = {"ltp": _price(ltp), "volume": volume, "ltt": ltt, "lut": lut}
    elif code == OHLC:
        open_, close, high, low = _FOUR_FLOATS.unpack_from(raw, body)
        fields = {"open": _price(open_), "high": _price(high), "low": _price(low), "close": _price(close)}
    elif code == PREV_CLOSE:
        fields = {"prevClose": _price(_ONE_FLOAT.unpack_from(raw, body)[0])}
    elif code == CIRCUIT:
        upper, lower = _TWO_FLOATS.unpack_from(raw, body)
        fields = {"upper": _price(upper), "lower": _price(lower)}
    elif code == WEEK52:
        high, low = _TWO_FLOATS.unpack_from(raw, body)
        fields = {"high": _price(high), "low": _price(low)}
    elif code == MARKET_STATUS:
        market, status = _STATUS.unpack_from(raw, body)
        fields = {"market": market.rstrip(b"\x00").decode("ascii", "replace"), "status": status}
    else:
        fields = {"reason": _ERROR.unpack_from(raw, body)[0]}
    return Packet(kind, raw, code, security_id, fields, odd)


def subscribe_messages(security_ids) -> list[dict]:
    """Trade, then OHLC, for every listing, at most 100 to a message."""
    ids = [str(i) for i in security_ids]
    messages = []
    for code in (SUBSCRIBE_TRADE, SUBSCRIBE_OHLC):
        for start in range(0, len(ids), MAX_PER_MESSAGE):
            chunk = ids[start:start + MAX_PER_MESSAGE]
            messages.append({"requestCode": code, "instrumentCount": len(chunk),
                             "instrumentList": [{"exchangeSegment": SEGMENT, "securityId": i} for i in chunk]})
    return messages


# ------------------------------------------------------------- trade times

#: How LTT is read, tried in order: (name, seconds LTT is ahead of true UTC).
TIME_READINGS = (("utc", 0), ("ist", 19800), ("since-1980", -315532800))

#: A trade's update comes at most this long after the trade. The update time
#: travels with its trade, so a stale snapshot still fits.
MAX_UPDATE_LAG_SECONDS = 900

#: How far ahead of our clock a stamp may be: the two clocks need not agree to the second.
MAX_AHEAD_SECONDS = 120

#: An update time older than this is not believed.
MAX_UPDATE_AGE_SECONDS = 14 * 86400


def trade_time(ltt: int, lut: int, received: float) -> tuple[float, str]:
    """
    A trade's time as a UTC epoch, and how it was read: "utc", "ist" or
    "since-1980" when its update time (LUT, true UTC) proves that reading of LTT;
    "update-time" when LUT is plausible but no reading of LTT fits it; "arrival"
    when neither can be believed.
    """
    lut_ok = lut > 0 and received - MAX_UPDATE_AGE_SECONDS <= lut <= received + MAX_AHEAD_SECONDS
    if lut_ok and ltt > 0:
        for name, ahead in TIME_READINGS:
            lag = lut - (ltt - ahead)
            if -MAX_AHEAD_SECONDS <= lag <= MAX_UPDATE_LAG_SECONDS:
                return float(ltt - ahead), name
    if lut_ok:
        return float(lut), "update-time"
    return received, "arrival"


# ---------------------------------------------------------------- the night


def _utc(epoch: float) -> str:
    return datetime.fromtimestamp(epoch, tz=timezone.utc).isoformat().replace("+00:00", "Z")


def _iso(moment: datetime) -> str:
    return moment.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


class Listing(NamedTuple):
    security_id: int
    ticker: str


class _Bar:
    __slots__ = ("open", "high", "low", "close", "first", "last", "day_volume", "updates", "received")

    def __init__(self, price, at, day_volume, received):
        self.open = self.high = self.low = self.close = price
        self.first = self.last = at
        self.day_volume = day_volume
        self.updates = 0
        self.received = received

    def take(self, price, at, day_volume, received):
        if at < self.first:
            self.first, self.open = at, price
        if at >= self.last:
            self.last, self.close, self.received = at, price, received
        self.high = max(self.high, price)
        self.low = min(self.low, price)
        self.day_volume = max(self.day_volume, day_volume)
        self.updates += 1


class _Session:
    """One listing's session as seen so far; None where nothing has been seen."""

    FIELDS = ("prevClose", "open", "high", "low", "close", "firstTradeUtc", "lastTradeUtc", "dayVolume",
              "dhanOpen", "dhanHigh", "dhanLow", "dhanClose", "dhanOhlcReceivedUtc", "upperCircuit",
              "lowerCircuit", "high52Week", "low52Week", "tradeTimeReading")

    def __init__(self):
        self.values = dict.fromkeys(self.FIELDS)
        self.first = self.last = None          # epochs of the first and last regular-session trade
        self.dirty = False

    def set(self, name, value):
        if value is not None and self.values[name] != value:
            self.values[name] = value
            self.dirty = True


class NightBook:
    """
    Every listing's minute bars and session, built from the packets. Not
    thread-safe; the recorder holds its lock around it.
    """

    #: A minute is posted this long after it ends: the last second's trade has arrived by then.
    SETTLE_SECONDS = 5.0

    def __init__(self, open_utc: datetime, close_utc: datetime, listings):
        self.open = open_utc.timestamp()
        self.close = close_utc.timestamp()
        self.listings = {listing.security_id: listing for listing in listings}
        self._bars: dict[int, dict[int, _Bar]] = {i: {} for i in self.listings}
        self._posted: dict[int, set] = {i: set() for i in self.listings}
        self._sessions = {i: _Session() for i in self.listings}
        self.counts = Counter()             # trade, bar-trade, extended, late, no-price, ohlc, reference, other
        self.readings = Counter()           # how trade times were read
        self.trading = set()                # listings with a regular-session trade

    def take(self, packet: Packet, received: datetime) -> str:
        """Takes one packet; says what it was to the night."""
        if packet.security_id not in self.listings:
            # Dhan's "no data yet" reference packets carry security id 0; anything else is not ours.
            self.counts["other"] += 1
            return "other"
        session = self._sessions[packet.security_id]
        f = packet.fields or {}
        if packet.kind == "trade":
            return self._trade(packet.security_id, session, f, received)
        if packet.kind == "ohlc":
            self.counts["ohlc"] += 1
            if f["close"] is None and f["open"] is None:
                return "ohlc"
            for name in ("open", "high", "low", "close"):
                session.set("dhan" + name.capitalize(), f[name])
            session.set("dhanOhlcReceivedUtc", _iso(received))
            return "ohlc"
        self.counts["reference"] += 1
        if packet.kind == "prev-close":
            session.set("prevClose", f["prevClose"])
        elif packet.kind == "circuit":
            session.set("upperCircuit", f["upper"])
            session.set("lowerCircuit", f["lower"])
        elif packet.kind == "week52":
            session.set("high52Week", f["high"])
            session.set("low52Week", f["low"])
        return "reference"

    def _trade(self, security_id: int, session: _Session, f: dict, received: datetime) -> str:
        self.counts["trade"] += 1
        price = f["ltp"]
        if price is None:
            self.counts["no-price"] += 1
            return "no-price"
        at, reading = trade_time(f["ltt"], f["lut"], received.timestamp())
        self.readings[reading] += 1
        if not self.open <= at <= self.close:
            # Last night's after-hours print in the subscribe snapshot, pre-market or after-hours trades.
            self.counts["extended"] += 1
            return "extended"
        self.trading.add(security_id)
        volume = max(0, f["volume"])
        if session.first is None or at < session.first:
            session.first = at
            session.set("open", price)
            session.set("firstTradeUtc", _utc(at))
        if session.last is None or at >= session.last:
            session.last = at
            session.set("close", price)
            session.set("lastTradeUtc", _utc(at))
        high, low = session.values["high"], session.values["low"]
        session.set("high", price if high is None else max(high, price))
        session.set("low", price if low is None else min(low, price))
        session.set("dayVolume", max(volume, session.values["dayVolume"] or 0))
        session.set("tradeTimeReading", reading)

        # The closing print, stamped at the close itself, belongs to the last minute.
        minute = int(min(at, self.close - 1) // 60 * 60)
        if minute in self._posted[security_id]:
            self.counts["late"] += 1
            return "late"
        bars = self._bars[security_id]
        bar = bars.get(minute)
        if bar is None:
            bar = bars[minute] = _Bar(price, at, volume, received)
        bar.take(price, at, volume, received)
        self.counts["bar-trade"] += 1
        return "bar"

    def due_bars(self, now: float, force: bool = False) -> list[dict]:
        """The bars of minutes over by SETTLE_SECONDS (every bar, forced), each once."""
        out = []
        for security_id, bars in self._bars.items():
            ticker = self.listings[security_id].ticker
            for minute in sorted(bars):
                if not force and minute + 60 + self.SETTLE_SECONDS > now:
                    break
                bar = bars.pop(minute)
                self._posted[security_id].add(minute)
                out.append({"kind": "bar", "securityId": security_id, "ticker": ticker,
                            "barStartUtc": _utc(minute), "open": bar.open, "high": bar.high, "low": bar.low,
                            "close": bar.close, "dayVolume": bar.day_volume, "updates": bar.updates,
                            "lastTradeUtc": _utc(bar.last), "lastReceivedUtc": _iso(bar.received)})
        return out

    def changed_sessions(self, force: bool = False) -> list[dict]:
        """Each listing's session that changed since it was last taken (every one that has anything, forced)."""
        out = []
        for security_id, session in self._sessions.items():
            if not session.dirty and not (force and any(v is not None for v in session.values.values())):
                continue
            session.dirty = False
            row = {"kind": "session", "securityId": security_id, "ticker": self.listings[security_id].ticker}
            row.update({k: v for k, v in session.values.items() if v is not None})
            out.append(row)
        return out

    def session_of(self, security_id: int) -> dict:
        return dict(self._sessions[security_id].values)


# ---------------------------------------------------------------- the recorder


def _ist(moment: datetime) -> str:
    return f"{moment.astimezone(IST):%H:%M:%S} IST"


class MinuteStats:
    """What one minute of recording did, for the status line."""

    def __init__(self):
        self.frames = 0
        self.bytes = 0
        self.packets = Counter()            # by kind, unknown included
        self.trading = set()                # listings with a trade this minute
        self.bars = 0
        self.parse_seconds = 0.0


class GlobalRecorder:
    """One US session until --until: the token, the socket, the night's bars, the writer."""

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
    #: Sessions are posted at most this often (and at the end): the API merges each.
    SESSIONS_EVERY_SECONDS = 60.0

    def __init__(self, session: str, open_utc: datetime, close_utc: datetime, until: datetime, listings,
                 credentials, writer, app_factory=None, now=None, monotonic=time.monotonic, sleep=time.sleep,
                 say=None, feed_url: str = FEED_URL):
        self.session = session
        self.open_utc = open_utc
        self.close_utc = close_utc
        self.until = until
        self.listings = list(listings)
        self._credentials = credentials
        self._writer = writer
        self._app_factory = app_factory
        self._now = now or (lambda: datetime.now(timezone.utc))
        self._monotonic = monotonic
        self._sleep = sleep
        self._say_raw = say or (lambda line: print(f"[dhan-global] {line}", flush=True))
        self._feed_url = feed_url
        self._secrets: set = set()
        self._lock = threading.Lock()
        self.book = NightBook(open_utc, close_utc, self.listings)
        self._minute = MinuteStats()
        self.totals = Counter()
        self.refused = None
        self.connects = 0
        self.first_trade_at = None
        self._statuses_said = 0
        self._last_sessions = None

    # ------------------------------------------------------------- output

    def say(self, line: str):
        self._say_raw(self.redact(str(line)))

    def redact(self, text: str) -> str:
        for secret in sorted((s for s in self._secrets if s), key=len, reverse=True):
            text = text.replace(secret, "***")
        return text

    # ---------------------------------------------------------------- run

    def run(self) -> int:
        if touches_indian_day(self._now(), self.until):
            self.say(f"the window to {_ist(self.until)} touches the Indian day (08:30-16:30 IST), when the "
                     f"day's feeds hold Dhan's sockets; nothing opened")
            return EXIT_NOT_ALLOWED
        if not self.listings:
            self.say("no US listing to record (Dhan's US instrument list could not be read, or lists none of them)")
            return EXIT_FAILED
        credential = self._credentials()
        if credential is None:
            self.say("no usable Dhan token (the API has no Dhan session and .env none that is valid); nothing recorded")
            return EXIT_FAILED
        client_id, token, where = credential
        self._secrets.update((client_id, token))
        self.say(f"US session {self.session}: {len(self.listings)} listing(s) "
                 f"({', '.join(l.ticker for l in self.listings)}), regular session {_ist(self.open_utc)} to "
                 f"{_ist(self.close_utc)}, recording until {_ist(self.until)}, with the Dhan token from {where}")

        self._writer.start()
        pause = self.FIRST_PAUSE_SECONDS
        gave_up = None
        while self._left() > self.LAST_CONNECT_SECONDS:
            if touches_indian_day(self._now(), self._now()):
                gave_up = "the clock reached the Indian day"
                break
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
                    self.say("no other token to try; not reconnecting tonight")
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

        self._release(force=True)
        left = self._writer.close()
        book = self.book
        readings = ", ".join(f"{n:,} {name}" for name, n in book.readings.most_common()) or "none"
        silent = [l.ticker for l in self.listings if l.security_id not in book.trading]
        self.say(f"done: {book.counts['trade']:,} trade packet(s), {book.counts['bar-trade']:,} in the session "
                 f"({book.counts['extended']:,} outside it, {book.counts['late']:,} late), {book.counts['ohlc']:,} OHLC; "
                 f"trade times read as {readings}; {len(book.trading)} of {len(self.listings)} listing(s) traded"
                 + (f" (none from {', '.join(silent)})" if silent and book.trading else "")
                 + f"; {self._writer.stored:,} row(s) stored, {left} unstored; {self.connects} connect(s)"
                 + (f"; stopped early: {gave_up}" if gave_up else ""))
        if self.refused is not None:
            return EXIT_REFUSED
        if left or gave_up:
            return EXIT_FAILED
        return EXIT_RECORDED if book.trading else EXIT_NOTHING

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
            messages = subscribe_messages(l.security_id for l in self.listings)
            for message in messages:
                app.send(json.dumps(message))
            self.say(f"connected (connect {connection}); subscribed trade and OHLC for {len(self.listings)} "
                     f"listing(s) in {len(messages)} message(s)")

        def on_message(_, raw):
            if isinstance(raw, str):
                self.totals["text"] += 1
                if self.totals["text"] == 1:
                    self.say(f"a text message from Dhan: {self.redact(raw[:200])}")
                return
            self._on_frame(raw, state)

        def on_error(_, error):
            state["closed"] = state["closed"] or f"{type(error).__name__}: {self.redact(str(error))[:200]}"

        def on_close(_, code, message):
            state["closed"] = state["closed"] or f"closed ({code} {self.redact(str(message or ''))[:120]})".strip()
            ended.set()

        query = urlencode({"clientId": client_id, "token": token, "authType": 2, "version": 2})
        factory = self._app_factory
        if factory is None:
            import websocket
            factory = websocket.WebSocketApp
        app = factory(f"{self._feed_url}?{query}", on_open=on_open, on_message=on_message, on_error=on_error,
                      on_close=on_close)
        thread = threading.Thread(target=app.run_forever, name="dhan-global-socket", daemon=True)
        thread.start()

        last_stats = self._monotonic()
        while not ended.is_set() and self.refused is None and not state["credentials"]:
            left = self._left()
            if left <= 0:
                break
            ended.wait(timeout=min(1.0, left))
            self._release()
            if self._monotonic() - last_stats >= self.STATS_EVERY_SECONDS:
                last_stats = self._monotonic()
                self._say_minute()

        if not ended.is_set():
            # The window is over, or Dhan refused us and left the socket open:
            # Dhan's own disconnect, then the socket.
            try:
                app.send(json.dumps({"requestCode": DISCONNECT_FEED}))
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

    def _on_frame(self, raw: bytes, state: dict):
        received = self._now()
        started = time.perf_counter()
        with self._lock:
            minute = self._minute
            minute.frames += 1
            minute.bytes += len(raw)
            for packet in parse_frame(raw):
                minute.packets[packet.kind] += 1
                self.totals[packet.kind] += 1
                if packet.kind == "error":
                    self._error(packet, state)
                elif packet.kind == "status":
                    self._status(packet, received)
                elif packet.kind == "unknown":
                    if self.totals["unknown"] == 1:
                        self.say(f"a packet the parser could not place (code {packet.code}, {len(packet.raw)} bytes): "
                                 f"{packet.raw[:64].hex()}")
                else:
                    if packet.odd and self.totals["odd"] == 0:
                        self.say(f"an odd {packet.kind} packet: {packet.odd}")
                    if packet.odd:
                        self.totals["odd"] += 1
                    if self.book.take(packet, received) == "bar":
                        minute.trading.add(packet.security_id)
                        if self.first_trade_at is None:
                            self.first_trade_at = received
                            ticker = self.book.listings[packet.security_id].ticker
                            self.say(f"first session trade at {_ist(received)} ({ticker} "
                                     f"{packet.fields['ltp']}); trade times read as "
                                     f"{self.book.readings.most_common(1)[0][0]}")
            minute.parse_seconds += time.perf_counter() - started

    def _error(self, packet: Packet, state: dict):
        reason = packet.fields["reason"]
        if reason in REFUSING_REASONS:
            self.refused = reason
            self.say(f"Dhan disconnected the recorder: {reason}, {REFUSING_REASONS[reason]}. Not reconnecting tonight.")
        elif reason in CREDENTIAL_REASONS:
            self.refused = reason
            state["credentials"] = True
            self.say(f"Dhan disconnected the recorder: {reason}, {CREDENTIAL_REASONS[reason]}")
        else:
            self.say(f"Dhan disconnected the recorder with reason code {reason}")

    def _status(self, packet: Packet, received: datetime):
        self._statuses_said += 1
        if self._statuses_said <= 20:
            self.say(f"market status at {_ist(received)}: market {packet.fields['market']!r}, "
                     f"status {packet.fields['status']}")

    def _release(self, force: bool = False):
        """Bars whose minute is over (all, forced), and the sessions once a minute (all, forced), to the writer."""
        at = self._monotonic()
        with self._lock:
            rows = self.book.due_bars(self._now().timestamp(), force=force)
            if force or self._last_sessions is None or at - self._last_sessions >= self.SESSIONS_EVERY_SECONDS:
                self._last_sessions = at
                rows.extend(self.book.changed_sessions(force=force))
            self._minute.bars += sum(1 for r in rows if r["kind"] == "bar")
        for row in rows:
            self._writer.put(row)

    def _say_minute(self):
        with self._lock:
            minute, self._minute = self._minute, MinuteStats()
            counts, readings = Counter(self.book.counts), Counter(self.book.readings)
        packets = sum(minute.packets.values())
        reading = readings.most_common(1)[0][0] if readings else "none yet"
        self.say(
            f"last minute: {packets:,} packet(s) ({minute.packets['trade']:,} trade, {minute.packets['ohlc']:,} OHLC, "
            f"{minute.packets['unknown']} unknown), {minute.bytes / 1e3:.1f} kB received; "
            f"{len(minute.trading)} of {len(self.listings)} listing(s) traded; {minute.bars} bar(s) posted; "
            f"night so far: {counts['bar-trade']:,} session trade(s), {counts['extended']:,} outside the session, "
            f"{counts['late']:,} late; trade times read as {reading}; "
            f"parse {1000 * minute.parse_seconds / packets if packets else 0:.3f} ms a packet; "
            f"{self._writer.stored:,} stored, {self._writer.waiting:,} waiting; "
            f"connects {self.connects}, reconnects {max(0, self.connects - 1)}")


# ------------------------------------------------------------ the API and Dhan

class PlatformApi:
    """The three calls the recorder makes to the platform's API, as the engine's service account."""

    def __init__(self, base_url: str | None = None):
        from core.api_client import build_session
        from core.config import API_BASE_URL, VERIFY_SSL
        self._base = (base_url or API_BASE_URL).rstrip("/")
        self._verify = VERIFY_SSL
        self._http = build_session(base_url=self._base)

    def instruments(self) -> dict:
        response = self._http.get(f"{self._base}/api/Dhan/global/instruments", verify=self._verify, timeout=60)
        response.raise_for_status()
        return response.json()

    def session(self):
        return self._http.get(f"{self._base}/api/Dhan/session", verify=self._verify, timeout=15)

    def post_rows(self, body: dict):
        response = self._http.post(f"{self._base}/api/Dhan/global/rows", json=body, verify=self._verify, timeout=30)
        if response.status_code == 400:
            # A batch the API will never take: kept in a file, not retried for ever.
            raise BatchRefused(response.text[:200])
        response.raise_for_status()


def batch_body(session: str, rows: list[dict]) -> dict:
    """The writer's items, bars and sessions mixed, as one post."""
    def plain(row):
        return {k: v for k, v in row.items() if k != "kind"}
    return {"session": session,
            "bars": [plain(r) for r in rows if r.get("kind") == "bar"],
            "sessions": [plain(r) for r in rows if r.get("kind") == "session"]}


def listings_from(answer: dict) -> tuple[list[Listing], list[str]]:
    """The listings the API's answer names, and the tickers it says Dhan does not list."""
    listings = []
    for item in answer.get("instruments") or []:
        try:
            security_id = int(item["securityId"])
            ticker = str(item["ticker"]).strip().upper()
        except (KeyError, TypeError, ValueError):
            continue
        if security_id > 0 and ticker:
            listings.append(Listing(security_id, ticker))
    missing = [str(t) for t in answer.get("notListed") or []]
    return listings, missing


#: Rows held while the API cannot take them, at most: a whole night's bars.
MAX_PENDING_ROWS = 20_000


def _parse_utc(text: str, name: str) -> datetime:
    moment = datetime.fromisoformat(text.strip().replace("Z", "+00:00"))
    if moment.tzinfo is None:
        raise ValueError(f"--{name} needs a time zone, e.g. 2026-12-03T21:10:00Z")
    return moment.astimezone(timezone.utc)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="Record US listings from Dhan's Global Stocks Live Feed as minute bars.")
    parser.add_argument("--session", required=True, help="the US session's New York date, yyyy-mm-dd")
    parser.add_argument("--open", required=True, help="the regular session's open, ISO 8601 with a zone (UTC)")
    parser.add_argument("--close", required=True, help="the regular session's close, ISO 8601 with a zone (UTC)")
    parser.add_argument("--until", required=True, help="when to disconnect, ISO 8601 with a zone (UTC)")
    args = parser.parse_args(argv)

    def say(line):
        print(f"[dhan-global] {line}", flush=True)

    try:
        session = date.fromisoformat(args.session).isoformat()
        open_utc, close_utc, until = _parse_utc(args.open, "open"), _parse_utc(args.close, "close"), _parse_utc(args.until, "until")
        if not open_utc < close_utc <= until or close_utc - open_utc > timedelta(hours=8):
            raise ValueError("open, close and until must come in that order, the session at most eight hours")
    except ValueError as ex:
        say(f"bad arguments: {ex}")
        return EXIT_FAILED
    now = datetime.now(timezone.utc)
    if now >= until:
        say(f"the window ended at {_ist(until)}; nothing to do")
        return EXIT_NOTHING
    if touches_indian_day(now, until):
        say(f"the window to {_ist(until)} touches the Indian day (08:30-16:30 IST); nothing opened")
        return EXIT_NOT_ALLOWED

    lock = one_process_lock("dhan-global")
    if lock is None:
        say("another global recorder is running; this one stops")
        return EXIT_BUSY

    api = PlatformApi()
    try:
        listings, missing = listings_from(api.instruments())
    except Exception as ex:
        say(f"the API could not say what to subscribe ({type(ex).__name__}); nothing recorded")
        return EXIT_FAILED
    if missing:
        say(f"not listed by Dhan, so not recorded: {', '.join(missing)}")

    from core.config import REPO_ROOT
    writer = BatchWriter(lambda rows: api.post_rows(batch_body(session, rows)), say,
                         REPO_ROOT / "logs" / "dhan-global", f"dhan-global-{session}", noun="row",
                         thread_name="dhan-global-writer", max_pending=MAX_PENDING_ROWS)
    recorder = GlobalRecorder(session, open_utc, close_utc, until, listings, lambda: dhan_credentials(api, say=say),
                              writer, say=say)
    return recorder.run()


if __name__ == "__main__":
    # Absolute imports from the engine root, however this file was launched.
    sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
    sys.exit(main())
