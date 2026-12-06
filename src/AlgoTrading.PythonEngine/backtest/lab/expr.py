"""
backtest/lab/expr.py

The condition language of the Strategy Lab (docs/modules/strategy_lab.md, section 3).

An expression is parsed with `ast.parse(mode="eval")` and every node is checked against a whitelist before
anything is computed; nothing is ever passed to eval() or exec(). The checked tree is then evaluated over all
signal candles at once (numpy), so a condition costs the same whether the run is one month or six years.

Values are float arrays. A true/false value is 1.0 / 0.0, and NaN means "not known yet" (an EMA before its
period, `orb(15)` before 09:30, a missing bar). `and`, `or` and `not` follow three-valued logic (false and
unknown is false; true or unknown is true; not unknown is unknown), and a condition holds only where it is known
to be true, so "not known" never turns into "true" through a `not`.
"""

from __future__ import annotations

import ast
import difflib
import re
from dataclasses import dataclass, field
from typing import Callable, Dict, List, Optional, Sequence, Tuple

import numpy as np

from backtest.lab import series as S

MAX_TEXT = 600
MAX_NODES = 300
MAX_CANDLES_BACK = 60
MAX_PERIOD = 500

CANDLE_FIELDS = ("open", "high", "low", "close", "body", "range", "mid", "upper_wick", "lower_wick", "green", "red")
BOOL_FIELDS = {"green", "red"}
DAY_FIELDS = ("open", "high", "low")
PREV_DAY_FIELDS = ("open", "high", "low", "close", "range")
RANGE_FIELDS = ("high", "low", "range")
PLAIN_NAMES = ("time", "weekday", "is_expiry", "days_to_expiry", "gap", "gap_percent", "true", "false",
               "True", "False")
FUNCTIONS = tuple(S.INDICATORS) + ("adr", "orb", "window", "cross_above", "cross_below", "abs", "min", "max")
_CANDLE = re.compile(r"^c(\d{1,2})$")


class ExprError(ValueError):
    """A condition that cannot be read; the message says where and what to write instead."""


def _suggest(name: str, choices: Sequence[str]) -> str:
    near = difflib.get_close_matches(name, list(choices), n=1, cutoff=0.6)
    return f"; did you mean '{near[0]}'?" if near else ""


# --- the checked tree -----------------------------------------------------------------------------

@dataclass
class Node:
    kind: str                       # "num" or "bool"
    lookback: int                   # the furthest cN it reads (-1: no candle fields), for the same-day rule
    fn: Callable[["Context"], np.ndarray]
    uses_time_window: Tuple[int, ...] = ()

    def __call__(self, ctx: "Context") -> np.ndarray:
        return self.fn(ctx)


def _known(a: np.ndarray) -> np.ndarray:
    return np.isfinite(a)


def _bool(mask: np.ndarray, known: np.ndarray) -> np.ndarray:
    out = np.where(mask, 1.0, 0.0)
    out[~known] = np.nan
    return out


def _and(a: np.ndarray, b: np.ndarray) -> np.ndarray:
    out = np.full(a.shape, np.nan)
    out[(a == 1.0) & (b == 1.0)] = 1.0
    out[(a == 0.0) | (b == 0.0)] = 0.0
    return out


def _or(a: np.ndarray, b: np.ndarray) -> np.ndarray:
    out = np.full(a.shape, np.nan)
    out[(a == 0.0) & (b == 0.0)] = 0.0
    out[(a == 1.0) | (b == 1.0)] = 1.0
    return out


_COMPARE = {
    ast.Gt: np.greater, ast.GtE: np.greater_equal, ast.Lt: np.less, ast.LtE: np.less_equal,
    ast.Eq: np.equal, ast.NotEq: np.not_equal,
}
_ARITH = {ast.Add: np.add, ast.Sub: np.subtract, ast.Mult: np.multiply, ast.Div: np.divide}


