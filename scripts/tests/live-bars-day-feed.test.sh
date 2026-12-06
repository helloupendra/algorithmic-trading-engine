#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2319  # variables are read by the functions under test; "$(cond; echo $?)" is how check() takes a result
# Two morning fixes of 2 Dec 2026:
#   - the live bar check (step 4c of scripts/market-open.sh, the block between
#     its ">>> live-bars" and "<<< live-bars" markers, and morning_checks.py
#     spots / livebars): each NSE/BSE spot the plan trades has yesterday checked
#     in the live bar store, and a filled or still-short day reaches the phone;
#   - the day's feed (day_feed_set / day_feed_get in scripts/lib/desk-common.sh),
#     which the session keeper reads every minute.
# Run: bash scripts/tests/live-bars-day-feed.test.sh
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
REPO_ROOT="$PWD"

FAILS=0
check() {  # description, condition result (0 = pass)
  if [ "$2" = 0 ]; then echo "  ok   $1"; else echo "  FAIL $1"; FAILS=$((FAILS + 1)); fi
}
same() {  # description, expected, actual
  if [ "$2" = "$3" ]; then echo "  ok   $1"; else echo "  FAIL $1 (expected '$2', got '$3')"; FAILS=$((FAILS + 1)); fi
}

echo "The spots the live bar check covers"
same "indices in order, MCX left out (no single symbol)" \
  "NSE:NIFTYBANK-INDEX NSE:NIFTY50-INDEX BSE:SENSEX-INDEX" \
  "$(python3 scripts/lib/morning_checks.py spots --underlyings "BANKNIFTY,NIFTY,SENSEX,CRUDEOIL" | paste -sd' ' -)"
same "once each; a share is its -EQ symbol" "NSE:NIFTY50-INDEX NSE:RELIANCE-EQ" \
  "$(python3 scripts/lib/morning_checks.py spots --underlyings "nifty, NIFTY,RELIANCE" | paste -sd' ' -)"
same "nothing for a commodity-only plan" "" "$(python3 scripts/lib/morning_checks.py spots --underlyings "CRUDEOIL")"

echo "What the morning job does with an answer"
verdict() { printf '%s' "$1" | python3 scripts/lib/morning_checks.py livebars | head -2 | paste -sd' ' -; }
same "a whole day: said" "whole say" "$(verdict '{"state":"whole","added":0,"missing":0,"message":"all there"}')"
same "a filled day: told to the phone" "filled tell" "$(verdict '{"state":"filled","added":375,"missing":0,"message":"filled"}')"
same "still short by more than a quiet minute: warned" "short warn" "$(verdict '{"state":"short","added":300,"missing":75,"message":"75 missing"}')"
same "short by a quiet minute after a fill: told" "short tell" "$(verdict '{"state":"short","added":373,"missing":2,"message":"2 missing"}')"
same "short by a quiet minute, nothing added: said" "short say" "$(verdict '{"state":"short","added":0,"missing":2,"message":"2 missing"}')"
same "a holiday: said" "closed say" "$(verdict '{"state":"closed","added":0,"missing":0,"message":"not a trading day"}')"
same "no answer it can read: warned" "error warn" "$(verdict 'not json')"

