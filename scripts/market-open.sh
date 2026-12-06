#!/usr/bin/env bash
# Brings the platform up for a trading day, unattended.
#
# Run by launchd before the 09:15 IST open (see scripts/install-market-open.sh).
# Everything it does is paper: this platform has no order-placement path at all
# — the only run modes are LivePaper and OfflineReplay — so an unattended start
# risks no money, only a wasted morning.
#
# It writes one report per day to logs/market-open-YYYY-MM-DD.log and prints the
# same lines, so the overnight result is readable in one place.
#
# Usage: ./scripts/market-open.sh [--dry-run] [--redeploy-only]
#   --dry-run        say what would be done; start, stop and restart nothing
#   --redeploy-only  the plan and the tally only: no API restart, no feed
#                    stopped or started. For a morning job that was
#                    interrupted after the feeds were up; plan lines already
#                    running are left alone, as always.
#
# The desk (scripts/desk.sh) runs this once a day and records it in a marker
# file (daily_job in lib/desk-common.sh); a run by hand leaves no marker.

set -uo pipefail
cd "$(dirname "$0")/.." || exit 1
REPO_ROOT="$PWD"
LOG="$REPO_ROOT/logs/market-open-$(date +%F).log"
. scripts/lib/desk-common.sh

DRY_RUN=0
REDEPLOY_ONLY=0
# Unknown arguments are refused: a mistyped --dry-run used to run the whole
# live morning.
for arg in "$@"; do
  case "$arg" in
    --dry-run) DRY_RUN=1 ;;
    --redeploy-only) REDEPLOY_ONLY=1 ;;
    *) echo "usage: scripts/market-open.sh [--dry-run] [--redeploy-only]" >&2; exit 2 ;;
  esac
done
# The pid and, on the way out, the outcome go into the day's marker when the
# desk started this run (DESK_JOB_MARKER).
[ "$DRY_RUN" = 1 ] || job_marker_attach

# Space-separated: the underlyings the feed and the chain poller cover. The
# chain poller covers the same set (CHAIN_UNDERLYINGS, set for the API by the
# library). Commodities are not in here: the chain poller does not follow them.
UNDERLYINGS="${MARKET_OPEN_UNDERLYINGS:-BANKNIFTY NIFTY SENSEX}"
CHAIN_UNDERLYINGS="$(printf '%s' "$UNDERLYINGS" | tr ' ' ',')"
export CHAIN_UNDERLYINGS

# The morning's plan: what to run, on what, at how many lots, and — where it
# should differ from the default — that strategy's own leg target in premium
# points.
#
#   Strategy  UNDERLYING[,UNDERLYING...]  lots  [legTargetPoints]
#
# It lives in config/morning-plan.txt (overridable with MARKET_OPEN_PLAN_FILE, or
# MARKET_OPEN_PLAN for the lines themselves).
#
# The fourth column matters: the 20-point default leg target was written for
# Ghost, which buys a single option. A straddle's legs and a crude option's
# premium are not the same animal, so a strategy that wants a different number
# says so here rather than inheriting one that happens to be there. An empty
# fourth column means "no leg target at all" — write `-` for that, and leave it
# off to take the default.
#
# Every account in MARKET_OPEN_ACCOUNTS gets the whole plan, so the number of
# runners started is accounts x lines x underlyings. Each runner is its own
# Python process; the API refuses to go past StrategyRunner:MaxConcurrentProcesses.
PLAN_FILE="${MARKET_OPEN_PLAN_FILE:-$REPO_ROOT/config/morning-plan.txt}"
if [ -z "${MARKET_OPEN_PLAN:-}" ] && [ -f "$PLAN_FILE" ]; then
  # The plan and its accounts come from one file, which Sentinel also reads to
  # check afterwards that everything asked for is actually running.
  PLAN="$(grep -v '^[[:space:]]*#' "$PLAN_FILE" | grep -v '^[[:space:]]*$' | grep -vi '^[[:space:]]*accounts:')"
  PLAN_ACCOUNTS="$(grep -i '^[[:space:]]*accounts:' "$PLAN_FILE" | head -1 | cut -d: -f2-)"
else
  PLAN="${MARKET_OPEN_PLAN:-}"
  PLAN_ACCOUNTS=""
fi
# A missing plan is a morning with no runs. That is said on the phone, not
# left as one line in desk.log for the evening.
if [ -z "$PLAN" ]; then
  echo "market-open: no plan — $PLAN_FILE is missing or empty and MARKET_OPEN_PLAN is unset" >&2
  notify "AlgoTrading" "Morning run FAILED: no plan ($PLAN_FILE is missing or empty). Nothing was started."
  exit 1
fi

# Platform user names whose accounts the plan is deployed into. The script signs
# in as the admin and names the owner on each start, so no trader's password is
# held anywhere. A name that does not exist is reported and the rest still run.
# No accounts at all is refused rather than quietly read as "admin only".
ACCOUNTS="${MARKET_OPEN_ACCOUNTS:-$PLAN_ACCOUNTS}"
if [ -z "$(printf '%s' "$ACCOUNTS" | tr -d '[:space:]')" ]; then
  echo "market-open: the plan names no accounts — add an 'accounts:' line to $PLAN_FILE" >&2
  notify "AlgoTrading" "Morning run FAILED: the plan names no accounts. Nothing was started."
  exit 1
fi

# Lots for a plan line that leaves them out.
LOTS_DEFAULT="${MARKET_OPEN_LOTS:-2}"
# Risk rules every run is deployed with. Per leg, in premium points from its
# own entry: the risk guard closes that leg alone once it has made
# LEG_TARGET_PTS (and, if set, once it has lost LEG_STOP_PTS). Nothing at the
# day level unless DAY_TARGET / DAY_STOP_LOSS (rupees on the day's total P&L)
# are given. The owner's brief for Ghost (2026-09-09): "target = entry + 20
# points, leave the stop-loss empty". Rules can still be edited on a live run.
LEG_TARGET_PTS="${MARKET_OPEN_LEG_TARGET_PTS:-20}"
LEG_STOP_PTS="${MARKET_OPEN_LEG_STOP_PTS:-}"
DAY_TARGET="${MARKET_OPEN_DAY_TARGET:-}"
DAY_STOP_LOSS="${MARKET_OPEN_DAY_STOP_LOSS:-}"

# >>> plan-line (also loaded by scripts/tests/market-open-plan.test.sh and market-open-gates.test.sh)
# One plan line, read for one account:
#   Strategy  UNDERLYING[,UNDERLYING...]  lots  [legTargetPoints | -]  [@account[,account]]  [key=value ...]
# Prints "NAME SYMBOLS LOTS TARGET SETTINGS" when the line applies to the account,
# and nothing when it does not (a comment, a blank, or an @-list without it).
# SETTINGS is the line's key=value fields joined by ";" ("-" for none): the
# strategy's own parameters for this run (timeframe=60m, day_filters=off).
parse_plan_line() {  # line account default_lots default_target
  local name symbols lots rest field target="" only="" settings=""
  read -r name symbols lots rest <<<"$1"
  [ -n "${name:-}" ] || return 0
  case "$name" in \#*) return 0 ;; esac
  for field in ${rest:-}; do
    case "$field" in
      @*) only="${field#@}" ;;
      *=*) settings="${settings:+$settings;}$field" ;;
      *) target="$field" ;;
    esac
  done
  if [ -n "$only" ] && ! grep -qF ",$(printf '%s' "$2" | tr '[:upper:]' '[:lower:]')," \
      < <(printf ',%s,' "$only" | tr '[:upper:]' '[:lower:]'); then
    return 0
  fi
  echo "$name ${symbols:-} ${lots:-$3} ${target:-$4} ${settings:--}"
}

# Every planned run, in the order the job starts them, one per line:
#   account|strategy|underlying|lots|target|settings
# Interleaved: each strategy on each underlying is started for every account
# before the next one. Account after account, the second account's copy of a
# run started 30-40 s after the first's (27 Sep audit): one signal, two books,
# two different entries.
plan_runs() {  # accounts default_lots default_target, the plan's lines on stdin
  local accounts="$1" line account parsed rows name symbols u
  while IFS= read -r line; do
    rows=""
    for account in $accounts; do
      parsed="$(parse_plan_line "$line" "$account" "$2" "$3")"
      [ -n "$parsed" ] && rows="$rows$account $parsed"$'\n'
    done
    [ -n "$rows" ] || continue
    read -r _ name symbols _ <<<"$rows"
    for u in $(printf '%s' "$symbols" | tr ',' ' '); do
      printf '%s' "$rows" | while read -r account name _ lots target settings; do
        [ -n "$account" ] && echo "$account|$name|$u|$lots|$target|${settings:--}"
      done
    done
  done
}
# A redeploy limited to some planned runs (MARKET_OPEN_ONLY, "account|strategy|underlying"
# comma-separated, as scripts/session-keeper.sh passes it): exit 0 when the list names
# this run, or when there is no list.
only_selected() {  # "account|strategy|underlying"
  [ -n "${MARKET_OPEN_ONLY:-}" ] || return 0
  grep -qxF "$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')" \
    < <(printf '%s\n' "$MARKET_OPEN_ONLY" | tr ',' '\n' | tr '[:upper:]' '[:lower:]')
}
# <<< plan-line

