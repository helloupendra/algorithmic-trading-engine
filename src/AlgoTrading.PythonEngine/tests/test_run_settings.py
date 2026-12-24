"""
The settings a run was started with (strategies/run_settings.py): read again
while the API is away, and never replaced by the strategy's defaults.
"""

import contextlib
import io
import unittest

import _bootstrap  # noqa: F401

import requests

from core.api_client import ServiceCredentialsError
from strategies.run_settings import RunSettingsUnavailable, parse_run_settings, read_run_settings

ROW = {"id": 7, "symbol": "NSE:NIFTY50-INDEX", "parametersJson": '{"timeframe": "60m", "lots": 2}'}


def refused(status):
    response = requests.Response()
    response.status_code = status
    return requests.exceptions.HTTPError(f"{status} for the run", response=response)


class Clock:
    """Time that passes only while the runner sleeps, or while a request hangs."""

    def __init__(self):
        self.at = 1000.0
        self.slept = []

    def now(self):
        return self.at

    def sleep(self, seconds):
        self.slept.append(seconds)
        self.at += seconds


class Api:
    """Answers each read with the next of `answers`, the last one for ever."""

    def __init__(self, clock, *answers, takes=0.0):
        self.clock, self.answers, self.takes, self.reads = clock, list(answers), takes, 0

    def __call__(self):
        self.reads += 1
        self.clock.at += self.takes
        answer = self.answers.pop(0) if len(self.answers) > 1 else self.answers[0]
        if isinstance(answer, Exception):
            raise answer
        return answer


class ReadRunSettingsTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()

    def read(self, api):
        with contextlib.redirect_stdout(io.StringIO()) as self.out:
            return read_run_settings(7, api, now=self.clock.now, sleep=self.clock.sleep)

    def test_the_first_answer_is_used_without_waiting(self):
        row, settings = self.read(Api(self.clock, ROW))
        self.assertEqual(({"timeframe": "60m", "lots": 2}, ROW), (settings, row))
        self.assertEqual([], self.clock.slept)

    def test_what_a_restarting_api_answers_is_waited_out(self):
        down = [requests.exceptions.ConnectionError("refused"), requests.exceptions.ReadTimeout("30 s"), refused(502),
                refused(503), refused(429), requests.exceptions.JSONDecodeError("not JSON", "<html>", 0)]
        _, settings = self.read(Api(self.clock, *down, ROW))
        self.assertEqual("60m", settings["timeframe"])
        self.assertEqual([2, 4, 8, 15, 15, 15], self.clock.slept)
        self.assertEqual(6, self.out.getvalue().count("settings of run 7 not read yet"))

    def test_it_gives_up_within_two_minutes(self):
        with self.assertRaisesRegex(RunSettingsUnavailable, r"run 7 could not be read for \d+ s \(the API answered HTTP 503\)"):
            self.read(Api(self.clock, refused(503)))
        self.assertLessEqual(self.clock.at - 1000, 120)
        self.assertGreater(self.clock.at - 1000, 90)

    def test_requests_that_hang_count_toward_the_two_minutes(self):
        api = Api(self.clock, requests.exceptions.ReadTimeout("30 s"), takes=30)
        with self.assertRaises(RunSettingsUnavailable):
            self.read(api)
        self.assertEqual(4, api.reads)

    def test_an_answer_no_other_try_would_change_is_not_waited_for(self):
        for final in (refused(404), refused(403), refused(401), ServiceCredentialsError("not set\n  Add both to .env")):
            api = Api(self.clock, final)
            with self.subTest(final=final), self.assertRaises(RunSettingsUnavailable) as gave_up:
                self.read(api)
            self.assertEqual(1, api.reads)
            self.assertNotIn("\n", str(gave_up.exception), "only the last stderr line reaches the run's stop reason")
        self.assertEqual([], self.clock.slept)

    def test_the_cause_is_a_few_words_for_the_stop_reason_and_telegram(self):
        for answer, words in ((requests.exceptions.ConnectionError("HTTPConnectionPool(host='x'): Max retries"), "could not be reached"),
                              (requests.exceptions.ReadTimeout("read timeout=30"), "did not answer in time"),
                              (requests.exceptions.JSONDecodeError("not JSON", "<html>", 0), "answer was not JSON"),
                              (refused(502), "answered HTTP 502")):
            with self.subTest(words=words), self.assertRaisesRegex(RunSettingsUnavailable, rf" s \(the API('s)? {words}\)$"):
                self.read(Api(self.clock, answer))

    def test_a_bug_in_the_reader_is_not_taken_for_a_missing_api(self):
        with self.assertRaises(KeyError):
            self.read(Api(self.clock, KeyError("x")))


class ParseRunSettingsTests(unittest.TestCase):
    def test_an_empty_object_is_a_run_created_without_settings(self):
        self.assertEqual({}, parse_run_settings(7, {"parametersJson": "{}"}))

    def test_an_object_already_decoded_is_taken_as_it_is(self):
        self.assertEqual({"lots": 2}, parse_run_settings(7, {"parametersJson": {"lots": 2}}))

    def test_anything_else_is_refused(self):
        for row in ({}, {"parametersJson": None}, {"parametersJson": " "}, {"parametersJson": '{"lots": 2'},
                    {"parametersJson": "[1]"}, {"parametersJson": "null"}, {"parametersJson": 5}, [], None):
            with self.subTest(row=row), self.assertRaises(RunSettingsUnavailable):
                parse_run_settings(7, row)


if __name__ == "__main__":
    unittest.main()
