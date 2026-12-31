"""
What a notebook cell calls: past candles in one line, and two pictures.

    nifty = fno.futures("NIFTY", "5m", "2026-12-01", "2026-12-24")
    spot  = fno.index("NIFTY", "5m", "2024-01-01", "2024-03-31")
    ce    = fno.option("NIFTY", 25900, "CE", "2026-12-08", "1m")

    for day in nifty.days():
        first = day.between("09:15", "09:30")          # the candles that start in that quarter hour
        day.close_at("15:15")                          # the last price known at 15:15

    fno.bars(rows, title="...")                        # rows: (label, value)
    fno.chart(day, lines=[...], marks={"09:35": "BUY CE"})

Candles are pandas DataFrames indexed by the IST time each candle starts, so everything pandas does works on them.
Only closed candles are ever given, and a contract is the one that traded that day, at the prices it traded then.
Runs inside the box: it imports nothing of the desk's.
"""

from __future__ import annotations

import datetime as dt
from typing import Any, Callable, Dict, Iterable, List, Optional, Sequence, Tuple

import numpy as np
import pandas as pd

OPEN_MINUTE = 9 * 60 + 15
RESOLUTIONS = {"1m": 1, "3m": 3, "5m": 5, "15m": 15, "30m": 30, "1h": 60}
MAX_BARS = 400
MAX_CHART_CANDLES = 1000


class NotebookError(Exception):
    """Something the cell asked for cannot be given; the message is written for the reader."""


class Candles(pd.DataFrame):
    """A DataFrame of candles that also knows its trading days."""

    @property
    def _constructor(self):
        return Candles

    def days(self) -> List["Candles"]:
        """One Candles for each trading day, in order."""
        return [g for _, g in self.groupby(self.index.normalize())]

    def day(self, date: Any) -> "Candles":
        """One trading day's candles."""
        want = pd.Timestamp(str(date)).normalize()
        out = self[self.index.normalize() == want]
        if out.empty:
            first, last = (self.index[0], self.index[-1]) if len(self) else (None, None)
            have = f" These candles run from {first:%-d %b %Y} to {last:%-d %b %Y}." if first is not None else ""
            raise NotebookError(f"No candles on {want:%-d %b %Y}.{have}")
        return out

    @property
    def date(self) -> str:
        """The day these candles belong to, as 2026-12-08."""
        if not len(self):
            raise NotebookError("There are no candles here, so there is no date.")
        return f"{self.index[0]:%Y-%m-%d}"

    def between(self, start: str, end: str) -> "Candles":
        """The candles that start at or after `start` and before `end`: ("09:15", "09:30") is the first 15 minutes."""
        lo, hi = _minute(start), _minute(end)
        at = self.index.hour * 60 + self.index.minute
        return self[(at >= lo) & (at < hi)]

    def close_at(self, time: str) -> float:
        """The last price known at `time`: the close of the newest candle that had ended by then."""
        want, span = _minute(time), self._span()
        at = self.index.hour * 60 + self.index.minute
        done = self[at + span <= want]
        if done.empty:
            raise NotebookError(f"No candle had closed by {time}.")
        return float(done["close"].iloc[-1])


    def _span(self) -> int:
        """Minutes in one candle. Read off the times when pandas has dropped the note, never assumed: a 5-minute
        candle taken for a 1-minute one would give a price four minutes before it was known."""
        if "minutes" in self.attrs:
            return int(self.attrs["minutes"])
        steps = np.diff(np.unique(self.index.values)).astype("timedelta64[m]").astype(int)
        if not len(steps):
            raise NotebookError("One candle alone does not say how long it is: take close_at from the whole day.")
        return int(steps.min())


def _minute(text: str) -> int:
    try:
        h, m = str(text).split(":")[:2]
        return int(h) * 60 + int(m)
    except ValueError:
        raise NotebookError(f"Write a time as \"09:15\", not {text!r}.") from None


def _date(value: Any, name: str) -> str:
    try:
        return pd.Timestamp(str(value)).strftime("%Y-%m-%d")
    except (ValueError, TypeError):
        raise NotebookError(f"Write {name} as \"2026-12-01\", not {value!r}.") from None


