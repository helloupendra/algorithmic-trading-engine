"""
backtest/lab/parse.py

The owner's words (English or Hinglish) to a Strategy Lab spec, by the desk's language model (core/llm.py).

The model only drafts. Its answer is checked by spec.check() like any hand-written spec, every expression is
parsed against the whitelist, and the plain-words reading (spec.describe) is shown back before anything runs, so a
misreading is visible, never silent. Whatever the words do not say is left at the documented default and listed
under assumptions.
"""

from __future__ import annotations

import json
from typing import Any, Dict, List, Optional

from backtest.lab.spec import check, describe

SYSTEM = """You turn an Indian index-option trader's strategy, written in English or Hinglish, into a JSON spec for a
backtester. The desk only BUYS options: a bullish setup buys a CE, a bearish one buys a PE. Never invent numbers the
text does not give; leave such a field out (the default applies) and say so in "assumptions".

Answer with ONE JSON object and nothing else: {"spec": {...}, "assumptions": ["..."]}.

The spec (leave out any field you do not need; defaults in brackets):
{
  "name": "short name",
  "underlying": "NIFTY" | "BANKNIFTY" | "SENSEX",
  "timeframe": 1|2|3|5|10|15|30|60   [5]  signal candle minutes, built from 09:15
  "session": {"first_candle": "HH:MM" [09:15], "last_entry": "HH:MM" [15:10], "square_off": "HH:MM" [15:15]},
  "day_filter": [conditions]   [none]
  "setup": {"long": [conditions, all must hold], "short": [conditions]},
  "entry": {"when": "next_open" | "close" | "break", "level": {"long": expr, "short": expr}, "valid_for": n | "day"},
  "trade": {"long": "CE", "short": "PE", "strike": {"round_to": 50|100|..., "itm_steps": 0}, "lots": n [1]},
  "exit": {
    "target": {"premium_points": n} | {"premium_percent": n} | {"index_points": n} | null,
    "stop": {"premium_points": n} | {"premium_percent": n} | {"index_points": n} |
            {"index_level": {"long": expr, "short": expr}} | null,
    "trail": {"index_points": n} | {"index_expr": {"long": expr, "short": expr}} | {"premium_points": n} | null,
    "exit_when": {"long": [conditions], "short": [conditions]} | null,
    "max_minutes": n | null
  },
  "limits": {"one_at_a_time": true, "max_trades_per_day": n|null, "max_losses_per_day": n|null,
             "day_loss": rupees|null, "day_profit": rupees|null},
  "capital": rupees [30000],
  "costs": {"charges": true, "slippage_percent": 0}
}

Conditions are expressions on the candle that just closed:
  c0 = the candle that just closed, c1 = the one before, c2 ... Fields: open high low close body range mid
  upper_wick lower_wick green red.   Example: "c0.high > c1.high"
  Indicators at c0: ema(n) sma(n) rsi(n) atr(n) adx(n) plus_di(n) minus_di(n) supertrend(n, m) supertrend_dir(n, m)
  bb_upper(n, k) bb_mid(n, k) bb_lower(n, k) macd(f, s, g) macd_signal(f, s, g) macd_hist(f, s, g) stoch_k(n, s)
  stoch_d(n, s) highest(n) lowest(n); any indicator takes ago=n.
  Day values: day.open day.high day.low, prev_day.open/high/low/close/range, adr(n), gap, gap_percent,
  orb(minutes).high/low/range, window("09:20", "09:30").high/low/range, time (HHMM number, close of c0),
  weekday (0 Monday), is_expiry, days_to_expiry.
  cross_above(a, b), cross_below(a, b), and, or, not, + - * /, abs(), min(), max(), comparisons.

Meanings to keep:
  * "candle 1, candle 2, buy at candle 3": c1 is candle 1, c0 is candle 2, entry.when "next_open". If candle 1 is
    the 09:20 candle, session.first_candle is "09:20".
  * "breaks the high but not the low" means c0.high > c1.high and c0.low > c1.low (strictly, unless the text allows
    equal).
  * "stop at candle 2's low/high" is exit.stop.index_level {"long": "c0.low", "short": "c0.high"}.
  * "+20 target" on the option is exit.target.premium_points 20; "10 point SL" on the option is premium_points 10
    unless the text says index/NIFTY points.
  * "nearest 100 strike" is trade.strike.round_to 100.
  * "2 lots" is trade.lots 2; "130 qty" on NIFTY is 2 lots (lot 65), on BANKNIFTY lot 30, SENSEX lot 20.
  * "last trade at 15:10" is session.last_entry "15:10"; "exit at 15:15" is session.square_off "15:15".
  * A range then a break of it is entry.when "break" with entry.level, e.g. range of 09:20-09:30:
    setup long ["time == 930"] and short ["time == 930"] (the candle closing at 09:30), entry.level
    {"long": "window(\\"09:20\\", \\"09:30\\").high", "short": "window(\\"09:20\\", \\"09:30\\").low"},
    valid_for "day"; "one trade a day" is limits.max_trades_per_day 1.
"""

