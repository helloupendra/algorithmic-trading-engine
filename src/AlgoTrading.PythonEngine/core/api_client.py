"""
core/api_client.py

Authenticated HTTP access to AlgoTrading.Api.

Every API endpoint now requires a bearer token, so the engine signs in as a
dedicated service account and attaches the token to each request. Tokens are
short-lived, so the session refreshes automatically: a 401 triggers one re-login
and a single retry, which also covers the case where the API was restarted with
a new signing key.

Usage — the session is a drop-in replacement for `requests.Session()`:

    from core.api_client import build_session
    http = build_session()
    http.get(f"{API_BASE_URL}/api/LiveData/watchlist")

or, for one-off calls in the operational tools:

    from core.api_client import api_get, api_post, api_delete
"""

from __future__ import annotations

import logging
import os
import threading
import time
from datetime import datetime, timezone
from typing import Any, Optional

import requests

from core.config import API_BASE_URL, VERIFY_SSL
from core.tls import tls_verify

logger = logging.getLogger(__name__)

# Requests that must never carry (or trigger) authentication.
_AUTH_PATHS = ("/api/UserAuth/login", "/api/UserAuth/refresh")

# How long a runner will wait for its turn at the sign-in limiter before giving
# up. Long enough for a whole morning's worth of runners to file through ten a
# minute, short enough that a genuinely broken API is still reported today.
LOGIN_WAIT_SECONDS = float(os.getenv("ENGINE_LOGIN_WAIT_SECONDS", "300"))


def _retry_after_seconds(response: requests.Response) -> Optional[float]:
    """The server's own Retry-After, in seconds, when it sent a usable one."""
    raw = response.headers.get("Retry-After")
    if not raw:
        return None
    try:
        return max(0.0, float(raw.strip()))
    except ValueError:
        # The header may be an HTTP date; the caller's backoff covers that.
        return None


class ServiceCredentialsError(RuntimeError):
    """Raised when the engine has no usable service credentials."""


class _TokenProvider:
    """
    Fetches and caches an account's access token, thread-safely. Without
    explicit credentials it signs in as the engine service account
    (ENGINE_SERVICE_USERNAME / ENGINE_SERVICE_PASSWORD).
    """

    def __init__(self, username: Optional[str] = None, password: Optional[str] = None,
                 *, base_url: Optional[str] = None, verify_ssl: bool | str | None = None) -> None:
        self.base_url = (base_url or API_BASE_URL).rstrip("/")
        self.verify = tls_verify(VERIFY_SSL if verify_ssl is None else verify_ssl)
        self._token: Optional[str] = None
        self._lock = threading.Lock()
        self._username = (username or "").strip() or None
        self._password = password or None

    def _credentials(self) -> tuple[str, str]:
        if self._username and self._password:
            return self._username, self._password

        username = (os.getenv("ENGINE_SERVICE_USERNAME") or "").strip()
        password = os.getenv("ENGINE_SERVICE_PASSWORD") or ""

        if not username or not password:
            raise ServiceCredentialsError(
                "ENGINE_SERVICE_USERNAME / ENGINE_SERVICE_PASSWORD are not set.\n"
                "  The API now requires authentication for every endpoint.\n"
                "  Add both to the repo-root .env (see .env.example), then restart\n"
                "  the API so it provisions the service account."
            )
        return username, password

    def get(self, force_refresh: bool = False) -> str:
        with self._lock:
            if self._token and not force_refresh:
                return self._token

            username, password = self._credentials()
            response = self._sign_in(username, password)

            if response.status_code == 400 or response.status_code == 401:
                hint = (
                    "Check the username/password you passed."
                    if self._username
                    else "Check ENGINE_SERVICE_PASSWORD in .env matches the account."
                )
                raise ServiceCredentialsError(f"Account '{username}' was rejected by the API. {hint}")
            response.raise_for_status()

            token = response.json().get("accessToken")
            if not token:
                raise ServiceCredentialsError("Login succeeded but returned no access token.")

            self._token = token
            return token

    def _sign_in(self, username: str, password: str) -> requests.Response:
        """
        Sign in, waiting out the API's sign-in limiter rather than dying on it.

        The limiter allows ten sign-ins a minute, which is plenty for people and
        was plenty for one strategy at a time. On 2026-09-24 the morning job
        started twenty-six runners; each one signs in as it boots, and every
        runner after the tenth was refused with 429 and exited — fifteen of the
        day's runs never traded, and the log said "Too Many Requests" in a
        stack trace nobody reads until the evening.

        A refusal to start is not a failure to be reported; it is a queue. The
        wait comes from the server's own Retry-After when it sends one.
        """
        deadline = time.monotonic() + LOGIN_WAIT_SECONDS
        attempt = 0

        while True:
            response = requests.post(
                f"{self.base_url}/api/UserAuth/login",
                json={"userNameOrEmail": username, "password": password},
                timeout=15,
                verify=self.verify,
            )

            if response.status_code != 429 or time.monotonic() >= deadline:
                return response

            attempt += 1
            wait = _retry_after_seconds(response)
            if wait is None:
                # No Retry-After: back off, but never sleep past the deadline.
                wait = min(2 ** attempt, 20)
            wait = max(1.0, min(wait, max(0.0, deadline - time.monotonic())))
            if wait <= 0:
                return response

            logger.warning(
                "The API is rate limiting sign-ins; waiting %.0fs before trying again (attempt %d).",
                wait, attempt,
            )
            time.sleep(wait)

    def clear(self) -> None:
        with self._lock:
            self._token = None


