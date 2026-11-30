"""
messaging/ira_feed.py

A copy of every desk message that goes to Telegram, sent to the owner's Ira feed as well (30 Nov 2026, the owner:
everything sent on Telegram goes to Ira's "Market" category too; Telegram stays for some days, then goes).

Fire and forget. A background thread posts each message with a 3-second timeout and at most 3 tries; nothing here
can block, slow or break the Telegram send it sits beside. It is off unless IRA_FEED_URL and IRA_FEED_KEY are set,
in the environment or in the repo's .env.

The wire format (Ira's POST /v1/feed/ingest):
    Authorization: Bearer <IRA_FEED_KEY>
    {"category": "Market", "section": "Trades", "text": "<b>...</b>", "ts": "2026-11-30T03:45:10Z",
     "id": "<sender>-<16 hex>", "severity": "info" | "warn" | "high"}
"""

from __future__ import annotations

import atexit
import hashlib
import json
import logging
import os
import queue
import threading
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Optional, Tuple

log = logging.getLogger(__name__)

TIMEOUT_SECONDS = 3.0
TRIES = 3
PAUSE_SECONDS = 2.0
QUEUE_SIZE = 500
CONFIG_SECONDS = 60.0
SEVERITIES = ("info", "warn", "high")
MAX_TEXT = 8000

_queue: "queue.Queue[Tuple[str, str, dict]]" = queue.Queue(maxsize=QUEUE_SIZE)
_worker: Optional[threading.Thread] = None
_lock = threading.Lock()
_config: Tuple[float, Optional[str], Optional[str]] = (0.0, None, None)
#: A sender that retries its own Telegram send (Sentinel after a 429) calls mirror again with the same text: the same
#: (section, text) within this many seconds is sent to Ira once.
REPEAT_SECONDS = 600.0
_recent: dict = {}


def _repo_env() -> dict:
    """KEY=VALUE lines of the repo's .env, found from this file upwards; {} when there is none."""
    here = Path(__file__).resolve()
    for parent in here.parents:
        env = parent / ".env"
        if env.is_file():
            out = {}
            try:
                for line in env.read_text(encoding="utf-8", errors="replace").splitlines():
                    line = line.strip()
                    if not line or line.startswith("#") or "=" not in line:
                        continue
                    key, value = line.split("=", 1)
                    out[key.strip()] = value.strip().strip('"').strip("'")
            except OSError:
                return {}
            return out
    return {}


def settings() -> Tuple[Optional[str], Optional[str]]:
    """(url, key), re-read at most once a minute so a changed .env is picked up without a restart."""
    global _config
    now = time.monotonic()
    read_at, url, key = _config
    if now - read_at < CONFIG_SECONDS and read_at:
        return url, key
    url, key = os.environ.get("IRA_FEED_URL"), os.environ.get("IRA_FEED_KEY")
    if not (url and key):
        env = _repo_env()
        url, key = url or env.get("IRA_FEED_URL"), key or env.get("IRA_FEED_KEY")
    _config = (now, url or None, key or None)
    return _config[1], _config[2]


def item(section: str, text: str, severity: str = "info", category: str = "Market", sender: str = "openfno",
         now: Optional[datetime] = None) -> dict:
    """The JSON body for one message. The id is stable for the same message at the same second, so a retry is
    recognised as a duplicate."""
    ts = (now or datetime.now(timezone.utc)).astimezone(timezone.utc).replace(microsecond=0)
    stamp = ts.isoformat().replace("+00:00", "Z")
    text = str(text)[:MAX_TEXT]
    digest = hashlib.sha1(f"{category}|{section}|{stamp}|{text}".encode("utf-8")).hexdigest()[:16]
    return {"category": category, "section": section, "text": text, "ts": stamp, "id": f"{sender}-{digest}",
            "severity": severity if severity in SEVERITIES else "info"}


def mirror(section: str, text: str, severity: str = "info", category: str = "Market",
           sender: str = "openfno") -> bool:
    """Queue one message for Ira. True when queued; False when the feed is off, the text is empty or the queue is
    full. Never raises."""
    try:
        url, key = settings()
        if not url or not key or not text:
            return False
        now = time.monotonic()
        mark = hashlib.sha1(f"{category}|{section}|{text}".encode("utf-8", "replace")).hexdigest()
        with _lock:
            for old in [k for k, t in _recent.items() if now - t > REPEAT_SECONDS]:
                del _recent[old]
            if mark in _recent:
                return False
            _recent[mark] = now
        _queue.put_nowait((url, key, item(section, text, severity, category, sender)))
        _ensure_worker()
        return True
    except queue.Full:
        log.warning("Ira feed queue full: message for %s dropped", section)
        return False
    except Exception as exc:  # the Telegram path beside it must never see this
        log.warning("Ira feed: could not queue a message: %s", exc)
        return False


USER_AGENT = "OpenFNO-desk/1.0"


def post(url: str, key: str, body: dict, opener=urllib.request.urlopen) -> bool:
    """One message, with retries. True on any 2xx."""
    data = json.dumps(body).encode("utf-8")
    for attempt in range(TRIES):
        request = urllib.request.Request(url, data=data, method="POST", headers={
            "Authorization": f"Bearer {key}", "Content-Type": "application/json",
            # Cloudflare in front of Ira refuses urllib's default agent ("Python-urllib/3.x") with 403 / error 1010.
            "User-Agent": USER_AGENT})
        try:
            with opener(request, timeout=TIMEOUT_SECONDS) as response:
                if 200 <= response.status < 300:
                    return True
                status = response.status
        except urllib.error.HTTPError as exc:
            status = exc.code
            if 400 <= status < 500 and status not in (408, 429):
                log.warning("Ira feed refused a message for %s: HTTP %s", body.get("section"), status)
                return False
        except (urllib.error.URLError, OSError, TimeoutError) as exc:
            status = str(exc)
        if attempt + 1 < TRIES:
            time.sleep(PAUSE_SECONDS)
    log.warning("Ira feed: message for %s not delivered (%s)", body.get("section"), status)
    return False


def _run() -> None:
    while True:
        url, key, body = _queue.get()
        try:
            post(url, key, body)
        finally:
            _queue.task_done()


def _ensure_worker() -> None:
    global _worker
    with _lock:
        if _worker is None or not _worker.is_alive():
            _worker = threading.Thread(target=_run, name="ira-feed", daemon=True)
            _worker.start()


def flush(timeout: float = 5.0) -> None:
    """Wait up to `timeout` seconds for queued messages: a short-lived process calls it (and atexit does) so its
    last message is not lost when the process ends."""
    end = time.monotonic() + timeout
    while _queue.unfinished_tasks and time.monotonic() < end:
        time.sleep(0.05)


atexit.register(flush)
