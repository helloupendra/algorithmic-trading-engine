#!/usr/bin/env python
"""
Telegram notifier — a standalone sidecar that needs nothing restarted.

WHY THIS EXISTS
---------------
The platform already has an alert path:

    Redis pub/sub "alerts:new"  ->  AlertSubscriberService (in the API)
                                ->  Telegram  +  the alert_events table

Two things stop it from actually reaching Telegram today:

  1. POST /api/Strategy/{id}/start — the endpoint the console uses to start a
     run — never calls ISystemNotifier.NotifyAsync, so a run starting publishes
     nothing at all. (Only the stop endpoints notify.)
  2. The running API has an empty Telegram:BotToken, because
     appsettings.Local.json carries no "Telegram" section. So even a published
     event is recorded to the database and never sent.

Both real fixes are source changes to the API, and the API cannot be rebuilt or
restarted while strategies are live. This process closes the gap from the
outside instead:

  * FORWARDER — subscribes to "alerts:new" and sends every event to Telegram.
    That covers fix (2) for events the backend already publishes (the strategy
    alerter, risk/kill-switch and stop).
  * POLLER — reads the API read-only, diffs successive snapshots, and publishes
    the events nobody emits today: run started, position opened, position
    closed, run stopped, market data started/stopped. That covers fix (1).

Publishing rather than sending directly is deliberate: an event still travels
the platform's own path, so it is recorded in alert_events and shows up in the
console's alert stream exactly like a native one.

SAFETY
------
Against the API this process only ever issues GETs; the single write it makes is
a Redis PUBLISH. It cannot affect a running strategy. It is safe to start and
stop at any time, including mid-session.

On its first tick it takes a silent baseline and alerts on nothing, so starting
it while seven runs are already live does not blast seven start alerts. It sends
one summary of what it found instead.

USAGE
-----
    .venv/Scripts/python.exe scripts/telegram_notifier.py

    --once          take one baseline, send the startup summary, exit
    --dry-run       log the Telegram messages instead of sending them
    --interval N    seconds between polls (default 5)
    --no-forward    do not forward events published by others
    --quiet-start   skip the startup summary message

Configuration is read from .env: TELEGRAM_BOT_TOKEN, TELEGRAM_CHAT_ID,
REDIS_HOST/REDIS_PORT/REDIS_DB, ADMIN_USERNAME/ADMIN_PASSWORD, API_BASE_URL.
"""

from __future__ import annotations

import argparse
import json
import logging
import os
import re
import signal
import sys
import threading
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

import redis
import requests

# The owner's Ira feed (messaging/ira_feed.py, in the engine). Optional: without it the notifier works as before.
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src" / "AlgoTrading.PythonEngine"))
try:
    from messaging import ira_feed
except ImportError:  # pragma: no cover - a checkout without the engine
    ira_feed = None

# The API stamps every timestamp in UTC; the desk reads IST. Fixed offset rather
# than a tz database lookup: India has no DST, and this must not depend on the
# tzdata package being installed.
IST = timezone(timedelta(hours=5, minutes=30), "IST")

REPO_ROOT = Path(__file__).resolve().parent.parent
ALERT_CHANNEL = "alerts:new"

log = logging.getLogger("notifier")


# --------------------------------------------------------------------------- #
# keeping the bot token out of the log
# --------------------------------------------------------------------------- #
# The Bot API takes its token in the URL path (https://api.telegram.org/bot<token>/…),
# and a requests exception quotes that URL: "Max retries exceeded with url:
# /bot<token>/sendMessage", "400 Client Error … for url: …". Logged as it was,
# the token landed in the notifier's log (2 Nov review). Anything that may hold
# the URL goes through redact_bot_token before it is logged, and RedactBotToken
# on the log handlers catches the rest (urllib3's own request lines under
# --verbose). The shape is Sentinel's (sentinel/notify.py): a bot id of 8–10
# digits, a colon, 30+ URL-safe characters.
_BOT_TOKEN_SHAPE = re.compile(r"(?<![0-9])[0-9]{8,10}:[A-Za-z0-9_-]{30,}")
HIDDEN = "…"


def redact_bot_token(text: object, token: str = "") -> str:
    """The text with any Telegram bot token in it, the configured one included, replaced by '…'."""
    out = str(text)
    if token:
        out = out.replace(token, HIDDEN)
    return _BOT_TOKEN_SHAPE.sub(HIDDEN, out)


class RedactBotToken(logging.Filter):
    """A handler filter: every record leaves with no bot token in its message or its traceback."""

    def __init__(self, token: str = "") -> None:
        super().__init__()
        self._token = token

    def filter(self, record: logging.LogRecord) -> bool:
        message = record.getMessage()
        clean = redact_bot_token(message, self._token)
        if clean != message:
            record.msg, record.args = clean, ()
        if record.exc_info and not record.exc_text:
            record.exc_text = logging.Formatter().formatException(record.exc_info)
        if record.exc_text:
            record.exc_text = redact_bot_token(record.exc_text, self._token)
        return True


def install_token_filter(token: str = "") -> None:
    """Puts RedactBotToken on every handler of the root logger (call after basicConfig)."""
    for handler in logging.getLogger().handlers:
        handler.addFilter(RedactBotToken(token))


# --------------------------------------------------------------------------- #
# configuration
# --------------------------------------------------------------------------- #
def load_env(path: Path) -> dict[str, str]:
    """Read a .env file into a dict. Absent file is not an error."""
    env: dict[str, str] = {}
    if not path.exists():
        return env
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, _, value = line.partition("=")
        env[key.strip()] = value.strip()
    return env


