"""The Upstox order settings written from .env: the guard's caps come through
as numbers, and a blank or a bad value leaves the code's default."""

import importlib.util
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
spec = importlib.util.spec_from_file_location("upstox_settings_generator", REPO / "scripts" / "_gen_local_settings.py")
settings = importlib.util.module_from_spec(spec)
spec.loader.exec_module(settings)


class UpstoxOrderCapsTests(unittest.TestCase):
    def test_the_caps_come_through_as_numbers(self):
        orders = settings.build_upstox_settings({"UPSTOX_ORDER_MAX_LOTS": "100", "UPSTOX_ORDERS_PER_DAY": " 1000 "})["Orders"]
        self.assertEqual(100, orders["MaxLots"])
        self.assertEqual(1000, orders["MaxOrdersPerDay"])

    def test_a_blank_or_bad_value_leaves_the_default(self):
        for value in ("", "0", "-5", "ten", "1.5"):
            upstox = settings.build_upstox_settings({"UPSTOX_ORDER_MAX_LOTS": value, "UPSTOX_ORDERS_PER_DAY": value})
            orders = upstox.get("Orders", {})
            self.assertNotIn("MaxLots", orders, value)
            self.assertNotIn("MaxOrdersPerDay", orders, value)

    def test_orders_stay_off_unless_switched_on(self):
        self.assertNotIn("Enabled", settings.build_upstox_settings({"UPSTOX_ORDERS_PER_DAY": "1000"})["Orders"])


if __name__ == "__main__":
    unittest.main()