_provider = _TokenProvider()


class AuthenticatedSession(requests.Session):
    """
    A requests.Session that keeps a valid bearer token attached. By default the
    shared service-account provider is used; a session built with its own
    credentials (see PlatformApiClient) carries its own provider.
    """

    def __init__(self, provider: Optional[_TokenProvider] = None) -> None:
        super().__init__()
        self._provider = provider or _provider
        self.verify = self._provider.verify

    def request(self, method: str, url: str, *args: Any, **kwargs: Any) -> requests.Response:  # type: ignore[override]
        # Check before login too: explicit per-request flags cannot weaken TLS.
        kwargs["verify"] = tls_verify(kwargs.get("verify", self.verify))
        # Never attach a token to the login call itself — that would recurse.
        if any(path in str(url) for path in _AUTH_PATHS):
            return super().request(method, url, *args, **kwargs)

        headers = dict(kwargs.pop("headers", None) or {})
        headers["Authorization"] = f"Bearer {self._provider.get()}"

        response = super().request(method, url, *args, headers=headers, **kwargs)

        # Token expired or the API restarted with a new key: re-login once.
        if response.status_code == 401:
            self._provider.clear()
            headers["Authorization"] = f"Bearer {self._provider.get(force_refresh=True)}"
            response = super().request(method, url, *args, headers=headers, **kwargs)

        return response


def build_session(username: Optional[str] = None, password: Optional[str] = None,
                  *, base_url: Optional[str] = None, verify_ssl: bool | str | None = None) -> AuthenticatedSession:
    """
    A session that authenticates every request to the trading API — as the
    engine service account, or as `username` when credentials are given (the
    terminal tools sign in as an admin for the admin-only endpoints).
    """
    verify = tls_verify(VERIFY_SSL if verify_ssl is None else verify_ssl)
    base = (base_url or API_BASE_URL).rstrip("/")
    if (username and password) or base != _provider.base_url or verify != _provider.verify:
        return AuthenticatedSession(_TokenProvider(username, password, base_url=base, verify_ssl=verify))
    return AuthenticatedSession()


# A shared session for the small operational tools, which make one or two calls.
_shared = build_session()


def api_get(url: str, **kwargs: Any) -> requests.Response:
    return _shared.get(url, **kwargs)


def api_post(url: str, **kwargs: Any) -> requests.Response:
    return _shared.post(url, **kwargs)


def api_delete(url: str, **kwargs: Any) -> requests.Response:
    return _shared.delete(url, **kwargs)


def api_put(url: str, **kwargs: Any) -> requests.Response:
    return _shared.put(url, **kwargs)