class Config:
    def __init__(self, env: dict[str, str]) -> None:
        get = lambda k, d="": os.environ.get(k) or env.get(k, d)  # noqa: E731

        self.api_base = (get("API_BASE_URL", "http://localhost:5025")).rstrip("/")
        self.admin_user = get("ADMIN_USERNAME", "admin")
        self.admin_pass = get("ADMIN_PASSWORD", "admin")

        self.redis_host = get("REDIS_HOST", "localhost")
        self.redis_port = int(get("REDIS_PORT", "6379") or 6379)
        self.redis_db = int(get("REDIS_DB", "0") or 0)
        self.redis_password = get("REDIS_PASSWORD", "") or None

        self.bot_token = get("TELEGRAM_BOT_TOKEN", "")
        self.chat_id = get("TELEGRAM_CHAT_ID", "")

    @property
    def telegram_configured(self) -> bool:
        return bool(self.bot_token and self.chat_id)


# --------------------------------------------------------------------------- #
# formatting helpers
# --------------------------------------------------------------------------- #
def account_tag(run: dict) -> str:
    """
    "[coderforchange] " — the account a run trades in, first in every title
    and on the first line of every run message. With the same plan in two
    accounts every alert arrived twice with an identical title (1,173 of 1,419
    on 25 Sep), which read as a double deploy. The title alone is not enough:
    the forwarder (this script started by hand, without --no-forward) sends
    the body and drops the title, so two accounts' stops still arrived as
    identical twins there (found in review on 27 Sep).
    """
    name = (run or {}).get("userName")
    return f"[{name}] " if name else ""


#: The owner's names for the trend family (28 Nov 2026). Ids stay as they are everywhere a machine reads them; only
#: what a person reads changes. The same list is in web/src/lib/strategyNames.ts.
STRATEGY_NAMES = {"TrendRider": "Opener", "TrendRiderV2": "Breaker", "TrendRiderV2BE": "Guard", "TrendRiderV2OB": "Sniper",
                  "SparkITM": "Spark ITM"}


def strategy_label(run: dict) -> str:
    """The run's strategy as a person reads it: "Sniper" for TrendRiderV2OB, the id for every other strategy."""
    name = (run or {}).get("strategyName") or "?"
    return STRATEGY_NAMES.get(name, name)


def esc(value: Any) -> str:
    """Escape for Telegram parse_mode=HTML. Only these three matter."""
    return (
        str(value)
        .replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
    )


def ist(utc_iso: str | None) -> str:
    """Render an API UTC timestamp as IST clock time."""
    if not utc_iso:
        return "—"
    text = utc_iso.replace("Z", "+00:00")
    try:
        moment = datetime.fromisoformat(text)
    except ValueError:
        return utc_iso
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(IST).strftime("%d %b, %H:%M:%S IST")


def money(value: Any) -> str:
    """Signed rupees, two decimals, thousands separated."""
    try:
        amount = float(value or 0)
    except (TypeError, ValueError):
        return "₹0.00"
    sign = "+" if amount > 0 else ("-" if amount < 0 else "")
    return f"{sign}₹{abs(amount):,.2f}"


def plain(value: Any) -> str:
    try:
        return f"₹{float(value or 0):,.2f}"
    except (TypeError, ValueError):
        return "₹0.00"


def duration(seconds: Any) -> str:
    try:
        total = int(float(seconds or 0))
    except (TypeError, ValueError):
        return "—"
    hours, rem = divmod(total, 3600)
    minutes, secs = divmod(rem, 60)
    if hours:
        return f"{hours}h {minutes}m {secs}s"
    if minutes:
        return f"{minutes}m {secs}s"
    return f"{secs}s"


def qty_line(lots: Any, lot_size: Any, quantity: Any = None) -> str:
    """The platform's own convention: lots x lot size, never a bare count."""
    try:
        computed = int(lots or 0) * int(lot_size or 0)
    except (TypeError, ValueError):
        computed = quantity or 0
    return f"{lots} lot × {lot_size} = {quantity if quantity is not None else computed}"


# --------------------------------------------------------------------------- #
# API access — strictly read-only
# --------------------------------------------------------------------------- #
class ApiClient:
    """Signs in as the admin and re-authenticates whenever the token lapses."""

    def __init__(self, config: Config) -> None:
        self._config = config
        self._session = requests.Session()
        self._token: str | None = None

    def login(self) -> None:
        response = self._session.post(
            f"{self._config.api_base}/api/UserAuth/login",
            json={
                "userNameOrEmail": self._config.admin_user,
                "password": self._config.admin_pass,
            },
            timeout=20,
        )
        response.raise_for_status()
        self._token = response.json()["accessToken"]
        log.info("signed in to the API as %s", self._config.admin_user)

    def get(self, path: str) -> Any:
        """GET with one automatic re-login on 401. Returns None on failure."""
        for attempt in (1, 2):
            if self._token is None:
                self.login()
            try:
                response = self._session.get(
                    f"{self._config.api_base}{path}",
                    headers={"Authorization": f"Bearer {self._token}"},
                    timeout=20,
                )
            except requests.RequestException as exc:
                log.warning("GET %s failed: %s", path, exc)
                return None

            if response.status_code == 401 and attempt == 1:
                # The access token lives an hour; this is the expiry, not a
                # credential problem. Get a new one and repeat once.
                self._token = None
                continue
            if not response.ok:
                log.warning("GET %s -> HTTP %s", path, response.status_code)
                return None
            try:
                return response.json()
            except ValueError:
                log.warning("GET %s returned a non-JSON body", path)
                return None
        return None


