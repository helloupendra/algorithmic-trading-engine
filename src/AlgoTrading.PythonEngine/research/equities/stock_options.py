"""
research/equities/stock_options.py

Dhan option history for stocks (data set D3: the options of the day's movers).

Facts this relies on, checked against the live API on 2026-09-16:
  * POST https://api.dhan.co/v2/charts/rollingoption with exchangeSegment
    "NSE_FNO", instrument "OPTSTK", securityId = the stock's NSE_EQ security id,
    expiryFlag "MONTH", expiryCode 1 (the nearest monthly expiry; stock options
    have no weekly), strike "ATM", "ATM+3", "ATM-3" ... answers per-bar arrays
    open/high/low/close/iv/volume/oi/strike/spot for CALL or PUT. RELIANCE puts,
    March 2025, ATM-3 and ATM+3: 1,425 five-minute bars each.
  * The series rolls: `strike` is the contract that was ATM+offset at each bar,
    so a held contract is followed by its strike across offsets.

Checked again on 2026-12-07, when Dhan had narrowed the endpoint:
  * One request covers at most two calendar days, and toDate is inclusive:
    RELIANCE 3 Nov to 4 Nov 2025 answered 750 one-minute bars, both days, while
    3 to 5 Nov, 7 to 10 Nov (over a weekend) and a whole month were refused with
    DH-905. A request is therefore a day and the next when both are weekdays
    (Mon+Tue, Wed+Thu), else one day: three requests a week instead of one a month.
  * ATM-3..ATM+3 answer for stocks; ATM+4 and beyond answer empty arrays.
  * Five years back from today, no further.

Files: `<root>/raw/<SYMBOL>/<YYYY-MM>/<CE|PE>_<offset>_<DD>.csv.gz`, DD the
window's first day, every request in `<root>/manifest.jsonl`; a re-run fetches
only windows that are not finished. Files of the month-per-request layout
(`<CE|PE>_<offset>.csv.gz`) are left as they are and not counted as finished.
Credentials come from the environment and are never logged.
"""

from __future__ import annotations

import csv
import gzip
import json
import os
import time
from dataclasses import asdict, dataclass
from datetime import date, datetime, timedelta, timezone
from typing import Callable, Dict, Iterable, List, Optional, Sequence, Tuple

from research.equities import intraday
from research.equities.intraday import AuthError, IST, Pacer, Poster

URL = "https://api.dhan.co/v2/charts/rollingoption"
DEFAULT_ROOT = os.path.join(os.path.expanduser(os.getenv("OPENFNO_DATA_DIR", "~/OpenFNO-data")), "equities",
                            "options-5m")
COLUMNS = ("bar_start_ist", "open", "high", "low", "close", "iv", "volume", "oi", "strike", "spot")
REQUIRED = ["open", "high", "low", "close", "iv", "volume", "strike", "oi", "spot"]
OFFSETS = tuple(range(-3, 4))
TYPES = ("CE", "PE")


#: Calendar days one request may cover (toDate inclusive), as Dhan answered on 2026-12-07.
WINDOW_DAYS = 2


@dataclass(frozen=True)
class Series:
    symbol: str
    security_id: str
    start: date         # the window's first day
    end: date           # its last day: start, or the day after
    option_type: str    # CE | PE
    offset: int

    @property
    def month(self) -> str:
        return f"{self.start:%Y-%m}"

    @property
    def key(self) -> Tuple[str, str, str, int]:
        return (self.symbol, self.start.isoformat(), self.option_type, self.offset)


def month_bounds(month: str) -> Tuple[date, date]:
    first = date.fromisoformat(month + "-01")
    nxt = date(first.year + (first.month == 12), first.month % 12 + 1, 1)
    return first, nxt - timedelta(days=1)


