"""OpenFNO desk tools for an IRA assistant, all read-only: ask the desk's own assistant, or read the desk's data.

Load this file from an IRA instance's ira.yaml (``tools: [./openfno_desk.py]``) and put the desk's address and its
two tokens in that instance's .env (chmod 600):

    OPENFNO_URL=https://www.openfno.com
    OPENFNO_PHONE_TOKEN=ira_...
    OPENFNO_DATA_TOKEN=irad_...

The phone token is made on the desk under AI -> Assistant -> Phones. It opens only ``POST /api/Ira/ask``: the desk's
assistant answers from its own read-only tools, and anything it proposes (stop a run, close an account) still waits
for the owner's PIN on the desk.

The data token is made by an admin at ``POST /api/Ira/data-tokens`` (docs/modules/ira_data_gateway.md). It opens only
the desk's read-only data gateway, ``GET /api/data/...``: news, market movers, company info, technical indicators, the
option chain, price history, the paper runs and the desk server's own health, each a compact answer with its data's
own time ("asOfIst") and source.
The market data is not copied into Ira's memory: each tool asks the desk when it is called.

Nothing here can place, change or close a trade.
"""

from __future__ import annotations

import os
from typing import Annotated, Any, Literal

import httpx
from pydantic import Field

from ira import ToolContext, ToolError, tool

_url = "https://www.openfno.com"
_token: str | None = None
_data_token: str | None = None
TIMEOUT_SECONDS = 90.0
DATA_TIMEOUT_SECONDS = 20.0

IstDate = Annotated[str | None, Field(pattern=r"^\d{4}-\d{2}-\d{2}$|^(today|yesterday)$", description="A day, yyyy-MM-dd (IST), or today or yesterday.")]
IstTime = Annotated[str | None, Field(max_length=25, description="A time, 'yyyy-MM-dd HH:mm' (IST); a bare date means that day's end.")]


def setup(ctx: ToolContext) -> None:
    """Read the desk's address and tokens from the instance's environment (its .env)."""
    global _url, _token, _data_token
    _url = (os.environ.get("OPENFNO_URL") or _url).rstrip("/")
    _token = os.environ.get("OPENFNO_PHONE_TOKEN") or None
    _data_token = os.environ.get("OPENFNO_DATA_TOKEN") or None


@tool(untrusted=True)  # the desk's answers can quote news and feeds: text written by others
def trading_desk(
    question: Annotated[
        str,
        Field(
            min_length=2,
            max_length=1000,
            description="The question for the trading desk, in the owner's own words (Hindi, English or Hinglish).",
        ),
    ],
) -> dict:
    """Ask the owner's trading desk (OpenFNO) about itself: today's P&L by account and run, live strategy runs,
    open positions, incidents, the data feeds, the AI Trader, strategies and their results. Also exchange prices
    from its feeds, each with the time it was last updated: the indices (NIFTY, BANK NIFTY, SENSEX), India VIX,
    large caps, and MCX futures (gold, silver, crude oil, natural gas), for "NIFTY kahan hai" or "MCX gold".
    Not the retail rate of gold or silver (24 or 22 carat, per gram or 10 grams, as jewellers quote it): use
    web search for that, and for anything else outside the desk. The desk answers from its own records. It
    cannot place, change or close anything from here: anything it proposes still needs the owner's PIN on the
    desk."""
    if not _token:
        raise ToolError("the trading desk is not connected: set OPENFNO_PHONE_TOKEN in this instance's .env")
    try:
        response = httpx.post(
            f"{_url}/api/Ira/ask",
            json={"text": question},
            headers={"Authorization": f"Bearer {_token}"},
            timeout=TIMEOUT_SECONDS,
        )
    except httpx.HTTPError as exc:
        raise ToolError(f"the trading desk did not answer ({type(exc).__name__})") from None
    try:
        body = response.json()
    except ValueError:
        body = {}
    if response.status_code != 200:
        reason = body.get("error") or body.get("spoken") or f"HTTP {response.status_code}"
        raise ToolError(f"the trading desk refused: {reason}")
    return {"answer": body.get("text") or "", "short": body.get("spoken") or "", "desk_call": body.get("callId")}


# --- The desk's data gateway (GET /api/data/...) ------------------------------------------------------------------


