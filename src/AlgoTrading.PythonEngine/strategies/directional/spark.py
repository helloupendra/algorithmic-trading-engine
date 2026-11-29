"""
strategies/directional/spark.py

Spark: the 09:20 range break, written from the owner's own reading of the NIFTY chart (29 Nov 2026).

  - The range is the 09:20 and 09:25 five-minute candles together: the higher high and the lower low.
  - From 09:30, the first time NIFTY trades above the range it buys the call, below it the put. A wick is enough:
    live it reads every tick of the spot, a replay reads each closed candle's high and low.
  - The strike is ATM (`itm_steps` strikes in the money when set), the nearest expiry. One trade a day.
  - The stop is on NIFTY: the range's other side (the low for a call, the high for a put). With `stop: trail` it
    follows NIFTY's best price since entry one range width behind, and never goes back.
  - No target. What is still open is sold at `square_off_ist` (15:15).

Tested in the research lab on 1-minute data, 2 lots, simple P&L: +Rs 73,742 over 28 Nov 2025 - 27 Nov 2026, but
-Rs 56,160 over 17 Aug 2020 - 27 Nov 2025 (2021, 2022 and 2024 up; 2020, 2023 and 2025 down). It is on the desk on
paper to be watched, not because it has proven an edge.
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
SESSION_LAST = "15:25"
STOPS = ("range", "trail")
DAY_FILTERS = ("off", "0920", "0925", "either")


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


class SparkStrategy(BaseStrategy):
    """Buys the side NIFTY breaks out of the 09:20-09:30 range; the stop is the range's other side."""

    name = "Spark"
    requires_position_sync = True
    description = (
        "The 09:20 range break on 5-minute NIFTY candles. The 09:20 and 09:25 candles together make the morning "
        "range. From 09:30, the first time NIFTY trades above it (a wick is enough) it buys the ATM call, below it "
        "the ATM put; one trade a day. The stop is on NIFTY at the range's other side (or, with stop=trail, one "
        "range width behind NIFTY's best price since entry), there is no target, and what is open is sold at "
        "15:15. Lab, 2 lots, simple P&L: +Rs 73,742 over Nov 2025 - Nov 2026 but -Rs 56,160 over Aug 2020 - Nov "
        "2025, so it runs on paper to be watched, not as a proven edge."
    )
    category = "Directional"
    legs_summary = ("Buy CE ATM when NIFTY trades above the 09:20-09:30 range, or Buy PE ATM below it "
                    "(itm_steps); one trade a day")
    default_lots = 1
    default_params: Dict[str, Any] = {
        # Strikes in the money for the option bought; 0 is ATM.
        "itm_steps": 0,
        # "range": the stop is the range's other side. "trail": it starts there and follows NIFTY's best price since
        # entry, one range width behind.
        "stop": "range",
        # Trade only some days: "0920" when the 09:20 candle closed outside the 09:15 candle, "0925" when the 09:25
        # candle closed outside the 09:20 candle, "either" for both. Off by default: on 2020-25 the "0925" filter lost
        # Rs 1.84 lakh and "0920" was flat.
        "day_filter": "off",
        # No new entry after this time.
        "last_entry": "15:10",
        # What is still open is sold at this time.
        "square_off_ist": "15:15",
    }
    # Today's candles are all it reads; two sessions cover a late start.
    warmup_bars = 75 * 2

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
            "range": None,          # {"high", "low", "width", "filter_ok", "filter_note"} once 09:30 has come
            "traded": False,        # one trade a day
            "position": None,       # {"group_id", "direction", "symbol", "stop", "best", "seen"}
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
        for frame in (inp.bars.get("5m") or {}).get("index") or []:
            at = _ist(getattr(frame, "timestamp_utc", None))
            if at is None or at.date() != today:
                continue
            hhmm = at.strftime("%H:%M")
            if not FIRST_BAR <= hhmm <= SESSION_LAST:
                continue
            if live and at + timedelta(minutes=BAR_MINUTES) > now:
                continue
            out.append((hhmm, frame))
        out.sort(key=lambda x: x[0])
        return out

    def _range(self, bars: List[Tuple[str, BarFrame]]) -> Optional[Dict[str, Any]]:
        by_time = dict(bars)
        if not all(t in by_time for t in RANGE_BARS):
            return None
        c20, c25 = by_time["09:20"], by_time["09:25"]
        high, low = max(c20.high, c25.high), min(c20.low, c25.low)
        c15 = by_time.get(FIRST_BAR)
        out_0920 = c15 is not None and (c20.close > c15.high or c20.close < c15.low)
        out_0925 = c25.close > c20.high or c25.close < c20.low
        ok = {"off": True, "0920": out_0920, "0925": out_0925, "either": out_0920 or out_0925}[self.day_filter]
        return {"high": float(high), "low": float(low), "width": float(high - low), "filter_ok": bool(ok),
                "c0920_out": bool(out_0920), "c0925_out": bool(out_0925)}

    def _skip(self, state: Dict[str, Any], why: str) -> None:
        state["skipped"][why] = state["skipped"].get(why, 0) + 1

    # ------------------------------------------------------------------- run --
    def on_bar(self, state: Dict[str, Any], inp: StrategyInput) -> List[StrategySignal]:
        meta = inp.metadata or {}
        if meta.get("source") == "warmup":
            return []
        now = _ist(inp.timestamp_utc)
        if now is None:
            return []
        today = now.date().isoformat()
        if state["today"] != today:
            state.update(today=today, range=None, traded=False, seen=None)
        self._sync(state, inp)
        bars = self._today(inp, now)
        if state["range"] is None:
            state["range"] = self._range(bars)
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
            state["position"] = None

    def _enter(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]], hhmm: str,
               spot: Optional[float]) -> List[StrategySignal]:
        rng = state["range"]
        if state["traded"] or rng is None or hhmm < FIRST_ENTRY:
            return []
        if hhmm > self.last_entry:
            return []
        if not rng["filter_ok"]:
            if not rng.get("filter_counted"):
                rng["filter_counted"] = True
                self._skip(state, f"day_filter_{self.day_filter}")
            return []
        high, low = rng["high"], rng["low"]
        live = inp.mode != "OfflineReplay"
        if live and state["seen"] is None:
            # The first look of a live run: a break in candles that closed before it started was the day's first
            # break, and it has gone. Trading a later one would not be the rule.
            gone = [t for t, b in bars if t >= FIRST_ENTRY and (b.high > high or b.low < low)]
            state["seen"] = bars[-1][0] if bars else FIRST_ENTRY
            if gone:
                state["traded"] = True
                self._skip(state, "started_after_the_break")
                return []
        side, how, mark = None, None, hhmm
        if spot is not None:
            side = "BUY" if spot > high else "SELL" if spot < low else None
            how = f"NIFTY {spot:g}"
        if side is None:
            # Closed candles from 09:30 not read yet: a replay's only view, and live a wick between two ticks.
            for t, b in bars:
                if t < FIRST_ENTRY or (state["seen"] is not None and t <= state["seen"]):
                    continue
                state["seen"] = t
                up, down = b.high > high, b.low < low
                if up or down:
                    side = ("BUY" if b.close - high > low - b.close else "SELL") if (up and down) else (
                        "BUY" if up else "SELL")
                    how = f"the {t} candle's {'high ' + format(b.high, 'g') if side == 'BUY' else 'low ' + format(b.low, 'g')}"
                    mark = t + "+"          # its own candle is read; the stop starts with the next one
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
        stop = low if buy else high
        state["position"] = {"group_id": group_id, "direction": side, "symbol": contract.symbol, "stop": stop,
                             "best": high if buy else low, "seen": mark}
        name = inp.underlying or "NIFTY"
        context = {"range_high": high, "range_low": low, "range_width": round(rng["width"], 2), "stop": stop,
                   "stop_kind": self.stop_kind, "day_filter": self.day_filter,
                   "c0920_out": rng["c0920_out"], "c0925_out": rng["c0925_out"]}
        return [StrategySignal(
            strategy_name=self.name,
            signal_type="OPEN_GROUP",
            timestamp_utc=inp.timestamp_utc,
            reason=(f"Spark: {how} broke {'above' if buy else 'below'} the 09:20-09:30 range ({high:g}/{low:g}); "
                    f"buying the {'call' if buy else 'put'}, stop at {name} {stop:g}"),
            legs=[{"symbol": contract.symbol, "side": "BUY", "quantity": self.lots}],
            metadata={"group_id": group_id, "direction": side, "spark": context},
        )]

    def _manage(self, state: Dict[str, Any], inp: StrategyInput, bars: List[Tuple[str, BarFrame]], hhmm: str,
                spot: Optional[float]) -> List[StrategySignal]:
        position = state["position"]
        buy = position["direction"] == "BUY"
        width = state["range"]["width"] if state["range"] else 0.0
        if hhmm >= self.square_off:
            return self._close(state, inp, f"Spark: {self.square_off} square-off")
        # Every price seen since the last call, in order: closed candles first, then this tick.
        seen: List[Tuple[float, float, str]] = []
        for t, b in bars:
            # "seen" is the entry time (a tick: its candle was read tick by tick) or a candle already read ("HH:MM+").
            if t < position["seen"].rstrip("+") or t + "+" <= position["seen"]:
                continue
            seen.append((b.low, b.high, f"the {t} candle"))
            position["seen"] = t + "+"
        if spot is not None:
            seen.append((spot, spot, f"NIFTY {spot:g}"))
        for lo, hi, what in seen:
            stop = position["stop"]
            if (buy and lo < stop) or (not buy and hi > stop):
                kind = "trailing stop" if self.stop_kind == "trail" and stop != (
                    state["range"]["low"] if buy else state["range"]["high"]) else "range's other side"
                return self._close(state, inp, f"Spark: {what} crossed the stop {stop:g} (the {kind})")
            position["best"] = max(position["best"], hi) if buy else min(position["best"], lo)
            if self.stop_kind == "trail" and width > 0:
                trail = position["best"] - width if buy else position["best"] + width
                position["stop"] = max(stop, trail) if buy else min(stop, trail)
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
