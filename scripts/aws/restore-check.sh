#!/usr/bin/env bash
# Proves a database backup can be restored, without touching the desk's database:
#
#   ./scripts/aws/restore-check.sh [algotrading-<stamp>.tar.enc]     (default: the newest on Drive)
#
# Downloads the encrypted dump from Drive, opens it with the backup key, and loads it
# into a throw-away TimescaleDB container of the same image, with no network and with
# limits on its CPU and memory. The tables' layout is read from the live database
# (the real restore takes it from the migrations). Then:
#   - pg_restore must report no error, and each hypertable must take exactly the rows
#     the dump says it holds;
#   - every primary key, unique index and foreign key is built on the loaded rows;
#   - every table is counted beside the live one (which has moved on since the dump);
#   - the data-protection keys in it are compared with the server's.
# The container, its volume and the unpacked files are removed at the end, whatever
# happened. Needs about 60 GB of free disk and runs for an hour or two: at night, by hand.
#
# Not covered: the days the dump leaves to the Drive archive (migrate-db.sh
# --leave-archived), which archive_to_drive.py counts against its own manifest.
set -euo pipefail
cd "$(dirname "$0")/../.."
. scripts/lib/backup-crypt.sh
REMOTE="${DB_BACKUP_REMOTE:-openfno-new:OpenFNO/database}"
LIVE=algotrading_db BOX=openfno-restore-check DB=algotrading
NEED_GB="${RESTORE_CHECK_NEED_GB:-60}"
say() { printf '%s  %s\n' "$(date '+%H:%M:%S')" "$1"; }
die() { say "RESTORE CHECK FAILED: $1" >&2; exit 1; }

problem="$(backup_key_problem)"; [ -z "$problem" ] || die "$problem"
free_gb="$(df -Pk "$HOME" | awk 'NR==2 {print int($4 / 1048576)}')"
[ "$free_gb" -ge "$NEED_GB" ] || die "only $free_gb GB of disk is free, $NEED_GB needed"
if docker inspect "$BOX" >/dev/null 2>&1; then die "a container called $BOX is already there"; fi
name="${1:-$(rclone lsf "$REMOTE" --files-only --include 'algotrading-*.tar.enc' | sort | tail -1)}"
[ -n "$name" ] || die "there is no encrypted backup on Drive"

umask 077
work="$(mktemp -d "$HOME/.restore-check.XXXXXX")"
clean() {
  docker rm -f -v openfno-restore-check >/dev/null 2>&1 || true
  docker volume rm openfno-restore-check >/dev/null 2>&1 || true
  rm -rf "${work:?}"
}
trap clean EXIT

say "downloading $name from Drive ..."
rclone copy "$REMOTE/$name" "$work/"
say "opening it with the key ..."
mkdir "$work/open"
backup_decrypt <"$work/$name" | tar -xf - -C "$work/open" || die "it does not open with the key"
rm -f "${work:?}/${name:?}"
[ -f "$work/open/algotrading.dump" ] || die "there is no algotrading.dump inside"

say "starting an empty database beside the desk's ..."
docker run -d --name "$BOX" --network none --cpus 2 --memory 4g --shm-size 512m -v "$BOX:/var/lib/postgresql/data" \
  -e POSTGRES_HOST_AUTH_METHOD=trust "$(docker inspect "$LIVE" --format '{{.Image}}')" \
  postgres -c shared_preload_libraries=timescaledb -c timescaledb.telemetry_level=off -c fsync=off -c full_page_writes=off \
  -c synchronous_commit=off -c autovacuum=off -c max_wal_size=8GB -c shared_buffers=1GB -c maintenance_work_mem=512MB >/dev/null
box() { docker exec -i "$BOX" "$@"; }
live() { docker exec -i "$LIVE" "$@"; }
sql() { box psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -qAtc "$1" </dev/null; }
live_sql() { live psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -qAtc "$1" </dev/null; }
# The image starts a first server to set itself up, stops it, and starts the real one.
for _ in $(seq 90); do
  if grep -q 'PostgreSQL init process complete' < <(docker logs "$BOX" 2>&1) && box pg_isready -U postgres -q </dev/null; then break; fi
  sleep 1
