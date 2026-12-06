"""
backtest/lab/engine.py

The Strategy Lab's backtest: setups judged on closed signal candles (vectorised over the whole period), then every
trade walked minute by minute on the real option bars.

The fill rules (docs/modules/strategy_lab.md, section 2) are written once, here:
  * target on the premium: filled at exactly the target when the option's 1-minute high reaches it;
  * stop or trail on the premium: at exactly the level, or at the minute's open when the option opens below it;
  * stop, trail or target on the index, an exit rule, a time exit, the square-off: the option's latest close at or
    before that minute;
  * a stop (or trail) and a target in the same minute: the stop;
  * one trade at a time: a setup counts only if the desk was flat before the setup candle's last minute.

These are the rules the Spark studies of 5-6 Dec 2026 used, so a spec of that rule reproduces them trade for trade
(tests/test_lab_engine.py and tools/lab_tool.py verify).
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Any, Callable, Dict, List, Optional, Tuple

import numpy as np

from backtest.lab import expr as E
from backtest.lab import series as S
from backtest.lab.data import warmup_start
from backtest.lab.spec import check, describe
from core.charges import CostModel

O, H, L, C = S.O, S.H, S.L, S.C
PRICE_LOOKBACK = 10          # minutes an entry may look back for the option's last close

#: STT on the premium of a sold option, by the date it changed (Finance Acts 2023, 2024 and 2026).
STT_SCHEDULE = (("2023-04-01", 0.05), ("2024-10-01", 0.0625), ("2026-04-01", 0.1), ("9999-12-31", 0.15))


class LabRunError(RuntimeError):
    pass


class Stopped(Exception):
    pass


def stt_on(day: str) -> float:
    for until, pct in STT_SCHEDULE:
        if day < until:
            return pct
    return STT_SCHEDULE[-1][1]


def charges_for(day: str, buy_turnover: float, sell_turnover: float) -> float:
    model = CostModel(stt_sell_pct=stt_on(day), slippage_pct=0.0, min_slippage=0.0)
    return model.charges(buy_turnover, sell_turnover, 2)["total"]


def nearest(level: float, step: int) -> float:
    return math.floor(level / step + 0.5) * step


def last_close(opt: np.ndarray, upto: int, back: Optional[int] = None) -> Optional[float]:
    """The option's latest finite close at or before `upto` (within `back` minutes when given)."""
    lo = 0 if back is None else max(0, upto - back + 1)
    seg = opt[lo:upto + 1, C]
    ok = np.flatnonzero(np.isfinite(seg))
    return float(seg[ok[-1]]) if ok.size else None


@dataclass
class Plan:
    spec: Dict[str, Any]
    tf: int
    first_min: int
    last_entry: int          # latest entry clock minute (an entry at the open of minute b has clock b)
    last: int                # the square-off minute: its close is the exit
    units: int
    round_to: int
    itm: int
    options: Tuple[str, str]  # what long / short buy
    when: str
    valid_for: Any
    one: bool
    slip: float
    charges: bool


def _plan(spec: Dict[str, Any], lot_size: int) -> Plan:
    ses, tr = spec["session"], spec["trade"]
    return Plan(spec=spec, tf=spec["timeframe"], first_min=S.minute_of(ses["first_candle"]),
                last_entry=S.minute_of(ses["last_entry"]), last=min(S.minute_of(ses["square_off"]) - 1, S.MINUTES - 1),
                units=int(tr["lots"]) * int(lot_size), round_to=int(tr["strike"]["round_to"]),
                itm=int(tr["strike"]["itm_steps"]), options=(tr["long"], tr["short"]), when=spec["entry"]["when"],
                valid_for=spec["entry"]["valid_for"], one=bool(spec["limits"]["one_at_a_time"]),
                slip=float(spec["costs"]["slippage_percent"]) / 100.0, charges=bool(spec["costs"]["charges"]))


