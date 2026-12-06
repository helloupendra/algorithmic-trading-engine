"""
tools/lab_runner.py

Runs one Strategy Lab backtest. Launched by the API (Services/Lab/LabRunnerLauncher.cs) as

    lab_runner.py --run-id <id>

with cwd / PYTHONPATH = the engine directory. The run (spec, from, to) is read from GET /api/Lab/runs/{id};
progress goes to POST runs/{id}/progress {progress, message}; the result document to POST runs/{id}/complete
{result}; a failure to POST runs/{id}/fail {error}.

Exit codes: 0 completed, or stopped by SIGTERM/SIGINT (the API marks the run Stopped); 1 failed.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import signal
import sys
import time
from typing import Any

ENGINE_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, ENGINE_DIR)

from core.safe_output import install_safe_stdio  # noqa: E402
install_safe_stdio(name="lab")

STOP = {"asked": False}


def log(text: str) -> None:
    print(text, flush=True)


def _on_signal(signum: int, _frame: Any) -> None:
    STOP["asked"] = True
    log(f"[LAB] stop asked ({signal.Signals(signum).name})")


def _clean(value: Any) -> Any:
    """NaN and infinity are not JSON; they become null."""
    if isinstance(value, float):
        return value if math.isfinite(value) else None
    if isinstance(value, dict):
        return {k: _clean(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [_clean(v) for v in value]
    return value


class Api:
    def __init__(self, run_id: int):
        from core.api_client import PlatformApiClient
        from core.config import API_BASE_URL, VERIFY_SSL
        self.client = PlatformApiClient(API_BASE_URL, verify_ssl=VERIFY_SSL)
        self.base = f"{API_BASE_URL.rstrip('/')}/api/Lab/runs/{run_id}"
        self.verify = self.client.verify_ssl
        self._last = 0.0

    def get(self) -> dict:
        r = self.client.http.get(self.base, verify=self.verify, timeout=30)
        r.raise_for_status()
        return r.json()

    def post(self, path: str, body: dict, timeout: float = 60) -> None:
        r = self.client.http.post(f"{self.base}/{path}", json=_clean(body), verify=self.verify, timeout=timeout)
        r.raise_for_status()

    def progress(self, percent: float, message: str, force: bool = False) -> None:
        now = time.monotonic()
        if not force and now - self._last < 1.5:
            return
        self._last = now
        try:
            self.post("progress", {"progress": round(max(0.0, min(100.0, percent)), 1), "message": message[:300]})
        except Exception as ex:
            log(f"[LAB] WARN progress not sent: {type(ex).__name__}: {ex}")


def main() -> int:
    parser = argparse.ArgumentParser(description="Run one Strategy Lab backtest.")
    parser.add_argument("--run-id", type=int, required=True)
    args = parser.parse_args()
    install_safe_stdio(name=f"lab-{args.run_id}")
    for sig in (signal.SIGTERM, signal.SIGINT):
        try:
            signal.signal(sig, _on_signal)
        except (ValueError, OSError):
            pass

    api = Api(args.run_id)
    try:
        run = api.get()
    except Exception as ex:
        print(f"could not load lab run {args.run_id}: {type(ex).__name__}: {ex}", file=sys.stderr, flush=True)
        return 1

    from backtest.lab.data import DbSource, warmup_start
    from backtest.lab.engine import LabRunError, Stopped, run as run_lab
    from backtest.lab.spec import check

    try:
        spec = run.get("spec")
        if isinstance(spec, str):
            spec = json.loads(spec)
        start, end = str(run.get("from"))[:10], str(run.get("to"))[:10]
        checked, errors = check(spec)
        if errors:
            raise LabRunError("the spec has errors: " + "; ".join(errors))
        log(f"[LAB] run {args.run_id}: {checked['underlying']} {start}..{end}")
        api.progress(0.0, "Reading minute bars", force=True)
        source = DbSource(checked["underlying"], log=log)

        def fetched(done: int, total: int, month: str) -> None:
            if STOP["asked"]:
                raise Stopped()
            api.progress(35.0 * done / total, f"Minute bars ready to {month} ({done}/{total} months)")

        source.prepare(warmup_start(start), end, progress=fetched)

        def ran(percent: float, message: str) -> None:
            api.progress(35.0 + 0.63 * percent, message)

        result = run_lab(checked, source, start, end, progress=ran, should_stop=lambda: STOP["asked"])
        s = result["summary"]
        log(f"[LAB] done: {s['trades']} trades, net {s['net']}, after charges {s['net_after_charges']}")
        api.progress(99.0, "Saving the report", force=True)
        api.post("complete", {"result": result}, timeout=180)
        return 0
    except Stopped:
        log("[LAB] stopped")
        return 0
    except Exception as ex:
        message = str(ex) if isinstance(ex, LabRunError) else f"{type(ex).__name__}: {ex}"
        log(f"[ERROR] {message}")
        print(message, file=sys.stderr, flush=True)
        try:
            api.post("fail", {"error": message[:2000]})
        except Exception as ex2:
            print(f"could not mark lab run {args.run_id} failed: {ex2}", file=sys.stderr, flush=True)
        return 1


if __name__ == "__main__":
    sys.exit(main())
