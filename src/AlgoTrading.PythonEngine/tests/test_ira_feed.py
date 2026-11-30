"""messaging/ira_feed.py: a copy of each Telegram message for the owner's Ira feed, off unless configured."""

import json
import unittest
import urllib.error
from datetime import datetime, timezone
from unittest import mock

import _bootstrap  # noqa: F401
from messaging import ira_feed


class Answer:
    def __init__(self, status):
        self.status = status

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


class IraFeedTest(unittest.TestCase):
    def setUp(self):
        ira_feed._recent.clear()
        ira_feed._config = (0.0, None, None)

    def test_the_body_is_the_wire_format(self):
        body = ira_feed.item("Trades", "<b>Run started</b>", "warn",
                             now=datetime(2026, 11, 30, 3, 45, 10, tzinfo=timezone.utc))
        self.assertEqual(body["category"], "Market")
        self.assertEqual(body["ts"], "2026-11-30T03:45:10Z")
        self.assertEqual(body["severity"], "warn")
        self.assertTrue(body["id"].startswith("openfno-"))
        self.assertEqual(ira_feed.item("Trades", "x", "loud")["severity"], "info")

    def test_off_without_a_url_and_key(self):
        with mock.patch.dict("os.environ", {}, clear=True), mock.patch.object(ira_feed, "_repo_env", return_value={}):
            self.assertFalse(ira_feed.mirror("Trades", "hello"))

    def test_queued_once_for_a_repeat_of_the_same_words(self):
        env = {"IRA_FEED_URL": "https://ira.example.com/v1/feed/ingest", "IRA_FEED_KEY": "k"}
        with mock.patch.dict("os.environ", env, clear=True), mock.patch.object(ira_feed, "_ensure_worker"), \
                mock.patch.object(ira_feed, "_queue") as q:
            self.assertTrue(ira_feed.mirror("Sentinel", "feed is stale"))
            self.assertFalse(ira_feed.mirror("Sentinel", "feed is stale"))      # Sentinel retrying after a 429
            self.assertTrue(ira_feed.mirror("Sentinel", "feed is back"))
            self.assertEqual(q.put_nowait.call_count, 2)

    def test_posts_with_the_key_and_retries_a_server_error(self):
        sent = []

        def opener(request, timeout):
            sent.append((request.get_header("Authorization"), json.loads(request.data)))
            if len(sent) == 1:
                raise urllib.error.HTTPError(request.full_url, 503, "busy", {}, None)
            return Answer(202)
        with mock.patch.object(ira_feed.time, "sleep"):
            self.assertTrue(ira_feed.post("https://ira.example.com/x", "k", ira_feed.item("Pager", "wake up", "high"),
                                          opener=opener))
        self.assertEqual(len(sent), 2)
        self.assertEqual(sent[0][0], "Bearer k")
        self.assertEqual(sent[1][1]["section"], "Pager")

    def test_names_itself_so_cloudflare_lets_it_through(self):
        agents = []

        def opener(request, timeout):
            agents.append(request.get_header("User-agent"))
            return Answer(202)
        self.assertTrue(ira_feed.post("https://ira.example.com/x", "k", ira_feed.item("Trades", "x"), opener=opener))
        self.assertEqual(agents, ["OpenFNO-desk/1.0"])

    def test_a_refusal_is_not_retried(self):
        calls = []

        def opener(request, timeout):
            calls.append(1)
            raise urllib.error.HTTPError(request.full_url, 401, "no", {}, None)
        self.assertFalse(ira_feed.post("https://ira.example.com/x", "bad", ira_feed.item("Trades", "x"), opener=opener))
        self.assertEqual(len(calls), 1)

    def test_never_raises(self):
        with mock.patch.object(ira_feed, "settings", side_effect=RuntimeError("boom")):
            self.assertFalse(ira_feed.mirror("Trades", "x"))


if __name__ == "__main__":
    unittest.main()
