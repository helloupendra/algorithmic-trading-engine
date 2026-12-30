#!/usr/bin/env bash
# Daily: the whole database to Google Drive, encrypted and verified.
#
# scripts/aws/migrate-db.sh dump writes algotrading-<stamp>.tar: every table
# except the raw ticks, plus the ASP.NET data-protection keys that decrypt the
# stored broker credentials and the trading PIN. This encrypts it (AES-256, the key
# in its own file: scripts/lib/backup-crypt.sh), opens the result again and compares
# it with the dump, uploads algotrading-<stamp>.tar.enc to DB_BACKUP_REMOTE (default
# openfno-new:OpenFNO/database), compares the Drive copy's MD5 with the server's,
# removes the server copy only when they match, and keeps the newest DB_BACKUP_KEEP
# (default 30) encrypted dumps on Drive. Without a key it uploads nothing and says so.
# A day that already has its dump there is skipped, so a second run the same day does
# nothing. The dumps of before 31 Dec 2026 (.tar, not encrypted) are not counted and
# not deleted here.
#
# check-db-backup.sh asks Drive itself later in the morning whether the day's backup
# is there and opens, so a run that never happened is heard of too.
#
# The raw ticks reach Drive every morning through archive-to-drive.sh, so the
# two jobs together cover what the database holds. So does the option chain
# since 2 Dec 2026: the dump (--leave-archived) carries only the days that
# archive does not hold yet, and leaves the rest to it (2.3 GB a day less). The
# 200-level depth (dhan_depth200_updates), the stock-option contracts' minute
# bars (option_contract_bars), the US listings' minute bars (dhan_global_bars)
# and the NIFTY future's trades for the footprint (dhan_trade_packets) are left
# to the archive the same way.
# Secrets in .env are not copied. Restore: ./scripts/aws/migrate-db.sh restore
# <file.tar.enc>, which loads those tables' earlier days back from the archive.
# scripts/aws/restore-check.sh proves one opens, in a throw-away database.
#
# Run every morning by archive-to-drive.sh (cron, 06:00 IST), right after the
# day's market-data archive, so both backups happen together while no market is
# open; by hand with no arguments. Setup notes are kept outside the public repo.
set -uo pipefail
cd "$(dirname "$0")/.." || exit 1
REPO_ROOT="$PWD"
LOG="$REPO_ROOT/logs/db-backup-$(date +%F).log"
mkdir -p "$REPO_ROOT/logs"
. scripts/lib/desk-common.sh
. scripts/lib/backup-crypt.sh
load_env >/dev/null 2>&1 || true
# The archive's manifest lives where the desk keeps its state (as in archive-to-drive.sh).
export DESK_STATE_DIR

REMOTE="${DB_BACKUP_REMOTE:-openfno-new:OpenFNO/database}"
KEEP="${DB_BACKUP_KEEP:-30}"

fail() {
  warn "database backup to Drive FAILED: $1 — see $LOG"
  notify "AlgoTrading" "Database backup to Drive FAILED at $(date '+%H:%M'): $1. Log: logs/db-backup-$(date +%F).log"
  exit 1
}

# The dump is readable by this user only from the moment it is written.
umask 077
echo "== $(date '+%F %T') database backup -> $REMOTE" >>"$LOG"
problem="$(backup_key_problem)"
[ -z "$problem" ] || fail "$problem, so nothing was dumped or uploaded"
{
  rclone lsf "$REMOTE" >/dev/null 2>&1 || { echo "cannot reach $REMOTE"; exit 3; }
} >>"$LOG" 2>&1 || fail "Drive cannot be reached (token?)"

# Files only: rclone lists every folder whatever --include says, and a folder
# beside the dumps (extra/, 2 Dec 2026) read as "today's dump is there" for three
# weeks, so no dump was made.
today="algotrading-$(date +%Y%m%d)-"
there="$(rclone lsf "$REMOTE" --files-only --include "${today}*.tar.enc" 2>>"$LOG" | sort | tail -1)"
if [ -n "$there" ]; then
  echo "today's dump is already on Drive: $there; nothing to do" >>"$LOG"
  exit 0
fi

# The dump reads the database through docker; nice and ionice keep the live
# desk ahead of it. </dev/null so docker exec -i never reads this script's stdin.
nice -n 10 ionice -c3 ./scripts/aws/migrate-db.sh dump --leave-archived </dev/null >>"$LOG" 2>&1 || fail "the dump did not finish"
file="$(ls -t algotrading-*.tar 2>/dev/null | head -1)"
[ -n "$file" ] || fail "no dump file was written"

# Opened again before anything is removed: a backup that does not open is not one.
plain_sha="$(backup_sha256 <"$file")"
if ! backup_encrypt <"$file" >"$file.enc.part" 2>>"$LOG"; then
  rm -f "$file.enc.part"
  fail "$file could not be encrypted (nothing was uploaded; the server copy is kept)"
fi
opened_sha="$(backup_decrypt <"$file.enc.part" 2>>"$LOG" | backup_sha256)"
if [ -z "$plain_sha" ] || [ "$plain_sha" != "$opened_sha" ]; then
  rm -f "$file.enc.part"
  fail "$file did not open again after encrypting (nothing was uploaded; the server copy is kept)"
fi
mv "$file.enc.part" "$file.enc"
rm -f "$file"
file="$file.enc"
size="$(du -h "$file" | cut -f1)"
echo "encrypted, and opened again with the key: the same $size (sha256 $plain_sha)" >>"$LOG"

{
  echo "uploading $file ($size)"
  # Google answers a full-speed upload of a 5 GB file from this server with HTTP 429 ("Sorry…", its
  # automated-traffic page) after about two minutes, at rclone's default chunk size too (23–24 Nov 2026);
  # at 3 MB/s it goes through (about 27 minutes for 4.8 GB).
  rclone copy "$file" "$REMOTE/" --bwlimit "${DB_BACKUP_BWLIMIT:-3M}" --retries 2
} >>"$LOG" 2>&1 || fail "the upload of $file did not finish (the server copy is kept)"

local_md5="$(md5sum "$file" | cut -d' ' -f1)"
drive_md5="$(rclone md5sum "$REMOTE/$file" 2>>"$LOG" | cut -d' ' -f1)"
if [ -z "$drive_md5" ] || [ "$local_md5" != "$drive_md5" ]; then
  fail "the Drive copy of $file does not match (server $local_md5, Drive ${drive_md5:-none}; the server copy is kept)"
fi
rm -f "$file"
echo "verified $file (md5 $local_md5); the server copy was removed" >>"$LOG"

# Keep the newest KEEP dumps; the names sort by date (algotrading-YYYYMMDD-HHMM.tar.enc).
old="$(rclone lsf "$REMOTE" --files-only --include 'algotrading-*.tar.enc' 2>>"$LOG" | sort -r | tail -n +"$((KEEP + 1))")"
for f in $old; do
  rclone deletefile "$REMOTE/$f" >>"$LOG" 2>&1 && echo "removed old dump $f" >>"$LOG"
done

say "database backup to Drive: ok, $file ($size) encrypted and verified; keeping the newest $KEEP"
notify "AlgoTrading" "Database backup to Drive: $file ($size) encrypted, copied and verified."