# Every underlying the plan trades, comma-separated: the spots the feed check
# (step 6) requires to be priced since the open.
PLAN_UNDERLYINGS="$(plan_runs "$ACCOUNTS" "$LOTS_DEFAULT" "$LEG_TARGET_PTS" <<<"$PLAN" | cut -d'|' -f3 | awk '!seen[$0]++' | paste -sd, -)"
# Seconds between two starts in the plan step.
START_GAP="${MARKET_OPEN_START_GAP:-1}"

# Clock time (HHMM, IST) to stop waiting for the morning FYERS sign-in.
#
# Late in the session rather than a short window: FYERS expires its token at
# 06:00 sharp and disables refresh to comply with SEBI, so the sign-in cannot
# happen the night before and cannot be automated. The one thing this script
# CAN do is be ready the instant it happens — whether that is 08:50 or 11:30 —
# instead of giving up and leaving the day unrun.
LOGIN_WAIT_UNTIL="${MARKET_OPEN_LOGIN_UNTIL:-1430}"
# Where the operator actually looks. The Vite dev server when it is up, else the
# API, which serves the built console from wwwroot after scripts/go-live.sh.
CONSOLE="${CONSOLE_URL:-}"
if [ -z "$CONSOLE" ]; then
  if curl -sf -o /dev/null http://localhost:5173 2>/dev/null; then CONSOLE=http://localhost:5173; else CONSOLE="$API"; fi
fi

# A failed morning is said on the phone, not only in a log nobody reads until
# the evening: on 11 and 14 Sep "no FYERS sign-in by 1430" was one WARN line.
fail() {
  say "FAILED: $1"
  say "--- stopping here; nothing further was started ---"
  notify "AlgoTrading" "Morning run FAILED: $1"
  exit 1
}

say "=== market-open: $(date '+%A %d %B %Y') ==="
[ "$DRY_RUN" = 1 ] && say "(dry run — nothing will be started)"
[ "$REDEPLOY_ONLY" = 1 ] && say "(redeploy only — the API and the feeds are left as they are; the plan and the tally follow)"

# Weekend sessions are decided by the exchange calendar below.
DOW="$(date +%u)"

# --- 1. credentials ----------------------------------------------------------
load_env || fail ".env is missing or has no ADMIN_USERNAME / ADMIN_PASSWORD."

# The live feed when Dhan is not the day's feed: fyers (a FYERS sign-in by hand
# every morning, 100 symbols) or angel (Angel One signs in by itself with a PIN
# and a TOTP code, 1,000 symbols). MARKET_OPEN_FEED in .env; the owner chose
# Angel on 18 Nov 2026, with FYERS as the backup: a silent Angel after the open
# hands over to FYERS (step 6).
LIVE_FEED="$(printf '%s' "${MARKET_OPEN_FEED:-fyers}" | tr '[:upper:]' '[:lower:]' | tr -d '[:space:]')"
case "$LIVE_FEED" in
  fyers|angel) ;;
  *) warn "MARKET_OPEN_FEED='$LIVE_FEED' is neither fyers nor angel — FYERS is the feed"; LIVE_FEED=fyers ;;
esac

# --- 1b. not a second time under live runs ------------------------------------
# This job restarts the API and the feeds. At 08:45 nothing is running; once
# the session is under way, a second run would restart them under the day's
# runners, the failure of 22 and 24 Sep. It is exactly what a short morning
# tally, or a Sentinel incident, tempts someone to do, so it is refused here;
# a missing run is started from Strategies > Live runner instead.
# --redeploy-only restarts nothing, so it is not refused: the plan step leaves
# every run that is already live alone.
if [ "$DRY_RUN" != 1 ] && [ "$REDEPLOY_ONLY" != 1 ] && [ "$((10#$(date +%H%M)))" -ge 915 ] && [ -z "${MARKET_OPEN_FORCE:-}" ]; then
  LIVE_NOW="$(live_runs)"
  if [ "${LIVE_NOW:--1}" -gt 0 ] 2>/dev/null; then
    say "$LIVE_NOW strategy run(s) are live — not running the morning job again under them"
    say "start a missing run from Strategies > Live runner; MARKET_OPEN_FORCE=1 overrides (restarts the API and feeds)"
    notify "AlgoTrading" "Morning job not re-run: $LIVE_NOW runs are live and it would restart the API and feeds under them. Start missing runs from Strategies > Live runner."
    exit 0
  fi
fi

# --- 1c. is the exchange open today? ------------------------------------------
# Ask all three exchange calendars before restarting anything. This includes
# special weekend sessions and MCX-only days. Unknown weekdays retain the
# existing feed-based holiday check; an unverified weekend fails closed.
DAY_STATE=unknown        # trading | unknown; a holiday ends the job here
DAY_WHY=""               # why it is unknown
DAY_ASK_AGAIN=0          # 1 when the API gave no answer: asked again once it is up
ask_trading_day() {
  local schedule="$DESK_STATE_DIR/morning-session-schedule.json" state
  python3 "$REPO_ROOT/scripts/lib/session_schedule.py" --api "$API" --output "$schedule"
  read -r state _ _ _ _ SESSION_OPEN_AT SESSION_FEED_JUDGE_AT SESSION_MASTERS_UNTIL SESSION_LOGIN_UNTIL _ < <(python3 "$REPO_ROOT/scripts/lib/session_schedule.py" --read "$schedule")
  SESSION_SCHEDULE="$schedule"
  case "$state" in
    closed) say "Exchange calendar: NSE, BSE and MCX are closed today. Nothing to start."; exit 0 ;;
    trading) DAY_STATE=trading; DAY_WHY=""; DAY_ASK_AGAIN=0 ;;
    *)
      DAY_STATE=unknown; DAY_WHY="the exchange calendar could not be verified"; DAY_ASK_AGAIN=1
      if [ "$DOW" -ge 6 ]; then
        fail "weekend session is unverified; check the API calendar before starting feeds."
      fi ;;
  esac
  LOGIN_WAIT_UNTIL="${MARKET_OPEN_LOGIN_UNTIL:-$SESSION_LOGIN_UNTIL}"
}

ask_trading_day
if [ "$DAY_STATE" = unknown ]; then
  warn "cannot tell whether today is a trading day ($DAY_WHY) — carrying on; if nothing has priced by the open, this stops as a probable holiday"
fi

# The plan's spots against today's open (scripts/lib/morning_checks.py feed):
# the report, first line pass | partial | fail. Empty when it could not be taken.
feed_report() {
  api_get /api/LiveData/latest/all 2>/dev/null \
    | python3 "$REPO_ROOT/scripts/lib/morning_checks.py" feed --underlyings "$PLAN_UNDERLYINGS" --sessions "$SESSION_SCHEDULE" 2>/dev/null
  return 0
}

# Nothing priced since the open, on a day the calendar cannot vouch for: the
# job stops rather than wait for a sign-in until 14:30. $1 says what was seen.
probably_holiday() {
  say "$1, and the holiday calendar cannot vouch for today ($DAY_WHY) — probably a holiday"
  say "--- stopping here; nothing further is started. If the market is open: sign in, then run scripts/market-open.sh by hand ---"
  notify "AlgoTrading" "Probably a holiday: $1, and the holiday calendar cannot vouch for today ($DAY_WHY). The morning job stopped without waiting for FYERS. If the market is open, sign in and run scripts/market-open.sh by hand."
  exit 0
}
# 09:15 and a 90 s grace for every spot's first print after the open (HHMMSS).
FEED_JUDGE_AT="${MARKET_OPEN_FEED_JUDGE_AT:-${SESSION_FEED_JUDGE_AT:-091630}}"

# --- 2. infrastructure -------------------------------------------------------
if [ "$DRY_RUN" = 1 ]; then
  # A dry run starts nothing, and that includes the API: on 23 Sep five dry
  # runs restarted it five times in ten minutes.
  say "dry run: would start infra, rebuild the console and restart the API"
elif [ "$REDEPLOY_ONLY" = 1 ]; then
  say "redeploy only: infra, the console and the API are left as they are"
else
say "starting infra (TimescaleDB, Redis) ..."
docker compose up -d --wait timescaledb redis >>"$LOG" 2>&1 \
  || fail "docker compose could not start the database or Redis."
say "  infra up"

