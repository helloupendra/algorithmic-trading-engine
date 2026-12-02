"""
Dhan's live market feed — a binary websocket — as a VendorFeed.

Only what is Dhan's own: the login carried in the socket's query string, the
little-endian packets (one layout per response code), the segment + security id
that name an instrument instead of a symbol, the 100-instruments-per-request and
5000-per-connection limits, and the disconnect codes that say why a socket was
dropped. Storage, Redis, greeks, the watchlist and every watchdog come from
core.live.feed_runner.

Three things are Dhan's because of how much Dhan sends. Full mode carries about
ten packets a second per instrument (measured on MCX, 2026-09-14), and every
tick is stored through the API and put on the strategy stream — a few hundred
instruments at that rate would swamp a 2-vCPU server and its disk. So ticks
are conflated to one per instrument per DHAN_MIN_TICK_INTERVAL_MS, each carrying
the instrument's latest state; the five-level book stays out of the strategy
stream; and the extra instruments the API names (the universe) ride on the same
socket as the watchlist. The credential comes from the API, where the console's
daily Connect sign-in puts it, with .env as the fallback.

Layouts follow Dhan's v2 documentation and its Python SDK's struct formats.
Three things they leave open are handled defensively and named where they are
handled: whether a trade time is true UTC or IST wall-clock, the index packet's
layout, and whether one websocket frame can carry several packets.

The socket thread reads and does almost nothing else (DHAN_INGEST=emitter, the
default). Per frame it reads the header, looks the instrument up and keeps the
frame as that instrument's latest packet of its kind; one "dhan-emit" thread
decodes, merges, conflates and hands the ticks on every DHAN_EMIT_PERIOD_MS.
On 28 Sep 2026, with 23 strategy runners on the 2-vCPU server, the socket
thread did all of that itself, waited on the lock the flusher held across a
Redis write, and topped out near 300 frames a second: the kernel's receive
queue grew past 900 KB, the line went silent (Dhan stopping on a full window is
inferred, not proven), and the watchdog rebuilt the connection every few
minutes. DHAN_INGEST=inline restores that path, as the rollback.
"""

import base64
import collections
import json
import math
import os
import struct
import threading
import time
from datetime import datetime, timedelta, timezone
from typing import NamedTuple
from urllib.parse import urlencode

import websocket

try:                                        # FIONREAD, for socket_backlog_bytes(); not on Windows
    import fcntl
    import termios
    from array import array
except ImportError:                         # pragma: no cover - Windows
    fcntl = termios = array = None

from core.api_client import build_session
from core.tls import tls_verify
from core.config import API_BASE_URL, ENV_FILE, VERIFY_SSL
from core.live.symbol_list import symbols_for
from core.live.vendor_feed import FeedEvent, VendorFeed, close_detail

FEED_URL = "wss://api-feed.dhan.co"

#: The exchange segments, by the name requests use and the number packets carry.
SEGMENTS = {
    "IDX_I": 0,
    "NSE_EQ": 1,
    "NSE_FNO": 2,
    "NSE_CURRENCY": 3,
    "BSE_EQ": 4,
    "MCX_COMM": 5,
    "BSE_CURRENCY": 7,
    "BSE_FNO": 8,
}
_SEGMENT_BY_NUMBER = {number: name for name, number in SEGMENTS.items()}

#: Subscribe request codes. Unsubscribing is the same code plus one.
TICKER, QUOTE, FULL = 15, 17, 21

#: What each segment is subscribed as. Full is the only mode that carries the
#: book (best bid/ask and five levels) and puts OI in the same packet as the
#: price, which is what an option strategy prices against. An index has no
#: book and no OI, and an equity's book is not what anything here trades on, so
#: those take Quote: the same price, volume and day range at a third the size.
MODE_BY_SEGMENT = {
    "NSE_FNO": FULL,
    "BSE_FNO": FULL,
    "MCX_COMM": FULL,
    # Currency derivatives have a book and OI too; nothing trades them yet.
    "NSE_CURRENCY": FULL,
    "BSE_CURRENCY": FULL,
    "IDX_I": QUOTE,
    "NSE_EQ": QUOTE,
    "BSE_EQ": QUOTE,
}
DEFAULT_MODE = QUOTE

#: Dhan refuses a subscribe request naming more than this many instruments.
MAX_INSTRUMENTS_PER_REQUEST = 100

#: And the platform's resolve endpoint takes at most this many symbols a call.
MAX_SYMBOLS_PER_RESOLVE = 5000

#: At most one tick per instrument per this many milliseconds, unless
#: DHAN_MIN_TICK_INTERVAL_MS says otherwise. A second is finer than any bar the
#: platform builds and than any strategy here decides on, and it cuts Full
#: mode's ~10 packets a second to one row. 0 hands on every packet.
DEFAULT_MIN_TICK_INTERVAL_MS = 1000

#: How frames get from the socket to the runner (DHAN_INGEST). "emitter": the
#: socket thread only stores each instrument's latest packet per kind, and the
#: "dhan-emit" thread decodes and hands them on. "inline": every frame is
#: decoded and handed on on the socket thread itself — the path until 28 Sep
#: 2026, kept as the rollback.
INGEST_MODES = ("emitter", "inline")
DEFAULT_INGEST = "emitter"

#: How often the emitter thread runs a pass (DHAN_EMIT_PERIOD_MS), clamped to
#: 10–1000. It is the latency the hand-off adds; the flusher it replaced also
#: woke every 100 ms.
DEFAULT_EMIT_PERIOD_MS = 100


class DhanInstrument(NamedTuple):
    """One instrument as Dhan names it: "NSE_FNO:47317:OPTIDX"."""

    segment: str
    security_id: int
    instrument: str

    @property
    def key(self) -> tuple[int, int]:
        """What a packet header carries: the segment's number and the security id."""
        return SEGMENTS[self.segment], self.security_id

    @property
    def vendor(self) -> str:
        return f"{self.segment}:{self.security_id}:{self.instrument}"


def parse_instrument(text) -> DhanInstrument | None:
    """ "SEGMENT:SECURITYID:INSTRUMENT", or None for anything else."""
    parts = str(text or "").strip().split(":")
    if len(parts) != 3:
        return None
    segment, security_id, instrument = (p.strip() for p in parts)
    if segment.upper() not in SEGMENTS or not security_id.isdigit() or not instrument:
        return None
    return DhanInstrument(segment.upper(), int(security_id), instrument.upper())


#: The indices, by canonical symbol. Fixed ids, the same table the API's resolve
#: endpoint uses, kept here so the indices subscribe with the API down. NIFTY's
#: option rows in the instrument master name their underlying 26000; the index
#: itself, on the feed, is 13.
INDEX_INSTRUMENTS = {
    "NSE:NIFTY50-INDEX": DhanInstrument("IDX_I", 13, "INDEX"),
    "NSE:NIFTYBANK-INDEX": DhanInstrument("IDX_I", 25, "INDEX"),
    "NSE:FINNIFTY-INDEX": DhanInstrument("IDX_I", 27, "INDEX"),
    "NSE:MIDCPNIFTY-INDEX": DhanInstrument("IDX_I", 442, "INDEX"),
    "BSE:SENSEX-INDEX": DhanInstrument("IDX_I", 51, "INDEX"),
    "BSE:BANKEX-INDEX": DhanInstrument("IDX_I", 69, "INDEX"),
    # Streamed for the candle-pattern "indices" group (master row NSE,I,38,NIFTYNXT50).
    "NSE:NIFTYNXT50-INDEX": DhanInstrument("IDX_I", 38, "INDEX"),
}

# ------------------------------------------------------------------- packets

#: Response codes (header byte 0).
INDEX_PACKET = 1
TICKER_PACKET = 2
QUOTE_PACKET = 4
OI_PACKET = 5
PREV_CLOSE_PACKET = 6
MARKET_STATUS_PACKET = 7
FULL_PACKET = 8
DISCONNECT_PACKET = 50

