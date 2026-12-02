#!/usr/bin/env bash
# shellcheck disable=SC2034,SC2319  # variables are read by the functions under test; "$(cond; echo $?)" is how check() takes a result
# The morning's FYERS gate (scripts/market-open.sh, step 4): when Dhan is the
# day's feed the strategies must not wait for the FYERS sign-in; when it is not,
# they must. The gate's functions are loaded from the script itself, between its
# ">>> fyers-gate" and "<<< fyers-gate" markers, with the API, the clock and the
# notifications replaced by stubs. Run: bash scripts/tests/market-open-fyers-gate.test.sh
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1

FAILS=0
check() {  # description, condition result (0 = pass)
  if [ "$2" = 0 ]; then echo "  ok   $1"; else echo "  FAIL $1"; FAILS=$((FAILS + 1)); fi
}

run_case() {  # name, dhan_primary, connected_after_sleeps (-1 = never, 0 = already), clock HHMM,
              # [dhan_ok_after_sleeps (-1 = never, the default)], [dhan_failed_today (0/1)],
              # [the calendar: trading (the default) | unknown], [feed verdict: fail (the default) | pass],
              # [dropped: step 6 dropped the Dhan feed first (dhan_feed_failed)]
  (
    OUT="$(mktemp)"
    trap 'cat "$OUT"' EXIT   # fail() exits the case; its lines must still reach the checks
    SLEEPS=0
    CONNECT_AFTER="$3"
    FAKE_HHMM="$4"
    DHAN_OK_AFTER="${5:--1}"
    DHAN_FAILED_TODAY="${6:-0}"
    DAY_STATE="${7:-trading}"
    DAY_WHY="No NSE holiday calendar is loaded for 2026"
    FEED_VERDICT_STUB="${8:-fail}"
    FEED_JUDGE_AT=091630
    feed_report() { echo "feed_report" >>"$OUT"; echo "$FEED_VERDICT_STUB"; }
    probably_holiday() { echo "holiday: $1" >>"$OUT"; exit 0; }
    DHAN_PRIMARY="$2"
    dhan_state() {
      if [ "$DHAN_OK_AFTER" -ge 0 ] && [ "$SLEEPS" -ge "$DHAN_OK_AFTER" ]; then echo "ok|20.0|09:30"; else echo "no|not signed in"; fi
    }
    start_dhan_primary() { echo "start_dhan_primary" >>"$OUT"; DHAN_PRIMARY=1; }
    LOGIN_WAIT_UNTIL=1430
    CONSOLE=http://console
    IS_MAC=false
    say() { echo "say: $*" >>"$OUT"; }
    warn() { echo "warn: $*" >>"$OUT"; }
    notify() { echo "notify: $2" >>"$OUT"; }
    fail() { echo "fail: $*" >>"$OUT"; exit 3; }
    api_post() { echo "api_post $1" >>"$OUT"; echo '{"connected":false}'; }
    api_get() {
      if [ "$CONNECT_AFTER" -ge 0 ] && [ "$SLEEPS" -ge "$CONNECT_AFTER" ]; then
        echo '{"isAuthenticated":true}'
      else
        echo '{"isAuthenticated":false}'
      fi
    }
    sleep() { SLEEPS=$((SLEEPS + 1)); echo "sleep" >>"$OUT"; [ "$SLEEPS" -lt 50 ] || { echo "runaway" >>"$OUT"; exit 4; }; }
    date() {
      case "${1:-}" in
        +%H%M) echo "$FAKE_HHMM" ;;
        +%H%M%S) echo "${FAKE_HHMM}00" ;;
        +%s) echo 1000 ;;
        *) echo "09:20" ;;
      esac
    }
    eval "$(sed -n '/^# >>> fyers-gate/,/^# <<< fyers-gate/p' scripts/market-open.sh)"
    if [ "${9:-}" = dropped ]; then dhan_feed_failed; fi
    fyers_gate "$DHAN_PRIMARY"
    echo "exit: $?" >>"$OUT"
    echo "failed today: $DHAN_FAILED_TODAY" >>"$OUT"
  )
}

echo "Dhan is the feed, FYERS not signed in, never signs in:"
out="$(run_case dhan 1 -1 0900)"
check "carries on without waiting" "$(grep -q 'exit: 0' <<<"$out"; echo $?)"
check "does not sleep" "$(! grep -q '^sleep' <<<"$out"; echo $?)"
check "says why" "$(grep -q 'not waiting for FYERS: Dhan is today' <<<"$out"; echo $?)"
check "still asks for the sign-in" "$(grep -q 'notify: FYERS is not signed in' <<<"$out"; echo $?)"
check "tried the refresh first" "$(grep -q 'api_post /api/auth/refresh-token' <<<"$out"; echo $?)"

