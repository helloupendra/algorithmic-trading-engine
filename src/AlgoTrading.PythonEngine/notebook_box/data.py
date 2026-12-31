"""
What a notebook cell may read, and nothing else: an index, a monthly future, or one option strike on one day.

Each is a fixed query on a read-only connection. A cell sends names, dates and a strike, which are checked here and
passed as parameters; it never sends SQL. The answers are the one-minute candles the desk stored at the time:

  - only minutes that have closed;
  - a future is the nearest monthly contract of each day, chosen by the expiry the exchange had published, never one
    picked afterwards, and its prices are the ones it traded at (no joining or back-adjusting);
  - an option is the nearest expiry of that day.
"""

from __future__ import annotations

import datetime as dt
import io
import re
from typing import Any, Dict, List, Optional, Tuple

import numpy as np

from core.option_symbol import load_reference, monthly_expiry

INDICES = {"NIFTY": "NSE:NIFTY50-INDEX", "BANKNIFTY": "NSE:NIFTYBANK-INDEX", "SENSEX": "BSE:SENSEX-INDEX"}
OPEN, CLOSE = 9 * 60 + 15, 15 * 60 + 30
MAX_DAYS = {"index": 366 * 6 + 1, "futures": 366 * 2, "option": 1}
STATEMENT_TIMEOUT_MS = 25_000
MONTHS = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"]


class CannotGive(Exception):
    """The data asked for is not there; the message says what is."""


def nice(day: dt.date) -> str:
    return f"{day.day} {day:%b %Y}"


def _utc(day: dt.date) -> dt.datetime:
    """The start of an IST day."""
    return dt.datetime(day.year, day.month, day.day, tzinfo=dt.timezone.utc) - dt.timedelta(minutes=330)


def _minutes(day: dt.date) -> int:
    return (day - dt.date(1970, 1, 1)).days * 1440