_KNOWN_CODES = frozenset({INDEX_PACKET, TICKER_PACKET, QUOTE_PACKET, OI_PACKET, PREV_CLOSE_PACKET,
                          MARKET_STATUS_PACKET, FULL_PACKET, DISCONNECT_PACKET})

#: Every multi-byte field is little-endian. Quantities and ids are unsigned, as
#: in Dhan's SDK: a negative volume is not a thing, and reading one signed would
#: only turn an overflow into a plausible-looking wrong number.
_HEADER = struct.Struct("<BHBI")           # code, message length, segment, security id
HEADER_SIZE = _HEADER.size                  # 8
_TICKER = struct.Struct("<fI")              # LTP, LTT
_QUOTE = struct.Struct("<fHIfIIIffff")      # LTP, LTQ, LTT, ATP, volume, sell qty, buy qty, O, C, H, L
_OI = struct.Struct("<I")
_PREV_CLOSE = struct.Struct("<fI")          # previous close, previous-day OI
_FULL = struct.Struct("<fHIfIIIIIIffff")    # quote fields with OI, OI high, OI low before O/C/H/L
_DEPTH_LEVEL = struct.Struct("<IIHHff")     # bid qty, ask qty, bid orders, ask orders, bid, ask
_INDEX_FIELDS = struct.Struct("<fffffI")    # value, open, close, high, low, time — UNVERIFIED
_REASON = struct.Struct("<H")

#: The size of a packet whose size is fixed. The index and market-status packets
#: are not listed: their layouts are not pinned, so their length comes from the
#: header when it is plausible and from the frame when it is not.
PACKET_SIZES = {
    TICKER_PACKET: HEADER_SIZE + _TICKER.size,                          # 16
    QUOTE_PACKET: HEADER_SIZE + _QUOTE.size,                            # 50
    OI_PACKET: HEADER_SIZE + _OI.size,                                  # 12
    PREV_CLOSE_PACKET: HEADER_SIZE + _PREV_CLOSE.size,                  # 16
    FULL_PACKET: HEADER_SIZE + _FULL.size + 5 * _DEPTH_LEVEL.size,      # 162
    DISCONNECT_PACKET: HEADER_SIZE + _REASON.size,                      # 10
}

#: Prices arrive as float32, which holds about seven significant digits: 23456.05
#: comes back as 23456.05078125. The true price is a multiple of the tick size,
#: so rounding to the tick's decimals recovers it exactly. Equity, index, F&O and
#: MCX ticks are 0.01 or coarser, so two decimals; currency derivatives tick in
#: 0.0025, so four. (Above ~131072 float32 steps by 1/64, and two decimals can be
#: a cent out — only MCX prices are that large, and they tick in whole rupees.)
PRICE_DECIMALS = {"NSE_CURRENCY": 4, "BSE_CURRENCY": 4}
_DEFAULT_PRICE_DECIMALS = 2

#: Disconnect reasons -> what the runner should do about them.
DISCONNECT_REASONS = {
    805: (FeedEvent.REFUSED, "connection limit exceeded — this Dhan account already has its maximum "
                             "of sockets open; stop another client"),
    806: (FeedEvent.REFUSED, "Data APIs are not subscribed on this Dhan account — the data plan must be "
                             "active before the feed can carry anything"),
    807: (FeedEvent.CREDENTIALS_REJECTED, "access token expired"),
    808: (FeedEvent.CREDENTIALS_REJECTED, "authentication failed"),
    809: (FeedEvent.CREDENTIALS_REJECTED, "access token invalid"),
    810: (FeedEvent.CREDENTIALS_REJECTED, "client id invalid"),
}

#: What Dhan's trade times were ahead of the wall clock by until at least
#: 13 Nov 2026: IST wall-clock time written as an epoch. By 2 Dec 2026 they were
#: true UTC epochs, so the feed reads whichever the stamps prove.
IST_OFFSET_SECONDS = 19800

#: How far ahead of our clock a converted stamp may be before it is called wrong.
#: The two clocks need not agree to the second; no exchange prints minutes ahead.
MAX_STAMP_AHEAD_SECONDS = 120

#: Fresh true-UTC-looking stamps, with no IST one seen, before the feed reads
#: every stamp as UTC. One liquid contract sends this many within seconds.
UTC_STAMPS_BEFORE_SWITCH = 100


def ltt_encodes_ist(ltt_epoch, now_utc: datetime) -> bool:
    """
    True when a trade time sits roughly 5h30m ahead of now, as a fresh IST stamp
    does. It proves the IST reading; its absence proves nothing, because a stamp
    from two hours ago no longer looks ahead at all.
    """
    if not ltt_epoch:
        return False
    ahead = ltt_epoch - now_utc.timestamp()
    return 4 * 3600 < ahead < 7 * 3600


def ltt_to_utc(ltt_epoch, now_utc: datetime, ist: bool = True) -> str | None:
    """
    A Dhan trade time as ISO-8601 UTC, like every other adapter's stamp.

    Read as IST wall-clock time unless `ist` is False. IST is the default because
    it is what Dhan sent for months (and what its SDK assumes when it formats
    these with timezone.utc as a time of day). Defaulting to UTC until a stamp
    proved IST once froze quotes: a feed restarted during the session stamped the
    snapshot of a contract that last traded at 10:00 as 15:30, and the API then
    refused its real ticks as older. The feed passes ist=False only once fresh
    stamps have shown that Dhan now sends true UTC (2 Dec 2026).

    None for a stamp that is still ahead of the clock after that: it is wrong,
    and the API files a tick with no stamp under the moment it arrived.
    """
    if not ltt_epoch or ltt_epoch <= 0:
        return None
    seconds = ltt_epoch - IST_OFFSET_SECONDS if ist else ltt_epoch
    if seconds > now_utc.timestamp() + MAX_STAMP_AHEAD_SECONDS:
        return None
    try:
        return datetime.fromtimestamp(seconds, tz=timezone.utc).isoformat().replace("+00:00", "Z")
    except (OverflowError, OSError, ValueError):
        return None


def _price(value, decimals):
    """A float32 price at its tick's precision. Zero is "no price", never a trade at zero."""
    if value is None or not math.isfinite(value) or value <= 0:
        return None
    return round(value, decimals)


def _decode_ticker(data, offset, size, decimals):
    ltp, ltt = _TICKER.unpack_from(data, offset + HEADER_SIZE)
    return {"ltp": _price(ltp, decimals), "ltt": ltt or None}


def _decode_quote(data, offset, size, decimals):
    ltp, ltq, ltt, atp, volume, sell, buy, day_open, day_close, high, low = \
        _QUOTE.unpack_from(data, offset + HEADER_SIZE)
    return {
        "ltp": _price(ltp, decimals), "ltq": ltq, "ltt": ltt or None, "atp": _price(atp, decimals),
        "volume": volume, "tot_sell_qty": sell, "tot_buy_qty": buy,
        # Dhan fills "close" only once the session has closed; it is not the
        # previous close, which comes in a packet of its own.
        "open": _price(day_open, decimals), "close": _price(day_close, decimals),
        "high": _price(high, decimals), "low": _price(low, decimals),
    }


def _decode_oi(data, offset, size, decimals):
    (oi,) = _OI.unpack_from(data, offset + HEADER_SIZE)
    return {"oi": oi}


def _decode_prev_close(data, offset, size, decimals):
    prev_close, prev_oi = _PREV_CLOSE.unpack_from(data, offset + HEADER_SIZE)
    return {"prev_close": _price(prev_close, decimals), "prev_oi": prev_oi}