# --------------------------------------------------------------------------- #
# Telegram
# --------------------------------------------------------------------------- #
class Telegram:
    def __init__(self, config: Config, dry_run: bool = False) -> None:
        self._config = config
        self._dry_run = dry_run
        self._session = requests.Session()
        self._lock = threading.Lock()
        self._last_sent = 0.0

    def send(self, text: str, section: str = "System", severity: str = "info") -> bool:
        if self._dry_run:
            log.info("[dry-run] would send:\n%s", text)
            return True
        # The same message to the owner's Ira feed; off unless IRA_FEED_URL/KEY are set (messaging/ira_feed.py).
        if ira_feed is not None:
            ira_feed.mirror(section, text, severity)
        if not self._config.telegram_configured:
            log.warning("Telegram is not configured; dropping a message")
            return False

        # Telegram throttles a group at roughly 20 messages a minute. Runs open
        # several legs at once, so space the sends rather than risk a 429.
        with self._lock:
            gap = time.monotonic() - self._last_sent
            if gap < 1.1:
                time.sleep(1.1 - gap)
            self._last_sent = time.monotonic()

        url = f"https://api.telegram.org/bot{self._config.bot_token}/sendMessage"
        body = {
            "chat_id": self._config.chat_id,
            "text": text,
            "parse_mode": "HTML",
            "disable_web_page_preview": True,
        }
        for attempt in (1, 2, 3):
            try:
                response = self._session.post(url, json=body, timeout=20)
                if response.ok:
                    return True
                if response.status_code == 429:
                    retry_after = 3
                    try:
                        retry_after = int(
                            response.json().get("parameters", {}).get("retry_after", 3)
                        )
                    except Exception:  # noqa: BLE001 - body shape is not guaranteed
                        pass
                    log.warning("Telegram rate limited; waiting %ss", retry_after)
                    time.sleep(retry_after)
                    continue
                log.warning(
                    "Telegram refused the message: HTTP %s %s",
                    response.status_code,
                    redact_bot_token(response.text[:200], self._config.bot_token),
                )
                return False
            except requests.RequestException as exc:
                # The exception's text quotes the URL, and the URL holds the token.
                log.warning(
                    "Telegram send failed (attempt %s): %s",
                    attempt,
                    redact_bot_token(exc, self._config.bot_token),
                )
                time.sleep(2 * attempt)
        return False


# --------------------------------------------------------------------------- #
# publishing onto the platform's own alert path
# --------------------------------------------------------------------------- #
class AlertPublisher:
    """
    Publishes to "alerts:new" in the shape AlertSubscriberService expects, with
    the PascalCase keys of its AlertEventPayload.
    """

    def __init__(self, client: redis.Redis) -> None:
        self._redis = client

    def publish(
        self,
        *,
        title: str,
        message: str,
        source: str,
        severity: str,
        underlying: str | None = None,
        symbol: str | None = None,
        run_id: int | None = None,
    ) -> None:
        payload = {
            "Title": title,
            "Message": message,
            "Source": source,
            "Severity": severity,
            "Underlying": underlying,
            "Symbol": symbol,
            "SimulationRunId": run_id,
        }
        try:
            self._redis.publish(ALERT_CHANNEL, json.dumps(payload))
        except redis.RedisError as exc:
            # Reporting must never be louder than the thing it reports on.
            log.warning("could not publish '%s': %s", title, exc)


# --------------------------------------------------------------------------- #
# the poller
# --------------------------------------------------------------------------- #
SEVERITY_ICON = {
    "info": "ℹ️",
    "success": "✅",
    "warning": "⚠️",
    "error": "🔴",
}


# A stop someone or something chose: the API's "Stopped by <user>" for a
# person, the market-hours closes, and the risk guard's rules ("Stop loss hit:
# …", "Leg target hit: …", "Stop-loss on NSE:…: …"). Any of these explains a
# short run even when no one is recorded in stoppedBy.
_DELIBERATE_STOP = re.compile(
    r"^(Stopped by |Market closed|MCX closed)"
    r"|\b(stop-loss|stop loss|trailing stop|target)( hit\b| on )",
    re.IGNORECASE,
)