def windows(month: str, is_trading_day: Optional[Callable[[date], bool]] = None) -> List[Tuple[date, date]]:
    """The month's trading days (weekdays unless told otherwise) as requests: a day and the next
    when both trade, else the day alone."""
    lo, hi = month_bounds(month)
    trading = is_trading_day or (lambda d: d.weekday() < 5)
    days = [lo + timedelta(days=n) for n in range((hi - lo).days + 1)]
    days = [d for d in days if trading(d)]
    out, i = [], 0
    while i < len(days):
        if i + 1 < len(days) and days[i + 1] == days[i] + timedelta(days=1):
            out.append((days[i], days[i + 1]))
            i += 2
        else:
            out.append((days[i], days[i]))
            i += 1
    return out


def strike_argument(offset: int) -> str:
    return "ATM" if offset == 0 else (f"ATM+{offset}" if offset > 0 else f"ATM{offset}")


def request_body(series: Series, interval: str = "5") -> Dict[str, object]:
    if not (0 <= (series.end - series.start).days < WINDOW_DAYS):
        raise ValueError(f"Dhan answers at most {WINDOW_DAYS} calendar days a request: {series.start}..{series.end}")
    return {"exchangeSegment": "NSE_FNO", "interval": interval, "securityId": int(series.security_id),
            "instrument": "OPTSTK", "expiryFlag": "MONTH", "expiryCode": 1, "strike": strike_argument(series.offset),
            "drvOptionType": "CALL" if series.option_type == "CE" else "PUT", "requiredData": REQUIRED,
            "fromDate": series.start.isoformat(), "toDate": series.end.isoformat()}


def parse(payload: dict, series: Series) -> List[Dict[str, object]]:
    """The CE or PE block -> in-session rows (09:15-15:29 IST) inside the series' window."""
    data = (payload or {}).get("data") or {}
    side = data.get("ce" if series.option_type == "CE" else "pe") or {}
    stamps = side.get("timestamp") or []
    lo, hi = series.start, series.end
    rows = []
    for i, stamp in enumerate(stamps):
        start = datetime.fromtimestamp(float(stamp), tz=timezone.utc).astimezone(IST)
        minute = start.hour * 60 + start.minute
        if not (lo <= start.date() <= hi) or not (555 <= minute <= 929):
            continue
        row = {"bar_start_ist": start.strftime("%Y-%m-%d %H:%M")}
        for col in COLUMNS[1:]:
            values = side.get(col) or []
            row[col] = values[i] if i < len(values) else None
        rows.append(row)
    return rows


def dhan_poster(timeout: float = 60.0) -> Poster:
    """A poster bound to the rolling option endpoint (intraday.dhan_poster's default is the stock bars one)."""
    return intraday.dhan_poster(timeout=timeout, url=URL)


def series_path(root: str, series: Series) -> str:
    return os.path.join(root, "raw", series.symbol, series.month,
                        f"{series.option_type}_{series.offset:+d}_{series.start:%d}.csv.gz")


@dataclass
class Attempt:
    symbol: str
    security_id: str
    month: str
    option_type: str
    offset: int
    status: str          # ok | empty | error
    http: Optional[int]
    rows: int
    detail: str
    fetched_utc: str
    start: str = ""      # the window, ISO dates; empty on lines of the month-per-request layout
    end: str = ""


class Manifest:
    def __init__(self, root: str) -> None:
        self.path = os.path.join(root, "manifest.jsonl")
        self.latest: Dict[Tuple[str, str, str, int], Attempt] = {}
        if os.path.exists(self.path):
            with open(self.path) as fh:
                for line in fh:
                    if line.strip():
                        a = Attempt(**json.loads(line))
                        if a.start:       # month-per-request lines name no window: never "done" now
                            self.latest[(a.symbol, a.start, a.option_type, a.offset)] = a

    def add(self, attempt: Attempt) -> None:
        os.makedirs(os.path.dirname(self.path), exist_ok=True)
        with open(self.path, "a") as fh:
            fh.write(json.dumps(asdict(attempt)) + "\n")
        self.latest[(attempt.symbol, attempt.start, attempt.option_type, attempt.offset)] = attempt

    def done(self, series: Series, root: str) -> bool:
        a = self.latest.get(series.key)
        if a is None or a.security_id != str(series.security_id):
            return False
        return a.status == "empty" or (a.status == "ok" and os.path.exists(series_path(root, series)))


