# Monitoring

Four things watch the desk, each for a different failure:

| Layer | Runs on | Answers | Tells |
| --- | --- | --- | --- |
| [Sentinel](sentinel.md) | the server | everything worth knowing, all day | Telegram |
| [The pager](pager.md) | the server | trouble that costs money while the owner is away | Telegram, urgent |
| Outside uptime check | Cloudflare | is the server reachable at all | Telegram |
| Grafana boards (below) | the server, loopback only | what is the state, and what was it an hour ago | nobody: it is read |

## Outside uptime check

The pager and Sentinel run on the server they watch, so when the server or its network dies they die with it.
On 1 Dec 2026 the old host suspended the account: the desk was dark for 18 hours and no alert went out.

A Cloudflare Worker with a 5-minute cron now asks, from outside:

- the desk: `GET https://www.openfno.com/api/Backend/status`. It is anonymous (`BackendController`) and served by
  the API itself, and `startedUtc` + `uptimeSeconds` is the server's clock, which must agree with Cloudflare's to
  within 10 minutes, so a cached copy fails. `/health` is not used: it is a bare `ok` and says nothing about what
  answered;
- Ira: `GET https://ira.openfno.com/healthz`, which must be `{"ok": true}`.

A Cloudflare 52x/530, any other status, a 20 s timeout or a wrong body is a failure. Two in a row send a message to
the desk's system channel through the desk's Telegram bot; while it stays down, a reminder every 30 minutes; then a
"back up" message with the downtime. Times are IST. State is kept in Workers KV and written only when it changes.

The Worker has no route on openfno.com and no public URL. Its source, deploy and test steps live with the
deployment's private configuration, not in this repository; the bot token and chat id are Worker secrets.

## Grafana boards

