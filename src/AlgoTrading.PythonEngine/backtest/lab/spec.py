"""
backtest/lab/spec.py

The Strategy Lab spec, version 1 (docs/modules/strategy_lab.md, section 2): checked, defaults filled, and read
back in plain words so the owner can see how the desk understood his rules before a run.

check(raw) -> (spec, errors). A spec with errors is never run. Every expression is parsed here (expr.parse), so
a misspelt indicator is an error at check time, not a silent false during a run.
"""

from __future__ import annotations

import copy
import re
from typing import Any, Dict, List, Optional, Tuple

from backtest.lab import expr as E
from backtest.lab import series as S

VERSION = 1
UNDERLYINGS = ("NIFTY", "BANKNIFTY", "SENSEX")
TIMEFRAMES = (1, 2, 3, 5, 10, 15, 30, 60)
STRIKE_STEP = {"NIFTY": 50, "BANKNIFTY": 100, "SENSEX": 100}
LOT_SIZE = {"NIFTY": 65, "BANKNIFTY": 30, "SENSEX": 20}
ENTRY_WHEN = ("next_open", "close", "break")
TARGET_KINDS = ("premium_points", "premium_percent", "index_points")
STOP_KINDS = ("premium_points", "premium_percent", "index_points", "index_level")
TRAIL_KINDS = ("index_points", "index_expr", "premium_points")
MAX_CONDITIONS = 12

DEFAULTS: Dict[str, Any] = {
    "version": VERSION,
    "name": "",
    "underlying": None,
    "timeframe": 5,
    "session": {"first_candle": "09:15", "last_entry": "15:10", "square_off": "15:15"},
    "day_filter": [],
    "setup": {"long": [], "short": []},
    "entry": {"when": "next_open", "level": None, "valid_for": 1},
    "trade": {"long": "CE", "short": "PE", "strike": {"round_to": None, "itm_steps": 0}, "lots": 1},
    "exit": {"target": None, "stop": None, "trail": None, "exit_when": None, "max_minutes": None},
    "limits": {"one_at_a_time": True, "max_trades_per_day": None, "max_losses_per_day": None,
               "day_loss": None, "day_profit": None},
    "capital": 30000,
    "costs": {"charges": True, "slippage_percent": 0},
}

_TOP_KEYS = set(DEFAULTS)
_CLOCK = re.compile(r"^\d{1,2}:\d{2}$")


class _Errors:
    def __init__(self) -> None:
        self.items: List[str] = []

    def add(self, where: str, message: str) -> None:
        self.items.append(f"{where}: {message}")


def _number(v: Any) -> Optional[float]:
    if isinstance(v, bool) or v is None:
        return None
    try:
        f = float(v)
    except (TypeError, ValueError):
        return None
    return f if f == f and abs(f) != float("inf") else None


def _merge(defaults: Dict[str, Any], raw: Dict[str, Any]) -> Dict[str, Any]:
    out = copy.deepcopy(defaults)
    for k, v in raw.items():
        if isinstance(v, dict) and isinstance(out.get(k), dict):
            out[k] = _merge(out[k], v)
        else:
            out[k] = copy.deepcopy(v)
    return out


def _clock(err: _Errors, where: str, value: Any) -> Optional[int]:
    if not isinstance(value, str) or not _CLOCK.match(value.strip()):
        err.add(where, f"'{value}' is not a time like \"09:20\"")
        return None
    m = S.minute_of(value)
    if not 0 <= m <= S.MINUTES:
        err.add(where, f"{value} is outside the session 09:15 to 15:30")
        return None
    return m


def _conditions(err: _Errors, where: str, value: Any) -> List[str]:
    if value is None:
        return []
    if isinstance(value, str):
        value = [value]
    if not isinstance(value, list):
        err.add(where, "must be a list of conditions")
        return []
    if len(value) > MAX_CONDITIONS:
        err.add(where, f"at most {MAX_CONDITIONS} conditions")
    out = []
    for i, c in enumerate(value):
        try:
            out.append(E.parse(c, "bool").text)
        except E.ExprError as ex:
            err.add(f"{where}[{i + 1}]", f"'{str(c)[:120]}': {ex}")
            out.append(str(c)[:E.MAX_TEXT])     # kept, so the editor shows what was written; a spec with errors never runs
    return out


def _level(err: _Errors, where: str, value: Any, required: bool) -> Optional[Dict[str, str]]:
    if value is None:
        if required:
            err.add(where, "needs { \"long\": expression, \"short\": expression }")
        return None
    if not isinstance(value, dict):
        err.add(where, "must be { \"long\": expression, \"short\": expression }")
        return None
    out = {}
    for side in ("long", "short"):
        if value.get(side) in (None, ""):
            continue
        try:
            out[side] = E.parse(str(value[side]), "num").text
        except E.ExprError as ex:
            err.add(f"{where}.{side}", f"'{str(value[side])[:120]}': {ex}")
            out[side] = str(value[side])[:E.MAX_TEXT]
    extra = set(value) - {"long", "short"}
    if extra:
        err.add(where, f"unknown key(s) {', '.join(sorted(extra))}")
    return out


