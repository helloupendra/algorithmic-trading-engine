# PostgreSQL integration tests

Manual-order transaction tests use the actual trading database model and paper
booking services. They verify that fill events see the committed protective
levels and that a failed or cancelled protection write rolls back the signal,
order and position together.

Set `OPENFNO_TEST_POSTGRES` to a **disposable PostgreSQL test server** using a role
that can create databases, then run:

```sh
dotnet test tests/AlgoTrading.IntegrationTests/AlgoTrading.IntegrationTests.csproj
```

The stored-history inventory (`CandleCoverageStoreTests`, on the same variable) checks
the counter's SQL: the skip scan lists every (symbol, resolution) in the index's own
order across batches, the primary-key range finds the pairs of new candles, a recount
replaces or removes a pair's row, and the counter run minute by minute, through a
backfill, a new pair and a deleted one, ends equal to the GROUP BY the coverage endpoint
used to run per request.

Authentication tests cover concurrent refresh, logout/revoke races, reuse, family
isolation, the unique active-token index, and rollback on failure or cancellation.

Each case creates and drops its own `manual_order_test_<guid>` or
`auth_session_test_<guid>` database. The
application's connection strings and local settings are not read. Do not point
this variable at a production server. Without the variable these cases are
reported as skipped; CI runs them with its own PostgreSQL service.

The tests use `EnsureCreated` to exercise current entity mappings and transaction
behavior. The session migration also runs its actual Up/Down commands against a
minimal predecessor auth schema and verifies credential invalidation. These tests
do not validate the complete migration history or TimescaleDB extensions.

## Expanded CI

`OPENFNO_TEST_TIMESCALE` runs the complete migration history on a fresh TimescaleDB
server (the production PostgreSQL major version is 15), then rehearses the latest
empty-table downgrade/re-upgrade while preserving a pre-existing account. Each
run creates and drops a uniquely named database. This does not claim that every
historical destructive migration can be reversed with production data.

The same server also checks the 200-level depth table (`DhanDepth200StoreTests`):
the migration leaves `dhan_depth200_updates` a hypertable of one-day chunks, a
batch stored twice is stored once, a book is rebuilt from its snapshot and
changes, and the read and the size query give the same answers after the day's
chunk is compressed.

And the US stocks tables (`DhanGlobalStoreTests`): `dhan_global_bars` is a
hypertable of one-day chunks, a night posted twice, or a minute posted again by a
second recorder process, is merged rather than doubled, and the bars, the session
rows and the size query read the same after the night's chunk is compressed.

And the footprint's trades table (`DhanTradesStoreTests`): `dhan_trade_packets`
is a hypertable of one-day chunks, a batch posted twice is stored once, and the
minute read (in arrival order, cut at its limit) and the day's counts (volume
placed, packets that merged several trades) give the same answers after the
day's chunk is compressed.

And the five-year stock backfill's store (`DhanStockBackfillStoreTests`): the F&O
stocks and their Dhan cash ids, the raw candle insert against the unique index,
the stored-day reads its resume rule uses, option bars stored once, a finished
window compressed with its rows and bytes measured, a repeat insert into the
compressed chunk that writes only the new minute, and the cursor, the pause and
the answers with no bars (`dhan_empty_answers`, an early one only once asked
again) read back from a new context.

`OPENFNO_TEST_REDIS` runs the actual Redis consumer-group implementation against a
disposable Redis 7 server: failed delivery, replacement-consumer reclaim, successful
acknowledgement and malformed-message dead-letter handling. It owns only random
`test:<guid>` stream keys and removes them afterward.

The Playwright job (`cd web && npx playwright test`) starts the production login and
manual-ticket UI with a test-only HTTP host and fresh PostgreSQL database. Real
auth/session/module policies, manual-order controllers and booking transactions are
used. Prices and risk acceptance are fixture inputs; no broker or live runner is
registered. It exercises lost-response/reload recovery, protected fills, denied
accounts, cross-tab logout and renderer compatibility. Browser traces/screenshots
are retained on failure. This targeted host is never deployed with the API.

The backtest project now books a deterministic replay round trip through the paper
service, including retry deduplication, future/live price isolation and realized
P&L. The Python suite independently exercises full strategy/replay/ledger behavior.
