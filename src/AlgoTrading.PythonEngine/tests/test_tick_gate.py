"""
No entry is decided on an old price (strategies/tick_gate.py).

What the runner does with the answer is in test_live_runner_main.py
(OldTickTests); this pins the answer itself: how a tick's age is read for an
index and for a future, when it is asked, and what the log says.
"""

import unittest
from datetime import datetime, timedelta, timezone

import _bootstrap  # noqa: F401

from strategies.tick_gate import REMIND_SECONDS, TickGate, price_age_seconds

INDEX = "NSE:NIFTY50-INDEX"
CRUDE = "MCX:CRUDEOIL27JANFUT"
NOW = datetime(2026, 12, 24, 8, 8, 38, tzinfo=timezone.utc)


def tick(exchange_age=None, received_age=None):
    """A tick stamped so many seconds before NOW; None leaves the stamp out."""
    stamps = {"exchangeTimestampUtc": exchange_age, "receivedUtc": received_age}
    return {"lastTradedPrice": 25280.4,
            **{k: None if age is None else (NOW - timedelta(seconds=age)).isoformat() for k, age in stamps.items()}}


class Clock:
    def __init__(self):
        self.now = NOW.timestamp()

    def __call__(self):
        return self.now


class PriceAgeTests(unittest.TestCase):
    def age(self, symbol, **stamps):
        return price_age_seconds(tick(**stamps), symbol, NOW.timestamp())

    def test_an_index_is_as_old_as_its_exchange_stamp(self):
        self.assertAlmostEqual(34.4, self.age(INDEX, exchange_age=34.4, received_age=0.1), places=3)
        self.assertAlmostEqual(34.4, self.age("bse:sensex-index", exchange_age=34.4, received_age=0.1), places=3)

    def test_a_future_that_has_not_traded_for_a_while_is_not_old(self):
        """The commonest case on MCX: the last trade is two minutes back, the quote is this moment's."""
        self.assertAlmostEqual(0.2, self.age(CRUDE, exchange_age=122, received_age=0.2), places=3)
        self.assertAlmostEqual(0.2, self.age("NSE:RELIANCE-EQ", exchange_age=122, received_age=0.2), places=3)

    def test_a_future_read_late_is_old(self):
        self.assertAlmostEqual(1800, self.age(CRUDE, exchange_age=1801, received_age=1800), places=3)

    def test_the_other_stamp_serves_when_one_is_missing(self):
        self.assertAlmostEqual(40, self.age(INDEX, received_age=40), places=3)
        self.assertAlmostEqual(40, self.age(CRUDE, exchange_age=40), places=3)

    def test_no_stamp_is_no_age(self):
        self.assertIsNone(self.age(INDEX))
        self.assertIsNone(price_age_seconds({"exchangeTimestampUtc": "later"}, INDEX, NOW.timestamp()))


class TickGateTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.lines = []

    def gate(self, symbol=INDEX, limit=30.0):
        return TickGate(symbol, limit, log=self.lines.append, clock=self.clock)

    def test_the_limit_itself_is_still_current(self):
        self.assertTrue(self.gate().read(tick(30)))
        self.assertIsNone(self.gate().for_tick(tick(30))())
        self.assertFalse(self.gate().read(tick(30.5)))
        self.assertIn("(limit 30s)", self.gate().for_tick(tick(31))())

    def test_a_tick_without_a_time_or_from_a_fast_clock_holds_nothing(self):
        self.assertIsNone(self.gate().for_tick(tick())())
        self.assertIsNone(self.gate().for_tick(tick(-5))())
        self.assertTrue(self.gate().read(tick()))

    def test_time_lost_after_the_tick_was_read_counts(self):
        """The process slept, or the bars took a minute to come: the tick was current when read and is not now."""
        gate = self.gate()
        self.assertTrue(gate.read(tick(1)))
        ask = gate.for_tick(tick(1))
        self.clock.now += 60
        self.assertIn("61s old", ask())

    def test_a_ticks_later_opens_get_the_first_ones_answer(self):
        """The first OPEN waited two minutes for the API's answer and is in the book: the second must follow it."""
        ask = self.gate().for_tick(tick(1))
        self.assertIsNone(ask())
        self.clock.now += 120
        self.assertIsNone(ask())

    def test_zero_turns_it_off(self):
        gate = self.gate(limit=0)
        self.assertTrue(gate.read(tick(7200)))
        self.assertIsNone(gate.for_tick(tick(7200))())
        self.assertEqual([], self.lines)

    def test_the_log_says_when_it_begins_once_a_minute_and_when_it_ends(self):
        gate = self.gate()
        for _ in range(5):
            gate.read(tick(45))
        self.assertEqual(1, len(self.lines), self.lines)
        self.assertEqual(45, round(gate.behind_seconds))

        self.clock.now += REMIND_SECONDS
        gate.read(tick(45))
        self.assertEqual(2, len(self.lines), self.lines)

        gate.read(tick(-REMIND_SECONDS))
        self.assertEqual("Ticks are current again after 60s; entries may go.", self.lines[-1])
        self.assertIsNone(gate.behind_seconds)
        gate.read(tick(-REMIND_SECONDS))
        self.assertEqual(3, len(self.lines), "nothing to say while they stay current")

    def test_a_hold_is_announced_once_per_spell(self):
        gate = self.gate()
        gate.read(tick(45))
        gate.announce_hold("g1", "old")
        gate.announce_hold("g1", "old")
        gate.read(tick(1))
        gate.read(tick(45))
        gate.announce_hold("g2", "old")
        self.assertEqual(["g1", "g2"], [line.split()[1] for line in self.lines if line.startswith("OPEN_GROUP")])

    def test_the_backup_price_is_live_for_the_watchdog_and_holds_every_open_at_any_age(self):
        spare = {**tick(received_age=0.1), "isSpare": True, "sourceKey": "upstox"}
        for limit in (30, 0):
            with self.subTest(limit=limit):
                self.lines.clear()
                gate = self.gate(limit=limit)
                self.assertTrue(gate.read(spare))
                self.assertTrue(gate.read(spare))
                self.assertTrue(gate.on_spare)
                self.assertIsNone(gate.behind_seconds)
                self.assertIn("the feed is silent", gate.for_tick(spare)())
                self.assertEqual(1, len(self.lines), "said once, not per tick")

                gate.read(tick(1))
                self.assertFalse(gate.on_spare)
                self.assertIsNone(gate.for_tick(tick(1))())
                self.assertEqual("The price comes from the feed again.", self.lines[-1])


if __name__ == "__main__":
    unittest.main()