echo "Angel One is the feed (MARKET_OPEN_FEED=angel), FYERS not signed in, never signs in:"
out="$(LIVE_FEED=angel run_case angel 0 -1 0900)"
check "carries on without waiting" "$(grep -q 'exit: 0' <<<"$out"; echo $?)"
check "does not sleep" "$(! grep -q '^sleep' <<<"$out"; echo $?)"
check "says why" "$(grep -q 'not waiting for FYERS: Angel One is today' <<<"$out"; echo $?)"
check "still asks for the sign-in" "$(grep -q 'notify: FYERS is not signed in. Strategies start on Angel One' <<<"$out"; echo $?)"

echo "FYERS is the feed (MARKET_OPEN_FEED=fyers): the gate still waits for the sign-in:"
out="$(LIVE_FEED=fyers run_case fyers 0 2 0905)"
check "waits for it" "$(grep -q '^sleep' <<<"$out"; echo $?)"
check "and carries on once signed in" "$(grep -q 'exit: 0' <<<"$out"; echo $?)"

echo "FYERS is the feed (no Dhan), sign-in arrives after two polls:"
out="$(run_case fyers 0 2 0905)"
check "waits for the sign-in" "$(test "$(grep -c '^sleep' <<<"$out")" = 2; echo $?)"
check "then carries on" "$(grep -q 'signed in at' <<<"$out" && grep -q 'exit: 0' <<<"$out"; echo $?)"

echo "FYERS already signed in:"
out="$(run_case already 0 0 0900)"
check "no refresh, no wait" "$(grep -q 'already valid' <<<"$out" && ! grep -q 'api_post' <<<"$out" && ! grep -q '^sleep' <<<"$out"; echo $?)"

echo "FYERS is the feed and nobody signs in by 14:30:"
out="$(run_case late 0 -1 1430)"
check "fails the run" "$(grep -q 'fail: no FYERS or Dhan sign-in by 1430' <<<"$out"; echo $?)"

echo "Dhan went silent after the open (step 6) and FYERS is not signed in:"
out="$(run_case fallback 0 1 0930)"
check "waits for FYERS before its feed starts" "$(grep -q '^sleep' <<<"$out" && grep -q 'signed in at' <<<"$out"; echo $?)"

echo "FYERS is the feed, but Dhan signs in during the wait (23 Sep: Dhan at 10:36):"
out="$(run_case lateDhan 0 -1 0930 2)"
check "ends the wait on Dhan" "$(grep -q 'Dhan came up' <<<"$out" && grep -q 'exit: 0' <<<"$out"; echo $?)"
check "starts Dhan as the feed" "$(grep -q '^start_dhan_primary' <<<"$out"; echo $?)"
check "tells the owner" "$(grep -q 'notify: Dhan signed in at' <<<"$out"; echo $?)"

echo "Dhan was dropped after the open for delivering nothing, and is still 'signed in':"
out="$(run_case silentDhan 0 1 0930 0 1)"
check "does not hand the day back to Dhan" "$(! grep -q 'start_dhan_primary' <<<"$out"; echo $?)"
check "waits for FYERS instead" "$(grep -q 'signed in at' <<<"$out"; echo $?)"

echo "Step 6: no Dhan token at the feed check, FYERS not signed in, and a later code is accepted (the 09:19 case):"
out="$(run_case noToken 1 -1 0918 2 0 trading fail dropped)"
check "says Dhan has no token" "$(grep -q 'notify: Dhan has no token after the open' <<<"$out"; echo $?)"
check "does not write Dhan off for the day" "$(grep -q 'failed today: 0' <<<"$out"; echo $?)"
check "ends the wait on Dhan" "$(grep -q 'Dhan came up' <<<"$out" && grep -q 'exit: 0' <<<"$out"; echo $?)"
check "starts Dhan as the feed again" "$(grep -q '^start_dhan_primary' <<<"$out"; echo $?)"

echo "Step 6: Dhan signed in but silent at the feed check, FYERS signs in:"
out="$(run_case silentAtCheck 1 1 0918 0 0 trading fail dropped)"
check "writes Dhan off for the day" "$(grep -q 'failed today: 1' <<<"$out"; echo $?)"
check "says it switched" "$(grep -q 'notify: Dhan feed delivered no prices' <<<"$out"; echo $?)"
check "does not hand the day back to Dhan" "$(! grep -q 'start_dhan_primary' <<<"$out"; echo $?)"
check "waits for FYERS instead" "$(grep -q 'signed in at' <<<"$out"; echo $?)"