class Watcher:
    """
    Diffs successive API snapshots and publishes what changed.

    Two endpoints, deliberately used differently:

      /api/Strategy/runs        — LiveRunHistoryBuilder, entirely AsNoTracking,
                                  no writes and no locks. Cheap; polled every tick.
      /api/Strategy/runs/{}/live — reaches PaperTradingService.GetPaperPositionsAsync,
                                  which takes the run's SimulationRunLocks gate — the
                                  same mutex the order/fill path uses — marks the open
                                  legs to market and SaveChangesAsync()es them.

    The second one is what carries per-leg detail, so it cannot be avoided, but it
    can be made rare: the cheap list already reports openPositions and trades per
    run, and a leg cannot open or close without moving one of those two counters.
    So the gate is touched only when a run's counters actually change — plus a slow
    reconcile so a missed transition cannot go unnoticed forever.

    For scale: the web console polls this same endpoint every 2s per live run, so
    even the reconcile is a small fraction of the load the platform already carries.
    """

    def __init__(
        self,
        api: ApiClient,
        publisher: AlertPublisher,
        reconcile_seconds: float = 120.0,
    ) -> None:
        self._api = api
        self._publisher = publisher
        self._reconcile_seconds = reconcile_seconds

        # runId -> the run object as last seen
        self._runs: dict[int, dict[str, Any]] = {}
        # runId -> {positionId: status}
        self._positions: dict[int, dict[int, str]] = {}
        # runId -> (openPositions, trades) as last seen on the cheap list
        self._counters: dict[int, tuple[int, int]] = {}
        # runId -> monotonic time of the last /live call
        self._last_detail: dict[int, float] = {}
        # connector key -> (display name, running) as last seen; None until read.
        self._feeds: dict[str, tuple[str, bool]] | None = None
        # Runs known to be over: already stopped when first read, or whose stop
        # was reported. None until a run list has been read at all, so a failed
        # first read cannot make every old run look newly stopped.
        self._stopped: set[int] | None = None
        self._baselined = False
        self.detail_calls = 0

    @staticmethod
    def _counter_of(run: dict[str, Any]) -> tuple[int, int]:
        def as_int(value: Any) -> int:
            try:
                return int(value or 0)
            except (TypeError, ValueError):
                return 0

        return as_int(run.get("openPositions")), as_int(run.get("trades"))

    # -- snapshots ---------------------------------------------------------- #
    def _fetch_runs(self) -> dict[int, dict[str, Any]] | None:
        runs = self._api.get("/api/Strategy/runs")
        if not isinstance(runs, list):
            return None
        return {int(r["runId"]): r for r in runs if r.get("runId") is not None}

    def _fetch_live(self, run_id: int) -> dict[str, Any] | None:
        """The only call that touches the run's gate. Kept deliberately rare."""
        self.detail_calls += 1
        self._last_detail[run_id] = time.monotonic()
        live = self._api.get(f"/api/Strategy/runs/{run_id}/live")
        return live if isinstance(live, dict) else None

    def _needs_detail(self, run_id: int, run: dict[str, Any]) -> bool:
        """
        True when the cheap list says something about this run's book moved, or
        when it has been long enough that a reconcile is due.
        """
        counter = self._counter_of(run)
        if self._counters.get(run_id) != counter:
            return True
        last = self._last_detail.get(run_id)
        return last is None or (time.monotonic() - last) >= self._reconcile_seconds

    def _fetch_feeds(self) -> dict[str, tuple[str, bool]] | None:
        """
        Every live feed, by connector key: (display name, running).

        Read from /api/Feeds, which lists each connector's feed. Until
        2026-09-15 this read /api/Ingestor/status, which is the FYERS feed
        alone: starting or stopping Dhan's feed sent nothing to Telegram.
        An API too old for /api/Feeds still answers the ingestor endpoint,
        read as the FYERS feed.
        """
        feeds = self._api.get("/api/Feeds")
        if isinstance(feeds, list):
            result = {}
            for feed in feeds:
                key = str(feed.get("key") or "").strip()
                if key:
                    result[key] = (str(feed.get("displayName") or key), bool(feed.get("isRunning")))
            return result
        status = self._api.get("/api/Ingestor/status")
        if not isinstance(status, dict) or "isRunning" not in status:
            return None
        return {"fyers": ("FYERS", bool(status["isRunning"]))}

    # -- baseline ----------------------------------------------------------- #
    def baseline(self) -> dict[str, Any]:
        """Record the world as it is, alerting on nothing."""
        runs = self._fetch_runs()
        if runs is not None:
            self._stopped = self._inactive(runs)
        runs = runs or {}
        self._runs = runs
        for run_id, run in runs.items():
            self._counters[run_id] = self._counter_of(run)
            if run.get("isActive"):
                live = self._fetch_live(run_id)
                self._positions[run_id] = self._position_states(live)
        self._feeds = self._fetch_feeds()
        self._baselined = True

        active = [r for r in runs.values() if r.get("isActive")]
        return {
            "runs": len(runs),
            "active": len(active),
            "active_runs": active,
            # Legs are tracked whatever their status, so that a leg already
            # closed is not re-announced; only the open ones are worth counting.
            "open_positions": sum(
                sum(1 for status in legs.values() if status.lower() == "open")
                for legs in self._positions.values()
            ),
            "feeds": self._feeds,
        }

    @staticmethod
    def _position_states(live: dict[str, Any] | None) -> dict[int, str]:
        if not live:
            return {}
        states: dict[int, str] = {}
        for position in live.get("positions") or []:
            pid = position.get("id")
            if pid is None:
                continue
            states[int(pid)] = str(position.get("status") or "Unknown")
        return states

    # -- the tick ----------------------------------------------------------- #
    def tick(self) -> None:
        if not self._baselined:
            self.baseline()
            return

        runs = self._fetch_runs()
        if runs is None:
            return  # a transient API problem; try again next tick

        self._diff_runs(runs)
        self._diff_feeds()
        self._runs = runs

    # -- runs --------------------------------------------------------------- #
    @staticmethod
    def _inactive(runs: dict[int, dict[str, Any]]) -> set[int]:
        return {run_id for run_id, run in runs.items() if not run.get("isActive")}

    def _diff_runs(self, runs: dict[int, dict[str, Any]]) -> None:
        if self._stopped is None:
            # The baseline could not read the runs; this reading stands in for it.
            self._stopped = self._inactive(runs)

        for run_id, run in runs.items():
            before = self._runs.get(run_id)
            was_active = bool(before and before.get("isActive"))
            is_active = bool(run.get("isActive"))

            if is_active:
                # Live again: a stopped wizard run can be deployed again under its id.
                self._stopped.discard(run_id)

            if is_active and not was_active:
                self._alert_run_started(run)
                # Seed the leg map so the opening legs are reported as they
                # appear rather than swallowed by a baseline.
                self._positions.setdefault(run_id, {})

            if is_active and self._needs_detail(run_id, run):
                self._diff_positions(run_id, run)

            if was_active and not is_active:
                # One last look before the run leaves the active set, so a leg
                # closed by the stop itself is still reported.
                if self._needs_detail(run_id, run):
                    self._diff_positions(run_id, run)
                self._alert_run_stopped(run)
                self._positions.pop(run_id, None)
                self._last_detail.pop(run_id, None)
                self._stopped.add(run_id)
            elif not is_active and self._ended_unseen(run_id, run):
                # Started and ended between two polls, so it was never seen
                # live. On 24 Sep sixteen runners died 1-5 s after starting;
                # at one poll every 5 s most would have left no message at
                # all, and while this process runs the API keeps its own
                # "X started on Y" off Telegram. One stop message tells it whole.
                self._alert_run_stopped(run)
                self._stopped.add(run_id)

            self._counters[run_id] = self._counter_of(run)

    def _ended_unseen(self, run_id: int, run: dict[str, Any]) -> bool:
        """
        True for a run that is over and was never reported: not one already
        stopped when this process first looked, and not an alerts-only run,
        which has no runner of its own and never had a start message either.
        A row still being set up has no stop time yet and waits for one.
        """
        return (
            self._stopped is not None
            and run_id not in self._stopped
            and bool(run.get("stoppedUtc"))
            and run.get("role") != "alerts"
        )

    def _alert_run_started(self, run: dict[str, Any]) -> None:
        name = strategy_label(run)
        underlying = run.get("underlying", "?")
        lines = [
            f"▶️ {esc(account_tag(run))}<b>Strategy started</b> — <b>{esc(name)}</b>",
            "",
            f"Underlying: <b>{esc(underlying)}</b>  ({esc(run.get('spotSymbol', '—'))})",
            f"Quantity:   {esc(qty_line(run.get('lots'), run.get('lotSize')))}",
            f"Started:    {esc(ist(run.get('startedUtc')))}",
            f"By:         {esc(run.get('userName', '—'))}   ·   run #{run.get('runId')}",
        ]
        risk = (run.get("risk") or {}).get("overall") or {}
        if risk.get("stopLoss") or risk.get("target"):
            stop = plain(risk["stopLoss"]) if risk.get("stopLoss") else "—"
            target = plain(risk["target"]) if risk.get("target") else "—"
            lines.append(f"Risk:       SL {stop}  ·  target {target}")

        self._publisher.publish(
            title=f"{account_tag(run)}Strategy started · {name} · {underlying}",
            message="\n".join(lines),
            source="strategyrun",
            severity="success",
            underlying=underlying,
            symbol=run.get("spotSymbol"),
            run_id=run.get("runId"),
        )

    def _alert_run_stopped(self, run: dict[str, Any]) -> None:
        name = strategy_label(run)
        underlying = run.get("underlying", "?")
        net = float(run.get("netPnl") or 0)
        verdict = "profit" if net > 0 else ("loss" if net < 0 else "flat")

        # LiveRunHistoryBuilder sets NetPnl = realized exactly — it never folds in
        # unrealized — so printing both as separate lines would just say the same
        # number twice. Unrealized is forced to 0 once a run is inactive, and
        # CapitalUsed goes null; neither is worth a line then.
        lines = [
            f"⏹️ {esc(account_tag(run))}<b>Strategy stopped</b> — <b>{esc(name)}</b> · {esc(underlying)}",
            "",
            f"Net P&amp;L:   <b>{esc(money(net))}</b>  ({verdict}, realized)",
        ]
        unrealized = float(run.get("unrealizedPnl") or 0)
        if unrealized:
            lines.append(f"Unrealized: {esc(money(unrealized))}  (legs left open)")
        lines += [
            f"Trades:     {run.get('trades', 0)} closed   ·   still open: {run.get('openPositions', 0)}",
            f"Quantity:   {esc(qty_line(run.get('lots'), run.get('lotSize')))}",
        ]
        if run.get("capitalUsed") is not None:
            lines.append(f"Capital:    {esc(plain(run['capitalUsed']))}")
        lines += [
            "",
            f"Ran for:    {esc(duration(run.get('durationSeconds')))}",
            f"Started:    {esc(ist(run.get('startedUtc')))}",
            f"Stopped:    {esc(ist(run.get('stoppedUtc')))}",
        ]
        if run.get("stopReason"):
            lines.append(f"Reason:     {esc(run['stopReason'])}")
        if run.get("stoppedBy"):
            lines.append(f"Stopped by: {esc(run['stoppedBy'])}")
        lines.append(f"Run:        #{run.get('runId')}")

        # A runner that died, or a run that lasted under a minute with nobody
        # and no rule stopping it, is not a result: it is a missing run. On
        # 24 Sep sixteen died 1-5 s after starting (a 429 on sign-in), and
        # their "stopped · ₹0.00" at severity info sat among a hundred ordinary
        # messages until 11:20. Short alone is not dead, though: a run a person
        # stopped after 20 s, or one a risk rule closed at once, ended on
        # purpose and must not be called missing.
        reason = str(run.get("stopReason") or "")
        died = reason.startswith("Runner exited")
        try:
            brief = run.get("durationSeconds") is not None and float(run["durationSeconds"]) < 60
        except (TypeError, ValueError):
            brief = False
        unexplained = (
            str(run.get("stoppedBy") or "").strip().lower() in ("", "runner")
            and not _DELIBERATE_STOP.search(reason)
        )
        if died or (brief and unexplained):
            severity = "warning"
            lines.insert(1, "⚠️ It ended by itself, not by a rule or a person — this run is missing, not finished.")
        else:
            severity = "success" if net > 0 else ("warning" if net < 0 else "info")

        self._publisher.publish(
            title=f"{account_tag(run)}Strategy stopped · {name} · {underlying} · {money(net)}",
            message="\n".join(lines),
            source="strategyrun",
            severity=severity,
            underlying=underlying,
            symbol=run.get("spotSymbol"),
            run_id=run.get("runId"),
        )

    # -- positions ----------------------------------------------------------- #
    def _diff_positions(self, run_id: int, run: dict[str, Any]) -> None:
        """
        Collect everything that moved on this run in this tick, then send ONE
        message about it.

        A strategy does not open one leg, it opens a position: FulcrumBuy enters
        a straddle, an adjustment closes two legs and opens two more. Reporting
        each leg separately put three or four messages in the group for a single
        decision, in arrival order, with nothing tying them together - which is
        exactly the moment the desk most needs to see one thing.
        """
        live = self._fetch_live(run_id)
        if live is None:
            return

        known = self._positions.setdefault(run_id, {})
        seen: dict[int, str] = {}
        opened: list[dict[str, Any]] = []
        closed: list[dict[str, Any]] = []
        # 27 Sep: a leg ticked "carry forward" leaves its run at the close for
        # the owner's manual book. It was not sold, so reporting it as a close
        # ("closed · ₹0") would tell the desk a position was exited that is in
        # fact being held overnight.
        carried: list[dict[str, Any]] = []

        for position in live.get("positions") or []:
            pid = position.get("id")
            if pid is None:
                continue
            pid = int(pid)
            status = str(position.get("status") or "Unknown")
            seen[pid] = status
            previous = known.get(pid)

            if previous is None:
                # A leg already closed the first time we see it was opened and
                # closed between two polls; report it as the close it is.
                if status.lower() == "open":
                    opened.append(position)
                elif status.lower() == "carried":
                    carried.append(position)
                else:
                    closed.append(position)
            elif previous != status and status.lower() != "open":
                (carried if status.lower() == "carried" else closed).append(position)

        # A leg that vanished from the payload entirely counts as closed, but we
        # have no closing numbers for it, so say only what is true.
        vanished = [
            pid for pid, previous in known.items()
            if pid not in seen and previous.lower() == "open"
        ]

        self._positions[run_id] = seen

        if opened or closed or vanished or carried:
            self._alert_position_change(run, live, opened, closed, vanished, carried)

    @staticmethod
    def _contract(position: dict[str, Any]) -> str:
        contract = position.get("contract") or {}
        return str(contract.get("label") or position.get("symbol") or "?")

    @staticmethod
    def _leg_line(position: dict[str, Any], closing: bool) -> list[str]:
        """One leg, as two lines: what it is, then what it cost or made."""
        side = str(position.get("side") or "?").upper()
        label = Watcher._contract(position)
        qty = qty_line(position.get("lots"), position.get("lotSize"), position.get("quantity"))

        head = f"  <b>{esc(side)}</b> {esc(label)}"
        if closing:
            pnl = float(position.get("pnl") or 0)
            # The sell price is the closing order's fill (exitPrice). A closed leg has no live mark, so its "ltp" is
            # null: until 19 Nov 2026 every close alert read "177.65 -> None". The mark is only a fallback for an
            # API that sends no exitPrice, and a dash says plainly when neither is known.
            sold = position.get("exitPrice")
            if sold is None:
                sold = position.get("ltp")
            body = (
                f"     {esc(qty)} · {esc(position.get('entryPrice'))} -> "
                f"<b>{esc(sold if sold is not None else '—')}</b> · {esc(money(pnl))}"
            )
        else:
            body = (
                f"     {esc(qty)} @ <b>{esc(position.get('entryPrice'))}</b>"
                f" · LTP {esc(position.get('ltp'))}"
            )
        return [head, body]

    def _alert_position_change(
        self,
        run: dict[str, Any],
        live: dict[str, Any],
        opened: list[dict[str, Any]],
        closed: list[dict[str, Any]],
        vanished: list[int],
        carried: list[dict[str, Any]] | None = None,
    ) -> None:
        """
        Everything one run did in one tick, as a single message.

        Opens and closes share a message on purpose: an adjustment IS a close and
        an open, and splitting it hides the very thing worth seeing - that the
        strategy rolled, and at what.
        """
        name = strategy_label(run)
        underlying = run.get("underlying", "?")
        pnl = live.get("pnl") or {}
        realized_now = sum(float(p.get("pnl") or 0) for p in closed)

        # The headline names the shape of the move, so the first line alone says
        # what happened without reading the legs.
        carried = carried or []
        if opened and closed:
            icon = "🔁"
            what = f"rolled - {len(closed)} out, {len(opened)} in"
        elif opened:
            icon = "🟢"
            what = f"{len(opened)} leg{'s' if len(opened) != 1 else ''} opened"
        elif closed or vanished:
            total = len(closed) + len(vanished)
            icon = "✅" if realized_now > 0 else ("🔻" if realized_now < 0 else "⚪")
            what = f"{total} leg{'s' if total != 1 else ''} closed"
        else:
            icon = "🌙"
            what = ""
        if carried:
            moved = f"{len(carried)} leg{'s' if len(carried) != 1 else ''} carried forward"
            what = f"{what}, {moved}" if what else f"{moved} to the manual book"

        lines = [f"{icon} {esc(account_tag(run))}<b>{esc(name)}</b> · {esc(underlying)} - {esc(what)}", ""]

        if closed:
            lines.append("<b>Closed</b>")
            for position in closed:
                lines += self._leg_line(position, closing=True)
            if len(closed) > 1:
                lines.append(f"     <b>= {esc(money(realized_now))}</b>")
            lines.append("")

        if vanished:
            ids = ", ".join(f"#{v}" for v in vanished)
            lines.append(f"<b>Closed</b> (no closing price recorded): {esc(ids)}")
            lines.append("")

        if opened:
            lines.append("<b>Opened</b>")
            for position in opened:
                lines += self._leg_line(position, closing=False)
            lines.append("")

        if carried:
            # No exit and no P&L here: the leg is held overnight in the owner's
            # manual book, at this entry, and its P&L is the book's from now on.
            lines.append("<b>Carried forward</b> to the manual book")
            for position in carried:
                side = str(position.get("side") or "?").upper()
                qty = qty_line(position.get("lots"), position.get("lotSize"), position.get("quantity"))
                lines.append(f"  <b>{esc(side)}</b> {esc(Watcher._contract(position))}")
                lines.append(f"     {esc(qty)} @ <b>{esc(position.get('entryPrice'))}</b> · held overnight")
            lines.append("")

        open_legs = sum(
            1 for p in (live.get("positions") or [])
            if str(p.get("status") or "").lower() == "open"
        )
        lines += [
            f"Run P&amp;L: <b>{esc(money(pnl.get('total')))}</b>"
            f"  (realized {esc(money(pnl.get('realized')))})",
            f"Open now:  {open_legs}   ·   spot {esc(live.get('spotLtp') if live.get('spotLtp') is not None else '—')}",
            f"Run #{run.get('runId')} · {esc(ist(datetime.now(timezone.utc).isoformat()))}",
        ]

        severity = "info"
        if closed and not opened:
            severity = "success" if realized_now > 0 else ("warning" if realized_now < 0 else "info")

        self._publisher.publish(
            title=f"{account_tag(run)}{name} · {underlying} · {what}",
            message=chr(10).join(lines),
            source="strategyrun",
            severity=severity,
            underlying=underlying,
            symbol=run.get("spotSymbol"),
            run_id=run.get("runId"),
        )


    # -- market data --------------------------------------------------------- #
    def _diff_feeds(self) -> None:
        """One message per feed that started or stopped since the last tick."""
        feeds = self._fetch_feeds()
        if feeds is None:
            return  # a transient API problem; try again next tick
        before = self._feeds
        self._feeds = feeds
        if before is None:
            return  # first reading is the baseline, not a transition

        running_now = [name for name, running in feeds.values() if running]
        at = ist(datetime.now(timezone.utc).isoformat())

        for key, (name, running) in feeds.items():
            was = before.get(key)
            if was is None or was[1] == running:
                continue  # a feed first seen now, or unchanged

            if running:
                title = f"{name} feed started"
                lines = [f"📡 <b>{esc(name)} feed started</b>", "", f"Live data from {esc(name)} is flowing into the platform."]
                severity = "success"
                if len(running_now) > 1:
                    # Bars and latest quotes are kept per symbol, not per vendor.
                    lines += ["", f"⚠️ {len(running_now)} feeds are running ({esc(', '.join(running_now))}). "
                                  "Keep one: two feeds on the same contracts build one bar from two vendors' volume."]
                    severity = "warning"
            else:
                title = f"{name} feed stopped"
                lines = [f"🛑 <b>{esc(name)} feed stopped</b>", ""]
                if running_now:
                    lines.append(f"Still feeding: {esc(', '.join(running_now))}.")
                else:
                    lines.append("No feed is running now. Live quotes and any running strategy will go stale "
                                 "until one is started.")
                severity = "warning"

            self._publisher.publish(
                title=title,
                message="\n".join(lines) + f"\nAt: {at}",
                source="process",
                severity=severity,
            )


