"""
strategies/directional/spark_itm.py

SparkITM ("Spark ITM" on the console): Spark with an in-the-money option, never ATM.

The rules and the code are Spark's (strategies/directional/spark.py): the same narrow days, the same range, the same
entry, the same trailing stop. Only the contract differs:

    itm_steps         1       one strike in the money (Spark buys ATM); 1 to 5, and 0 (ATM) is refused

It is a class of its own, and not Spark with another setting, because one account runs a strategy once per underlying:
as "Spark" the second run would be refused, and the two could not be compared day by day.

Research, NIFTY, 1 lot (65), minute replay, after charges, 17 Aug 2020 - 28 Dec 2026, the same 516 trades:

    ATM (Spark)       +1,33,813, deepest fall -19,580
    1 ITM (default)   +1,65,742, deepest fall -21,815
    2 ITM             +1,93,608, deepest fall -21,637
"""

from __future__ import annotations

from typing import Any, Dict

from strategies.directional.spark import SparkStrategy


class SparkITMStrategy(SparkStrategy):
    """Spark, buying the option one strike (itm_steps) in the money; it refuses to run ATM."""

    name = "SparkITM"
    description = (
        "Spark with an in-the-money option. The day filter, the 09:20 range, the entry 0.15 x ADR10 beyond it, the "
        "trailing stop and the 15:15 square-off are Spark's; the option is one strike in the money instead of ATM "
        "(itm_steps, 1 to 5). It never buys ATM. One trade a day, or as many as max_trades says. A paper/testing "
        "version beside Spark; Spark is unchanged."
    )
    legs_summary = ("Buy CE 1 strike ITM when NIFTY trades 0.15 x ADR10 above the 09:20-09:30 range, or Buy PE 1 strike "
                    "ITM as far below it (itm_steps); one trade a day (max_trades), only after a narrow day")
    default_params: Dict[str, Any] = {**SparkStrategy.default_params, "itm_steps": 1}

    def __init__(self, params: Dict[str, Any] = None):
        super().__init__(params)
        if self.itm_steps < 1:
            raise ValueError("SparkITM buys in the money only: itm_steps must be from 1 to 5 (Spark is the ATM version)")
