#!/usr/bin/env bash
# Every morning: is the day's database backup on Drive, and does it open?
#
# backup-db-to-drive.sh reports its own failures. It cannot report a run that never
# happened, hung, or thought its work was already done: from 4 to 22 Dec 2026 its log
# said "today's dump is already on Drive" every morning and there was none. So this
# asks Drive, not the log:
#   - the newest encrypted dump is today's (before CHECK_FROM, yesterday's will do);
#   - it is not much smaller than the one before it;
#   - its first megabyte, read back from Drive, opens with the server's key.
# Anything else is a Telegram message and exit 1. The answer is kept in
# $DESK_STATE_DIR/db-backup-check.json, which the console's Checkup page reads.
#
# Run by cron at 08:40 IST, after the 06:00 archive and backup and before the 08:45
# morning job; by hand with no arguments.
set -uo pipefail
cd "$(dirname "$0")/.." || exit 1
REPO_ROOT="$PWD"
LOG="$REPO_ROOT/logs/db-backup-check-$(date +%F).log"
mkdir -p "$REPO_ROOT/logs"
. scripts/lib/desk-common.sh
. scripts/lib/backup-crypt.sh
load_env >/dev/null 2>&1 || true

REMOTE="${DB_BACKUP_REMOTE:-openfno-new:OpenFNO/database}"
CHECK_FROM="${DB_BACKUP_CHECK_FROM:-0830}"
# The first encrypted dump has none before it to compare with.
MIN_BYTES="${DB_BACKUP_MIN_BYTES:-1000000000}"
name="" size=0

record() {  # ok (true|false), what was found
  local tmp="$DESK_STATE_DIR/db-backup-check.json.part"
  printf '{"checkedAt":"%s","ok":%s,"file":"%s","bytes":%s,"detail":"%s"}\n' \
    "$(date -u +%FT%TZ)" "$1" "$name" "$size" "$(printf '%s' "$2" | tr -d '"\\' | tr '\n' ' ')" >"$tmp" \
    && mv "$tmp" "$DESK_STATE_DIR/db-backup-check.json"
}
trouble() {
  warn "database backup check: $1"
  record false "$1"
  notify "AlgoTrading" "Database backup: $1. Newest on Drive: ${name:-none}. Log: logs/db-backup-$(date +%F).log"
  exit 1
}

listing="$(rclone lsf "$REMOTE" --files-only --format sp --separator ' ' --include 'algotrading-*.tar.enc' 2>>"$LOG")" \
  || trouble "Drive could not be asked, so nobody knows whether today's backup is there"
newest="$(printf '%s\n' "$listing" | grep . | sort -k2 | tail -1)"
[ -n "$newest" ] || trouble "there is no encrypted backup on Drive"
size="${newest%% *}" name="${newest#* }"
before="$(printf '%s\n' "$listing" | grep . | sort -k2 | tail -2 | head -1)"
[ "$before" = "$newest" ] && before=""

want="$(date +%Y%m%d)"
if [ "$(date +%H%M)" -lt "$CHECK_FROM" ]; then want="$(date -d yesterday +%Y%m%d 2>/dev/null || date -v-1d +%Y%m%d)"; fi
day="${name#algotrading-}"; day="${day%%-*}"
if [ "$day" -lt "$want" ]; then
  if pgrep -f 'scripts/backup-db-to-drive\.sh' >/dev/null 2>&1; then
    trouble "today's backup is still running at $(date +%H:%M)"
  fi
  trouble "today's backup is not on Drive"
fi
least="$MIN_BYTES"
[ -z "$before" ] || least=$(( ${before%% *} * 7 / 10 ))
[ "$size" -ge "$least" ] || trouble "$name is only $size bytes, against at least $least expected"

problem="$(backup_key_problem)"
[ -z "$problem" ] || trouble "$problem, so the backup cannot be opened"
# The cut-off file ends inside a block, so openssl complains at the end: what counts
# is that the start reads as a tar file, which it does only with the right key.
magic="$({ rclone cat --count 1048576 "$REMOTE/$name" 2>>"$LOG" | backup_decrypt 2>/dev/null | head -c 262 | tail -c 5; } | tr -d '\0')"
[ "$magic" = "ustar" ] || trouble "$name is on Drive but does not open with the server's key"

say "database backup check: ok, $name is on Drive ($((size / 1000000)) MB) and opens with the key"
record true "On Drive and opens with the key"