# --------------------------------------------------------------------------- #
# the forwarder
# --------------------------------------------------------------------------- #
# The API itself notifies on a run stopping (StrategyController's stop endpoint)
# with a one-line message (and did on a deploy, until that endpoint went). The poller in this process reports
# the same two moments with the whole picture — net P&L, realized, trades,
# duration, reason — so forwarding both puts two messages in the group for one
# event. Drop the terse one and keep ours.
#
# Deliberately narrow: it must not swallow "Feed stalled — X on Y", "Feed
# recovered — X on Y" or the kill-switch alerts, which nothing here duplicates.
_SUPERSEDED_BY_POLLER = re.compile(r"\b(started|stopped) on \b")


def is_superseded(payload: dict[str, Any]) -> bool:
    source = str(payload.get("Source") or payload.get("source") or "").lower()
    if source != "strategyrun":
        return False
    title = str(payload.get("Title") or payload.get("title") or "")
    if title.startswith(("Strategy started", "Strategy stopped")):
        return False  # one of ours
    return bool(_SUPERSEDED_BY_POLLER.search(title))


def is_record_only(payload: dict[str, Any]) -> bool:
    """
    Published to be kept on the record, not sent (ISystemNotifier.RecordAsync):
    the runners' repeated feed-stall reports beyond the first per underlying.
    The API's subscriber writes the row and skips Telegram; a forwarder that
    sent them anyway would bring back the 572 messages of 25 Sep 2026.
    """
    return payload.get("RecordOnly") is True


