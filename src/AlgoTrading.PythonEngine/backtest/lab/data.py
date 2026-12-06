"""
backtest/lab/data.py

Where the Strategy Lab's minute bars come from.

A source gives, for an underlying:
  index_days(start, end)  -> [DayBars]: the index's 1-minute o/h/l/c, 375 slots 09:15..15:29, NaN where no bar
  options(day)            -> OptionDay: the nearest weekly expiry's 1-minute o/h/l/c by (CE|PE, strike)
  lot_size, coverage()

DbSource reads the desk's PostgreSQL: index bars from `candles` (Resolution '1'), option bars from
`option_history_bars` (ExpiryFlag WEEK, ExpiryCode 1, Resolution 1m; ATM +-10 strikes, rolling). It keeps one
compressed file per month on disk (LAB_CACHE_DIR, default ~/.cache/openfno/lab), stamped with the month's row
counts and newest bar, so a month is fetched again only when the database has changed for it.

NpzSource reads the research files (NIFTY.npz + NIFTY_open.npz) the Spark studies used, so the engine can be
checked trade for trade against them.

Option prices are never derived from the index: a strike or minute that is not in the data is not in the data.
"""

from __future__ import annotations

import datetime as dt
import json
import os
import tempfile
from collections import defaultdict
from typing import Any, Dict, Iterable, List, Optional, Tuple

import numpy as np

from backtest.lab.series import MINUTES, DayBars

CACHE_VERSION = 1
PRICE_DECIMALS = 2
IST = dt.timezone(dt.timedelta(hours=5, minutes=30))
SESSION_START = dt.time(9, 15)
INDEX_SYMBOLS = {"NIFTY": "NSE:NIFTY50-INDEX", "BANKNIFTY": "NSE:NIFTYBANK-INDEX", "SENSEX": "BSE:SENSEX-INDEX"}
ENGINE_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
EXPIRY_SEED = os.path.join(ENGINE_DIR, "..", "AlgoTrading.Api", "SeedData", "index_option_expiries.json")


def cents(a) -> np.ndarray:
    """Prices as float64 rounded to 0.01. Index and option prices are quoted in 0.05 ticks; the research files hold
    float32, where 129.9 is 129.8999939 and would miss a 129.9 target, so every price is rounded on the way in."""
    return np.round(np.asarray(a, dtype=np.float64), PRICE_DECIMALS)


class LabDataError(RuntimeError):
    """The data a run needs is not there; the message says what is missing."""


class OptionDay:
    """One session's option bars: (side 0 = CE / 1 = PE, strike) -> (375, 4) float o/h/l/c."""

    def __init__(self, series: Dict[Tuple[int, float], np.ndarray]):
        self._s = series

    def get(self, side: int, strike: float) -> Optional[np.ndarray]:
        return self._s.get((int(side), float(strike)))

    def strikes(self, side: int) -> List[float]:
        return sorted(k for s, k in self._s if s == side)

    def __len__(self) -> int:
        return len(self._s)


def load_expiries(underlying: str, path: str = EXPIRY_SEED) -> List[str]:
    try:
        with open(path, "r", encoding="utf-8") as f:
            return sorted(json.load(f).get("underlyings", {}).get(underlying.upper(), []))
    except (OSError, ValueError):
        return []


def nearest_expiry(day: str, expiries: List[str]) -> Optional[str]:
    import bisect
    i = bisect.bisect_left(expiries, day)
    return expiries[i] if i < len(expiries) else None


def minute_slot(ts_utc: dt.datetime) -> Tuple[str, int]:
    """A bar's IST date and its slot (0 = 09:15)."""
    if ts_utc.tzinfo is None:
        ts_utc = ts_utc.replace(tzinfo=dt.timezone.utc)
    t = ts_utc.astimezone(IST)
    return t.strftime("%Y-%m-%d"), (t.hour * 60 + t.minute) - (9 * 60 + 15)


# --- research files -------------------------------------------------------------------------------