def _data(endpoint: str, **params: Any) -> dict:
    """One read of the desk's data gateway: its JSON answer, or a ToolError with the desk's own reason."""
    if not _data_token:
        raise ToolError("the desk's data is not connected: set OPENFNO_DATA_TOKEN in this instance's .env")
    query = {name: value for name, value in params.items() if value is not None}
    try:
        response = httpx.get(
            f"{_url}/api/data/{endpoint}",
            params=query,
            headers={"Authorization": f"Bearer {_data_token}"},
            timeout=DATA_TIMEOUT_SECONDS,
        )
    except httpx.HTTPError as exc:
        raise ToolError(f"the desk's data gateway did not answer ({type(exc).__name__})") from None
    try:
        body = response.json()
    except ValueError:
        body = {}
    if response.status_code != 200:
        reason = body.get("error") or f"HTTP {response.status_code}"
        if response.status_code == 429:
            reason += f" (wait {response.headers.get('Retry-After', 'a few')} s)"
        raise ToolError(f"the desk's data gateway refused: {reason}")
    return body


@tool
def desk_data_catalog() -> dict:
    """What the desk's data tools can answer: each one's endpoint, parameters and limits, and the first and last
    dates of the data behind it with rough row counts (news, market movers, company info, the option chain, price
    history, the paper runs, the desk server). Read it when unsure whether the desk has some data, or which desk_ tool
    to use."""
    return _data("catalog")


@tool(untrusted=True)
def desk_news(
    q: Annotated[str | None, Field(max_length=100, description="Words to search for in the headline and summary (English stemming; \"a phrase\", or, -word).")] = None,
    symbol: Annotated[str | None, Field(max_length=40, description="Only this NSE share's news, e.g. RELIANCE.")] = None,
    sentiment: Annotated[Literal["positive", "negative", "neutral"] | None, Field(description="Only news Dhan marked so.")] = None,
    from_date: IstDate = None,
    to_date: IstDate = None,
    limit: Annotated[int, Field(ge=1, le=50, description="Headlines to return, newest first.")] = 20,
) -> dict:
    """Market news headlines the desk recorded from Dhan, newest first, each with its summary, Dhan's sentiment,
    category and the stock it is about: search by words, a stock, sentiment and days (from_date to_date, at most
    92 days; the last 7 by default). seenIst is when the desk first saw it; Dhan gives only the publish date."""
    return _data("news", q=q, symbol=symbol, sentiment=sentiment, limit=limit, **{"from": from_date, "to": to_date})


@tool
def desk_movers(
    category: Annotated[
        Literal["price-gainers", "price-losers", "oi-gainers", "oi-losers", "volume", "option-oi-gainers", "index-option-oi", "index-option-volume", "pcr"] | None,
        Field(description="One ranking; every ranking when left out."),
    ] = None,
    segment: Annotated[Literal["fno", "cash"] | None, Field(description="Only F&O or only cash rankings.")] = None,
    at: IstTime = None,
    limit: Annotated[int | None, Field(ge=1, le=50, description="Rows per ranking: 20 for one category, 5 each for all, by default.")] = None,
) -> dict:
    """Dhan's market movers from one quarter-hour snapshot of the session (the latest, or the last one at or before
    `at`): F&O stocks' price gainers and losers (cash), stock futures by OI rise, OI fall and volume, stock options
    by OI rise, index options by OI and by volume, and the index-option strikes by put-call ratio."""
    return _data("movers", category=category, segment=segment, at=at, limit=limit)


@tool
def desk_company_info(
    symbol: Annotated[str, Field(min_length=1, max_length=40, description="An NSE F&O share, e.g. RELIANCE.")],
    weeks: Annotated[int, Field(ge=1, le=260, description="How many weeks back to compare with (13 is a quarter).")] = 13,
) -> dict:
    """An F&O stock's fundamentals from Dhan's weekly Company Info: market cap (₹ crore), PE, PB, ROE, ROCE, debt to
    equity, dividend yield, EPS, 52-week range, and the promoter, FII, DII and public holding, with the change in
    percentage points against the snapshot `weeks` earlier."""
    return _data("company-info", symbol=symbol, weeks=weeks)


