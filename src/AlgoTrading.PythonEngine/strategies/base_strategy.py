"""
strategies/base_strategy.py

Data contracts shared by every strategy (inputs, signals, contracts, bars) and
the BaseStrategy class they all derive from.

Besides the evaluation hooks (`initialize_state`, `on_bar`) a strategy carries
catalog metadata as plain class attributes: description, category, supported
underlyings, legs summary, default lots and default parameters. The metadata is
read offline by `tools/list_strategies.py` and surfaced by the API as the
strategy library, so keep it accurate and in plain English.

Leg quantities are LOTS everywhere: the platform multiplies by the instrument's
lot size when it fills a paper order.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Dict, List, Optional


# Underlyings a strategy is assumed to handle unless it says otherwise. These
# are the index option families with weekly/monthly contracts in the FYERS
# master; stock options are opt-in per strategy.
DEFAULT_SUPPORTED_UNDERLYINGS: List[str] = ["NIFTY", "BANKNIFTY", "FINNIFTY", "MIDCPNIFTY", "SENSEX"]


@dataclass
class DataRequirement:
    """
    Defines a data dependency for a strategy.

    symbol_type can be 'index', ANY key the strategy declares in
    `get_contract_requirements` ('atm_ce', 'otm_pe', 'wing_ce', ...), or an
    exact broker symbol string. The runner and the backtest resolve the key
    against the same contracts map they hand to `on_bar`, so a strategy can ask
    for bars of a leg it does not trade at the money.
    resolution can be '1m', '5m', '15m', '1D', etc.
    """
    symbol_type: str
    resolution: str


@dataclass
class ContractRequirement:
    """
    One option contract the strategy wants on every evaluation, expressed
    relative to the ATM strike so it survives a moving underlying.

    The runner (live) and the replay (backtest) resolve every requirement into
    `StrategyInput.contracts[key]` before calling `on_bar`, using the
    underlying's real strike grid (see
    `strategies/contract_selector.strike_for_requirement`).
    """
    key: str                        # what the strategy reads: "atm_ce", "otm_ce", "wing_pe", ...
    option_type: str                # "CE" | "PE"
    moneyness: str = "atm"          # "atm" | "otm" | "itm"
    steps: float = 0.0              # strikes away from ATM on the underlying's grid
    points: Optional[float] = None  # absolute points away from ATM; wins over `steps` when set
    param: Optional[str] = None     # run-parameter name that overrides steps (or points when it ends with "_points")
    optional: bool = False          # when True a missing contract is not an error (the strategy handles absence)

@dataclass
class OptionContract:
    """
    Represents a tradable option contract retrieved from the platform.
    Used by the strategy to identify the exact symbol, strike, and type (CE/PE) to trade.
    """
    symbol: str
    underlying: str
    expiry_date: str
    strike_price: float
    option_type: str
    instrument_type: str = ""
    description: str = ""


@dataclass
class BarFrame:
    """
    Represents a single candlestick (OHLCV) for a given instrument and resolution.
    Used by strategies that rely on historical or recent price action instead of just tick data.
    """
    symbol: str
    resolution: str
    timestamp_utc: str
    open: float
    high: float
    low: float
    close: float
    volume: float = 0.0


@dataclass
class StrategyInput:
    """
    The main data payload delivered to a strategy on every evaluation cycle (e.g., on every new bar or tick).
    Contains the current market context, including the underlying price, selected contracts, and historical bars.
    """
    mode: str  # E.g., 'LivePaper', 'OfflineReplay'
    timestamp_utc: str

    underlying: str  # E.g., 'BANKNIFTY'
    spot_price: float

    # Optional — the strategy can compute the ATM strike itself, or the platform can provide it.
    # Not necessarily whole: stock grids are genuinely fractional (a 2.5 grid
    # gives 102.5), and int() there would name a contract that does not exist.
    atm_strike: Optional[float] = None

    # The underlying's real strike interval, from the option chain (100 for
    # BANKNIFTY, 50 for NIFTY, 2.5 for some stocks). Supplied so a strategy never
    # has to assume one: every hardcoded 100 in this codebase was BANKNIFTY's,
    # and silently wrong on everything else.
    strike_step: Optional[float] = None

    # Contract multiplier for the underlying, from the instrument master. Leg
    # quantities are LOTS; this is what the platform multiplies them by.
    lot_size: Optional[int] = None

    # Contextual contracts (e.g., the current ATM CE and PE) provided by the runner.
    contracts: Dict[str, OptionContract] = field(default_factory=dict)

    # Hierarchical bars: e.g. bars["1m"]["index"] or bars["5m"]["atm_ce"]
    bars: Dict[str, Dict[str, List[BarFrame]]] = field(default_factory=dict)

    # Any extra context the runner wants to pass to the strategy.
    metadata: Dict[str, Any] = field(default_factory=dict)

    # The replayed session ("yyyy-mm-dd") when this is a recap run: a live paper
    # run (mode "LivePaper") trading a replay of a past day, whose clock is
    # `timestamp_utc`, not the wall clock. None for a live run and for a
    # backtest, which behave exactly as they did before the field existed. A
    # strategy that reads anything dated itself (an expiry, the option chain)
    # reads it as of this day and of `timestamp_utc`.
    recap_date: Optional[str] = None


#: A signal that came before the run was started: no order, only a line in the run's log and an alert. Entering on
#: it late would buy a move that has already happened (owner's rule, 31 Dec 2026).
MISSED_ENTRY = "MISSED_ENTRY"


@dataclass
class StrategySignal:
    """
    Represents an actionable signal generated by the strategy (e.g., an entry, exit, or adjustment).
    These signals are consumed by the runner or platform to place actual paper/live orders.
    """
    strategy_name: str
    signal_type: str  # E.g., 'ENTRY', 'EXIT', 'ATM_SHIFT'; MISSED_ENTRY places nothing (see below)
    timestamp_utc: str
    reason: str  # Human-readable explanation of why the signal fired.

    symbol: Optional[str] = None
    price: Optional[float] = None
    
    # For multi-leg strategies (like Straddles), defines the individual option legs to trade.
    legs: List[Dict[str, Any]] = field(default_factory=list)
    metadata: Dict[str, Any] = field(default_factory=dict)


class BaseStrategy:
    """
    The abstract base class for all trading strategies.
    Enforces a pure, stateless design where the strategy logic is evaluated based on an explicit state dictionary.
    """
    name = "BaseStrategy"

    # --- Catalog metadata (all optional; override per strategy) ---------------
    # Plain-English summary: what the strategy does, when it profits, what it
    # needs. Falls back to the class docstring when left empty.
    description: str = ""
    # Neutral / Bullish / Bearish / Directional / Adjustment / Example / ...
    category: str = "Other"
    # Underlyings the strategy is designed for (see DEFAULT_SUPPORTED_UNDERLYINGS).
    supported_underlyings: List[str] = list(DEFAULT_SUPPORTED_UNDERLYINGS)
    # The kind of instrument the legs trade: "options" (contracts of an underlying)
    # or "equity" (the instrument itself, in shares).
    instrument_kind: str = "options"
    # One-line description of the legs, e.g. "Sell ATM CE + Sell ATM PE".
    legs_summary: str = ""
    # Lots per leg when the run does not specify any.
    default_lots: int = 1
    # Tunable parameters and their defaults, merged with the run's parametersJson.
    default_params: Dict[str, Any] = {}
    # Set to False to keep a runnable-but-internal class out of the catalog.
    listed: bool = True

    @staticmethod
    def lots_from(params: Optional[Dict[str, Any]], default: int = 1) -> int:
        """
        Resolve the lots per leg from run parameters.

        Accepts `lots` (the current key) or the legacy `quantity`, falls back to
        `default`, and never returns less than 1.
        """
        source = params or {}
        raw = source.get("lots")
        if raw is None:
            raw = source.get("quantity")
        if raw is None:
            raw = default
        try:
            lots = int(float(raw))
        except (TypeError, ValueError):
            try:
                lots = int(default)
            except (TypeError, ValueError):
                lots = 1
        return max(1, lots)

    def initialize_state(self) -> Dict[str, Any]:
        """
        Returns a fresh, empty state object.
        The runner calls this once when the strategy starts. The state is then passed back into `on_bar` on every cycle.
        """
        return {}

    @staticmethod
    def new_session_frees_closed_group(state: Dict[str, Any], inp: "StrategyInput") -> None:
        """
        For a strategy that enters once a session and keeps `is_invested` and
        `group_id` in its state: on the first bar of a new session, forget a group
        that is no longer open, so the strategy can enter again.

        The runner calls `initialize_state` once a run. A live run is one session,
        but a backtest runs many: without this, the end-of-day square-off closed
        the group on day one and `is_invested` kept the strategy out of every day
        after it. The backtest says which groups are open (`open_groups`); live
        says nothing, and the group is kept. A group carried overnight (daily
        candles) is still open, so it is kept too.
        """
        day = str(inp.timestamp_utc)[:10]
        if state.get("session") == day:
            return
        open_groups = (inp.metadata or {}).get("open_groups")
        if state.get("is_invested") and open_groups is not None and state.get("group_id") not in open_groups:
            state["is_invested"], state["group_id"] = False, None
        state["session"] = day

    def state_to_json(self, state: Dict[str, Any]) -> Dict[str, Any]:
        """
        The state in plain JSON values, for the live runner's saved copy.

        The default is the state itself: numbers, strings, lists and dicts need
        nothing. A strategy that keeps an object in its state overrides this and
        `state_from_json`. Saved as it was, the object is written as its text
        and the run's saved state cannot be recovered (SmcStructureBreak's
        structure reader, until 28 Sep).
        """
        return state

    def state_from_json(self, data: Any) -> Optional[Dict[str, Any]]:
        """
        The state back from its saved copy, or None when the copy cannot be
        trusted — the runner then starts fresh and warms up instead.
        """
        return data if isinstance(data, dict) else None

    #: How many bars of the run's resolution the strategy needs before its
    #: first real evaluation; the backtest sizes its warm-up window from it.
    #: None keeps the default window (15 calendar days).
    warmup_bars: Optional[int] = None

    @classmethod
    def get_data_requirements(cls) -> List[DataRequirement]:
        """
        Strategies override this to declare the timeframes and symbols they need.
        By default, returns an empty list (meaning it only needs raw ticks).
        """
        return []

    @classmethod
    def get_contract_requirements(cls, params: Optional[Dict[str, Any]] = None) -> List[ContractRequirement]:
        """
        The option contracts the strategy wants in `StrategyInput.contracts`.

        The default is today's behaviour for every strategy that does not
        override it: the ATM call and the ATM put. Strategies that trade OTM or
        ITM legs override this and read the keys they declared.

        `params` are the run's parameters, so a requirement's distance can be
        derived from them (the resolvers also apply `ContractRequirement.param`
        automatically); a catalog listing calls it with `{}`.
        """
        return [
            ContractRequirement(key="atm_ce", option_type="CE"),
            ContractRequirement(key="atm_pe", option_type="PE"),
        ]

    def on_bar(self, state: Dict[str, Any], inp: StrategyInput) -> List[StrategySignal]:
        """
        The core evaluation logic of the strategy.
        Called by the runner every time a new data point (bar/tick) arrives.
        
        :param state: A dictionary holding the strategy's persistent memory across cycles (e.g., current positions).
        :param inp: The current market data and context (prices, bars, contracts).
        :return: A list of actionable StrategySignals.
        """
        raise NotImplementedError("Strategy must implement on_bar().")
