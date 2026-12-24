"""
strategies/run_settings.py

The settings a run was started with, read by its runner before anything else.

The API writes them into the run's parametersJson: the lots, the timeframe, the
strategy's own switches, the risk rules. Until 24 Dec 2026 a runner that could
not read them printed one warning and went on with the strategy's defaults, so
Ghost asked for 1-hour candles would have traded 5-minute ones, under the name
and in the book of the run that was asked for. A missing run is seen at once;
one that trades something else is not.

So the read is tried again for a while, long enough for an API that is
restarting, and when it still fails the runner does not start. It ends with the
reason on stderr, which the API records as the run's stop reason and Telegram
sends as a run that is missing.
"""

from __future__ import annotations

import json
import os
import time
from typing import Any, Callable, Dict, Tuple

import requests

from core.api_client import ServiceCredentialsError

# How long to go on asking. An API restart takes about half a minute.
WAIT_SECONDS = float(os.getenv("RUNNER_SETTINGS_WAIT_SECONDS") or 120)
FIRST_RETRY_SECONDS = 2.0
LONGEST_RETRY_SECONDS = 15.0

# 4xx answers that another try can change; every other one is the API's final word.
_PASSING_REFUSALS = (408, 425, 429)


class RunSettingsUnavailable(RuntimeError):
    """The run's settings are not known, so its strategy must not start."""


def parse_run_settings(run_id: int, row: Any) -> Dict[str, Any]:
    """
    The parameters in a run's row. An empty object is an answer: a run created
    without settings. A row without them, or with something that is not a JSON
    object, is not, and reading it again would not change it.
    """
    raw = row.get("parametersJson") if isinstance(row, dict) else None
    if raw is None or (isinstance(raw, str) and not raw.strip()):
        raise RunSettingsUnavailable(f"run {run_id} came back without its settings")
    if isinstance(raw, str):
        try:
            raw = json.loads(raw)
        except ValueError as ex:
            raise RunSettingsUnavailable(f"the settings of run {run_id} are not readable JSON ({ex})") from ex
    if not isinstance(raw, dict):
        raise RunSettingsUnavailable(f"the settings of run {run_id} are a {type(raw).__name__}, not an object")
    return raw


def _cause(ex: Exception) -> str:
    """
    Why a read failed, in a few words on one line: it ends up in the run's stop
    reason, which is the last stderr line alone, and in a Telegram message.
    """
    status = getattr(getattr(ex, "response", None), "status_code", None)
    if status is not None:
        return f"the API answered HTTP {status}"
    if isinstance(ex, requests.exceptions.Timeout):
        return "the API did not answer in time"
    if isinstance(ex, requests.exceptions.ConnectionError):
        return "the API could not be reached"
    if isinstance(ex, requests.exceptions.JSONDecodeError):
        return "the API's answer was not JSON"
    return " ".join(str(ex).split()) or type(ex).__name__


def _is_final(ex: Exception) -> bool:
    """Whether asking again cannot help: the run is not there, or the engine may not read it."""
    if isinstance(ex, ServiceCredentialsError):
        return True
    status = getattr(getattr(ex, "response", None), "status_code", None)
    return status is not None and 400 <= status < 500 and status not in _PASSING_REFUSALS


def read_run_settings(
    run_id: int,
    fetch: Callable[[], Dict[str, Any]],
    *,
    now: Callable[[], float] = time.monotonic,
    sleep: Callable[[float], None] = time.sleep,
) -> Tuple[Dict[str, Any], Dict[str, Any]]:
    """
    The run's row and its settings. `fetch` asks the API for the row; it is
    tried for WAIT_SECONDS. Raises RunSettingsUnavailable when it has not
    answered by then, or has answered something no other try would change.
    """
    started = now()
    wait = FIRST_RETRY_SECONDS
    while True:
        try:
            row = fetch()
            break
        except (requests.RequestException, ServiceCredentialsError, ValueError) as ex:
            if _is_final(ex):
                raise RunSettingsUnavailable(f"the settings of run {run_id} could not be read ({_cause(ex)})") from ex
            spent = now() - started
            if spent + wait > WAIT_SECONDS:
                raise RunSettingsUnavailable(
                    f"the settings of run {run_id} could not be read for {spent:.0f} s ({_cause(ex)})") from ex
            print(f"[RUNNER] settings of run {run_id} not read yet ({_cause(ex)}); trying again in {wait:.0f} s", flush=True)
            sleep(wait)
            wait = min(wait * 2, LONGEST_RETRY_SECONDS)
    return row, parse_run_settings(run_id, row)