# --- 3. the API --------------------------------------------------------------
# Restarted rather than reused, so today's CHAIN_UNDERLYINGS reach the poller
# it spawns and today's console bundle is what the domain serves. The checkout
# is the deployed commit (desk.sh deploys only on a quiet desk), so this builds
# nothing new. When that build fails all the same, api_restart keeps the API
# that is running (exit 2) and the morning goes on with it: the old API serves
# the day, where a restart into a broken build used to cost it (2 Nov review, F1).
# >>> api-restart (also loaded by scripts/tests/desk-deploy.test.sh)
web_build || true
api_rc=0
api_restart || api_rc=$?
case "$api_rc" in
  0) ;;
  2) say "  the API build failed, so the API already running was kept — the morning goes on with it (with the chain list and settings it was started with)" ;;
  *) fail "the API did not come up." ;;
esac
# <<< api-restart
fi

# Proves the credentials work now; every later call re-mints through
# auth_token() rather than carrying this one. The admin JWT lives 60 minutes
# and the sign-in wait below can run past 14:30 — see desk-common.sh.
auth_token >/dev/null || fail "could not sign in to the API as $ADMIN_USERNAME."

# --- 3b. the calendar again, when step 1c got no answer -----------------------
# The API was down at 1c (or answered with an error): the restarted one is
# asked, so a holiday is still caught before any feed or strategy starts.
if [ "$DAY_ASK_AGAIN" = 1 ]; then
  ask_trading_day
  FEED_JUDGE_AT="${MARKET_OPEN_FEED_JUDGE_AT:-${SESSION_FEED_JUDGE_AT:-091630}}"
  if [ "$DAY_STATE" = trading ]; then say "the calendar says today is a trading day"; fi
fi

# --- 3b2. the instrument master ------------------------------------------------
# A new weekly series (NIFTY's every week, SENSEX's every week) reaches the
# platform only through FYERS's symbol masters, and until 15 Oct they were
# refreshed by hand from the console. The last refresh had been on 9 Sep: on
# 14 Oct NIFTY ran on the monthly contract and the Dhan chain recorder logged
# "the platform has no contracts for this expiry" all day. So every trading
# morning, before today's contracts are mapped to Dhan ids (3c). A refresh
# that fails or runs long is a warning, never a reason to hold the open:
# yesterday's master still trades. scripts/lib/morning_checks.py reads it.
# >>> masters-refresh (also loaded by scripts/tests/market-open-masters.test.sh)
MASTERS_WAIT_SECONDS="${MARKET_OPEN_MASTERS_WAIT:-300}"
MASTERS_WAIT_UNTIL="${MARKET_OPEN_MASTERS_UNTIL:-${SESSION_MASTERS_UNTIL:-0912}}"

refresh_masters() {
  local since out report verdict waited=0 line
  since="$(date -u '+%Y-%m-%dT%H:%M:%SZ')"
  say "refreshing the instrument masters from FYERS (a few minutes) ..."
  if ! out="$(api_post /api/Instruments/masters/refresh '{}' 2>/dev/null)"; then
    case "$out" in
      *"already running"*)
        # Started from the console: its result is as good as ours.
        say "  a refresh was already running; waiting for it"
        since="" ;;
      *)
        warn "the instrument masters could not be refreshed ($(printf '%s' "${out:-the API did not answer}" | head -c 160)) — carrying on with the master as it is"
        return 0 ;;
    esac
  fi
  while :; do
    report="$(api_get /api/Instruments/masters 2>/dev/null \
      | python3 "$REPO_ROOT/scripts/lib/morning_checks.py" masters --since "$since" 2>/dev/null)"
    verdict="$(printf '%s\n' "$report" | sed -n 1p)"
    case "$verdict" in done|failed) break ;; esac
    if [ "$waited" -ge "$MASTERS_WAIT_SECONDS" ] || [ "$(date +%H%M)" -ge "$MASTERS_WAIT_UNTIL" ]; then
      warn "the instrument master refresh had not finished after ${waited}s — carrying on; it finishes in the background (Data > Overview > Symbol masters)"
      return 0
    fi
    sleep 10
    waited=$((waited + 10))
  done
  while IFS= read -r line; do
    [ -n "$line" ] || continue
    case "$line" in
      *"refresh failed"*|*"not refreshed"*|*"listed no masters"*) warn "instrument master $line" ;;
      *) say "  $line" ;;
    esac
  done < <(printf '%s\n' "$report" | sed 1d)
}
# <<< masters-refresh

if [ "$REDEPLOY_ONLY" = 1 ]; then
  say "redeploy only: the instrument masters are not refreshed"
elif [ "$DRY_RUN" = 1 ]; then
  say "dry run: would refresh the instrument masters from FYERS and wait up to ${MASTERS_WAIT_SECONDS}s for them"
else
  refresh_masters
fi

start_daemon() {
  label="$1"; path="$2"
  body="${3:-{\}}"
  say "starting $label ..."
  out="$(api_post "$path" "$body" || true)"
  say "  $label: $(printf '%s' "$out" | head -c 160)"
}

stop_daemon() {  # label, path
  out="$(api_post "$2" '{}' 2>/dev/null || true)"
  case "$out" in *'"wasRunning":true'*) say "  $1 from before the open stopped — restarting it on today's token";; esac
}

# --- 3c. Dhan: the day's market data -----------------------------------------
# Dhan is the primary feed when it is signed in: ticks with five-level depth,
# OI and volume for the indices, near futures and at-the-money options, and its
# option chain (OI, IV, greeks) recorded every minute. FYERS stays the backup.
#
# Only ONE live feed runs. Bars and latest quotes are kept per symbol, not per
# vendor, so two feeds on the same contract would build one bar out of two
# vendors' volume counters. When Dhan is up the FYERS feed and its chain poller
# are not started; when Dhan cannot start, they are, exactly as before.
#
# Dhan's token lasts 24 hours from the sign-in (Connectors > Dhan > Connect).
# This runs before the FYERS check, so a missing FYERS sign-in never costs the
# day's data, and when Dhan is up it does not hold the strategies back either
# (step 4).
DHAN_PRIMARY=0
DHAN_WAIT_UNTIL="${MARKET_OPEN_DHAN_UNTIL:-0912}"

# >>> dhan-state (also loaded by scripts/tests/market-open-dhan-plan.test.sh)
# "plan|<reason>" means signed in, or able to sign in, but the data subscription has ended: no
# sign-in or wait can fix that, so the morning goes straight to FYERS (16 Nov 2026: the plan lapsed).
dhan_state() {  # prints "ok|<hours of token left, or ?>|<ends HH:MM>", "plan|<reason>" or "no|<reason>"
  api_get /api/Dhan/status 2>/dev/null | python3 -c '
import json, sys
from datetime import datetime, timedelta, timezone
IST = timezone(timedelta(hours=5, minutes=30))
try:
    d = json.load(sys.stdin)
except Exception:
    print("no|the API did not answer"); sys.exit(0)
if d.get("notSubscribed"):
    print("plan|Dhan says the Data API subscription is not active"); sys.exit(0)
if not d.get("ok"):
    print("no|" + (d.get("error") or "not signed in")); sys.exit(0)
plan = str(d.get("dataPlan") or "").strip()
if plan and plan.lower() != "active":
    print("plan|Dhan data plan is " + plan); sys.exit(0)
validity = str(d.get("dataValidity") or "").strip().split(".")[0]
if validity:
    for fmt in ("%Y-%m-%d %H:%M:%S", "%Y-%m-%d", "%d/%m/%Y %H:%M:%S", "%d/%m/%Y"):
        try:
            ends = datetime.strptime(validity, fmt).replace(tzinfo=IST)
        except Exception:
            continue
        if fmt in ("%Y-%m-%d", "%d/%m/%Y"):
            ends += timedelta(days=1)
        if ends <= datetime.now(timezone.utc):
            print("plan|Dhan data plan ended " + validity); sys.exit(0)
        break
until = None
if d.get("signInExpiresUtc"):
    try:
        until = datetime.fromisoformat(d["signInExpiresUtc"].replace("Z", "+00:00"))
        if until.tzinfo is None: until = until.replace(tzinfo=timezone.utc)
    except Exception:
        until = None
if until is None and d.get("tokenValidity"):
    for fmt in ("%d/%m/%Y %H:%M", "%d/%m/%Y %H:%M:%S", "%Y-%m-%d %H:%M:%S"):
        try:
            until = datetime.strptime(d["tokenValidity"], fmt).replace(tzinfo=IST); break
        except Exception:
            pass
if until is None:
    print("ok|?")
else:
    print("ok|%.1f|%s" % ((until - datetime.now(timezone.utc)).total_seconds() / 3600, until.astimezone(IST).strftime("%H:%M")))
' 2>/dev/null || echo "no|could not read the answer"
}
# <<< dhan-state

