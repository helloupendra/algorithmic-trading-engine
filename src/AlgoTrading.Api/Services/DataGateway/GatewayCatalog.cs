using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/catalog</c>: what the gateway serves the token that asks: each endpoint its scopes open
/// (<see cref="DataGatewayScopes"/>), what it answers and takes, and the data behind it with its first and last date and
/// an estimate of its rows. Ira keeps it as her "data catalog" note.
/// </summary>
/// <remarks>
/// <para>
/// Cheap by construction, and kept for <see cref="DataGatewayOptions.CatalogCacheMinutes"/>: each first or last date is
/// the end of an index (MIN/MAX on an indexed column, or on one symbol's slice of the candles' unique index), the
/// rows are PostgreSQL's own estimate (<c>pg_class.reltuples</c>, as of the last ANALYZE), never <c>count(*)</c> over
/// 70 million chain rows, and the chain's underlyings come from a skip scan of its index, one probe per underlying.
/// </para>
/// <para>
/// The candles have no index that starts with time, so their coverage is given for the indices the desk follows, where
/// each is one probe; any other symbol's is what <c>price-history</c> finds.
/// </para>
/// </remarks>
public sealed class GatewayCatalog(TradingDbContext db, IMemoryCache cache, IOptionsMonitor<DataGatewayOptions> options)
{
    private const string CacheKey = "data-gateway:catalog";

    /// <summary>The symbols whose candle coverage the catalog states, and the lengths it states it for.</summary>
    private static readonly string[] ProbeSymbols = ["NSE:NIFTY50-INDEX", "NSE:NIFTYBANK-INDEX", "BSE:SENSEX-INDEX", "NSE:INDIAVIX-INDEX"];

    private static readonly string[] ProbeResolutions = ["D", "5"];