def plan(stock_months: Iterable[Tuple[str, str, str]], offsets: Sequence[int] = OFFSETS,
         types: Sequence[str] = TYPES, is_trading_day: Optional[Callable[[date], bool]] = None) -> List[Series]:
    """(symbol, security id, YYYY-MM) -> every series of every two-day window, ordered month by month
    so an interrupted run is usable."""
    seen, out = set(), []
    for symbol, security_id, month in sorted(set(stock_months), key=lambda x: (x[2], x[0])):
        for start, end in windows(month, is_trading_day):
            for option_type in types:
                for offset in offsets:
                    s = Series(symbol, str(security_id), start, end, option_type, offset)
                    if s.key not in seen:
                        seen.add(s.key)
                        out.append(s)
    return out


def fetch(root: str, manifest: Manifest, series: Series, post: Poster, pacer: Pacer, attempts: int = 4,
          sleep: Callable[[float], None] = time.sleep) -> Attempt:
    detail, status_code, payload = "", None, None
    for n in range(attempts):
        pacer.wait()
        try:
            status_code, payload = post(request_body(series))
        except Exception as ex:
            status_code, payload, detail = None, None, type(ex).__name__
        if status_code in (401, 403):
            raise AuthError(f"Dhan answered {status_code}; the access token has probably expired")
        if status_code == 200 or (status_code is not None and 400 <= status_code < 500 and status_code != 429):
            break
        sleep(2 ** n)
    now = datetime.now(timezone.utc).isoformat(timespec="seconds")
    base = dict(symbol=series.symbol, security_id=str(series.security_id), month=series.month,
                option_type=series.option_type, offset=series.offset, fetched_utc=now,
                start=series.start.isoformat(), end=series.end.isoformat())
    if status_code == 200 and isinstance(payload, dict):
        rows = parse(payload, series)
        if rows:
            path = series_path(root, series)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            tmp = path + ".part"
            with gzip.open(tmp, "wt", newline="") as fh:
                writer = csv.DictWriter(fh, fieldnames=COLUMNS)
                writer.writeheader()
                writer.writerows(rows)
            os.replace(tmp, path)
            attempt = Attempt(status="ok", http=200, rows=len(rows), detail="", **base)
        else:
            attempt = Attempt(status="empty", http=200, rows=0, detail="no bars in the window", **base)
    else:
        text = json.dumps(payload)[:200] if isinstance(payload, (dict, list)) else str(payload)[:200]
        attempt = Attempt(status="error", http=status_code, rows=0, detail=detail or text, **base)
    manifest.add(attempt)
    return attempt


def download(root: str, series_list: Sequence[Series], post: Poster, pacer: Optional[Pacer] = None,
             stop_at: Optional[Callable[[], bool]] = None, log: Callable[[str], None] = print) -> Dict[str, int]:
    """Every series not yet finished. Stops at an authentication failure, or when `stop_at()` says so."""
    pacer = pacer or Pacer(spacing=0.5)
    manifest = Manifest(root)
    counts = {"ok": 0, "empty": 0, "error": 0, "skipped": 0}
    for k, s in enumerate(series_list, 1):
        if stop_at is not None and stop_at():
            log(f"stopped by the time limit after {k - 1}/{len(series_list)} series")
            counts["stopped"] = 1
            break
        if manifest.done(s, root):
            counts["skipped"] += 1
        else:
            a = fetch(root, manifest, s, post, pacer)
            counts[a.status] += 1
            if a.status == "error":
                log(f"{s.symbol} {s.start} {s.option_type}{s.offset:+d} error http={a.http} {a.detail}")
        if k % 200 == 0 or k == len(series_list):
            log(f"{k}/{len(series_list)} series · " + " ".join(f"{n}={v}" for n, v in counts.items()))
    return counts