echo "The calendar cannot vouch for today, nobody signs in, nothing priced after the open:"
out="$(run_case unknownDay 0 -1 0917 -1 0 unknown fail)"
check "stops as a probable holiday" "$(grep -q 'holiday: no FYERS or Dhan sign-in and no price since the 09:15 open' <<<"$out"; echo $?)"
check "without waiting for the sign-in until 14:30" "$(! grep -q 'fail:' <<<"$out" && ! grep -q '^sleep' <<<"$out"; echo $?)"

echo "The same, before 09:16:30 — the open's grace — and FYERS signs in at 09:05:"
out="$(run_case unknownEarly 0 1 0905 -1 0 unknown fail)"
check "keeps waiting, then carries on" "$(! grep -q 'holiday:' <<<"$out" && grep -q 'signed in at' <<<"$out"; echo $?)"
check "does not even look at the feed yet" "$(! grep -q 'feed_report' <<<"$out"; echo $?)"

echo "The calendar cannot vouch for today, but prices are arriving:"
out="$(run_case unknownPriced 0 2 0930 -1 0 unknown pass)"
check "keeps waiting for the sign-in" "$(! grep -q 'holiday:' <<<"$out" && grep -q 'signed in at' <<<"$out"; echo $?)"

echo "A known trading day never asks the feed while it waits:"
out="$(run_case knownDay 0 2 0930)"
check "no feed check, no holiday" "$(! grep -q 'feed_report' <<<"$out" && ! grep -q 'holiday:' <<<"$out"; echo $?)"

# --- Step 6: the backups after the open, in the owner's order (2 Dec 2026) ---
# Dhan once more, then Angel One, and FYERS last; never a wait for FYERS while
# Dhan's token is valid. dhan_backup and angel_backup come from the same block,
# called as step 6 calls them; the feed checks hand out the verdicts given.
run_step6() {  # name, dhan_token (1 = valid), verdicts in turn ("fail pass"), connected_after_sleeps (-1 never),
               # [live feed: fyers (the default) | angel], [dhan_primary: 1 (the default) | 0]
  (
    OUT="$(mktemp)"
    trap 'cat "$OUT"' EXIT
    SLEEPS=0
    DHAN_TOKEN="$2"
    read -ra VERDICTS <<<"$3"
    CONNECT_AFTER="$4"
    LIVE_FEED="${5:-fyers}"
    DHAN_PRIMARY="${6:-1}"
    DHAN_FAILED_TODAY=0
    DAY_STATE=trading
    FEED_JUDGE_AT=091630
    LOGIN_WAIT_UNTIL=1430
    CONSOLE=http://console
    IS_MAC=false
    CHECKS=0
    dhan_state() { if [ "$DHAN_TOKEN" = 1 ]; then echo "ok|9.0|18:45"; else echo "no|not signed in"; fi; }
    start_dhan_primary() { echo "start_dhan_primary" >>"$OUT"; DHAN_PRIMARY=1; }
    start_daemon() { echo "start: $1" >>"$OUT"; }
    stop_daemon() { echo "stop: $1" >>"$OUT"; }
    start_fyers_feed() { echo "start: FYERS feed" >>"$OUT"; }
    check_feed() { FEED_VERDICT="${VERDICTS[$CHECKS]:-fail}"; CHECKS=$((CHECKS + 1)); echo "check $1-> $FEED_VERDICT" >>"$OUT"; }
    feed_report() { echo fail; }
    probably_holiday() { echo "holiday: $1" >>"$OUT"; exit 0; }
    say() { echo "say: $*" >>"$OUT"; }
    warn() { echo "warn: $*" >>"$OUT"; }
    notify() { echo "notify: $2" >>"$OUT"; }
    fail() { echo "fail: $*" >>"$OUT"; exit 3; }
    api_post() { echo "api_post $1" >>"$OUT"; echo '{"connected":false}'; }
    api_get() {
      if [ "$CONNECT_AFTER" -ge 0 ] && [ "$SLEEPS" -ge "$CONNECT_AFTER" ]; then
        echo '{"isAuthenticated":true}'
      else
        echo '{"isAuthenticated":false}'
      fi
    }
    sleep() { SLEEPS=$((SLEEPS + 1)); echo "sleep" >>"$OUT"; [ "$SLEEPS" -lt 50 ] || { echo "runaway" >>"$OUT"; exit 4; }; }
    date() {
      case "${1:-}" in
        +%H%M) echo 0918 ;;
        +%H%M%S) echo 091800 ;;
        +%s) echo 1000 ;;
        *) echo "09:20" ;;
      esac
    }
    eval "$(sed -n '/^# >>> fyers-gate/,/^# <<< fyers-gate/p' scripts/market-open.sh)"
    NO_PRICES_GO_ON=0
    FEED_VERDICT=fail
    if [ "$FEED_VERDICT" = fail ] && [ "$DHAN_PRIMARY" = 1 ]; then dhan_backup; fi
    if [ "$FEED_VERDICT" = fail ] && [ "$DHAN_PRIMARY" != 1 ] && [ "$LIVE_FEED" = angel ]; then angel_backup; fi
    echo "end: verdict=$FEED_VERDICT go_on=$NO_PRICES_GO_ON primary=$DHAN_PRIMARY feed=$LIVE_FEED failed_today=$DHAN_FAILED_TODAY" >>"$OUT"
  )
}