start_dhan_primary() {  # makes Dhan the day's feed: today's ids, a fresh feed, the chain recorder
  # Today's contracts (a new weekly expiry, new strikes) get their Dhan ids.
  say "  mapping today's instruments to Dhan ids (about a minute) ..."
  IMPORT="$(API_MAX_TIME=240 api_post /api/Dhan/instruments/import '{}' 2>/dev/null || true)"
  say "  $(printf '%s' "$IMPORT" | head -c 200)"

  stop_daemon "Dhan feed" "/api/Feeds/dhan/stop"
  start_daemon "Dhan feed" "/api/Feeds/dhan/start"
  start_daemon "Dhan chain recorder" "/api/Dhan/chain-poller/start"
  DHAN_PRIMARY=1
}

# The automatic PIN + TOTP sign-in (DhanAutoSignIn.cs). The API's own worker
# takes the token from 08:00, two minutes after the last one ends; these are for
# a morning it could not. While the last token is live the call answers 409 and
# Dhan is not asked (it refused a sign-in nine seconds after a token ended, 30 Sep).
dhan_auto_configured() {  # set up AND switched on (Dhan:AutoSignIn:Enabled)
  local status
  status="$(api_get /api/Dhan/auto-sign-in 2>/dev/null)" || return 1
  case "$status" in *'"configured":true'*) ;; *) return 1 ;; esac
  case "$status" in *'"enabled":true'*) return 0 ;; *) return 1 ;; esac
}

dhan_auto_sign_in() {  # prints the API's one-line answer; exit 0 when Dhan is signed in
  local out rc
  out="$(api_post '/api/Dhan/auto-sign-in?trigger=morning%20job' '{}' 2>/dev/null)"; rc=$?
  printf '%s' "$out" | python3 -c '
import json, sys
try:
    print(json.load(sys.stdin).get("message") or "no message")
except Exception:
    print("the API did not answer")'
  return $rc
}

dhan_token_short() {  # hours left -> exit 0 when the token will not last to the MCX close
  # 15.5 h from about 08:45 is past 23:55, the MCX close on US standard time
  # (from 2 Nov); crude now trades to the MCX close, not to 15:30.
  case "$1" in '?'|'') return 1 ;; esac
  python3 -c "import sys; sys.exit(0 if float('$1') < 15.5 else 1)" 2>/dev/null
}

if [ "$REDEPLOY_ONLY" = 1 ]; then
  say "redeploy only: Dhan is not checked, and the feeds that are running stay as they are"
elif [ "$DRY_RUN" = 1 ]; then
  say "dry run: would check Dhan ($(dhan_state)), map instruments, start the Dhan feed and chain recorder"
  dhan_auto_configured && say "dry run: the automatic PIN + TOTP sign-in is set up" \
    || say "dry run: the automatic PIN + TOTP sign-in is not set up (DHAN_PIN / DHAN_TOTP_SECRET)"
else
  say "checking Dhan ..."
  DHAN="$(dhan_state)"
  if [ "${DHAN%%|*}" = plan ]; then
    # Not a sign-in problem: a code or a wait can't bring the data back, so neither is tried.
    say "  ${DHAN#*|}; FYERS is today's feed"
    notify "AlgoTrading" "${DHAN#*|}. FYERS is today's feed: sign in to FYERS at $CONSOLE before 09:15."
  elif [ "${DHAN%%|*}" != ok ] && dhan_auto_configured; then
    say "  Dhan is not usable (${DHAN#*|}); signing in with the PIN and a TOTP code ..."
    say "  $(dhan_auto_sign_in)"
    DHAN="$(dhan_state)"
  fi
  if [ "${DHAN%%|*}" = no ]; then
    say "  Dhan is not usable: ${DHAN#*|}"
    notify "AlgoTrading" "Dhan is not signed in — press Connect on Connectors > Dhan before 09:12. FYERS is the fallback."
    while [ "${DHAN%%|*}" = no ] && [ "$(date +%H%M)" -lt "$DHAN_WAIT_UNTIL" ]; do
      sleep 20
      DHAN="$(dhan_state)"
    done
  fi

  if [ "${DHAN%%|*}" = ok ]; then
    HOURS_LEFT="$(printf '%s' "$DHAN" | cut -d'|' -f2)"
    ENDS_AT="$(printf '%s' "$DHAN" | cut -d'|' -f3)"
    say "  Dhan signed in${ENDS_AT:+; token valid until $ENDS_AT IST}"
    # The MCX session runs to 23:30 (23:55 in winter), up to 15.5 hours after this check. Nothing
    # streams on Dhan yet, so this is the one moment a new token cuts nothing off.
    if dhan_token_short "$HOURS_LEFT" && dhan_auto_configured; then
      say "  that is before the evening close; taking a fresh token with the PIN and a TOTP code ..."
      say "  $(dhan_auto_sign_in)"
      DHAN_AFTER="$(dhan_state)"
      if [ "${DHAN_AFTER%%|*}" = ok ]; then
        HOURS_LEFT="$(printf '%s' "$DHAN_AFTER" | cut -d'|' -f2)"
        ENDS_AT="$(printf '%s' "$DHAN_AFTER" | cut -d'|' -f3)"
      fi
    fi
    if dhan_token_short "$HOURS_LEFT"; then
      warn "the Dhan token ends at $ENDS_AT IST, before the evening session closes"
      notify "AlgoTrading" "Dhan token ends at $ENDS_AT IST. Press Connect on Connectors > Dhan for a full day; the feed picks the new token up by itself."
    fi

    start_dhan_primary
  elif [ "${DHAN%%|*}" = plan ]; then
    warn "Dhan's data plan is not active — FYERS will be the feed today"
  else
    warn "no Dhan sign-in by $DHAN_WAIT_UNTIL IST — FYERS will be the feed today"
  fi
fi

# --- 4. the broker token, which expires daily --------------------------------
# >>> fyers-gate (these functions are also loaded by scripts/tests/market-open-fyers-gate.test.sh)
connected() {
  grep -q '"isAuthenticated":true' < <(api_get /api/auth/session 2>/dev/null)
}

fyers_try_refresh() {  # exit 0 when the token is (now) valid
  # Try the refresh anyway: it costs one call, and it starts working the day
  # FYERS re-enables the API. Today it answers "disabled to comply with SEBI
  # regulations" — the daily sign-in is a regulator's requirement, not a gap
  # in this platform, and no amount of code removes it.
  say "FYERS token expired — trying a refresh ..."
  REFRESH="$(api_post /api/auth/refresh-token '{}' 2>/dev/null || true)"
  if connected; then
    say "  token renewed"
    return 0
  fi
  say "  refresh unavailable: $(printf '%s' "$REFRESH" | head -c 140)"
  return 1
}

# Dhan signed in after 09:12, while the morning waits for FYERS: that is
# enough to trade on, so it ends the wait. On 23 Sep the sign-in came at 10:36
# and the desk kept waiting for FYERS regardless.
dhan_came_up() {
  [ "${DHAN_PRIMARY:-0}" = 0 ] || return 1
  [ "${DHAN_FAILED_TODAY:-0}" = 0 ] || return 1
  [ "$(dhan_state 2>/dev/null | cut -d'|' -f1)" = ok ]
}

# Step 6: Dhan was the feed and nothing arrived after the open. Signed in but
# silent, the wait below must not read "Dhan is signed in" as Dhan coming up, or
# it would hand the day straight back to the feed that just failed. With no token
# it is not silent, only waiting: the automatic sign-in keeps trying after a
# refused code, and a code accepted at 09:19 must end the wait for FYERS too.
dhan_feed_failed() {
  if [ "$(dhan_state 2>/dev/null | cut -d'|' -f1)" = ok ]; then
    warn "the Dhan feed delivered no prices — switching to the Angel One feed (FYERS after it)"
    notify "AlgoTrading" "Dhan feed delivered no prices after the open. Switched to Angel One (FYERS after it); Dhan's option chain keeps recording."
    DHAN_FAILED_TODAY=1
  else
    warn "Dhan has no token and its feed delivered no prices — Angel One takes over (FYERS after it), or Dhan if its sign-in comes first"
    notify "AlgoTrading" "Dhan has no token after the open. Angel One takes over; once Dhan signs in (the automatic sign-in keeps trying, or press Sign in now), scripts/switch-feed.sh dhan moves the feed back."
  fi
  DHAN_PRIMARY=0
}