def _decode_full(data, offset, size, decimals):
    (ltp, ltq, ltt, atp, volume, sell, buy, oi, oi_high, oi_low,
     day_open, day_close, high, low) = _FULL.unpack_from(data, offset + HEADER_SIZE)
    depth = []
    level_offset = offset + HEADER_SIZE + _FULL.size
    for _ in range(5):
        bid_qty, ask_qty, bid_orders, ask_orders, bid, ask = _DEPTH_LEVEL.unpack_from(data, level_offset)
        depth.append((bid_qty, bid_orders, _price(bid, decimals), _price(ask, decimals), ask_orders, ask_qty))
        level_offset += _DEPTH_LEVEL.size
    return {
        "ltp": _price(ltp, decimals), "ltq": ltq, "ltt": ltt or None, "atp": _price(atp, decimals),
        "volume": volume, "tot_sell_qty": sell, "tot_buy_qty": buy,
        "oi": oi, "oi_high": oi_high, "oi_low": oi_low,
        "open": _price(day_open, decimals), "close": _price(day_close, decimals),
        "high": _price(high, decimals), "low": _price(low, decimals),
        "depth": depth,
    }


def _decode_index(data, offset, size, decimals):
    """
    UNVERIFIED layout: value, open, close, high, low, update time. Read only as
    far as the packet is long, so a shorter real packet still yields its value
    rather than a struct error or bytes from the next packet.
    """
    body = size - HEADER_SIZE
    if body < 4:
        return None
    names = ("ltp", "open", "close", "high", "low")
    fields = {}
    for i, name in enumerate(names):
        if body >= 4 * (i + 1):
            (value,) = struct.unpack_from("<f", data, offset + HEADER_SIZE + 4 * i)
            fields[name] = _price(value, decimals)
    if body >= _INDEX_FIELDS.size:
        (ltt,) = struct.unpack_from("<I", data, offset + HEADER_SIZE + 20)
        fields["ltt"] = ltt or None
    return fields


_DECODERS = {
    TICKER_PACKET: ("ticker", _decode_ticker),
    QUOTE_PACKET: ("quote", _decode_quote),
    OI_PACKET: ("oi", _decode_oi),
    PREV_CLOSE_PACKET: ("prev_close", _decode_prev_close),
    FULL_PACKET: ("full", _decode_full),
    INDEX_PACKET: ("index", _decode_index),
}

#: Fields kept per instrument between packets. In Quote mode OI and the previous
#: close arrive in packets of their own, and a tick that dropped them because the
#: price came separately would store every option with no OI.
_STATE_FIELDS = ("ltp", "ltt", "open", "high", "low", "volume", "oi", "prev_close")

#: Decoded fields that have no column of their own, so they go to rawPayload.
#: They are merged per instrument like the columns: a conflated tick stands for
#: every packet since the last one, so a previous-close packet that happened to
#: arrive last must not leave it without the book the Full packet before it had.
_RAW_FIELDS = ("ltq", "atp", "tot_buy_qty", "tot_sell_qty", "close", "oi_high", "oi_low", "prev_oi")


def _looks_like_header(data, offset) -> bool:
    """Whether the bytes at offset could start another packet."""
    if len(data) - offset < HEADER_SIZE:
        return False
    code, _, segment, _ = _HEADER.unpack_from(data, offset)
    if code not in _KNOWN_CODES or segment not in _SEGMENT_BY_NUMBER:
        return False
    size = PACKET_SIZES.get(code)
    return size is None or len(data) - offset >= size


_IST = timezone(timedelta(hours=5, minutes=30))


def token_expiry(token) -> datetime | None:
    """
    When a Dhan access token stops working, from its own `exp` claim: a Dhan
    token is a JWT. None for anything that is not one, or names no expiry —
    such a token is offered as it always was, and Dhan stays the judge. The
    signature is not checked: this only decides whether a connect is worth
    trying, never whether a token is genuine. (The API reads a configured
    token's expiry the same way, in DhanJwt.)
    """
    parts = str(token or "").split(".")
    if len(parts) != 3:
        return None
    payload = parts[1]
    try:
        claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
        exp = claims.get("exp") if isinstance(claims, dict) else None
        if isinstance(exp, bool) or not isinstance(exp, (int, float)):
            return None
        return datetime.fromtimestamp(exp, tz=timezone.utc)
    except (ValueError, OverflowError, OSError):
        # Not base64, not JSON, or an exp no calendar holds: not a JWT we can read.
        return None


def _ist(moment: datetime) -> str:
    """ "15 Sep 15:20 IST" — the desk's clock, in the form the API's own message uses."""
    return f"{moment.astimezone(_IST):%d %b %H:%M} IST"


def _credentials_from_env_file():
    """
    The Dhan credential as .env holds it now — the fallback when the API has no
    session to give. Only the file can change under a running process — its
    environment was fixed when it started — so a token refreshed by pasting it
    into .env is found here without a restart.
    """
    try:
        from dotenv import dotenv_values
        values = dotenv_values(ENV_FILE)
    except Exception:
        return None
    client_id = (values.get("DHAN_CLIENT_ID") or os.getenv("DHAN_CLIENT_ID") or "").strip()
    token = (values.get("DHAN_ACCESS_TOKEN") or "").strip()
    return (client_id, token) if client_id and token else None


