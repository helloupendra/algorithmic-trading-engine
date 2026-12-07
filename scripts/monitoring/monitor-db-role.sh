#!/usr/bin/env bash
# The read-only database role the Postgres exporter signs in with (docker-compose.yml, service
# postgres-exporter; docs/modules/monitoring.md). Safe to run again: it creates the role or brings it back in
# line with this file.
#
#   ./scripts/monitoring/monitor-db-role.sh
#
# What the role may do, and nothing else:
#   - SELECT on the seven tables docker/postgres-exporter/queries.yml reads: the recorders' market data and
#     the feeds' status. No order, run, account, user, setting or broker session table;
#   - read-only transactions, every statement stopped after 5 s, at most 3 connections.
#
# The password is MONITOR_DB_PASSWORD in .env. An empty one is generated here and saved there; recreate the
# exporter afterwards (docker compose --profile monitoring up -d --force-recreate postgres-exporter) so it signs in with it.
#
# Roles live outside the nightly dumps, which carry data only (scripts/aws/migrate-db.sh), so a server rebuilt
# from a backup needs this run once.

set -euo pipefail

REPO_ROOT="${REPO_ROOT:-$(cd "$(dirname "$0")/../.." && pwd)}"
cd "$REPO_ROOT"
ENV_FILE="${ENV_FILE:-.env}"
DB_CONTAINER="${DB_CONTAINER:-algotrading_db}"
ROLE=openfno_monitor

[ -f "$ENV_FILE" ] || { echo "no $ENV_FILE in $REPO_ROOT" >&2; exit 1; }

env_value() { grep -E "^$1=" "$ENV_FILE" | tail -1 | cut -d= -f2- | tr -d '\r' || true; }

db_user="$(env_value POSTGRES_USER)"
db_name="$(env_value POSTGRES_DB)"; db_name="${db_name:-algotrading}"
[ -n "$db_user" ] || { echo "POSTGRES_USER is not set in $ENV_FILE" >&2; exit 1; }

password="$(env_value MONITOR_DB_PASSWORD)"
if [ -z "$password" ]; then
  # Hex: nothing in it needs quoting in a connection string.
  password="$(openssl rand -hex 24)"
  tmp="$(mktemp "$ENV_FILE.XXXXXX")"
  trap 'rm -f "$tmp"' EXIT
  if grep -qE '^MONITOR_DB_PASSWORD=' "$ENV_FILE"; then
    awk -v value="$password" '/^MONITOR_DB_PASSWORD=/ { print "MONITOR_DB_PASSWORD=" value; next } { print }' "$ENV_FILE" > "$tmp"
  else
    { cat "$ENV_FILE"; printf '\n# Read-only role of the Postgres exporter (scripts/monitoring/monitor-db-role.sh).\nMONITOR_DB_PASSWORD=%s\n' "$password"; } > "$tmp"
  fi
  # Written through the existing file, so its owner and mode stay as they were.
  cat "$tmp" > "$ENV_FILE"
  echo "generated MONITOR_DB_PASSWORD and saved it in $ENV_FILE"
fi

# The password travels on stdin, never on a command line another process could read.
docker exec -i "$DB_CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U "$db_user" -d "$db_name" <<SQL
\set role $ROLE
\set pw '$password'
\set db $db_name
SELECT format('CREATE ROLE %I LOGIN', :'role')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'role') \gexec
ALTER ROLE :"role" WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT
  CONNECTION LIMIT 3 PASSWORD :'pw';
ALTER ROLE :"role" SET default_transaction_read_only = on;
ALTER ROLE :"role" SET statement_timeout = '5s';
GRANT CONNECT ON DATABASE :"db" TO :"role";
GRANT USAGE ON SCHEMA public TO :"role";
-- Start from nothing, so a table dropped from this list is really taken away.
REVOKE ALL ON ALL TABLES IN SCHEMA public FROM :"role";
-- Whole tables: TimescaleDB copies a hypertable's grants to its compressed twin, which has other columns,
-- so a column-level grant on live_ticks fails there.
GRANT SELECT ON option_chain_snapshots, live_ticks, live_quotes_latest, live_ingestor_status,
  dhan_trade_packets, dhan_cas_packets, dhan_depth200_updates TO :"role";
SQL

echo "role $ROLE is ready on $db_name"