wait_for_fyers() {  # blocks until FYERS (or, late, Dhan) is signed in; fails the run at LOGIN_WAIT_UNTIL
  say "  waiting for the FYERS sign-in — will keep watching until ${LOGIN_WAIT_UNTIL} IST"
  say "  (the token expired at 06:00; FYERS fixes that hour and has disabled refresh)"

  # Put the login in front of the operator rather than in a log they have to
  # go looking for: raise a notification, and on the Mac open the page too.
  if $IS_MAC; then open "$CONSOLE/system/connectors/fyers" 2>/dev/null || true; fi
  notify "AlgoTrading" "Sign in to FYERS at $CONSOLE — the morning run is waiting."

  NUDGED_OPEN=0
  LAST_NUDGE=$(date +%s)
  while ! connected; do
    NOW="$(date +%H%M)"
    if dhan_came_up; then
      say "  Dhan came up at $(date '+%H:%M') — using Dhan as today's feed; FYERS stays the backup"
      notify "AlgoTrading" "Dhan signed in at $(date '+%H:%M') — the morning run carries on with Dhan."
      start_dhan_primary
      return 0
    fi
    if [ "$NOW" -ge "$LOGIN_WAIT_UNTIL" ]; then
      fail "no FYERS or Dhan sign-in by ${LOGIN_WAIT_UNTIL} IST; nothing was started."
    fi
    # A day the calendar cannot vouch for (step 1c), past the open, with
    # nothing priced: not worth waiting for a sign-in until 14:30.
    if [ "${DAY_STATE:-trading}" = unknown ] && [ "$(date +%H%M%S)" -ge "$FEED_JUDGE_AT" ] \
        && [ "$(feed_report | head -1)" = fail ]; then
      probably_holiday "no FYERS or Dhan sign-in and no price since the 09:15 open"
    fi

    # A louder reminder at the open itself, then one every ten minutes: the
    # first notification is easy to sleep through, and every minute waited is
    # a minute of the session gone.
    if [ "$NUDGED_OPEN" = 0 ] && [ "$NOW" -ge "${SESSION_OPEN_AT:-0915}" ]; then
      notify "AlgoTrading" "Market is OPEN and FYERS is not signed in — nothing is trading."
      NUDGED_OPEN=1
      LAST_NUDGE=$(date +%s)
    elif [ $(( $(date +%s) - LAST_NUDGE )) -ge 600 ]; then
      notify "AlgoTrading" "Still waiting for the FYERS sign-in."
      LAST_NUDGE=$(date +%s)
    fi

    sleep 20
  done
  say "  signed in at $(date '+%H:%M') — carrying on"
}

# FYERS matters only as the backup feed. Every run this script starts is paper,
# filled at the live feed's quotes, and warms up from the platform's own
# candles, so when Dhan is the day's feed the morning does not wait for the
# FYERS sign-in. On 2026-09-17 that wait held Ghost back from 09:15 until the
# sign-in at 09:19 (deployed 09:21) while Dhan had been streaming since 08:45.
# The wait still happens when FYERS has to feed the day: Dhan not signed in, or
# Dhan silent after the open (step 6).
fyers_gate() {  # $1 = 1 when Dhan is the day's feed
  if connected; then
    say "FYERS session already valid"
    return 0
  fi
  fyers_try_refresh && return 0
  if [ "${1:-0}" = 1 ]; then
    say "  not waiting for FYERS: Dhan is today's feed and every run is paper, so FYERS is only the backup"
    notify "AlgoTrading" "FYERS is not signed in. Strategies start on Dhan without it; sign in when you can so the backup feed is ready."
    return 0
  fi
  # Angel One signs in by itself, so FYERS is the backup and the option chain only.
  if [ "${LIVE_FEED:-fyers}" = angel ]; then
    say "  not waiting for FYERS: Angel One is today's feed (it signs in by itself) and every run is paper"
    notify "AlgoTrading" "FYERS is not signed in. Strategies start on Angel One without it; sign in when you can for the option chain and the backup feed."
    return 0
  fi
  wait_for_fyers
}

dhan_token_ok() {  # exit 0 while Dhan holds a token the API accepts
  [ "$(dhan_state 2>/dev/null | cut -d'|' -f1)" = ok ]
}

# Step 6, Dhan started but no price since the open. The owner's order (2 Dec
# 2026): Dhan once more, then Angel One, and FYERS last. On 2 Dec Dhan's feed
# filed every price 5h30m early (its trade times had turned to true UTC); this
# step dropped it at 09:18 and waited for a FYERS sign-in until 10:35, while
# Angel One, which signs itself in, was never tried.
dhan_backup() {
  if dhan_token_ok; then
    warn "the Dhan feed delivered no prices — restarting it once on today's token"
    stop_daemon "Dhan feed" "/api/Feeds/dhan/stop"
    start_daemon "Dhan feed" "/api/Feeds/dhan/start"
    sleep 90
    check_feed "(Dhan, restarted) "
    [ "$FEED_VERDICT" = fail ] || return 0
  fi
  dhan_feed_failed
  stop_daemon "Dhan feed" "/api/Feeds/dhan/stop"
  # Angel One signs in by itself, so nothing here waits for a person. Dhan's
  # option chain keeps recording: it is REST, not the feed.
  LIVE_FEED=angel
  start_daemon "Angel One feed" "/api/Feeds/angel/start"
  sleep 90
  check_feed "(Angel One) "
}

# Step 6, Angel One silent (the day's feed, or Dhan's backup): FYERS, the last.
# Never a wait for the FYERS sign-in while Dhan's token is valid (owner, 2 Dec
# 2026): Dhan's feed goes back on and the plan starts, its runs waiting for
# prices (NO_PRICES_GO_ON), rather than nothing trading until a person signs in.
angel_backup() {
  warn "the Angel One feed delivered no prices — switching to the FYERS feed"
  notify "AlgoTrading" "Angel One delivered no prices after the open. Switching to FYERS: sign in to FYERS if you have not."
  stop_daemon "Angel One feed" "/api/Feeds/angel/stop"
  LIVE_FEED=fyers
  if ! connected; then
    say "  the FYERS feed needs a FYERS sign-in first"
    if ! fyers_try_refresh; then
      if dhan_token_ok; then
        warn "not waiting for FYERS while Dhan's token is valid — Dhan's feed goes back on and the plan starts"
        notify "AlgoTrading" "No prices from Dhan or Angel One after the open, and FYERS is not signed in. Not waiting for it: Dhan's feed is back on and the plan starts; its runs wait for prices. Look at Data → Feeds."
        start_daemon "Dhan feed" "/api/Feeds/dhan/start"
        DHAN_PRIMARY=1
        NO_PRICES_GO_ON=1
      else
        wait_for_fyers
      fi
    fi
  fi
  # The wait may have ended on Dhan signing in, which started its feed, and only one feed runs.
  if [ "$DHAN_PRIMARY" = 1 ]; then
    FEED_LABEL="(Dhan) "
  else
    start_fyers_feed
    FEED_LABEL="(FYERS) "
  fi
  sleep 90
  check_feed "$FEED_LABEL"
}
# <<< fyers-gate

if [ "$REDEPLOY_ONLY" = 1 ]; then
  : # nothing waits for a sign-in: the feeds are whatever is running already
elif [ "$DRY_RUN" = 1 ]; then
  # Asked once and never handed to the gate: a session that lapsed between
  # two checks sent a dry run into the real wait, up to 14:30.
  if connected; then
    say "dry run: FYERS session already valid"
  elif [ "$DHAN_PRIMARY" = 1 ]; then
    say "dry run: FYERS is not signed in; would carry on without it (Dhan is the feed)"
  else
    say "dry run: FYERS is not signed in; would wait for the sign-in until ${LOGIN_WAIT_UNTIL} IST"
  fi
else
  fyers_gate "$DHAN_PRIMARY"
fi

# --- 4b. the session keeper ----------------------------------------------------
# Until 17 Nov 2026 nothing brought a planned run back once its feed went silent
# or its runner exited: it stayed stopped for the rest of the day. The owner:
# until Dhan's data plan is back, NIFTY must not stop under any condition.
# scripts/session-keeper.sh restarts a silent or dead live feed (FYERS, or Angel One
# after a switch: scripts/switch-feed.sh) and starts again a planned run that
# ended by itself, once this job is over, until 15:25 IST.
# Detached, so the desk does not wait for it. MARKET_OPEN_KEEPER=0 turns it off.
start_session_keeper() {
  local expected
  [ "${MARKET_OPEN_KEEPER:-1}" = 1 ] || { say "session keeper: off (MARKET_OPEN_KEEPER=0)"; return 0; }
  expected="$(plan_runs "$ACCOUNTS" "$LOTS_DEFAULT" "$LEG_TARGET_PTS" <<<"$PLAN" | cut -d'|' -f1-3)"
  [ -n "$expected" ] || return 0
  if command -v setsid >/dev/null 2>&1; then set -- setsid; else set --; fi
  # The feed chosen now; step 6 writes the one the morning settles on (it may move
  # from Dhan to Angel One, or to FYERS), and the keeper reads it every minute.
  day_feed_set "$([ "$DHAN_PRIMARY" = 1 ] && echo dhan || echo "$LIVE_FEED")"
  KEEPER_WAIT_PID="$$" KEEPER_EXPECTED="$expected" KEEPER_DAY_STATE="$DAY_STATE" \
    KEEPER_FYERS_FEED="$([ "$DHAN_PRIMARY" = 1 ] && echo 0 || echo 1)" KEEPER_FEED="$LIVE_FEED" \
    nohup "$@" "$REPO_ROOT/scripts/session-keeper.sh" </dev/null >/dev/null 2>&1 &
  say "session keeper started (pid $!): it watches the feed and the plan's runs from the end of this job until 15:25 IST — logs/session-keeper.log"
}
if [ "$DRY_RUN" = 1 ]; then
  say "dry run: would start the session keeper (feed and runs kept going until 15:25 IST)"