class Signals:
    """Every expression of the spec, evaluated once over all candles."""

    def __init__(self, spec: Dict[str, Any], cd: S.Candles, plan: Plan):
        ctx = E.Context(cd)
        self.cd = cd
        first_k = -(-plan.first_min // plan.tf)      # the first candle starting at or after first_candle
        day_filter = [E.parse(t) for t in spec["day_filter"]]
        self.ok: Dict[int, np.ndarray] = {}
        for side, key in ((0, "long"), (1, "short")):
            conds = [E.parse(t) for t in spec["setup"][key]]
            if not conds:
                self.ok[side] = np.zeros(cd.N, dtype=bool)
                continue
            allc = conds + day_filter
            hold = np.ones(cd.N, dtype=bool)
            for c in allc:
                hold &= c.holds(ctx)
            look = max(0, max(c.lookback for c in allc))
            hold &= (cd.k - look) >= first_k
            self.ok[side] = hold
        self.level: Dict[int, Optional[np.ndarray]] = {0: None, 1: None}
        if plan.when == "break":
            for side, key in ((0, "long"), (1, "short")):
                text = (spec["entry"]["level"] or {}).get(key)
                self.level[side] = E.parse(text, "num").values(ctx) if text else None
        ex = spec["exit"]
        self.stop_level: Dict[int, Optional[np.ndarray]] = {0: None, 1: None}
        if ex["stop"] and "index_level" in ex["stop"]:
            for side, key in ((0, "long"), (1, "short")):
                text = ex["stop"]["index_level"].get(key)
                self.stop_level[side] = E.parse(text, "num").values(ctx) if text else None
        self.trail_dist: Dict[int, Optional[np.ndarray]] = {0: None, 1: None}
        if ex["trail"] and "index_expr" in ex["trail"]:
            for side, key in ((0, "long"), (1, "short")):
                text = ex["trail"]["index_expr"].get(key)
                self.trail_dist[side] = E.parse(text, "num").values(ctx) if text else None
        self.exit_ok: Dict[int, Optional[np.ndarray]] = {0: None, 1: None}
        if ex["exit_when"]:
            for side, key in ((0, "long"), (1, "short")):
                conds = [E.parse(t) for t in ex["exit_when"][key]]
                if conds:
                    hold = np.ones(cd.N, dtype=bool)
                    for c in conds:
                        hold &= c.holds(ctx)
                    hold &= (cd.k - max(0, max(c.lookback for c in conds))) >= first_k
                    self.exit_ok[side] = hold


class DayBook:
    """One session's trades so far, for one-at-a-time and the day limits."""

    def __init__(self, limits: Dict[str, Any]):
        self.lim = limits
        self.done: List[Tuple[int, float]] = []    # (exit minute, pnl)
        self.started = 0
        self.free_from = 0

    def allows(self, clock: int) -> bool:
        """May a trade start at this clock minute?"""
        lim = self.lim
        if lim["max_trades_per_day"] and self.started >= lim["max_trades_per_day"]:
            return False
        closed = [p for xm, p in self.done if xm < clock]
        if lim["max_losses_per_day"] and sum(p < 0 for p in closed) >= lim["max_losses_per_day"]:
            return False
        realised = sum(closed)
        if lim["day_loss"] and realised <= -lim["day_loss"]:
            return False
        if lim["day_profit"] and realised >= lim["day_profit"]:
            return False
        return True


def walk(plan: Plan, spec: Dict[str, Any], idx: np.ndarray, opt: np.ndarray, side: int, entry: float, spot: float,
         first_check: int, entry_clock: int, stop_level: Optional[float], trail_dist: Optional[float],
         exit_mask: Optional[np.ndarray]) -> Tuple[int, float, str, Optional[float], Optional[float]]:
    """The trade from `first_check` to the square-off. Returns (exit minute, exit price, result, stop, target)."""
    ex = spec["exit"]
    long = side == 0
    last = plan.last
    if first_check > last:
        p = last_close(opt, last)
        return last, (p if p is not None else entry), f"{spec['session']['square_off']} close", None, None
    seg = slice(first_check, last + 1)
    n = last + 1 - first_check
    big = n                                         # "never"
    lo_i, hi_i = idx[seg, L], idx[seg, H]
    oo, oh, ol = opt[seg, O], opt[seg, H], opt[seg, L]

    def first(mask: np.ndarray) -> int:
        hit = np.flatnonzero(mask)
        return int(hit[0]) if hit.size else big

    stop_shown: Optional[float] = None
    target_shown: Optional[float] = None
    events: List[Tuple[int, int, str, Any]] = []   # (offset, priority, result, how)
    with np.errstate(invalid="ignore"):
        # the index stop and the index trail (one line: the tighter of the two, judged before this minute's move)
        idx_stop = None
        stop = ex["stop"]
        if stop and "index_level" in stop and stop_level is not None and np.isfinite(stop_level):
            idx_stop = round(float(stop_level), 2)
        elif stop and "index_points" in stop:
            idx_stop = round(spot - stop["index_points"] if long else spot + stop["index_points"], 2)
        trail = ex["trail"]
        idx_trail = None
        if trail and ("index_points" in trail or "index_expr" in trail):
            dist = trail.get("index_points", trail_dist)
            if dist is not None and np.isfinite(dist) and dist > 0:
                if long:
                    best = np.fmax.accumulate(np.where(np.isfinite(hi_i), hi_i, -np.inf))
                    prev = np.concatenate([[spot], np.fmax(best[:-1], spot)])
                    idx_trail = np.round(prev - dist, 2)
                else:
                    best = np.fmin.accumulate(np.where(np.isfinite(lo_i), lo_i, np.inf))
                    prev = np.concatenate([[spot], np.fmin(best[:-1], spot)])
                    idx_trail = np.round(prev + dist, 2)
        if idx_stop is not None:
            stop_shown = idx_stop
            hit = lo_i < idx_stop if long else hi_i > idx_stop
            events.append((first(hit), 0, "Stop", "close"))
        if idx_trail is not None:
            hit = lo_i < idx_trail if long else hi_i > idx_trail
            if idx_stop is not None:                 # the trail counts only where it is tighter than the stop
                hit &= (idx_trail > idx_stop) if long else (idx_trail < idx_stop)
            events.append((first(hit), 0, "Trail", "close"))
        # the premium stop and the premium trail
        prem_stop = None
        if stop and "premium_points" in stop:
            prem_stop = round(entry - stop["premium_points"], 2)
        elif stop and "premium_percent" in stop:
            prem_stop = round(entry * (1.0 - stop["premium_percent"] / 100.0), 2)
        if prem_stop is not None:
            stop_shown = prem_stop
            events.append((first(ol <= prem_stop), 1, "Stop", ("level", np.full(n, prem_stop))))
        if trail and "premium_points" in trail:
            best = np.fmax.accumulate(np.where(np.isfinite(oh), oh, -np.inf))
            prev = np.round(np.concatenate([[entry], np.fmax(best[:-1], entry)]) - trail["premium_points"], 2)
            hit = ol <= prev
            if prem_stop is not None:
                hit &= prev > prem_stop
            events.append((first(hit), 1, "Trail", ("level", prev)))
        # the target
        tgt = ex["target"]
        if tgt and "premium_points" in tgt:
            target_shown = round(entry + tgt["premium_points"], 2)
            events.append((first(oh >= target_shown), 2, "Target", ("exact", target_shown)))
        elif tgt and "premium_percent" in tgt:
            target_shown = round(entry * (1.0 + tgt["premium_percent"] / 100.0), 2)
            events.append((first(oh >= target_shown), 2, "Target", ("exact", target_shown)))
        elif tgt and "index_points" in tgt:
            lvl = round(spot + tgt["index_points"] if long else spot - tgt["index_points"], 2)
            hit = hi_i >= lvl if long else lo_i <= lvl
            events.append((first(hit), 2, "Target", "close"))
        # an exit rule at a candle close, and a time limit
        if exit_mask is not None:
            events.append((first(exit_mask[seg]), 3, "Exit rule", "close"))
        if ex["max_minutes"]:
            off = entry_clock + ex["max_minutes"] - 1 - first_check
            if 0 <= off < n:
                events.append((off, 4, "Time", "close"))
            elif off < 0:
                events.append((0, 4, "Time", "close"))
    hits = [e for e in events if e[0] < big]
    if not hits:
        p = last_close(opt, last)
        return last, (p if p is not None else entry), f"{spec['session']['square_off']} close", stop_shown, target_shown
    off, _, result, how = min(hits, key=lambda e: (e[0], e[1]))
    m = first_check + off
    if how == "close":
        p = last_close(opt, m)
        return m, (p if p is not None else entry), result, stop_shown, target_shown
    kind, val = how
    if kind == "exact":
        return m, float(val), result, stop_shown, target_shown
    level = float(val[off])
    px = level
    if m > first_check and np.isfinite(oo[off]) and oo[off] < level:
        px = float(oo[off])                        # opened through the level
    return m, px, result, stop_shown, target_shown


def run(raw_spec: Dict[str, Any], source, start: str, end: str,
        progress: Optional[Callable[[float, str], None]] = None,
        should_stop: Optional[Callable[[], bool]] = None) -> Dict[str, Any]:
    """Backtest `raw_spec` on `source` from `start` to `end` (IST dates, inclusive). Returns the result document."""
    from backtest.lab.report import build

    spec, errors = check(raw_spec)
    if errors:
        raise LabRunError("the spec has errors: " + "; ".join(errors))
    if str(spec["underlying"]).upper() != str(source.underlying).upper():
        raise LabRunError(f"the spec trades {spec['underlying']} but the data is {source.underlying}")
    plan = _plan(spec, source.lot_size)
    say = progress or (lambda _p, _m: None)

    days = source.index_days(warmup_start(start), end)
    if not any(start <= d.date <= end for d in days):
        raise LabRunError(f"no {spec['underlying']} index minutes between {start} and {end}")
    say(2.0, f"{len(days)} sessions of index minutes read; judging the setups")
    cd = S.Candles(days, plan.tf)
    sig = Signals(spec, cd, plan)

    trades: List[Dict[str, Any]] = []
    skipped: List[Tuple[str, str, str]] = []
    rule_notes = {"both sides held": 0, "setup while a trade was open": 0, "day limit reached": 0}
    period = [i for i, d in enumerate(days) if start <= d.date <= end]
    for count, di in enumerate(period):
        if should_stop and should_stop():
            raise Stopped()
        day = days[di]
        _day(plan, spec, sig, cd, di, day, source, trades, skipped, rule_notes)
        if count % 10 == 0 or count == len(period) - 1:
            say(5.0 + 90.0 * (count + 1) / len(period), f"{day.date}: {len(trades)} trades so far")

    sessions = [days[i].date for i in period]
    return build(spec, describe(spec), plan.units, trades, skipped, sessions, start, end, rule_notes)


def _day(plan: Plan, spec, sig: Signals, cd: S.Candles, di: int, day, source, trades, skipped, rule_notes) -> None:
    base = di * cd.per_day
    rng = slice(base, base + cd.per_day)
    ks = np.flatnonzero(sig.ok[0][rng] | sig.ok[1][rng])
    if not ks.size:
        return
    idx = day.idx
    book = DayBook(spec["limits"])
    opts = None

    def options():
        nonlocal opts
        if opts is None:
            opts = source.options(day.date)
        return opts

    def open_trade(side: int, k: int, spot: float, clock: int, price_at, first_check: int, setup_close: int) -> bool:
        """Price and walk one trade. False when it could not be priced (skipped)."""
        when_txt = S.clock(clock)
        if not np.isfinite(spot):
            skipped.append((day.date, when_txt, "no index price"))
            return False
        ob = options()
        if not len(ob):
            skipped.append((day.date, when_txt, "no option data that day"))
            return False
        strike = nearest(spot, plan.round_to)
        strike += -plan.itm * plan.round_to if side == 0 else plan.itm * plan.round_to
        opt_side = 0 if plan.options[side] == "CE" else 1
        opt = ob.get(opt_side, strike)
        if opt is None:
            skipped.append((day.date, when_txt, "strike not in data"))
            return False
        got = price_at(opt)
        if got is None:
            skipped.append((day.date, when_txt, "no option price"))
            return False
        entry, src = got
        gi = base + k
        stop_level = sig.stop_level[side][gi] if sig.stop_level[side] is not None else None
        trail = sig.trail_dist[side][gi] if sig.trail_dist[side] is not None else None
        exit_mask = None
        if sig.exit_ok[side] is not None:
            flags = sig.exit_ok[side][rng]
            exit_mask = np.zeros(S.MINUTES, dtype=bool)
            ends = cd.end[rng]
            exit_mask[ends[flags]] = True
        xm, xp, result, stop_shown, target_shown = walk(plan, spec, idx, opt, opt_side, entry,
                                                         spot, first_check, clock, stop_level, trail, exit_mask)
        buy = entry * (1.0 + plan.slip)
        sell = max(xp * (1.0 - plan.slip), 0.0)
        pnl = (sell - buy) * plan.units
        ch = charges_for(day.date, buy * plan.units, sell * plan.units) if plan.charges else 0.0
        trades.append({
            "n": len(trades) + 1, "day": day.date, "side": plan.options[side], "strike": int(strike),
            "setup": S.clock(setup_close), "entry_time": when_txt, "entry": round(buy, 2), "entry_from": src,
            "spot": round(float(spot), 2),
            "stop": None if stop_shown is None or not np.isfinite(stop_shown) else round(float(stop_shown), 2),
            "target": None if target_shown is None else round(float(target_shown), 2),
            "exit_time": S.clock(xm), "exit": round(sell, 2), "result": result, "points": round(sell - buy, 2), "pnl": round(pnl, 2),
            "charges": round(ch, 2),
        })
        book.started += 1
        book.done.append((xm, pnl))
        if plan.one:
            book.free_from = xm + 1
        return True

    if plan.when in ("next_open", "close"):
        for k in ks:
            k = int(k)
            gi = base + k
            e = int(cd.end[gi])
            longs, shorts = bool(sig.ok[0][gi]), bool(sig.ok[1][gi])
            if longs and shorts:
                rule_notes["both sides held"] += 1
                continue
            side = 0 if longs else 1
            if plan.when == "next_open":
                b = e + 1
                clock, first_check = b, b
                if b > plan.last_entry or b > plan.last:
                    continue
            else:
                b = e
                clock, first_check = e + 1, e + 1
                if clock > plan.last_entry:
                    continue
            if plan.one and e < book.free_from:
                rule_notes["setup while a trade was open"] += 1
                continue
            if not book.allows(clock):
                rule_notes["day limit reached"] += 1
                continue
            if plan.when == "next_open":
                spot = idx[b, O] if np.isfinite(idx[b, O]) else idx[b - 1, C]

                def price_at(opt, b=b):
                    if np.isfinite(opt[b, O]):
                        return float(opt[b, O]), "open"
                    p = last_close(opt, b - 1, PRICE_LOOKBACK)
                    return (p, "last close") if p is not None else None
            else:
                spot = idx[e, C]

                def price_at(opt, e=e):
                    p = last_close(opt, e, PRICE_LOOKBACK)
                    return (p, "close") if p is not None else None
            open_trade(side, k, float(spot), clock, price_at, first_check, e + 1)
        return

    # break entries: a minute-by-minute watch of the levels set by each setup candle
    last_m = min(plan.last_entry - 1, plan.last - 1)       # an entry at the close of minute m has clock m + 1
    by_end = {int(cd.end[base + int(k)]): int(k) for k in ks}
    pending: List[List[Any]] = []                           # [k, {side: level}, last minute it is live]
    m0 = min(by_end) + 1
    for m in range(m0, last_m + 1):
        k = by_end.get(m - 1)
        if k is not None:
            gi = base + k
            if plan.one and (m - 1) < book.free_from:
                rule_notes["setup while a trade was open"] += 1
            else:
                levels = {}
                for side in (0, 1):
                    lv = sig.level[side]
                    if sig.ok[side][gi] and lv is not None and np.isfinite(lv[gi]):
                        levels[side] = float(lv[gi])
                if levels:
                    live_to = last_m if plan.valid_for == "day" else min(m - 1 + plan.valid_for * plan.tf, last_m)
                    pending.append([k, levels, live_to])
        if pending:
            pending = [p for p in pending if p[2] >= m]
        if not pending or (plan.one and m < book.free_from):
            continue
        best = None
        for p in pending:
            for side, lv in p[1].items():
                if side == 0 and idx[m, H] > lv:
                    beyond = idx[m, C] - lv
                elif side == 1 and idx[m, L] < lv:
                    beyond = lv - idx[m, C]
                else:
                    continue
                if best is None or beyond > best[0]:
                    best = (beyond, p, side)
        if best is None:
            continue
        _, p, side = best
        if not book.allows(m + 1):
            rule_notes["day limit reached"] += 1
            pending.remove(p)
            continue
        pending = [] if plan.one else [q for q in pending if q is not p]

        def price_at(opt, m=m):
            p_ = last_close(opt, m, PRICE_LOOKBACK)
            return (p_, "break close") if p_ is not None else None
        open_trade(side, p[0], float(idx[m, C]), m + 1, price_at, m + 1, int(cd.end[base + p[0]]) + 1)
