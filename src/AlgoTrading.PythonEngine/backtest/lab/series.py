"""
backtest/lab/series.py

Signal candles and indicators for the Strategy Lab, as numpy arrays over every loaded day at once, so an EMA or
an ATR warms up across days exactly as it would on a live chart.

A day is 375 one-minute slots, 09:15 to 15:29 IST (the index's own session). A candle of `tf` minutes covers
slots [k*tf, (k+1)*tf); the last candle of the day may be shorter (60-minute candles end with 15:15-15:30).
A slot with no bar is NaN; a candle with no bar at all is NaN and every indicator treats it as "no new
information": recursive indicators carry their last value over it, window indicators see a NaN.
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Dict, List, Optional, Sequence, Tuple

import numpy as np

MINUTES = 375  # 09:15 .. 15:29
O, H, L, C = 0, 1, 2, 3


def minute_of(hhmm: str) -> int:
    """'09:20' -> 5 (minutes after 09:15)."""
    h, m = str(hhmm).strip().split(":")
    return (int(h) - 9) * 60 + int(m) - 15


def clock(minute: int) -> str:
    t = 9 * 60 + 15 + int(minute)
    return f"{t // 60:02d}:{t % 60:02d}"


def clock_number(minute: int) -> int:
    """Minute index -> the time as a number, 15 -> 930."""
    t = 9 * 60 + 15 + int(minute)
    return (t // 60) * 100 + t % 60


@dataclass
class DayBars:
    date: str                  # YYYY-MM-DD
    idx: np.ndarray            # (375, 4) float64 o/h/l/c, NaN where no bar
    expiry: Optional[str]      # the nearest weekly expiry on that day, if known


class Candles:
    """Every signal candle of the loaded days, in time order."""

    def __init__(self, days: Sequence[DayBars], tf: int):
        self.tf = int(tf)
        self.days = list(days)
        per = math.ceil(MINUTES / self.tf)
        self.per_day = per
        D = len(self.days)
        pad = per * self.tf
        raw = np.full((D, pad, 4), np.nan)
        for i, d in enumerate(self.days):
            raw[i, :MINUTES] = d.idx
        blocks = raw.reshape(D, per, self.tf, 4)
        with np.errstate(all="ignore"):
            hi = np.nanmax(np.where(np.isfinite(blocks[..., H]), blocks[..., H], -np.inf), axis=2)
            lo = np.nanmin(np.where(np.isfinite(blocks[..., L]), blocks[..., L], np.inf), axis=2)
        fin_o = np.isfinite(blocks[..., O])
        fin_c = np.isfinite(blocks[..., C])
        first = np.argmax(fin_o, axis=2)
        last = self.tf - 1 - np.argmax(fin_c[..., ::-1], axis=2)
        op = np.take_along_axis(blocks[..., O], first[..., None], axis=2)[..., 0]
        cl = np.take_along_axis(blocks[..., C], last[..., None], axis=2)[..., 0]
        empty = ~fin_c.any(axis=2)
        for a in (op, cl):
            a[empty] = np.nan
        hi[empty] = np.nan
        lo[empty] = np.nan
        self.O, self.H, self.L, self.C = (x.reshape(-1) for x in (op, hi, lo, cl))
        self.N = D * per
        self.day = np.repeat(np.arange(D), per)
        self.k = np.tile(np.arange(per), D)
        self.start = self.k * self.tf
        self.end = np.minimum(self.start + self.tf, MINUTES) - 1          # last slot, inclusive
        self.close_clock = np.array([clock_number(e + 1) for e in range(MINUTES)])[self.end]
        self._cache: Dict[Tuple, np.ndarray] = {}
        self._day_cache: Dict[str, np.ndarray] = {}

    # --- helpers ------------------------------------------------------------

    def cached(self, key: Tuple, make) -> np.ndarray:
        if key not in self._cache:
            self._cache[key] = make()
        return self._cache[key]

    def index_of(self, day_i: int, k: int) -> int:
        return day_i * self.per_day + k

    # --- day level (one value per day, broadcast to that day's candles) -------

    def day_values(self) -> Dict[str, np.ndarray]:
        if not self._day_cache:
            D = len(self.days)
            op, hi, lo, cl = (np.full(D, np.nan) for _ in range(4))
            for i, d in enumerate(self.days):
                a = d.idx
                fo, fc = np.flatnonzero(np.isfinite(a[:, O])), np.flatnonzero(np.isfinite(a[:, C]))
                if fo.size:
                    op[i] = a[fo[0], O]
                if fc.size:
                    cl[i] = a[fc[-1], C]
                    hi[i] = np.nanmax(a[:, H])
                    lo[i] = np.nanmin(a[:, L])
            self._day_cache = {"open": op, "high": hi, "low": lo, "close": cl, "range": hi - lo}
        return self._day_cache

    def per_candle(self, per_day_values: np.ndarray) -> np.ndarray:
        return per_day_values[self.day]

    def prev_day(self, field: str) -> np.ndarray:
        v = self.day_values()[field]
        out = np.full_like(v, np.nan)
        out[1:] = v[:-1]
        return self.per_candle(out)

    def adr(self, n: int) -> np.ndarray:
        r = self.day_values()["range"]
        out = np.full_like(r, np.nan)
        for i in range(n, len(r)):
            w = r[i - n:i]
            if np.isfinite(w).all():
                out[i] = w.mean()
        return self.per_candle(out)

    def day_so_far(self, field: str) -> np.ndarray:
        """Today's high (or low) from 09:15 up to and including each candle."""
        src = self.H if field == "high" else self.L
        out = np.full(self.N, np.nan)
        for d in range(len(self.days)):
            s = slice(d * self.per_day, (d + 1) * self.per_day)
            seg = src[s]
            with np.errstate(all="ignore"):
                if field == "high":
                    out[s] = np.fmax.accumulate(np.where(np.isfinite(seg), seg, -np.inf))
                else:
                    out[s] = np.fmin.accumulate(np.where(np.isfinite(seg), seg, np.inf))
        out[~np.isfinite(out)] = np.nan
        return out

    def window(self, start_min: int, end_min: int, field: str) -> np.ndarray:
        """High / low / range of slots [start_min, end_min) of each day, known from the candle closing at or after end_min."""
        hi = np.full(len(self.days), np.nan)
        lo = np.full(len(self.days), np.nan)
        for i, d in enumerate(self.days):
            seg = d.idx[start_min:end_min]
            if np.isfinite(seg[:, H]).any():
                hi[i], lo[i] = np.nanmax(seg[:, H]), np.nanmin(seg[:, L])
        v = {"high": hi, "low": lo, "range": hi - lo}[field]
        out = self.per_candle(v).copy()
        out[self.end + 1 < end_min] = np.nan
        return out

    # --- indicators on candles ----------------------------------------------


