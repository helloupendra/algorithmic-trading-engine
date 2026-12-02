#!/usr/bin/env python3
"""
The morning job's two gates, and its instrument master refresh, read from the
API's own answers.

    session   Is today a trading day?        GET /api/MarketSession/check
    feed      Has every spot the plan trades priced since today's open?
                                             GET /api/LiveData/latest/all
    masters   Has this morning's master refresh finished, and how did it go?
                                             GET /api/Instruments/masters
    spots     The NSE/BSE spot symbols of the plan's underlyings, one a line
              (the live bar check's symbols; MCX has no single one).
    livebars  Was yesterday whole in the live bar store, and what was filled?
                                             POST /api/LiveData/bars/fill-day

scripts/market-open.sh calls them with the answer on stdin;
scripts/tests/market-open-gates.test.sh feeds them fixtures.

session  (--answered yes|no, whether the API said 2xx; --today YYYY-MM-DD)
    Prints three lines: trading | holiday | unknown, then the holiday's name or
    why the day is unknown, then the calendar's own warning (may be empty).

    Unknown is not "trading". The calendar answers from weekends alone when a
    year's holiday list is missing, and on 2026-09-14 (Ganesh Chaturthi) that
    let the job restart everything and wait for a FYERS sign-in until 14:30 on
    a day NSE never opened. A December warning that only NEXT year's list is
    missing says nothing about today, and is not "unknown".

feed  (--underlyings A,B,C; --now ISO-8601, default the clock)
    Prints the verdict (pass | partial | fail), a summary, then one line per
    spot; exits 0, 1 or 2 to match.

    Until 28 Sep the check passed when any one of ~260 symbols had updated in
    the last five minutes, and the MCX ones update from 09:00: a dead NSE feed
    read as "live" at the 09:15 open. Now each spot the plan trades needs a
    price the exchange stamped at or after today's open: 09:15 IST on NSE and
    BSE, 09:00 on MCX.

      pass     every spot is fresh
      partial  some are missing, but the equity session is flowing
      fail     none of the plan's NSE/BSE spots is fresh (for an MCX-only
               plan: none at all) — the feed is not delivering the session

masters  (--since ISO-8601 UTC, when the refresh was asked for; empty: any)
    Reads GET /api/Instruments/masters while the morning job's refresh runs.
    Prints running | done | failed, then one line per master: its inserted,
    updated and skipped counts, or why it failed.

      running  the refresh job is still going
      done     every master was refreshed at or after --since, without error
      failed   the job is over and a master failed, or was not refreshed

    Until 15 Oct the masters were refreshed only by hand, and on 14 Oct the
    newest had been on 9 Sep: NIFTY's weekly series were missing, NIFTY ran on
    the monthly contract, and Dhan's chain recorder recorded no NIFTY chain.
"""
from __future__ import annotations

import argparse
import json
import re
from pathlib import Path
import sys
from datetime import date, datetime, time, timedelta, timezone
from typing import Optional

IST = timezone(timedelta(hours=5, minutes=30))

# The spot each index is quoted under (UnderlyingCatalog.cs, SpotByUnderlying).
INDEX_SPOTS = {
    "NIFTY": "NSE:NIFTY50-INDEX",
    "BANKNIFTY": "NSE:NIFTYBANK-INDEX",
    "FINNIFTY": "NSE:FINNIFTY-INDEX",
    "MIDCPNIFTY": "NSE:MIDCPNIFTY-INDEX",
    "NIFTYNXT50": "NSE:NIFTYNXT50-INDEX",
    "SENSEX": "BSE:SENSEX-INDEX",
    "BANKEX": "BSE:BANKEX-INDEX",
}

# A commodity has no spot: its price is its near future, which changes every
# month, so any of its futures counts (UnderlyingCatalog.cs, CommodityUnderlyings;
# the longer list is Sentinel's, agents/trading.py).
MCX_UNDERLYINGS = frozenset({
    "CRUDEOIL", "CRUDEOILM", "NATURALGAS", "NATGASMINI", "GOLD", "GOLDM", "GOLDMINI", "GOLDPETAL",
    "GOLDGUINEA", "GOLDTEN", "SILVER", "SILVERM", "SILVERMIC", "SILVERMINI", "COPPER", "ZINC",
    "ZINCMINI", "LEAD", "LEADMINI", "ALUMINIUM", "ALUMINI", "NICKEL", "MENTHAOIL", "COTTON",
    "COTTONCNDY", "CASTORSEED", "KAPAS",
})

OPENS = {"NSE": time(9, 15), "BSE": time(9, 15), "MCX": time(9, 0)}
_MONTHS = "JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC"


# --- session -------------------------------------------------------------------
def session_verdict(body: object, answered: bool, today: date) -> tuple[str, str, str]:
    """(trading | holiday | unknown, detail, the calendar's warning)."""
    if not answered or not isinstance(body, dict):
        return "unknown", "the API did not answer whether today is a trading day", ""
    warning = str(body.get("calendarWarning") or "").strip()
    if body.get("isTradingDay") is False:
        return "holiday", str(body.get("holidayName") or "a non-trading day"), warning
    if body.get("isTradingDay") is not True:
        return "unknown", "the API's answer did not say whether today is a trading day", warning
    if warning and not _only_next_year(warning, today):
        return "unknown", warning, warning
    return "trading", "", warning


