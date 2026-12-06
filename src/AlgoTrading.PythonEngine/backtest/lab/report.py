"""
backtest/lab/report.py

The Strategy Lab's result document (docs/modules/strategy_lab.md, section 5). Simple P&L first (points × units),
charges shown beside it, never mixed in silently. Money is rupees, rounded.
"""

from __future__ import annotations

from collections import Counter, defaultdict
from typing import Any, Dict, List, Optional, Sequence, Tuple

#: Trades listed in the result document. The summary, the account, the equity curve and every table count all of
#: them; past this the document would outgrow what the API accepts in one request (about 350 bytes a trade).
MAX_TRADES_KEPT = 40000


def _group(trades: Sequence[Dict[str, Any]], key) -> List[Dict[str, Any]]:
    g: Dict[str, List[Dict[str, Any]]] = defaultdict(list)
    for t in trades:
        g[key(t)].append(t)
    out = []
    for k in sorted(g):
        v = g[k]
        net = sum(x["pnl"] for x in v)
        ch = sum(x["charges"] for x in v)
        out.append({"key": k, "trades": len(v), "win_rate": round(100.0 * sum(x["pnl"] > 0 for x in v) / len(v), 1),
                    "net": round(net), "net_after_charges": round(net - ch)})
    return out


def summary(trades: Sequence[Dict[str, Any]]) -> Dict[str, Any]:
    if not trades:
        return {"trades": 0, "net": 0, "charges": 0, "net_after_charges": 0, "win_rate": None,
                "break_even_win_rate": None, "avg_win": None, "avg_loss": None, "profit_factor": None,
                "max_drawdown": 0, "drawdown_from": None, "drawdown_to": None, "days_traded": 0, "days_up": 0,
                "days_down": 0, "best_day": None, "worst_day": None, "months_up": 0, "months": 0}
    pnl = [t["pnl"] for t in trades]
    wins, losses = [p for p in pnl if p > 0], [p for p in pnl if p <= 0]
    aw = sum(wins) / len(wins) if wins else 0.0
    al = sum(losses) / len(losses) if losses else 0.0
    daily: Dict[str, float] = defaultdict(float)
    monthly: Dict[str, float] = defaultdict(float)
    for t in trades:
        daily[t["day"]] += t["pnl"]
        monthly[t["day"][:7]] += t["pnl"]
    run = peak = dd = 0.0
    dd_from = dd_to = peak_day = None
    for d in sorted(daily):
        run += daily[d]
        if run > peak:
            peak, peak_day = run, d
        if run - peak < dd:
            dd, dd_from, dd_to = run - peak, peak_day, d
    ch = sum(t["charges"] for t in trades)
    best = max(daily.items(), key=lambda kv: kv[1])
    worst = min(daily.items(), key=lambda kv: kv[1])
    return {
        "trades": len(trades), "net": round(sum(pnl)), "charges": round(ch), "net_after_charges": round(sum(pnl) - ch),
        "win_rate": round(100.0 * len(wins) / len(pnl), 1),
        "break_even_win_rate": round(100.0 * -al / (aw - al), 1) if wins and losses else None,
        "avg_win": round(aw) if wins else None, "avg_loss": round(al) if losses else None,
        "profit_factor": round(sum(wins) / -sum(losses), 2) if losses and sum(losses) < 0 else None,
        "max_drawdown": round(dd), "drawdown_from": dd_from, "drawdown_to": dd_to,
        "days_traded": len(daily), "days_up": sum(v > 0 for v in daily.values()),
        "days_down": sum(v <= 0 for v in daily.values()),
        "best_day": [best[0], round(best[1])], "worst_day": [worst[0], round(worst[1])],
        "months_up": sum(v > 0 for v in monthly.values()), "months": len(monthly),
    }