def shift(a: np.ndarray, n: int) -> np.ndarray:
    """a[i - n] at i (NaN / False where there is none)."""
    if n == 0:
        return a
    out = np.full_like(a, np.nan, dtype=float) if a.dtype != bool else np.zeros_like(a)
    if n < len(a):
        out[n:] = a[:-n]
    return out


def sma(x: np.ndarray, n: int) -> np.ndarray:
    out = np.full(len(x), np.nan)
    if n <= 0 or len(x) < n:
        return out
    ok = np.isfinite(x)
    v = np.where(ok, x, 0.0)
    cs, cn = np.concatenate([[0.0], np.cumsum(v)]), np.concatenate([[0], np.cumsum(ok)])
    s, c = cs[n:] - cs[:-n], cn[n:] - cn[:-n]
    with np.errstate(all="ignore"):
        out[n - 1:] = np.where(c == n, s / n, np.nan)
    return out


def rolling_std(x: np.ndarray, n: int) -> np.ndarray:
    m = sma(x, n)
    m2 = sma(x * x, n)
    with np.errstate(all="ignore"):
        return np.sqrt(np.maximum(m2 - m * m, 0.0))


def ema(x: np.ndarray, n: int) -> np.ndarray:
    """EMA seeded with the SMA of its first n values; a NaN input carries the last value."""
    out = np.full(len(x), np.nan)
    alpha = 2.0 / (n + 1)
    seen, acc, prev = 0, 0.0, np.nan
    for i, v in enumerate(x):
        if not np.isfinite(v):
            out[i] = prev
            continue
        if seen < n:
            acc += v
            seen += 1
            if seen == n:
                prev = acc / n
        else:
            prev = prev + alpha * (v - prev)
        out[i] = prev
    return out