class Context:
    """What an expression can read, over every candle of a Candles set."""

    def __init__(self, candles: S.Candles):
        self.cd = candles
        self._memo: Dict[Tuple, np.ndarray] = {}

    def memo(self, key: Tuple, make: Callable[[], np.ndarray]) -> np.ndarray:
        if key not in self._memo:
            with np.errstate(all="ignore"):
                self._memo[key] = np.asarray(make(), dtype=float)
        return self._memo[key]

    def candle_field(self, n: int, name: str) -> np.ndarray:
        def make():
            cd = self.cd
            o, h, l, c = cd.O, cd.H, cd.L, cd.C
            base = {
                "open": o, "high": h, "low": l, "close": c, "body": np.abs(c - o), "range": h - l,
                "mid": (h + l) / 2.0, "upper_wick": h - np.fmax(o, c), "lower_wick": np.fmin(o, c) - l,
                "green": _bool(c > o, _known(c) & _known(o)), "red": _bool(c < o, _known(c) & _known(o)),
            }[name]
            return S.shift(np.asarray(base, dtype=float), n)
        return self.memo(("c", n, name), make)

    def indicator(self, name: str, args: Tuple, ago: int) -> np.ndarray:
        return self.memo(("i", name, args, ago), lambda: S.shift(S.indicator(self.cd, name, args), ago))

    def day(self, name: str) -> np.ndarray:
        def make():
            if name == "open":
                return self.cd.per_candle(self.cd.day_values()["open"])
            return self.cd.day_so_far(name)
        return self.memo(("day", name), make)

    def prev_day(self, name: str) -> np.ndarray:
        return self.memo(("prev", name), lambda: self.cd.prev_day(name))

    def adr(self, n: int) -> np.ndarray:
        return self.memo(("adr", n), lambda: self.cd.adr(n))

    def window(self, start: int, end: int, name: str) -> np.ndarray:
        return self.memo(("win", start, end, name), lambda: self.cd.window(start, end, name))

    def plain(self, name: str) -> np.ndarray:
        def make():
            cd = self.cd
            if name == "time":
                return cd.close_clock.astype(float)
            if name in ("true", "True"):
                return np.ones(cd.N)
            if name in ("false", "False"):
                return np.zeros(cd.N)
            if name == "weekday":
                import datetime as _dt
                wd = np.array([_dt.date.fromisoformat(d.date).weekday() for d in cd.days], dtype=float)
                return cd.per_candle(wd)
            if name in ("is_expiry", "days_to_expiry"):
                import datetime as _dt
                vals = []
                for d in cd.days:
                    if not d.expiry:
                        vals.append(np.nan)
                        continue
                    gap = (_dt.date.fromisoformat(d.expiry) - _dt.date.fromisoformat(d.date)).days
                    vals.append((1.0 if gap == 0 else 0.0) if name == "is_expiry" else float(gap))
                return cd.per_candle(np.array(vals, dtype=float))
            if name in ("gap", "gap_percent"):
                dv = cd.day_values()
                prev_close = np.full(len(cd.days), np.nan)
                prev_close[1:] = dv["close"][:-1]
                g = dv["open"] - prev_close
                return cd.per_candle(g if name == "gap" else 100.0 * g / prev_close)
            raise KeyError(name)
        return self.memo(("plain", name), make)


# --- checking: ast -> Node ------------------------------------------------------------------------

