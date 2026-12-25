#!/usr/bin/env bash
# The daily database backup skips a day only when that day's dump file is on
# Drive. A folder beside the dumps is not a dump: rclone lists folders whatever
# --include says, and from 2 to 23 Dec 2026 that stopped every backup.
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
  cp "$ROOT/scripts/backup-db-to-drive.sh" "$T/repo/scripts/"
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
echo data >"algotrading-\$(date +%Y%m%d)-1200.tar"
STUB
  # rclone as the script uses it. Like the real one, lsf lists folders with a
  # trailing slash whatever --include says, unless --files-only is given.
  cat >"$T/bin/rclone" <<'STUB'
#!/usr/bin/env bash
cmd="$1"; shift
case "$cmd" in
  lsf)
    include='*'; files_only=0; shift
    while [ $# -gt 0 ]; do
      case "$1" in --include) include="$2"; shift 2 ;; --files-only) files_only=1; shift ;; *) shift ;; esac
    done
    for e in "$FAKE_DRIVE"/*; do
      [ -e "$e" ] || continue
      n="$(basename "$e")"
      if [ -d "$e" ]; then [ "$files_only" = 1 ] || echo "$n/"
      else case "$n" in $include) echo "$n" ;; esac; fi
    done ;;
  copy) cp "$1" "$FAKE_DRIVE/" ;;
  md5sum) md5sum "$FAKE_DRIVE/$(basename "$1")" ;;
  deletefile) rm "$FAKE_DRIVE/$(basename "$1")" ;;
esac
STUB
  printf '#!/usr/bin/env bash\nshift\nexec "$@"\n' >"$T/bin/ionice"
  chmod +x "$T/bin/"* "$T/repo/scripts/aws/migrate-db.sh"
}
run() { FAKE_DRIVE="$T/drive" DB_BACKUP_REMOTE=fake:db DB_BACKUP_KEEP="${KEEP:-30}" PATH="$T/bin:$PATH" bash "$T/repo/scripts/backup-db-to-drive.sh" >"$T/out" 2>&1; }
dumps() { if [ -f "$T/dumps" ]; then wc -l <"$T/dumps" | tr -d ' '; else echo 0; fi; }
today="algotrading-$(date +%Y%m%d)"

setup; mkdir "$T/drive/extra"; run
check "a folder beside the dumps does not stop the backup" "$? $(dumps)" "0 1"
check "the dump is on Drive" "$(if [ -f "$T/drive/$today-1200.tar" ]; then echo 1; else echo 0; fi)" "1"

setup; echo x >"$T/drive/$today-0601.tar"; run
check "a day whose dump is on Drive is skipped" "$? $(dumps)" "0 0"

setup; echo x >"$T/drive/algotrading-20200101-0600.tar"; run
check "an older day's dump does not count as today's" "$? $(dumps)" "0 1"

setup; mkdir "$T/drive/extra"
for d in 01 02 03; do echo x >"$T/drive/algotrading-202001$d-0600.tar"; done
KEEP=2 run
check "the newest two dumps are kept, and the folder is left alone" \
  "$(ls "$T/drive" | tr '\n' ' ')" "algotrading-20200103-0600.tar $today-1200.tar extra "

[ "$fails" -eq 0 ] || { echo "$fails check(s) failed"; cat "$T/out"; exit 1; }
echo "all checks passed"
