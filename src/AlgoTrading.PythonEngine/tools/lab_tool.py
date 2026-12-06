"""
tools/lab_tool.py

The Strategy Lab's helper for the API (Services/Lab/LabTool.cs): one JSON object in on stdin, one JSON answer
out on stdout, exit code 0. A failure exits non-zero with the reason on stderr.

    lab_tool.py check   {"spec": {...}}                -> {"ok", "spec", "words", "errors"}
    lab_tool.py parse   {"text": "..."}                -> {"spec"|null, "words", "assumptions", "errors"}
    lab_tool.py chart   {"spec": {...}, "trade": {...}} -> {"day", "side", "strike", "index": [...], "option": [...]}

check and chart never call out of the box; parse asks the desk's language model (core/llm.py).
"""

from __future__ import annotations

import json
import os
import sys

ENGINE_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, ENGINE_DIR)

MAX_STDIN = 2_000_000


def _read() -> dict:
    raw = sys.stdin.read(MAX_STDIN + 1)
    if len(raw) > MAX_STDIN:
        raise ValueError("the input is larger than 2 MB")
    data = json.loads(raw or "{}")
    if not isinstance(data, dict):
        raise ValueError("the input must be one JSON object")
    return data


def cmd_check(data: dict) -> dict:
    from backtest.lab.spec import check, describe
    spec, errors = check(data.get("spec"))
    return {"ok": not errors, "spec": spec, "words": describe(spec) if not errors else [], "errors": errors}


def cmd_parse(data: dict) -> dict:
    from backtest.lab.parse import parse_text
    return parse_text(str(data.get("text") or ""))


def _bars(a, step: int = 1):
    from backtest.lab.series import clock
    import numpy as np
    out = []
    for m in range(0, a.shape[0], step):
        row = a[m]
        if np.isfinite(row).all():
            out.append([clock(m), *(round(float(x), 2) for x in row)])
    return out


def cmd_chart(data: dict) -> dict:
    from backtest.lab.data import DbSource
    from backtest.lab.spec import check
    spec, errors = check(data.get("spec"))
    if errors:
        raise ValueError("the run's spec has errors: " + "; ".join(errors))
    trade = data.get("trade") or {}
    day = str(trade.get("day") or "")
    side = str(trade.get("side") or "").upper()
    if len(day) != 10 or side not in ("CE", "PE"):
        raise ValueError("the trade needs a day (YYYY-MM-DD) and a side (CE or PE)")
    strike = float(trade.get("strike"))
    source = DbSource(spec["underlying"])
    idx, opt = source.day_bars(day, 0 if side == "CE" else 1, strike)
    return {"day": day, "side": side, "strike": int(strike), "underlying": spec["underlying"],
            "timeframe": spec["timeframe"], "index": _bars(idx), "option": _bars(opt) if opt is not None else [],
            "entry": _mark(trade.get("entry_time"), trade.get("entry")),
            "exit": _mark(trade.get("exit_time"), trade.get("exit")),
            "target": trade.get("target"), "stop": trade.get("stop"), "trade": trade}


def _mark(t, price):
    try:
        return {"t": str(t), "price": float(price)} if t and price is not None else None
    except (TypeError, ValueError):
        return None


COMMANDS = {"check": cmd_check, "parse": cmd_parse, "chart": cmd_chart}


def main(argv=None) -> int:
    argv = sys.argv[1:] if argv is None else argv
    if len(argv) != 1 or argv[0] not in COMMANDS:
        print(f"usage: lab_tool.py <{'|'.join(COMMANDS)}> < input.json", file=sys.stderr)
        return 2
    try:
        answer = COMMANDS[argv[0]](_read())
    except Exception as ex:  # the reason goes to the API, which shows it; never a traceback with data in it
        print(f"{argv[0]} failed: {type(ex).__name__}: {ex}", file=sys.stderr)
        return 1
    sys.stdout.write(json.dumps(answer, ensure_ascii=False, allow_nan=False, default=str))
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