elif [ "$REDEPLOY_ONLY" != 1 ]; then
  start_session_keeper
fi

# --- 4c. yesterday in the live bar store ---------------------------------------
# The live runs read "yesterday" and "today's open" from the live bar store
# (live_bars). On 2 Dec 2026 it had no 1 Dec at all (the desk was down that day)
# and nothing said so: V2, V2BE and V2OB read 30 Nov as yesterday until the day
# was filled by hand at 10:35. For each NSE/BSE spot the plan trades, the API
# checks the trading day before today and fills the minutes it is missing from
# the stored 1-minute candles, or from the history vendors (Dhan first) when
# those lack them too. A recorded bar is never replaced. Before the open, so a
# fill that has to ask a vendor never holds up the plan; a dry run only says what
# it would add.
# >>> live-bars (also loaded by scripts/tests/live-bars-day-feed.test.sh)
check_live_bars() {
  local symbol answer verdict state level message
  for symbol in $(python3 "$REPO_ROOT/scripts/lib/morning_checks.py" spots --underlyings "$PLAN_UNDERLYINGS"); do
    if ! answer="$(API_MAX_TIME=180 api_post /api/LiveData/bars/fill-day \
        "{\"symbol\":\"$symbol\",\"dryRun\":$([ "$DRY_RUN" = 1 ] && echo true || echo false)}" 2>&1)"; then
      warn "live bar store: could not check $symbol's last trading day ($(printf '%s' "$answer" | tr '\n' ' ' | head -c 160))"
      continue
    fi
    verdict="$(printf '%s' "$answer" | python3 "$REPO_ROOT/scripts/lib/morning_checks.py" livebars)"
    state="$(printf '%s\n' "$verdict" | sed -n 1p)"
    level="$(printf '%s\n' "$verdict" | sed -n 2p)"
    message="$(printf '%s\n' "$verdict" | sed -n '3,$p' | tr '\n' ' ' | sed 's/ *$//')"
    case "$level" in
      warn)
        warn "live bar store: $message"
        [ "$DRY_RUN" = 1 ] || notify "AlgoTrading" "Live bar store ($state): $message The runs may read the wrong yesterday." ;;
      tell)
        say "  live bar store: $message"
        [ "$DRY_RUN" = 1 ] || notify "AlgoTrading" "Live bar store: $message" ;;
      *) say "  live bar store: $message" ;;
    esac
  done
}
# <<< live-bars
say "checking the live bar store for the last trading day ..."
check_live_bars

# --- 5. market data ----------------------------------------------------------

# A dry run skips every daemon but still walks the plan below: what it is for
# is seeing which strategies would be deployed, into which accounts, before a
# morning proves it the hard way.
if [ "$DRY_RUN" = 1 ]; then
  say "dry run: would start the $([ "$LIVE_FEED" = angel ] && echo 'Angel One feed' || echo 'ingestor (FYERS)') and the chain poller; the plan follows"
elif [ "$REDEPLOY_ONLY" = 1 ]; then
  say "redeploy only: no feed is stopped or started and the feed check is skipped; the plan follows"
else

# Fresh daemons, never "already running": a feed that lived through the night
# (the MCX session runs to 23:30) holds a token that expired at 06:00 and
# would sit deaf all day while the API reports it healthy. Stop first — a
# stop with nothing running is a no-op — then start with today's token.
stop_daemon "tick ingestor" "/api/Ingestor/stop"
stop_daemon "Angel One feed" "/api/Feeds/angel/stop"
stop_daemon "chain poller" "/api/OptionChain/poller/stop"

# Last week's weekly options are still on the recording list, and FYERS answers
# a subscribe that contains them with -300 "Please provide a valid symbol",
# naming them. On 2026-09-11 that was all 36 SENSEX strikes of the 09-10
# expiry: the rest of the batch still subscribed, but SENSEX options recorded
# nothing all day and the error hid in the log. Only rows the API itself calls
# "expired" (its instrument expiry is behind today's IST date) are removed —
# never a "silent" one, which before the feed is up would mean every symbol.
prune_expired_watchlist() {
  local stale parsed count body
  stale="$(api_get /api/LiveData/watchlist/stale 2>/dev/null)" || {
    warn "could not read the recording list — leaving it as it is"
    return 0
  }
  # Two lines out: how many rows, then the request body naming exactly those.
  parsed="$(printf '%s' "$stale" | python3 -c '
import json, sys
try:
    rows = (json.load(sys.stdin) or {}).get("items") or []
except Exception:
    rows = []
ids = [r["id"] for r in rows if r.get("reason") == "expired" and r.get("id")]
print(len(ids))
print(json.dumps({"ids": ids}))
' 2>/dev/null)" || parsed=""
  count="$(printf '%s\n' "$parsed" | sed -n 1p)"
  body="$(printf '%s\n' "$parsed" | sed -n 2p)"
  if [ -z "$count" ] || [ "$count" = 0 ]; then
    say "  recording list: no expired contracts"
    return 0
  fi
  if api_post /api/LiveData/watchlist/prune "$body" >/dev/null 2>&1; then
    say "  recording list: dropped $count expired contract(s)"
  else
    warn "could not drop $count expired contract(s) from the recording list"
  fi
}
say "checking the recording list for expired contracts ..."
prune_expired_watchlist

start_fyers_feed() {
  start_daemon "tick ingestor" "/api/Ingestor/start"
  # The poller start endpoint takes no body: it reads CHAIN_UNDERLYINGS from the
  # environment the API handed it, which was exported above.
  start_daemon "chain poller ($CHAIN_UNDERLYINGS)" "/api/OptionChain/poller/start"
}

start_angel_feed() {
  start_daemon "Angel One feed" "/api/Feeds/angel/start"
  # The option chain is FYERS's REST poller: it needs the day's FYERS sign-in.
  if connected; then
    start_daemon "chain poller ($CHAIN_UNDERLYINGS)" "/api/OptionChain/poller/start"
  else
    say "  chain poller not started: it reads FYERS, which is not signed in — start it from Data once signed in"
  fi
}

if [ "$DHAN_PRIMARY" = 1 ]; then
  say "Dhan is today's feed; the FYERS feed and chain poller stay off as the backup"
elif [ "$LIVE_FEED" = angel ]; then
  start_angel_feed
else
  start_fyers_feed
fi

# --- 6. wait for the open, then prove the feed is live -----------------------
if [ "$(date +%H%M%S)" -lt "$FEED_JUDGE_AT" ]; then
  say "waiting for the calendar open ($SESSION_OPEN_AT IST) ..."
  while [ "$(date +%H%M%S)" -lt "$FEED_JUDGE_AT" ]; do sleep 20; done
  say "market open — checking the feed"
else
  # A late sign-in: the session is already under way, so there is nothing to
  # wait for. Said plainly, because the log is the record of what happened.
  say "signed in after the open — starting into a session already running"
fi

# Long enough for the ingestor to have subscribed and the first ticks to land.
# With the wait above, the check below is never taken before about 09:17:30:
# past the 60-90 s grace a spot may need for its first print after the open.
sleep 90

# Every spot the plan trades must have a price the exchange stamped since
# today's open: 09:15 IST on NSE and BSE, 09:00 on MCX (morning_checks.py feed).
# Until 28 Sep one fresh symbol of ~260 passed, and the MCX ones are fresh from
# 09:00, so a dead NSE feed read as live at the open. The table keeps every
# symbol's LAST price forever, so a stamp older than today's open is no price:
# on 2026-09-10 it showed 127 "prices" from the previous evening while the
# ingestor sat on an expired token and nothing was flowing.
#   pass     every spot fresh
#   partial  some missing, the equity session flowing: warned, and the plan runs
#   fail     no NSE/BSE spot fresh: the feed is not delivering the session
check_feed() {  # label -> FEED_VERDICT and FEED_MISSING; the report is logged
  local report
  report="$(feed_report)"
  FEED_VERDICT="$(printf '%s\n' "$report" | sed -n 1p)"
  [ -n "$FEED_VERDICT" ] || { FEED_VERDICT=fail; report="$(printf 'fail\nthe feed check could not be taken (no answer from the API)')"; }
  FEED_MISSING="$(printf '%s\n' "$report" | sed -n 's/^  missing: \([^ ]*\).*/\1/p' | paste -sd, -)"
  printf '%s\n' "$report" | sed -n '2,$p' | while IFS= read -r line; do say "  $1$line"; done
}