def account(trades: Sequence[Dict[str, Any]], capital: float, units: int) -> Dict[str, Any]:
    """The starting capital carried through the trades in order, before and after charges."""
    bal = bal_c = float(capital)
    low, low_day = float(capital), None
    cannot: Optional[Dict[str, Any]] = None
    zero_on = None
    for t in trades:
        need = t["entry"] * units
        if cannot is None and bal_c < need:
            cannot = {"day": t["day"], "time": t["entry_time"], "balance": round(bal_c), "needed": round(need)}
        bal += t["pnl"]
        bal_c += t["pnl"] - t["charges"]
        if bal_c < low:
            low, low_day = bal_c, t["day"]
        if zero_on is None and bal_c <= 0:
            zero_on = t["day"]
    return {"capital": round(capital), "end": round(bal), "end_after_charges": round(bal_c), "low": round(low),
            "low_day": low_day, "cannot_pay_from": cannot, "zero_on": zero_on}


def equity(trades: Sequence[Dict[str, Any]], sessions: Sequence[str]) -> List[List[Any]]:
    by_day: Dict[str, Tuple[float, float]] = defaultdict(lambda: (0.0, 0.0))
    for t in trades:
        a, b = by_day[t["day"]]
        by_day[t["day"]] = (a + t["pnl"], b + t["pnl"] - t["charges"])
    run = run_c = 0.0
    out = []
    for d in sessions:
        a, b = by_day.get(d, (0.0, 0.0))
        run += a
        run_c += b
        out.append([d, round(run), round(run_c)])
    return out


def build(spec: Dict[str, Any], words: List[str], units: int, trades: List[Dict[str, Any]],
          skipped: List[Tuple[str, str, str]], sessions: List[str], start: str, end: str,
          rule_notes: Dict[str, int]) -> Dict[str, Any]:
    reasons = Counter(r for _, _, r in skipped)
    notes = [
        "Simple P&L: (exit - entry) × units on real 1-minute option bars; charges are shown beside it, not inside it.",
        "Lot sizes are today's for every year, so rupees scale but the rule's edge does not.",
        "STT on option premium follows the date of each trade (0.05% before 1 Apr 2023, 0.0625% to 30 Sep 2024, "
        "0.1% to 31 Mar 2026, 0.15% after); other charges use today's rates.",
    ]
    for label, n in rule_notes.items():
        if n:
            notes.append(f"{n} setup{'s' if n != 1 else ''} not taken: {label}.")
    if reasons:
        notes.append(f"{sum(reasons.values())} setups could not be priced and were skipped, never filled at a guess: "
                     + ", ".join(f"{k} {v}" for k, v in reasons.most_common()) + ".")
    if len(trades) > MAX_TRADES_KEPT:
        notes.append(f"The trade list shows the first {MAX_TRADES_KEPT:,} of {len(trades):,} trades; every figure and "
                     "table counts all of them.")
    no_opt_days = sorted({d for d, _, r in skipped if r == "no option data that day"})
    if no_opt_days:
        notes.append(f"{len(no_opt_days)} sessions had no option bars ({no_opt_days[0]} to {no_opt_days[-1]}).")
    return {
        "spec": spec,
        "words": words,
        "period": {"from": start, "to": end, "sessions": len(sessions),
                   "first_session": sessions[0] if sessions else None, "last_session": sessions[-1] if sessions else None},
        "summary": summary(trades),
        "account": account(trades, spec["capital"], units),
        "equity": equity(trades, sessions),
        "by_year": _group(trades, lambda t: t["day"][:4]),
        "by_month": _group(trades, lambda t: t["day"][:7]),
        "by_exit": _group(trades, lambda t: t["result"]),
        "by_side": _group(trades, lambda t: t["side"]),
        "by_hour": _group(trades, lambda t: t["entry_time"][:2]),
        "trades": trades[:MAX_TRADES_KEPT],
        "skipped": {"total": len(skipped), "by_reason": dict(reasons),
                    "list": [{"day": d, "time": t, "reason": r} for d, t, r in skipped[:2000]]},
        "units": units,
        "notes": notes,
    }