    private static readonly string[] Tables =
        ["dhan_news_items", "dhan_market_movers", "dhan_company_info", "option_chain_snapshots", "candles", "live_bars", "simulation_runs", "paper_positions"];

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, IReadOnlyList<string> scopes, CancellationToken cancellationToken)
    {
        query.Only();
        var minutes = Math.Max(1, options.CurrentValue.CatalogCacheMinutes);
        var coverage = await cache.GetOrCreateAsync(CacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(minutes);
            return await CoverageAsync(query.NowUtc, cancellationToken);
        }) ?? throw new InvalidOperationException("The catalog's coverage was not read.");

        var endpoints = Endpoints(coverage).Where(e => DataGatewayScopes.Opens(scopes, e.Name)).Select(e => e.Entry).ToList();
        return new DataGatewayAnswer
        {
            Dataset = "catalog",
            AsOfIst = coverage.ReadIst,
            Source = $"the desk's database: first and last dates from index ends, rows from PostgreSQL's estimates; read at most every {minutes} minutes",
            Query = new { },
            Rows = endpoints.Count,
            Note = "Every endpoint is GET under /api/data with Authorization: Bearer irad_…; this list is what this token's scopes open, and any other endpoint answers 403. Every answer has dataset, asOfIst (the data's own time, IST), source, query (the parameters as understood), rows, truncated, and items, data or summary. Times are IST, \"yyyy-MM-dd HH:mm\". A refused question answers {\"error\": \"…\"} with what to change: 400 a parameter, 404 nothing recorded, 429 too many calls (Retry-After), 503 a query too slow.",
            Data = new
            {
                scopes,
                limits = new
                {
                    callsPerMinute = options.CurrentValue.RequestsPerMinute,
                    callsAtOnce = options.CurrentValue.ConcurrentPerToken,
                    queryTimeoutMs = options.CurrentValue.StatementTimeoutMs,
                },
            },
            Items = endpoints,
        };
    }

    /// <summary>Every endpoint by name (the path after <c>/api/data/</c>), in the order the catalog lists them.</summary>
    private static List<(string Name, object Entry)> Endpoints(Coverage c) =>
    [
        ("news", new
        {
            endpoint = "/api/data/news",
            answers = "Dhan's news headlines with Dhan's sentiment, newest first: search words in the headline and summary (English stemming; \"quoted phrases\", or, -word), one stock's news, by sentiment, over days.",
            parameters = new
            {
                q = "words to search, up to 100 characters",
                symbol = "an NSE share: RELIANCE",
                sentiment = "positive, negative or neutral",
                from = "yyyy-MM-dd (IST), default 6 days before to",
                to = "yyyy-MM-dd, default today; at most 92 days from from",
                limit = $"1–{GatewayNews.MaxLimit}, default {GatewayNews.DefaultLimit}",
            },
            coverage = c.Datasets["news"],
        }),
        ("movers", new
        {
            endpoint = "/api/data/movers",
            answers = "Dhan's market movers from one quarter-hour snapshot: price gainers and losers (cash), OI gainers and losers and volume (stock futures), stock-option OI gainers, index options by OI and volume, and index-option strikes by put-call ratio.",
            parameters = new
            {
                category = string.Join(", ", GatewayMovers.Categories) + "; default every ranking",
                segment = "fno or cash; default both",
                at = "a time (yyyy-MM-dd HH:mm IST): the last snapshot at or before it; default the latest",
                limit = $"rows per ranking, 1–{GatewayMovers.MaxLimit}; default {GatewayMovers.DefaultLimitOne} for one category, {GatewayMovers.DefaultLimitEach} each for all",
            },
            coverage = c.Datasets["movers"],
        }),
        ("company-info", new
        {
            endpoint = "/api/data/company-info",
            answers = "An F&O stock's fundamentals (market cap, PE, PB, ROE, ROCE, debt, dividend, 52-week range) and shareholding (promoter, FII, DII, public), and the change against the snapshot weeks earlier.",
            parameters = new
            {
                symbol = "an NSE F&O share: RELIANCE (required)",
                weeks = $"how far back to compare, 1–{GatewayCompanyInfo.MaxWeeks}; default {GatewayCompanyInfo.DefaultWeeks} (a quarter)",
            },
            coverage = c.Datasets["company-info"],
        }),
        ("technical", new
        {
            endpoint = "/api/data/technical",
            answers = "Dhan's technical indicators now (SMA/EMA 5–200, RSI 14, MACD, Stochastic, ATR, ADX, Williams %R, ROC, pivots) for an NSE share or an index, with Dhan's reading of each. Asks Dhan (cached per candle).",
            parameters = new
            {
                symbol = "an NSE share or an index: RELIANCE, NIFTY, BANKNIFTY (required)",
                interval = "D (default), 1, 5 or 15 (minutes)",
            },
            coverage = (object)new { live = "asked of Dhan when called; nothing is stored" },
        }),
        ("option-chain", new
        {
            endpoint = "/api/data/option-chain",
            answers = "An index's or F&O stock's option chain at a moment: strikes around the money (LTP, OI, OI change, IV, delta each side) and the whole chain's PCR, max pain, call and put walls and OI totals.",
            parameters = new
            {
                underlying = "NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, CRUDEOIL, NATURALGAS or an F&O stock (required)",
                expiry = "yyyy-MM-dd; default the nearest recorded",
                at = "a time (yyyy-MM-dd HH:mm IST), or a date for its last capture; default now",
                strikes = $"strikes each side of the ATM, 1–{GatewayOptionChain.MaxStrikes}; default {GatewayOptionChain.DefaultStrikes}",
            },
            coverage = c.Datasets["option-chain"],
        }),
        ("price-history", new
        {
            endpoint = "/api/data/price-history",
            answers = "A symbol's prices: OHLC per day with each day's change over a range (today too, from the live bars), or one day's 5- or 15-minute bars with each bar's change, each with a summary (open, high, low, last, change).",
            parameters = new
            {
                symbol = "an NSE share, an index or a full symbol: RELIANCE, NIFTY, NSE:RELIANCE-EQ (required)",
                interval = "day (default), 15m or 5m",
                from = "day: yyyy-MM-dd, default 29 days before to; bars: HH:mm",
                to = "day: yyyy-MM-dd, default today, at most 1,830 days from from; bars: HH:mm",
                date = "bars only: the day, yyyy-MM-dd; default the latest with bars",
                limit = $"1–{GatewayPriceHistory.MaxRows}; default {GatewayPriceHistory.DefaultDailyRows} days or {GatewayPriceHistory.DefaultBars} bars (the newest)",
            },
            coverage = c.Datasets["price-history"],
        }),
        ("runs", new
        {
            endpoint = "/api/data/runs",
            answers = "The desk's live paper runs and their P&L in rupees (net = realized − charges + open legs marked to market): by day, by strategy, the runs themselves, or one day's trades (legs).",
            parameters = new
            {
                view = "days (default), strategies, runs or trades",
                from = "yyyy-MM-dd, default 6 days before to",
                to = $"yyyy-MM-dd, default today; at most {GatewayRuns.MaxDays} days from from",
                date = "view=trades only: the day, default today",
                strategy = "a strategy's id or the owner's name for it (Opener, Breaker, Guard, Sniper) picks that one strategy; other text, every strategy whose id or name contains it",
                account = "only this account (user name)",
                limit = $"1–{GatewayRuns.MaxLimit}, default {GatewayRuns.DefaultLimit}",
            },
            coverage = c.Datasets["runs"],
        }),
        ("desk", new
        {
            endpoint = "/api/data/desk",
            answers = "The desk today in one answer: NSE's and MCX's sessions, each account's P&L (net, realized, unrealized, charges, runs live and stopped, open legs) and the headline, the kill switch, the live feeds' freshness and the open incidents by severity. The console's Today page's own figures.",
            parameters = new { },
            coverage = (object)new { live = "read from the desk when called" },
        }),
        ("live-runs", new
        {
            endpoint = "/api/data/live-runs",
            answers = "Today's runs and the books carried into today, worst net first: status, lots and lot size, net, realized, unrealized, charges, trades, open legs, capital used, when it started and stopped and why, and its configured risk rules (overall, group, leg).",
            parameters = new
            {
                state = "all (default), live or stopped",
                account = "only this account (user name)",
                strategy = "a strategy's id or the owner's name for it (Opener, Breaker, Guard, Sniper) picks that one strategy; other text, every strategy whose id or name contains it",
                limit = $"1–{GatewayLiveRuns.MaxLimit}, default {GatewayLiveRuns.DefaultLimit}",
            },
            coverage = (object)new { live = "today's runs, read when called; earlier days are /api/data/runs" },
        }),
        ("positions", new
        {
            endpoint = "/api/data/positions",
            answers = "The open legs of today's runs: contract (underlying, expiry, strike, CE/PE), side, quantity, entry, the last stored mark and when it was stored, unrealized P&L, the leg's stop and target, carry-forward.",
            parameters = new
            {
                account = "only this account (user name)",
                strategy = "as for live-runs",
                underlying = "NIFTY, BANKNIFTY, SENSEX, …",
                limit = $"1–{GatewayPositions.MaxLimit}, default {GatewayPositions.DefaultLimit}",
            },
            coverage = (object)new { live = "read from the desk when called" },
        }),
        ("incidents", new
        {
            endpoint = "/api/data/incidents",
            answers = "Sentinel's incidents (the desk's watchman): severity, status, rule, title, summary and suggestion with secrets and addresses masked, occurrences, first and last seen.",
            parameters = new
            {
                state = "open (default: open or acknowledged, any age) or all",
                since = $"state=all only: yyyy-MM-dd, default today; at most {GatewayIncidents.MaxDays} days back",
                severity = "critical, high, medium or low",
                limit = $"1–{GatewayIncidents.MaxLimit}, default {GatewayIncidents.DefaultLimit}",
            },
            coverage = (object)new { live = "read from the desk when called" },
        }),
        ("risk", new
        {
            endpoint = "/api/data/risk",
            answers = "What holds orders back: the kill switch, the risk limits (max daily loss per run, orders a minute, run caps), and each live run's net today against the daily-loss limit with the room left, by the order gate's own reader, and its configured exits.",
            parameters = new { account = "only this account (user name)" },
            coverage = (object)new { live = "read from the desk when called" },
        }),
        ("server", new
        {
            endpoint = "/api/data/server",
            answers = "The desk server's health and configuration: OS, CPU, memory, disk, uptime and load; the desk, Sentinel, tunnel and pager services; the deployed commit; the database's size and largest tables; the feeds' heartbeats; the last archive to Drive.",
            parameters = new { },
            coverage = (object)new { live = "read from the server when called; nothing is stored" },
        }),
    ];

    // ------------------------------------------------------------------
    // Coverage
    // ------------------------------------------------------------------

    private sealed record Coverage(string ReadIst, Dictionary<string, object> Datasets);

    private sealed class TableRows
    {
        public string Name { get; set; } = string.Empty;

        public long Rows { get; set; }
    }

    private async Task<Coverage> CoverageAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var rows = await RowEstimatesAsync(cancellationToken);
        long? Rows(string table) => rows.TryGetValue(table, out long n) && n >= 0 ? n : null;

        var news = new
        {
            table = "dhan_news_items",
            approxRows = Rows("dhan_news_items"),
            firstSeenIst = Ist(await db.DhanNewsItems.MinAsync(n => (DateTime?)n.FirstSeenUtc, cancellationToken)),
            lastSeenIst = Ist(await db.DhanNewsItems.MaxAsync(n => (DateTime?)n.FirstSeenUtc, cancellationToken)),
            recorded = "every 5 minutes 08:00–16:00 IST on trading days, every 30 minutes otherwise",
        };

        var movers = new
        {
            table = "dhan_market_movers",
            approxRows = Rows("dhan_market_movers"),
            firstSnapshotIst = Ist(await db.DhanMarketMovers.MinAsync(m => (DateTime?)m.SnapshotUtc, cancellationToken)),
            lastSnapshotIst = Ist(await db.DhanMarketMovers.MaxAsync(m => (DateTime?)m.SnapshotUtc, cancellationToken)),
            recorded = "every quarter hour from 09:30 IST to the derivatives close, trading days",
        };

        var lastWeek = await db.DhanCompanyInfo.MaxAsync(c => (DateOnly?)c.WeekOf, cancellationToken);
        var companyInfo = new
        {
            table = "dhan_company_info",
            approxRows = Rows("dhan_company_info"),
            firstWeekOf = await db.DhanCompanyInfo.MinAsync(c => (DateOnly?)c.WeekOf, cancellationToken) is DateOnly f ? Date(f) : null,
            lastWeekOf = lastWeek is DateOnly l ? Date(l) : null,
            stocksInLastWeek = lastWeek is DateOnly week ? await db.DhanCompanyInfo.CountAsync(c => c.WeekOf == week, cancellationToken) : 0,
            recorded = "each Saturday, every F&O stock",
        };

        var chain = new
        {
            table = "option_chain_snapshots",
            approxRows = Rows("option_chain_snapshots"),
            firstCaptureIst = Ist(await db.OptionChainSnapshots.MinAsync(x => (DateTime?)x.CapturedUtc, cancellationToken)),
            lastCaptureIst = Ist(await db.OptionChainSnapshots.MaxAsync(x => (DateTime?)x.CapturedUtc, cancellationToken)),
            underlyings = await UnderlyingsAsync(cancellationToken),
            recorded = "every few seconds to a minute in the session for the indices and MCX; F&O stocks ATM±10 every few minutes",
        };

        var candles = new List<object>();
        foreach (string symbol in ProbeSymbols)
        {
            foreach (string resolution in ProbeResolutions)
            {
                var slice = db.Candles.Where(c => c.Symbol == symbol && c.Resolution == resolution);
                var first = await slice.MinAsync(c => (DateTime?)c.TimeStampUtc, cancellationToken);
                if (first is null) continue;
                var last = await slice.MaxAsync(c => (DateTime?)c.TimeStampUtc, cancellationToken);
                candles.Add(new
                {
                    symbol,
                    interval = resolution == "D" ? "day" : $"{resolution}m",
                    from = resolution == "D" ? Date(IstTime.DateOf(first.Value)) : Ist(first),
                    to = resolution == "D" ? Date(IstTime.DateOf(last!.Value)) : Ist(last),
                });
            }
        }

        var lastLive = await db.LiveBars.Where(b => b.Symbol == ProbeSymbols[0] && b.Resolution == "1m").MaxAsync(b => (DateTime?)b.BarStartUtc, cancellationToken);
        var priceHistory = new
        {
            tables = "candles, live_bars",
            approxRows = new { candles = Rows("candles"), liveBars = Rows("live_bars") },
            indices = candles,
            nifty50LastLiveBarIst = Ist(lastLive),
            others = "any symbol in the instrument master the desk has recorded: F&O shares' daily and 5-minute candles from August 2020, the rest from when they were first recorded; ask price-history",
        };

        var live = db.SimulationRuns.Where(r => r.Mode == StrategyRunControl.LivePaperMode);
        var runs = new
        {
            tables = "simulation_runs, paper_positions",
            approxRows = new { runs = Rows("simulation_runs"), legs = Rows("paper_positions") },
            firstRunIst = Ist(await live.MinAsync(r => (DateTime?)(r.StartedUtc ?? r.CreatedUtc), cancellationToken)),
            lastRunIst = Ist(await live.MaxAsync(r => (DateTime?)(r.StartedUtc ?? r.CreatedUtc), cancellationToken)),
        };

        return new Coverage(Ist(nowUtc)!, new Dictionary<string, object>
        {
            ["news"] = news,
            ["movers"] = movers,
            ["company-info"] = companyInfo,
            ["option-chain"] = chain,
            ["price-history"] = priceHistory,
            ["runs"] = runs,
        });
    }

    /// <summary>PostgreSQL's row estimates for the gateway's tables; none on EF's in-memory store (unit tests).</summary>
    private async Task<Dictionary<string, long>> RowEstimatesAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql()) return [];
        var rows = await db.Database
            .SqlQuery<TableRows>($"""
                SELECT c.relname AS "Name", c.reltuples::bigint AS "Rows"
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p') AND c.relname = ANY({Tables})
                """)
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Name, r => r.Rows, StringComparer.Ordinal);
    }

    /// <summary>
    /// Every underlying the chain table holds: on PostgreSQL a skip scan of the (underlying, expiry, time) index, one
    /// probe per underlying, where SELECT DISTINCT would read all 70 million rows.
    /// </summary>
    private async Task<List<string>> UnderlyingsAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsNpgsql())
            return await db.OptionChainSnapshots.Select(x => x.Underlying).Distinct().OrderBy(u => u).ToListAsync(cancellationToken);

        return await db.Database.SqlQueryRaw<string>("""
            WITH RECURSIVE u AS (
                (SELECT "Underlying" AS v FROM option_chain_snapshots ORDER BY "Underlying" LIMIT 1)
                UNION ALL
                SELECT (SELECT s."Underlying" FROM option_chain_snapshots s WHERE s."Underlying" > u.v ORDER BY s."Underlying" LIMIT 1)
                FROM u WHERE u.v IS NOT NULL
            )
            SELECT v AS "Value" FROM u WHERE v IS NOT NULL
            """).ToListAsync(cancellationToken);
    }
}
