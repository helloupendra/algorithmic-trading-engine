"""
The run's own rules inside the replay: how many entries a day may take, the
exits the run adds (the clock and the moving stop), which contract a bare
BUY/SELL takes, and what a fill costs. Uses the engine smoke-test harness.
"""

import json
import unittest
from datetime import time
from typing import Any, Dict, List

import _bootstrap  # noqa: F401

from strategies.base_strategy import StrategySignal
from test_engine import (  # the shared fake API, scripted strategy and helpers
    CE,
    DAY1,
    DAY2,
    EngineRunner,
    PE,
    close_ce,
    contract_symbol,
    make_api,
    open_ce,
    open_legs,
    option_rows,
    reason_of,
    run_row,
)


def buy_signal(group: str = "b1"):
    """A bare BUY, as Ghost emits: the engine turns it into an option leg."""
    def action(inp, strategy):
        return [StrategySignal(strategy_name="Scripted", signal_type="BUY", timestamp_utc=inp.timestamp_utc,
                               reason="scripted view", legs=[], metadata={"group_id": group})]
    return action


def summary_of(api) -> Dict[str, Any]:
    return api.completed[-1]["summary"]


def opened_symbols(api) -> List[str]:
    out = []
    for signal in api.signals:
        if signal["signalType"] == "OPEN_GROUP":
            out.extend(leg["symbol"] for leg in signal["legs"])
    return out


class LimitTests(EngineRunner, unittest.TestCase):
    def test_only_the_first_entry_of_the_day_is_taken(self):
        api = make_api()
        script = {2: open_ce(1, "g1"), 5: open_ce(1, "g2"), 8: open_ce(1, "g3")}
        outcome, _ = self.run_engine(api, script, run_row(DAY1, DAY1, limits={"max_trades_per_day": 1}))

        self.assertEqual(len(opened_symbols(api)), 1)
        summary = summary_of(api)
        self.assertEqual(summary["limitBlocks"], {"max_trades_per_day": 2})
        self.assertEqual(len(summary["skippedEntries"]), 2)
        self.assertIn("max_trades_per_day", summary["skippedEntries"][0]["reason"])
        self.assertIn("Run limits refused 2 entry(ies)", " ".join(summary["dataNotes"]))

    def test_a_second_position_waits_until_the_first_is_closed(self):
        api = make_api()
        script = {2: open_ce(1, "g1"), 4: open_ce(1, "g2"), 6: close_ce(1, "g1"), 8: open_ce(1, "g3")}
        self.run_engine(api, script, run_row(DAY1, DAY1, limits={"max_open_groups": 1}))

        summary = summary_of(api)
        self.assertEqual(summary["limitBlocks"], {"max_open_groups": 1})
        self.assertEqual(len(opened_symbols(api)), 2)          # g1 and, after g1 closed, g3

    def test_a_loss_starts_a_cooldown(self):
        # The CE falls, so closing at bar 4 books a loss; the next entry is inside the cooldown.
        api = make_api(lambda i: 100.0 - i)
        script = {1: open_ce(1, "g1"), 4: close_ce(1, "g1"), 5: open_ce(1, "g2"), 20: open_ce(1, "g3")}
        self.run_engine(api, script, run_row(DAY1, DAY1, limits={"cooldown_after_loss_minutes": 30}))

        summary = summary_of(api)
        self.assertEqual(summary["limitBlocks"], {"cooldown_after_loss": 1})
        self.assertEqual(len(opened_symbols(api)), 2)          # g1, then g3 after the cooldown

    def test_two_losses_end_the_day_and_tomorrow_starts_clean(self):
        api = make_api(lambda i: 100.0 - i, days=[DAY1, DAY2])
        script = {1: open_ce(1, "g1"), 3: close_ce(1, "g1"), 5: open_ce(1, "g2"), 7: close_ce(1, "g2"),
                  9: open_ce(1, "g3"), 80: open_ce(1, "g4")}
        self.run_engine(api, script, run_row(DAY1, DAY2, limits={"stop_after_losses": 2}))

        summary = summary_of(api)
        self.assertEqual(summary["limitDayCloses"], 1)
        self.assertEqual(summary["limitBlocks"], {"day_closed": 1})
        self.assertIn("ended early by a run limit", " ".join(summary["dataNotes"]))
        self.assertEqual(len(opened_symbols(api)), 3)          # two on day 1, then day 2 opens again