stop_started_feeds() {  # on a probable holiday: what this job started is not left running all day
  if [ "$DHAN_PRIMARY" = 1 ]; then
    api_post /api/Feeds/dhan/stop '{}' >/dev/null 2>&1 || true
    api_post /api/Dhan/chain-poller/stop '{}' >/dev/null 2>&1 || true
    say "  stopped the Dhan feed and chain recorder this job started"
  else
    api_post /api/Ingestor/stop '{}' >/dev/null 2>&1 || true
    api_post /api/Feeds/angel/stop '{}' >/dev/null 2>&1 || true
    api_post /api/OptionChain/poller/stop '{}' >/dev/null 2>&1 || true
    say "  stopped the live feed and chain poller this job started"
  fi
}

check_feed ""

# Nothing since the open on a day the calendar cannot vouch for (step 1c):
# probably a holiday, not a feed to replace and a sign-in to wait for.
if [ "$FEED_VERDICT" = fail ] && [ "$DAY_STATE" = unknown ]; then
  stop_started_feeds
  probably_holiday "no price since the open on the spots the plan trades"
fi

# The backups, in the owner's order (2 Dec 2026): Dhan once more, then Angel
# One, and FYERS last (dhan_backup, angel_backup, in the fyers-gate block above).
NO_PRICES_GO_ON=0
if [ "$FEED_VERDICT" = fail ] && [ "$DHAN_PRIMARY" = 1 ]; then
  dhan_backup
fi
if [ "$FEED_VERDICT" = fail ] && [ "$DHAN_PRIMARY" != 1 ] && [ "$LIVE_FEED" = angel ]; then
  angel_backup
fi

if [ "$FEED_VERDICT" = fail ] && [ "$NO_PRICES_GO_ON" = 1 ]; then
  warn "still no price since the open — the plan starts on Dhan anyway (its token is valid); the runs wait for prices"
elif [ "$FEED_VERDICT" = fail ]; then
  fail "no fresh prices after the ingestor started — the feed is not flowing (check the broker token — FYERS expires it at 06:00 IST)."
fi
if [ "$FEED_VERDICT" = partial ]; then
  warn "no price since the open for $FEED_MISSING — the plan still starts, and those runs wait for prices"
  notify "AlgoTrading" "Feed check: no price since the open for $FEED_MISSING. The rest of the plan starts; check Data → Feeds."
fi

# The feed the morning settled on, for the session keeper (lib/desk-common.sh).
# Until 2 Dec 2026 the keeper kept the 08:45 choice: after a Dhan feed silent at
# the open was replaced by Angel One, nothing watched Angel for the rest of the day.
DAY_FEED="$([ "$DHAN_PRIMARY" = 1 ] && echo dhan || echo "$LIVE_FEED")"
day_feed_set "$DAY_FEED"
say "the day's feed: $DAY_FEED (the session keeper watches it from the end of this job)"

fi   # end of the live-only section a dry run skips

# --- 6b. the night in the US ---------------------------------------------------
# One line for the morning: the US listings Dhan's global feed recorded overnight
# against the NSE close (the India 50 fund against NIFTY 50, the Indian ADRs once
# Dhan lists them, SPY and QQQ). It goes into this log now and into the tally's
# message below, which Ira's feed copies. Nothing is said when there is no line.

# >>> us-overnight (also loaded by scripts/tests/market-open-us-overnight.test.sh)
# The line from GET /api/Dhan/global/overnight, or nothing: the recorder is off, it
# recorded nothing, nothing happened in the US since NSE's last close, or the API
# did not answer. Never fails the morning.
us_overnight_line() {
  { api_get /api/Dhan/global/overnight 2>/dev/null || true; } | python3 -c '
import json, sys
try:
    text = (json.load(sys.stdin) or {}).get("text")
except Exception:
    sys.exit(0)
if isinstance(text, str) and text.strip():
    print(" ".join(text.split()))
' 2>/dev/null || true
}
# <<< us-overnight

US_OVERNIGHT="$(us_overnight_line)"
[ -z "$US_OVERNIGHT" ] || say "$US_OVERNIGHT"

# --- 7. the morning's plan ---------------------------------------------------
# Every account in ACCOUNTS gets every line of PLAN. The script is signed in as
# the admin and names the owner on each start, so no trader's password is held
# anywhere and each run lands in that trader's own book.

CATALOGUE="$(api_get /api/Strategy)"
USERS="$(api_get /api/Users)"

strategy_id() {  # name -> id on stdout, empty when the catalogue has no such strategy
  printf '%s' "$CATALOGUE" | NAME="$1" python3 -c '
import json, os, sys
try:
    rows = json.load(sys.stdin)
except Exception:
    sys.exit(0)
if isinstance(rows, dict):
    rows = rows.get("items") or rows.get("strategies") or []
want = os.environ["NAME"].strip().lower()
for row in rows if isinstance(rows, list) else []:
    if str(row.get("name") or "").strip().lower() == want:
        print(row.get("id") or "")
        break
' 2>/dev/null
}

user_id() {  # user name -> id on stdout, empty when there is no such account
  printf '%s' "$USERS" | NAME="$1" python3 -c '
import json, os, sys
try:
    rows = json.load(sys.stdin)
except Exception:
    sys.exit(0)
want = os.environ["NAME"].strip().lower()
for row in rows if isinstance(rows, list) else []:
    if str(row.get("userName") or "").strip().lower() == want and row.get("isActive"):
        print(row.get("id") or "")
        break
' 2>/dev/null
}

# What is already running, per account. A second fire of this script, or a hand
# re-run after a stumble, must not double anyone's position — and two accounts
# running the same strategy on the same underlying is NOT a duplicate, it is
# the point: same signal, two books.
RUNNING="$(api_get '/api/Strategy/runs?status=Running&take=500' 2>/dev/null || echo '')"
already_running() {  # strategy underlying userId -> exit 0 when that account already runs it
  printf '%s' "$RUNNING" | STRATEGY="$1" UNDERLYING="$2" OWNER="$3" python3 -c '
import json, os, sys
try:
    runs = json.load(sys.stdin)
except Exception:
    sys.exit(1)
if isinstance(runs, dict):
    runs = runs.get("items") or runs.get("runs") or []
want_strategy = os.environ["STRATEGY"].strip().lower()
want_underlying = os.environ["UNDERLYING"].strip().upper()
want_owner = os.environ["OWNER"].strip()
for run in runs if isinstance(runs, list) else []:
    if str(run.get("strategyName") or "").strip().lower() == want_strategy \
            and str(run.get("underlying") or "").strip().upper() == want_underlying \
            and str(run.get("userId") or "").strip() == want_owner:
        sys.exit(0)
sys.exit(1)
' 2>/dev/null
}

# The rules as the API's RiskRulesDto (camelCase; leg rules in premium points,
# day rules in rupees with scope "day"). Built per plan line, because the leg
# target is the one rule a strategy may want its own.
# >>> settings-json (also loaded by scripts/tests/market-open-plan.test.sh)
# A plan line's settings ("timeframe=60m;day_filters=off", "-" for none) as the
# start's "parameters" object: numbers and true/false typed, anything else a string.
settings_json() {  # settings -> JSON object on stdout
  PLAN_SETTINGS="$1" python3 - <<'PYEOF'
import json, os, re
raw = os.environ.get("PLAN_SETTINGS", "-").strip()
out = {}
for pair in ([] if raw in ("", "-") else raw.split(";")):
    key, _, value = pair.partition("=")
    # day_stop / day_lock are the run's risk rules (risk_json), not the strategy's settings.
    if not re.fullmatch(r"[a-z_][a-z0-9_]*", key) or key in ("day_stop", "day_lock"):
        continue
    low = value.lower()
    if low in ("true", "false"):
        out[key] = low == "true"
    elif re.fullmatch(r"-?\d+", value):
        out[key] = int(value)
    elif re.fullmatch(r"-?\d*\.\d+", value):
        out[key] = float(value)
    else:
        out[key] = value
print(json.dumps(out))
PYEOF
}
# <<< settings-json

# >>> risk-json (also loaded by scripts/tests/market-open-plan.test.sh)
# The run's RiskRulesDto. A plan line's day_stop=4000 (rupees) and
# day_lock=5000:3000,10000:7000,20000:15000 (once the day's P&L reaches the first
# number, keep the second) are the run's overall day rules; they win over the
# job-wide MARKET_OPEN_DAY_STOP_LOSS.
risk_json() {  # legTargetPoints [settings] -> the run's RiskRulesDto on stdout
  LEG_TARGET_PTS="$1" PLAN_SETTINGS="${2:--}" LEG_STOP_PTS="${LEG_STOP_PTS:-}" DAY_TARGET="${DAY_TARGET:-}" \
    DAY_STOP_LOSS="${DAY_STOP_LOSS:-}" python3 - <<'PYEOF'
import json, os
def num(k):
    v = os.environ.get(k, "").strip()
    return float(v) if v and v != "-" else None
settings = dict(p.partition("=")[::2] for p in os.environ.get("PLAN_SETTINGS", "-").split(";") if "=" in p)
leg = {k: v for k, v in {"targetPoints": num("LEG_TARGET_PTS"), "stopLossPoints": num("LEG_STOP_PTS")}.items() if v}
stop = float(settings["day_stop"]) if settings.get("day_stop") else num("DAY_STOP_LOSS")
day = {k: v for k, v in {"target": num("DAY_TARGET"), "stopLoss": stop}.items() if v}
steps = []
for pair in filter(None, settings.get("day_lock", "").split(",")):
    at, _, keep = pair.partition(":")
    steps.append({"at": float(at), "keep": float(keep)})
if steps: day["lockSteps"] = steps
risk = {}
if leg: risk["leg"] = leg
if day: risk["overall"] = {**day, "scope": "day"}
print(json.dumps(risk))
PYEOF
}
# <<< risk-json