# The first character of every message this process formats. A heading missing
# here is escaped as if it were backend plain text: through the forwarder a
# roll ("🔁") and the startup summary ("🔔") arrived as literal "<b>" tags
# (found in review on 27 Sep). The API's alert subscriber keeps the same list
# (TelegramHtml.NotifierHeadings, and a test holds the two equal).
OWN_HEADINGS = ("▶️", "⏹️", "🔁", "🟢", "🔴", "✅", "🔻", "⚪", "📡", "🛑", "🔔", "🌙")


def ira_section(payload: dict[str, Any]) -> tuple[str, str]:
    """(section, severity) of an alerts:new payload in the owner's Ira feed, by the API's own routing (strategy
    runs and risk to the trades side, the rest to the system side)."""
    source = str(payload.get("Source") or payload.get("source") or "").lower()
    severity = str(payload.get("Severity") or payload.get("severity") or "info").lower()
    section = {"strategyrun": "Trades", "risk": "Risk", "process": "System", "connector": "System",
               "system": "System"}.get(source, "Trades")
    level = "high" if severity in ("critical", "high", "error") else "warn" if severity.startswith("warn") else "info"
    return section, level


def render_for_telegram(payload: dict[str, Any]) -> str:
    """
    Turn an alerts:new payload into a Telegram message.

    Messages this process publishes are already formatted HTML, so they pass
    through as-is. Anything published by the backend is plain text and gets a
    heading built from its title and severity.
    """
    title = payload.get("Title") or payload.get("title") or "Alert"
    message = payload.get("Message") or payload.get("message") or ""
    severity = str(payload.get("Severity") or payload.get("severity") or "info").lower()

    # Our own messages carry their own heading and markup.
    if message.lstrip().startswith(OWN_HEADINGS):
        return message

    icon = SEVERITY_ICON.get(severity, "ℹ️")
    parts = [f"{icon} <b>{esc(title)}</b>"]
    if message:
        parts += ["", esc(message)]

    context = []
    underlying = payload.get("Underlying") or payload.get("underlying")
    symbol = payload.get("Symbol") or payload.get("symbol")
    run_id = payload.get("SimulationRunId") or payload.get("simulationRunId")
    if underlying and underlying != "UNKNOWN":
        context.append(f"Underlying: {esc(underlying)}")
    if symbol:
        context.append(f"Symbol: {esc(symbol)}")
    if run_id:
        context.append(f"Run: #{run_id}")
    if context:
        parts += ["", "  ·  ".join(context)]

    return "\n".join(parts)