@tool
def desk_technical(
    symbol: Annotated[str, Field(min_length=1, max_length=40, description="An NSE share or an index: RELIANCE, NIFTY, BANKNIFTY.")],
    interval: Annotated[Literal["D", "1", "5", "15"], Field(description="Candle length: D (daily) or 1, 5, 15 minutes.")] = "D",
) -> dict:
    """Dhan's technical indicators for an NSE share or an index now: SMA and EMA 5 to 200, RSI 14, MACD, Stochastic,
    ATR, ADX, Williams %R, ROC and classic, Fibonacci and Camarilla pivots, each with Dhan's own reading (Bullish,
    Oversold...). Values are as of Dhan's latest closed candle."""
    return _data("technical", symbol=symbol, interval=interval)


@tool
def desk_option_chain(
    underlying: Annotated[str, Field(min_length=1, max_length=32, description="NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, CRUDEOIL, or an F&O stock.")],
    expiry: IstDate = None,
    at: IstTime = None,
    strikes: Annotated[int, Field(ge=1, le=25, description="Strikes each side of the ATM strike.")] = 10,
) -> dict:
    """An index's or F&O stock's option chain as the desk recorded it (now, or as at `at`): the strikes around the
    money with LTP, open interest, OI change, IV and delta for calls and puts, and the whole chain's put-call ratio,
    max pain, call wall, put wall and OI totals. The nearest expiry unless one is given."""
    return _data("option-chain", underlying=underlying, expiry=expiry, at=at, strikes=strikes)


@tool
def desk_price_history(
    symbol: Annotated[str, Field(min_length=1, max_length=40, description="An NSE share, an index or a full symbol: RELIANCE, NIFTY, NSE:RELIANCE-EQ.")],
    interval: Annotated[Literal["day", "15m", "5m"], Field(description="day: OHLC per day over a range; 15m or 5m: one day's bars.")] = "day",
    from_date: Annotated[str | None, Field(max_length=10, description="day: the first day (yyyy-MM-dd); 15m/5m: a start time (HH:mm).")] = None,
    to_date: Annotated[str | None, Field(max_length=10, description="day: the last day (yyyy-MM-dd); 15m/5m: an end time (HH:mm).")] = None,
    date: IstDate = None,
    limit: Annotated[int | None, Field(ge=1, le=100, description="Rows, the newest: 50 days or 75 bars by default.")] = None,
) -> dict:
    """A symbol's prices from the desk's candle store: OHLC per day with each day's change over a range (today too,
    from the live bars), or one day's 5- or 15-minute bars with each bar's change, both with a summary (open, high,
    low, last and the change). For 'how did NIFTY do this month' or 'RELIANCE today'."""
    return _data("price-history", symbol=symbol, interval=interval, date=date, limit=limit, **{"from": from_date, "to": to_date})


@tool
def desk_runs(
    view: Annotated[Literal["days", "strategies", "runs", "trades"], Field(description="days: P&L per day; strategies: per strategy; runs: each run; trades: one day's legs.")] = "days",
    from_date: IstDate = None,
    to_date: IstDate = None,
    date: IstDate = None,
    strategy: Annotated[str | None, Field(max_length=60, description="One strategy by the owner's name for it (Opener, Breaker, Guard, Sniper) or its id; other text matches every strategy whose name contains it.")] = None,
    account: Annotated[str | None, Field(max_length=100, description="Only this account (user name).")] = None,
    limit: Annotated[int, Field(ge=1, le=100, description="Rows to return.")] = 50,
) -> dict:
    """The desk's live paper runs and their P&L in rupees (net = realized - charges + open legs marked to market):
    by day or by strategy over a range (from_date to to_date, at most 31 days; the last 7 by default), the runs
    themselves, or one day's trades (view=trades with date, today by default)."""
    return _data("runs", view=view, date=date, strategy=strategy, account=account, limit=limit, **{"from": from_date, "to": to_date})


@tool(untrusted=True)  # the deploy record quotes commit messages, and the feeds name their own state: text from elsewhere
def desk_server_info() -> dict:
    """The OpenFNO desk server's health and configuration summary: its OS, CPU, memory, disk, uptime and load; the
    state of its services (the desk supervisor, Sentinel, the Cloudflare tunnel, the pager); the commit deployed and
    when; the database's size and largest tables; the live feeds' heartbeats; and the last archive to Drive. A part
    the desk could not read says so ("not readable") rather than being guessed. When the person asks about "the
    servers", "both servers" or server info in general, also call server_info (the Ira server's own tool) if you have
    it, and report both, naming each: the Ira server and the OpenFNO desk server."""
    return _data("server")