class _Checker:
    def __init__(self, text: str):
        self.text = text
        self.nodes = 0

    def fail(self, node: Optional[ast.AST], message: str) -> None:
        where = f" (at column {node.col_offset + 1})" if node is not None and hasattr(node, "col_offset") else ""
        raise ExprError(f"{message}{where}")

    def int_arg(self, node: ast.AST, what: str, lo: int, hi: int) -> int:
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, ast.USub) and isinstance(node.operand, ast.Constant):
            self.fail(node, f"{what} cannot be negative")
        if not (isinstance(node, ast.Constant) and isinstance(node.value, (int, float))
                and not isinstance(node.value, bool)):
            self.fail(node, f"{what} must be a plain number")
        v = node.value
        if float(v) != int(v):
            self.fail(node, f"{what} must be a whole number")
        v = int(v)
        if not lo <= v <= hi:
            self.fail(node, f"{what} must be between {lo} and {hi}")
        return v

    def num_arg(self, node: ast.AST, what: str) -> float:
        neg = False
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, ast.USub):
            neg, node = True, node.operand
        if not (isinstance(node, ast.Constant) and isinstance(node.value, (int, float))
                and not isinstance(node.value, bool)):
            self.fail(node, f"{what} must be a plain number")
        v = float(node.value)
        v = -v if neg else v
        if not 0 < v <= 50:
            self.fail(node, f"{what} must be above 0 and at most 50")
        return v

    def clock_arg(self, node: ast.AST) -> int:
        if not (isinstance(node, ast.Constant) and isinstance(node.value, str)):
            self.fail(node, 'window() takes two times in quotes, like window("09:20", "09:30")')
        if not re.fullmatch(r"\d{1,2}:\d{2}", node.value.strip()):
            self.fail(node, f"'{node.value}' is not a time like \"09:20\"")
        m = S.minute_of(node.value)
        if not 0 <= m <= S.MINUTES:
            self.fail(node, f"'{node.value}' is outside the session 09:15 to 15:30")
        return m

    def check(self, node: ast.AST) -> Node:
        self.nodes += 1
        if self.nodes > MAX_NODES:
            self.fail(None, f"the condition is too long (more than {MAX_NODES} parts); split it into several")
        method = getattr(self, "visit_" + type(node).__name__, None)
        if method is None:
            self.fail(node, f"'{ast.unparse(node) if hasattr(ast, 'unparse') else type(node).__name__}' is not "
                            "allowed in a condition")
        return method(node)

    # literals and names

    def visit_Constant(self, node: ast.Constant) -> Node:
        v = node.value
        if isinstance(v, bool):
            f = float(v)
            return Node("bool", -1, lambda ctx: np.full(ctx.cd.N, f))
        if isinstance(v, (int, float)):
            f = float(v)
            return Node("num", -1, lambda ctx: np.full(ctx.cd.N, f))
        if isinstance(v, str):
            self.fail(node, f"text \"{v}\" is only allowed inside window(\"09:20\", \"09:30\")")
        self.fail(node, f"{v!r} is not a number")

    def visit_Name(self, node: ast.Name) -> Node:
        name = node.id
        if _CANDLE.match(name):
            self.fail(node, f"'{name}' needs a field, like {name}.close (fields: {', '.join(CANDLE_FIELDS)})")
        if name in ("day", "prev_day"):
            fields = DAY_FIELDS if name == "day" else PREV_DAY_FIELDS
            self.fail(node, f"'{name}' needs a field, like {name}.{fields[0]}")
        if name in FUNCTIONS:
            self.fail(node, f"'{name}' is a function; write it with brackets, like {name}(14)")
        if name not in PLAIN_NAMES:
            self.fail(node, f"unknown name '{name}'"
                            + _suggest(name, list(PLAIN_NAMES) + list(FUNCTIONS) + ["c0", "c1", "day", "prev_day"]))
        kind = "bool" if name in ("is_expiry", "true", "false", "True", "False") else "num"
        return Node(kind, -1, lambda ctx: ctx.plain(name))

    def visit_Attribute(self, node: ast.Attribute) -> Node:
        attr = node.attr
        base = node.value
        if isinstance(base, ast.Name):
            m = _CANDLE.match(base.id)
            if m:
                n = int(m.group(1))
                if n > MAX_CANDLES_BACK:
                    self.fail(node, f"c{n} is too far back (at most c{MAX_CANDLES_BACK})")
                if attr not in CANDLE_FIELDS:
                    self.fail(node, f"a candle has no '{attr}'" + _suggest(attr, CANDLE_FIELDS)
                              + f" (fields: {', '.join(CANDLE_FIELDS)})")
                kind = "bool" if attr in BOOL_FIELDS else "num"
                return Node(kind, n, lambda ctx: ctx.candle_field(n, attr))
            if base.id == "day":
                if attr not in DAY_FIELDS:
                    self.fail(node, f"day has no '{attr}'" + _suggest(attr, DAY_FIELDS)
                              + " (day.open, day.high, day.low; for the latest close write c0.close)")
                return Node("num", -1, lambda ctx: ctx.day(attr))
            if base.id == "prev_day":
                if attr not in PREV_DAY_FIELDS:
                    self.fail(node, f"prev_day has no '{attr}'" + _suggest(attr, PREV_DAY_FIELDS))
                return Node("num", -1, lambda ctx: ctx.prev_day(attr))
            self.fail(node, f"unknown name '{base.id}'" + _suggest(base.id, ["day", "prev_day", "c0", "c1"]))
        if isinstance(base, ast.Call) and isinstance(base.func, ast.Name) and base.func.id in ("orb", "window"):
            if attr not in RANGE_FIELDS:
                self.fail(node, f"{base.func.id}() has no '{attr}'" + _suggest(attr, RANGE_FIELDS)
                          + " (.high, .low, .range)")
            if base.keywords:
                self.fail(base, f"{base.func.id}() takes no named arguments")
            if base.func.id == "orb":
                if len(base.args) != 1:
                    self.fail(base, "orb() takes the minutes from 09:15, like orb(15)")
                minutes = self.int_arg(base.args[0], "orb minutes", 1, S.MINUTES)
                start, end = 0, minutes
            else:
                if len(base.args) != 2:
                    self.fail(base, 'window() takes two times, like window("09:20", "09:30")')
                start, end = self.clock_arg(base.args[0]), self.clock_arg(base.args[1])
                if end <= start:
                    self.fail(base, "the window's end must be after its start")
            self.nodes += len(base.args) + 1
            return Node("num", -1, lambda ctx: ctx.window(start, end, attr), (end,))
        if isinstance(base, ast.Call) and isinstance(base.func, ast.Name):
            self.fail(node, f"{base.func.id}() has no fields; only orb() and window() have .high, .low and .range")
        self.fail(node, "only c0.close, day.open, prev_day.high, orb(15).high and window(...).low style fields "
                        "are allowed")

    # operators

    def visit_BoolOp(self, node: ast.BoolOp) -> Node:
        parts = [self.check(v) for v in node.values]
        for p, v in zip(parts, node.values):
            if p.kind != "bool":
                self.fail(v, f"'{ast.unparse(v)}' is a number; 'and' / 'or' join true/false conditions")
        join = _and if isinstance(node.op, ast.And) else _or

        def fn(ctx, parts=parts):
            out = parts[0](ctx)
            for p in parts[1:]:
                out = join(out, p(ctx))
            return out
        return Node("bool", max(p.lookback for p in parts), fn)

    def visit_UnaryOp(self, node: ast.UnaryOp) -> Node:
        inner = self.check(node.operand)
        if isinstance(node.op, ast.Not):
            if inner.kind != "bool":
                self.fail(node, "'not' needs a true/false condition after it")
            return Node("bool", inner.lookback, lambda ctx: 1.0 - inner(ctx))
        if isinstance(node.op, (ast.USub, ast.UAdd)):
            sign = -1.0 if isinstance(node.op, ast.USub) else 1.0
            return Node("num", inner.lookback, lambda ctx: sign * inner(ctx))
        self.fail(node, "only 'not', '-' and '+' may stand before a value")

    def visit_BinOp(self, node: ast.BinOp) -> Node:
        op = _ARITH.get(type(node.op))
        if op is None:
            self.fail(node, "only + - * / are allowed between numbers")
        a, b = self.check(node.left), self.check(node.right)

        def fn(ctx):
            with np.errstate(all="ignore"):
                out = op(a(ctx), b(ctx))
            out[~np.isfinite(out)] = np.nan
            return out
        return Node("num", max(a.lookback, b.lookback), fn)

    def visit_Compare(self, node: ast.Compare) -> Node:
        items = [self.check(node.left)] + [self.check(c) for c in node.comparators]
        ops = []
        for o in node.ops:
            f = _COMPARE.get(type(o))
            if f is None:
                self.fail(node, "only > >= < <= == != compare values")
            ops.append(f)

        def fn(ctx):
            vals = [i(ctx) for i in items]
            out = None
            for f, x, y in zip(ops, vals, vals[1:]):
                with np.errstate(all="ignore"):
                    part = _bool(f(x, y), _known(x) & _known(y))
                out = part if out is None else _and(out, part)
            return out
        return Node("bool", max(i.lookback for i in items), fn)

    def visit_IfExp(self, node: ast.IfExp) -> Node:
        self.fail(node, "'x if y else z' is not allowed; write two conditions instead")

    # calls

    def visit_Call(self, node: ast.Call) -> Node:
        if not isinstance(node.func, ast.Name):
            self.fail(node, "only the listed functions can be called, like ema(20) or cross_above(a, b)")
        name = node.func.id
        if name in ("orb", "window"):
            self.fail(node, f"{name}() needs a field: {name}(...).high, .low or .range")
        if name in S.INDICATORS:
            lo, hi, _ = S.INDICATORS[name]
            ago = 0
            for kw in node.keywords:
                if kw.arg != "ago":
                    self.fail(node, f"{name}() takes only ago=n as a named argument")
                ago = self.int_arg(kw.value, "ago", 0, MAX_CANDLES_BACK)
            if not lo <= len(node.args) <= hi:
                want = f"{lo}" if lo == hi else f"{lo} to {hi}"
                self.fail(node, f"{name}() takes {want} number(s), got {len(node.args)}")
            args: List = []
            for i, a in enumerate(node.args):
                is_mult = (name.startswith(("supertrend", "bb_")) and i == 1)
                args.append(self.num_arg(a, f"{name}() multiplier") if is_mult
                            else self.int_arg(a, f"{name}() period", 1, MAX_PERIOD))
            self.nodes += len(node.args) + len(node.keywords)
            targs = tuple(args)
            kind = "num"
            return Node(kind, -1, lambda ctx: ctx.indicator(name, targs, ago))
        if node.keywords:
            self.fail(node, f"{name}() takes no named arguments")
        if name == "adr":
            if len(node.args) != 1:
                self.fail(node, "adr() takes the number of days, like adr(10)")
            n = self.int_arg(node.args[0], "adr days", 1, 250)
            self.nodes += 1
            return Node("num", -1, lambda ctx: ctx.adr(n))
        if name in ("cross_above", "cross_below"):
            if len(node.args) != 2:
                self.fail(node, f"{name}() takes two values, like {name}(c0.close, ema(20))")
            a, b = self.check(node.args[0]), self.check(node.args[1])
            for p, v in ((a, node.args[0]), (b, node.args[1])):
                if p.kind != "num":
                    self.fail(v, f"{name}() compares two numbers")
            up = name == "cross_above"

            def fn(ctx):
                x, y = a(ctx), b(ctx)
                px, py = S.shift(x, 1), S.shift(y, 1)
                with np.errstate(all="ignore"):
                    now = (x > y) if up else (x < y)
                    before = (px <= py) if up else (px >= py)
                return _bool(now & before, _known(x) & _known(y) & _known(px) & _known(py))
            look = max(a.lookback, b.lookback)
            return Node("bool", look + 1 if look >= 0 else -1, fn)
        if name == "abs":
            if len(node.args) != 1:
                self.fail(node, "abs() takes one value")
            a = self.check(node.args[0])
            return Node("num", a.lookback, lambda ctx: np.abs(a(ctx)))
        if name in ("min", "max"):
            if len(node.args) < 2:
                self.fail(node, f"{name}() takes two or more values")
            parts = [self.check(x) for x in node.args]
            red = np.fmin if name == "min" else np.fmax

            def fn(ctx, parts=parts):
                vals = [p(ctx) for p in parts]
                out = vals[0].copy()
                bad = ~np.isfinite(out)
                for v in vals[1:]:
                    out = red(out, v)
                    bad |= ~np.isfinite(v)
                out[bad] = np.nan          # min of a known and an unknown value is unknown
                return out
            return Node("num", max(p.lookback for p in parts), fn)
        self.fail(node, f"unknown function '{name}'" + _suggest(name, FUNCTIONS))