def forwarder_loop(
    config: Config,
    telegram: Telegram,
    stop: threading.Event,
) -> None:
    """Subscribe to alerts:new and send everything that arrives to Telegram."""
    while not stop.is_set():
        try:
            client = redis.Redis(
                host=config.redis_host,
                port=config.redis_port,
                db=config.redis_db,
                password=config.redis_password,
                decode_responses=True,
            )
            pubsub = client.pubsub(ignore_subscribe_messages=True)
            pubsub.subscribe(ALERT_CHANNEL)
            log.info("forwarder subscribed to %s", ALERT_CHANNEL)

            while not stop.is_set():
                message = pubsub.get_message(timeout=1.0)
                if not message or message.get("type") != "message":
                    continue
                try:
                    payload = json.loads(message["data"])
                except (ValueError, TypeError):
                    log.warning("ignoring a malformed alert payload")
                    continue
                if not isinstance(payload, dict):
                    continue
                title = payload.get("Title") or payload.get("title") or "Alert"
                if is_record_only(payload):
                    log.debug("not forwarded (record only): %s", title)
                    continue
                if is_superseded(payload):
                    log.debug("suppressed (the poller reports this in full): %s", title)
                    continue
                if telegram.send(render_for_telegram(payload), *ira_section(payload)):
                    log.info("delivered to Telegram: %s", title)
                else:
                    log.error("NOT delivered to Telegram: %s", title)
        except redis.RedisError as exc:
            if stop.is_set():
                return
            log.warning("forwarder lost Redis (%s); reconnecting in 5s", exc)
            stop.wait(5)
        except Exception:  # noqa: BLE001 - the forwarder must never die quietly
            log.exception("forwarder hit an unexpected error; restarting in 5s")
            stop.wait(5)