EXAMPLE_TEXT = ("NIFTY 5 min. Skip 09:15. Candle 1 = 09:20. Candle 2 breaks candle 1 high and does not touch its low "
                "-> CE; breaks the low without touching the high -> PE. Buy at the open of candle 3, nearest 100 "
                "strike, 2 lots. Target +20 premium. SL at candle 2 low for CE, high for PE. Last trade 15:10, exit "
                "15:15.")
EXAMPLE_SPEC = {
    "name": "Three-candle breakout", "underlying": "NIFTY", "timeframe": 5,
    "session": {"first_candle": "09:20", "last_entry": "15:10", "square_off": "15:15"},
    "setup": {"long": ["c0.high > c1.high", "c0.low > c1.low"], "short": ["c0.low < c1.low", "c0.high < c1.high"]},
    "entry": {"when": "next_open"}, "trade": {"strike": {"round_to": 100}, "lots": 2},
    "exit": {"target": {"premium_points": 20}, "stop": {"index_level": {"long": "c0.low", "short": "c0.high"}}},
}


def _messages(text: str) -> List[Dict[str, str]]:
    return [
        {"role": "user", "content": EXAMPLE_TEXT},
        {"role": "assistant", "content": json.dumps({"spec": EXAMPLE_SPEC, "assumptions": [
            "capital not given: ₹30,000", "charges counted, no slippage"]})},
        {"role": "user", "content": text},
    ]


def parse_text(text: str, client: Optional[Any] = None) -> Dict[str, Any]:
    """{spec|None, words, assumptions, errors}: the drafted spec, checked."""
    text = (text or "").strip()
    if not text:
        return {"spec": None, "words": [], "assumptions": [], "errors": ["write the strategy first"]}
    if len(text) > 6000:
        return {"spec": None, "words": [], "assumptions": [], "errors": ["the text is longer than 6,000 characters"]}
    if client is None:
        from core.llm import LlmClient
        client = LlmClient.from_env()
    answer = client.ask(_messages(text), tier="judge", system=SYSTEM, max_tokens=3000, temperature=0.0,
                        timeout=35.0, want_json=True)
    data = answer.data if isinstance(answer.data, dict) else {}
    raw = data.get("spec") if isinstance(data.get("spec"), dict) else (data if "setup" in data else None)
    assumptions = [str(a)[:300] for a in (data.get("assumptions") or []) if str(a).strip()][:20]
    if raw is None:
        return {"spec": None, "words": [], "assumptions": assumptions,
                "errors": ["the model's answer had no spec; try writing the rules as separate lines"]}
    spec, errors = check(raw)
    return {"spec": spec, "words": describe(spec) if not errors else [], "assumptions": assumptions,
            "errors": errors, "model": answer.model}