def _resolution(resolution: str) -> int:
    minutes = RESOLUTIONS.get(str(resolution).strip().lower())
    if minutes is None:
        raise NotebookError(f"Candles can be {', '.join(RESOLUTIONS)}, not {resolution!r}.")
    return minutes


def slots(minutes_utc: np.ndarray, span: int) -> np.ndarray:
    """Each minute's candle start, counted from 09:15 IST: an hour candle runs 09:15-10:15, as on the exchange."""
    ist = minutes_utc + 330
    day, at = ist // 1440, ist % 1440
    return day * 1440 + OPEN_MINUTE + (at - OPEN_MINUTE) // span * span


def fold(answer: Dict[str, Any], span: int) -> Candles:
    """The host's one-minute columns as candles of `span` minutes."""
    frame = pd.DataFrame(answer["columns"], index=pd.to_datetime(slots(answer["ts"], span) * 60, unit="s"))
    if answer.get("contracts"):
        frame["contract"] = np.asarray(answer["contracts"], dtype=object)[answer["contract"]]
    if span > 1 and len(frame):
        rules = {"open": "first", "high": "max", "low": "min", "volume": "sum", "contract": "first"}
        frame = frame.groupby(level=0).agg({c: rules.get(c, "last") for c in frame.columns})
    frame.index.name = "IST"
    out = Candles(frame)
    out.attrs["minutes"] = span
    return out