# --------------------------------------------------------------------------- #
# entry point
# --------------------------------------------------------------------------- #
def startup_summary(snapshot: dict[str, Any]) -> str:
    lines = [
        "🔔 <b>Notifier online</b>",
        "",
        "Watching for: strategy start/stop, position open/close, each live feed's start/stop.",
        "",
        f"Live runs now: <b>{snapshot['active']}</b>   ·   open positions: <b>{snapshot['open_positions']}</b>",
    ]
    feeds = snapshot.get("feeds")
    if feeds:
        lines.append("Market data: " + " · ".join(
            f"{esc(name)} {'running' if running else 'stopped'}" for name, running in feeds.values()))

    for run in snapshot.get("active_runs", []):
        lines.append(
            f"  · #{run.get('runId')} {esc(strategy_label(run))} "
            f"· {esc(run.get('underlying'))} · {esc(money(run.get('netPnl')))}"
        )

    lines += ["", "<i>These were already running, so no start alerts were sent for them.</i>"]
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--interval", type=float, default=5.0, help="seconds between polls")
    parser.add_argument(
        "--reconcile",
        type=float,
        default=120.0,
        help="seconds before a live run's legs are re-read even if its counters did not move",
    )
    parser.add_argument("--once", action="store_true", help="baseline, summarise, exit")
    parser.add_argument("--dry-run", action="store_true", help="log instead of sending")
    parser.add_argument("--no-forward", action="store_true", help="do not forward others' events")
    parser.add_argument("--quiet-start", action="store_true", help="skip the startup summary")
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args(argv)

    logging.basicConfig(
        level=logging.DEBUG if args.verbose else logging.INFO,
        format="%(asctime)s  %(levelname)-7s %(message)s",
        datefmt="%H:%M:%S",
    )
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8")
        except Exception:  # noqa: BLE001 - a plain console is not a failure
            pass

    config = Config(load_env(REPO_ROOT / ".env"))
    install_token_filter(config.bot_token)
    if not config.telegram_configured and not args.dry_run:
        log.error(
            "TELEGRAM_BOT_TOKEN / TELEGRAM_CHAT_ID are not set in .env — "
            "nothing could be delivered. Use --dry-run to test without them."
        )
        return 2

    redis_client = redis.Redis(
        host=config.redis_host,
        port=config.redis_port,
        db=config.redis_db,
        password=config.redis_password,
        decode_responses=True,
    )
    try:
        redis_client.ping()
    except redis.RedisError as exc:
        log.error("cannot reach Redis at %s:%s — %s", config.redis_host, config.redis_port, exc)
        return 2

    api = ApiClient(config)
    try:
        api.login()
    except Exception as exc:  # noqa: BLE001 - report clearly and stop
        log.error("cannot sign in to the API at %s — %s", config.api_base, exc)
        return 2

    telegram = Telegram(config, dry_run=args.dry_run)
    watcher = Watcher(api, AlertPublisher(redis_client), reconcile_seconds=args.reconcile)

    stop = threading.Event()

    def handle_signal(*_: Any) -> None:
        log.info("stopping…")
        stop.set()

    signal.signal(signal.SIGINT, handle_signal)
    try:
        signal.signal(signal.SIGTERM, handle_signal)
    except (AttributeError, ValueError):
        pass  # SIGTERM is not settable everywhere on Windows

    forwarder: threading.Thread | None = None
    if not args.no_forward:
        forwarder = threading.Thread(
            target=forwarder_loop, args=(config, telegram, stop), daemon=True
        )
        forwarder.start()
        # Let the subscription land before anything is published, so the
        # startup summary is not missed.
        time.sleep(1.0)

    snapshot = watcher.baseline()
    log.info(
        "baseline: %s runs (%s live), %s open positions, feeds=%s",
        snapshot["runs"],
        snapshot["active"],
        snapshot["open_positions"],
        {key: running for key, (_, running) in (snapshot["feeds"] or {}).items()},
    )

    if not args.quiet_start:
        if args.no_forward:
            telegram.send(startup_summary(snapshot))
        else:
            AlertPublisher(redis_client).publish(
                title="Notifier online",
                message=startup_summary(snapshot),
                source="process",
                severity="info",
            )

    if args.once:
        # Give the forwarder room to pick the summary off the channel and get it
        # through Telegram's rate-limit gap before the process goes away.
        time.sleep(6)
        stop.set()
        if forwarder is not None:
            forwarder.join(timeout=5)
        return 0

    log.info(
        "polling every %.1fs, reconciling legs every %.0fs — Ctrl+C to stop",
        args.interval,
        args.reconcile,
    )
    ticks = 0
    began = time.monotonic()
    while not stop.is_set():
        started = time.monotonic()
        try:
            watcher.tick()
        except Exception:  # noqa: BLE001 - a bad tick must not end the process
            log.exception("poll failed; continuing")
        ticks += 1
        if ticks % 120 == 0:
            minutes = (time.monotonic() - began) / 60
            log.info(
                "%d polls in %.1f min · %d detail reads (the only calls that touch a run's gate)",
                ticks,
                minutes,
                watcher.detail_calls,
            )
        elapsed = time.monotonic() - started
        stop.wait(max(0.5, args.interval - elapsed))

    if forwarder is not None:
        forwarder.join(timeout=3)
    log.info("stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