@dataclass
class Expr:
    text: str
    node: Node
    kind: str
    lookback: int
    windows: Tuple[int, ...] = field(default_factory=tuple)

    def values(self, ctx: Context) -> np.ndarray:
        out = self.node(ctx)
        return np.broadcast_to(out, (ctx.cd.N,)).astype(float)

    def holds(self, ctx: Context) -> np.ndarray:
        """Where the condition is known to be true."""
        return self.values(ctx) == 1.0


def _collect_windows(node: Node) -> Tuple[int, ...]:
    return node.uses_time_window


def parse(text: str, want: str = "bool") -> Expr:
    """Check one expression. `want` is "bool" for a condition or "num" for a level or a distance."""
    if not isinstance(text, str):
        raise ExprError("a condition must be text")
    src = text.strip()
    if not src:
        raise ExprError("the condition is empty")
    if len(src) > MAX_TEXT:
        raise ExprError(f"the condition is longer than {MAX_TEXT} characters")
    if "__" in src:
        raise ExprError("'__' is not allowed in a condition")
    if "\x00" in src:
        raise ExprError("the condition contains a null character")
    try:
        tree = ast.parse(src, mode="eval")
    except (RecursionError, MemoryError):
        raise ExprError("the condition is nested too deeply") from None
    except SyntaxError as ex:
        hint = ""
        if re.search(r"(?<![<>=!])=(?!=)", src):
            hint = "; to compare, write == (two equals signs)"
        elif "&&" in src or "||" in src:
            hint = "; write 'and' / 'or' instead of && / ||"
        raise ExprError(f"cannot read '{src}': {ex.msg} at column {ex.offset or 0}{hint}") from None
    checker = _Checker(src)
    node = checker.check(tree.body)
    if want == "bool" and node.kind != "bool":
        raise ExprError(f"'{src}' is a number, not a true/false condition; compare it, like {src} > 0")
    if want == "num" and node.kind != "num":
        raise ExprError(f"'{src}' is a true/false condition where a number (a price level or a distance) is needed")
    return Expr(src, node, node.kind, node.lookback, _collect_windows(node))


def names_used(text: str) -> List[str]:
    """Indicator and function names an expression calls, for the plain-words description."""
    try:
        tree = ast.parse(text.strip(), mode="eval")
    except SyntaxError:
        return []
    return sorted({n.func.id for n in ast.walk(tree) if isinstance(n, ast.Call) and isinstance(n.func, ast.Name)})