echo "Step 4c against stubbed API answers"
run_live_bars() {  # dry_run answers... -> what was said, warned and told
  (
    DRY_RUN="$1"; shift
    PLAN_UNDERLYINGS="NIFTY,SENSEX,CRUDEOIL"
    ANSWERS=("$@")
    OUT="$(mktemp)"; ASKED="$(mktemp)"; echo 0 >"$ASKED"   # a file: api_post runs in a subshell
    say() { echo "say: $*" >>"$OUT"; }
    warn() { echo "warn: $*" >>"$OUT"; }
    notify() { echo "notify: $2" >>"$OUT"; }
    api_post() {
      echo "post: $1 $2" >>"$OUT"
      local n answer; n="$(cat "$ASKED")"; echo $((n + 1)) >"$ASKED"
      answer="${ANSWERS[$n]:-}"
      [ "$answer" = refused ] && { printf '{"message":"forbidden"}'; return 1; }
      printf '%s' "$answer"
    }
    eval "$(sed -n '/^# >>> live-bars/,/^# <<< live-bars/p' scripts/market-open.sh)"
    check_live_bars
    cat "$OUT"; rm -f "$OUT" "$ASKED"
  )
}
WHOLE='{"state":"whole","added":0,"missing":0,"message":"NSE:NIFTY50-INDEX 2026-12-01: all 375 minutes are in the live bar store."}'
FILLED='{"state":"filled","added":375,"missing":0,"source":"dhan","message":"BSE:SENSEX-INDEX 2026-12-01: 0 of 375 minutes were in the live bar store; added 375 from the stored dhan candles."}'
SHORT='{"state":"short","added":0,"missing":375,"message":"NSE:NIFTY50-INDEX 2026-12-01: 0 of 375 minutes were in the live bar store; no candles to add them from; 375 still missing."}'

out="$(run_live_bars 0 "$WHOLE" "$FILLED")"
check "asks for NIFTY 50 and SENSEX, not crude" "$(test "$(grep -c '^post: /api/LiveData/bars/fill-day' <<<"$out")" = 2; echo $?)"
check "with the spot's symbol and no dry run" "$(grep -q '^post: /api/LiveData/bars/fill-day {"symbol":"NSE:NIFTY50-INDEX","dryRun":false}$' <<<"$out"; echo $?)"
check "a whole day is one log line, no phone" "$(grep -q '^say:   live bar store: NSE:NIFTY50-INDEX 2026-12-01: all 375' <<<"$out" && ! grep -q '^notify: .*NIFTY50' <<<"$out"; echo $?)"
check "a filled day goes to the phone" "$(grep -q '^notify: Live bar store: BSE:SENSEX-INDEX 2026-12-01: 0 of 375 minutes were in the live bar store; added 375 from the stored dhan candles.$' <<<"$out"; echo $?)"

out="$(run_live_bars 0 "$SHORT" refused)"
check "a day still short is warned and told" "$(grep -q '^warn: live bar store: NSE:NIFTY50-INDEX 2026-12-01: 0 of 375' <<<"$out" && grep -q '^notify: Live bar store (short): .*The runs may read the wrong yesterday.$' <<<"$out"; echo $?)"
check "a refused call is warned, and the next spot still asked" "$(grep -q "^warn: live bar store: could not check BSE:SENSEX-INDEX's last trading day" <<<"$out"; echo $?)"

out="$(run_live_bars 1 "$FILLED" "$FILLED")"
check "a dry run asks with dryRun true" "$(grep -q '"dryRun":true}$' <<<"$out" && ! grep -q '"dryRun":false' <<<"$out"; echo $?)"
check "and tells the phone nothing" "$(! grep -q '^notify:' <<<"$out"; echo $?)"

echo "The day's feed"
TMP="$(mktemp -d)"
(
  export XDG_STATE_HOME="$TMP/state" DESK_DAY_FEED_FILE="$TMP/day-feed" LOG="$TMP/desk.log"
  # shellcheck source=scripts/lib/desk-common.sh
  . scripts/lib/desk-common.sh
  FAILS=0
  check "nothing written today: no answer" "$(! day_feed_get >/dev/null; echo $?)"
  day_feed_set dhan
  same "the morning's choice" "dhan" "$(day_feed_get)"
  day_feed_set angel
  same "a later switch replaces it" "angel" "$(day_feed_get)"
  printf '2026-12-01 fyers\n' >"$DESK_DAY_FEED_FILE"
  check "another day's line is no answer" "$(! day_feed_get >/dev/null; echo $?)"
  exit "$FAILS"
)
FAILS=$((FAILS + $?))
rm -rf "$TMP"

if [ "$FAILS" = 0 ]; then echo "all passed"; else echo "$FAILS failed"; exit 1; fi