Prometheus, Grafana and two exporters run in docker on the server (`docker-compose.yml`). All four use the host's
network and listen on `127.0.0.1` only: the API and the exporters listen on loopback, which a container on the
bridge network cannot reach, and none of it should be reachable from outside. Grafana is opened through an SSH
tunnel (`ssh -L 3000:127.0.0.1:3000 <server>`, then <http://localhost:3000>); its admin password is
`GRAFANA_ADMIN_PASSWORD` in the server's `.env`.

The boards are provisioned from `docker/grafana/dashboards/OpenFNO/` (folder *OpenFNO*, home board *OpenFNO
overview*) and come back on every rebuild. An edit made in the UI does not survive a restart: change the JSON.

| Board | Shows |
| --- | --- |
| OpenFNO overview | API up, Dhan sign-in and when its token ends, Dhan ticks per minute and last tick, FYERS last tick, CPU, memory, swap, disk, database size and connections, API traffic, errors and p95 latency, every recorder's last write |
| OpenFNO server | uptime, CPU by mode, load, memory, swap and swapping, OOM kills, disk space, disk I/O and busy time, network, pressure stalls |
| OpenFNO API | up, requests by status, 5xx rate and share, p50/p95/p99 latency, busiest and slowest endpoints, errors by endpoint, tick latency, process CPU and memory, the feeds' reported backlog |
| OpenFNO feeds and recorders | Dhan and FYERS sign-in, each feed's last tick and ticks per minute, each feed process's heartbeat, each recorder's last write and rows per minute |
| OpenFNO database | exporter connected, size and daily growth, connections against `max_connections`, commits and rollbacks, rows written, cache hit share, disk reads, temp files, deadlocks |

Outside market hours the feed and recorder ages grow and turn red. That is expected; during a session they stay green.

### Where each number comes from

| Source | Scraped | Gives |
| --- | --- | --- |
| The API's `/metrics` (`127.0.0.1:5025`, the scrape token) | 30 s | `up`, HTTP traffic and latency (prometheus-net), tick latency, the feeds' heartbeat counts, broker sign-in |
| node-exporter (`127.0.0.1:9100`) | 30 s | CPU, memory, swap, disk, network, pressure. Only the collectors the boards read: a few hundred series |
| postgres-exporter (`127.0.0.1:9187`) | 60 s | database size and counters, plus the queries in `docker/postgres-exporter/queries.yml` |

**Broker sign-in** (`algotrading_broker_signed_in{provider}`, `algotrading_broker_session_expires_timestamp_seconds{provider}`)
comes from the API, not SQL. It is the same test as `isConnected` on `/api/Providers`: an active session whose token
has neither ended by the broker's rule (Dhan 24 hours from sign-in, FYERS 06:00 IST) nor been refused. The tokens are
encrypted at rest and the end is a rule rather than a column, so a database role could not answer it honestly.
`BrokerSessionMetrics` reads it when Prometheus scrapes, at most every 10 s; a read that fails takes the gauges off
the page (the board says *Unknown*) rather than leaving the last answer up.

**Recorders and feeds** come from the database through the exporter's queries, once a minute:

- `openfno_recorder_rows_last_minute` and `openfno_recorder_last_write_timestamp_seconds`, per table:
  `option_chain_snapshots`, `live_ticks`, `dhan_trade_packets`, `dhan_cas_packets`, `dhan_depth200_updates`.
  The newest row is looked for over three days; older reads as NaN, shown as "none in 3 days";
- `openfno_feed_ticks_last_minute` and `openfno_feed_last_tick_timestamp_seconds`, per feed (`live_ticks.SourceKey`,
  `live_quotes_latest`). Dhan and FYERS are always listed, so a feed that is off reads as 0 and an old time;
- `openfno_feed_heartbeat_last_heartbeat_timestamp_seconds` and `openfno_feed_heartbeat_running`, per feed process
  (`live_ingestor_status`);
- `openfno_db_connections` and `openfno_db_max_connections`.

All of them are a one-minute count or a newest-row lookup bounded to three days, about 75 ms per scrape on the desk.

The exporter signs in as `openfno_monitor`, made by `scripts/monitoring/monitor-db-role.sh`:

- SELECT on those seven tables and nothing else. No order, run, account, user, setting or broker session table;
- every transaction read-only, every statement stopped after 5 s, at most 3 connections;
- the password is `MONITOR_DB_PASSWORD` in `.env`, generated by the script when empty.

Roles live outside the nightly dumps (they carry data only), so a server rebuilt from a backup needs the script run
once; `scripts/aws/bootstrap.sh` lists it.

### Cost on the live server

Prometheus keeps 30 days, capped at 4 GB, and uses about 55 MB of memory; the two exporters under 10 MB each. The
API's page carries about 1,400 series once .NET's own HTTP-client, DNS and Kestrel meters are dropped at the scrape
(no board reads them), mostly the request-duration histogram per endpoint, which grows only with new routes.

### Applying a change

The desk's deploy moves the checkout and rebuilds the API, but its `docker compose up` starts only the database and
Redis. So:

- a board's JSON is picked up by Grafana within 30 s of the deploy, with nothing to do;
- a change to `docker-compose.yml`, `docker/prometheus.yml`, the datasource or the exporter's queries is applied by
  hand, outside market hours, from the checkout on the server:

```sh
./scripts/monitoring/monitor-db-role.sh        # first time, or after a rebuild
docker compose --profile monitoring up -d --force-recreate prometheus grafana node-exporter postgres-exporter
```

`--force-recreate` matters: `prometheus.yml` and `queries.yml` are mounted as single files, and git replaces a file
rather than rewriting it, so a running container keeps reading the old copy, and a plain `up -d` sees no change to
act on. Recreating these four restarts nothing else: not the database, Redis, the API or a run.

The two exporters are in the `monitoring` profile, so a plain `docker compose up -d` on a laptop starts only
Prometheus and Grafana. On Docker Desktop, host networking has to be switched on (Settings > Resources > Network).