done
box pg_isready -U postgres -q </dev/null || die "the empty database did not start"
box psql -U postgres -v ON_ERROR_STOP=1 -qc "CREATE DATABASE $DB" </dev/null
sql "CREATE EXTENSION IF NOT EXISTS timescaledb" 2>/dev/null

schema() { live pg_dump -U postgres -d "$DB" --schema-only --schema=public --no-owner --no-privileges --section="$1" </dev/null | sed '/^CREATE SCHEMA public;$/d'; }
schema pre-data | box psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -q >/dev/null
while IFS='|' read -r table column every; do
  sql "SET client_min_messages = error; SELECT create_hypertable('public.\"$table\"', '$column', chunk_time_interval => interval '$every', create_default_indexes => false)" >/dev/null
done < <(live_sql "select hypertable_name, column_name, time_interval from timescaledb_information.dimensions where hypertable_schema = 'public'")

say "loading the dump ..."
box pg_restore -U postgres -d "$DB" --data-only --disable-triggers --no-owner <"$work/open/algotrading.dump" || die "pg_restore reported errors (above)"
for file in "$work"/open/hypertables/*.copy.gz; do
  table="$(basename "$file" .copy.gz)"
  want="$(cat "$work/open/hypertables/$table.rows")"
  got="$(gzip -dc "$file" | box psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -c "COPY public.\"$table\" ($(cat "$work/open/hypertables/$table.columns")) FROM STDIN")"
  [ "${got##COPY }" = "$want" ] || die "$table took '${got##COPY }' rows of the dump's $want"
  say "  $table: $want rows, as many as the dump holds"
done
say "building every key and index on the loaded rows ..."
# pg_dump writes every key as ALTER TABLE ONLY, which TimescaleDB refuses on a hypertable; no table here has children of its own.
schema post-data | sed 's/^ALTER TABLE ONLY /ALTER TABLE /' | box psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -q >/dev/null || die "a key or an index could not be built (above)"
layout="select (select count(*) from pg_constraint c join pg_class r on r.oid = c.conrelid where r.relnamespace = 'public'::regnamespace and c.contype in ('p', 'u', 'f')) || ' keys and ' || (select count(*) from pg_indexes where schemaname = 'public') || ' indexes'"
built="$(sql "$layout")" has="$(live_sql "$layout")"
[ "$built" = "$has" ] || die "built $built; the live database has $has"
say "  $built, as many as the live database has"

say "counting every table beside the live one ..."
tables=0 rows=0 short=""
printf '%-42s %14s %14s\n' table restored live
while read -r table; do
  a="$(sql "select count(*) from public.\"$table\"")" b="$(live_sql "select count(*) from public.\"$table\"")"
  tables=$((tables + 1)) rows=$((rows + a)) note=""
  [ ! -f "$work/open/hypertables/$table.archived-before" ] || note="   (earlier days are in the Drive archive)"
  printf '%-42s %14s %14s%s\n' "$table" "$a" "$b" "$note"
  if [ "$a" = 0 ] && [ "$b" != 0 ] && [ -z "$note" ]; then short="$short $table"; fi
done < <(live_sql "select table_name from information_schema.tables where table_schema='public' and table_type='BASE TABLE' and table_name not in ('live_ticks','market_ticks','__EFMigrationsHistory') order by 1")
[ -z "$short" ] || die "empty in the backup, but not live:$short"

keys=0
for key in "$HOME"/.aspnet/DataProtection-Keys/*.xml; do
  cmp -s "$key" "$work/open/DataProtection-Keys/$(basename "$key")" || die "the data-protection key $(basename "$key") is not the server's"
  keys=$((keys + 1))
done
say "RESTORE CHECK OK: $name, $tables tables, $rows rows, $keys data-protection keys the same as the server's"
