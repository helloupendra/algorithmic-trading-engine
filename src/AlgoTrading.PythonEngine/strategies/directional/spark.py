"""
strategies/directional/spark.py

Spark has two entry modes on NIFTY's 5-minute candles.

`entry_mode: hh_ll` (the default since 2 Dec 2026): before 10:00, every higher high and every lower low.

  - From 09:20, each candle is compared with the candle before it (09:20 with 09:15, 09:25 with 09:20, ...). The
    moment NIFTY trades above the previous candle's high (a higher high) it buys the ATM call; the moment it trades
    below the previous candle's low (a lower low), the ATM put. A wick is enough; the candle need not close there.
  - One position at a time. A break against the position closes it and buys the other side (stop and reverse); a
    break on the position's own side does nothing.
  - No new entry at or after `entry_until` (10:00). A position still open then exits at the next break against it,
    with no reverse (`late_exit: break`), or on Spark's trail (`late_exit: trail`); what is still open is sold at
    15:15. `break_of: swing` breaks the highest high since the last lower-low candle and the lowest low since the
    last higher-high candle instead of the previous candle. No day filter unless `max_prev_range` is set.
  - Live reads every tick of the spot against the closed candles before it; a replay reads each closed candle's high
    and low against the one before it.

`entry_mode: range`: the 09:20 range break of 30 Nov 2026, after a narrow day, entered a little beyond the range, with a
trailing stop. `{"entry_mode": "range", "max_prev_range": 0.8}` is that rule exactly:

  - The range is the 09:20 and 09:25 five-minute candles together: the higher high and the lower low.
  - The day filter: it trades only when yesterday's range (high - low) is at most `max_prev_range` (0.8) x ADR10,
    the mean high - low of the 10 sessions before today. A day after a wide one is skipped.
  - From 09:30, the first time NIFTY trades `entry_offset_adr` (0.15) x ADR10 above the range it buys the call, as far
    below it the put. Live it reads every tick of the spot, a replay reads each closed candle's high and low.
  - The strike is ATM (`itm_steps` strikes in the money when set), the nearest expiry. One trade a day.
  - The stop is on NIFTY. It starts at the range's other side (the low for a call, the high for a put). With
    `stop: trail` (the default) it then follows NIFTY's best price since the entry level, one range width behind, and
    never goes back; with `stop: range` it stays at the other side.
  - No target. What is still open is sold at `square_off_ist` (15:15).
  - ADR10 and yesterday's range come from the index candles of the warm-up (twelve sessions of 5-minute candles,
    the same history TrendRider reads). Without ten complete sessions before today, or with a short yesterday, it
    says so in the run's log and does not trade that day.

The first version of 29 Nov 2026 (no day filter, a plain wick through the range, the stop at the other side) is
entry_mode=range, max_prev_range=0, entry_offset_adr=0, stop=range. It failed its check on 2020-25. The range rule is
the one the Spark research of 30 Nov kept: chosen on NIFTY 2020-23, then checked on NIFTY 2024-26, BANKNIFTY and
SENSEX, all in simple P&L before costs. The higher-high / lower-low mode is the owner's rule of 2 Dec 2026. Spark runs
on paper.
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from functools import lru_cache
from typing import Any, Dict, List, Optional, Tuple

from strategies.base_strategy import (BarFrame, BaseStrategy, ContractRequirement, DataRequirement, StrategyInput,
                                      StrategySignal)

IST = timezone(timedelta(hours=5, minutes=30))
BAR_MINUTES = 5
RANGE_BARS = ("09:20", "09:25")
FIRST_BAR = "09:15"
FIRST_ENTRY = "09:30"
# hh_ll: the first candle compared with the one before it.
FIRST_BREAK = "09:20"
SESSION_LAST = "15:25"
MODES = ("hh_ll", "range")
BREAKS = ("candle", "swing")
LATE_EXITS = ("break", "trail")
STOPS = ("range", "trail")
DAY_FILTERS = ("off", "0920", "0925", "either")
OPTION = {"BUY": "call", "SELL": "put"}
# ADR10: the mean high - low of the last ten complete sessions before today.
ADR_DAYS = 10
SESSION_CANDLES = 75
# A session with fewer 5-minute candles than this is short: its high and low are not trusted.
FULL_SESSION_CANDLES = 60
KEEP_DAYS = ADR_DAYS + 5


@lru_cache(maxsize=65536)
def _ist_text(stamp: str) -> Optional[datetime]:
    try:
        return datetime.fromisoformat(stamp.replace("Z", "+00:00")).astimezone(IST)
    except ValueError:
        return None


def _ist(stamp: Any) -> Optional[datetime]:
    return _ist_text(str(stamp))


def _hhmm(value: Any, name: str) -> str:
    try:
        return datetime.strptime(str(value).strip(), "%H:%M").strftime("%H:%M")
    except ValueError as ex:
        raise ValueError(f"{name} must be HH:MM, got {value!r}") from ex


def _number(value: Any, name: str) -> float:
    """A multiple of ADR10; "off" (or nothing) is 0."""
    if value is None or str(value).strip().lower() in ("", "off", "none", "false"):
        return 0.0
    try:
        return float(value)
    except (TypeError, ValueError) as ex:
        raise ValueError(f"{name} must be a number (0 or off turns it off), got {value!r}") from ex


def _pts(x: float) -> str:
    """An index price for a reason: two decimals at most (":g" would round 25756.15 to 25756.2)."""
    return f"{x:.2f}".rstrip("0").rstrip(".")


def _candle_of(hhmm: str) -> str:
    """The start (HH:MM) of the 5-minute candle a time falls in."""
    minute = int(hhmm[3:5])
    return f"{hhmm[:3]}{minute - minute % BAR_MINUTES:02d}"


def _candle_before(hhmm: str) -> str:
    """The start (HH:MM) of the 5-minute candle before the one starting at hhmm."""
    t = int(hhmm[:2]) * 60 + int(hhmm[3:5]) - BAR_MINUTES
    return f"{t // 60:02d}:{t % 60:02d}"


class SparkStrategy(BaseStrategy):
    """Before 10:00 buys the side of every higher high / lower low on NIFTY, or (range mode) the 09:20 range break."""

    name = "Spark"
    requires_position_sync = True
    description = (
        "Higher highs and lower lows on 5-minute NIFTY candles, before 10:00. From 09:20 each candle is compared "
        "with the one before it: the moment NIFTY trades above the previous candle's high it buys the ATM call, "
        "below the previous candle's low the ATM put. One position at a time: a break against it closes it and buys "
        "the other side; a break on its own side does nothing. No new entry from 10:00; a position still open exits "
        "at the next break against it, with no reverse, or at 15:15. No day filter and no offset. "
        "entry_mode=range max_prev_range=0.8 is the 09:20 range rule of 30 Nov (after a narrow day, 0.15 x ADR10 "
        "beyond the 09:20-09:30 range, a one-width trail, one trade a day). Research in simple P&L before costs; "
        "it runs on paper."
    )
    category = "Directional"
    legs_summary = ("Buy CE ATM when NIFTY trades above the previous 5-minute candle's high, Buy PE ATM below its "
                    "low; stop and reverse before 10:00, one position at a time (itm_steps)")
    default_lots = 1
    default_params: Dict[str, Any] = {
        # "hh_ll": every higher high / lower low against the previous candle before entry_until, stop and reverse.
        # "range": the 09:20 range break of 30 Nov, one trade a day (with max_prev_range 0.8, that rule exactly).
        "entry_mode": "hh_ll",
        # Strikes in the money for the option bought; 0 is ATM.
        "itm_steps": 0,
        # The day filter, in both modes: trade only when yesterday's range (high - low) is at most this many times
        # ADR10, the mean range of the 10 sessions before today. 0 turns it off.
        "max_prev_range": 0,
        # hh_ll: no new entry at or after this time.
        "entry_until": "10:00",
        # hh_ll: what the break is of. "candle": the previous candle's high / low. "swing": the highest high since the
        # last lower-low candle / the lowest low since the last higher-high candle (since 09:15 before either).
        "break_of": "candle",
        # hh_ll: how a position still open at entry_until exits. "break": the next break against it, with no reverse.
        # "trail": one 09:20-09:30 range width behind NIFTY's best price since the entry, from entry_until.
        "late_exit": "break",
        # range: how far beyond the range the break must reach, in ADR10: the call at range high + this x ADR10, the
        # put at range low - this x ADR10. 0 is the plain wick through the range.
        "entry_offset_adr": 0.15,
        # range: "trail": the stop starts at the range's other side and follows NIFTY's best price since the entry
        # level, one range width behind, never back. "range": it stays at the range's other side.
        "stop": "trail",
        # range: trade only some days: "0920" when the 09:20 candle closed outside the 09:15 candle, "0925" when the
        # 09:25 candle closed outside the 09:20 candle, "either" for both. Off: neither held up on 2020-25.
        "day_filter": "off",
        # range: no new entry after this time.
        "last_entry": "15:10",
        # What is still open is sold at this time.
        "square_off_ist": "15:15",
    }
    # Twelve sessions of 5-minute candles: ADR10 needs ten complete ones before today, and a late start still sees
    # the morning.
    warmup_bars = SESSION_CANDLES * 12

    def __init__(self, params: Dict[str, Any] = None):
        params = dict(params or {})
        p = {**self.default_params, **{k: v for k, v in params.items() if k in self.default_params}}
        self.params = {**params, **p}
        self.entry_mode = str(p["entry_mode"]).strip().lower()
        if self.entry_mode not in MODES:
            raise ValueError(f"entry_mode must be one of {', '.join(MODES)}")
        self.break_of = str(p["break_of"]).strip().lower()
        if self.break_of not in BREAKS:
            raise ValueError(f"break_of must be one of {', '.join(BREAKS)}")
        self.late_exit = str(p["late_exit"]).strip().lower()
        if self.late_exit not in LATE_EXITS:
            raise ValueError(f"late_exit must be one of {', '.join(LATE_EXITS)}")
        try:
            self.itm_steps = int(p["itm_steps"])
        except (TypeError, ValueError) as ex:
            raise ValueError(f"itm_steps must be a whole number: {ex}") from ex
        if not 0 <= self.itm_steps <= 5:
            raise ValueError("itm_steps must be between 0 (ATM) and 5")
        self.max_prev_range = _number(p["max_prev_range"], "max_prev_range")
        self.entry_offset = _number(p["entry_offset_adr"], "entry_offset_adr")
        if not 0 <= self.max_prev_range <= 5:
            raise ValueError("max_prev_range must be from 0 (off) to 5")
        if not 0 <= self.entry_offset <= 1:
            raise ValueError("entry_offset_adr must be from 0 (the plain wick) to 1")
        # The first version and hh_ll read today's candles only; the filter and the offset need the sessions before.
        self.needs_history = self.max_prev_range > 0 or (self.entry_mode == "range" and self.entry_offset > 0)
        self.stop_kind = str(p["stop"]).strip().lower()
        if self.stop_kind not in STOPS:
            raise ValueError(f"stop must be one of {', '.join(STOPS)}")
        self.day_filter = str(p["day_filter"]).strip().lower()
        if self.day_filter not in DAY_FILTERS:
            raise ValueError(f"day_filter must be one of {', '.join(DAY_FILTERS)}")
        self.last_entry = _hhmm(p["last_entry"], "last_entry")
        self.square_off = _hhmm(p["square_off_ist"], "square_off_ist")
        if not FIRST_ENTRY <= self.last_entry < self.square_off:
            raise ValueError(f"last_entry must be from {FIRST_ENTRY} and before square_off_ist")
        self.entry_until = _hhmm(p["entry_until"], "entry_until")
        if not FIRST_BREAK < self.entry_until <= self.square_off:
            raise ValueError(f"entry_until must be after {FIRST_BREAK} and at most square_off_ist")
        self.lots = self.lots_from(params, self.default_lots)

    def get_data_requirements(self=None) -> List[DataRequirement]:
        return [DataRequirement(symbol_type="index", resolution="5m")]

    @classmethod
    def get_contract_requirements(cls, params: Optional[Dict[str, Any]] = None) -> List[ContractRequirement]:
        """The call and the put `itm_steps` strikes in the money (0: ATM), read as buy_ce / buy_pe."""
        raw = (params or {}).get("itm_steps", cls.default_params["itm_steps"])
        try:
            steps = int(raw)
        except (TypeError, ValueError):
            steps = int(cls.default_params["itm_steps"])
        moneyness = "itm" if steps > 0 else "atm"
        return [ContractRequirement(key="buy_ce", option_type="CE", moneyness=moneyness, steps=steps),
                ContractRequirement(key="buy_pe", option_type="PE", moneyness=moneyness, steps=steps)]

    def initialize_state(self) -> Dict[str, Any]:
        return {
            "today": None,
            "day": None,            # today's filter decision: trade or not, ADR10, yesterday's range, the note
            "history": {},          # past sessions from the candles: date -> [high, low, candles]
            "history_upto": None,   # the newest candle folded into history
            "range": None,          # {"high", "low", "width", "up", "down", ...} once 09:30 has come
            "traded": False,        # range: one trade a day
            # range: {"group_id", "direction", "symbol", "stop", "best", "seen", "stop_at"}
            # hh_ll: {"group_id", "direction", "symbol", "level", "best", "stop"}
            "position": None,
            "seen": None,           # the last closed candle (HH:MM) read for an entry; live hh_ll: its first look
            "trades": 0,            # hh_ll: entries today
            "flips": 0,             # hh_ll: of them, reversals of an open position
            "halted": False,        # hh_ll: the run closed Spark's position itself; no new entry today
            "opened": 0,
            "skipped": {},
        }

    # ------------------------------------------------------------------ read --
    def _today(self, inp: StrategyInput, now: datetime) -> List[Tuple[str, BarFrame]]:
        """Today's 5-minute candles that have closed, as (HH:MM, candle): live hands a forming one too."""
        live = inp.mode != "OfflineReplay"
        today = now.date()
        out = []
        # Newest first, back to yesterday: a replay's list holds every candle since the warm-up.
        for frame in reversed((inp.bars.get("5m") or {}).get("index") or []):
            at = _ist(getattr(frame, "timestamp_utc", None))
            if at is None or at.date() > today:
                continue
            if at.date() < today:
                break
            hhmm = at.strftime("%H:%M")
            if not FIRST_BAR <= hhmm <= SESSION_LAST:
                continue
            if live and at + timedelta(minutes=BAR_MINUTES) > now:
                continue
            out.append((hhmm, frame))
        out.sort(key=lambda x: x[0])
        return out

    def _remember(self, state: Dict[str, Any], inp: StrategyInput, now: datetime) -> None:
        """Fold the closed candles not seen yet into each session's high, low and candle count."""
        history = state.setdefault("history", {})
        upto = _ist(state["history_upto"]) if state.get("history_upto") else None
        meta = inp.metadata or {}
        # Warm-up candles are history, all closed; live hands the forming candle beside the closed ones.
        asof = None
        if inp.mode != "OfflineReplay":
            asof = _ist(meta.get("bars_as_of")) if meta.get("source") == "warmup" and meta.get("bars_as_of") else now
        fresh = []
        for frame in reversed((inp.bars.get("5m") or {}).get("index") or []):
            at = _ist(getattr(frame, "timestamp_utc", None))
            if at is None:
                continue
            if upto is not None and at <= upto:
                break
            if asof is not None and at + timedelta(minutes=BAR_MINUTES) > asof:
                continue
            if FIRST_BAR <= at.strftime("%H:%M") <= SESSION_LAST:
                fresh.append((at, frame))
        if not fresh:
            return
        for at, b in reversed(fresh):
            day = at.date().isoformat()
            row = history.get(day)
            if row is None:
                history[day] = [float(b.high), float(b.low), 1]
            else:
                row[0], row[1], row[2] = max(row[0], float(b.high)), min(row[1], float(b.low)), row[2] + 1
        state["history_upto"] = fresh[0][0].isoformat()
        for day in sorted(history)[:-KEEP_DAYS]:
            del history[day]

    def _day_rule(self, state: Dict[str, Any], today: str) -> Dict[str, Any]:
        """Whether today is a trading day for Spark, from the sessions before it, with a note for the log."""
        if not self.needs_history:
            note = ("no day filter and no entry offset: the plain range break" if self.entry_mode == "range" else
                    f"no day filter: every higher high and lower low against the {self._break_words()} before "
                    f"{self.entry_until}")
            return {"trade": True, "adr10": None, "note": note}
        history = state.get("history") or {}
        past = sorted(d for d in history if d < today)
        full = [d for d in past if history[d][2] >= FULL_SESSION_CANDLES][-ADR_DAYS:]
        if len(full) < ADR_DAYS:
            return {"trade": False, "skip": "no_history", "adr10": None,
                    "note": (f"only {len(full)} of the {ADR_DAYS} complete sessions ADR10 needs are in the warm-up "
                             f"before {today}; not trading today rather than trading blind")}
        adr = sum(history[d][0] - history[d][1] for d in full) / ADR_DAYS
        if adr <= 0:
            return {"trade": False, "skip": "no_history", "adr10": None,
                    "note": f"ADR10 from the warm-up is {adr:g}; not trading today rather than trading blind"}
        out: Dict[str, Any] = {"adr10": adr, "offset": self.entry_offset * adr}
        if self.entry_mode == "hh_ll":
            levels = f"; every higher high and lower low against the {self._break_words()} before {self.entry_until}"
        else:
            levels = (f"; the break must reach {self.entry_offset:g} x ADR10 = {self.entry_offset * adr:.2f} points "
                      f"beyond the range" if self.entry_offset else "; a wick through the range is the break")
        if not self.max_prev_range:
            return {**out, "trade": True, "note": f"ADR10 {adr:.2f}, no day filter{levels}"}
        yesterday = past[-1]
        high, low, candles = history[yesterday]
        if candles < FULL_SESSION_CANDLES:
            return {**out, "trade": False, "skip": "short_yesterday", "yesterday": yesterday,
                    "note": (f"yesterday ({yesterday}) has only {candles} of {SESSION_CANDLES} candles, so its range "
                             f"is not known; not trading today rather than trading blind")}
        ratio = (high - low) / adr
        out.update(yesterday=yesterday, prev_range=high - low, ratio=ratio)
        words = (f"yesterday's ({yesterday}) range {high - low:.2f} is {ratio:.2f} x ADR10 {adr:.2f} "
                 f"(at most {self.max_prev_range:g} trades)")
        if ratio > self.max_prev_range:
            return {**out, "trade": False, "skip": "yesterday_wide", "note": f"{words}: skipping today"}
        return {**out, "trade": True, "note": f"{words}: trading today{levels}"}

    def _range(self, bars: List[Tuple[str, BarFrame]], day: Dict[str, Any]) -> Optional[Dict[str, Any]]:
        by_time = dict(bars)
        if not all(t in by_time for t in RANGE_BARS):
            return None
        c20, c25 = by_time["09:20"], by_time["09:25"]
        high, low = float(max(c20.high, c25.high)), float(min(c20.low, c25.low))
        c15 = by_time.get(FIRST_BAR)
        out_0920 = c15 is not None and (c20.close > c15.high or c20.close < c15.low)
        out_0925 = c25.close > c20.high or c25.close < c20.low
        ok = {"off": True, "0920": out_0920, "0925": out_0925, "either": out_0920 or out_0925}[self.day_filter]
        offset = float(day.get("offset") or 0.0)
        return {"high": high, "low": low, "width": high - low, "offset": offset, "up": high + offset,
                "down": low - offset, "filter_ok": bool(ok), "c0920_out": bool(out_0920), "c0925_out": bool(out_0925)}

    def _skip(self, state: Dict[str, Any], why: str) -> None:
        state["skipped"][why] = state["skipped"].get(why, 0) + 1

    # ------------------------------------------------------------------- run --
    def on_bar(self, state: Dict[str, Any], inp: StrategyInput) -> List[StrategySignal]:
        meta = inp.metadata or {}
        now = _ist(inp.timestamp_utc)
        if now is None:
            return []
        self._remember(state, inp, now)
        if meta.get("source") == "warmup":
            return []
        today = now.date().isoformat()
        if state["today"] != today or state.get("day") is None:
            if state["today"] != today:
                state.update(today=today, range=None, traded=False, seen=None, trades=0, flips=0, halted=False)
            state["day"] = self._day_rule(state, today)
            if not state["day"]["trade"]:
                self._skip(state, state["day"]["skip"])
            if inp.mode != "OfflineReplay":
                self._say(inp, today, state["day"]["note"])
        hhmm = now.strftime("%H:%M")
        self._sync(state, inp, hhmm)
        bars = self._today(inp, now)
        if state["range"] is None or "up" not in state["range"]:
            state["range"] = self._range(bars, state["day"])
        spot = float(inp.spot_price) if inp.spot_price and inp.mode != "OfflineReplay" else None
        if self.entry_mode == "hh_ll":
            signals = self._hh_ll(state, inp, bars, hhmm, spot)
        elif state["position"] is not None:
            signals = self._manage(state, inp, bars, hhmm, spot)
        else:
            signals = self._enter(state, inp, bars, hhmm, spot)
        if inp.mode != "OfflineReplay":
            for sig in signals:
                self._say(inp, f"{today} {hhmm}", f"{sig.signal_type} {sig.reason}")
        return signals

    def _say(self, inp: StrategyInput, when: str, what: str) -> None:
        """One line in the run's log."""
        print(f"[{self.name}] {inp.underlying or 'NIFTY'} {when}: {what}", flush=True)

    def _sync(self, state: Dict[str, Any], inp: StrategyInput, hhmm: str) -> None:
        """A position the run closed (its stop-loss, the platform's square-off) frees the strategy."""
        position = state["position"]
        if position is None:
            return
        open_groups = (inp.metadata or {}).get("open_groups")
        if open_groups is not None and position["group_id"] not in open_groups:
            state["position"] = None
            if self.entry_mode == "hh_ll" and not state.get("halted"):
                # Its own breaks would buy straight back what the run's rules just sold.
                state["halted"] = True
                if inp.mode != "OfflineReplay":
                    self._say(inp, f"{state['today']} {hhmm}", f"the run closed the {OPTION[position['direction']]} "
                                                                 f"({position['group_id']}) itself; no new entry today")

    def _enter(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]], hhmm: str,
               spot: Optional[float]) -> List[StrategySignal]:
        rng = state["range"]
        if state["traded"] or rng is None or hhmm < FIRST_ENTRY:
            return []
        if hhmm > self.last_entry or not state["day"]["trade"]:
            return []
        if not rng["filter_ok"]:
            if not rng.get("filter_counted"):
                rng["filter_counted"] = True
                self._skip(state, f"day_filter_{self.day_filter}")
            return []
        up, down = rng["up"], rng["down"]
        live = inp.mode != "OfflineReplay"
        if live and state["seen"] is None:
            # The first look of a live run: a break in candles that closed before it started was the day's first
            # break, and it has gone. Trading a later one would not be the rule.
            gone = [t for t, b in bars if t >= FIRST_ENTRY and (b.high > up or b.low < down)]
            state["seen"] = bars[-1][0] if bars else FIRST_ENTRY
            if gone:
                state["traded"] = True
                self._skip(state, "started_after_the_break")
                return []
        side, how, mark = None, None, _candle_of(hhmm) + "+"
        if spot is not None:
            side = "BUY" if spot > up else "SELL" if spot < down else None
            how = f"NIFTY {_pts(spot)}"
        if side is None:
            # Closed candles from 09:30 not read yet: a replay's only view, and live a wick between two ticks.
            for t, b in bars:
                if t < FIRST_ENTRY or (state["seen"] is not None and t <= state["seen"]):
                    continue
                state["seen"] = t
                over, under = b.high > up, b.low < down
                if over or under:
                    side = ("BUY" if b.close - up > down - b.close else "SELL") if (over and under) else (
                        "BUY" if over else "SELL")
                    how = f"the {t} candle's {'high ' + _pts(b.high) if side == 'BUY' else 'low ' + _pts(b.low)}"
                    mark = t + "+"
                    break
        if side is None:
            return []
        buy = side == "BUY"
        contract = (inp.contracts or {}).get("buy_ce" if buy else "buy_pe")
        if (contract is None or not contract.symbol or contract.option_type.upper() != ("CE" if buy else "PE")
                or str(contract.expiry_date)[:10] < state["today"]):
            self._skip(state, "no_contract")
            return []
        state["traded"] = True
        state["opened"] += 1
        group_id = f"SPK_{str(inp.timestamp_utc).replace(':', '').replace('-', '')[:15]}_{state['opened']:03d}"
        high, low = rng["high"], rng["low"]
        level = up if buy else down
        stop = low if buy else high
        # The entry's own candle is not read for the stop: before the entry its prices were the market's, not the
        # trade's. Live, every tick after the entry is.
        state["position"] = {"group_id": group_id, "direction": side, "symbol": contract.symbol, "stop": stop,
                             "best": level, "seen": mark, "stop_at": {}}
        name = inp.underlying or "NIFTY"
        day = state["day"]
        context = {"range_high": high, "range_low": low, "range_width": round(rng["width"], 2),
                   "entry_level": round(level, 2), "entry_offset_adr": self.entry_offset,
                   "offset_points": round(rng["offset"], 2), "stop": stop, "stop_kind": self.stop_kind,
                   "adr10": round(day["adr10"], 2) if day.get("adr10") else None,
                   "prev_range": round(day["prev_range"], 2) if day.get("prev_range") is not None else None,
                   "prev_range_adr": round(day["ratio"], 3) if day.get("ratio") is not None else None,
                   "max_prev_range": self.max_prev_range, "day_filter": self.day_filter,
                   "c0920_out": rng["c0920_out"], "c0925_out": rng["c0925_out"]}
        the_range = f"the 09:20-09:30 range ({_pts(high)}/{_pts(low)})"
        beyond = (f"{_pts(level)}, {rng['offset']:.2f} points {'above' if buy else 'below'} {the_range}"
                  if rng["offset"] else the_range)
        return [StrategySignal(
            strategy_name=self.name,
            signal_type="OPEN_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=(f"Spark: {how} broke {'above' if buy else 'below'} {beyond}; "
                    f"buying the {'call' if buy else 'put'}, stop at {name} {_pts(stop)}"),
            legs=[{"symbol": contract.symbol, "side": "BUY", "quantity": self.lots}],
            metadata={"group_id": group_id, "direction": side, "spark": context},
        )]

    def _manage(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]], hhmm: str,
                spot: Optional[float]) -> List[StrategySignal]:
        position = state["position"]
        buy = position["direction"] == "BUY"
        rng = state["range"]
        width = rng["width"] if rng else 0.0
        if hhmm >= self.square_off:
            return self._close(state, inp, f"Spark: {self.square_off} square-off")
        held = position.setdefault("stop_at", {})
        forming = _candle_of(hhmm)
        if spot is not None and forming + "+" > position["seen"]:
            # The stop as it stood when the forming candle began. A closed candle read later is held to that: its
            # low may have come before the high that has since raised the trail.
            held.setdefault(forming, position["stop"])
        # Every price not read yet, in order: closed candles after the last one read, then this tick.
        seen: List[Tuple[float, float, str, Optional[float]]] = []
        for t, b in bars:
            if t + "+" <= position["seen"]:
                continue
            seen.append((b.low, b.high, f"the {t} candle", held.pop(t, None)))
            position["seen"] = t + "+"
        if spot is not None:
            seen.append((spot, spot, f"NIFTY {_pts(spot)}", None))
        other_side = rng["low"] if buy else rng["high"]
        for lo, hi, what, was in seen:
            stop = position["stop"] if was is None else was
            if (buy and lo < stop) or (not buy and hi > stop):
                kind = "trailing stop" if self.stop_kind == "trail" and stop != other_side else "range's other side"
                return self._close(state, inp, f"Spark: {what} crossed the stop {_pts(stop)} (the {kind})")
            position["best"] = max(position["best"], hi) if buy else min(position["best"], lo)
            if self.stop_kind == "trail" and width > 0:
                trail = position["best"] - width if buy else position["best"] + width
                position["stop"] = max(position["stop"], trail) if buy else min(position["stop"], trail)
        return []

    def _close(self, state: Dict[str, Any], inp: StrategyInput, reason: str) -> List[StrategySignal]:
        position = state["position"]
        state["position"] = None
        return [StrategySignal(
            strategy_name=self.name,
            signal_type="CLOSE_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=reason,
            legs=[{"symbol": position["symbol"], "side": "SELL", "quantity": self.lots}],
            metadata={"group_id": position["group_id"]},
        )]

    # ---------------------------------------------------------------- hh_ll --
    def _break_words(self) -> str:
        return "previous candle" if self.break_of == "candle" else "swing high and low"

    def _levels(self, before: List[Tuple[str, BarFrame]]) -> Dict[str, Any]:
        """The high and the low a candle breaks, from today's closed candles before it (oldest first)."""
        if self.break_of == "candle":
            t, prev = before[-1]
            return {"up": float(prev.high), "down": float(prev.low),
                    "up_words": f"the {t} candle's high {_pts(prev.high)}",
                    "down_words": f"the {t} candle's low {_pts(prev.low)}"}
        # swing: the highest high since the last lower-low candle, the lowest low since the last higher-high candle.
        hh_from = ll_from = 0
        for n in range(1, len(before)):
            if before[n][1].high > before[n - 1][1].high:
                ll_from = n
            if before[n][1].low < before[n - 1][1].low:
                hh_from = n
        up = max(float(b.high) for _, b in before[hh_from:])
        down = min(float(b.low) for _, b in before[ll_from:])
        return {"up": up, "down": down,
                "up_words": f"{_pts(up)}, the highest high since {before[hh_from][0]}",
                "down_words": f"{_pts(down)}, the lowest low since {before[ll_from][0]}"}

    def _levels_for(self, bars: List[Tuple[str, BarFrame]], candle: str) -> Optional[Dict[str, Any]]:
        """The levels for the candle starting at `candle`; None while the candle just before it is not there."""
        before = [(t, b) for t, b in bars if t < candle]
        if not before or before[-1][0] != _candle_before(candle):
            return None
        return self._levels(before)

    def _hh_ll(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]], hhmm: str,
               spot: Optional[float]) -> List[StrategySignal]:
        """Every higher high and lower low before entry_until, stop and reverse; then the late exit and 15:15."""
        if state["position"] is not None and hhmm >= self.square_off:
            return self._close(state, inp, f"Spark: {self.square_off} square-off")
        if hhmm < FIRST_BREAK:
            return []
        if inp.mode != "OfflineReplay":
            if spot is None:
                return []
            if state["seen"] is None:
                self._late_start(state, inp, bars, hhmm)
            # Live reads ticks only. A closed candle cannot say whether its high came before its low, and here every
            # break can flip the position.
            moves = [(hhmm, _candle_of(hhmm), spot, spot, spot, f"NIFTY {_pts(spot)}")]
        else:
            moves = []
            for t, b in bars:
                if t < FIRST_BREAK or (state["seen"] is not None and t <= state["seen"]):
                    continue
                state["seen"] = t
                moves.append((t, t, float(b.low), float(b.high), float(b.close), f"the {t} candle"))
        out: List[StrategySignal] = []
        for at, candle, low, high, close, how in moves:
            levels = self._levels_for(bars, candle)
            if levels is not None:
                out += self._hh_ll_move(state, inp, at, low, high, close, how, levels)
        return out

    def _late_start(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]],
                    hhmm: str) -> None:
        """The first look of a live run: a break in a candle that closed before it started has gone."""
        state["seen"] = hhmm
        if hhmm >= self.entry_until or not state["day"]["trade"]:
            return
        gone = []
        for t, b in bars:
            levels = self._levels_for(bars, t) if t >= FIRST_BREAK else None
            if levels is not None and (b.high > levels["up"] or b.low < levels["down"]):
                gone.append(t)
        if gone:
            self._skip(state, "started_after_the_break")
            self._say(inp, f"{state['today']} {hhmm}", f"the run started after the break(s) in the {', '.join(gone)} "
                                                        f"candle(s), which it cannot trade now; it takes the next one")

    def _hh_ll_move(self, state: Dict[str, Any], inp: StrategyInput, at: str, low: float, high: float, close: float,
                    how: str, levels: Dict[str, Any]) -> List[StrategySignal]:
        """One price (live, a tick) or one closed candle (a replay) against the levels."""
        position = state["position"]
        held = position["direction"] if position else None
        window = at < self.entry_until
        if position is not None and self.late_exit == "trail":
            out = self._hh_ll_trail(state, inp, position, low, high, how, window)
            if out:
                return out
        up, down = high > levels["up"], low < levels["down"]
        if not (up or down):
            return []
        if not window:
            # From entry_until: a break against the position sells it, and nothing is bought.
            if self.late_exit == "break" and ((held == "BUY" and down) or (held == "SELL" and up)):
                buy = held == "BUY"
                return self._close(state, inp, (
                    f"Spark: {how} broke {'below ' + levels['down_words'] if buy else 'above ' + levels['up_words']}, "
                    f"a {'lower low' if buy else 'higher high'} after {self.entry_until}: selling the {OPTION[held]}; "
                    f"no new entry from {self.entry_until}"))
            return []
        # A replayed candle through both levels counts for the side its close is nearer to.
        side = (("BUY" if close - levels["up"] > levels["down"] - close else "SELL") if up and down
                else "BUY" if up else "SELL")
        if side == held or state.get("halted") or not state["day"]["trade"]:
            return []
        buy = side == "BUY"
        contract = (inp.contracts or {}).get("buy_ce" if buy else "buy_pe")
        if (contract is None or not contract.symbol or contract.option_type.upper() != ("CE" if buy else "PE")
                or str(contract.expiry_date)[:10] < state["today"]):
            self._skip(state, "no_contract")
            return []
        level = levels["up"] if buy else levels["down"]
        words = (f"{how} broke {'above ' + levels['up_words'] if buy else 'below ' + levels['down_words']}, "
                 f"a {'higher high' if buy else 'lower low'}")
        out: List[StrategySignal] = []
        if position is not None:
            out += self._close(state, inp, f"Spark: {words}: selling the {OPTION[held]} to buy the {OPTION[side]}")
            state["flips"] = state.get("flips", 0) + 1
        state["traded"] = True
        state["trades"] = state.get("trades", 0) + 1
        state["opened"] += 1
        group_id = f"SPK_{str(inp.timestamp_utc).replace(':', '').replace('-', '')[:15]}_{state['opened']:03d}"
        # late_exit trail: one range width behind the entry level until NIFTY does better (unknown before 09:30).
        width = (state["range"] or {}).get("width", 0)
        state["position"] = {"group_id": group_id, "direction": side, "symbol": contract.symbol, "level": level,
                             "best": level, "stop": (level - width if buy else level + width) if width > 0 else None}
        day = state["day"]
        context = {"entry_mode": "hh_ll", "break_of": self.break_of, "break_level": round(level, 2),
                   "level_high": round(levels["up"], 2), "level_low": round(levels["down"], 2),
                   "trade_of_day": state["trades"], "reversed_from": OPTION.get(held), "entry_until": self.entry_until,
                   "late_exit": self.late_exit, "max_prev_range": self.max_prev_range,
                   "adr10": round(day["adr10"], 2) if day.get("adr10") else None,
                   "prev_range": round(day["prev_range"], 2) if day.get("prev_range") is not None else None,
                   "prev_range_adr": round(day["ratio"], 3) if day.get("ratio") is not None else None}
        tail = f"trade {state['trades']} today" + (f", reversed from the {OPTION[held]}" if held else "")
        out.append(StrategySignal(
            strategy_name=self.name,
            signal_type="OPEN_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=f"Spark: {words}: buying the {OPTION[side]} ({tail})",
            legs=[{"symbol": contract.symbol, "side": "BUY", "quantity": self.lots}],
            metadata={"group_id": group_id, "direction": side, "spark": context},
        ))
        return out

    def _hh_ll_trail(self, state: Dict[str, Any], inp: StrategyInput, position: Dict[str, Any], low: float,
                     high: float, how: str, window: bool) -> List[StrategySignal]:
        """late_exit trail: from entry_until, one 09:20-09:30 range width behind NIFTY's best price since the entry."""
        buy = position["direction"] == "BUY"
        stop = position.get("stop")
        if not window and stop is not None and ((buy and low < stop) or (not buy and high > stop)):
            return self._close(state, inp, f"Spark: {how} crossed the trailing stop {_pts(stop)}, one range width "
                                           f"behind NIFTY's best price {_pts(position['best'])} since the entry")
        position["best"] = max(position["best"], high) if buy else min(position["best"], low)
        rng = state["range"]
        if rng and rng.get("width", 0) > 0:
            trail = position["best"] - rng["width"] if buy else position["best"] + rng["width"]
            position["stop"] = trail if stop is None else max(stop, trail) if buy else min(stop, trail)
        return []