def _one_of(err: _Errors, where: str, value: Any, kinds: Tuple[str, ...]) -> Optional[Dict[str, Any]]:
    """A {kind: amount} block such as {"premium_points": 20}; exactly one kind."""
    if value is None:
        return None
    if not isinstance(value, dict) or len(value) != 1:
        err.add(where, f"must be one of {', '.join(kinds)}, like {{\"{kinds[0]}\": 20}}, or null")
        return None
    (kind, amount), = value.items()
    if kind not in kinds:
        err.add(where, f"'{kind}' is not one of {', '.join(kinds)}")
        return None
    if kind == "index_level":
        lv = _level(err, f"{where}.index_level", amount, True)
        return {kind: lv} if lv is not None else None
    if kind == "index_expr":                     # one distance for both sides, or {long, short}
        if isinstance(amount, str):
            amount = {"long": amount, "short": amount}
        lv = _level(err, f"{where}.index_expr", amount, True)
        return {kind: lv} if lv is not None else None
    n = _number(amount)
    if n is None or n <= 0:
        err.add(f"{where}.{kind}", "must be a number above 0")
        return None
    if kind == "premium_percent" and n > 1000:
        err.add(f"{where}.{kind}", "must be at most 1000")
    return {kind: n}


def check(raw: Any) -> Tuple[Dict[str, Any], List[str]]:
    """The spec with defaults filled, and every problem found (empty when it can run)."""
    err = _Errors()
    if not isinstance(raw, dict):
        return copy.deepcopy(DEFAULTS), ["spec: must be a JSON object"]
    unknown = set(raw) - _TOP_KEYS
    if unknown:
        err.add("spec", f"unknown key(s) {', '.join(sorted(unknown))}")
    spec = _merge(DEFAULTS, {k: v for k, v in raw.items() if k in _TOP_KEYS})
    spec["version"] = VERSION

    spec["name"] = str(spec.get("name") or "")[:120]
    und = str(spec.get("underlying") or "").strip().upper()
    if und not in UNDERLYINGS:
        err.add("underlying", f"must be one of {', '.join(UNDERLYINGS)}")
    spec["underlying"] = und or None

    tf = _number(spec.get("timeframe"))
    if tf is None or int(tf) != tf or int(tf) not in TIMEFRAMES:
        err.add("timeframe", f"must be one of {', '.join(map(str, TIMEFRAMES))} (minutes)")
    else:
        spec["timeframe"] = int(tf)

    ses = spec["session"]
    first = _clock(err, "session.first_candle", ses.get("first_candle"))
    last = _clock(err, "session.last_entry", ses.get("last_entry"))
    sq = _clock(err, "session.square_off", ses.get("square_off"))
    if None not in (first, last, sq):
        if not first < last:
            err.add("session", "last_entry must be after first_candle")
        if not last < sq:
            err.add("session", "square_off must be after last_entry")
        if sq > S.MINUTES:
            err.add("session.square_off", "must be at or before 15:30")

    spec["day_filter"] = _conditions(err, "day_filter", spec.get("day_filter"))
    setup = spec["setup"] if isinstance(spec.get("setup"), dict) else {}
    spec["setup"] = {"long": _conditions(err, "setup.long", setup.get("long")),
                     "short": _conditions(err, "setup.short", setup.get("short"))}
    if not spec["setup"]["long"] and not spec["setup"]["short"] and not any("setup" in e for e in err.items):
        err.add("setup", "needs conditions for long, short or both; a side with none never trades")

    ent = spec["entry"]
    when = ent.get("when")
    if when not in ENTRY_WHEN:
        err.add("entry.when", f"must be one of {', '.join(ENTRY_WHEN)}")
    if when == "break":
        ent["level"] = _level(err, "entry.level", ent.get("level"), True)
        for side in ("long", "short"):
            if spec["setup"][side] and ent["level"] is not None and side not in ent["level"]:
                err.add("entry.level", f"the {side} side has a setup but no break level")
        vf = ent.get("valid_for", 1)
        if vf != "day":
            n = _number(vf)
            if n is None or int(n) != n or not 1 <= n <= 400:
                err.add("entry.valid_for", "must be a number of candles (1 or more) or \"day\"")
            else:
                ent["valid_for"] = int(n)
    else:
        ent["level"] = None
        ent["valid_for"] = 1

    tr = spec["trade"]
    for side, default in (("long", "CE"), ("short", "PE")):
        v = str(tr.get(side) or default).upper()
        if v not in ("CE", "PE"):
            err.add(f"trade.{side}", "must be CE or PE (the desk only buys options)")
        tr[side] = v
    strike = tr.get("strike") if isinstance(tr.get("strike"), dict) else {}
    rt = strike.get("round_to")
    if rt is None:
        rt = STRIKE_STEP.get(und, 50)
    rtn = _number(rt)
    base = STRIKE_STEP.get(und, 50)
    if rtn is None or rtn <= 0 or int(rtn) != rtn or int(rtn) % base:
        err.add("trade.strike.round_to", f"must be a multiple of {base} for {und or 'this index'}")
    else:
        rt = int(rtn)
    itm = _number(strike.get("itm_steps", 0))
    if itm is None or int(itm) != itm or not -10 <= itm <= 10:
        err.add("trade.strike.itm_steps", "must be a whole number from -10 to 10")
        itm = 0
    tr["strike"] = {"round_to": rt, "itm_steps": int(itm)}
    lots = _number(tr.get("lots"))
    if lots is None or int(lots) != lots or not 1 <= lots <= 100:
        err.add("trade.lots", "must be a whole number from 1 to 100")
    else:
        tr["lots"] = int(lots)

    ex = spec["exit"]
    ex["target"] = _one_of(err, "exit.target", ex.get("target"), TARGET_KINDS)
    ex["stop"] = _one_of(err, "exit.stop", ex.get("stop"), STOP_KINDS)
    ex["trail"] = _one_of(err, "exit.trail", ex.get("trail"), TRAIL_KINDS)
    ew = ex.get("exit_when")
    if ew is not None:
        if not isinstance(ew, dict):
            err.add("exit.exit_when", "must be { \"long\": [conditions], \"short\": [conditions] } or null")
            ex["exit_when"] = None
        else:
            ex["exit_when"] = {"long": _conditions(err, "exit.exit_when.long", ew.get("long")),
                               "short": _conditions(err, "exit.exit_when.short", ew.get("short"))}
    mm = ex.get("max_minutes")
    if mm is not None:
        n = _number(mm)
        if n is None or int(n) != n or not 1 <= n <= 375:
            err.add("exit.max_minutes", "must be minutes from 1 to 375, or null")
        else:
            ex["max_minutes"] = int(n)
    extra = set(ex) - {"target", "stop", "trail", "exit_when", "max_minutes"}
    if extra:
        err.add("exit", f"unknown key(s) {', '.join(sorted(extra))}")

    lim = spec["limits"]
    lim["one_at_a_time"] = bool(lim.get("one_at_a_time", True))
    for key, lo, hi in (("max_trades_per_day", 1, 200), ("max_losses_per_day", 1, 200)):
        v = lim.get(key)
        if v is not None:
            n = _number(v)
            if n is None or int(n) != n or not lo <= n <= hi:
                err.add(f"limits.{key}", f"must be a whole number from {lo} to {hi}, or null")
            else:
                lim[key] = int(n)
    for key in ("day_loss", "day_profit"):
        v = lim.get(key)
        if v is not None:
            n = _number(v)
            if n is None or n <= 0:
                err.add(f"limits.{key}", "must be rupees above 0, or null")
            else:
                lim[key] = n

    cap = _number(spec.get("capital"))
    if cap is None or cap <= 0 or cap > 1e9:
        err.add("capital", "must be rupees above 0")
    else:
        spec["capital"] = cap
    costs = spec["costs"] if isinstance(spec.get("costs"), dict) else {}
    slip = _number(costs.get("slippage_percent", 0))
    if slip is None or not 0 <= slip <= 20:
        err.add("costs.slippage_percent", "must be from 0 to 20")
        slip = 0.0
    spec["costs"] = {"charges": bool(costs.get("charges", True)), "slippage_percent": slip}
    return spec, err.items