def _only_next_year(warning: str, today: date) -> bool:
    """December's notice that next year's list is missing: today itself is known."""
    return str(today.year + 1) in warning and str(today.year) not in warning


# --- feed ----------------------------------------------------------------------
def spot_for(underlying: str) -> tuple[str, Optional[re.Pattern[str]], str]:
    """(label, pattern for its symbols, exchange) of what prices an underlying."""
    u = underlying.strip().upper()
    if u in INDEX_SPOTS:
        symbol = INDEX_SPOTS[u]
        return symbol, re.compile(re.escape(symbol) + r"$", re.I), symbol.split(":", 1)[0]
    if u in MCX_UNDERLYINGS:
        return f"MCX:{u} futures", re.compile(rf"MCX:{re.escape(u)}\d{{2}}(?:{_MONTHS})FUT$", re.I), "MCX"
    symbol = f"NSE:{u}-EQ"
    return symbol, re.compile(re.escape(symbol) + r"$", re.I), "NSE"


def _parse(value: object) -> Optional[datetime]:
    if not value:
        return None
    try:
        at = datetime.fromisoformat(str(value).replace("Z", "+00:00"))
    except ValueError:
        return None
    return at if at.tzinfo else at.replace(tzinfo=timezone.utc)


def price_time(quote: dict) -> Optional[datetime]:
    """
    When the exchange made this price. A vendor that sends no stamp, or only a
    date (00:00:00 IST, some BSE contracts), leaves the arrival time as the
    only answer (LiveQuoteResponse.ExchangeTimestampUtc).
    """
    if quote.get("lastTradedPrice") is None:
        return None
    stamped = _parse(quote.get("exchangeTimestampUtc"))
    if stamped is not None and stamped.astimezone(IST).time() != time(0, 0):
        return stamped
    return _parse(quote.get("updatedUtc"))


def feed_verdict(quotes: object, underlyings: list[str], now: datetime, sessions: Optional[dict] = None) -> tuple[str, list[str]]:
    if isinstance(quotes, dict):
        quotes = quotes.get("items") or quotes.get("quotes") or quotes.get("data") or []
    rows = [q for q in quotes if isinstance(q, dict)] if isinstance(quotes, list) else []
    today = now.astimezone(IST).date()

    lines: list[str] = []
    fresh = total = equity = equity_fresh = 0
    for underlying in dict.fromkeys(u.strip().upper() for u in underlyings if u.strip()):
        label, pattern, exchange = spot_for(underlying)
        opened = datetime.combine(today, OPENS.get(exchange, OPENS["NSE"]), tzinfo=IST)
        if sessions is not None and exchange in sessions:
            session = sessions[exchange]
            if session is None:
                lines.append(f"  closed:  {underlying} — exchange calendar has no session today")
                continue
            opened = _parse(session["open"])
            if opened is None or opened > now:
                lines.append(f"  waiting: {underlying} — exchange has not opened yet")
                continue
        stamps = [t for t in (price_time(q) for q in rows if pattern.match(str(q.get("symbol") or ""))) if t]
        last = max(stamps) if stamps else None
        ok = last is not None and last >= opened
        total += 1
        fresh += ok
        if exchange in ("NSE", "BSE"):
            equity += 1
            equity_fresh += ok
        if ok:
            lines.append(f"  fresh:   {underlying} ({label}) at {_ist(last, today)}")
        else:
            seen = f"last price {_ist(last, today)}" if last else "no price at all"
            lines.append(f"  missing: {underlying} ({label}) — nothing since {opened:%H:%M} IST; {seen}")

    if total and fresh == total:
        verdict = "pass"
    elif (equity and equity_fresh == 0) or (not equity and fresh == 0):
        verdict = "fail"
    else:
        verdict = "partial"
    summary = f"{fresh} of {total} spot price(s) the plan trades are fresh since today's open"
    return verdict, [summary] + lines


def masters_verdict(body: object, since: Optional[datetime]) -> tuple[str, list[str]]:
    """(running | done | failed | unknown, a line per master) for GET /api/Instruments/masters."""
    if not isinstance(body, dict):
        return "unknown", ["the API's answer about the masters could not be read"]
    job = body.get("job") if isinstance(body.get("job"), dict) else {}
    if job.get("isRunning"):
        current = job.get("current")
        return "running", [f"refreshing {current}" if current else "refreshing"]
    lines: list[str] = []
    problem = False
    for m in body.get("masters") or []:
        if not isinstance(m, dict):
            continue
        name = str(m.get("name") or "?")
        last = m.get("lastRefresh") if isinstance(m.get("lastRefresh"), dict) else None
        started = _parse(last.get("startedUtc")) if last else None
        if last is None or (since is not None and (started is None or started < since)):
            problem = True
            lines.append(f"{name}: not refreshed by this run"
                         + (f" (its last refresh began {started:%Y-%m-%d %H:%M} UTC)" if started else ""))
        elif not last.get("ok"):
            problem = True
            error = " ".join(str(last.get("error") or "no reason given").split())[:160]
            # "failed", not "FAILED": the job's WARN line is a warning, and Sentinel
            # reads a FAILED in the morning log as the job failing.
            lines.append(f"{name}: refresh failed — {error}")
        else:
            lines.append(f"{name}: {int(last.get('inserted') or 0):,} inserted, {int(last.get('updated') or 0):,} "
                         f"updated, {int(last.get('skipped') or 0):,} skipped")
    if not lines:
        return "failed", ["the API listed no masters"]
    return ("failed" if problem else "done"), lines


