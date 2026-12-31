"""
The trusted side of a notebook run: starts the locked box, answers its questions, and stops it when its time is up.

    python notebook_box/host.py < request

The request is one JSON line, {"cells": [{"id", "source"}, ...]}: the notebook from its top to the cell that was asked
for. The run is wanted for as long as stdin stays open; closing it stops the run. Events come back on stdout, one JSON
line each:

    {"t": "start", "cell"}   {"t": "out", "cell", "out"}   {"t": "end", "cell", "ok", "ms"}   {"t": "done", "ok", "ms", "error"}

Cells are code somebody typed, so nothing the box sends is trusted: its messages are rebuilt field by field, counted
and cut. The box has no network, no keys and no files but Python itself, and there is no way to run a cell outside it:
where Docker is missing, the run is refused.
"""

from __future__ import annotations

import json
import logging
import os
import queue
import subprocess
import sys
import sysconfig
import threading
import time
import uuid
from typing import Any, Callable, Dict, IO, List, Optional

if __package__ in (None, ""):
    sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

import numpy as np  # noqa: E402

from notebook_box.data import CannotGive, Desk  # noqa: E402

log = logging.getLogger("notebook")

HERE = os.path.dirname(os.path.abspath(__file__))
IMAGE = "openfno-notebook-box:1"
CELL_SECONDS = 60
RUN_SECONDS = 180
MAX_LINE = 2_000_000
MAX_OUTPUT = 4_000_000
MAX_OUTS = 60
MAX_REQUESTS = 200


class NoBox(Exception):
    """The locked box cannot be started here."""


# --- the box --------------------------------------------------------------------------------------------------

class DockerBox:
    """One container per run: this machine's own Python, read-only, with nothing else in it."""

    def __init__(self) -> None:
        self.name = f"openfno-notebook-{uuid.uuid4().hex[:12]}"
        self.ready()
        self.process = subprocess.Popen(self.command(), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE)
        # Docker's own complaints, kept short. What a cell prints never comes this way.
        self._stderr = b""
        threading.Thread(target=self._drain, daemon=True).start()

    def _drain(self) -> None:
        for chunk in iter(lambda: self.process.stderr.read1(4096), b""):
            self._stderr = (self._stderr + chunk)[-2000:]

    def command(self) -> List[str]:
        python = os.path.realpath(sys.executable)
        packages = sysconfig.get_path("purelib")
        binds = [(python, "/usr/bin/python3"), ("/usr/bin/timeout", "/usr/bin/timeout"), ("/usr/lib", "/usr/lib"),
                 ("/usr/lib64", "/usr/lib64"), ("/usr/share/zoneinfo", "/usr/share/zoneinfo"), (packages, "/packages"),
                 (os.path.join(HERE, "box.py"), "/box/box.py"), (os.path.join(HERE, "fno.py"), "/box/fno.py")]
        command = ["docker", "run", "--rm", "-i", "--name", self.name, "--label", "openfno=notebook", "--pull", "never",
                   "--network", "none", "--read-only", "--tmpfs", "/tmp:rw,noexec,nosuid,size=64m",
                   "--memory", "1g", "--memory-swap", "1g", "--cpus", "1", "--cpu-shares", "128", "--pids-limit", "64",
                   "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", "65534:65534",
                   "--log-driver", "none", "--workdir", "/tmp"]
        for source, target in binds:
            if os.path.exists(source):
                command += ["--mount", f"type=bind,src={source},dst={target},readonly"]
        for name, value in {"PYTHONPATH": "/box:/packages", "PYTHONDONTWRITEBYTECODE": "1", "PYTHONHASHSEED": "0",
                            "OPENBLAS_NUM_THREADS": "1", "OMP_NUM_THREADS": "1", "HOME": "/tmp", "LANG": "C.UTF-8"}.items():
            command += ["--env", f"{name}={value}"]
        # `timeout` is the box's first process: no cell can stop it, so a box ends even if this host is gone.
        return command + [IMAGE, "/usr/bin/timeout", "-s", "KILL", str(RUN_SECONDS + 15), "/usr/bin/python3", "/box/box.py"]

    @staticmethod
    def ready() -> None:
        """The image is an empty folder tree made here on first use; nothing is downloaded."""
        if not sys.platform.startswith("linux"):
            raise NoBox("Python cells run only on the server, inside a locked box. This computer has none.")
        try:
            found = subprocess.run(["docker", "image", "inspect", IMAGE], capture_output=True, timeout=20)
            if found.returncode == 0:
                return
            made = subprocess.run(["docker", "import", "-", IMAGE], input=empty_image(), capture_output=True, timeout=60)
        except (OSError, subprocess.TimeoutExpired) as ex:
            raise NoBox("The locked box did not start: Docker is not answering.") from ex
        if made.returncode != 0:
            log.error("docker import: %s", made.stderr.decode("utf-8", "replace")[-500:])
            raise NoBox("The locked box could not be made: Docker refused it.")

    def kill(self) -> None:
        subprocess.run(["docker", "kill", self.name], capture_output=True, timeout=20)
        if self.process.poll() is None:
            self.process.kill()

    def why(self) -> str:
        return self._stderr.decode("utf-8", "replace").strip()