def lot_size(underlying: str) -> int:
    return LOT_SIZE.get(str(underlying).upper(), 1)


# --- plain words ----------------------------------------------------------------------------------

def _amount(block: Optional[Dict[str, Any]], side: str) -> str:
    if not block:
        return "none"
    (kind, v), = block.items()
    if kind == "premium_points":
        return f"{v:g} premium points"
    if kind == "premium_percent":
        return f"{v:g}% of the premium"
    if kind == "index_points":
        return f"{v:g} index points"
    if kind == "index_level":
        return f"the index at {v.get(side, '?')} (fixed when the setup candle closes)"
    if kind == "index_expr":
        return f"{v.get(side, '?')} index points (worked out when the setup candle closes)"
    return str(block)


def describe(spec: Dict[str, Any]) -> List[str]:
    """The spec read back as short English sentences, in the order a trade happens."""
    und, tf = spec.get("underlying") or "?", spec.get("timeframe")
    ses, ent, tr, ex, lim = spec["session"], spec["entry"], spec["trade"], spec["exit"], spec["limits"]
    out = [f"{und} {tf}-minute candles built from 1-minute bars from 09:15. The first candle the rules look at "
           f"is the {ses['first_candle']} candle; no candle before it is ever c0, c1 or any other."]
    if spec["day_filter"]:
        out.append("Only on days and candles where " + " and ".join(spec["day_filter"]) + ".")
    for side in ("long", "short"):
        conds = spec["setup"][side]
        opt = tr[side]
        if not conds:
            out.append(f"No {opt} trades (the {side} side has no conditions).")
            continue
        text = f"Buy a {opt} when a candle closes with " + " and ".join(conds)
        if ent["when"] == "next_open":
            text += ", at the open of the next candle (the option's 1-minute open, else its last close)."
        elif ent["when"] == "close":
            text += ", at that candle's close."
        else:
            vf = ent.get("valid_for")
            live = "until the last entry time" if vf == "day" else f"for {vf} candle{'s' if vf != 1 else ''}"
            text += (f", when the index then trades beyond {ent['level'].get(side, '?')} (fixed at that close, "
                     f"live {live}), at the option's close in that minute.")
        out.append(text)
    if spec["setup"]["long"] and spec["setup"]["short"] and ent["when"] != "break":
        out.append("A candle where both sides hold is skipped.")
    if spec["setup"]["long"] and spec["setup"]["short"] and ent["when"] == "break":
        out.append("When both sides are live, the first break is taken; if both break in the same minute, the side "
                   "the index closed further beyond.")
    st = tr["strike"]
    itm = st["itm_steps"]
    where = ("at the money" if itm == 0 else f"{abs(itm)} step{'s' if abs(itm) != 1 else ''} "
             f"{'in' if itm > 0 else 'out of'} the money")
    lots = tr["lots"]
    units = lots * lot_size(und)
    out.append(f"Strike: the index at entry rounded to the nearest {st['round_to']}, {where}, nearest weekly "
               f"expiry. {lots} lot{'s' if lots != 1 else ''} = {units} units.")
    out.append(f"Target: {_amount(ex['target'], 'long')}." if ex["target"] else "No target.")
    if ex["stop"]:
        (kind, _), = ex["stop"].items()
        if kind == "index_level":
            out.append(f"Stop: for a {tr['long']}, {_amount(ex['stop'], 'long')}; for a {tr['short']}, "
                       f"{_amount(ex['stop'], 'short')}. Sold at that minute's option close.")
        else:
            out.append(f"Stop: {_amount(ex['stop'], 'long')} against the trade.")
    else:
        out.append("No stop: only the target, an exit rule or the square-off ends a trade.")
    if ex["trail"]:
        (tkind, tval), = ex["trail"].items()
        if tkind == "index_expr" and tval.get("long") != tval.get("short"):
            out.append(f"Trailing stop: for a {tr['long']}, {_amount(ex['trail'], 'long')}; for a {tr['short']}, "
                       f"{_amount(ex['trail'], 'short')}; behind the best price since entry, and it only tightens.")
        else:
            side_ = "long" if tkind != "index_expr" or "long" in tval else "short"
            out.append(f"Trailing stop: {_amount(ex['trail'], side_)} behind the best price since entry; it only "
                       "tightens.")
    if ex["exit_when"]:
        for side in ("long", "short"):
            if ex["exit_when"][side]:
                out.append(f"Exit a {tr[side]} at a candle close where " + " and ".join(ex["exit_when"][side]) + ".")
    if ex["max_minutes"]:
        out.append(f"Exit after {ex['max_minutes']} minutes in the trade.")
    if ex["target"] and ex["stop"]:
        out.append("Target and stop in the same minute counts as the stop.")
    out.append(f"No new trade after {ses['last_entry']}; anything open is sold at the option's close of the "
               f"minute before {ses['square_off']}.")
    limits = []
    if lim["one_at_a_time"]:
        limits.append("one trade at a time (a setup while a trade is open is skipped)")
    if lim["max_trades_per_day"]:
        limits.append(f"at most {lim['max_trades_per_day']} trades a day")
    if lim["max_losses_per_day"]:
        limits.append(f"the day ends after {lim['max_losses_per_day']} losing trades")
    if lim["day_loss"]:
        limits.append(f"the day ends at a loss of ₹{lim['day_loss']:,.0f}")
    if lim["day_profit"]:
        limits.append(f"the day ends at a profit of ₹{lim['day_profit']:,.0f}")
    if limits:
        out.append("Limits: " + "; ".join(limits) + ".")
    costs = spec["costs"]
    c = "brokerage and statutory charges counted" if costs["charges"] else "no charges counted"
    if costs["slippage_percent"]:
        c += f", {costs['slippage_percent']:g}% slippage on every fill"
    out.append(f"Account: ₹{spec['capital']:,.0f} to start; {c}.")
    return out
