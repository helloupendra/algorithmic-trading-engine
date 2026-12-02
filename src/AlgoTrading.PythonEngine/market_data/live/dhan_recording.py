"""
What Dhan's stand-alone recorders share: the closing-auction recorder
(dhan_cas.py) and the 200-level depth recorder (dhan_depth.py).

Each is a process of its own that the API starts on a schedule, opens one Dhan
socket, and posts what it reads to the API in batches. They share:

  - BatchWriter: posts from a thread of its own, keeps what a failed post did
    not store for the next try, and writes to a file what could not be stored;
  - dhan_credentials: the day's token, the way the live feed takes it;
  - one_process_lock: at most one process of a kind on the machine, even when an
    API that died hard left its child running.

Nothing here prints a token.
"""

from __future__ import annotations

import json
import os
import queue
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

try:                                    # the one-process lock; not on Windows
    import fcntl
except ImportError:                     # pragma: no cover - Windows
    fcntl = None


class BatchRefused(Exception):
    """The API answered a batch with 400: it will never take it as it is."""


class BatchWriter:
    """
    Posts items to the API from a thread of its own, about every two seconds.
    A post that fails keeps its items for the next try: nothing is dropped.
    What is still unstored when the process ends, or a batch the API refuses as
    such, is written to a file and named.

    `post(items)` sends one batch and raises on failure (BatchRefused for a 400).
    `max_pending` bounds what is held while the API is down: past it the oldest
    items are written to a file, and `on_spill` is called so the caller can tell
    readers that the stored sequence has a hole.
    """

    POST_EVERY_SECONDS = 2.0
    MAX_PER_POST = 2000
    RETRY_PAUSE_SECONDS = 5.0

    #: How long the last items are tried at the end, inside the API's grace
    #: of three minutes past the window.
    CLOSE_DEADLINE_SECONDS = 60.0

    def __init__(self, post, say, spill_dir: Path, spill_name: str, *, noun: str = "packet",
                 thread_name: str = "dhan-writer", max_pending: int | None = None, on_spill=None,
                 clock=time.monotonic, sleep=time.sleep):
        self._post = post
        self._say = say
        self._spill_dir = spill_dir
        self._spill_name = spill_name
        self._noun = noun
        self._thread_name = thread_name
        self._max_pending = max_pending
        self._on_spill = on_spill
        self._clock = clock
        self._sleep = sleep
        self._queue: queue.Queue = queue.Queue()
        self._pending: list = []
        self._stop = threading.Event()
        self._thread = None
        self.stored = 0
        self.unstored = 0
        self.failures = 0
        self._failing_said = False

    def start(self):
        self._thread = threading.Thread(target=self._run, name=self._thread_name, daemon=True)
        self._thread.start()

    def put(self, item: dict):
        self._queue.put(item)

    def _drain(self):
        while True:
            try:
                self._pending.append(self._queue.get_nowait())
            except queue.Empty:
                break
        if self._max_pending is not None and len(self._pending) > self._max_pending:
            overflow = self._pending[:len(self._pending) - self._max_pending]
            del self._pending[:len(overflow)]
            self._spill(overflow, f"more than {self._max_pending:,} were waiting for the API")
            if self._on_spill is not None:
                self._on_spill()

    def flush_once(self) -> bool:
        """Posts what is pending, in batches; False when a post failed (the rest is kept)."""
        self._drain()
        while self._pending:
            batch = self._pending[:self.MAX_PER_POST]
            try:
                self._post(batch)
            except BatchRefused as ex:
                # The API will never take this batch (a bug on one side): kept in
                # a file rather than tried for ever, and the rest carries on.
                self._spill(batch, f"refused by the API: {ex}")
                del self._pending[:len(batch)]
                if self._on_spill is not None:
                    self._on_spill()
                continue
            except Exception as ex:   # the API down, a timeout, a 5xx: kept for the next try
                self.failures += 1
                if not self._failing_said:
                    self._say(f"could not store {len(self._pending)} {self._noun}(s) yet ({type(ex).__name__}); "
                              f"they are kept and tried again")
                    self._failing_said = True
                return False
            del self._pending[:len(batch)]
            self.stored += len(batch)
            if self._failing_said:
                self._say("storing works again")
                self._failing_said = False
        return True

    def _run(self):
        while not self._stop.is_set():
            ok = self.flush_once()
            self._stop.wait(self.POST_EVERY_SECONDS if ok else self.RETRY_PAUSE_SECONDS)

    @property
    def waiting(self) -> int:
        """Items taken but not stored yet."""
        return len(self._pending) + self._queue.qsize()

    def close(self, deadline_seconds: float | None = None) -> int:
        """
        Stops the thread, tries to store the rest until the deadline, and writes
        what is left to a file. Returns how many items of the run were not stored.
        """
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=10)
        end = self._clock() + (self.CLOSE_DEADLINE_SECONDS if deadline_seconds is None else deadline_seconds)
        while not self.flush_once() and self._clock() < end:
            self._sleep(self.RETRY_PAUSE_SECONDS)
        self._drain()
        if self._pending:
            leftover, self._pending = self._pending, []
            self._spill(leftover, "the API could not be reached in time")
        return self.unstored

    def _spill(self, items: list, why: str):
        """Writes items that could not be stored to a file, one JSON line each, and says where."""
        self.unstored += len(items)
        try:
            self._spill_dir.mkdir(parents=True, exist_ok=True)
            path = self._spill_dir / f"{self._spill_name}-unstored-{time.time_ns()}.jsonl"
            with path.open("w", encoding="utf-8") as out:
                for item in items:
                    out.write(json.dumps(item) + "\n")
            self._say(f"{len(items)} {self._noun}(s) could not be stored ({why}); they are in {path}")
        except OSError as ex:
            self._say(f"{len(items)} {self._noun}(s) could not be stored ({why}), nor written to {self._spill_dir} "
                      f"({type(ex).__name__})")


