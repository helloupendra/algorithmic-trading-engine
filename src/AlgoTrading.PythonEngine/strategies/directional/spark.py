"""
strategies/directional/spark.py

Spark: the 09:20 range break on NIFTY, after a narrow day, entered a little beyond the range, with a trailing stop.

  - The range is the 09:20 and 09:25 five-minute candles together: the higher high and the lower low.
  - The day filter: it trades only when yesterday's range (high - low) is at most `max_prev_range` (0.8) x ADR10,
    the mean high - low of the 10 sessions before today. A day after a wide one is skipped.
  - From 09:30, the first time NIFTY trades `entry_offset_adr` (0.15) x ADR10 above the range it buys the call, as far
    below it the put. Live it reads every tick of the spot, a replay reads each closed candle's high and low.
  - The strike is ATM (`itm_steps` strikes in the money when set), the nearest expiry.
  - One trade a day (`max_trades`). With more, the next trade may start as soon as the last one is closed: the other
    side when NIFTY is beyond its level, the same side only after NIFTY has come back inside it. A backtest's own
    "Trades a day, at most" (`limits.max_trades_per_day`), when set, is that number.
  - The stop is on NIFTY. It starts at the range's other side (the low for a call, the high for a put). With
    `stop: trail` (the default) it then follows NIFTY's best price since the entry level, one range width behind, and
    never goes back; with `stop: range` it stays at the other side.
  - No target. What is still open is sold at `square_off_ist` (15:15).
  - ADR10 and yesterday's range come from the index candles of the warm-up (twelve sessions of 5-minute candles,
    the same history TrendRider reads). Without ten complete sessions before today, or with a short yesterday, it
    says so in the run's log and does not trade that day.

The first version of 29 Nov 2026 (no day filter, a plain wick through the range, the stop at the other side) is
max_prev_range=0, entry_offset_adr=0, stop=range. It failed its check on 2020-25. The defaults are the rule the Spark
research of 30 Nov kept: chosen on NIFTY 2020-23, then checked on NIFTY 2024-26, BANKNIFTY and SENSEX, all in simple
P&L before costs. It runs on paper.
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from functools import lru_cache
from typing import Any, Dict, List, Optional, Tuple

from strategies.base_strategy import (MISSED_ENTRY, BarFrame, BaseStrategy, ContractRequirement, DataRequirement,
                                      StrategyInput, StrategySignal)

IST = timezone(timedelta(hours=5, minutes=30))
BAR_MINUTES = 5
RANGE_BARS = ("09:20", "09:25")
FIRST_BAR = "09:15"
FIRST_ENTRY = "09:30"
SESSION_LAST = "15:25"
STOPS = ("range", "trail")
DAY_FILTERS = ("off", "0920", "0925", "either")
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


class SparkStrategy(BaseStrategy):
    """Buys the side NIFTY breaks out of the 09:20-09:30 range after a narrow day; the stop trails one range width."""

    name = "Spark"
    requires_position_sync = True
    description = (
        "The 09:20 range break on 5-minute NIFTY candles. The 09:20 and 09:25 candles together make the morning "
        "range. It trades only after a narrow day: yesterday's range at most 0.8 x ADR10 (the mean range of the 10 "
        "sessions before). From 09:30, the first time NIFTY trades 0.15 x ADR10 above the range it buys the ATM "
        "call, as far below it the ATM put; one trade a day (max_trades). The stop is on NIFTY: it starts at the "
        "range's other side and trails NIFTY's best price one range width behind. There is no target, and what is "
        "open is sold at 15:15. The first version (no filter, a plain wick, the stop at the other side) is "
        "max_prev_range=0, entry_offset_adr=0, stop=range. Research in simple P&L before costs; it runs on paper."
    )
    category = "Directional"
    legs_summary = ("Buy CE ATM when NIFTY trades 0.15 x ADR10 above the 09:20-09:30 range, or Buy PE ATM as far "
                    "below it (itm_steps); one trade a day (max_trades), only after a narrow day")
    default_lots = 1
    default_params: Dict[str, Any] = {
        # Strikes in the money for the option bought; 0 is ATM.
        "itm_steps": 0,
        # The day filter: trade only when yesterday's range (high - low) is at most this many times ADR10, the mean
        # range of the 10 sessions before today. 0 turns it off.
        "max_prev_range": 0.8,
        # How far beyond the range the break must reach, in ADR10: the call at range high + this x ADR10, the put at
        # range low - this x ADR10. 0 is the plain wick through the range.
        "entry_offset_adr": 0.15,
        # "trail": the stop starts at the range's other side and follows NIFTY's best price since the entry level,
        # one range width behind, never back. "range": it stays at the range's other side.
        "stop": "trail",
        # Trade only some days: "0920" when the 09:20 candle closed outside the 09:15 candle, "0925" when the 09:25
        # candle closed outside the 09:20 candle, "either" for both. Off: neither held up on 2020-25.
        "day_filter": "off",
        # No new entry after this time.
        "last_entry": "15:10",
        # What is still open is sold at this time.
        "square_off_ist": "15:15",
        # Trades a day. A backtest's limits.max_trades_per_day, when set, is used in its place.
        "max_trades": 1,
    }
    # Twelve sessions of 5-minute candles: ADR10 needs ten complete ones before today, and a late start still sees
    # the morning.
    warmup_bars = SESSION_CANDLES * 12

    def __init__(self, params: Dict[str, Any] = None):
        params = dict(params or {})
        p = {**self.default_params, **{k: v for k, v in params.items() if k in self.default_params}}
        self.params = {**params, **p}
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
        # The first version reads today's candles only; the filter and the offset need the sessions before.
        self.needs_history = self.max_prev_range > 0 or self.entry_offset > 0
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
        limits = params.get("limits")
        day_limit = limits.get("max_trades_per_day") if isinstance(limits, dict) else None
        try:
            self.max_trades = int(day_limit or p["max_trades"])
        except (TypeError, ValueError) as ex:
            raise ValueError(f"max_trades must be a whole number: {ex}") from ex
        if self.max_trades < 1:
            raise ValueError("max_trades must be at least 1")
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
            "traded": False,        # True: no more entries today
            "trades": 0,            # entries made today, at most max_trades
            "beyond": None,         # the side last traded, while NIFTY has not come back inside its level
            "position": None,       # {"group_id", "direction", "symbol", "stop", "best", "seen", "stop_at"}
            "seen": None,           # the last closed candle (HH:MM) read for an entry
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
            return {"trade": True, "adr10": None, "note": "no day filter and no entry offset: the plain range break"}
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
                state.update(today=today, range=None, traded=False, trades=0, beyond=None, seen=None)
            state["day"] = self._day_rule(state, today)
            if not state["day"]["trade"]:
                self._skip(state, state["day"]["skip"])
            if inp.mode != "OfflineReplay":
                print(f"[{self.name}] {inp.underlying or 'NIFTY'} {today}: {state['day']['note']}", flush=True)
        self._sync(state, inp)
        bars = self._today(inp, now)
        if state["range"] is None or "up" not in state["range"]:
            state["range"] = self._range(bars, state["day"])
        hhmm = now.strftime("%H:%M")
        spot = float(inp.spot_price) if inp.spot_price and inp.mode != "OfflineReplay" else None
        if state["position"] is not None:
            return self._manage(state, inp, bars, hhmm, spot)
        return self._enter(state, inp, bars, hhmm, spot)

    def _sync(self, state: Dict[str, Any], inp: StrategyInput) -> None:
        """A position the run closed (its stop-loss, the platform's square-off) frees the strategy."""
        position = state["position"]
        if position is None:
            return
        open_groups = (inp.metadata or {}).get("open_groups")
        if open_groups is not None and position["group_id"] not in open_groups:
            self._free(state, inp)

    def _free(self, state: Dict[str, Any], inp: StrategyInput) -> None:
        """The trade is over. A later one needs a new break: not this candle's, nor a level NIFTY is still beyond."""
        side, rng = state["position"]["direction"], state["range"]
        state["position"] = None
        now = _ist(inp.timestamp_utc)
        if rng is None or now is None:
            return
        state["seen"] = _candle_of(now.strftime("%H:%M"))
        state["beyond"] = side if self._is_beyond(rng, side, inp.spot_price) else None

    @staticmethod
    def _is_beyond(rng: Dict[str, Any], side: str, price: Optional[float]) -> bool:
        return not price or (price > rng["up"] if side == "BUY" else price < rng["down"])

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
                return [StrategySignal(
                    strategy_name=self.name,
                    signal_type=MISSED_ENTRY,
                    timestamp_utc=inp.timestamp_utc,
                    reason=(f"{inp.underlying or 'NIFTY'} crossed the range ({_pts(down)} to {_pts(up)}) in the {gone[0]} "
                            f"candle, before this run was started. No trade is taken on an old break; the run waits for "
                            f"the next trading day."),
                    metadata={"signal_time": gone[0], "level_up": up, "level_down": down},
                )]
        side, how, mark = None, None, _candle_of(hhmm) + "+"
        beyond = state.get("beyond")
        if spot is not None:
            side = "BUY" if spot > up else "SELL" if spot < down else None
            side = None if side == beyond else side
            how = f"NIFTY {_pts(spot)}"
        if side is None:
            # Closed candles from 09:30 not read yet: a replay's only view, and live a wick between two ticks.
            for t, b in bars:
                if t < FIRST_ENTRY or (state["seen"] is not None and t <= state["seen"]):
                    continue
                state["seen"] = t
                over, under = b.high > up and beyond != "BUY", b.low < down and beyond != "SELL"
                if over or under:
                    side = ("BUY" if b.close - up > down - b.close else "SELL") if (over and under) else (
                        "BUY" if over else "SELL")
                    how = f"the {t} candle's {'high ' + _pts(b.high) if side == 'BUY' else 'low ' + _pts(b.low)}"
                    mark = t + "+"
                    break
        if side is None:
            if beyond and not self._is_beyond(rng, beyond, inp.spot_price):
                # Back inside: this side counts again, from the next price on.
                state["beyond"], state["seen"] = None, _candle_of(hhmm)
            return []
        return self._open(state, inp, side, how, mark)

    def _open(self, state: Dict[str, Any], inp: StrategyInput, side: str, how: str, mark: str) -> List[StrategySignal]:
        rng = state["range"]
        up, down = rng["up"], rng["down"]
        buy = side == "BUY"
        contract = (inp.contracts or {}).get("buy_ce" if buy else "buy_pe")
        if (contract is None or not contract.symbol or contract.option_type.upper() != ("CE" if buy else "PE")
                or str(contract.expiry_date)[:10] < state["today"]):
            self._skip(state, "no_contract")
            return []
        state["trades"] = state.get("trades", 0) + 1
        state["traded"] = state["trades"] >= self.max_trades
        state["beyond"] = None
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
        broken = (f"{_pts(level)}, {rng['offset']:.2f} points {'above' if buy else 'below'} {the_range}"
                  if rng["offset"] else the_range)
        return [StrategySignal(
            strategy_name=self.name,
            signal_type="OPEN_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=(f"{self.name}: {how} broke {'above' if buy else 'below'} {broken}; "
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
            return self._close(state, inp, f"{self.name}: {self.square_off} square-off")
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
                out = self._close(state, inp, f"{self.name}: {what} crossed the stop {_pts(stop)} (the {kind})")
                if inp.mode == "OfflineReplay" and not state["traded"] and hhmm <= self.last_entry:
                    # The candle that crossed the stop may have broken the other side too, and after it. Live, the
                    # next tick sees that; a replay has only this candle.
                    if buy and lo < rng["down"]:
                        out += self._open(state, inp, "SELL", f"{what}'s low {_pts(lo)}", forming + "+")
                    elif not buy and hi > rng["up"]:
                        out += self._open(state, inp, "BUY", f"{what}'s high {_pts(hi)}", forming + "+")
                return out
            position["best"] = max(position["best"], hi) if buy else min(position["best"], lo)
            if self.stop_kind == "trail" and width > 0:
                trail = position["best"] - width if buy else position["best"] + width
                position["stop"] = max(position["stop"], trail) if buy else min(position["stop"], trail)
        return []

    def _close(self, state: Dict[str, Any], inp: StrategyInput, reason: str) -> List[StrategySignal]:
        position = state["position"]
        self._free(state, inp)
        return [StrategySignal(
            strategy_name=self.name,
            signal_type="CLOSE_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=reason,
            legs=[{"symbol": position["symbol"], "side": "SELL", "quantity": self.lots}],
            metadata={"group_id": position["group_id"]},
        )]