class DhanFeed(VendorFeed):
    """
    One Dhan feed socket: up to 5000 instruments, named by segment and security
    id. Dhan checks the login after the socket opens and answers a bad one with a
    disconnect packet, so a connect is not proof of a login — but there is no
    "accepted" message to wait for either, and subscriptions sent before the
    check are simply dropped with the socket.
    """

    key = "dhan"
    source_name = "python-dhan-feed"
    lock_key = "feed:dhan:lock"
    ready_event = FeedEvent.CONNECTED

    #: The rawPayload carries the five-level book. It is stored through the
    #: API, but no strategy prices against level five, and on the stream every
    #: consumer reads it would be most of every message.
    publish_raw_payload = False

    #: How often to look for a credential while there is none, or while only
    #: refused ones exist. Someone has to press Connect; a minute of slack
    #: either way is nothing, a request every second is noise in two logs.
    TOKEN_REPLACEMENT_POLL_SECONDS = 30

    #: A token whose own expiry is this close is passed over as if it had
    #: expired: it would be dropped moments after the connect, and a minute
    #: covers the clocks on this box and Dhan's not agreeing. The API skips a
    #: configured token by the same margin.
    TOKEN_EXPIRY_MARGIN_SECONDS = 60

    #: How long the API's universe is used before asking again. It follows the
    #: money — strikes move as the index does — so it goes stale in minutes,
    #: not seconds.
    UNIVERSE_CACHE_SECONDS = 300

    #: How soon to ask again after the universe could not be fetched. Sooner
    #: than the cache, so an API back from a restart is picked up quickly;
    #: not every refresh, so an API that times out does not hold up the
    #: watchlist sync every five seconds.
    UNIVERSE_RETRY_SECONDS = 30

    def __init__(self, client_id=None, access_token=None, feed_url=FEED_URL, max_symbols=5000, vendor_names=None,
                 http=None, api_base_url=None, verify_ssl=None, credentials_source=None, now=None,
                 sleep=time.sleep, min_tick_interval_ms=DEFAULT_MIN_TICK_INTERVAL_MS, clock=None,
                 ingest=DEFAULT_INGEST, emit_period_ms=DEFAULT_EMIT_PERIOD_MS):
        # The credential this process was started with, if any. The API's
        # session and .env are asked first (see acquire_credentials); this is
        # the last resort, and the pair actually in use afterwards.
        self._client_id = (client_id or "").strip() or None
        self._access_token = (access_token or "").strip() or None
        self._env_credential = ((self._client_id, self._access_token)
                                if self._client_id and self._access_token else None)
        # Every credential Dhan has refused. Tokens last a day and a refused one
        # never comes back to life; remembering only the latest would swap
        # between two dead ones (yesterday's in .env, a stale one in the API).
        self._rejected: set[tuple[str, str]] = set()

        self._feed_url = (feed_url or FEED_URL).rstrip("/")
        self.max_symbols = max_symbols

        # Given names are configuration: a malformed one fails at startup, rather
        # than quietly sending that contract to the API to be looked up instead.
        self._given: dict[str, DhanInstrument] = {}
        malformed = []
        for canonical, vendor in (vendor_names or {}).items():
            instrument = parse_instrument(vendor)
            if instrument is None:
                malformed.append(canonical)
            else:
                self._given[canonical.strip().upper()] = instrument
        if malformed:
            raise ValueError(f"DHAN_SYMBOLS names {len(malformed)} symbol(s) with a Dhan name that is not "
                             f"SEGMENT:SECURITYID:INSTRUMENT: {', '.join(malformed)}")

        # The platform API: the credential, the universe, and every instrument
        # the index table and DHAN_SYMBOLS do not name. Built on first use, so a
        # feed that never needs it never signs in.
        self._http = http
        self._http_lock = threading.Lock()
        self._api = (api_base_url or API_BASE_URL).rstrip("/")
        self._verify = tls_verify(VERIFY_SSL if verify_ssl is None else verify_ssl)
        self._resolved: dict[str, DhanInstrument] = {}
        self._reported_unresolved: set[str] = set()

        self._credentials_source = credentials_source or _credentials_from_env_file
        # Wall-clock UTC, for reading trade times and token expiries.
        # Injectable so the tests do not depend on what day they run.
        self._now = now or (lambda: datetime.now(timezone.utc))
        self._sleep = sleep
        # Monotonic seconds, for conflation and the universe cache. Injectable
        # so the tests step time instead of sleeping through it.
        self._clock = clock or time.monotonic

        # The universe: the last good list, when to ask again, and whether the
        # asking is currently failing (said once per run of failures).
        self._universe: list[str] = []
        self._universe_next_ask = None
        self._universe_failing = False
        self._universe_lock = threading.Lock()

        # Conflation. `_emit_lock` covers merging packets into an instrument's
        # state, deciding whether it goes out, and handing it on, so the runner
        # is never called from two threads at once and an instrument's ticks
        # leave in the order they were built. In emitter mode the socket thread
        # never takes it: only the emitter's passes, and close(), do. (Inline
        # mode, the rollback, runs a pass per frame on the socket thread.)
        self._min_interval = max(int(min_tick_interval_ms or 0), 0) / 1000.0
        self._emit_lock = threading.Lock()
        self._last_emitted: dict[str, float] = {}           # canonical -> clock time
        self._held: dict[str, tuple[int, int]] = {}          # canonical -> key, updated since then

        # The hand-off from the socket thread. Per instrument, the latest raw
        # packet of each kind (response code) since the last pass: a newer one
        # replaces an older one of the same kind, which the merge would have
        # overwritten anyway. `_pending_lock` is held only to store one packet
        # or to swap the whole buffer out, never across any other work.
        ingest = str(ingest or DEFAULT_INGEST).strip().lower()
        if ingest not in INGEST_MODES:
            raise ValueError(f"ingest must be one of {', '.join(INGEST_MODES)}; it is {ingest!r}")
        self._ingest = ingest
        self._emit_period = min(max(float(emit_period_ms or 0), 10.0), 1000.0) / 1000.0
        self._pending: dict[tuple[int, int], dict[int, bytes]] = {}
        self._pending_lock = threading.Lock()
        self._emitter = None                                 # (thread, stop event)

        # Read-path counters. Written only by the socket thread; read by stats().
        self._frames_in = 0
        self._bytes_in = 0
        self._pings_in = 0
        self._superseded = 0          # packets replaced by a newer one of their kind before a pass
        self._dropped_unknown = 0     # packets for an instrument this socket does not carry
        self._last_frame_at = None    # clock time of the last frame or ping; None before the first
        # Written only under _emit_lock: ticks handed on, and how long each
        # pass took in milliseconds (the last two minutes' worth at 100 ms).
        self._ticks_out = 0
        self._pass_ms = collections.deque(maxlen=1200)

        self._app = None
        self._closing = False
        # Bumped on every connect: a socket being torn down still calls back on
        # its own thread, and its "disconnected" must not land on its replacement.
        self._generation = 0

        self._subscribed: dict[str, DhanInstrument] = {}
        self._canonical_by_key: dict[tuple[int, int], str] = {}
        self._state: dict[tuple[int, int], dict] = {}
        # Whether any stamp has proved the IST reading, how many fresh ones have
        # looked like true UTC while none has, and whether that count has turned
        # the feed to reading every stamp as UTC. See _note_encoding.
        self._ist_seen = False
        self._utc_looking = 0
        self._read_as_utc = False
        # Things worth saying once per connection, not once per packet.
        self._said: set = set()
        self._lock = threading.Lock()

        self._on_ticks = None
        self._on_event = None

    @classmethod
    def from_env(cls):
        # Neither half of the credential is required: the console's daily
        # Connect puts it in the API, which is asked first. When set, these are
        # the fallback for an API that is down or has no session.
        client_id = os.getenv("DHAN_CLIENT_ID", "").strip()
        token = os.getenv("DHAN_ACCESS_TOKEN", "").strip()
        interval = os.getenv("DHAN_MIN_TICK_INTERVAL_MS", "").strip()
        try:
            interval_ms = int(interval) if interval else DEFAULT_MIN_TICK_INTERVAL_MS
            if interval_ms < 0:
                raise ValueError
        except ValueError:
            raise SystemExit(f"DHAN_MIN_TICK_INTERVAL_MS must be a whole number of milliseconds, 0 or more "
                             f"(0 hands on every packet); it is {interval!r}.")
        ingest = os.getenv("DHAN_INGEST", "").strip().lower() or DEFAULT_INGEST
        if ingest not in INGEST_MODES:
            raise SystemExit(f"DHAN_INGEST must be {' or '.join(INGEST_MODES)} (inline is the pre-29-Sep "
                             f"path, kept as the rollback); it is {ingest!r}.")
        period = os.getenv("DHAN_EMIT_PERIOD_MS", "").strip()
        try:
            period_ms = int(period) if period else DEFAULT_EMIT_PERIOD_MS
            if period_ms <= 0:
                raise ValueError
        except ValueError:
            raise SystemExit(f"DHAN_EMIT_PERIOD_MS must be a whole number of milliseconds above 0 (10 to 1000 "
                             f"are used); it is {period!r}.")
        _, names = symbols_for(cls.key)
        try:
            return cls(client_id or None, token or None,
                       feed_url=os.getenv("DHAN_FEED_URL", "").strip() or FEED_URL,
                       vendor_names=names, min_tick_interval_ms=interval_ms,
                       ingest=ingest, emit_period_ms=period_ms)
        except ValueError as ex:
            raise SystemExit(str(ex))

    @property
    def url(self) -> str:
        """The feed's address without the login — the only form that is ever logged."""
        return self._feed_url

    def _session(self):
        """The platform API session, built once, by whichever thread needs it first."""
        with self._http_lock:
            if self._http is None:
                self._http = build_session(base_url=self._api, verify_ssl=self._verify)
            return self._http

    # ------------------------------------------------------------ credentials

    def acquire_credentials(self, not_this=None):
        """
        (client id, access token): the API's Dhan session first — the console's
        daily Connect sign-in puts a fresh token there — then .env as it is now,
        then the environment this process started with.

        A Dhan token lasts a day, and reconnecting with one Dhan has refused
        would be refused again every few seconds. So a refused credential is
        never offered again, from any source. Nor is one past its own expiry
        (or within TOKEN_EXPIRY_MARGIN_SECONDS of it), and that has to be read
        from the token, because Dhan never says so: it accepts the socket from
        a dead token and drops it without a disconnect code, so no refusal is
        ever recorded. On 16 Sep that meant 238 reconnects on an expired token,
        until Dhan answered 429 and blocked the client id. A drop alone is no
        proof of a dead token — on 25-26 Sep a valid one was dropped 9 times
        and recovered each time — its expiry is.

        While nothing usable exists this asks the API and .env every
        TOKEN_REPLACEMENT_POLL_SECONDS, saying so once. The same wait covers a
        first start with no credential anywhere. A credential taken from a
        later source is said with why each earlier one was passed over, so a
        feed on its fallback shows what is wrong with the one it should be on.
        """
        if not_this:
            self._rejected.add(tuple(not_this))
        waiting_said = False
        while True:
            reasons = []
            for credential, where in self._credentials(reasons):
                expired = self._expired(credential[1])
                if expired:
                    reasons.append(f"the token from {where} {expired}")
                    continue
                if credential in self._rejected:
                    reasons.append(f"the one from {where} was already refused")
                    continue
                self._client_id, self._access_token = credential
                # Redacted although it names only sources, reasons and an
                # expiry: some of the text comes from the API, and the token
                # must not reach a log even if the API misbehaves.
                said = f"using the Dhan credential from {where}"
                if reasons:
                    said = f"{'; '.join(reasons)} — {said}"
                print(f"[dhan] {self._redact(said)}.", flush=True)
                return credential
            if not waiting_said:
                print(f"[dhan] no usable Dhan credential ({self._redact('; '.join(reasons)) or 'none found'}) — press Connect "
                      f"on the Dhan connector page, or put DHAN_CLIENT_ID and DHAN_ACCESS_TOKEN in .env. "
                      f"Checking again every {self.TOKEN_REPLACEMENT_POLL_SECONDS}s.", flush=True)
                waiting_said = True
            self._sleep(self.TOKEN_REPLACEMENT_POLL_SECONDS)

    def _expired(self, token):
        """
        "expired 15 Sep 15:20 IST" when a token's own expiry has passed or is
        within TOKEN_EXPIRY_MARGIN_SECONDS; None while it is further off, or
        when the token names none (not a JWT: offered as it always was).
        """
        end = token_expiry(token)
        if end is None:
            return None
        now = self._now()
        if (end - now).total_seconds() > self.TOKEN_EXPIRY_MARGIN_SECONDS:
            return None
        return f"{'expired' if end <= now else 'expires'} {_ist(end)}"

    def _credentials(self, reasons):
        """
        Yields (credential, where it came from), freshest source first, asking
        each only when the one before gave nothing usable. Why a source gave
        nothing goes into `reasons`, for the line said while waiting or with
        the credential a later source gave.
        """
        from_api, detail = self._credentials_from_api()
        if from_api is not None:
            yield from_api, detail
        else:
            reasons.append(detail)

        try:
            from_file = self._credentials_source()
        except Exception as ex:
            from_file = None
            reasons.append(f".env could not be read: {self._redact(ex)}")
        if from_file:
            yield tuple(from_file), ".env"
        else:
            reasons.append(".env has no Dhan credential")

        if self._env_credential is not None:
            yield self._env_credential, "the environment the feed started with"

    def _credentials_from_api(self):
        """
        ((client id, token), where) from GET /api/Dhan/session, or (None, why
        not). Anything short of both halves — the API down, 404 because nobody
        has signed in and no unexpired token is configured, an odd body — is
        None, and .env is asked next. `where` names the API's source and expiry
        (neither is a secret) so the log says which token the feed is running
        on.
        """
        try:
            response = self._session().get(f"{self._api}/api/Dhan/session", verify=self._verify, timeout=15)
            if response.status_code == 404:
                # The API's message says why — nobody signed in today, or the
                # token in its configuration has expired — and that is what
                # someone reading a feed on its fallback needs to see.
                try:
                    message = str((response.json() or {}).get("message") or "").strip()
                except Exception:
                    message = ""
                return None, "the API has no Dhan session (404" + (f": {message[:300]}" if message else "") + ")"
            response.raise_for_status()
            body = response.json()
            client_id = str(body.get("clientId") or "").strip()
            token = str(body.get("accessToken") or "").strip()
            source, expires = body.get("source"), body.get("expiresUtc")
        except Exception as ex:
            return None, f"the API could not be asked for the Dhan session ({self._redact(ex)})"
        if not client_id or not token:
            return None, "the API's Dhan session has no client id or access token"
        where = f"the API ({source or 'unknown source'}" + (f", expires {expires}" if expires else "") + ")"
        return (client_id, token), where

    # --------------------------------------------------------------- universe

    def extra_symbols(self):
        """
        What the API says a Dhan feed should carry beyond the watchlist
        (GET /api/Dhan/universe): the indices, index futures, the strikes
        around the money on the nearest expiries, MCX futures and crude options
        near the money. It follows the market, so it is asked for again every
        UNIVERSE_CACHE_SECONDS. A failed ask answers with the last good list —
        an empty one would unsubscribe all of it mid-session — and is said once
        per run of failures, not on every refresh.
        """
        with self._universe_lock:
            now = self._clock()
            if self._universe_next_ask is not None and now < self._universe_next_ask:
                return list(self._universe)
            try:
                response = self._session().get(f"{self._api}/api/Dhan/universe", verify=self._verify, timeout=10)
                response.raise_for_status()
                body = response.json()
                symbols = body.get("symbols") if isinstance(body, dict) else None
                if not isinstance(symbols, list):
                    raise ValueError("the answer carries no symbols list")
            except Exception as ex:
                self._universe_next_ask = now + self.UNIVERSE_RETRY_SECONDS
                if not self._universe_failing:
                    self._universe_failing = True
                    print(f"[dhan] could not get the Dhan universe from the API ({self._redact(ex)}) — keeping "
                          f"the last {len(self._universe)} symbol(s), asking again every "
                          f"{self.UNIVERSE_RETRY_SECONDS}s.", flush=True)
                return list(self._universe)

            universe = list(dict.fromkeys(s.strip() for s in symbols if isinstance(s, str) and s.strip()))
            self._universe_next_ask = now + self.UNIVERSE_CACHE_SECONDS
            if self._universe_failing or universe != self._universe:
                # Said when it changes, with the API's own warnings (an
                # underlying it had no spot for, say): a strike list that is
                # quietly short is otherwise only noticed when a price is missing.
                counts, warnings = body.get("counts"), body.get("warnings")
                print(f"[dhan] universe: {len(universe)} symbol(s) from the API"
                      + (f" {counts}" if isinstance(counts, dict) and counts else "")
                      + (f"; warnings: {warnings}" if isinstance(warnings, list) and warnings else "")
                      + (" — the API answers again" if self._universe_failing else "") + ".", flush=True)
            self._universe_failing = False
            self._universe = universe
            return list(universe)

    # -------------------------------------------------------------- the socket

    def connect(self, credentials, on_ticks, on_event):
        client_id, token = credentials
        self._on_ticks = on_ticks
        self._on_event = on_event
        self._closing = False
        self._said = set()
        self._generation += 1
        generation = self._generation

        def live(handler):
            def wrapped(*args):
                if generation == self._generation and not self._closing:
                    handler(*args)
            return wrapped

        # A connection starts with nothing carried over from the last one: a
        # packet stored for the old socket is not this socket's news, and its
        # silence clock starts at the first frame this socket brings.
        with self._pending_lock:
            self._pending = {}
        self._last_frame_at = None

        if self._ingest == "emitter":
            on_message = live(lambda _, raw: self._store_frame(raw))
        else:
            on_message = live(lambda _, raw: self._on_message(raw))

        query = urlencode({"version": 2, "token": token, "clientId": client_id, "authType": 2})
        # No client pings: Dhan pings every 10 s and websocket-client answers
        # each with a pong on its own, before on_ping is called — so on_ping
        # only notes that the line is alive.
        self._app = websocket.WebSocketApp(
            f"{self._feed_url}?{query}",
            on_open=live(lambda _: on_event(FeedEvent.CONNECTED, self.url)),
            on_message=on_message,
            on_ping=live(lambda _, data: self._note_ping()),
            on_error=live(lambda _, err: self._on_error(err)),
            on_close=live(lambda _, code, msg: on_event(FeedEvent.DISCONNECTED,
                                                        self._redact(close_detail(code, msg)))),
        )
        self._start_emitter()
        threading.Thread(target=self._app.run_forever, name="dhan-socket", daemon=True).start()

    def close(self):
        self._closing = True
        self._stop_emitter()
        # Every instrument still inside its interval gets its last state handed
        # on, and so does every packet stored since the last pass: those
        # packets arrived, and a price that moved and then went quiet would
        # otherwise be stored a step behind until it next traded — possibly
        # tomorrow. It runs before the subscriptions are forgotten, because a
        # stored packet is named only by the instrument map.
        try:
            self.emit_pass(everything=True)
        except Exception as ex:
            print(f"[dhan] could not hand on the last held ticks while closing: {self._redact(ex)}", flush=True)
        with self._emit_lock:
            # The next connection starts each instrument's interval afresh.
            self._last_emitted.clear()
        with self._lock:
            self._subscribed.clear()
            self._canonical_by_key.clear()
        with self._pending_lock:
            self._pending.clear()
        if self._app is not None:
            try:
                self._app.close()
            except Exception:
                pass

    # ------------------------------------------------------ transport health

    def socket_backlog_bytes(self):
        """
        Bytes the kernel has received on the socket that this process has not
        read yet — the Recv-Q `ss -tn` shows. A reader that keeps up holds it
        near zero; one that falls behind lets it climb until the TCP window
        closes and the sender stops. None when there is no socket, on Windows,
        or when the kernel will not say.
        """
        if fcntl is None:
            return None
        try:
            sock = self._app.sock.sock
            count = array("i", [0])
            fcntl.ioctl(sock.fileno(), termios.FIONREAD, count, True)
            return int(count[0])
        except Exception:
            return None

    def transport_idle_seconds(self):
        """Seconds since this socket's last frame or ping; None before its first."""
        last = self._last_frame_at
        return None if last is None else self._clock() - last

    def stats(self) -> dict:
        """
        The read path's counters since the process started, for the runner's
        stats line: frames and bytes read, pings, packets replaced before a
        pass, packets for unknown instruments, ticks handed on, and how long
        the recent passes took.
        """
        with self._pending_lock:
            pending = len(self._pending)
        passes = sorted(self._pass_ms.copy())
        return {
            "frames": self._frames_in,
            "bytes": self._bytes_in,
            "pings": self._pings_in,
            "superseded": self._superseded,
            "dropped_unknown": self._dropped_unknown,
            "ticks_out": self._ticks_out,
            "pending_keys": pending,
            "pass_ms_p99": round(passes[min(len(passes) - 1, int(len(passes) * 0.99))], 2) if passes else None,
            "pass_ms_max": round(passes[-1], 2) if passes else None,
        }

    # ------------------------------------------------------------ the emitter

    def _start_emitter(self):
        """
        One emitter per connection. In emitter mode it always runs: it is the
        only way a stored packet leaves. Inline, it only hands on held states,
        so none runs when every packet goes straight out.
        """
        self._stop_emitter()
        if self._ingest == "inline" and self._min_interval <= 0:
            return
        stop = threading.Event()
        thread = threading.Thread(target=self._emit_until, args=(stop,), name="dhan-emit", daemon=True)
        self._emitter = (thread, stop)
        thread.start()

    def _stop_emitter(self):
        emitter, self._emitter = self._emitter, None
        if emitter is None:
            return
        thread, stop = emitter
        stop.set()
        if thread is not threading.current_thread():
            # Bounded: a runner stuck on a dead Redis must not hang the close.
            thread.join(timeout=2)

    def _emit_until(self, stop):
        """
        A pass every DHAN_EMIT_PERIOD_MS: the packets stored since the last
        one, and the held instruments whose interval has run out — the ones
        that moved and then went quiet, which no later packet would ever carry
        out. Inline, only the second, at the old flusher's pace (ten times an
        interval, at most every 100 ms).
        """
        if self._ingest == "emitter":
            period = self._emit_period
        else:
            period = min(max(self._min_interval / 10, 0.01), 0.1)
        while not stop.wait(period):
            try:
                self.emit_pass()
            except Exception as ex:
                self._once(("emit-failed",), FeedEvent.ERROR,
                           f"could not hand on ticks: {self._redact(ex)}")

    def emit_pass(self, everything=False, held=True) -> int:
        """
        Decode, merge and hand on everything stored since the last pass, then
        every held instrument that is due (all of them when `everything`).
        Returns how many ticks went out.

        Several packets for one instrument in one pass are merged in the order
        their latest copies arrived and leave as one tick carrying the merged
        state. The conflation rules are the same as ever: the first update
        after a quiet interval goes out at once, later ones are held until the
        interval runs out.
        """
        started = time.perf_counter()
        with self._pending_lock:
            pending, self._pending = self._pending, {}
        with self._emit_lock:
            try:
                ticks = []
                for key, slot in pending.items():
                    canonical = self._canonical_by_key.get(key)
                    if canonical is None:
                        # Unsubscribed since the packet was stored.
                        continue
                    merged = False
                    for code, packet in slot.items():
                        try:
                            merged = self._merge(code, key[0], key[1], packet, 0, len(packet)) or merged
                        except Exception as ex:
                            # One packet that will not read must not take the
                            # rest of the pass with it.
                            self._once(("merge-failed", code), FeedEvent.ERROR,
                                       f"could not read a code-{code} packet: {self._redact(ex)}")
                    if merged:
                        self._conflate(canonical, key, ticks)
                if held:
                    ticks += self._take_held(everything)
                self._ticks_out += len(ticks)
                self._deliver(ticks)
                return len(ticks)
            finally:
                self._pass_ms.append((time.perf_counter() - started) * 1000.0)

    def flush_due(self) -> int:
        """Hand on what is stored and every held instrument whose interval has elapsed. Returns how many."""
        return self.emit_pass()

    def _take_held(self, everything):
        """Ticks for the held instruments that are due (or all of them). Call under _emit_lock."""
        if not self._held:
            return []
        now = self._clock()
        ticks = []
        for canonical, key in list(self._held.items()):
            last = self._last_emitted.get(canonical)
            if not everything and last is not None and now - last < self._min_interval:
                continue
            del self._held[canonical]
            state = self._state.get(key)
            if state and state.get("ltp") is not None:
                self._last_emitted[canonical] = now
                ticks.append(self._tick(canonical, state))
        return ticks

    def _deliver(self, ticks):
        if ticks and self._on_ticks is not None:
            self._on_ticks(ticks)

    def _on_error(self, err):
        # A handshake refused outright (rather than a disconnect packet after the
        # upgrade) is how a server usually says the query-string login is bad.
        status = getattr(err, "status_code", None)
        detail = self._redact(str(err))
        if status == 401:
            self._event(FeedEvent.CREDENTIALS_REJECTED, f"handshake refused with HTTP 401: {detail}")
        else:
            self._event(FeedEvent.ERROR, detail)

    def _redact(self, text):
        """Transport errors can quote the request. The login never reaches a log."""
        text = str(text)
        secrets = {self._access_token, self._client_id}
        for client_id, token in self._rejected:
            secrets.update((client_id, token))
        # Longest first, so a client id inside a token cannot leave the rest of
        # the token behind.
        for secret in sorted((s for s in secrets if s), key=len, reverse=True):
            text = text.replace(secret, "***")
        return text

    # ------------------------------------------------------------ subscribing

    def to_vendor(self, canonical_symbol):
        instrument = self._known(canonical_symbol)
        return instrument.vendor if instrument else None

    def _known(self, canonical):
        upper = (canonical or "").strip().upper()
        return INDEX_INSTRUMENTS.get(upper) or self._given.get(upper) or self._resolved.get(upper)

    def _resolve(self, symbols):
        """
        {canonical: DhanInstrument} for the symbols that have one: the index
        table, then DHAN_SYMBOLS, then the platform's instrument mapping. Only
        the API's answers are cached — a contract's security id never changes —
        and a symbol it could not map is asked again after a reconnect, since
        the instrument master is re-imported daily.
        """
        found, ask = {}, []
        for canonical in symbols:
            instrument = self._known(canonical)
            if instrument is not None:
                found[canonical] = instrument
            else:
                ask.append(canonical)

        unresolved = []
        for start in range(0, len(ask), MAX_SYMBOLS_PER_RESOLVE):
            chunk = ask[start:start + MAX_SYMBOLS_PER_RESOLVE]
            try:
                response = self._session().post(f"{self._api}/api/Dhan/instruments/resolve",
                                           json={"symbols": chunk}, verify=self._verify, timeout=15)
                response.raise_for_status()
                answer = {str(k).strip().upper(): v for k, v in ((response.json() or {}).get("resolved") or {}).items()}
            except Exception as ex:
                # Not the same as unresolved: the symbols may well exist. They are
                # not taken now and are offered again on the next reconnect.
                self._event(FeedEvent.ERROR, f"could not resolve {len(chunk)} symbol(s) to Dhan instruments "
                                             f"through the API: {ex}")
                continue
            for canonical in chunk:
                instrument = parse_instrument(answer.get(canonical.strip().upper()))
                if instrument is None:
                    unresolved.append(canonical)
                else:
                    self._resolved[canonical.strip().upper()] = instrument
                    found[canonical] = instrument

        new = [s for s in unresolved if s.strip().upper() not in self._reported_unresolved]
        if new:
            self._reported_unresolved.update(s.strip().upper() for s in new)
            self._event(FeedEvent.INFO, f"{len(new)} symbol(s) have no Dhan instrument and were not asked for: "
                                        f"{_shown(new)}")
        return found

    def subscribe(self, symbols):
        if not symbols:
            return []
        found = self._resolve(list(dict.fromkeys(symbols)))
        if not found:
            return []

        with self._lock:
            already, wanted, clashes = [], {}, []
            claimed = dict(self._canonical_by_key)
            for canonical, instrument in found.items():
                if self._subscribed.get(canonical) == instrument:
                    already.append(canonical)
                    continue
                holder = claimed.get(instrument.key)
                if holder is not None and holder != canonical:
                    # A packet names an instrument, not a symbol: two names for
                    # one security id could not both be told apart.
                    clashes.append(f"{canonical} (same instrument as {holder})")
                    continue
                claimed[instrument.key] = canonical
                wanted[canonical] = instrument

            if clashes:
                self._event(FeedEvent.INFO, f"{len(clashes)} symbol(s) not asked for: {_shown(clashes)}")

            room = self.max_symbols - len(self._subscribed) if self.max_symbols else len(wanted)
            if len(wanted) > max(room, 0):
                left_out = list(wanted)[max(room, 0):]
                self._event(FeedEvent.INFO, f"only {max(room, 0)} of {len(wanted)} fit under the "
                                            f"{self.max_symbols}-instrument limit; left out: {_shown(left_out)}")
                wanted = dict(list(wanted.items())[:max(room, 0)])

            # Mapped before the request goes out: the first packets can arrive
            # before send() returns.
            for canonical, instrument in wanted.items():
                self._subscribed[canonical] = instrument
                self._canonical_by_key[instrument.key] = canonical

        unsent = set()
        for code, batch in _requests(wanted, subscribe=True):
            if not self._send(_request(code, [instrument for _, instrument in batch])):
                unsent.update(canonical for canonical, _ in batch)
        if unsent:
            with self._lock:
                for canonical in unsent:
                    instrument = self._subscribed.pop(canonical, None)
                    if instrument is not None:
                        self._canonical_by_key.pop(instrument.key, None)

        return [s for s in found if s in already or (s in wanted and s not in unsent)]

    def unsubscribe(self, symbols):
        with self._lock:
            leaving = {s: self._subscribed[s] for s in dict.fromkeys(symbols or []) if s in self._subscribed}
        if not leaving:
            return True
        all_sent = True
        for code, batch in _requests(leaving, subscribe=False):
            if not self._send(_request(code, [instrument for _, instrument in batch])):
                all_sent = False
                continue
            with self._lock:
                for canonical, instrument in batch:
                    self._subscribed.pop(canonical, None)
                    self._canonical_by_key.pop(instrument.key, None)
        return all_sent

    def _send(self, message) -> bool:
        if self._app is None or self._app.sock is None:
            return False
        try:
            self._app.send(json.dumps(message))
            return True
        except Exception as ex:
            self._event(FeedEvent.ERROR, f"could not send request {message.get('RequestCode')}: "
                                         f"{self._redact(ex)}")
            return False

    # --------------------------------------------------------------- messages

    def _on_message(self, raw):
        """
        One frame, handed on at once: stored, then a pass over what is stored.
        The inline path (DHAN_INGEST=inline) and the tests use it; each frame
        behaves exactly as it did when the socket thread did everything. Held
        states are left to the emitter, as they were left to the flusher.
        """
        self._store_frame(raw)
        self.emit_pass(held=False)

    def _store_frame(self, raw):
        """
        The socket thread's whole job in emitter mode, and it must stay this
        small: read the header, look the instrument up, and keep the packet as
        that instrument's latest of its kind. No price is decoded, no lock but
        `_pending_lock` is taken, and nothing is printed, sent or published
        here in normal running — every one of those is a chance for this
        thread to wait while Dhan's bytes pile up in the kernel. The rare
        packets that carry no price (a disconnect, market status, an unknown
        code) are still handled at once, as they always were.
        """
        if isinstance(raw, str):
            self._once(("text",), FeedEvent.INFO, f"unexpected text message: {self._redact(raw[:120])}")
            return
        data = raw if type(raw) is bytes else bytes(raw)
        length = len(data)
        if length < HEADER_SIZE:
            self._once(("short",), FeedEvent.ERROR, f"a {length}-byte frame is shorter than a packet header")
            return
        self._last_frame_at = self._clock()
        self._frames_in += 1
        self._bytes_in += length

        known = self._canonical_by_key
        offset = 0
        while True:
            remaining = length - offset
            code, declared, segment, security_id = _HEADER.unpack_from(data, offset)
            size = PACKET_SIZES.get(code)
            if size is None:
                size = declared if HEADER_SIZE <= declared <= remaining else remaining
            elif remaining < size:
                self._once(("truncated", code), FeedEvent.ERROR,
                           f"a code-{code} packet arrived with {remaining} bytes; it needs {size}")
                break

            if code not in _DECODERS:
                # Disconnect, market status or a code nobody knows: no price,
                # rare, and a disconnect must be heard now, not a pass later.
                self._handle(code, segment, security_id, data, offset, size, [])
            else:
                key = (segment, security_id)
                if key not in known:
                    # A price for something not asked for cannot be stored
                    # under a symbol we trust.
                    self._dropped_unknown += 1
                else:
                    packet = data if offset == 0 and size == length else data[offset:offset + size]
                    with self._pending_lock:
                        slot = self._pending.get(key)
                        if slot is None:
                            self._pending[key] = {code: packet}
                        else:
                            # Popped before it is put back, so the slot stays in
                            # the order each kind's latest packet arrived — the
                            # order the pass merges them in.
                            if slot.pop(code, None) is not None:
                                self._superseded += 1
                            slot[code] = packet

            offset += size
            if offset >= length:
                break
            # Dhan documents one packet per message. Should it ever stack
            # them, the rest is read too — but only when it starts like a
            # packet, so padding or a longer layout is never read as prices.
            if not _looks_like_header(data, offset):
                self._once(("trailing", code), FeedEvent.INFO,
                           f"{length - offset} byte(s) after a code-{code} packet are not another packet; "
                           f"ignored")
                break

    def _note_ping(self):
        """Dhan's ping (every 10 s): the line is alive even when nothing trades."""
        self._last_frame_at = self._clock()
        self._pings_in += 1

    def _handle(self, code, segment, security_id, data, offset, size, ticks):
        if code == DISCONNECT_PACKET:
            (reason,) = _REASON.unpack_from(data, offset + HEADER_SIZE)
            event, meaning = DISCONNECT_REASONS.get(reason, (FeedEvent.ERROR, None))
            self._event(event, f"Dhan disconnected the feed: {reason} {meaning}" if meaning
                        else f"Dhan disconnected the feed with unknown reason code {reason}")
            return
        if code == MARKET_STATUS_PACKET:
            self._once(("market-status",), FeedEvent.INFO, "market status packet received (body not decoded)")
            return
        if code not in _DECODERS:
            self._once(("unknown", code), FeedEvent.ERROR,
                       f"unknown response code {code} ({size} bytes: {data[offset:offset + 16].hex()})")
            return

        key = (segment, security_id)
        canonical = self._canonical_by_key.get(key)
        if canonical is not None and self._merge(code, segment, security_id, data, offset, size):
            self._conflate(canonical, key, ticks)

    def _merge(self, code, segment, security_id, data, offset, size) -> bool:
        """
        One packet into its instrument's state. False when nothing was merged:
        an instrument not asked for, or a packet too short to read. Call under
        _emit_lock.
        """
        key = (segment, security_id)
        canonical = self._canonical_by_key.get(key)
        if canonical is None:
            # A price for something not asked for cannot be stored under a
            # symbol we trust.
            return False

        kind, decode = _DECODERS[code]
        decimals = PRICE_DECIMALS.get(_SEGMENT_BY_NUMBER.get(segment), _DEFAULT_PRICE_DECIMALS)
        fields = decode(data, offset, size, decimals)
        if fields is None:
            self._once(("undecodable", code), FeedEvent.ERROR,
                       f"a code-{code} packet of {size} bytes is too short to read")
            return False

        state = self._state.setdefault(key, {})
        for name in _STATE_FIELDS:
            if fields.get(name) is not None:
                state[name] = fields[name]
        raw = state.setdefault("raw", {})
        raw["type"] = kind
        # Dhan's own name for the contract, stored with every tick: if a symbol
        # mapping is ever found wrong, the rows it wrote can be put back under
        # the right symbol from this, instead of being thrown away.
        raw["dhan"] = f"{_SEGMENT_BY_NUMBER.get(segment, segment)}:{security_id}"
        for name in _RAW_FIELDS:
            if fields.get(name) is not None:
                raw[name] = fields[name]
        if code == FULL_PACKET:
            # The book replaces the book: an emptied side is None, not the last
            # price someone was once bidding.
            bid_qty, _, bid, ask, _, ask_qty = fields["depth"][0]
            state["bid"], state["ask"] = bid, ask
            state["bid_qty"] = bid_qty if bid is not None else None
            state["ask_qty"] = ask_qty if ask is not None else None
            depth = [list(level) for level in fields["depth"]]
            while depth and not any(depth[-1]):
                depth.pop()
            if depth:
                raw["depth"] = depth
            else:
                raw.pop("depth", None)
        return True

    def _conflate(self, canonical, key, ticks):
        """Whether an instrument's merged state goes out now or is held. Call under _emit_lock."""
        state = self._state.get(key) or {}
        if state.get("ltp") is None:
            # OI or a previous close before any price: kept for the first tick.
            return

        if self._min_interval <= 0:
            ticks.append(self._tick(canonical, state))
            return
        # Conflation: the first update after a quiet interval goes out at once,
        # so a move out of calm is not delayed at all; updates inside the
        # interval only mark the instrument, and the emitter sends its state as
        # it stands when the interval runs out — at most one interval (plus a
        # wake-up) late, never lost.
        now = self._clock()
        last = self._last_emitted.get(canonical)
        if last is None or now - last >= self._min_interval:
            self._last_emitted[canonical] = now
            self._held.pop(canonical, None)
            ticks.append(self._tick(canonical, state))
        else:
            self._held[canonical] = key

    def _tick(self, canonical, state):
        """A platform tick from an instrument's merged state, as it stands now."""
        return {
            "symbol": canonical,
            "dataType": "symbolUpdate",
            # An OI or previous-close packet has no time of its own; the tick it
            # produces carries the last trade's.
            "exchangeTimestampUtc": self._stamp(state.get("ltt")),
            "lastTradedPrice": state["ltp"],
            "bidPrice": state.get("bid"),
            "askPrice": state.get("ask"),
            "bidSize": state.get("bid_qty"),
            "askSize": state.get("ask_qty"),
            "open": state.get("open"),
            "high": state.get("high"),
            "low": state.get("low"),
            "prevClose": state.get("prev_close"),
            "volume": state.get("volume"),
            # An index has no OI and sends zero: unknown, not "all positions closed".
            "openInterest": state.get("oi") or None,
            # Serialised now: the state keeps changing after this tick has gone.
            "rawPayload": json.dumps(state.get("raw") or {}, separators=(",", ":")),
        }

    def _stamp(self, ltt):
        if not ltt:
            return None
        now = self._now()
        self._note_encoding(ltt, now)
        if self._undecided_and_fresh_as_utc(ltt, now):
            # Read as IST this would land 5h30m in the past, and nothing has said
            # yet which reading is right: the API files it under its arrival.
            return None
        stamp = ltt_to_utc(ltt, now, ist=not self._read_as_utc)
        if stamp is None:
            self._once("future-stamp", FeedEvent.ERROR,
                       f"Dhan sent a trade time ahead of the clock even when read as IST ({ltt}); "
                       f"such ticks go out with no stamp, and the API files them under their arrival")
        return stamp

    def _note_encoding(self, ltt, now):
        """
        Works out whether Dhan's stamps are IST or true UTC. Read wrongly, every
        stamp lands 5h30m off and outside the session: on 2 Dec 2026 the desk saw
        "no price since the open" and dropped a feed that was delivering.

        One fresh IST stamp (5h30m ahead of the clock) proves IST. One stamp
        cannot prove UTC, since an IST trade exactly 5h30m old looks just like a
        fresh true-UTC one, so the feed turns to UTC only after
        UTC_STAMPS_BEFORE_SWITCH fresh ones with no IST one among them. An IST
        stamp after that turns it back.
        """
        if ltt_encodes_ist(ltt, now):
            if self._read_as_utc:
                self._read_as_utc = False
                self._event(FeedEvent.ERROR,
                            "a Dhan trade time sits 5h30m ahead again, so Dhan sends IST once more; "
                            "reading every stamp as IST")
            self._ist_seen = True
            return
        if self._ist_seen or self._read_as_utc:
            return
        if abs(ltt - now.timestamp()) <= MAX_STAMP_AHEAD_SECONDS:
            self._utc_looking += 1
            if self._utc_looking >= UTC_STAMPS_BEFORE_SWITCH:
                self._read_as_utc = True
                self._once("utc-stamps", FeedEvent.INFO,
                           f"{self._utc_looking} fresh Dhan trade times read as true UTC and none as IST; "
                           f"reading every stamp as UTC from now")

    def _undecided_and_fresh_as_utc(self, ltt, now):
        """A stamp that looks fresh as true UTC while neither reading is proved yet."""
        return (not self._ist_seen and not self._read_as_utc
                and abs(ltt - now.timestamp()) <= MAX_STAMP_AHEAD_SECONDS)

    def _once(self, what, event, detail):
        if what in self._said:
            return
        self._said.add(what)
        self._event(event, detail)

    def _event(self, event, detail=""):
        if self._on_event is not None:
            self._on_event(event, detail)


def _requests(instruments: dict, subscribe: bool):
    """(request code, [(canonical, instrument), ...]) per mode, at most 100 per request."""
    by_code: dict[int, list] = {}
    for canonical, instrument in instruments.items():
        code = MODE_BY_SEGMENT.get(instrument.segment, DEFAULT_MODE)
        by_code.setdefault(code if subscribe else code + 1, []).append((canonical, instrument))
    for code, items in by_code.items():
        for start in range(0, len(items), MAX_INSTRUMENTS_PER_REQUEST):
            yield code, items[start:start + MAX_INSTRUMENTS_PER_REQUEST]


def _request(code, instruments):
    # The segment goes by name and the security id as a string: Dhan's request
    # format, although packets carry both as numbers.
    return {
        "RequestCode": code,
        "InstrumentCount": len(instruments),
        "InstrumentList": [{"ExchangeSegment": i.segment, "SecurityId": str(i.security_id)}
                           for i in instruments],
    }


def _shown(names):
    return ", ".join(names[:8]) + (f" (+{len(names) - 8} more)" if len(names) > 8 else "")