def dhan_credentials(api, now=None, say=print):
    """
    (client id, token, where) the way the live feed takes it: the API's Dhan
    session first (the day's sign-in), then .env. A token past its own expiry is
    passed over. None when neither has one. Nothing here prints a token.

    `api.session()` is GET /api/Dhan/session, answered as a requests response.
    """
    from market_data.live.vendors.dhan import _credentials_from_env_file, token_expiry
    now = now or datetime.now(timezone.utc)

    def usable(token):
        end = token_expiry(token)
        return end is None or (end - now).total_seconds() > 60

    try:
        response = api.session()
        if response.status_code == 200:
            body = response.json() or {}
            client_id, token = str(body.get("clientId") or "").strip(), str(body.get("accessToken") or "").strip()
            if client_id and token and usable(token):
                return client_id, token, f"the API ({body.get('source') or 'unknown source'})"
            if client_id and token:
                say("the API's Dhan token has expired")
        else:
            say(f"the API has no Dhan session (HTTP {response.status_code})")
    except Exception as ex:
        say(f"the API could not be asked for the Dhan session ({type(ex).__name__})")

    from_file = _credentials_from_env_file()
    if from_file and usable(from_file[1]):
        return from_file[0], from_file[1], ".env"
    return None


def one_process_lock(name: str):
    """
    A file lock held for the life of the process, so two recorders of one kind
    never run at once: an orphan from an API that died hard keeps it until its
    own --until. None when another process holds it; a no-op handle where there
    is no fcntl.
    """
    if fcntl is None:   # pragma: no cover - Windows
        return object()
    state_dir = Path(os.environ.get("DESK_STATE_DIR") or Path.home() / ".local" / "state" / "algotrading")
    state_dir.mkdir(parents=True, exist_ok=True)
    handle = open(state_dir / f"{name}.lock", "w")
    try:
        fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        handle.close()
        return None
    handle.write(str(os.getpid()))
    handle.flush()
    return handle