class ExitTests(EngineRunner, unittest.TestCase):
    def test_a_position_is_closed_when_its_time_is_up(self):
        api = make_api()
        outcome, _ = self.run_engine(api, {1: open_ce(1)}, run_row(DAY1, DAY1, exits={"time_exit_minutes": 20}))

        closes = [s for s in api.signals if s["signalType"] == "CLOSE_GROUP"]
        self.assertEqual(len(closes), 1)
        self.assertIn("Run exit (time exit)", reason_of(closes[0]))
        self.assertEqual(summary_of(api)["runExits"], {"time_exit": 1})

    def test_the_stop_moves_to_entry_and_closes_the_giveback(self):
        # Premium runs 100 -> 130 (bar 8) and falls back: the +15% stop at entry closes it.
        prices = [100, 105, 112, 120, 126, 130, 128, 120, 108, 99, 98, 97]
        api = make_api(lambda i: float(prices[i]) if i < len(prices) else 97.0)
        self.run_engine(api, {0: open_ce(1)},
                        run_row(DAY1, DAY1, exits={"breakeven_after_percent": 15, "step_trail_step_percent": 5}))

        closes = [s for s in api.signals if s["signalType"] == "CLOSE_GROUP"]
        self.assertEqual(len(closes), 1)
        reason = reason_of(closes[0])
        self.assertIn("Run exit (moving stop)", reason)
        self.assertEqual(summary_of(api)["runExits"], {"moving_stop": 1})


class ContractTests(EngineRunner, unittest.TestCase):
    def test_a_bare_buy_takes_the_atm_call(self):
        api = make_api()
        self.run_engine(api, {2: buy_signal()}, run_row(DAY1, DAY1))
        self.assertEqual(opened_symbols(api), [CE])

    def test_the_run_can_flip_the_side_and_move_the_strike(self):
        api = make_api()
        self.run_engine(api, {2: buy_signal()}, run_row(DAY1, DAY1, contract={"flip": True}))
        self.assertEqual(opened_symbols(api), [PE])

        # The ATM is 57600 on a 100-point grid, so one strike in the money is 57500.
        itm = contract_symbol(57500, "CE")
        api = make_api()
        api.candles[(itm, "5")] = option_rows(itm, [DAY1], lambda i: 150.0 + i)
        self.run_engine(api, {2: buy_signal()}, run_row(DAY1, DAY1, contract={"strike_offset": 1}))
        self.assertEqual(opened_symbols(api), [itm])


