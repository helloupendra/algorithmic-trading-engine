"""Run with an IRA virtualenv: ``python -m pytest integrations/ira``."""

from __future__ import annotations

import httpx
import pytest

import openfno_desk as desk
from ira import ToolError, default_registry


def _desk_answers(status: int, body: dict, seen: list):
    def post(url, json, headers, timeout):
        seen.append((url, json, headers))
        return httpx.Response(status, json=body)

    return post


@pytest.fixture(autouse=True)
def configured(monkeypatch):
    monkeypatch.setenv("OPENFNO_URL", "https://desk.example/")
    monkeypatch.setenv("OPENFNO_PHONE_TOKEN", "ira_test")
    desk.setup(None)


def test_the_question_goes_to_the_phone_endpoint_and_both_answers_come_back(monkeypatch):
    seen: list = []
    monkeypatch.setattr(desk.httpx, "post", _desk_answers(200, {"text": "admin +₹1,200", "spoken": "Up 1,200.", "callId": 7}, seen))

    result = desk.trading_desk("aaj ka P&L?")

    assert result == {"answer": "admin +₹1,200", "short": "Up 1,200.", "desk_call": 7}
    assert seen == [("https://desk.example/api/Ira/ask", {"text": "aaj ka P&L?"}, {"Authorization": "Bearer ira_test"})]


def test_a_refusal_is_a_tool_error_with_the_desks_reason(monkeypatch):
    monkeypatch.setattr(desk.httpx, "post", _desk_answers(401, {"error": "The phone token is not valid."}, []))
    with pytest.raises(ToolError, match="not valid"):
        desk.trading_desk("aaj ka P&L?")


def test_a_desk_that_does_not_answer_is_a_tool_error_not_a_crash(monkeypatch):
    def down(*args, **kwargs):
        raise httpx.ConnectTimeout("no route")

    monkeypatch.setattr(desk.httpx, "post", down)
    with pytest.raises(ToolError, match="did not answer"):
        desk.trading_desk("aaj ka P&L?")


def test_without_a_token_it_says_how_to_connect(monkeypatch):
    monkeypatch.delenv("OPENFNO_PHONE_TOKEN")
    desk.setup(None)
    with pytest.raises(ToolError, match="OPENFNO_PHONE_TOKEN"):
        desk.trading_desk("aaj ka P&L?")


# --- the data gateway -------------------------------------------------------------------------------------------


@pytest.fixture
def data_token(monkeypatch):
    monkeypatch.setenv("OPENFNO_DATA_TOKEN", "irad_test")
    desk.setup(None)


def _gateway_answers(status: int, body: dict, seen: list, answer_headers: dict | None = None):
    def get(url, params, headers, timeout):
        seen.append((url, params, headers))
        return httpx.Response(status, json=body, headers=answer_headers or {})

    return get


def test_a_data_tool_reads_its_gateway_endpoint_with_the_data_token_and_only_the_parameters_given(monkeypatch, data_token):
    seen: list = []
    answer = {"dataset": "news", "asOfIst": "2026-12-03 11:30", "rows": 1, "items": [{"title": "Reliance wins an order"}]}
    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(200, answer, seen))

    assert desk.desk_news(q="order", symbol="RELIANCE", from_date="2026-12-01") == answer
    assert seen == [(
        "https://desk.example/api/data/news",
        {"q": "order", "symbol": "RELIANCE", "limit": 20, "from": "2026-12-01"},
        {"Authorization": "Bearer irad_test"},
    )]


def test_each_data_tool_asks_its_own_endpoint(monkeypatch, data_token):
    seen: list = []
    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(200, {"rows": 0}, seen))

    desk.desk_data_catalog()
    desk.desk_movers(category="pcr")
    desk.desk_company_info("RELIANCE")
    desk.desk_technical("NIFTY", interval="15")
    desk.desk_option_chain("NIFTY", strikes=5)
    desk.desk_price_history("NIFTY", interval="5m", date="2026-12-02", from_date="09:15", to_date="10:00")
    desk.desk_runs(view="trades", date="today")
    desk.desk_server_info()

    assert [(url.rsplit("/api/data/", 1)[1], params) for url, params, _ in seen] == [
        ("catalog", {}),
        ("movers", {"category": "pcr"}),
        ("company-info", {"symbol": "RELIANCE", "weeks": 13}),
        ("technical", {"symbol": "NIFTY", "interval": "15"}),
        ("option-chain", {"underlying": "NIFTY", "strikes": 5}),
        ("price-history", {"symbol": "NIFTY", "interval": "5m", "date": "2026-12-02", "from": "09:15", "to": "10:00"}),
        ("runs", {"view": "trades", "date": "today", "limit": 50}),
        ("server", {}),
    ]


def test_server_info_returns_the_desk_servers_answer_as_it_came_and_is_marked_untrusted(monkeypatch, data_token):
    seen: list = []
    answer = {
        "dataset": "server",
        "asOfIst": "2026-12-05 14:30",
        "data": {
            "server": "the OpenFNO desk server",
            "services": [{"unit": "algotrading-desk", "state": "active (running)"}],
            "deploy": {"commit": "01234567", "subject": "Data gateway: the desk server's health"},
            "memory": "not readable: no /proc on this machine",
        },
    }
    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(200, answer, seen))

    assert desk.desk_server_info() == answer
    assert seen == [("https://desk.example/api/data/server", {}, {"Authorization": "Bearer irad_test"})]
    # Commit subjects and feed states are text from elsewhere: the model is told to read them as data.
    assert default_registry.get("desk_server_info").untrusted is True


def test_server_info_asks_for_the_ira_servers_own_tool_too_when_both_servers_are_meant():
    doc = desk.desk_server_info.__doc__
    assert "server_info" in doc and "both servers" in doc and "the Ira server and the OpenFNO desk server" in doc


def test_a_server_info_refusal_is_a_tool_error_with_the_desks_words(monkeypatch, data_token):
    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(401, {"error": "This data token has expired. Ask the owner for a new one."}, []))
    with pytest.raises(ToolError, match="has expired"):
        desk.desk_server_info()


def test_a_gateway_refusal_is_a_tool_error_with_the_desks_words_and_the_wait(monkeypatch, data_token):
    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(400, {"error": "limit is a whole number from 1 to 50."}, []))
    with pytest.raises(ToolError, match="from 1 to 50"):
        desk.desk_news()

    monkeypatch.setattr(desk.httpx, "get", _gateway_answers(429, {"error": "Too many calls."}, [], {"Retry-After": "20"}))
    with pytest.raises(ToolError, match=r"wait 20 s"):
        desk.desk_runs()


def test_without_a_data_token_the_data_tools_say_how_to_connect(monkeypatch):
    monkeypatch.delenv("OPENFNO_DATA_TOKEN", raising=False)
    desk.setup(None)
    with pytest.raises(ToolError, match="OPENFNO_DATA_TOKEN"):
        desk.desk_data_catalog()