class NpzSource:
    """The Spark studies' files: index o/h/l/c, option c/h/l for 21 strikes, option opens beside them."""

    def __init__(self, npz_path: str, opens_path: Optional[str] = None, underlying: str = "NIFTY",
                 lot_size: int = 65, expiries: Optional[List[str]] = None):
        z = np.load(npz_path, allow_pickle=False)
        self.underlying = underlying.upper()
        self.lot_size = lot_size
        self.sessions = [str(s) for s in z["sessions"]]
        self._idx = z["idx"]
        self._strikes = z["strikes"]
        self._prem = z["prem"]                         # (N, 2, 21, 375, 3) close / high / low
        self._opens = None
        if opens_path:
            zo = np.load(opens_path, allow_pickle=False)
            if [str(s) for s in zo["sessions"]] != self.sessions:
                raise LabDataError("the opens file does not match the sessions of the bars file")
            self._opens = zo["opens"]                  # (N, 2, 21, 375)
        self._pos = {d: i for i, d in enumerate(self.sessions)}
        self._expiries = expiries if expiries is not None else load_expiries(self.underlying)

    def index_days(self, start: str, end: str) -> List[DayBars]:
        out = []
        for i, d in enumerate(self.sessions):
            if start <= d <= end:
                out.append(DayBars(d, cents(self._idx[i]), nearest_expiry(d, self._expiries)))
        return out

    def options(self, day: str) -> OptionDay:
        i = self._pos.get(day)
        if i is None:
            return OptionDay({})
        series = {}
        for side in (0, 1):
            for j, k in enumerate(self._strikes[i]):
                p = self._prem[i, side, j]
                if not np.isfinite(p[:, 0]).any():
                    continue
                a = np.full((MINUTES, 4), np.nan)
                a[:, 1], a[:, 2], a[:, 3] = p[:, 1], p[:, 2], p[:, 0]
                if self._opens is not None:
                    a[:, 0] = self._opens[i, side, j]
                series[(side, float(k))] = cents(a)
        return OptionDay(series)

    def coverage(self) -> Dict[str, Any]:
        return {"underlying": self.underlying, "indexFrom": self.sessions[0], "indexTo": self.sessions[-1],
                "optionsFrom": self.sessions[0], "optionsTo": self.sessions[-1], "sessions": len(self.sessions)}


# --- the desk's database --------------------------------------------------------------------------

def _month_bounds(month: str) -> Tuple[dt.datetime, dt.datetime]:
    y, m = int(month[:4]), int(month[5:7])
    lo = dt.datetime(y, m, 1, tzinfo=IST)
    hi = dt.datetime(y + (m == 12), m % 12 + 1, 1, tzinfo=IST)
    return lo.astimezone(dt.timezone.utc), hi.astimezone(dt.timezone.utc)


def _months(start: str, end: str) -> List[str]:
    y, m = int(start[:4]), int(start[5:7])
    out = []
    while f"{y:04d}-{m:02d}" <= end[:7]:
        out.append(f"{y:04d}-{m:02d}")
        y, m = (y + 1, 1) if m == 12 else (y, m + 1)
    return out


def default_cache_dir() -> str:
    return os.environ.get("LAB_CACHE_DIR") or os.path.join(os.path.expanduser("~"), ".cache", "openfno", "lab")