echo "Step 6: Dhan silent at the check, and a restart brings its prices (2 Dec: the stamps had turned to UTC):"
out="$(run_step6 restartHelps 1 "pass" -1)"
check "restarts the Dhan feed once" "$(grep -q 'restarting it once' <<<"$out" && grep -q 'stop: Dhan feed' <<<"$out" && grep -q 'start: Dhan feed' <<<"$out"; echo $?)"
check "and stays on Dhan" "$(grep -q 'end: verdict=pass go_on=0 primary=1' <<<"$out" && ! grep -q 'Angel One feed' <<<"$out"; echo $?)"
check "never asks for FYERS" "$(! grep -q 'waiting for the FYERS sign-in' <<<"$out" && ! grep -q 'refresh-token' <<<"$out"; echo $?)"

echo "Step 6: Dhan still silent after the restart, Angel One prices:"
out="$(run_step6 toAngel 1 "fail pass" -1)"
check "then starts Angel One" "$(grep -q 'start: Angel One feed' <<<"$out" && grep -q 'check (Angel One) -> pass' <<<"$out"; echo $?)"
check "Angel One is the day's feed" "$(grep -q 'end: verdict=pass go_on=0 primary=0 feed=angel failed_today=1' <<<"$out"; echo $?)"
check "says so" "$(grep -q 'notify: Dhan feed delivered no prices after the open. Switched to Angel One' <<<"$out"; echo $?)"
check "never waits for FYERS" "$(! grep -q 'waiting for the FYERS sign-in' <<<"$out" && ! grep -q 'start: FYERS feed' <<<"$out"; echo $?)"

echo "Step 6: Dhan and Angel One silent, FYERS not signed in, Dhan's token valid:"
out="$(run_step6 noWait 1 "fail fail fail" -1)"
check "does not wait for FYERS" "$(! grep -q 'waiting for the FYERS sign-in' <<<"$out" && ! grep -q 'start: FYERS feed' <<<"$out"; echo $?)"
check "puts Dhan's feed back on and goes on" "$(grep -q 'end: verdict=fail go_on=1 primary=1' <<<"$out"; echo $?)"
check "tells the owner it did not wait" "$(grep -q 'notify: No prices from Dhan or Angel One after the open, and FYERS is not signed in. Not waiting' <<<"$out"; echo $?)"
check "a bounded number of sleeps" "$(test "$(grep -c '^sleep' <<<"$out")" = 3; echo $?)"

echo "Step 6: Dhan and Angel One silent, FYERS already signed in:"
out="$(run_step6 fyersReady 1 "fail fail pass" 0)"
check "FYERS is the last feed" "$(grep -q 'start: FYERS feed' <<<"$out" && grep -q 'end: verdict=pass go_on=0 primary=0 feed=fyers' <<<"$out"; echo $?)"

echo "Step 6: Dhan has no token, Angel One silent, FYERS signs in during the wait:"
out="$(run_step6 noToken 0 "fail pass" 3)"
check "no restart of a Dhan without a token" "$(! grep -q 'restarting it once' <<<"$out"; echo $?)"
check "Angel One first" "$(grep -q 'start: Angel One feed' <<<"$out"; echo $?)"
check "then waits for FYERS (nothing else is left)" "$(grep -q 'waiting for the FYERS sign-in' <<<"$out" && grep -q 'signed in at' <<<"$out"; echo $?)"
check "and FYERS feeds the day" "$(grep -q 'start: FYERS feed' <<<"$out" && grep -q 'end: verdict=pass go_on=0 primary=0 feed=fyers' <<<"$out"; echo $?)"

echo "Step 6: Angel One was the day's feed (Dhan never up), silent, FYERS not signed in, but Dhan's token is now valid:"
out="$(run_step6 angelDay 1 "fail" -1 angel 0)"
check "goes to Dhan instead of waiting for FYERS" "$(! grep -q 'waiting for the FYERS sign-in' <<<"$out" && grep -q 'start: Dhan feed' <<<"$out" && grep -q 'go_on=1 primary=1' <<<"$out"; echo $?)"

if [ "$FAILS" = 0 ]; then echo "all passed"; else echo "$FAILS failed"; exit 1; fi
