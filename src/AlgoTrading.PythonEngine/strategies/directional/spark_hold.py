"""
strategies/directional/spark_hold.py

SparkHold: Spark's range break, entered on the break itself and held to 15:15 or the range's other side.

The rules and the code are Spark's (strategies/directional/spark.py); only these defaults differ:

    entry_offset_adr  0       the break is the first price beyond the range (Spark waits for 0.15 x ADR10 more)
    stop              range   the stop stays at the range's other side (Spark trails it one range width behind)
    itm_steps         1       one strike in the money (Spark buys ATM)
    last_entry        12:30   no new entry after 12:30 (Spark: 15:10)

It is a class of its own, and not Spark with other settings on the morning plan, because one account runs a strategy
once per underlying: as "Spark" the second run would be refused, and the two could not be compared day by day.

Research, 30 Dec 2026, on the owner's ask for settings that hold up in a choppy market: NIFTY, 1 lot, minute replay,
after charges. The settings were chosen among 11,520 on Apr - Aug 2026 and then read once on the other months.

    Apr - Aug 2026 (chosen here)    SparkHold +27,021, Spark -6,363
    Aug 2020 - Dec 2026             SparkHold +2,42,419, deepest fall -35,502; Spark +1,48,197, -19,580

Trades a day: one by default. With `max_trades: 2` a stopped call is followed by the put at once, and the other way
round, because the stop is the other side's break. The same replay, looked at after the choice above:

    1 a day    Apr - Aug 2026 +27,021    Aug 2020 - Dec 2026 +2,42,419, deepest fall -35,502
    2 a day    Apr - Aug 2026 +19,311    Aug 2020 - Dec 2026 +3,50,183, deepest fall -39,763
    3 a day    Apr - Aug 2026  +7,742    Aug 2020 - Dec 2026 +3,53,323, deepest fall -40,174

It is not a cure for chop: June and August 2026 still lost, and so did 2021 and 2023. It earns more by holding the
trend days in full and pays with larger losses. Status: on paper beside Spark, on the owner's word.
"""

from __future__ import annotations

from typing import Any, Dict

from strategies.directional.spark import SparkStrategy


class SparkHoldStrategy(SparkStrategy):
    """Spark entered on the plain break, one strike in the money, with the stop left at the range's other side."""

    name = "SparkHold"
    description = (
        "Spark's 09:20 range break, held for the day. It trades on the same narrow days (yesterday's range at most "
        "0.8 x ADR10) and the same range (the 09:20 and 09:25 candles together). From 09:30 to 12:30, the first time "
        "NIFTY trades above the range it buys the call one strike in the money, below it the put; one trade a day, "
        "or as many as max_trades says. The stop is on NIFTY at the range's other side and does not move, so with "
        "more than one trade a stopped call is followed by the put at once, and the other way round. There is no "
        "target, and what is open is sold at 15:15. It earns more than Spark on trend days and loses more in "
        "between. It runs on paper beside Spark."
    )
    legs_summary = ("Buy CE 1 strike ITM when NIFTY trades above the 09:20-09:30 range, or Buy PE 1 strike ITM below "
                    "it (itm_steps); one trade a day (max_trades), until 12:30, only after a narrow day")
    default_params: Dict[str, Any] = {
        **SparkStrategy.default_params,
        "entry_offset_adr": 0,
        "stop": "range",
        "itm_steps": 1,
        "last_entry": "12:30",
    }