class Desk:
    """The desk's stored candles, read only."""

    def __init__(self, conn, now: Optional[dt.datetime] = None, reference=None):
        self._conn = conn
        self._now = now or dt.datetime.now(dt.timezone.utc)
        self._reference = reference or load_reference()
        self._calendar = None
        with conn.cursor() as cur:
            cur.execute("SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY")
            cur.execute(f"SET statement_timeout = {STATEMENT_TIMEOUT_MS}")
        conn.commit()

    # --- the three questions ---------------------------------------------------------------------------------

    def answer(self, kind: str, args: Dict[str, Any]) -> Dict[str, Any]:
        if kind not in MAX_DAYS:
            raise CannotGive(f"A notebook cannot read {kind!r}.")
        name = str(args.get("underlying", ""))
        if name not in INDICES:
            raise CannotGive(f"Candles are kept for {', '.join(INDICES)}, not {name or 'nothing'}.")
        try:
            start, end = dt.date.fromisoformat(str(args["start"])), dt.date.fromisoformat(str(args["end"]))
        except (KeyError, ValueError):
            raise CannotGive("Write the dates as \"2026-12-01\".") from None
        if (end - start).days >= MAX_DAYS[kind]:
            raise CannotGive(f"One line can read {MAX_DAYS[kind] // 366} years of {kind}: ask for fewer days.")
        try:
            return getattr(self, f"_{kind}")(name, start, end, args)
        finally:
            self._conn.rollback()

    def _index(self, name: str, start: dt.date, end: dt.date, _args) -> Dict[str, Any]:
        symbol = INDICES[name]
        ts, columns = self._candles(symbol, start, end, volume=False)
        if not len(ts):
            raise CannotGive(self._where(f"{name} index", [symbol], start, end))
        return self._pack(ts, columns, self._expected(name, start, end, self_ts=ts), f"The {name} index.")

    def _futures(self, name: str, start: dt.date, end: dt.date, _args) -> Dict[str, Any]:
        contracts = self._contracts(name)
        parts: List[Tuple[np.ndarray, Dict[str, np.ndarray], int]] = []
        used: List[str] = []
        first = start
        for symbol, expiry in contracts:
            if first > end:
                break
            if expiry < first:
                continue
            ts, columns = self._candles(symbol, first, min(expiry, end), volume=True)
            if len(ts):
                parts.append((ts, columns, len(used)))
                used.append(f"{nice(expiry)}")
            first = expiry + dt.timedelta(days=1)
        if not parts:
            raise CannotGive(self._where(f"{name} futures", [s for s, _ in contracts], start, end))
        ts = np.concatenate([p[0] for p in parts])
        columns = {c: np.concatenate([p[1][c] for p in parts]) for c in parts[0][1]}
        out = self._pack(ts, columns, self._expected(name, start, end),
                         f"The {used[0]} contract, as it traded." if len(used) == 1 else
                         f"{len(used)} monthly contracts, {used[0]} to {used[-1]}, each until its expiry, as they traded.")
        out["contracts"] = used
        out["arrays"].append(("contract", np.concatenate([np.full(len(p[0]), p[2], dtype=np.int64) for p in parts])))
        return out

    def _option(self, name: str, day: dt.date, _end: dt.date, args: Dict[str, Any]) -> Dict[str, Any]:
        strike, kind = float(args.get("strike", 0)), str(args.get("kind", ""))
        if kind not in ("CE", "PE") or not 0 < strike < 1_000_000:
            raise CannotGive("Name the option by its strike and CE or PE.")
        lo, hi = _utc(day), self._until(day)
        where = ('"Underlying" = %s AND "ExpiryFlag" = \'WEEK\' AND "ExpiryCode" = 1 AND "Resolution" = \'1m\' '
                 'AND "BarStartUtc" >= %s AND "BarStartUtc" < %s AND "OptionType" = %s')
        rows = self._copy(
            f'SELECT (extract(epoch from "BarStartUtc")/60)::bigint, "Open", "High", "Low", "Close", '
            f'coalesce("Volume", 0), "OpenInterest", nullif("ImpliedVolatility", 0), "SpotPrice" '
            f'FROM option_history_bars WHERE {where} AND "Strike" = %s ORDER BY 1', (name, lo, hi, kind, strike), 9)
        rows = self._in_session(rows)
        if not len(rows):
            with self._conn.cursor() as cur:
                cur.execute(f'SELECT min("Strike"), max("Strike"), count(DISTINCT "Strike") FROM option_history_bars WHERE {where}',
                            (name, lo, hi, kind))
                low, high, n = cur.fetchone()
            if n:
                raise CannotGive(f"{name} {strike:g} {kind} was not recorded on {nice(day)}. {n} strikes were, from {low:g} to {high:g}: "
                                 "the ten on each side of the price as it moved.")
            raise CannotGive(self._option_days(name, day))
        columns = dict(zip(("open", "high", "low", "close", "volume", "oi", "iv", "spot"), rows[:, 1:].T))
        expiry = self._nearest_expiry(name, day)
        return self._pack(rows[:, 0].astype(np.int64), columns, self._expected(name, day, day),
                          f"Expiry {nice(expiry)}." if expiry else "The nearest expiry of that day.")

    # --- reading ------------------------------------------------------------------------------------------------

    def _until(self, end: dt.date) -> dt.datetime:
        """The end of an IST day, or now: a minute still forming is never given."""
        closed = self._now.replace(second=0, microsecond=0)
        return min(_utc(end + dt.timedelta(days=1)), closed)

    def _copy(self, sql: str, params: Tuple, width: int) -> np.ndarray:
        """A query's rows as floats, streamed as text: a list of tuples of a year's minutes would take ten times the memory."""
        with self._conn.cursor() as cur:
            text = io.StringIO()
            cur.copy_expert(f"COPY ({cur.mogrify(sql, params).decode()}) TO STDOUT WITH (FORMAT csv, NULL 'nan')", text)
        text.seek(0)
        if not text.getvalue():
            return np.zeros((0, width))
        return np.loadtxt(text, delimiter=",", ndmin=2)

    @staticmethod
    def _in_session(rows: np.ndarray) -> np.ndarray:
        at = (rows[:, 0] + 330) % 1440
        return rows[(at >= OPEN) & (at < CLOSE)]

    def _candles(self, symbol: str, start: dt.date, end: dt.date, volume: bool) -> Tuple[np.ndarray, Dict[str, np.ndarray]]:
        rows = self._in_session(self._copy(
            'SELECT (extract(epoch from "TimeStampUtc")/60)::bigint, "Open", "High", "Low", "Close", coalesce("Volume", 0) '
            'FROM candles WHERE "Symbol" = %s AND "Resolution" = \'1\' AND "TimeStampUtc" >= %s AND "TimeStampUtc" < %s ORDER BY 1',
            (symbol, _utc(start), self._until(end)), 6))
        columns = dict(zip(("open", "high", "low", "close", "volume"), rows[:, 1:].T))
        if not volume:
            del columns["volume"]
        return rows[:, 0].astype(np.int64), columns

    def _contracts(self, name: str) -> List[Tuple[str, dt.date]]:
        """The monthly futures the desk holds, with the day each expires, soonest first."""
        exchange = INDICES[name].split(":")[0]
        with self._conn.cursor() as cur:
            cur.execute('SELECT "Symbol" FROM candle_coverage WHERE "Resolution" = \'1\' AND "Symbol" LIKE %s',
                        (f"{exchange}:{name}%FUT",))
            symbols = [r[0] for r in cur.fetchall()]
        out = []
        for symbol in symbols:
            found = re.fullmatch(rf"{exchange}:{name}(\d\d)([A-Z]{{3}})FUT", symbol)
            if found and found.group(2) in MONTHS:
                out.append((symbol, monthly_expiry(exchange, name, 2000 + int(found.group(1)), MONTHS.index(found.group(2)) + 1, self._reference)))
        return sorted(out, key=lambda c: c[1])

    def _nearest_expiry(self, name: str, day: dt.date) -> Optional[dt.date]:
        """The first option expiry on or after a day: the exchange's own record, then its weekday rule."""
        from analysis.data import BY_NAME, load_expiry_calendar
        if self._calendar is None:
            self._calendar = load_expiry_calendar(None, self._reference.holidays)
        ahead = (day + dt.timedelta(days=n) for n in range(40))
        return next((d for d in ahead if self._calendar.is_expiry(BY_NAME[name], d)), None)

    # --- what should have been there -----------------------------------------------------------------------------

    def _expected(self, name: str, start: dt.date, end: dt.date, self_ts: Optional[np.ndarray] = None) -> np.ndarray:
        """
        Every minute the exchange was open in the range, so that a gap is counted and never passed over. A weekday that
        is not a holiday has 09:15 to 15:30; a session on any other day (a Sunday Budget, Muhurat) has the minutes
        the index itself traded.
        """
        ts = self_ts if self_ts is not None else self._candles(INDICES[name], start, end, volume=False)[0]
        closed = self._reference.holidays.get(INDICES[name].split(":")[0], frozenset())
        until = int(self._until(end).timestamp() // 60)
        parts, full = [], np.arange(OPEN, CLOSE, dtype=np.int64) - 330
        ordinary, day = set(), start
        while day <= end:
            if day.weekday() < 5 and day not in closed:
                ordinary.add(_minutes(day))
                parts.append(_minutes(day) + full)
            day += dt.timedelta(days=1)
        days = (ts + 330) // 1440 * 1440
        parts.append(ts[~np.isin(days, np.fromiter(ordinary, dtype=np.int64, count=len(ordinary)))])
        out = np.unique(np.concatenate(parts))
        return out[out < until]

    # --- saying what there is ------------------------------------------------------------------------------------

    def _where(self, what: str, symbols: List[str], start: dt.date, end: dt.date) -> str:
        with self._conn.cursor() as cur:
            cur.execute('SELECT min("FirstUtc"), max("LastUtc"), sum("BarCount") FROM candle_coverage '
                        'WHERE "Resolution" = \'1\' AND "Symbol" = ANY(%s)', (symbols,))
            first, last, count = cur.fetchone()
        asked = nice(start) if start == end else f"{nice(start)} to {nice(end)}"
        if not count:
            return f"No {what} candles are stored yet."
        return (f"No {what} candles from {asked}. Stored: {nice(first.date())} to {nice(last.date())}, {int(count):,} one-minute candles. "
                "Today's are added at night.")

    def _option_days(self, name: str, day: dt.date) -> str:
        with self._conn.cursor() as cur:
            cur.execute('SELECT min("BarStartUtc"), max("BarStartUtc") FROM option_history_bars WHERE "Underlying" = %s '
                        'AND "ExpiryFlag" = \'WEEK\' AND "ExpiryCode" = 1 AND "StrikeOffset" = 0 AND "OptionType" = \'CE\' AND "Resolution" = \'1m\'', (name,))
            first, last = cur.fetchone()
        if first is None:
            return f"No {name} option candles are stored yet."
        return f"No {name} options on {nice(day)}. Stored: {nice(first.date())} to {nice(last.date())}, on the days the exchange was open."

    @staticmethod
    def _pack(ts: np.ndarray, columns: Dict[str, np.ndarray], expected: np.ndarray, note: str) -> Dict[str, Any]:
        return {"note": note, "arrays": [("ts", ts), ("expected", expected), *((k, v.astype(np.float64)) for k, v in columns.items())]}