say "day rules for every run: ${DAY_TARGET:+target ₹$DAY_TARGET }${DAY_STOP_LOSS:+SL ₹$DAY_STOP_LOSS}${DAY_TARGET:-${DAY_STOP_LOSS:-none}}; leg target is per strategy, below"

# The accounts first: a name that is not an active account is reported once,
# and the rest still run.
ACTIVE_ACCOUNTS=""
OWNER_IDS=""   # "name=id name=id"
for ACCOUNT in $ACCOUNTS; do
  OWNER_ID="$(user_id "$ACCOUNT")"
  if [ -z "$OWNER_ID" ]; then
    say "no active account called '$ACCOUNT' — skipping it; the other accounts still run"
    continue
  fi
  say "account $ACCOUNT (user $OWNER_ID)"
  ACTIVE_ACCOUNTS="$ACTIVE_ACCOUNTS $ACCOUNT"
  OWNER_IDS="$OWNER_IDS $ACCOUNT=$OWNER_ID"
done
owner_id() {  # account -> its user id
  local pair
  for pair in $OWNER_IDS; do
    if [ "${pair%%=*}" = "$1" ]; then echo "${pair#*=}"; return; fi
  done
}

# Interleaved (plan_runs): each strategy on each underlying goes to every
# account before the next one, START_GAP seconds apart, so the accounts'
# copies of one signal start within a second or two of each other.
GROUP=""
SID=""
plan_runs "$ACTIVE_ACCOUNTS" "$LOTS_DEFAULT" "$LEG_TARGET_PTS" <<<"$PLAN" \
  | while IFS='|' read -r ACCOUNT NAME U PLAN_LOTS PLAN_TARGET PLAN_SETTINGS; do
  if [ "$NAME|$U" != "$GROUP" ]; then
    GROUP="$NAME|$U"
    say "--- $NAME on $U ---"
    SID="$(strategy_id "$NAME")"
    [ -n "$SID" ] || say "  '$NAME' is not in the catalogue — skipped"
  fi
  [ -n "$SID" ] || continue
  # The session keeper starts again only the runs it found ended by themselves: one
  # a person stopped stays stopped although the plan names it.
  only_selected "$ACCOUNT|$NAME|$U" || continue
  OWNER_ID="$(owner_id "$ACCOUNT")"
  RISK_JSON="$(risk_json "$PLAN_TARGET" "${PLAN_SETTINGS:--}")"
  RISK_TEXT="leg target $([ "$PLAN_TARGET" = "-" ] && echo none || echo "$PLAN_TARGET pts")"
  PARAMS_JSON="$(settings_json "${PLAN_SETTINGS:--}")"
  [ "${PLAN_SETTINGS:--}" = "-" ] || RISK_TEXT="$RISK_TEXT, settings ${PLAN_SETTINGS//;/ }"

  if already_running "$NAME" "$U" "$OWNER_ID"; then
    say "  $NAME on $U — already running for $ACCOUNT, left alone"
    continue
  fi

  if [ "$DRY_RUN" = 1 ]; then
    say "  dry run: would start $NAME (id $SID) on $U, $PLAN_LOTS lot(s) for $ACCOUNT"
    continue
  fi

  say "  deploying $NAME (id $SID) on $U, $PLAN_LOTS lot(s), $RISK_TEXT — paper, for $ACCOUNT"
  RUN="$(api_post "/api/Strategy/$SID/start" \
    "{\"underlying\":\"$U\",\"lots\":$PLAN_LOTS,\"ownerUserId\":$OWNER_ID,\"risk\":$RISK_JSON,\"parameters\":$PARAMS_JSON}" || true)"
  say "    $(printf '%s' "$RUN" | head -c 200)"
  sleep "$START_GAP"
done

# --- 8. the tally: the plan against what is actually live -------------------
# Until 27 Sep this printed the Running rows seconds after the last start and
# compared them with nothing. On 24 Sep that read "10 run(s) live" against 26
# planned — sixteen runners had died 1-5 s after starting — and the job exited
# 0. The expected runs come from the same parser the deploy loop used, so the
# two cannot disagree about what the plan says; scripts/lib/morning_tally.py
# does the matching (tested in the engine's tests/test_morning_tally.py).
expected_runs() {  # every planned run as "account|strategy|underlying", in the order they start
  local key
  plan_runs "$ACCOUNTS" "$LOTS_DEFAULT" "$LEG_TARGET_PTS" <<<"$PLAN" | cut -d'|' -f1-3 \
    | while IFS= read -r key; do only_selected "$key" && echo "$key"; done
}

EXPECTED="$(expected_runs)"
PLANNED_COUNT="$(printf '%s\n' "$EXPECTED" | grep -c . || true)"
TALLY_RC=0

if [ "$DRY_RUN" = 1 ]; then
  say "dry run: the tally would expect $PLANNED_COUNT run(s) live"
else
  # A runner that dies does so within seconds (24 Sep: 1-5 s), so the first
  # count waits a minute; a short count is taken again every 30 s, up to three
  # minutes in all, for a slow start to catch up.
  TALLY_FIRST="${MARKET_OPEN_TALLY_FIRST:-60}"
  TALLY_UNTIL=$(( $(date +%s) + ${MARKET_OPEN_TALLY_WAIT:-180} ))
  say "counting the live runs against the plan ($PLANNED_COUNT planned) in ${TALLY_FIRST} s ..."
  sleep "$TALLY_FIRST"
  while :; do
    FINAL="$(api_get '/api/Strategy/runs?status=Running&take=500' 2>/dev/null)" || FINAL=""
    TODAY_RUNS="$(api_get "/api/Strategy/runs?fromDate=$(date +%F)&take=500" 2>/dev/null)" || TODAY_RUNS=""
    REPORT="$(EXPECTED="$EXPECTED" USERS="$USERS" RUNNING="$FINAL" TODAY="$TODAY_RUNS" \
      python3 "$REPO_ROOT/scripts/lib/morning_tally.py")" && TALLY_RC=0 || TALLY_RC=$?
    [ "$TALLY_RC" = 0 ] && break
    [ "$(date +%s)" -ge "$TALLY_UNTIL" ] && break
    sleep 30
  done

  printf '%s\n' "$REPORT" | tail -n +2 | while IFS= read -r LINE; do say "$LINE"; done
  SUMMARY="$(printf '%s\n' "$REPORT" | head -1)"
  [ "$TALLY_RC" = 0 ] || warn "$SUMMARY"
  # The tally is for the traders: the trades channel, not the system one.
  notify_trades "AlgoTrading" "${SUMMARY:-Morning plan: the tally could not be taken}${US_OVERNIGHT:+
$US_OVERNIGHT}"

  # Who runs what, per account, as before: the tally says what is missing,
  # this says what is there.
  FINAL="$FINAL" python3 - <<'PYEOF' | while read -r LINE; do say "$LINE"; done
import json, os, sys
try:
    runs = json.loads(os.environ.get("FINAL") or "[]")
except Exception:
    sys.exit(0)
if isinstance(runs, dict):
    runs = runs.get("items") or runs.get("runs") or []
by_user = {}
for run in runs if isinstance(runs, list) else []:
    who = str(run.get("userName") or run.get("userId") or "?")
    by_user.setdefault(who, []).append(
        str(run.get("strategyName")) + " on " + str(run.get("underlying")))
for user, rows in sorted(by_user.items()):
    print("  " + user + ": " + str(len(rows)) + " - " + ", ".join(sorted(rows)))
PYEOF
fi

# How the box is holding up with the day's runners on it: a runner the kernel
# killed for memory looks like one that died for no reason.
say "host: $(python3 "$REPO_ROOT/scripts/lib/host_vitals.py" 2>/dev/null || true); OOM killer: $(python3 "$REPO_ROOT/scripts/lib/host_vitals.py" --oom 2>/dev/null || true)"

say "Watch them at $CONSOLE/trade/runs — or read this file."

# Short (or unknown) is a failed morning for whoever reads the exit code: the
# desk's log, and the day's marker (done=... exit=2).
[ "$TALLY_RC" = 0 ] || exit 2
# Said, not fallen off the end: the marker counts only the job's own exits
# as finished (job_marker_attach).
exit 0