def empty_image() -> bytes:
    """A tar with the folders the box's files are laid over, and the links a merged-/usr Linux has."""
    import io
    import tarfile
    out = io.BytesIO()
    with tarfile.open(fileobj=out, mode="w") as tar:
        for folder in ("usr", "usr/bin", "usr/lib", "usr/lib64", "usr/share", "usr/share/zoneinfo", "box", "packages", "tmp", "etc", "dev", "proc", "sys"):
            entry = tarfile.TarInfo(folder)
            entry.type, entry.mode = tarfile.DIRTYPE, 0o755
            tar.addfile(entry)
        for link, target in (("lib", "usr/lib"), ("lib64", "usr/lib64"), ("bin", "usr/bin")):
            entry = tarfile.TarInfo(link)
            entry.type, entry.linkname, entry.mode = tarfile.SYMTYPE, target, 0o777
            tar.addfile(entry)
    return out.getvalue()


# --- what the box may send --------------------------------------------------------------------------------------

def _text(value: Any, most: int) -> str:
    return value[:most] if isinstance(value, str) else ""


def _number(value: Any) -> Optional[float]:
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) and abs(value) < 1e15 else None


def _cellvalue(value: Any) -> Any:
    return _text(value, 200) if isinstance(value, str) else _number(value)


def clean(out: Any) -> Optional[Dict[str, Any]]:
    """An output of the box with only the fields the page draws, or None if it is none of the kinds there are."""
    if not isinstance(out, dict):
        return None
    kind = out.get("k")
    if kind == "text":
        return {"k": kind, "text": _text(out.get("text"), 20_000), "cut": out.get("cut") is True}
    if kind == "data":
        return {"k": kind, "ok": out.get("ok") is True, "text": _text(out.get("text"), 600), "note": _text(out.get("note"), 400)}
    if kind == "error":
        return {"k": kind, "text": _text(out.get("text"), 2000), "line": _number(out.get("line")), "cell": _number(out.get("cell"))}
    if kind == "table":
        columns, rows = out.get("columns"), out.get("rows")
        if not isinstance(columns, list) or not isinstance(rows, list):
            return None
        width = min(len(columns), 25)
        return {"k": kind, "columns": [_text(c, 80) for c in columns[:width]], "index": int(_number(out.get("index")) or 0),
                "rows": [[_cellvalue(v) for v in r[:width]] for r in rows[:50] if isinstance(r, list)],
                "total": int(_number(out.get("total")) or 0), "wide": int(_number(out.get("wide")) or 0)}
    if kind == "bars":
        rows = [[_text(r[0], 40), _number(r[1])] for r in _rows(out, 400, 2) if _number(r[1]) is not None]
        return {"k": kind, "title": _text(out.get("title"), 200), "rows": rows, "note": _text(out.get("note"), 200),
                **{f: _number(out.get(f)) or 0 for f in ("count", "above", "average")}} if rows else None
    if kind == "candles":
        rows = [[_text(r[0], 16), *map(_number, r[1:5])] for r in _rows(out, 1000, 5)]
        rows = [r for r in rows if None not in r]
        lines = out.get("lines") if isinstance(out.get("lines"), list) else []
        marks = [[int(_number(m[0]) or 0), _text(m[1], 40)] for m in _rows(out, 50, 2, "marks")]
        return {"k": kind, "title": _text(out.get("title"), 200), "rows": rows, "note": _text(out.get("note"), 200),
                "lines": [v for v in map(_number, lines[:20]) if v is not None],
                "marks": [m for m in marks if 0 <= m[0] < len(rows)]} if rows else None
    return None


