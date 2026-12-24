#!/usr/bin/env bash
# Moves the live ticks to one feed: dhan, angel or fyers (18 Nov 2026; dhan
# from 2 Dec 2026, when Dhan's paid data plan became the desk's main feed).
#
# The new feed is started first and the old one stopped only once the new one's
# own log shows it subscribed and pricing (in market hours NIFTY must also be
# fresh), so the strategies never go without prices in between: for a few
# seconds both feed the same symbols, which costs nothing. A switch that shows
# no prices in 60 s leaves the old feed running.
# The session keeper follows whichever feed is running, and from 2 Dec 2026 the
# switch itself (the day's feed, day_feed_set in lib/desk-common.sh).
#
#   scripts/switch-feed.sh dhan      # Dhan: needs the day's Dhan token (it signs in by itself at
#                                    # 08:00); maps today's contracts to Dhan ids first, and keeps
#                                    # its option chain recorder on
#   scripts/switch-feed.sh angel     # Angel One: signs in by itself, 1,000 symbols
#   scripts/switch-feed.sh fyers     # back to FYERS (needs the day's FYERS sign-in)

set -uo pipefail
cd "$(dirname "$0")/.." || exit 1
REPO_ROOT="$PWD"
# shellcheck disable=SC2034  # read by say() in desk-common.sh
LOG="$REPO_ROOT/logs/switch-feed.log"
mkdir -p "$REPO_ROOT/logs"
# shellcheck source=scripts/lib/desk-common.sh
. scripts/lib/desk-common.sh

TO="$(printf '%s' "${1:-}" | tr '[:upper:]' '[:lower:]')"
case "$TO" in
  dhan|angel|fyers) ;;
  *) echo "usage: scripts/switch-feed.sh dhan|angel|fyers" >&2; exit 2 ;;
esac
load_env || { echo "switch-feed: .env has no admin credentials" >&2; exit 1; }

running_feeds() {  # the keys of the live feeds running now, one per line
  api_get /api/Feeds 2>/dev/null | python3 -c '
import json, sys
try:
    rows = json.load(sys.stdin)
except Exception:
    sys.exit(0)
for row in rows if isinstance(rows, list) else []:
    if row.get("isRunning") is True:
        print(str(row.get("key") or "").lower())
'
}

nifty_age() {  # seconds since a feed's last NIFTY 50 price reached the API, or empty; "upstox" is the backup price, not a feed
  api_get /api/LiveData/latest/all 2>/dev/null | python3 -c '
import json, sys
from datetime import datetime, timezone
try:
    rows = json.load(sys.stdin)
except Exception:
    sys.exit(0)
for row in rows if isinstance(rows, list) else []:
    if row.get("symbol") == "NSE:NIFTY50-INDEX" and row.get("updatedUtc") and row.get("sourceKey") != "upstox":
        at = datetime.fromisoformat(str(row["updatedUtc"]).replace("Z", "+00:00"))
        print(int((datetime.now(timezone.utc) - at).total_seconds()))
'
}

BEFORE="$(running_feeds | paste -sd' ' -)"
say "switch-feed: to $TO (running now: ${BEFORE:-none})"

# Dhan: only on a live token, and with today's contracts mapped to Dhan ids (a
# new weekly expiry has none until the import runs; the morning job runs it only
# when Dhan is up at 08:45). Its option chain recorder is switched on as well: it
# is REST, not the feed, and may have been left off on a morning that began elsewhere.
if [ "$TO" = dhan ]; then
  if ! grep -q '"ok":true' < <(api_get /api/Dhan/status 2>/dev/null); then
    say "  Dhan is not signed in (Connectors > Dhan) — the feed is left as it is"
    exit 1
  fi
  say "  mapping today's instruments to Dhan ids: $(API_MAX_TIME=240 api_post /api/Dhan/instruments/import '{}' 2>&1 | head -c 200)"
  say "  Dhan chain recorder: $(api_post /api/Dhan/chain-poller/start '{}' 2>&1 | head -c 120)"
fi
if ! grep -qx "$TO" < <(tr ' ' '\n' <<<"$BEFORE"); then
  say "  start $TO: $(api_post "/api/Feeds/$TO/start" '{}' 2>&1 | head -c 200)"
fi

delivers() {  # key -> exit 0 once that feed's own log shows it took symbols and is pricing them
  local logs
  logs="$(api_get "/api/Feeds/$1/logs?take=400" 2>/dev/null)" || return 1
  grep -Eq 'SUBSCRIBED: [1-9][0-9]* symbol' <<<"$logs" || return 1
  # Angel says so itself; FYERS's and Dhan's subscribe is their proof (with NIFTY fresh, below).
  [ "$1" != angel ] || grep -q 'first prices arriving' <<<"$logs"
}
session_open() {  # NSE's hours on a weekday: only then must NIFTY's price be fresh
  local now; now="$((10#$(date +%H%M)))"
  [ "$(date +%u)" -le 5 ] && [ "$now" -ge 915 ] && [ "$now" -lt 1530 ]
}

PRICED=0
for _ in $(seq 1 12); do
  sleep 5
  AGE="$(nifty_age)"
  delivers "$TO" || continue
  if session_open && { [ -z "$AGE" ] || [ "$AGE" -gt 10 ]; }; then continue; fi
  PRICED=1; break
done
if [ "$PRICED" != 1 ]; then
  say "  $TO shows no prices after 60 s (NIFTY's last price ${AGE:-?} s old) — the old feed is left running"
  say "  its output: /api/Feeds/$TO/logs, or logs/engine/ on the server"
  exit 1
fi

for OTHER in $(running_feeds); do
  [ "$OTHER" = "$TO" ] && continue
  say "  stop $OTHER: $(api_post "/api/Feeds/$OTHER/stop" '{}' 2>&1 | head -c 200)"
done
day_feed_set "$TO"   # the session keeper watches this one from its next check
say "  done: $TO is the feed; NIFTY's last price ${AGE:-?} s old"
notify "AlgoTrading" "Live feed switched to $TO. NIFTY is pricing from it."