class CapitalTests(EngineRunner, unittest.TestCase):
    """The run's capital pays for its entries. A lot is 30 units; the CE costs 100 + the bar's number."""

    def run_with(self, capital, script, price=lambda i: 100.0 + i, **params):
        api = make_api(price)
        self.run_engine(api, script, {**run_row(DAY1, DAY1, **params), "initialCapital": capital})
        return api, summary_of(api)

    def test_an_entry_the_capital_cannot_pay_for_is_not_taken(self):
        # 5 lots at 102: 102 x 150 = 15,300.
        api, summary = self.run_with(15_000, {2: open_ce(5)})
        self.assertEqual([], api.signals)
        self.assertEqual(1, summary["capitalRefusals"])
        self.assertEqual("not enough capital for 5 lots: ₹15,300 needed, ₹15,000 free",
                         summary["skippedEntries"][0]["reason"])
        self.assertIn("Not enough capital: 1 entry(ies)", " ".join(summary["dataNotes"]))

    def test_an_entry_that_costs_exactly_the_capital_is_taken(self):
        api, summary = self.run_with(15_300, {2: open_ce(5)})
        self.assertEqual([CE], opened_symbols(api))
        self.assertEqual(0, summary["capitalRefusals"])
        self.assertNotIn("Not enough capital", " ".join(summary["dataNotes"]))

    def test_the_premium_of_an_open_position_is_not_free(self):
        # g1 holds 102 x 30 = 3,060 of 6,000; g2 asks 103 x 30 = 3,090 and gets it only once g1 is sold.
        script = {2: open_ce(1, "g1"), 3: open_ce(1, "g2"), 5: close_ce(1, "g1"), 6: open_ce(1, "g3")}
        api, summary = self.run_with(6_000, script)
        self.assertEqual(2, len(opened_symbols(api)))
        self.assertEqual(1, summary["capitalRefusals"])

    def test_a_loss_leaves_less_and_a_profit_more(self):
        script = {1: open_ce(1, "g1"), 21: close_ce(1, "g1"), 22: open_ce(1, "g2")}
        # Up: 101 -> 121 makes 600, so 3,100 becomes 3,700 and pays 122 x 30 = 3,660.
        self.assertEqual(0, self.run_with(3_100, script)[1]["capitalRefusals"])
        # Down: 199 -> 179 loses 600, so 5,970 becomes 5,370; 5,400 is asked at bar 22 with the price back at 180.
        prices = {1: 199.0, 21: 179.0, 22: 180.0}
        self.assertEqual(1, self.run_with(5_970, script, lambda i: prices.get(i, 185.0))[1]["capitalRefusals"])

    def test_charges_count_too(self):
        # 102 x 30 = 3,060, and Rs 40 a lot.
        self.assertEqual(1, self.run_with(3_099, {2: open_ce(1)}, charges_per_lot=40)[1]["capitalRefusals"])
        self.assertEqual(0, self.run_with(3_100, {2: open_ce(1)}, charges_per_lot=40)[1]["capitalRefusals"])
        # A cost model's slippage and charges are in the price as well.
        costs = {"slippage_percent": 0.5}
        self.assertEqual(1, self.run_with(3_060, {2: open_ce(1)}, costs=costs)[1]["capitalRefusals"])

    def test_a_sold_option_needs_its_margin_and_buying_it_back_is_never_refused(self):
        # BANKNIFTY blocks Rs 1,50,000 a lot, whatever the premium.
        script = {2: open_legs([("atm_ce", "SELL", 1)]), 40: open_legs([("atm_ce", "BUY", 1)])}
        api, summary = self.run_with(149_999, {2: script[2]})
        self.assertEqual((0, 1), (len(api.signals), summary["capitalRefusals"]))
        api, summary = self.run_with(150_000, script)
        self.assertEqual((2, 0), (len(api.signals), summary["capitalRefusals"]))

    def lots_opened(self, api):
        return [leg["quantity"] for s in api.signals if s["signalType"] == "OPEN_GROUP" for leg in s["legs"]]

    def test_lots_by_capital_takes_what_the_money_pays_for(self):
        # A lot costs 102 x 30 = 3,060: 10,000 pays for 3 of the 5 asked, 16,000 for all 5, 3,000 for none.
        script = {2: open_ce(5), 9: close_ce(5)}
        for capital, lots, sized, refused in ((10_000, [3], 1, 0), (16_000, [5], 0, 0), (3_000, [], 0, 1)):
            with self.subTest(capital=capital):
                api, summary = self.run_with(capital, script, lots_by_capital=True)
                self.assertEqual(lots, self.lots_opened(api))
                self.assertEqual((sized, refused), (summary["capitalSized"], summary["capitalRefusals"]))
        # Closing asks for 5; only the 3 that are held are sold, and nothing is left or sold short.
        api, summary = self.run_with(10_000, script, lots_by_capital=True)
        self.assertEqual(3, api.signals[-1]["legs"][0]["quantity"])
        self.assertAlmostEqual(7.0 * 3 * 30, summary["realizedPnl"])
        self.assertIn("Lots by capital: 1 entry(ies)", " ".join(summary["dataNotes"]))

    def test_the_lots_grow_and_shrink_with_the_money(self):
        script = {1: open_ce(5, "g1"), 21: close_ce(5, "g1"), 22: open_ce(5, "g2")}
        for bought, sold, capital, lots in ((100.0, 200.0, 6_000, [2, 4]),       # 6,000 became 12,000
                                            (100.0, 50.0, 12_000, [4, 2])):      # 12,000 became 6,000
            prices = {1: bought, 21: sold, 22: 100.0}
            with self.subTest(sold=sold):
                api, _ = self.run_with(capital, script, lambda i, p=prices: p.get(i, 100.0), lots_by_capital=True)
                self.assertEqual(lots, self.lots_opened(api))

    def test_every_leg_is_cut_in_the_same_proportion(self):
        # 2 CE and 4 PE at bar 2: 102 and 79 a unit. Half of it is 102 x 30 + 79 x 60 = 7,800.
        script = {2: open_legs([("atm_ce", "BUY", 2), ("atm_pe", "BUY", 4)])}
        self.assertEqual([1, 2], self.lots_opened(self.run_with(8_000, script, lots_by_capital=True)[0]))
        self.assertEqual([], self.lots_opened(self.run_with(7_799, script, lots_by_capital=True)[0]))

    def test_a_pair_is_taken_whole_or_not_at_all(self):
        straddle = {2: open_legs([("atm_ce", "SELL", 1), ("atm_pe", "SELL", 1)])}
        api, summary = self.run_with(299_999, straddle)
        self.assertEqual([], api.signals)
        self.assertEqual("not enough capital for 2 legs: ₹300,000 needed, ₹299,999 free",
                         summary["skippedEntries"][0]["reason"])
        self.assertEqual(2, len(opened_symbols(self.run_with(300_000, straddle)[0])))


class CostTests(EngineRunner, unittest.TestCase):
    def test_slippage_moves_the_fill_and_the_charges_are_booked(self):
        api = make_api(lambda i: 100.0)
        self.run_engine(api, {1: open_ce(1), 4: close_ce(1)},
                        run_row(DAY1, DAY1, costs={"slippage_percent": 0.5}))

        legs = [s["legs"][0] for s in api.signals]
        self.assertAlmostEqual(legs[0]["price"], 100.5, places=2)     # the buy pays 0.5% more
        self.assertAlmostEqual(legs[1]["price"], 99.5, places=2)      # the sell receives 0.5% less
        summary = summary_of(api)
        self.assertAlmostEqual(summary["slippage"], 0.5 * 30 * 2, places=2)   # 0.5 points x 30 x two fills
        self.assertGreater(summary["charges"], 40.0)                  # two orders of brokerage alone
        self.assertIn("slippage a side", " ".join(summary["dataNotes"]))


if __name__ == "__main__":
    unittest.main()