def wilder(x: np.ndarray, n: int) -> np.ndarray:
    """Wilder's smoothing (RMA), seeded with the mean of the first n values."""
    out = np.full(len(x), np.nan)
    seen, acc, prev = 0, 0.0, np.nan
    for i, v in enumerate(x):
        if not np.isfinite(v):
            out[i] = prev
            continue
        if seen < n:
            acc += v
            seen += 1
            if seen == n:
                prev = acc / n
        else:
            prev = (prev * (n - 1) + v) / n
        out[i] = prev
    return out


def true_range(h, l, c) -> np.ndarray:
    pc = shift(c, 1)
    with np.errstate(all="ignore"):
        tr = np.fmax(h - l, np.fmax(np.abs(h - pc), np.abs(l - pc)))
    tr[~np.isfinite(h)] = np.nan
    return tr


def rsi(c: np.ndarray, n: int) -> np.ndarray:
    d = c - shift(c, 1)
    up, dn = np.where(d > 0, d, 0.0), np.where(d < 0, -d, 0.0)
    up[~np.isfinite(d)] = np.nan
    dn[~np.isfinite(d)] = np.nan
    au, ad = wilder(up, n), wilder(dn, n)
    with np.errstate(all="ignore"):
        rs = au / ad
        out = 100.0 - 100.0 / (1.0 + rs)
    out[(ad == 0) & (au > 0)] = 100.0
    out[(ad == 0) & (au == 0)] = 50.0
    return out


def adx_parts(h, l, c, n) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
    upm, dnm = h - shift(h, 1), shift(l, 1) - l
    pdm = np.where((upm > dnm) & (upm > 0), upm, 0.0)
    ndm = np.where((dnm > upm) & (dnm > 0), dnm, 0.0)
    bad = ~np.isfinite(upm) | ~np.isfinite(dnm)
    pdm[bad] = np.nan
    ndm[bad] = np.nan
    atr_ = wilder(true_range(h, l, c), n)
    with np.errstate(all="ignore"):
        pdi = 100.0 * wilder(pdm, n) / atr_
        ndi = 100.0 * wilder(ndm, n) / atr_
        dx = 100.0 * np.abs(pdi - ndi) / (pdi + ndi)
    return wilder(dx, n), pdi, ndi


def supertrend(h, l, c, n, m) -> Tuple[np.ndarray, np.ndarray]:
    atr_ = wilder(true_range(h, l, c), n)
    mid = (h + l) / 2.0
    ub, lb = mid + m * atr_, mid - m * atr_
    line, direction = np.full(len(c), np.nan), np.full(len(c), np.nan)
    fu = fl = np.nan
    d = 1.0
    for i in range(len(c)):
        if not (np.isfinite(ub[i]) and np.isfinite(c[i])):
            if i:
                line[i], direction[i] = line[i - 1], direction[i - 1]
            continue
        pc = c[i - 1] if i and np.isfinite(c[i - 1]) else c[i]
        fu = ub[i] if not np.isfinite(fu) or ub[i] < fu or pc > fu else fu
        fl = lb[i] if not np.isfinite(fl) or lb[i] > fl or pc < fl else fl
        if d > 0 and c[i] < fl:
            d = -1.0
        elif d < 0 and c[i] > fu:
            d = 1.0
        line[i], direction[i] = (fl if d > 0 else fu), d
    return line, direction


