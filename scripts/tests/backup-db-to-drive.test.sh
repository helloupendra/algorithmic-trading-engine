#!/usr/bin/env bash
# The daily database backup skips a day only when that day's dump file is on
# Drive. A folder beside the dumps is not a dump: rclone lists folders whatever
# --include says, and from 2 to 23 Dec 2026 that stopped every backup.
#
# What reaches Drive is encrypted and opens with the key; without a key, or when the
# encrypted file does not open again, nothing is uploaded. The dumps of before the
# encryption are neither counted nor deleted. Then the morning check
# (check-db-backup.sh), which asks Drive rather than the log.
#
# Runs the real script in a scratch checkout, with rclone, the dump and the
# notifier stubbed. "Drive" is a folder.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
T="$(mktemp -d)"
trap 'rm -rf "$T"' EXIT
fails=0
check() { if [ "$2" = "$3" ]; then echo "ok   - $1"; else echo "FAIL - $1: expected '$3', got '$2'"; fails=$((fails + 1)); fi; }

setup() {
  rm -rf "${T:?}/repo" "${T:?}/drive" "${T:?}/bin" "${T:?}/dumps"
  mkdir -p "$T/repo/scripts/lib" "$T/repo/scripts/aws" "$T/drive" "$T/bin"
  cp "$ROOT/scripts/backup-db-to-drive.sh" "$ROOT/scripts/check-db-backup.sh" "$T/repo/scripts/"
  cp "$ROOT/scripts/lib/backup-crypt.sh" "$T/repo/scripts/lib/"
  mkdir -p "$T/repo/state"
  echo "test-key-0123456789-0123456789-0123456789" >"$T/key"; chmod 600 "$T/key"
  cat >"$T/repo/scripts/lib/desk-common.sh" <<'STUB'
DESK_STATE_DIR="$REPO_ROOT/state"
load_env() { :; }
say() { echo "say: $*"; }
warn() { echo "warn: $*"; }
notify() { echo "notify: $*"; }
STUB
  cat >"$T/repo/scripts/aws/migrate-db.sh" <<STUB
#!/usr/bin/env bash
echo run >>"$T/dumps"
echo rows >"$T/algotrading.dump"
tar -cf "algotrading-\$(date +%Y%m%d)-1200.tar" -C "$T" algotrading.dump
STUB
  # rclone as the script uses it. Like the real one, lsf lists folders with a
  # trailing slash whatever --include says, unless --files-only is given.
  cat >"$T/bin/rclone" <<'STUB'
#!/usr/bin/env bash
cmd="$1"; shift
case "$cmd" in
  lsf)
    include='*'; files_only=0; sizes=0; shift
    [ -z "${FAKE_DRIVE_DOWN:-}" ] || exit 1
    while [ $# -gt 0 ]; do
      case "$1" in --include) include="$2"; shift 2 ;; --files-only) files_only=1; shift ;; --format) sizes=1; shift 2 ;; --separator) shift 2 ;; *) shift ;; esac
    done
    for e in "$FAKE_DRIVE"/*; do
      [ -e "$e" ] || continue
      n="$(basename "$e")"
      if [ -d "$e" ]; then [ "$files_only" = 1 ] || echo "$n/"
      else case "$n" in $include) if [ "$sizes" = 1 ]; then echo "$(wc -c <"$e" | tr -d ' ') $n"; else echo "$n"; fi ;; esac; fi
    done ;;
  copy) cp "$1" "$FAKE_DRIVE/" ;;
  cat) head -c "$2" "$FAKE_DRIVE/$(basename "$3")" ;;
  md5sum) md5sum "$FAKE_DRIVE/$(basename "$1")" ;;
  deletefile) rm "$FAKE_DRIVE/$(basename "$1")" ;;
esac
STUB
  printf '#!/usr/bin/env bash\nshift\nexec "$@"\n' >"$T/bin/ionice"
  chmod +x "$T/bin/"* "$T/repo/scripts/aws/migrate-db.sh"
}
script() { FAKE_DRIVE="$T/drive" DB_BACKUP_REMOTE=fake:db DB_BACKUP_KEEP="${KEEP:-30}" DB_BACKUP_KEY_FILE="${KEY:-$T/key}" DB_BACKUP_MIN_BYTES="${MIN:-100}" \
  DB_BACKUP_CHECK_FROM=0000 DESK_STATE_DIR="$T/repo/state" PATH="$T/bin:$PATH" bash "$T/repo/scripts/$1" >"$T/out" 2>&1; }
run() { script backup-db-to-drive.sh; }
verify() { script check-db-backup.sh; }
yes_no() { if "$@" >/dev/null 2>&1; then echo yes; else echo no; fi; }
dumps() { if [ -f "$T/dumps" ]; then wc -l <"$T/dumps" | tr -d ' '; else echo 0; fi; }
today="algotrading-$(date +%Y%m%d)"
open_it() { openssl enc -d -aes-256-cbc -pbkdf2 -iter 200000 -md sha256 -in "$1" -pass "file:$2"; }

setup; mkdir "$T/drive/extra"; run
check "a folder beside the dumps does not stop the backup" "$? $(dumps)" "0 1"
check "the dump is on Drive" "$(if [ -f "$T/drive/$today-1200.tar.enc" ]; then echo 1; else echo 0; fi)" "1"

setup; echo x >"$T/drive/$today-0601.tar.enc"; run
check "a day whose dump is on Drive is skipped" "$? $(dumps)" "0 0"
check "and the log names the dump it found" "$(yes_no grep -q "already on Drive: $today-0601.tar.enc" "$T"/repo/logs/db-backup-*.log)" "yes"

setup; echo x >"$T/drive/algotrading-20200101-0600.tar.enc"; run
check "an older day's dump does not count as today's" "$? $(dumps)" "0 1"

setup; mkdir "$T/drive/extra"
for d in 01 02 03; do echo x >"$T/drive/algotrading-202001$d-0600.tar.enc"; done
echo x >"$T/drive/algotrading-20191231-0600.tar"
KEEP=2 run
check "the newest two dumps are kept; the folder and the dump of before the encryption are left alone" \
  "$(ls "$T/drive" | tr '\n' ' ')" "algotrading-20191231-0600.tar algotrading-20200103-0600.tar.enc $today-1200.tar.enc extra "

setup; run
check "the dump on Drive is encrypted" "$(yes_no tar -tf "$T/drive/$today-1200.tar.enc")" "no"
check "it opens with the key, and the rows are inside" "$(open_it "$T/drive/$today-1200.tar.enc" "$T/key" 2>/dev/null | tar -xOf - algotrading.dump)" "rows"
echo "another-key-0123456789-0123456789-0123456789" >"$T/key2"
check "it does not open with another key" "$(open_it "$T/drive/$today-1200.tar.enc" "$T/key2" 2>/dev/null | tar -xOf - algotrading.dump 2>/dev/null)" ""
check "no dump is left on the server, open or encrypted" "$(find "$T/repo" -name 'algotrading-*' | wc -l | tr -d ' ')" "0"

for bad in missing short open; do
  setup; key="$T/key-$bad"
  case "$bad" in
    missing) : ;;
    short) echo abc >"$key"; chmod 600 "$key" ;;
    open) cp "$T/key" "$key"; chmod 644 "$key" ;;
  esac
  KEY="$key" run
  check "a backup key that is $bad: nothing dumped, nothing uploaded, and it says so" \
    "$? $(dumps) $(ls "$T/drive" | wc -l | tr -d ' ') $(yes_no grep -q '^notify: .*FAILED' "$T/out")" "1 0 0 yes"
done

# An openssl that writes something the key does not open.
setup; printf '#!/usr/bin/env bash\ncase "$*" in *"enc -aes"*) cat >/dev/null; echo junk ;; *) exec "%s" "$@" ;; esac\n' "$(command -v openssl)" >"$T/bin/openssl"; chmod +x "$T/bin/openssl"
run
check "an encrypted file that does not open again is not uploaded, and the dump is kept" \
  "$? $(ls "$T/drive" | wc -l | tr -d ' ') $(find "$T/repo" -name 'algotrading-*.tar' | wc -l | tr -d ' ') $(yes_no grep -q '^notify: .*did not open again' "$T/out")" "1 0 1 yes"

echo "the morning check"
setup; run; verify
check "a backup made today that opens is ok, without a message" "$? $(yes_no grep -q '^notify' "$T/out")" "0 no"
check "and the console can read it" "$(yes_no grep -q "\"ok\":true,\"file\":\"$today-1200.tar.enc\"" "$T/repo/state/db-backup-check.json")" "yes"
setup; mkdir "$T/drive/extra"; echo x >"$T/drive/$today-0600.tar"; verify
check "an unencrypted dump and a folder are not today's backup" "$? $(yes_no grep -q '^notify: .*no encrypted backup' "$T/out")" "1 yes"
setup; run; mv "$T/drive/$today-1200.tar.enc" "$T/drive/algotrading-20200101-1200.tar.enc"; verify
check "yesterday's backup is not today's" "$? $(yes_no grep -q "^notify: .*today's backup is not on Drive" "$T/out")" "1 yes"
check "and the console says so too" "$(yes_no grep -q '"ok":false' "$T/repo/state/db-backup-check.json")" "yes"
setup; run; head -c 100000 /dev/zero >"$T/drive/algotrading-20200101-1200.tar.enc"; verify
check "a backup far smaller than the one before is trouble" "$? $(yes_no grep -q '^notify: .*bytes, against' "$T/out")" "1 yes"
setup; run; KEY="$T/key2"; chmod 600 "$T/key2"; verify; code=$?; unset KEY
check "a backup the server's key does not open is trouble" "$code $(yes_no grep -q '^notify: .*does not open' "$T/out")" "1 yes"
setup; run; FAKE_DRIVE_DOWN=1 verify
check "Drive that cannot be asked is trouble, never ok" "$? $(yes_no grep -q '^notify: .*could not be asked' "$T/out")" "1 yes"

[ "$fails" -eq 0 ] || { echo "$fails check(s) failed"; cat "$T/out"; exit 1; }
echo "all checks passed"