def utc_query_stamp(value: Any) -> str:
    """
    A moment as ISO 8601 UTC with a "Z" ("2026-09-15T04:01:02.5Z"), for a query
    parameter. Ticks spell the offset out as "+00:00"; requests would encode the
    plus correctly, but one spelling on the wire is one less thing to doubt when
    reading the API's log. Text that does not parse is sent as it came.
    """
    if isinstance(value, datetime):
        moment = value
    else:
        text = str(value or "").strip()
        try:
            moment = datetime.fromisoformat(text[:-1] + "+00:00" if text.endswith(("Z", "z")) else text)
        except ValueError:
            return text
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=timezone.utc)
    return moment.astimezone(timezone.utc).isoformat().replace("+00:00", "Z")


class PlatformApiClient:
    """
    Typed access to the endpoints the engine uses. Signs in as the engine
    service account unless `username`/`password` are given — the backtest
    terminal wrapper passes an admin's credentials because POST
    /api/Backtest/runs is admin-only and the service account is a Trader.

    `replay` is set by a recap run (a Market Replay of a past day). Its quote
    reads then add `replay=true` and are answered from the API's in-memory
    ReplayBook, never from `live_quotes_latest`: the live desk and the replay
    must not see each other's prices. Every other call is unchanged.

    `replay_date` is the day the run replays ("yyyy-mm-dd"), sent as
    `recapDate`: the API answers from its ReplayBook only a run replaying the
    book's day. A recap of any other day (a vendor's evening recap, whose
    prices are the live table's) reads the live table, even while the desk
    replays another day.
    """

    def __init__(self, base_url: str, verify_ssl: bool | str | None = None,
                 username: Optional[str] = None, password: Optional[str] = None,
                 replay: bool = False, replay_date: Optional[str] = None):
        self.base_url = base_url.rstrip("/")
        self.verify_ssl = tls_verify(VERIFY_SSL if verify_ssl is None else verify_ssl)
        self.http = build_session(username, password, base_url=self.base_url, verify_ssl=self.verify_ssl)
        self.replay = bool(replay)
        self.replay_date = replay_date

    def _quote_params(self, params: Optional[dict[str, Any]] = None) -> Optional[dict[str, Any]]:
        """The quote query, plus replay=true and the replayed day for a recap run. A live run's query is untouched."""
        if not self.replay:
            return params
        query = {**(params or {}), "replay": "true"}
        if self.replay_date:
            query["recapDate"] = str(self.replay_date)
        return query

    def get_latest_quote(self, symbol: str) -> dict[str, Any]:
        resp = self.http.get(
            f"{self.base_url}/api/LiveData/latest",
            params=self._quote_params({"symbol": symbol}),
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_all_latest_quotes(self) -> list[dict[str, Any]]:
        """
        Every symbol the ingestor has a quote for. Carries `openInterest` when
        the feed provides it (it is null for symbols the broker sends without
        OI), so callers must treat a missing value as "unknown", not zero.
        In replay mode: every symbol the replay has played so far.
        """
        resp = self.http.get(
            f"{self.base_url}/api/LiveData/latest/all",
            params=self._quote_params(),      # None for a live run: no query at all, as before
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def stop_run(self, run_id: int, flatten: bool = True) -> dict[str, Any]:
        """Stops one run through the same endpoint the console uses, squaring off when asked."""
        resp = self.http.post(
            f"{self.base_url}/api/Strategy/runs/{run_id}/stop",
            json={"flatten": flatten},
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json() if resp.content else {}

    def get_recent_bars(self, symbol: str, resolution: str = "1m", take: int = 1,
                        until_utc: Any = None) -> list[dict[str, Any]]:
        """
        The newest `take` bars, newest first. With `until_utc` (a recap run passes
        its tick's exchange stamp) the newest bars up to that moment instead: the
        stored minutes before it, and the minute still forming as the replay has
        built it so far. Without it nothing changes.
        """
        params: dict[str, Any] = {"symbol": symbol, "resolution": resolution, "take": take}
        if until_utc is not None and until_utc != "":
            params["untilUtc"] = utc_query_stamp(until_utc)
        resp = self.http.get(
            f"{self.base_url}/api/LiveData/bars",
            params=params,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_recent_ticks(self, symbol: str, take: int = 1) -> list[dict[str, Any]]:
        """
        Raw ticks, newest first. Unlike the latest-quote row these carry the
        top-of-book fields (`bidPrice`, `askPrice`, `bidSize`, `askSize`), which
        the broker sends for options but not for index symbols — they arrive as
        null there.
        """
        resp = self.http.get(
            f"{self.base_url}/api/LiveData/ticks",
            params={"symbol": symbol, "take": take},
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def upsert_watchlist(self, symbol: str, priority: int = 50) -> dict[str, Any]:
        payload = {
            "symbol": symbol,
            "dataType": "symbolUpdate",
            "isActive": True,
            "priority": priority
        }

        resp = self.http.post(
            f"{self.base_url}/api/LiveData/watchlist",
            json=payload,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_expiries(self, underlying: str, include_history: bool = False) -> list[dict[str, Any]]:
        """
        Option expiries of an underlying. `include_history` adds the expired ones an index
        backtest needs (the exchange calendar and the master's expired rows).
        """
        params: dict[str, Any] = {"underlying": underlying}
        if include_history:
            params["includeHistory"] = "true"
        resp = self.http.get(
            f"{self.base_url}/api/Instruments/derivatives/expiries",
            params=params,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_option_chain(
        self,
        underlying: str,
        expiry: str,
        from_strike: Optional[float] = None,
        to_strike: Optional[float] = None,
    ) -> list[dict[str, Any]]:
        """
        Every CE/PE contract of one expiry (optionally bounded by strike).
        Used once at startup to derive the underlying's strike step.
        """
        params: dict[str, Any] = {"underlying": underlying, "expiry": expiry}
        if from_strike is not None:
            params["fromStrike"] = from_strike
        if to_strike is not None:
            params["toStrike"] = to_strike

        resp = self.http.get(
            f"{self.base_url}/api/Instruments/derivatives/chain",
            params=params,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_fno_underlyings(self) -> list[dict[str, Any]]:
        """F&O inventory: [{underlying, exchange, spotSymbol, lotSize, lotSizeSource, strikeStep, nextExpiry, ...}]."""
        resp = self.http.get(
            f"{self.base_url}/api/Instruments/derivatives/underlyings",
            verify=self.verify_ssl,
            timeout=60,
        )
        resp.raise_for_status()
        return resp.json() or []

    def get_exact_contract(
        self,
        underlying: str,
        expiry: str,
        strike: float,
        option_type: str,
        include_history: bool = False,
    ) -> dict[str, Any]:
        # `strike` may be fractional (stock options on a 2.5-point grid); the API
        # binds it as a decimal and matches it exactly. `include_history` also finds
        # an expired contract (from the master, else from the stored option history).
        params: dict[str, Any] = {
            "underlying": underlying,
            "expiry": expiry,
            "strike": strike,
            "optionType": option_type,
        }
        if include_history:
            params["includeHistory"] = "true"
        resp = self.http.get(
            f"{self.base_url}/api/Instruments/derivatives/contract",
            params=params,
            verify=self.verify_ssl,
            timeout=30,
        )
        if resp.status_code == 404:
            return None
        resp.raise_for_status()
        return resp.json()

    def create_simulation_signal(self, payload: dict[str, Any], timeout: float = 30) -> dict[str, Any]:
        """
        POST /api/Simulator/signals. A payload with a `clientSignalId` the run
        already holds books nothing and answers with the booked row, so a post
        whose answer was lost can be sent again (strategies/signal_booking.py).
        """
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/signals",
            json=payload,
            verify=self.verify_ssl,
            timeout=timeout,
        )
        resp.raise_for_status()
        return resp.json()

    def get_simulation_run(self, run_id: int) -> dict[str, Any]:
        resp = self.http.get(
            f"{self.base_url}/api/Simulator/runs/{run_id}",
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def get_simulation_positions(self, run_id: int) -> list[dict[str, Any]]:
        resp = self.http.get(
            f"{self.base_url}/api/Simulator/runs/{run_id}/positions",
            verify=self.verify_ssl,
            timeout=5,
        )
        resp.raise_for_status()
        return resp.json()

    def create_simulation_run(self, payload: dict[str, Any]) -> dict[str, Any]:
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/runs",
            json=payload,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json()

    def register_runner(self, run_id: int, process_id: int, started_utc: str) -> Any:
        """
        POST /api/Strategy/runs/{runId}/runner {processId, startedUtc}: tell the
        API which OS process runs this live run so it can re-adopt the runner
        after a restart. 404 on an API that predates the route; the caller
        treats every failure as non-fatal.
        """
        resp = self.http.post(
            f"{self.base_url}/api/Strategy/runs/{run_id}/runner",
            json={"processId": int(process_id), "startedUtc": started_utc},
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def is_market_open(self, exchange: str = "NSE", segment: str = "CM") -> Optional[bool]:
        """
        GET /api/MarketSession/check. Returns None when the answer is
        unavailable, so a caller never mistakes "could not ask" for "closed" —
        silence outside market hours is normal, silence during them is not.
        """
        session = self.market_session(exchange, segment)
        return None if session is None else bool(session.get("isMarketOpen"))

    def market_session(self, exchange: str = "NSE", segment: str = "CM") -> Optional[dict[str, Any]]:
        """
        The whole answer of GET /api/MarketSession/check (isMarketOpen,
        nextMarketOpenUtc, sessionCloseUtc and so on), or None when it is unavailable.
        """
        try:
            resp = self.http.get(
                f"{self.base_url}/api/MarketSession/check",
                params={"exchange": exchange, "segment": segment},
                verify=self.verify_ssl,
                timeout=10,
            )
            resp.raise_for_status()
            return resp.json()
        except Exception:
            return None

    def report_feed_health(self, run_id: int, is_stalled: bool, silent_seconds: int) -> Any:
        """
        POST /api/Strategy/runs/{runId}/feed {isStalled, silentSeconds}: the
        runner is the only thing that can see its tick feed go dry, so it says
        so and the API raises the alert, naming the run's own underlying. 404 on
        an API that predates the route; the caller treats every failure as
        non-fatal — losing the warning must never take the strategy down with it.
        """
        resp = self.http.post(
            f"{self.base_url}/api/Strategy/runs/{run_id}/feed",
            json={
                "isStalled": bool(is_stalled),
                "silentSeconds": int(silent_seconds),
            },
            verify=self.verify_ssl,
            timeout=15,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def report_missed_entry(self, run_id: int, message: str) -> Any:
        """
        POST /api/Strategy/runs/{runId}/missed-entry {message}: a signal came before the run was started and is not
        entered. The API puts it on the Alerts page and sends it to Telegram.
        """
        resp = self.http.post(
            f"{self.base_url}/api/Strategy/runs/{run_id}/missed-entry",
            json={"message": str(message)},
            verify=self.verify_ssl,
            timeout=15,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def post_option_chain_snapshots(self, rows: list[dict[str, Any]]) -> Any:
        """
        POST /api/OptionChain/snapshots: one row per strike, per poll.

        Sent as a batch because a chain is forty-odd strikes that all share a
        capture time — writing them one at a time would make the row set look
        smeared across seconds it was never true for.
        """
        resp = self.http.post(
            f"{self.base_url}/api/OptionChain/snapshots",
            json={"rows": rows},
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    # --- Historical candles (backtesting) ---------------------------------

    def get_local_history(self, symbol: str, resolution: str, from_date: str, to_date: str) -> list[dict[str, Any]]:
        """
        Stored candles for one symbol at a canonical resolution ("5", "D").
        Dates are yyyy-MM-dd; to_date is inclusive. Rows carry
        {symbol, resolution, timestampUtc, open, high, low, close, volume}.
        """
        resp = self.http.get(
            f"{self.base_url}/api/MarketData/history/local",
            params={"symbol": symbol, "resolution": resolution, "fromDate": from_date, "toDate": to_date},
            verify=self.verify_ssl,
            timeout=120,
        )
        resp.raise_for_status()
        return resp.json() or []

    def sync_history(self, symbol: str, resolution: str, from_date: str, to_date: str) -> list[dict[str, Any]]:
        """Pull candles from FYERS into the local store and return them (needs a broker session)."""
        resp = self.http.post(
            f"{self.base_url}/api/MarketData/history/sync",
            json={"symbol": symbol, "resolution": resolution, "fromDate": from_date, "toDate": to_date},
            verify=self.verify_ssl,
            timeout=180,
        )
        if resp.status_code >= 400:
            # Surface the API's own reason ("FYERS history API failed. HTTP 422:
            # Invalid symbol provided" for an expired contract, "No valid FYERS
            # session" when the broker is not linked) instead of the bare
            # "400 Client Error" that requests would raise, so callers can branch.
            detail = ""
            try:
                payload = resp.json()
                if isinstance(payload, dict):
                    detail = str(payload.get("message") or payload.get("title") or "")
            except ValueError:
                detail = resp.text[:300]
            raise RuntimeError(f"history sync HTTP {resp.status_code}: {detail or resp.reason}")
        body = resp.json()
        return body if isinstance(body, list) else []

    def get_broker_session(self) -> dict[str, Any]:
        """Broker session status ({isAuthenticated, ...}); raises when the API is unreachable."""
        resp = self.http.get(
            f"{self.base_url}/api/auth/session",
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json() or {}

    # --- Offline-replay bookkeeping (backtest runner -> Simulator) --------

    def post_equity_snapshots(self, run_id: int, items: list[dict[str, Any]]) -> Any:
        """Bulk insert (<= 5000) of {snapshotUtc, realizedPnl, unrealizedPnl, usedCapital, openPositions, closedPositions}."""
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/runs/{run_id}/equity-snapshots",
            json=items,
            verify=self.verify_ssl,
            timeout=120,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def post_marks(self, run_id: int, at_utc: str, marks: list[dict[str, Any]]) -> Any:
        """Mark the run's open positions: {atUtc, marks: [{symbol, price}]}."""
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/runs/{run_id}/marks",
            json={"atUtc": at_utc, "marks": marks},
            verify=self.verify_ssl,
            timeout=60,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def post_progress(self, run_id: int, progress: dict[str, Any]) -> Any:
        """{percent, barsProcessed, totalBars, currentUtc, trades, message}; 404 when the run is not running."""
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/runs/{run_id}/progress",
            json=progress,
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    def complete_run(self, run_id: int, status: str, summary: dict[str, Any], error: Optional[str] = None) -> Any:
        """Finish an OfflineReplay run: status "Completed" | "Failed", optional error, summary object."""
        payload: dict[str, Any] = {"status": status, "summary": summary}
        if error:
            payload["error"] = error
        resp = self.http.post(
            f"{self.base_url}/api/Simulator/runs/{run_id}/complete",
            json=payload,
            verify=self.verify_ssl,
            timeout=60,
        )
        resp.raise_for_status()
        return _json_or_none(resp)

    # --- Backtest module (terminal wrapper) -------------------------------

    def get_strategy_catalog(self) -> list[dict[str, Any]]:
        resp = self.http.get(
            f"{self.base_url}/api/Strategy",
            verify=self.verify_ssl,
            timeout=60,
        )
        resp.raise_for_status()
        return resp.json() or []

    def start_backtest(self, payload: dict[str, Any]) -> dict[str, Any]:
        """POST /api/Backtest/runs -> {runId, message}; raises with the API's message on 4xx."""
        resp = self.http.post(
            f"{self.base_url}/api/Backtest/runs",
            json=payload,
            verify=self.verify_ssl,
            timeout=60,
        )
        if resp.status_code >= 400:
            raise RuntimeError(f"{resp.status_code}: {_error_message(resp)}")
        return resp.json()

    def get_backtest_run(self, run_id: int) -> dict[str, Any]:
        resp = self.http.get(
            f"{self.base_url}/api/Backtest/runs/{run_id}",
            verify=self.verify_ssl,
            timeout=60,
        )
        resp.raise_for_status()
        return resp.json()

    def get_backtest_logs(self, run_id: int, take: int = 200) -> list[str]:
        resp = self.http.get(
            f"{self.base_url}/api/Backtest/runs/{run_id}/logs",
            params={"take": take},
            verify=self.verify_ssl,
            timeout=30,
        )
        resp.raise_for_status()
        return resp.json() or []


def _json_or_none(resp: requests.Response) -> Any:
    """Body as JSON when there is one (204 / empty bodies yield None)."""
    if not resp.content:
        return None
    try:
        return resp.json()
    except ValueError:
        return None


def _error_message(resp: requests.Response) -> str:
    """The API's {message} when present, else the raw body / status text."""
    try:
        body = resp.json()
        if isinstance(body, dict):
            return str(body.get("message") or body.get("title") or body)
        return str(body)
    except ValueError:
        return resp.text.strip() or resp.reason or "request failed"