def _rows(out: Dict[str, Any], most: int, width: int, field: str = "rows") -> List[list]:
    rows = out.get(field)
    return [r for r in rows[:most] if isinstance(r, list) and len(r) >= width] if isinstance(rows, list) else []


# --- a run ------------------------------------------------------------------------------------------------------

class Run:
    """One run of a notebook's cells in one box."""

    def __init__(self, cells: List[Dict[str, str]], box: Any, desk: Callable[[], Desk], emit: Callable[[Dict[str, Any]], None],
                 cell_seconds: float = CELL_SECONDS, run_seconds: float = RUN_SECONDS):
        self._cells, self._box, self._desk_of, self._emit = cells, box, desk, emit
        self._desk: Optional[Desk] = None
        self._cell_seconds, self._run_seconds = cell_seconds, run_seconds
        self._began = time.monotonic()
        self._cell_began: Optional[float] = None
        self._at = -1                    # which cell is running
        self._stopped = ""               # why this side ended the run
        self._sent = self._outs = self._asked = 0
        self._full = False               # this cell's output has reached its limit
        self._ok = True
        self._over = threading.Event()

    def stop(self, why: str) -> None:
        """Ends the box from any thread; the run then ends by itself with this reason."""
        if not self._stopped and not self._over.is_set():
            self._stopped = why
            self._box.kill()

    def go(self) -> bool:
        lines: "queue.Queue[Optional[bytes]]" = queue.Queue(maxsize=64)
        threading.Thread(target=self._read, args=(self._box.process.stdout, lines), daemon=True).start()
        threading.Thread(target=self._clock, daemon=True).start()
        finished = False
        try:
            self._send({"cells": self._cells})
            while not finished:
                raw = lines.get()
                if raw is None:
                    break
                finished = self._take(raw)
        finally:
            self._over.set()
            self._box.kill()
        ok = finished and self._ok
        if not finished:
            self._ended_early()
        self._emit({"t": "done", "ok": ok, "ms": self._ms(self._began), "error": None})
        return ok

    @staticmethod
    def _read(pipe: IO[bytes], lines: "queue.Queue[Optional[bytes]]") -> None:
        while True:
            raw = pipe.readline(MAX_LINE + 1)
            if not raw or len(raw) > MAX_LINE:
                lines.put(None)
                return
            lines.put(raw)

    def _clock(self) -> None:
        while not self._over.wait(0.2):
            now = time.monotonic()
            if self._cell_began is not None and now - self._cell_began > self._cell_seconds:
                return self.stop(f"This cell was stopped: it had run for {self._cell_seconds:g} seconds.")
            if now - self._began > self._run_seconds:
                return self.stop(f"The run was stopped: it had taken {self._run_seconds:g} seconds.")

    def _send(self, message: Dict[str, Any], body: bytes = b"") -> None:
        try:
            pipe = self._box.process.stdin
            pipe.write(json.dumps(message).encode("ascii") + b"\n" + body)
            pipe.flush()
        except (BrokenPipeError, ValueError, OSError):
            pass                         # the box is gone; the reader says so next

    @staticmethod
    def _ms(since: Optional[float]) -> int:
        return int((time.monotonic() - since) * 1000) if since is not None else 0

    def _take(self, raw: bytes) -> bool:
        """One message of the box. True when it says the run is over."""
        try:
            message = json.loads(raw)
            kind = message["t"]
        except (ValueError, KeyError, TypeError):
            return False
        if kind == "start" and self._cell_began is None and self._at + 1 < len(self._cells):
            self._at, self._cell_began, self._outs, self._full = self._at + 1, time.monotonic(), 0, False
            self._emit({"t": "start", "cell": self._id})
        elif kind == "out" and self._cell_began is not None:
            self._out(clean(message.get("out")))
        elif kind == "end" and self._cell_began is not None:
            self._end(message.get("ok") is True)
        elif kind == "need":
            self._answer(message)
        return kind == "done" and self._cell_began is None

    @property
    def _id(self) -> str:
        return self._cells[self._at]["id"]

    def _end(self, ok: bool) -> None:
        self._ok = self._ok and ok
        self._emit({"t": "end", "cell": self._id, "ok": ok, "ms": self._ms(self._cell_began)})
        self._cell_began = None

    def _out(self, out: Optional[Dict[str, Any]], always: bool = False) -> None:
        if out is None:
            return
        size = len(json.dumps(out))
        if not always:
            if self._full:
                return
            self._outs += 1
            if self._outs > MAX_OUTS or self._sent + size > MAX_OUTPUT:
                self._full = True
                out = {"k": "text", "text": "This cell made more than a notebook keeps; the rest is not shown.", "cut": True}
                size = 0
        self._sent += size
        self._emit({"t": "out", "cell": self._id, "out": out})

    def _ended_early(self) -> None:
        """The box went before it said it was done: time, memory, a crash, or somebody pressed stop."""
        try:
            code = self._box.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            code = None
        if self._stopped:
            text = self._stopped
        elif self._at < 0:
            log.error("the box did not start (%s): %s", code, self._box.why())
            raise NoBox("The locked box did not start.")
        elif code in (137, -9):
            text = "This cell needed more memory than the box has (1 GB)."
        else:
            text = "Python ended in the middle of this cell."
        if self._cell_began is None:     # between two cells
            self._cell_began, self._at = time.monotonic(), max(self._at, 0)
        self._out({"k": "error", "text": text, "line": None, "cell": None}, always=True)
        self._end(False)

    def _answer(self, message: Dict[str, Any]) -> None:
        self._asked += 1
        args = message.get("args")
        try:
            if self._asked > MAX_REQUESTS:
                raise CannotGive(f"A run can read data {MAX_REQUESTS} times. Read a longer range once and split it by days().")
            if self._desk is None:
                self._desk = self._desk_of()
            answer = self._desk.answer(str(message.get("kind")), args if isinstance(args, dict) else {})
        except CannotGive as ex:
            return self._send({"error": str(ex)})
        except Exception as ex:          # the box is told that, never what: a driver's message can name the server
            log.exception("a notebook's data request failed")
            slow = type(ex).__name__ == "QueryCanceled"
            return self._send({"error": "The database took too long. Ask for fewer days." if slow else
                               "The data could not be read just now."})
        arrays = [(name, np.ascontiguousarray(values, "<i8" if values.dtype.kind == "i" else "<f8")) for name, values in answer["arrays"]]
        body = b"".join(values.tobytes() for _, values in arrays)
        self._send({"bytes": len(body), "note": answer["note"], "contracts": answer.get("contracts"),
                    "arrays": [[name, values.dtype.str, len(values)] for name, values in arrays]}, body)


def open_desk() -> Desk:
    from analysis.data import connect
    return Desk(connect(readonly=True))


def main() -> int:
    logging.basicConfig(stream=sys.stderr, level=logging.INFO, format="%(levelname)s %(message)s")
    out = os.fdopen(os.dup(1), "w", encoding="utf-8")
    os.dup2(2, 1)                        # nothing the engine's modules print may land among the events

    def emit(event: Dict[str, Any]) -> None:
        out.write(json.dumps(event, ensure_ascii=True) + "\n")
        out.flush()

    cells = [{"id": str(c["id"]), "source": str(c["source"])} for c in json.loads(sys.stdin.readline())["cells"]]
    try:
        run = Run(cells, DockerBox(), open_desk, emit)

        def wanted() -> None:
            while sys.stdin.readline():
                pass
            run.stop("Stopped.")

        threading.Thread(target=wanted, daemon=True).start()
        run.go()
        return 0
    except NoBox as ex:
        emit({"t": "done", "ok": False, "ms": 0, "error": str(ex)})
        return 0


if __name__ == "__main__":
    code = main()
    sys.stdout.flush()
    os._exit(code)                       # a thread still waiting on stdin must not hold the process
