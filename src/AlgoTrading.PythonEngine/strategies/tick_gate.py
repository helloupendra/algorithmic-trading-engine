"""
strategies/tick_gate.py

Whether a live run may open a position on the tick in hand: not when the tick's
price is old. Closes are never held.

A runner handles every tick it reads as if it were now, and until 24 Dec a tick
older than 30 s only left a warning in the log, on every 200th tick. Two things
make ticks old:

- The runner falls behind the stream. On 25 and 26 Nov the runners were 25-30
  minutes behind the exchange, and from 17 to 26 Nov 20 entries of runs up since
  the morning were booked two minutes to three hours after the time their signals
  carry, at the price of the moment. The load behind it is gone (core/bar_cache.py,
  26 Nov), and with it the delays; nothing would have stopped the next ones.
- The feed stalls and then delivers what it held in one burst. On 23 Dec at
  13:38 ticks up to 34 s old arrived within a second.

A held OPEN is not posted (`Booking.held`): the strategy is put back as it was
before the tick and asks again on its next one, as before the open
(strategies/session_gate.py), so it enters on the first current tick if it still
wants to. A close goes out whatever the tick's age: a stop that an old price
crossed is still a stop, and the API prices it from the quote of that moment.

How old a price is depends on what the spot is:

- An index is computed every second, so its exchange stamp is the age of its value.
- A future or a share carries the time of its last trade. In a quiet minute that is
  old while the price is still the market's: on 24 Dec 9% of the CRUDEOIL ticks and
  a quarter of the GOLD ticks of the day were stamped more than 30 s before they
  arrived. They are judged by when the feed received them. That still catches a
  runner that has fallen behind, but not a vendor's own burst.

The backup price is held the same way, at any age. While the feed is silent and a
position is open, the API publishes the index from Upstox, marked `isSpare`
(SparePriceService), so that the position's stop, trail and time exit still run. It
is there to get out on, not to get in on. Such a tick counts as a live feed for the
run's own watchdog: the API has already told the owner that the feed is silent.

A recap run is not asked: it trades a past session on the replay's clock.
"""

from __future__ import annotations

import time
from typing import Any, Callable, Dict, Optional

from core.tick_age import tick_age_seconds

#: The oldest a tick may be for an OPEN to be decided on it. The runner reads
#: OPEN_MAX_TICK_AGE_SECONDS from the environment; 0 turns the gate off.
DEFAULT_MAX_TICK_AGE_SECONDS = 30.0

#: How often the log repeats that the ticks are still old.
REMIND_SECONDS = 60.0


def price_age_seconds(tick: Dict[str, Any], spot_symbol: Optional[str], now_epoch: float) -> Optional[float]:
    """Seconds since the tick's price was the market's; None when it carries no time that can be read."""
    exchange, received = tick.get("exchangeTimestampUtc"), tick.get("receivedUtc")
    is_index = str(spot_symbol or "").strip().upper().endswith("-INDEX")
    for stamp in ((exchange, received) if is_index else (received, exchange)):
        age = tick_age_seconds(stamp, now_epoch)
        if age is not None:
            return age
    return None


def is_spare_tick(tick: Dict[str, Any]) -> bool:
    """True for the backup price the API publishes while the feed is silent."""
    return tick.get("isSpare") is True


class TickGate:
    """Follows a run's ticks: which are current, and whether an OPEN decided on one may go."""

    def __init__(
        self,
        spot_symbol: Optional[str],
        max_age_seconds: float = DEFAULT_MAX_TICK_AGE_SECONDS,
        *,
        log: Callable[[str], None] = print,
        clock: Callable[[], float] = time.time,
    ) -> None:
        self._spot = spot_symbol
        self._max_age = max_age_seconds
        self._log = log
        self._clock = clock
        self._old_since: Optional[float] = None
        self._reminded_at = 0.0
        self._hold_announced = False
        #: The age of the last tick read while the ticks are old; None while they are current.
        self.behind_seconds: Optional[float] = None
        #: The last tick read was the backup price.
        self.on_spare = False

    def _too_old(self, tick: Dict[str, Any]) -> Optional[float]:
        """The tick's age when it is over the limit, else None. An age nobody can read holds nothing."""
        if self._max_age <= 0:
            return None
        age = price_age_seconds(tick, self._spot, self._clock())
        return age if age is not None and age > self._max_age else None

    def read(self, tick: Dict[str, Any]) -> bool:
        """
        Every tick, as it is read: is its price current? Logs when the ticks turn
        old, once a minute while they stay so, and when they are current again.
        """
        now = self._clock()
        spare = is_spare_tick(tick)
        if spare != self.on_spare:
            self.on_spare = spare
            self._hold_announced = False
            self._log("WARN: the feed is silent and the price now comes from the backup "
                      f"({tick.get('sourceKey') or 'unknown'}). No entry is made until the feed is back; exits are not held."
                      if spare else "The price comes from the feed again.")
        if spare:
            self.behind_seconds = None
            return True
        self.behind_seconds = self._too_old(tick)
        if self.behind_seconds is None:
            if self._old_since is not None:
                self._log(f"Ticks are current again after {now - self._old_since:.0f}s; entries may go.")
            self._old_since = None
            self._hold_announced = False
            return True

        if self._old_since is None or now - self._reminded_at >= REMIND_SECONDS:
            self._log(f"WARN: ticks are {self.behind_seconds:.0f}s old (limit {self._max_age:.0f}s). "
                      "No entry is made until they are current; exits are not held.")
            self._reminded_at = now
        if self._old_since is None:
            self._old_since = now
        return False

    def for_tick(self, tick: Dict[str, Any]) -> Callable[[], Optional[str]]:
        """
        The question for the OPENs decided on this tick: why they must wait, or None.

        Asked when the first of them is about to be posted, not when the tick was
        read, so time lost in between counts. Answered once: a tick's later OPENs get
        the first one's answer. By then the first may be in the book, and one that had
        waited for the API's answer (signal_booking.settle_tick) would find the tick
        grown old and be held, with a strategy that can no longer be put back.
        """
        answer: list[Optional[str]] = []

        def why_too_old() -> Optional[str]:
            if not answer:
                age = self._too_old(tick)
                answer.append("the feed is silent and the price is the backup's" if is_spare_tick(tick) else
                              None if age is None else
                              f"the tick it was decided on is {age:.0f}s old (limit {self._max_age:.0f}s)")
            return answer[0]

        return why_too_old

    def announce_hold(self, group_id: str, why: str) -> None:
        """One line per spell, not one per tick the strategy asks again on."""
        if self._hold_announced:
            return
        self._hold_announced = True
        self._log(f"OPEN_GROUP {group_id} is held: {why}. Nothing is posted; the strategy is put back and asks "
                  "again on its next tick.")