def gaps(ts: np.ndarray, expected: np.ndarray, span: int) -> Tuple[int, List[str]]:
    """How many candles the exchange's clock had and these do not, and the whole days with none."""
    have, want = np.unique(slots(ts, span)), np.unique(slots(expected, span))
    lost = np.setdiff1d(want, have)
    days = np.setdiff1d(np.unique(want // 1440), np.unique(have // 1440))
    return int(len(lost)), [str(dt.date(1970, 1, 1) + dt.timedelta(days=int(d))) for d in days]


def _nice(day: str) -> str:
    return f"{pd.Timestamp(day):%-d %b %Y}"


def _count(n: int, one: str, many: Optional[str] = None) -> str:
    return f"{n:,} {one if n == 1 else many or one + 's'}"


class Fno:
    """The object a cell sees as `fno`. `ask` sends a request out of the box; `show` adds to the cell's output."""

    def __init__(self, ask: Callable[[str, Dict[str, Any]], Dict[str, Any]], show: Callable[[Dict[str, Any]], None]):
        self._ask, self._show = ask, show

    # --- data ----------------------------------------------------------------------------------------------

    def index(self, name: str, resolution: str = "5m", start: Any = None, end: Any = None) -> Candles:
        """An index's candles: fno.index("NIFTY", "5m", "2024-01-01", "2024-03-31")."""
        return self._candles("index", resolution, start, end, {"underlying": str(name).upper()})

    def futures(self, name: str, resolution: str = "5m", start: Any = None, end: Any = None) -> Candles:
        """The nearest monthly future of each day, as it traded: fno.futures("NIFTY", "5m", "2026-12-01", "2026-12-24")."""
        return self._candles("futures", resolution, start, end, {"underlying": str(name).upper()})

    def option(self, name: str, strike: float, kind: str, day: Any, resolution: str = "1m") -> Candles:
        """One strike on one day, in the nearest expiry of that day: fno.option("NIFTY", 25900, "CE", "2026-12-08", "1m")."""
        kind = str(kind).strip().upper()
        if kind not in ("CE", "PE"):
            raise NotebookError(f"An option is \"CE\" or \"PE\", not {kind!r}.")
        try:
            strike = float(strike)
        except (TypeError, ValueError):
            raise NotebookError(f"Write the strike as a number, not {strike!r}.") from None
        return self._candles("option", resolution, day, day, {"underlying": str(name).upper(), "strike": strike, "kind": kind})

    def _candles(self, what: str, resolution: str, start: Any, end: Any, args: Dict[str, Any]) -> Candles:
        span = _resolution(resolution)
        if start is None:
            raise NotebookError("Say which days: a first and a last date, as \"2026-12-01\", \"2026-12-24\".")
        first = _date(start, "the first date")
        last = _date(end if end is not None else start, "the last date")
        if last < first:
            raise NotebookError(f"The last date {_nice(last)} is before the first {_nice(first)}.")
        answer = self._ask(what, {**args, "start": first, "end": last})
        if answer.get("error"):
            raise NotebookError(answer["error"])
        candles = fold(answer, span)
        lost, days = gaps(answer["ts"], answer["expected"], span)
        n_days = len(np.unique(candles.index.normalize()))
        text = f"{_count(len(candles), 'candle')}, {_count(n_days, 'day')}"
        if lost == 0:
            self._show({"k": "data", "ok": True, "text": f"{text}, nothing missing.", "note": answer.get("note", "")})
        else:
            rest = f"{_count(lost, 'candle')} missing"
            if days:
                named = ", ".join(_nice(d) for d in days[:4]) + (f" and {len(days) - 4} more" if len(days) > 4 else "")
                rest += f", with no candle at all on {named}"
            self._show({"k": "data", "ok": False, "text": f"{text}. {rest}.", "note": answer.get("note", "")})
        return candles

    # --- pictures ------------------------------------------------------------------------------------------

    def bars(self, rows: Any, title: str = "") -> None:
        """One bar for each (label, value), green above zero and red below."""
        pairs = list(rows.items()) if hasattr(rows, "items") else list(rows)
        out: List[List[Any]] = []
        for pair in pairs:
            try:
                label, value = pair
                value = float(value)
            except (TypeError, ValueError):
                raise NotebookError("Give fno.bars a list of (label, value), such as (\"2026-12-01\", 12.5).") from None
            if np.isfinite(value):
                out.append([_label(label), round(value, 4)])
        if not out:
            raise NotebookError("There is nothing to draw: the list has no values.")
        cut = len(out) > MAX_BARS
        values = [v for _, v in out]
        self._show({"k": "bars", "title": str(title), "rows": out[-MAX_BARS:], "count": len(values),
                    "above": sum(v > 0 for v in values), "average": round(sum(values) / len(values), 2),
                    "note": f"The last {MAX_BARS} of {len(out):,} are drawn." if cut else ""})

    def chart(self, candles: pd.DataFrame, lines: Sequence[float] = (), marks: Optional[Dict[str, str]] = None, title: str = "") -> None:
        """Candles, with level lines and with marks at candle times: marks={"09:35": "BUY CE"}."""
        missing = [c for c in ("open", "high", "low", "close") if c not in getattr(candles, "columns", [])]
        if missing or not len(candles):
            raise NotebookError("fno.chart draws candles: give it a day, or any part of what fno.futures returned.")
        shown = candles.iloc[-MAX_CHART_CANDLES:]
        rows = [[f"{t:%Y-%m-%d %H:%M}", *[round(float(v), 2) for v in r]]
                for t, r in zip(shown.index, shown[["open", "high", "low", "close"]].to_numpy())]
        by_time = {r[0]: i for i, r in enumerate(rows)}
        one_day = len({r[0][:10] for r in rows}) == 1
        spots = []
        for at, text in (marks or {}).items():
            key = str(at) if len(str(at)) > 5 else f"{rows[0][0][:10]} {at}"
            if (len(str(at)) <= 5 and not one_day) or key[:16] not in by_time:
                raise NotebookError(f"There is no candle at {at} to mark." if one_day else
                                    f"Write the day with the time, as \"2026-12-08 09:35\", not {at!r}.")
            spots.append([by_time[key[:16]], str(text)[:40]])
        self._show({"k": "candles", "title": str(title), "rows": rows, "lines": [round(float(v), 2) for v in lines], "marks": spots,
                    "note": f"The last {MAX_CHART_CANDLES:,} of {len(candles):,} candles are drawn." if len(candles) > len(shown) else ""})


def _label(value: Any) -> str:
    if isinstance(value, (dt.datetime, pd.Timestamp)):
        return f"{value:%Y-%m-%d}" if value.hour == value.minute == 0 else f"{value:%Y-%m-%d %H:%M}"
    return str(value)[:40]