class DbSource:
    """Minute bars from the desk's PostgreSQL, cached per month."""

    def __init__(self, underlying: str, conn=None, cache_dir: Optional[str] = None, log=None):
        self.underlying = underlying.upper()
        if self.underlying not in INDEX_SYMBOLS:
            raise LabDataError(f"no index known for {underlying}")
        self.symbol = INDEX_SYMBOLS[self.underlying]
        if conn is None:
            from research.data import connect
            conn = connect()
        self.conn = conn
        self.cache_dir = os.path.join(cache_dir or default_cache_dir(), self.underlying)
        self.log = log or (lambda _m: None)
        self._months: Dict[str, Dict[str, Any]] = {}     # month -> days, idx, expiry (index only)
        self._opt_month: Optional[Tuple[str, Dict[str, Any]]] = None   # the one month of option bars in memory
        self._stamps: Optional[Dict[str, Tuple]] = None
        self._expiries = load_expiries(self.underlying)
        try:
            from research.data import lot_size as _lot
            self.lot_size = int(_lot(conn, self.underlying))
        except Exception:
            from backtest.lab.spec import lot_size as _fallback
            self.lot_size = _fallback(self.underlying)

    # stamps: one cheap grouped query per table for the whole range, so an unchanged month is read from disk

    def _load_stamps(self, start: str, end: str) -> Dict[str, Tuple]:
        lo, _ = _month_bounds(start[:7])
        _, hi = _month_bounds(end[:7])
        stamps: Dict[str, List] = defaultdict(lambda: [0, None, 0, None])
        with self.conn.cursor() as cur:
            cur.execute(
                "SELECT to_char(\"TimeStampUtc\" AT TIME ZONE 'Asia/Kolkata', 'YYYY-MM'), count(*), max(\"TimeStampUtc\") "
                "FROM candles WHERE \"Symbol\" = %s AND \"Resolution\" = '1' AND \"TimeStampUtc\" >= %s "
                "AND \"TimeStampUtc\" < %s GROUP BY 1", (self.symbol, lo, hi))
            for month, n, last in cur.fetchall():
                stamps[month][0], stamps[month][1] = int(n), last.isoformat() if last else None
            cur.execute(
                "SELECT to_char(\"BarStartUtc\" AT TIME ZONE 'Asia/Kolkata', 'YYYY-MM'), count(*), max(\"BarStartUtc\") "
                "FROM option_history_bars WHERE \"Underlying\" = %s AND \"ExpiryFlag\" = 'WEEK' AND \"ExpiryCode\" = 1 "
                "AND \"Resolution\" = '1m' AND \"BarStartUtc\" >= %s AND \"BarStartUtc\" < %s GROUP BY 1",
                (self.underlying, lo, hi))
            for month, n, last in cur.fetchall():
                stamps[month][2], stamps[month][3] = int(n), last.isoformat() if last else None
        self.conn.rollback()
        return {k: tuple(v) for k, v in stamps.items()}

    def prepare(self, start: str, end: str, progress=None) -> None:
        """Fetch (or read from disk) every month in [start, end]; progress(done, total, month)."""
        months = _months(start, end)
        self._stamps = self._load_stamps(start, end)
        for i, month in enumerate(months):
            if month not in self._months:
                self._months[month] = self._index_only(self._month(month))
            if progress:
                progress(i + 1, len(months), month)

    def _cache_path(self, month: str) -> str:
        return os.path.join(self.cache_dir, f"{month}.npz")

    def _month(self, month: str) -> Dict[str, Any]:
        stamp = (self._stamps or {}).get(month, (0, None, 0, None))
        stamp_text = json.dumps([CACHE_VERSION, *stamp])
        path = self._cache_path(month)
        if os.path.exists(path):
            try:
                z = np.load(path, allow_pickle=False)
                if str(z["stamp"]) == stamp_text:
                    return {"days": [str(d) for d in z["days"]], "idx": z["idx"], "expiry": [str(e) for e in z["expiry"]],
                            "keys": z["keys"], "opt": z["opt"]}
            except Exception:
                pass
        data = self._fetch_month(month)
        os.makedirs(self.cache_dir, exist_ok=True)
        fd, tmp = tempfile.mkstemp(dir=self.cache_dir, suffix=".npz.part")
        os.close(fd)
        try:
            with open(tmp, "wb") as f:
                np.savez_compressed(f, stamp=np.array(stamp_text), days=np.array(data["days"]), idx=data["idx"],
                                    expiry=np.array(data["expiry"]), keys=data["keys"], opt=data["opt"])
            os.replace(tmp, path)
        finally:
            if os.path.exists(tmp):
                os.unlink(tmp)
        return data

    def _fetch_month(self, month: str) -> Dict[str, Any]:
        lo, hi = _month_bounds(month)
        self.log(f"[DATA] {self.underlying} {month}: reading minute bars from the database")
        idx: Dict[str, np.ndarray] = {}
        with self.conn.cursor() as cur:
            cur.execute(
                'SELECT "TimeStampUtc", "Open", "High", "Low", "Close" FROM candles WHERE "Symbol" = %s '
                'AND "Resolution" = \'1\' AND "TimeStampUtc" >= %s AND "TimeStampUtc" < %s', (self.symbol, lo, hi))
            for ts, o, h, l, c in cur.fetchall():
                day, slot = minute_slot(ts)
                if 0 <= slot < MINUTES:
                    a = idx.get(day)
                    if a is None:
                        a = idx[day] = np.full((MINUTES, 4), np.nan)
                    a[slot] = (float(o), float(h), float(l), float(c))
            cur.execute(
                'SELECT "BarStartUtc", "OptionType", "Strike", "Open", "High", "Low", "Close", "ExpiryDate" '
                'FROM option_history_bars WHERE "Underlying" = %s AND "ExpiryFlag" = \'WEEK\' AND "ExpiryCode" = 1 '
                'AND "Resolution" = \'1m\' AND "BarStartUtc" >= %s AND "BarStartUtc" < %s',
                (self.underlying, lo, hi))
            rows = cur.fetchall()
        self.conn.rollback()
        series: Dict[Tuple[str, int, float], np.ndarray] = {}
        expiry_of: Dict[str, str] = {}
        for ts, otype, strike, o, h, l, c, exp in rows:
            day, slot = minute_slot(ts)
            if not 0 <= slot < MINUTES:
                continue
            key = (day, 0 if str(otype).upper() == "CE" else 1, float(strike))
            a = series.get(key)
            if a is None:
                a = series[key] = np.full((MINUTES, 4), np.nan, dtype=np.float32)
            a[slot] = (float(o), float(h), float(l), float(c))
            if exp is not None and day not in expiry_of:
                expiry_of[day] = exp.isoformat() if hasattr(exp, "isoformat") else str(exp)[:10]
        days = sorted(idx)
        pos = {d: i for i, d in enumerate(days)}
        keys = sorted(k for k in series if k[0] in pos)
        key_arr = np.array([(pos[d], s, k) for d, s, k in keys], dtype=np.float64).reshape(-1, 3)
        opt = np.stack([series[k] for k in keys]) if keys else np.zeros((0, MINUTES, 4), dtype=np.float32)
        return {"days": days, "idx": np.stack([idx[d] for d in days]) if days else np.zeros((0, MINUTES, 4)),
                "expiry": [expiry_of.get(d) or nearest_expiry(d, self._expiries) or "" for d in days],
                "keys": key_arr, "opt": opt}

    def index_days(self, start: str, end: str) -> List[DayBars]:
        out = []
        for month in _months(start, end):
            if month not in self._months:
                if self._stamps is None:
                    self._stamps = self._load_stamps(start, end)
                self._months[month] = self._index_only(self._month(month))
            m = self._months[month]
            for i, d in enumerate(m["days"]):
                if start <= d <= end:
                    out.append(DayBars(d, cents(m["idx"][i]), m["expiry"][i] or None))
        return out

    @staticmethod
    def _index_only(m: Dict[str, Any]) -> Dict[str, Any]:
        return {"days": m["days"], "idx": m["idx"], "expiry": m["expiry"]}

    def options(self, day: str) -> OptionDay:
        month = day[:7]
        if month not in self._months:
            return OptionDay({})
        if self._opt_month is None or self._opt_month[0] != month:
            self._opt_month = (month, self._month(month))      # from disk: the file prepare() wrote
        m = self._opt_month[1]
        try:
            i = m["days"].index(day)
        except ValueError:
            return OptionDay({})
        keys = m["keys"]
        rows = np.flatnonzero(keys[:, 0] == i) if len(keys) else []
        return OptionDay({(int(keys[r, 1]), float(keys[r, 2])): cents(m["opt"][r]) for r in rows})

    def day_bars(self, day: str, side: int, strike: float) -> Tuple[np.ndarray, Optional[np.ndarray]]:
        """One session's index minutes and one option's minutes, read directly (for a trade's chart)."""
        d = dt.date.fromisoformat(day)
        lo = dt.datetime(d.year, d.month, d.day, tzinfo=IST).astimezone(dt.timezone.utc)
        hi = lo + dt.timedelta(days=1)
        idx = np.full((MINUTES, 4), np.nan)
        opt = np.full((MINUTES, 4), np.nan)
        found = False
        with self.conn.cursor() as cur:
            cur.execute('SELECT "TimeStampUtc", "Open", "High", "Low", "Close" FROM candles WHERE "Symbol" = %s '
                        'AND "Resolution" = \'1\' AND "TimeStampUtc" >= %s AND "TimeStampUtc" < %s', (self.symbol, lo, hi))
            for ts, o, h, l, c in cur.fetchall():
                _, slot = minute_slot(ts)
                if 0 <= slot < MINUTES:
                    idx[slot] = (float(o), float(h), float(l), float(c))
            cur.execute('SELECT "BarStartUtc", "Open", "High", "Low", "Close" FROM option_history_bars '
                        'WHERE "Underlying" = %s AND "ExpiryFlag" = \'WEEK\' AND "ExpiryCode" = 1 AND "Resolution" = \'1m\' '
                        'AND "OptionType" = %s AND "Strike" = %s AND "BarStartUtc" >= %s AND "BarStartUtc" < %s',
                        (self.underlying, "CE" if side == 0 else "PE", strike, lo, hi))
            for ts, o, h, l, c in cur.fetchall():
                _, slot = minute_slot(ts)
                if 0 <= slot < MINUTES:
                    opt[slot] = (float(o), float(h), float(l), float(c))
                    found = True
        self.conn.rollback()
        return cents(idx), (cents(opt) if found else None)

    def coverage(self) -> Dict[str, Any]:
        with self.conn.cursor() as cur:
            cur.execute('SELECT min("TimeStampUtc"), max("TimeStampUtc") FROM candles WHERE "Symbol" = %s '
                        'AND "Resolution" = \'1\'', (self.symbol,))
            ilo, ihi = cur.fetchone()
            cur.execute('SELECT min("BarStartUtc"), max("BarStartUtc") FROM option_history_bars WHERE "Underlying" = %s '
                        'AND "ExpiryFlag" = \'WEEK\' AND "ExpiryCode" = 1 AND "Resolution" = \'1m\'', (self.underlying,))
            olo, ohi = cur.fetchone()
        self.conn.rollback()
        f = lambda t: t.astimezone(IST).strftime("%Y-%m-%d") if t else None  # noqa: E731
        return {"underlying": self.underlying, "indexFrom": f(ilo), "indexTo": f(ihi), "optionsFrom": f(olo),
                "optionsTo": f(ohi)}


def warmup_start(start: str, days: int = 60) -> str:
    return (dt.date.fromisoformat(start) - dt.timedelta(days=days)).isoformat()
