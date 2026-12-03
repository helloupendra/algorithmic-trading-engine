#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2016  # ANSWER and API_FAILS are read by the api_get stub; the grep patterns are literal script text
# The morning's US line (scripts/market-open.sh, step 6b): the API's overnight text as one
# line, and nothing at all when there is none, when the API does not answer, or when it
# answers something that is not the expected JSON. us_overnight_line is loaded from the
# script itself, between its ">>> us-overnight" and "<<< us-overnight" markers, with the
# API stubbed.
# Run: bash scripts/tests/market-open-us-overnight.test.sh
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1

FAILS=0
expect() {  # description, expected line
  local got
  got="$(us_overnight_line)"
  if [ "$got" = "$2" ]; then echo "  ok   $1"; else echo "  FAIL $1: wanted [$2], got [$got]"; FAILS=$((FAILS + 1)); fi
}

API_FAILS=0
api_get() {
  [ "$API_FAILS" = 1 ] && return 1
  printf '%s' "$ANSWER"
}
# eval, not source <(…): macOS's bash 3.2 can't source a process substitution.
eval "$(sed -n '/^# >>> us-overnight/,/^# <<< us-overnight/p' scripts/market-open.sh)"
type us_overnight_line >/dev/null 2>&1 || { echo "FAIL us_overnight_line was not found between the markers"; exit 1; }

echo "us_overnight_line"
ANSWER='{"session":"2026-12-03","text":"US overnight (Dhan, Thu 3 Dec close): India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%; S&P 500 (SPY) +0.1%, Nasdaq 100 (QQQ) +0.9%.","moves":[]}'
expect "the line, as the API wrote it" \
  "US overnight (Dhan, Thu 3 Dec close): India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%; S&P 500 (SPY) +0.1%, Nasdaq 100 (QQQ) +0.9%."
ANSWER='{"session":"2026-12-03","text":"US overnight:\n two   lines","moves":[]}'
expect "folded onto one line" "US overnight: two lines"
ANSWER='{"session":null,"text":null,"moves":[]}'
expect "nothing new since NSE's close: nothing" ""
ANSWER='{"session":"2026-12-03","text":"   ","moves":[]}'
expect "a blank text: nothing" ""
ANSWER='<html>502 Bad Gateway</html>'
expect "not JSON: nothing" ""
API_FAILS=1
expect "the API did not answer: nothing" ""

echo "the step's use of it"
grep -qF 'US_OVERNIGHT="$(us_overnight_line)"' scripts/market-open.sh; c1=$?
grep -qF '${US_OVERNIGHT:+' scripts/market-open.sh; c2=$?
if [ "$c1" = 0 ] && [ "$c2" = 0 ]; then echo "  ok   said in the log and added to the tally's message"; else echo "  FAIL the line is not said or not sent"; FAILS=$((FAILS + 1)); fi

if [ "$FAILS" = 0 ]; then echo "all passed"; else echo "$FAILS failed"; exit 1; fi
