"""
Inside the box: runs a notebook's cells from the top in one fresh Python, and sends back what each one made.

It talks to the host over the pipe it was started with, one JSON line at a time:

  host -> box   {"cells": [{"id", "source"}, ...]}, then an answer to each request: a JSON line saying how many bytes
                of numbers follow, and those bytes
  box -> host   {"t": "start"|"out"|"end"|"need"|"done", ...}

What a cell prints is kept apart from that pipe, so no print can be read as a message.
"""

from __future__ import annotations

import ast
import io
import json
import os
import re
import sys
import time
import traceback
from typing import Any, Dict, List, Optional

import numpy as np
import pandas as pd

from fno import Candles, Fno, NotebookError

MAX_TEXT = 20_000
MAX_ROWS = 50
MAX_COLUMNS = 20


class Pipe:
    """The box's two ends of the host's pipe."""

    def __init__(self, reader, writer):
        self._reader, self._writer = reader, writer

    def send(self, message: Dict[str, Any]) -> None:
        self._writer.write(json.dumps(message, ensure_ascii=True, allow_nan=False).encode("ascii") + b"\n")
        self._writer.flush()

    def line(self) -> Dict[str, Any]:
        raw = self._reader.readline()
        if not raw:
            os._exit(3)          # the host is gone: nobody is waiting for this run
        return json.loads(raw)

    def ask(self, kind: str, args: Dict[str, Any]) -> Dict[str, Any]:
        self.send({"t": "need", "kind": kind, "args": args})
        head = self.line()
        if "error" in head:
            return head
        body = self._reader.read(head["bytes"])
        out, at = {"columns": {}, "note": head.get("note", ""), "contracts": head.get("contracts")}, 0
        for name, dtype, count in head["arrays"]:
            size = np.dtype(dtype).itemsize * count
            values = np.frombuffer(body[at:at + size], dtype=dtype).copy()
            at += size
            if name in ("ts", "expected", "contract"):
                out[name] = values
            else:
                out["columns"][name] = values
        return out


class Printed(io.TextIOBase):
    """What a cell prints, up to a page or so."""

    def __init__(self):
        self.text, self.cut = "", False

    def writable(self) -> bool:
        return True

    def write(self, text: str) -> int:
        room = MAX_TEXT - len(self.text)
        self.text += text[:room]
        self.cut = self.cut or len(text) > room
        return len(text)

    def take(self) -> str:
        text, self.text = self.text, ""
        return text


def plain(value: Any) -> Any:
    """A table's cell as JSON carries it: numbers stay numbers, the rest is words."""
    if value is None or value is pd.NaT:
        return None
    if isinstance(value, (bool, np.bool_)):
        return "True" if value else "False"
    if isinstance(value, (int, np.integer)):
        return int(value)
    if isinstance(value, (float, np.floating)):
        return round(float(value), 6) if np.isfinite(value) else None
    if isinstance(value, pd.Timestamp):
        return f"{value:%-d %b %Y}" if value.hour == value.minute == 0 else f"{value:%-d %b %Y %H:%M}"
    return str(value)[:200]


def table(frame: pd.DataFrame) -> Dict[str, Any]:
    names = [str(n) if n is not None else "" for n in frame.index.names]
    shown = frame.iloc[:MAX_ROWS, :MAX_COLUMNS]
    rows = []
    for at, values in zip(shown.index, shown.itertuples(index=False, name=None)):
        at = at if isinstance(at, tuple) else (at,)
        rows.append([*map(plain, at), *map(plain, values)])
    return {"k": "table", "columns": [*names, *map(str, shown.columns)], "index": len(names), "rows": rows,
            "total": len(frame), "wide": len(frame.columns)}


def shown_value(value: Any) -> Optional[Dict[str, Any]]:
    """The last line of a cell, as Jupyter shows it."""
    if value is None:
        return None
    if isinstance(value, pd.DataFrame):
        return table(value)
    if isinstance(value, pd.Series):
        return table(value.to_frame(value.name if value.name is not None else "value"))
    if isinstance(value, list) and value and all(isinstance(v, Candles) for v in value):
        return {"k": "text", "text": f"{len(value):,} days, {value[0].date} to {value[-1].date}"}
    text = value if isinstance(value, str) else str(value) if isinstance(value, (np.generic,)) else repr(value)
    return {"k": "text", "text": text[:MAX_TEXT], "cut": len(text) > MAX_TEXT}


def what_went_wrong(error: BaseException, number: int) -> Dict[str, Any]:
    """The error in the reader's terms: the line of the cell, and what Python said about it."""
    if isinstance(error, SyntaxError):
        return {"k": "error", "line": error.lineno, "text": f"Python cannot read this line: {error.msg}."}
    line, cell = None, None
    for frame in traceback.extract_tb(error.__traceback__):
        found = re.fullmatch(r"cell (\d+)", frame.filename)
        if found:
            line, cell = frame.lineno, int(found.group(1))
    if isinstance(error, NotebookError):
        text = str(error)
    elif isinstance(error, MemoryError):
        text = "The cell needed more memory than the box has (1 GB)."
    else:
        text = f"{type(error).__name__}: {error}"
    where = {"cell": cell} if cell is not None and cell != number else {}
    return {"k": "error", "line": line, "text": text[:2000], **where}


def run_cell(source: str, number: int, space: Dict[str, Any], show) -> None:
    tree = ast.parse(source, filename=f"cell {number}")
    last = tree.body.pop() if tree.body and isinstance(tree.body[-1], ast.Expr) else None
    exec(compile(tree, f"cell {number}", "exec"), space)
    if last is not None:
        value = eval(compile(ast.Expression(last.value), f"cell {number}", "eval"), space)
        out = shown_value(value)
        if out:
            show(out)


def run(pipe: Pipe, cells: List[Dict[str, str]]) -> None:
    printed = Printed()
    sys.stdout = sys.stderr = printed
    current = {"id": ""}

    def flush() -> None:
        cut, text = printed.cut, printed.take()
        if text:
            pipe.send({"t": "out", "cell": current["id"], "out": {"k": "text", "text": text, "cut": cut}})

    def show(out: Dict[str, Any]) -> None:
        flush()                    # what was printed before it stays above it
        pipe.send({"t": "out", "cell": current["id"], "out": out})

    space: Dict[str, Any] = {"__name__": "__main__", "fno": Fno(pipe.ask, show), "pd": pd, "np": np}
    for number, cell in enumerate(cells, start=1):
        current["id"] = cell["id"]
        printed.cut = False
        pipe.send({"t": "start", "cell": cell["id"]})
        began, ok = time.monotonic(), True
        try:
            run_cell(cell["source"], number, space, show)
        except (Exception, SystemExit, KeyboardInterrupt) as error:
            ok = False
            show(what_went_wrong(error, number))
        flush()
        pipe.send({"t": "end", "cell": cell["id"], "ok": ok, "ms": int((time.monotonic() - began) * 1000)})
        if not ok:
            break
    pipe.send({"t": "done"})


def main() -> None:
    # The pipe is moved off file descriptors 0 and 1, so neither a print nor a library can write into it.
    reader, writer = os.fdopen(os.dup(0), "rb"), os.fdopen(os.dup(1), "wb")
    null = os.open(os.devnull, os.O_RDWR)
    os.dup2(null, 0)
    os.dup2(null, 1)
    pd.set_option("display.width", 110)
    pipe = Pipe(reader, writer)
    run(pipe, pipe.line()["cells"])


if __name__ == "__main__":
    main()
