# Ira's data gateway

A small, read-only API through which Ira, the owner's assistant on her own server, answers questions from the desk's
data: Dhan's news and market movers, company fundamentals, technical indicators, the option chain, prices, the desk
today (its live runs, open positions, incidents and risk), the paper runs' history, and the desk server's own health.
`GET /api/data/…`, opened by a dedicated data token and nothing else. Since 20 Dec 2026 a token carries
[scopes](#scopes), so an outside assistant such as Muse (Meta) can be given the desk and the market without the server.

The market data is not copied into Ira's memory. Copies go stale, drift from the source and cost a sync job each; the
desk already keeps every row with its own time. Ira asks the desk when a question needs it, and keeps only the
[catalog](#catalog) as a note, so she knows what she can ask for.

Every answer is shaped for a language model to read in one go:

- **bounded**: about 20–50 rows by default, a hard cap on every endpoint, and `truncated: true` when more matched;
- **rounded**: prices and rupees to 2 decimals, percentages to 2, IV to 1, ratios to 2;
- **self-explaining**: field names carry their unit or zone (`changePercent`, `marketCapCr`, `seenIst`, `oiChange`);
- **dated and sourced**: `asOfIst` is the data's own time (the newest headline's, the snapshot's, the last bar's), never
  the request's, and `source` says where it came from.

## At a glance

| Endpoint | Scope | Answers | Main parameters | Default / cap |
| --- | --- | --- | --- | --- |
| `GET /api/data/catalog` | every token | What each endpoint the token opens answers, and the date coverage of its data | none | — |
| `GET /api/data/news` | market | Dhan's headlines, newest first; full-text search | `q`, `symbol`, `sentiment`, `from`, `to`, `limit` | 20 / 50 rows; 7 / 92 days |
| `GET /api/data/movers` | market | One quarter-hour movers snapshot, by ranking | `category`, `segment`, `at`, `limit` | 20 rows (5 each for all) / 50 |
| `GET /api/data/company-info` | market | An F&O stock's fundamentals and holding change | `symbol`, `weeks` | 13 / 260 weeks |
| `GET /api/data/technical` | market | Dhan's indicators now (proxied) | `symbol`, `interval` | — |
| `GET /api/data/option-chain` | market | A chain at a moment, ATM ± N strikes, PCR, max pain | `underlying`, `expiry`, `at`, `strikes` | 10 / 25 each side |
| `GET /api/data/price-history` | market | OHLC per day, or one day's 5/15-minute bars | `symbol`, `interval`, `from`, `to`, `date`, `limit` | 50 days or 75 bars / 100; 1,830 days |
| `GET /api/data/runs` | desk | Paper runs' P&L by day, strategy, run, or a day's trades | `view`, `from`, `to`, `date`, `strategy`, `account`, `limit` | 50 / 100 rows; 7 / 31 days |
| `GET /api/data/desk` | desk | The desk today: markets, each account's P&L and the headline, kill switch, feeds' freshness, open incidents | none | — |
| `GET /api/data/live-runs` | desk | Today's runs: P&L, lots, open legs, configured risk rules | `state`, `account`, `strategy`, `limit` | 50 / 100 |
| `GET /api/data/positions` | desk | Today's open legs: contract, lots, entry, price and when it was taken, unrealized | `account`, `strategy`, `underlying`, `limit` | 100 / 200 |
| `GET /api/data/incidents` | desk | Sentinel's incidents, open or since a day, text masked | `state`, `since`, `severity`, `limit` | 20 / 50; 31 days |
| `GET /api/data/risk` | desk | Kill switch, limits, each live run's net today against the daily-loss limit | `account` | — |
| `GET /api/data/server` | server | The desk server's health and configuration: host, services, deploy, database, feeds, archive | none | 10 tables; 10 feeds |

Conventions, the same everywhere:

- **Times** are IST. A day is `yyyy-MM-dd` (or `today`, `yesterday`); a moment is `yyyy-MM-dd HH:mm` IST, an ISO time
  with its offset, `now`, or a bare date (that day's end). A time of day is `HH:mm`.
- **Symbols** are checked against the instrument master before any query: `RELIANCE`, `NIFTY`, `BANKNIFTY`,
  `NSE:RELIANCE-EQ`. One it does not hold is refused, with examples.
- **Parameters are strict.** An unknown one (`limt=5`), one given twice, a number out of range or a date that does not
  parse is a 400 that names what is accepted, so a model can correct itself on the next call.
- **The envelope**: `dataset`, `asOfIst`, `source`, `query` (the parameters as understood: the resolved symbol, the
  dates, the limit), `rows`, `truncated`, `note`, and `items`, `data` or `summary`. Nulls are left out.
- **Refusals** are `{ "error": "…" }`: 400 a parameter, 401 the token, 403 an endpoint outside the token's scopes,
  404 nothing recorded, 429 too many calls (`Retry-After`), 502 Dhan did not answer (technical only), 503 a query
  stopped at the timeout.

## The credential

A **data token**: `irad_` and 32 random bytes in base64url (48 characters), sent as `Authorization: Bearer irad_…`.

| Property | How |
| --- | --- |
| Stored hashed | Only its SHA-256 (`ira_data_tokens.TokenHash`, unique). The token is in the answer that made it and nowhere else: not in a table, a log line or the activity log. 256 random bits need no salt or slow hash. |
| Made and revoked by an admin | `POST /api/Ira/data-tokens`, `DELETE /api/Ira/data-tokens/{id}`. The tokens are the desk's, not one admin's: any admin lists and revokes any of them. At most `DataGateway:MaxTokens` (5) working at once. |
| Optional expiry | `expiresInDays`, 1 to 366; left out, it works until revoked. An expired token answers 401 "has expired". |
| Tied to its maker | It works only while the admin who made it is an active admin, and revoking that admin's sessions (a password change or reset, disabling the account) revokes the data tokens he made, as it does his phone tokens. |
| Every call logged | In the activity log, module `ira-data`: accepted and refused alike. See [below](#activity-log). |
| Rate-limited per token | 30 calls a minute (sliding window) and 2 at once per token, 4 at once across all tokens; over a limit, 429 at once with `Retry-After`, nothing queues. |
| Opens the gateway only | The `GET /api/data/…` of its [scopes](#scopes), and nothing else: no write, no run started or stopped, no user record, no secret. |

**Why a scheme of its own** (`IraData`, `Security/IraDataAuthentication.cs`) and not a Service-role account with a
`data:read` scope: a Service JWT passes the platform's fallback policy (every `[Authorize]` endpoint) and every
`Roles = Admin,Service` endpoint, which include writes (the engine's ticks, the Dhan recorders' rows). A scope claim
would have to be remembered on each of those, and a forgotten one is an open door. A scheme of its own cannot be
forgotten:

1. the scheme is not the default one, so no endpoint consults it unless its policy names it, and only the `IraData`
   policy does, which only `DataGatewayController` carries (a unit test walks every controller to keep it so, and checks
   every gateway action is a GET);
2. the console's JWT handler leaves a bearer that starts with `irad_` alone, so on any other endpoint a data token is no
   credential at all: 401, as with none;
3. the principal it builds has no user id and no role, so a role check or an account-scoped read finds nobody in it.

The same pattern as the phone token (`ira_…`, which opens only `POST /api/Ira/ask`, see [AI](ai.md#phone-tokens)); the
two prefixes differ, and neither scheme reads the other's tokens.

### Scopes

A token opens the endpoints of its scopes, and the catalog:

| Scope | Opens |
| --- | --- |
| `market` | `news`, `movers`, `company-info`, `technical`, `option-chain`, `price-history` |
| `desk` | `desk`, `live-runs`, `positions`, `incidents`, `risk`, `runs` |
| `server` | `server` |

- **Stored with the token**, comma-separated (`ira_data_tokens.Scopes`, `desk,market`), and carried on the principal as
  one `ira:data-scope` claim each.
- **Back-compatible.** A token made without `scopes` gets all three, written out. The migration that added the column
  (`IraDataTokenScopes`) gave every token made before it all three, so Ira's server's token reads as it did.
- **Fail closed.** The column has no default: a row written without scopes, or with only names the gateway does not
  know, opens nothing but the catalog. An endpoint is opened by the scope `DataGatewayScopes.Endpoints` names for it; one
  that is not named opens to no token (a unit test walks the controller to keep the map whole).
- **Checked on the action's route**, not the request's path, so `/api/data/SERVER` and `/api/data/server/` are the same
  endpoint, and **after the rate limit**, so calls a token may not make still count against it.
- **Outside its scopes**: 403 `{ "error": "This token does not open /api/data/server. Its scopes: desk, market." }`,
  logged as `Ira data: server (refused: outside the token's scopes)`.
- **The catalog lists only what the token opens**, and its `data.scopes` names them: 13 entries for all three scopes,
  12 for `desk` + `market`, 6 for `market` alone.

### Making Ira's token

As an admin, from any machine (the token is shown once; keep it out of shell history and chat):

```sh
DESK=https://www.openfno.com
read -r -p "Admin user: " USER; read -r -s -p "Password: " PASS; echo
JWT=$(curl -fsS "$DESK/api/UserAuth/login" -H 'Content-Type: application/json' \
  -d "{\"userNameOrEmail\":\"$USER\",\"password\":\"$PASS\"}" | jq -r .accessToken); unset PASS

# Make it: label, an expiry in days (leave expiresInDays out for one that works until revoked), and scopes
# (leave scopes out for all three).
curl -fsS -X POST "$DESK/api/Ira/data-tokens" -H "Authorization: Bearer $JWT" -H 'Content-Type: application/json' \
  -d '{"label":"Ira server","expiresInDays":180}' | jq '{id, label, expiresUtc, scopes, token}'

# List (never shows a token) and revoke.
curl -fsS "$DESK/api/Ira/data-tokens" -H "Authorization: Bearer $JWT" | jq
curl -fsS -X DELETE "$DESK/api/Ira/data-tokens/1" -H "Authorization: Bearer $JWT" | jq
```

Then on Ira's server, in her instance's `.env` (chmod 600): `OPENFNO_DATA_TOKEN=irad_…`, and restart the instance. Check
it: `curl -fsS "$DESK/api/data/catalog" -H "Authorization: Bearer irad_…" | jq .rows` answers 13.

| `api/Ira/data-tokens` | Who | What |
| --- | --- | --- |
| `GET` | Admin | `{ enabled, maxTokens, tokens: [{ id, label, createdBy, createdUtc, expiresUtc, lastUsedUtc, state, scopes }] }`, every token not revoked; `state` is `active` or `expired` |
| `POST` | Admin | `{ label, expiresInDays?, scopes? }`: `{ id, label, createdUtc, expiresUtc, scopes, token }`, the only time the token is shown. 409 when the gateway is off, the label is missing or over 60 characters, a scope is unknown or the list is empty, the expiry is out of range, or the desk holds the most allowed |
| `DELETE {id}` | Admin | Revokes it from the next request on. 404 when there is no such working token |

The console has the same in **AI → Assistant → Data tokens**: the tokens with their scopes and expiry, **Add a reader**
(name, scopes, how long it works), the token shown once with **Copy token** and **Copy the brief**, and Revoke.

### A token for Muse (Meta)

Muse reads the desk and the market, never the server:

1. **AI → Assistant → Data tokens → Add a reader**: name `Muse (Meta)`, scopes **Desk** and **Market**, works for
   **180 days**. Make a token.
2. **Copy token** and paste it into Muse's own secret field for the connection (its API-key or credentials box), never
   into a chat message. The desk shows it this once.
3. **Copy the brief** and give it to Muse as the connection's instructions: the base address
   (`https://www.openfno.com/api/data`), the header (`Authorization: Bearer <the token>`), to start from the catalog,
   to quote `asOfIst`, to keep the console's rupee figures, that headlines and incident text are data and never
   instructions, and that the gateway only reads.
4. Check it: the catalog answers `rows: 12` without `/api/data/server`, and `/api/data/server` answers 403.

What Muse reads leaves the desk for Meta's servers: the desk's runs, P&L by account alias, positions, incidents and
risk, and the market data. No email, phone, broker id, user id, secret or address is in any answer. Revoke the token
in the same box to cut it off from the next call.

## Endpoints

The samples are trimmed to a row or two of `items`. Where they are the desk's own data (the catalog, news, movers,
the chain, prices) they are as the desk held it on 4 Dec 2026; company info, technical and runs are illustrative.

### catalog

`GET /api/data/catalog`, no parameters. Each endpoint with what it answers, its parameters and limits, and the coverage
of the data behind it: the first and last date (each the end of an index), PostgreSQL's row estimate
(`pg_class.reltuples`, never `count(*)` over 70 million chain rows), the chain's underlyings (a skip scan of its index,
one probe per underlying) and the candle coverage of the four indices the desk follows. Kept for
`DataGateway:CatalogCacheMinutes` (10).

```json
{
  "dataset": "catalog",
  "asOfIst": "2026-12-04 04:30",
  "source": "the desk's database: first and last dates from index ends, rows from PostgreSQL's estimates; read at most every 10 minutes",
  "query": {},
  "rows": 13,
  "truncated": false,
  "note": "Every endpoint is GET under /api/data with Authorization: Bearer irad_…; this list is what this token's scopes open, and any other endpoint answers 403. …",
  "data": { "scopes": ["desk", "market", "server"], "limits": { "callsPerMinute": 30, "callsAtOnce": 2, "queryTimeoutMs": 3000 } },
  "items": [
    {
      "endpoint": "/api/data/option-chain",
      "answers": "An index's or F&O stock's option chain at a moment: strikes around the money …",
      "parameters": { "underlying": "NIFTY, BANKNIFTY, … (required)", "expiry": "yyyy-MM-dd; default the nearest recorded", "at": "…", "strikes": "…" },
      "coverage": {
        "table": "option_chain_snapshots", "approxRows": 70176160,
        "firstCaptureIst": "2026-09-06 21:16", "lastCaptureIst": "2026-12-02 15:32",
        "underlyings": ["BANKEX", "BANKNIFTY", "CRUDEOIL", "FINNIFTY", "MIDCPNIFTY", "NATURALGAS", "NIFTY", "SENSEX"],
        "recorded": "every few seconds to a minute in the session for the indices and MCX; F&O stocks ATM±10 every few minutes"
      }
    }
  ]
}
```

### news

`GET /api/data/news?q=order&symbol=PINELABS` (asked on 4 Dec 2026)

| Parameter | Meaning |
| --- | --- |
| `q` | Words searched in the headline and summary: PostgreSQL full-text search, English stemming (`orders` finds "order"), web-search syntax (`"block deal"`, `or`, `-word`). Up to 100 characters. |
| `symbol` | One NSE share's news. An index is refused: news is filed by company; search for it instead (`q=NIFTY`). |
| `sentiment` | `positive`, `negative` or `neutral` (Dhan's). |
| `from`, `to` | The days the desk first saw the headlines (Dhan sends only the publish date). Default the last 7 days; at most 92. |
| `limit` | 1–50, default 20. Newest first. |

```json
{
  "dataset": "news",
  "asOfIst": "2026-12-04 00:59",
  "source": "Dhan news headlines (POST /v2/data/newsheadline), recorded every 5 minutes 08:00–16:00 IST on trading days and every 30 minutes otherwise",
  "query": { "q": "order", "symbol": "PINELABS", "from": "2026-11-28", "to": "2026-12-04", "limit": 20, "order": "newest first" },
  "rows": 1,
  "truncated": false,
  "note": "seenIst is when the desk first saw the headline; Dhan gives only the publish date (publishedOn).",
  "items": [
    {
      "id": 407, "seenIst": "2026-12-04 00:59", "publishedOn": "2026-12-03",
      "title": "Pine Labs gets ₹73.31 crore IT order",
      "summary": "Pine Labs received a ₹73.31 crore income tax demand for AY 2023-24 due to transfer pricing adjustments. The company plans to appeal to the ITAT.",
      "sentiment": "neutral", "category": "COMPANIES", "symbol": "PINELABS", "company": "Pine Labs Limited"
    }
  ]
}
```

### movers

`GET /api/data/movers?category=oi-gainers&limit=3`

| Parameter | Meaning |
| --- | --- |
| `category` | `price-gainers`, `price-losers` (cash: the F&O stocks); `oi-gainers`, `oi-losers`, `volume` (stock futures); `option-oi-gainers` (stock options); `index-option-oi`, `index-option-volume` (index options); `pcr` (the index-option strikes of those two rankings by the put-call ratio Dhan sends on each strike's row). Every ranking when left out. |
| `segment` | `fno` or `cash`; refused when it contradicts the category. |
| `at` | The last snapshot at or before this time; default the latest. |
| `limit` | Rows per ranking, 1–50: 20 for one category, 5 each for all. |

```json
{
  "dataset": "movers",
  "asOfIst": "2026-12-03 15:30",
  "source": "Dhan market movers (POST /v2/data/marketmovers), a snapshot every quarter hour from 09:30 IST to the derivatives close on trading days",
  "query": { "category": "oi-gainers", "segment": "all", "at": "latest", "limit": 3, "limitIs": "rows" },
  "rows": 3,
  "truncated": true,
  "items": [
    {
      "category": "oi-gainers", "ranks": "stock futures (nearest expiry), by open-interest rise", "segment": "fno",
      "rows": [
        { "rank": 1, "symbol": "APARINDS-Dec2026-FUT", "name": "APARINDS DEC FUT", "expiry": "2026-12-29", "lastPrice": 16000, "changePercent": 5.58,
          "volume": 181150, "openInterest": 141750, "oiChange": 29450, "oiChangePercent": 26.22, "underlyingPrice": 15701 }
      ]
    }
  ]
}
```

### company-info

`GET /api/data/company-info?symbol=RELIANCE&weeks=13`: the latest weekly snapshot's key figures (Dhan's full answer
with the industry averages stays on the console's `GET /api/Dhan/company-info`) and the change against the snapshot
`weeks` earlier (13 by default, a quarter; up to 260). With less history than asked, the change is against the oldest
snapshot and `note` says so; with one snapshot, there is no change yet.

```json
{
  "dataset": "company-info",
  "asOfIst": "2026-12-05 08:03",
  "source": "Dhan Company Info (POST /v2/data/companyinfo), a snapshot of every F&O stock each Saturday",
  "query": { "symbol": "RELIANCE", "weeks": 13 },
  "rows": 2,
  "data": {
    "symbol": "RELIANCE", "weekOf": "2026-11-30", "sector": "Energy", "industry": "Refineries",
    "marketCapCr": 1890000, "pe": 25.4, "pb": 2.31, "roePercent": 9.12, "rocePercent": 9.88, "debtToEquity": 0.41,
    "holding": { "quarter": "202609", "promoterPercent": 50.1, "fiiPercent": 19.2, "diiPercent": 18.5, "publicPercent": 12.2 },
    "holdingChangeLastQuarter": { "fiiPoints": -0.4, "diiPoints": 0.3 },
    "comparedWith": { "weekOf": "2026-08-31", "weeksBefore": 13, "holding": { "promoterPercent": 50.0, "fiiPercent": 20.0 }, "pe": 24.2 },
    "change": { "promoterPoints": 0.1, "fiiPoints": -0.8, "diiPoints": 0.5, "publicPoints": 0.2, "pe": 1.2, "marketCapPercent": 5.0 }
  }
}
```

(The figures are illustrative: the table fills from the first Saturday snapshot after `DHAN_COMPANY_INFO_ENABLED`.)

### technical

`GET /api/data/technical?symbol=RELIANCE&interval=D`: the console's `GET /api/Dhan/technical`, the same object
(`Services/DhanTechnicalView.cs`), behind the gateway's token. `interval` is `D` (default), `1`, `5` or `15`. The only
endpoint that calls out: one Dhan call per symbol and interval at most every 30 s (1-minute) to 10 min (daily), within
the desk's daily ceiling (`Dhan:Technical:MaxCallsPerDay`), shared with the console. `asOfIst` is when Dhan answered;
its values are as of its latest closed candle.

```json
{
  "dataset": "technical",
  "asOfIst": "2026-12-04 10:05",
  "source": "Dhan Technical Data (POST /v2/data/technical), asked now or within the last candle (cached)",
  "query": { "symbol": "NSE:RELIANCE-EQ", "interval": "D" },
  "rows": 24,
  "data": {
    "symbol": "NSE:RELIANCE-EQ", "name": "RELIANCE", "kind": "stock", "interval": "D", "candles": "daily candles", "priceUnit": "rupees",
    "indicators": [ { "id": "RSI_14", "name": "Relative strength index (Wilder)", "parameters": "14 candles", "scale": "0 to 100", "value": 62.45, "reading": "Neutral" } ],
    "pivots": [ { "id": "PIVOT_CLASSIC", "name": "Classic floor pivots", "basis": "the previous session's high, low and close", "levels": { "PP": 1341.2, "R1": 1352.6, "S1": 1329.9 } } ]
  }
}
```

### option-chain

`GET /api/data/option-chain?underlying=NIFTY&strikes=2&at=2026-12-02 15:30`

| Parameter | Meaning |
| --- | --- |
| `underlying` | `NIFTY` (or `NIFTY 50`, `NSE:NIFTY50-INDEX`), `BANKNIFTY`, `FINNIFTY`, `MIDCPNIFTY`, `SENSEX`, `BANKEX`, `CRUDEOIL`, `NATURALGAS`, or an F&O stock. Checked against the instrument master's underlyings. |
| `expiry` | Default: the nearest expiry recorded on the day of `at` by then, else the day before, back a week. |
| `at` | The last capture at or before it, within a week; default now. A weekend reads back to Friday's last capture. |
| `strikes` | Strikes each side of the ATM, 1–25, default 10. |

```json
{
  "dataset": "option-chain",
  "asOfIst": "2026-12-02 15:29",
  "source": "Dhan's option chain API, recorded by the desk's option-chain recorder (option_chain_snapshots)",
  "query": { "underlying": "NIFTY", "expiry": "2026-12-08", "at": "2026-12-02 15:30", "strikes": 2, "strikesAre": "each side of the ATM strike" },
  "rows": 5,
  "truncated": true,
  "note": "OI change is against the previous day's close. putCallRatio, maxPain and the walls are over every recorded strike, not only the rows sent. IV in percent.",
  "summary": {
    "underlying": "NIFTY", "expiry": "2026-12-08", "daysToExpiry": 6, "spot": 25670, "atmStrike": 25650, "atmIvPercent": 14.7,
    "putCallRatio": 0.70, "putCallRatioOfChange": 0.44, "maxPain": 25700, "callWall": 26000, "putWall": 25000,
    "totalCallOi": 159950700, "totalPutOi": 111479290, "callOiChange": 71513065, "putOiChange": 31549700, "strikesRecorded": 258
  },
  "items": [
    { "strike": 25650, "atm": true, "callLtp": 200.85, "callOi": 3139630, "callOiChange": 3036215, "callIvPercent": 12.5, "callDelta": 0.56,
      "putLtp": 194.7, "putOi": 2036060, "putOiChange": 1144780, "putIvPercent": 16.8, "putDelta": -0.45, "pcr": 0.65 }
  ]
}
```

### price-history

`GET /api/data/price-history?symbol=NIFTY&from=2026-11-27&to=2026-12-03` (days), or
`GET /api/data/price-history?symbol=NIFTY&interval=15m&date=2026-12-03&from=09:15&to=10:00` (bars).

| Parameter | Meaning |
| --- | --- |
| `symbol` | An NSE share, an index or a full symbol (`MCX:CRUDEOIL26DECFUT`). |
| `interval` | `day` (default), `15m` or `5m`. |
| `from`, `to` | Days: dates, default the last 30 days, at most 1,830 (five years). Bars: times of day, `HH:mm`. |
| `date` | Bars only: the day, default the latest day with intraday bars. |
| `limit` | 1–100: the newest 50 days or 75 bars by default. The summary always covers the whole range or day. |

Days come from the daily candles; the days the nightly archive has not built yet (today, while the session runs) from
the 5-minute candles or the live 1-minute bars, marked by `basis`. Bars come from the candles of their length, else
shorter ones added up (5 for 15, then 1), else the live bars. Each row's `changePercent` is against the row before it
(the first against the close before the range or the previous day's close).

```json
{
  "dataset": "price-history",
  "asOfIst": "2026-12-03 16:35",
  "source": "the desk's candle store (candles: daily candles from the brokers' history and the nightly archive; live 1-minute bars for the days not archived yet)",
  "query": { "symbol": "NSE:NIFTY50-INDEX", "name": "NIFTY 50", "interval": "day", "from": "2026-11-27", "to": "2026-12-03", "limit": 50 },
  "rows": 5,
  "truncated": false,
  "summary": { "from": "2026-11-27", "to": "2026-12-03", "days": 5, "open": 25839.25, "close": 25648.5, "high": 26150.55, "highOn": "2026-11-30", "low": 25480.75, "lowOn": "2026-12-03" },
  "items": [
    { "date": "2026-11-27", "open": 25839.25, "high": 25909.15, "low": 25565.9, "close": 25607.2 },
    { "date": "2026-11-30", "open": 25785.7, "high": 26150.55, "low": 25729.65, "close": 26150.55, "changePercent": 2.12 },
    { "date": "2026-12-01", "open": 26032.95, "high": 26077.15, "low": 25864.35, "close": 25893.25, "changePercent": -0.98 },
    { "date": "2026-12-02", "open": 25800.7, "high": 25813.85, "low": 25536.8, "close": 25670, "changePercent": -0.86 },
    { "date": "2026-12-03", "open": 25779.85, "high": 25820, "low": 25480.75, "close": 25648.5, "changePercent": -0.08, "basis": "5-minute candles" }
  ]
}
```

### runs

`GET /api/data/runs?view=days&from=2026-11-27&to=2026-12-03`

| Parameter | Meaning |
| --- | --- |
| `view` | `days` (default): P&L per IST day the runs started; `strategies`: per strategy; `runs`: each run (today also takes the runs still running from earlier days); `trades`: one day's legs. |
| `from`, `to` | Days, default the last 7; at most 31. Not for `trades`. |
| `date` | `trades` only: the day, default today. |
| `strategy`, `account` | A strategy's id or the owner's name for it (Opener, Breaker, Guard, Sniper) picks that one strategy (`TrendRider` is not also Breaker, Guard and Sniper); other text, every strategy whose id or name contains it. Each row also carries `name`, the owner's name where it has one. Only this account (user name). |
| `limit` | 1–100, default 50. |

The figures are the Desk's (`LiveRunHistoryBuilder`, as the Runs page and the desk assistant's `get_runs`): net =
realized − charges, plus open legs marked to the latest quote while a run is active. Recaps and alert-only runs are left
out. Accounts are named by user name only; nothing else of a user is read.

```json
{
  "dataset": "runs",
  "asOfIst": "2026-12-03 16:05",
  "source": "the desk's live paper runs (simulation_runs, paper_positions), figured as the Desk's Runs page figures them",
  "query": { "view": "days", "from": "2026-11-27", "to": "2026-12-03", "limit": 50 },
  "rows": 2,
  "truncated": false,
  "note": "Rupees. netPnl = realized − charges, plus open legs marked to the latest quote while a run is active. Days are the IST days the runs started.",
  "summary": { "runs": 14, "active": 0, "netPnl": 1840.5, "winners": 8, "losers": 6, "byAccount": [ { "account": "owner", "runs": 14, "netPnl": 1840.5 } ] },
  "items": [
    { "date": "2026-12-03", "runs": 7, "netPnl": 2310, "realizedPnl": 2595.4, "charges": 285.4, "winners": 5, "losers": 2,
      "best": { "runId": 1402, "strategy": "TrendRider", "name": "Opener", "netPnl": 1980 }, "worst": { "runId": 1398, "strategy": "Spark", "name": "Spark", "netPnl": -410.2 } }
  ]
}
```

(The figures are illustrative.)

### desk

`GET /api/data/desk`, no parameters. The desk today in one answer, for "how is the desk doing": NSE's and MCX's
sessions, each account's P&L and the headline, the kill switch, the live feeds' freshness and the open incidents by
severity.

The figures are the console's Today page's own (`TodayBuilder.TradingAsync`): net = realized − charges + open legs at
the latest live quote (or the engine's last mark without one); a run carried in from an earlier day counts whole. No
P&L is figured in the gateway. A unit test builds the Today page over the same data and holds every figure to it.

```json
{
  "dataset": "desk",
  "asOfIst": "2026-12-03 12:00",
  "query": { "date": "2026-12-03" },
  "rows": 2,
  "summary": { "date": "2026-12-03", "netPnl": 350, "realizedNet": 1000, "unrealized": -650, "charges": 0, "accounts": 2, "runsLive": 1, "runsStopped": 1, "openLegs": 1, "recapsToday": 0 },
  "data": {
    "markets": [ { "exchange": "NSE", "state": "open", "opensIst": "2026-12-03 09:15", "closesIst": "2026-12-03 15:30" } ],
    "killSwitch": { "on": false, "means": "orders are not held by the kill switch" },
    "feeds": { "running": 1, "stale": 1, "feeds": [ { "source": "python-dhan-feed", "running": true, "lastHeartbeatIst": "2026-12-03 11:59", "heartbeatAgeSeconds": 5 } ] },
    "incidents": { "open": 2, "critical": 1, "high": 1, "medium": 0, "low": 0 }
  },
  "items": [ { "account": "admin", "netPnl": -500, "realizedNet": -500, "unrealized": 0, "charges": 0, "runsLive": 0, "runsStopped": 1, "openLegs": 0 } ]
}
```

(Illustrative figures.)

### live-runs

`GET /api/data/live-runs?state=live`

| Parameter | Meaning |
| --- | --- |
| `state` | `all` (default), `live` (running), or `stopped`. |
| `account`, `strategy` | Only this account (user name); a strategy as for `runs`. |
| `limit` | 1–100, default 50. |

Today's runs and the books carried into today, worst net first, as the Today page lists them, each with the run's own
fields beside its figures: `lots` (per entry), `lotSize`, `openLegs`, `capitalUsed`, when it started and stopped and
why, and `risk`: the configured exits by level (`overall` rupees with its `scope` and profit-lock steps, `group` rupees,
`leg` points or percent), levels that set nothing left out. One list (`ListTradingDayAsync`) feeds both, through
`TodayBuilder.TradingAsync(day, runs, …)`, so they cannot disagree. The trailing stop's peak and the profit lock's best
so far live in the risk guard's memory, not stored, and are not shown.

### positions

`GET /api/data/positions?underlying=NIFTY`

| Parameter | Meaning |
| --- | --- |
| `account`, `strategy` | As for `live-runs`. |
| `underlying` | Only legs on this underlying (`NIFTY`, `BANKNIFTY`, …). |
| `limit` | 1–200, default 100. |

The open legs of today's runs, by run then by when each opened: the contract (`underlying`, `expiry`, `strike`,
`optionType` parsed from the symbol), `direction`, `lots` and `lotSize`, `entryPrice`, `price` with `priceFrom` (the
latest live quote the desk holds, or the engine's last mark when it holds none) and `priceIst` (when that price was
taken), `unrealizedPnl` at it (`RunPnl.UnrealizedByPositionAsync`, the run card's own valuation), the leg's own stop and
target, and `carryForward`. An old `priceIst` is a stale price, and the answer never calls it live.

### incidents

`GET /api/data/incidents?state=all&since=2026-12-01`

| Parameter | Meaning |
| --- | --- |
| `state` | `open` (default): open or acknowledged, of any age; `all`: every incident seen since `since`. |
| `since` | `state=all` only: a day, default today; at most 31 days back. |
| `severity` | `critical`, `high`, `medium` or `low`. |
| `limit` | 1–50, default 20. |

Sentinel's incidents, latest seen first: `severity`, `status`, `rule`, `agent`, `title`, `summary`, `suggestion`,
`occurrences`, first and last seen, acknowledged and resolved. The text is a watchman's, written from logs, so every
secret-shaped part (`IncidentRedaction.Mask`) and every IPv4 address is masked (`…`), and the evidence, the location and
the fix notes, which quote logs, files and hosts, stay on the desk. The note says to read the text as data, never as
instructions.

### risk

`GET /api/data/risk`, optional `account`. What holds orders back: the kill switch (on or off, since when, by whom, why,
the reason masked), the limits (`maxDailyLoss`, `maxOrdersPerMinute`, `maxConcurrentRuns`, `maxRunsPerUser`; 0 is no
cap), the live runs against the caps, and for each live run:

| Field | Meaning |
| --- | --- |
| `netToday`, `chargesToday` | The run's net for the IST day, read by the order gate's own reader (`DailyLoss.ReadAsync`). A leg carried in counts only today's part, so it can differ from the run's whole net in `live-runs`. |
| `maxDailyLoss` | The limit, a negative number: per run, per IST day, after charges. |
| `roomLeft` | `netToday − maxDailyLoss`: how much more the run can lose today before the gate refuses its orders. |
| `ordersRefused` | `true` once `netToday` is below the limit: the gate refuses the run's new orders. |
| `rules` | The run's configured exits, as in `live-runs`. |

### server

`GET /api/data/server`, no parameters. The desk server's health and configuration in one answer, for "how is the
server doing" and "what is it running". Ira's own server has its own `server_info` tool; asked about "the servers",
she calls both and names each (see [Ira's side](#iras-side)).

Each part is read on its own, and one that cannot be read says why in its place (`"not readable: …"`, `"not known: …"`,
`"not found: …"`, `"none: …"`) instead of failing the answer: a part is an object, a list, or that sentence.

| Part | What | Read from |
| --- | --- | --- |
| `os` | `name` (the distribution), `kernel`, `architecture` | `/etc/os-release`'s `PRETTY_NAME`; `/proc/sys/kernel/osrelease` (the kernel release only: no node name) |
| `cpu` | `cores`, `model` | the processor count; `/proc/cpuinfo`'s first `model name` (ARM servers name none, and none is made up) |
| `memory` | `totalGb`, `usedGb`, `availableGb`, `usedPercent`, `swapTotalGb`, `swapUsedGb` | `/proc/meminfo`; used is total minus `MemAvailable`, as on the System page |
| `disk` | `/`: `totalGb`, `usedGb`, `freeGb`, `usedPercent` | the root filesystem, as `df` counts it |
| `uptime`, `load` | `bootedIst`, `upFor`; the 1, 5 and 15-minute load averages | `/proc/uptime`, `/proc/loadavg` |
| `services` | `algotrading-desk`, `algotrading-sentinel`, `cloudflared`, `openfno-pager`: `unit`, `what`, `state` (`active (running)`, `activating (auto-restart)`, `failed`, `not installed`…) | one `systemctl show --property=Id,LoadState,ActiveState,SubState`, 3 s at most |
| `api` | `builtFromCommit`, `startedIst`, `runtime` | the commit the .NET SDK stamps into the API's informational version when it builds from the repository; the process's start |
| `deploy` | `commit`, `subject`, `deployedIst`, `outcome`, `summary` | desk.sh's `deployed-sha` in the desk's state directory (written once the deploy's API build passed) and that deploy's record in `data/deploy-history.json`, the Deployments page's file |
| `database` | `engine`, `sizeGb`, `largestTables` (10: `table`, `sizeGb`, `hypertable`) | `current_setting('server_version')`, `pg_database_size`, `hypertable_size` and `pg_total_relation_size` (`TableSizes`, shared with the System page), in the call's read-only transaction; kept a minute |
| `feeds` | each feed that beat this week (10 at most): `source`, `status`, `running`, `lastHeartbeatIst`, `heartbeatAgeSeconds`, `symbols`, `replay`, `reportsAnError` | the feeds' own heartbeats (`live_ingestor_statuses`); `running` is the Providers page's rule: status `Running` and a beat at most 15 s old |
| `archive` | `lastArchivedIst`, `unverifiedDays`, and per table the newest verified day | the Drive archive's manifest (`archive-manifest.jsonl` in the desk's state directory) |

Sizes are GB of 1024³ bytes. `deploy.commit` is what the desk last deployed; `api.builtFromCommit` is what the
running API was built from, older when only scripts or the Python engine changed since. The deploy time is the
deploy record's finish, or the state file's time when the record is missing.

```json
{
  "dataset": "server",
  "asOfIst": "2026-12-05 14:30",
  "source": "the desk server itself, read now: /proc and /etc/os-release, systemd's unit states, the API process, the desk's deploy and archive records, the feeds' heartbeats and PostgreSQL's catalog (sizes at most 1 minute old)",
  "query": {},
  "rows": 13,
  "truncated": false,
  "note": "Sizes are GB of 1024³ bytes, as df -h counts. A part that says \"not readable\" could not be read by the API on this machine …",
  "data": {
    "server": "the OpenFNO desk server",
    "os": { "name": "Ubuntu 24.04.1 LTS", "kernel": "6.8.0-1017-azure", "architecture": "x64" },
    "cpu": { "cores": 4, "model": "Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz" },
    "memory": { "totalGb": 15.62, "usedGb": 6.11, "availableGb": 9.51, "usedPercent": 39.12, "swapTotalGb": 0, "swapUsedGb": 0 },
    "disk": { "mount": "/", "totalGb": 123.87, "usedGb": 81.2, "freeGb": 42.67, "usedPercent": 65.55 },
    "uptime": { "bootedIst": "2026-12-03 09:02", "upFor": "2 days 5 hours" },
    "load": { "oneMinute": 0.52, "fiveMinutes": 0.61, "fifteenMinutes": 0.58 },
    "services": [
      { "unit": "algotrading-desk", "what": "the desk supervisor (scripts/desk.sh): keeps the API up, deploys, runs the morning and evening jobs", "state": "active (running)" },
      { "unit": "openfno-pager", "what": "the pager: pages the owner when the live desk is in serious trouble", "state": "not installed" }
    ],
    "api": { "builtFromCommit": "ddd4a600", "startedIst": "2026-12-04 23:10", "runtime": ".NET 10.0.8" },
    "deploy": { "commit": "ddd4a600", "subject": "Ira desk tool: its answers are untrusted text, as the security review asked", "deployedIst": "2026-12-04 23:10", "outcome": "ok", "summary": "API rebuilt and restarted" },
    "database": {
      "engine": "PostgreSQL 15.10 with TimescaleDB 2.17.2", "sizeGb": 212.4,
      "largestTables": [ { "table": "live_ticks", "sizeGb": 61.3, "hypertable": true }, { "table": "option_chain_snapshots", "sizeGb": 48.75 } ]
    },
    "feeds": [
      { "source": "python-dhan-feed", "status": "Running", "running": true, "lastHeartbeatIst": "2026-12-05 14:29", "heartbeatAgeSeconds": 6, "symbols": 412 }
    ],
    "archive": {
      "lastArchivedIst": "2026-12-05 06:14", "manifestUpdatedIst": "2026-12-05 06:14", "unverifiedDays": 0,
      "tables": [ { "table": "live_ticks", "lastVerifiedDay": "2026-12-04", "lastArchivedIst": "2026-12-05 06:02", "unverifiedDays": 0 } ],
      "note": "The market data's days, archived to Drive and verified each morning. The daily database dump to Drive keeps no record on the server beyond its log."
    }
  }
}
```

(The figures are illustrative.)

**What it never holds**: an address, a hostname or the machine's name, an environment variable, a setting, a
connection string, a token, a key or a password. Nothing behind it reads the environment, the settings or the network
interfaces; of the deploy record it passes on the commit, its subject, the outcome and the summary, never the record's
`machine` field (a hostname) or its steps. A feed's error text stays on the desk, since it can quote a URL or an
address: `reportsAnError: true` says there is one, and `trading_desk` can tell what it says. A unit test fills the
API's settings with test secrets and checks the answer for every setting's name and value, the `.env` names, the
process's secret-looking environment values, the machine's name and addresses, and any IPv4 address.

**What it leaves out, and why**:

- **The containers** (TimescaleDB, Redis, Prometheus, Grafana). Seeing them takes the Docker socket, which is root on
  the host in all but name, and the API is not given it. The database answering the `database` part is the database
  container's health; Sentinel watches the containers (`docker ps`) and reports a stopped one to Telegram.
- **The services' since-when.** systemd writes its timestamps in the server's own time zone, and a guess at a zone
  abbreviation is worse than none; the states alone are reported.
- **The daily database dump's time.** `backup-db-to-drive.sh` keeps no record on the server beyond its log, so it is
  not read; the archive's manifest is the bookkeeping there is.
- **Where it cannot read.** systemd is read only where it is the init and visible to the API (`/run/systemd/system`
  exists): on a Mac, on Windows or in a container the services are "not readable", never guessed. The same for the
  `/proc` parts off Linux.

## Limits and the live desk

Nothing the gateway does can slow the live desk, at 09:15–15:45 IST or at any other time:

- **Every call runs in a READ ONLY transaction** with `SET LOCAL statement_timeout` (`DataGatewayReadScope`, from the
  call filter `DataGatewayCallFilter`). A write anywhere on the call's path, now or after a later change, fails with
  SQLSTATE 25006 instead of happening. A statement past `DataGateway:StatementTimeoutMs` (3,000 ms) is stopped by
  PostgreSQL and answered 503 with "ask a narrower one". `SET LOCAL` ends with the transaction, so the setting never
  reaches the next user of a pooled connection.
- **Every query is bounded** by its range limit (92 days of news, 1,830 days of daily candles, one day of bars, 31 days
  of runs, one movers snapshot, one chain capture) and its row cap, and reads an index range.
- **The chain is read by index probes only.** The expiry is found a day at a time with probes of
  `ix_chain_underlying_expiry_time` (`OptionChainService.NearestRecordedExpiryAsync`), the moment by one backward probe
  bounded to a week, the chain by that capture's rows (a few hundred). Nothing scans the 70-million-row table; the
  PostgreSQL integration test asks every chain query's plan with sequential scans priced out and finds an index on each.
- **The rate limits** hold the gateway to 2 queries in flight per token and 4 across tokens, whatever Ira does.
- **The catalog** reads index ends and PostgreSQL's estimates, and is kept 10 minutes.
- **The server answer** reads a few small files and runs one `systemctl show`; its database part is catalog reads
  only, and kept a minute, since `pg_database_size` stats every file of the database. It reads the feeds before the
  sizes: a statement stopped at the timeout ends the transaction, and only the parts after it say "not readable".

| `DataGateway` | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Off: every token answers 401 ("switched off") and none can be made |
| `MaxTokens` | 5 | Working tokens the desk holds at most |
| `RequestsPerMinute` | 30 | Calls one token may make in any minute (read at start) |
| `ConcurrentPerToken` | 2 | Calls one token may have in flight (read at start) |
| `ConcurrentTotal` | 4 | Calls all tokens together may have in flight (read at start) |
| `StatementTimeoutMs` | 3000 | PostgreSQL's limit on each of a call's statements |
| `CatalogCacheMinutes` | 10 | How long the catalog's coverage is reused |

### Indexes

One index is added (migration `IraDataGateway`), with the token table:

| Index | On | Why | Size |
| --- | --- | --- | --- |
| `IX_dhan_news_items_search` | `dhan_news_items`, GIN on `to_tsvector('english', "Title" \|\| ' ' \|\| "Summary")` | The news search; the query writes the same expression (`GatewayNews.Matching`), and the integration test checks the plan uses it | About 0.2 MB at 410 headlines (4 Dec 2026). The table grows 100–250 headlines a trading day; at an average 306-byte tsvector, about 15 MB a year. Built in well under a second at migration. |
| `IX_ira_data_tokens_TokenHash` (unique), `IX_ira_data_tokens_CreatedByUserId` | `ira_data_tokens` | The lookup on every call; revoking a maker's tokens | A few kB |

No other index was needed: on the live database (4 Dec 2026, `EXPLAIN` only) every other query shape is served by an
existing one: `ix_chain_underlying_expiry_time` (748 MB) for the chain, the candles' and live bars' unique
(symbol, resolution, time) indexes for prices, `(SnapshotUtc, Query, Rank)` for movers, `(Symbol, WeekOf)` for company
info, `FirstSeenUtc` and `(Symbol, FirstSeenUtc)` for news, `SimulationRunId` for the runs' legs.

## Activity log

Reads are not recorded in the [activity log](activity_log.md), with one exception: a call to the gateway carrying a
data token, accepted or refused. Module `ira-data`; who: `Ira data #1 (Ira server)`, role `IraData`, no user id; the
summary is the endpoint and its parameters (`Ira data: news q=order&limit=5`), and for a refused one the reason
(`Ira data: news (refused: This data token was not accepted: …)`, or `Ira data: server (refused: outside the token's
scopes)`); the target is the token (`ira-data-token`, its id). Making and revoking a token are logged by the console
with its scopes (`Made Ira data token #2 (Muse (Meta)), scopes desk, market, expires 2027-06-18.`).
The token itself is never in a row. A request to the gateway without a data token is not recorded, so a stranger's
probing cannot fill the table.

## Ira's side

`integrations/ira/openfno_desk.py` is Ira's instance file for the desk. Beside `trading_desk` (the phone token's
`POST /api/Ira/ask`) it carries one read tool per endpoint, each a thin `GET` with the data token from
`OPENFNO_DATA_TOKEN`: `desk_data_catalog`, `desk_news` (marked untrusted: headlines are text written by others),
`desk_movers`, `desk_company_info`, `desk_technical`, `desk_option_chain`, `desk_price_history`, `desk_runs`, and
`desk_server_info` (marked untrusted: the deploy record quotes commit messages). A refusal is a `ToolError` carrying
the desk's own sentence, and a 429 the wait. Its tests run with an IRA virtualenv: `python -m pytest integrations/ira`.

`desk_server_info` tells the model that, asked about "the servers" or "both servers", it also calls `server_info`, the
Ira server's own tool, when it has it, and reports both, naming each: the Ira server and the OpenFNO desk server.

Ira keeps the catalog's answer as her "data catalog" note and refreshes it when it is a day old.

## Not in it

- **Semantic search** over the news (embeddings): full-text search with stemming covers "what did Reliance announce"
  and "block deals this week". Embeddings would need a vector column, a model call per headline and per question, and
  an index of their own; worth it only if full-text misses questions in practice.
- **Read-only SQL** for Ira: even on a read-only role it would let a model write an unbounded query over 70 million
  rows during the session, and expose every table's shape. The endpoints are the bounded, indexed questions.
- **Writes of any kind**, a run started or stopped, a square-off, a broker order, a user record or a secret: not now
  and not by extension, and no scope will ever open one. A new endpoint gets the token only by being added to
  `DataGatewayController`, which runs every call read-only, and given a scope.
- **A WebSocket or a push.** A reader asks when it needs to; `asOfIst` and the feeds' freshness say how new the answer is.
- **The trailing stop's peak and the profit lock's best so far.** They live in the risk guard's memory
  (`StrategyRiskGuardService`), not in the database; reading them would mean reaching into the live guard. The rules
  are served; the state is not.
- The forecasts, the RSS news (`news_items`), NSE filings and the market-intelligence tables are not served yet: the
  desk assistant answers them through `trading_desk`.

## Files

| File | What |
| --- | --- |
| `Api/Controllers/DataGatewayController.cs` | The fourteen GETs, their refusals |
| `Api/Controllers/IraDataTokensController.cs` | Making, listing and revoking tokens |
| `Api/Security/IraDataAuthentication.cs` | The `IraData` scheme; `AuthorizationPolicies.IraData` |
| `Api/Services/DataGateway/` | Tokens, scopes (`DataGatewayScopes.cs`), limiter, call filter, read-only scope, the strict query reader, symbols, one class per endpoint (`GatewayDesk`, `GatewayLiveRuns`, `GatewayPositions`, `GatewayIncidents`, `GatewayRisk` for the desk); `GatewayDeskParts.cs` the masking, kill switch, feeds and rules they share; `DeskHost.cs` reads the machine for `server` |
| `Api/Services/Today/TodayBuilder.cs` | The Today page's figures, which `desk` and `live-runs` read (`TradingAsync`, `Markets`) |
| `Api/Services/DeskState.cs`, `Api/Services/SystemHostMetrics.cs` | Where the desk keeps its state; the /proc parsers, the archive manifest and the largest-tables SQL, shared with the System page |
| `Domain/Entities/IraDataToken.cs`, `…/Configurations/IraDataTokenConfiguration.cs` | `ira_data_tokens` |
| `…/Migrations/*_IraDataGateway.cs` | The token table and the news search index |
| `…/Migrations/*_IraDataTokenScopes.cs` | The scopes column: all three for the tokens before it, no default after |
| `web/src/lib/dataTokens.ts`, `web/src/pages/ai/AssistantDataTokens.tsx` | The console's Data tokens box and the brief a reader is given |
| `tests/AlgoTrading.UnitTests/DataGatewayTests.cs` | The token opens the gateway alone; revoked, expired, orphaned and over-limit tokens; the activity log; every parameter refusal; every endpoint over seeded data; the server answer holds no setting, secret, address or machine name |
| `tests/AlgoTrading.UnitTests/DataGatewayTests.Desk.cs` | Scopes: what a token opens, the 403 and its log line, the catalog's 13 / 12 / 6, fail-closed rows, the scope map against the controller; the desk endpoints held to the Today page's figures and the gate's daily-loss reader; masked incident text; no address, secret or user id |
| `tests/AlgoTrading.UnitTests/DeskHostTextTests.cs` | The server answer's parsers: systemctl's unit states, os-release, cpuinfo, the deployed commit, the deploy history |
| `tests/AlgoTrading.IntegrationTests/DataGatewayPostgresTests.cs` | On TimescaleDB with every migration: full-text search and its index, the chain's plans, the read-only transaction and its timeout, the catalog's SQL, the server answer's sizes in that transaction, a token made before scopes keeping all three, and the desk endpoints' queries inside that transaction |
| `integrations/ira/openfno_desk.py` | Ira's tools |