def rolling_extreme(x: np.ndarray, n: int, kind: str) -> np.ndarray:
    out = np.full(len(x), np.nan)
    for i in range(n - 1, len(x)):
        w = x[i - n + 1:i + 1]
        if np.isfinite(w).all():
            out[i] = w.max() if kind == "max" else w.min()
    return out


def indicator(cd: Candles, name: str, args: Tuple) -> np.ndarray:
    """One indicator series over all candles, cached by name and arguments."""
    def make():
        h, l, c = cd.H, cd.L, cd.C
        if name == "ema":
            return ema(c, int(args[0]))
        if name == "sma":
            return sma(c, int(args[0]))
        if name == "rsi":
            return rsi(c, int(args[0]) if args else 14)
        if name == "atr":
            return wilder(true_range(h, l, c), int(args[0]) if args else 14)
        if name in ("adx", "plus_di", "minus_di"):
            a, p, m = adx_parts(h, l, c, int(args[0]) if args else 14)
            return {"adx": a, "plus_di": p, "minus_di": m}[name]
        if name in ("supertrend", "supertrend_dir"):
            n, m = (int(args[0]) if args else 10), (float(args[1]) if len(args) > 1 else 3.0)
            line, d = supertrend(h, l, c, n, m)
            return line if name == "supertrend" else d
        if name in ("bb_upper", "bb_mid", "bb_lower"):
            n, k = (int(args[0]) if args else 20), (float(args[1]) if len(args) > 1 else 2.0)
            mid, sd = sma(c, n), rolling_std(c, n)
            return {"bb_upper": mid + k * sd, "bb_mid": mid, "bb_lower": mid - k * sd}[name]
        if name in ("macd", "macd_signal", "macd_hist"):
            f, s, g = (int(args[0]) if args else 12), (int(args[1]) if len(args) > 1 else 26), (int(args[2]) if len(args) > 2 else 9)
            line = ema(c, f) - ema(c, s)
            sig = ema(line, g)
            return {"macd": line, "macd_signal": sig, "macd_hist": line - sig}[name]
        if name in ("stoch_k", "stoch_d"):
            n, sm = (int(args[0]) if args else 14), (int(args[1]) if len(args) > 1 else 3)
            hh, ll = rolling_extreme(h, n, "max"), rolling_extreme(l, n, "min")
            with np.errstate(all="ignore"):
                raw = 100.0 * (c - ll) / (hh - ll)
            k = sma(raw, sm)
            return k if name == "stoch_k" else sma(k, 3)
        if name == "highest":
            return rolling_extreme(h, int(args[0]), "max")
        if name == "lowest":
            return rolling_extreme(l, int(args[0]), "min")
        raise KeyError(name)
    return cd.cached((name,) + tuple(args), make)


INDICATORS = {
    # name: (min args, max args, what it is)
    "ema": (1, 1, "exponential moving average of the close"),
    "sma": (1, 1, "simple moving average of the close"),
    "rsi": (0, 1, "RSI (default 14)"),
    "atr": (0, 1, "average true range (default 14)"),
    "adx": (0, 1, "ADX trend strength (default 14)"),
    "plus_di": (0, 1, "+DI (default 14)"),
    "minus_di": (0, 1, "-DI (default 14)"),
    "supertrend": (0, 2, "Supertrend line (default 10, 3)"),
    "supertrend_dir": (0, 2, "Supertrend direction, +1 up / -1 down (default 10, 3)"),
    "bb_upper": (0, 2, "upper Bollinger band (default 20, 2)"),
    "bb_mid": (0, 2, "middle Bollinger band (default 20, 2)"),
    "bb_lower": (0, 2, "lower Bollinger band (default 20, 2)"),
    "macd": (0, 3, "MACD line (default 12, 26, 9)"),
    "macd_signal": (0, 3, "MACD signal line"),
    "macd_hist": (0, 3, "MACD histogram"),
    "stoch_k": (0, 2, "stochastic %K (default 14, 3)"),
    "stoch_d": (0, 2, "stochastic %D (default 14, 3)"),
    "highest": (1, 1, "highest high of the last n candles"),
    "lowest": (1, 1, "lowest low of the last n candles"),
}