# --- the live bar store ----------------------------------------------------------
# Fewer missing minutes than this, with nothing to fill them from, is a vendor's
# quiet minute, not a day to tell the phone about (DataCuratorChecks' own bar).
LIVE_BARS_MINOR_MISSING = 5


def live_bar_spots(underlyings: list[str]) -> list[str]:
    """The symbols the live bars of the plan's NSE/BSE spots are kept under, in order, once each."""
    symbols: list[str] = []
    for underlying in dict.fromkeys(u.strip().upper() for u in underlyings if u.strip()):
        label, _, exchange = spot_for(underlying)
        if exchange in ("NSE", "BSE") and label not in symbols:
            symbols.append(label)
    return symbols


def live_bar_verdict(body: object) -> tuple[str, str, str]:
    """
    (state, level, message) of one POST /api/LiveData/bars/fill-day answer. The level
    says what the morning job does with it: "say" it in the log, "tell" the phone too
    (a day was filled: it had been missing, which nothing used to notice), or "warn"
    (minutes still missing after the fill, more than a vendor's quiet minute).
    """
    if not isinstance(body, dict) or not body.get("state"):
        return "error", "warn", "the live bar check gave no answer it could read"
    state = str(body["state"])
    message = str(body.get("message") or state)
    try:
        missing = int(body.get("missing") or 0)
        added = int(body.get("added") or 0)
    except (TypeError, ValueError):
        missing, added = 0, 0
    if state == "short" and missing > LIVE_BARS_MINOR_MISSING:
        return state, "warn", message
    if added > 0 and state in ("filled", "short"):
        return state, "tell", message
    return state, "say", message


def _ist(moment: datetime, today: date) -> str:
    local = moment.astimezone(IST)
    return local.strftime("%H:%M:%S IST") if local.date() == today else local.strftime("%d %b %H:%M:%S IST")


# --- command line ----------------------------------------------------------------
def _read_json() -> object:
    raw = sys.stdin.read()
    try:
        return json.loads(raw) if raw.strip() else None
    except ValueError:
        return None


def main(argv: Optional[list[str]] = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="gate", required=True)
    s = sub.add_parser("session")
    s.add_argument("--answered", choices=("yes", "no"), default="yes")
    s.add_argument("--today", default=None, help="YYYY-MM-DD, default today in IST")
    f = sub.add_parser("feed")
    f.add_argument("--underlyings", required=True)
    f.add_argument("--sessions", help="calendar schedule from session_schedule.py")
    f.add_argument("--now", default=None, help="ISO-8601, default the clock")
    m = sub.add_parser("masters")
    m.add_argument("--since", default="", help="ISO-8601 UTC, when the refresh was asked for; empty: any")
    sp = sub.add_parser("spots")
    sp.add_argument("--underlyings", required=True)
    sub.add_parser("livebars")
    args = parser.parse_args(argv)

    if args.gate == "spots":
        symbols = live_bar_spots(args.underlyings.replace(" ", ",").split(","))
        if symbols:
            print("\n".join(symbols))
        return 0

    if args.gate == "livebars":
        print("\n".join(live_bar_verdict(_read_json())))
        return 0

    if args.gate == "masters":
        since = _parse(args.since) if args.since else None
        if args.since and since is None:
            parser.error("--since must be ISO-8601")
        verdict, lines = masters_verdict(_read_json(), since)
        print(verdict)
        print("\n".join(lines))
        return 0

    if args.gate == "session":
        today = date.fromisoformat(args.today) if args.today else datetime.now(IST).date()
        verdict, detail, warning = session_verdict(_read_json(), args.answered == "yes", today)
        print(verdict)
        print(detail)
        print(warning)
        return 0

    now = _parse(args.now) if args.now else datetime.now(timezone.utc)
    if now is None:
        parser.error("--now must be ISO-8601")
    sessions = None
    if args.sessions:
        schedule = json.loads(Path(args.sessions).read_text())
        if schedule.get("state") == "trading":
            sessions = schedule["sessions"]
    verdict, lines = feed_verdict(_read_json(), args.underlyings.replace(" ", ",").split(","), now, sessions)
    print(verdict)
    print("\n".join(lines))
    return {"pass": 0, "partial": 1}.get(verdict, 2)


if __name__ == "__main__":
    sys.exit(main())
