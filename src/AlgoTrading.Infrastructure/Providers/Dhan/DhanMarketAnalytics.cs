using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// Dhan's "Market Analytics" on the ₹999 plan: news headlines with sentiment, and
// market movers. Both are REST data APIs: 5 requests a second and 100,000 a day
// per account, shared with history and the chain, so every call goes through
// DhanApiClient and its process-wide DhanRateGate (DhanRateClass.Data). The
// recorders here make about 100 news and 200 movers calls on a trading day.

/// <summary>The NSE stocks with a future still listed: the desk's F&amp;O stocks, about 210.</summary>
public static class DhanFnoStocks
{
    /// <summary>Their names ("RELIANCE", "M&amp;M"), upper-case; indices are not stocks.</summary>
    public static async Task<HashSet<string>> NamesAsync(TradingDbContext db, DateOnly today, CancellationToken cancellationToken = default)
    {
        var underlyings = await db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.ExpiryDate != null && i.ExpiryDate >= today)
            .Select(i => i.Underlying)
            .Distinct()
            .ToListAsync(cancellationToken);
        return underlyings
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim().ToUpperInvariant())
            .Where(u => !UnderlyingCatalog.IsIndex(u))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The platform's symbol for a stock's cash instrument.</summary>
    public static string EquitySymbol(string name) => $"NSE:{name}-EQ";

    /// <summary>The stock in "NSE:RELIANCE-EQ"; null for anything else.</summary>
    public static string? NameOf(string? symbol)
    {
        var s = (symbol ?? string.Empty).Trim().ToUpperInvariant();
        return s.StartsWith("NSE:", StringComparison.Ordinal) && s.EndsWith("-EQ", StringComparison.Ordinal) && s.Length > 7
            ? s[4..^3]
            : null;
    }
}

/// <summary>The stocks the desk cares about, and their NSE security ids as Dhan names them.</summary>
public sealed record DhanStockScope(IReadOnlySet<string> Fno, IReadOnlySet<string> Watchlist, IReadOnlyDictionary<long, string> ById)
{
    public static readonly DhanStockScope Empty = new(new HashSet<string>(), new HashSet<string>(), new Dictionary<long, string>());
}

/// <summary>
/// Builds <see cref="DhanStockScope"/>: the F&amp;O stocks, and the stocks on a
/// watchlist (the recording list's active rows and every user's own list).
/// </summary>
public sealed class DhanWatchedStocks
{
    private readonly TradingDbContext _db;

    public DhanWatchedStocks(TradingDbContext db) => _db = db;

    public async Task<DhanStockScope> BuildAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        var fno = await DhanFnoStocks.NamesAsync(_db, today, cancellationToken);

        var listed = await _db.LiveWatchlistItems.AsNoTracking().Where(w => w.IsActive).Select(w => w.Symbol).ToListAsync(cancellationToken);
        listed.AddRange(await _db.UserWatchlistItems.AsNoTracking().Select(w => w.Symbol).ToListAsync(cancellationToken));
        var watchlist = listed.Select(DhanFnoStocks.NameOf).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var symbols = fno.Concat(watchlist).Select(DhanFnoStocks.EquitySymbol).Distinct().ToList();
        var vendors = await _db.InstrumentVendorSymbols.AsNoTracking()
            .Where(v => v.ProviderKey == DhanProvider.Key && symbols.Contains(v.CanonicalSymbol))
            .Select(v => new { v.CanonicalSymbol, v.VendorSymbol })
            .ToListAsync(cancellationToken);

        var byId = new Dictionary<long, string>();
        foreach (var v in vendors)
        {
            if (DhanInstrument.Parse(v.VendorSymbol) is { Segment: DhanInstruments.NseEquity } dhan && DhanFnoStocks.NameOf(v.CanonicalSymbol) is { } name)
                byId.TryAdd(dhan.SecurityId, name);
        }

        return new DhanStockScope(fno, watchlist, byId);
    }
}

// ------------------------------------------------------------------ news

/// <summary>What one news poll did.</summary>
public sealed record DhanNewsReport(int Read, int Stored);

/// <summary>Reads Dhan's news answer. Pure, so the mapping is pinned by tests against Dhan's sample.</summary>
public static class DhanNewsParse
{
    /// <summary>The items of <c>data.latestNews</c> and <c>data.nextNews</c>, first sighting at <paramref name="seenUtc"/>; duplicates within the answer dropped.</summary>
    public static List<DhanNewsItem> Items(JsonElement root, DateTime seenUtc)
    {
        var items = new List<DhanNewsItem>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return items;

        foreach (var bucket in new[] { "latestNews", "nextNews" })
        {
            if (!data.TryGetProperty(bucket, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in list.EnumerateArray())
            {
                if (Item(entry, seenUtc) is { } item && keys.Add(item.DedupKey)) items.Add(item);
            }
        }

        return items;
    }

    private static DhanNewsItem? Item(JsonElement e, DateTime seenUtc)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var news = e.TryGetProperty("newsObject", out var n) && n.ValueKind == JsonValueKind.Object ? n : default;
        string title = Text(news, "title");
        if (title.Length == 0) return null;

        string published = Text(e, "publishDate");
        string isin = Text(e, "isinCode");
        int? nse = Int(e, "nseScripCode");
        return new DhanNewsItem
        {
            FirstSeenUtc = seenUtc,
            PublishedUtc = PublishedUtc(published),
            PublishedText = Cut(published, 32),
            Title = title,
            Summary = Text(news, "text"),
            Sentiment = Cut(Text(news, "overallSentiment").ToLowerInvariant(), 16),
            Category = Cut(Text(e, "category"), 48),
            SubCategory = Cut(Text(e, "subCategory"), 120),
            StockName = Cut(Text(e, "stockName"), 200),
            Isin = Cut(isin, 16),
            NseSecurityId = nse is > 0 ? nse : null,
            BseScripCode = Int(e, "bseScripCode") is int bse && bse > 0 ? bse : null,
            Symbol = Cut(Text(e, "smSymbol").ToUpperInvariant(), 40),
            DisplaySymbol = Cut(Text(e, "displaySymbol"), 64),
            DedupKey = DedupKey(title, published, isin.Length > 0 ? isin : nse?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
        };
    }

    /// <summary>SHA-256 (hex) of the trimmed title, the publish time and the stock.</summary>
    public static string DedupKey(string title, string published, string stock) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{title.Trim()}|{published.Trim()}|{stock.Trim()}"))).ToLowerInvariant();

    /// <summary>"2026-11-13 10:42:00" (or a bare date), read as IST, in UTC; null when unreadable.</summary>
    public static DateTime? PublishedUtc(string text)
    {
        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"];
        return DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ist)
            ? IstTime.FromIst(ist)
            : null;
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i
        : e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out i) ? i
        : null;

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}

/// <summary>
/// Polls Dhan's news and stores the items it has not seen before. Insert-only,
/// like the RSS recorder: an item already stored is left as it is.
/// </summary>
public sealed class DhanNewsRecorder
{
    /// <summary>Dhan's most per call.</summary>
    public const int Limit = 50;

    private readonly DhanApiClient _api;
    private readonly TradingDbContext _db;
    private readonly ILogger<DhanNewsRecorder> _logger;

    public DhanNewsRecorder(DhanApiClient api, TradingDbContext db, ILogger<DhanNewsRecorder> logger)
    {
        _api = api;
        _db = db;
        _logger = logger;
    }

    /// <summary>The request: the latest 50 across every category. The client id is a body field on this API.</summary>
    public static Dictionary<string, object> Request(string clientId) => new()
    {
        ["dhanClientId"] = clientId,
        ["categories"] = new[] { "ALL" },
        ["limit"] = Limit,
    };

    public async Task<DhanNewsReport> RecordAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var (clientId, _) = await _api.ResolveTokenAsync(cancellationToken);
        using var answer = await _api.PostAsync("/data/newsheadline", Request(clientId), DhanRateClass.Data, cancellationToken);
        var items = DhanNewsParse.Items(answer.RootElement, nowUtc);
        int stored = await InsertNewAsync(items, cancellationToken);
        _logger.LogDebug("Dhan news: {Stored} new of {Read}.", stored, items.Count);
        return new DhanNewsReport(items.Count, stored);
    }

    /// <summary>Stores the items whose key is not stored yet; a clash with a concurrent insert costs only that item.</summary>
    public async Task<int> InsertNewAsync(List<DhanNewsItem> candidates, CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0) return 0;
        var keys = candidates.Select(c => c.DedupKey).ToList();
        var known = (await _db.DhanNewsItems.AsNoTracking().Where(n => keys.Contains(n.DedupKey)).Select(n => n.DedupKey).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var fresh = candidates.Where(c => !known.Contains(c.DedupKey)).ToList();
        if (fresh.Count == 0) return 0;

        _db.DhanNewsItems.AddRange(fresh);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return fresh.Count;
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            int stored = 0;
            foreach (var item in fresh)
            {
                item.Id = 0;
                _db.DhanNewsItems.Add(item);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    stored++;
                }
                catch (DbUpdateException)
                {
                }
                finally
                {
                    _db.ChangeTracker.Clear();
                }
            }

            return stored;
        }
    }
}

/// <summary>Which news the owner hears about: indices, the F&amp;O stocks and the watchlist.</summary>
public static partial class DhanNewsRelevance
{
    public const string Watchlist = "watchlist";
    public const string Fno = "F&O";
    public const string Index = "index";

    /// <summary>
    /// <see cref="Watchlist"/>, <see cref="Fno"/> or <see cref="Index"/> for an item the owner hears
    /// about; null for the rest. The stock is found by its NSE security id first,
    /// then by its symbol. Market-wide news (no stock) counts as about an index
    /// when it names one.
    /// </summary>
    public static string? Tag(DhanNewsItem item, DhanStockScope scope)
    {
        string? stock = item.NseSecurityId is int id && scope.ById.TryGetValue(id, out var byId) ? byId
            : item.Symbol.Length > 0 ? item.Symbol.ToUpperInvariant() : null;
        if (stock is not null)
        {
            if (scope.Watchlist.Contains(stock)) return Watchlist;
            if (scope.Fno.Contains(stock)) return Fno;
            if (UnderlyingCatalog.IsIndex(stock)) return Index;
        }

        bool marketWide = item.NseSecurityId is null && item.Isin.Length == 0 && item.Symbol.Length == 0;
        return marketWide && IndexWords().IsMatch(item.Title) ? Index : null;
    }

    [GeneratedRegex(@"\b(nifty|sensex|bankex|bank\s*nifty|fin\s*nifty|india\s*vix)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IndexWords();
}

/// <summary>Overnight news for the morning briefing: how much, how much of it negative, and on which stocks.</summary>
public sealed record DhanOvernightNews(int Count, int Negative, int Positive, IReadOnlyList<string> NegativeStocks);

/// <summary>The news blocks Ira gets. Code puts every word together; no model writes any of it.</summary>
public static class DhanNewsText
{
    /// <summary>Items listed in one message at most; the rest are counted.</summary>
    public const int MaxItems = 10;

    /// <summary>
    /// <code>
    /// &lt;b&gt;News&lt;/b&gt; · 3 new (Dhan)
    /// • RELIANCE (F&amp;O) · negative · 10:42
    ///   Reliance shares slip after …
    /// </code>
    /// The first of the day says "Overnight news" and stamps each item with its day.
    /// </summary>
    public static string News(IReadOnlyList<(DhanNewsItem Item, string Tag)> items, bool overnight)
    {
        var text = new StringBuilder($"<b>{(overnight ? "Overnight news" : "News")}</b> · {items.Count} (Dhan)");
        foreach (var (item, tag) in items.Take(MaxItems))
        {
            string who = item.Symbol.Length > 0 ? item.Symbol : item.DisplaySymbol.Length > 0 ? item.DisplaySymbol : "Market";
            string when = item.PublishedUtc is DateTime at
                ? IstTime.ToIst(at).ToString(overnight ? "ddd HH:mm" : "HH:mm", CultureInfo.InvariantCulture)
                : "time not given";
            string sentiment = item.Sentiment.Length > 0 ? item.Sentiment : "no sentiment";
            text.Append($"\n• {Html(who)} ({Html(tag)}) · {Html(sentiment)} · {when}\n  {Html(item.Title)}");
        }

        if (items.Count > MaxItems) text.Append($"\n… and {items.Count - MaxItems} more");
        return text.ToString();
    }

    /// <summary>"warn" when any item is negative, else "info".</summary>
    public static string Severity(IEnumerable<(DhanNewsItem Item, string Tag)> items) =>
        items.Any(i => i.Item.Sentiment == "negative") ? "warn" : "info";

    /// <summary>The morning briefing's facts from the relevant items since the last close.</summary>
    public static DhanOvernightNews Overnight(IReadOnlyList<(DhanNewsItem Item, string Tag)> items) => new(
        items.Count,
        items.Count(i => i.Item.Sentiment == "negative"),
        items.Count(i => i.Item.Sentiment == "positive"),
        items.Where(i => i.Item.Sentiment == "negative" && i.Tag != DhanNewsRelevance.Index && i.Item.Symbol.Length > 0)
            .Select(i => i.Item.Symbol).Distinct(StringComparer.Ordinal).Take(3).ToList());

    private static string Html(string text) => WebUtility.HtmlEncode(text);
}

/// <summary>Reads relevant news back for Ira and the morning briefing.</summary>
public static class DhanNewsReader
{
    /// <summary>The items stored after <paramref name="afterId"/>, oldest first, at most <paramref name="max"/>.</summary>
    public static Task<List<DhanNewsItem>> AfterAsync(TradingDbContext db, long afterId, int max, CancellationToken cancellationToken) =>
        db.DhanNewsItems.AsNoTracking().Where(n => n.Id > afterId).OrderBy(n => n.Id).Take(max).ToListAsync(cancellationToken);

    /// <summary>
    /// The relevant items first seen since <paramref name="sinceUtc"/>, for the morning briefing; null when
    /// the recorder stored nothing at all in that time (off, or not signed in), so the briefing says nothing
    /// rather than "no news".
    /// </summary>
    public static async Task<DhanOvernightNews?> OvernightAsync(TradingDbContext db, DhanStockScope scope, DateTime sinceUtc, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var items = await db.DhanNewsItems.AsNoTracking()
            .Where(n => n.FirstSeenUtc >= sinceUtc && n.FirstSeenUtc <= nowUtc)
            .OrderBy(n => n.Id)
            .ToListAsync(cancellationToken);
        if (items.Count == 0) return null;
        return DhanNewsText.Overnight(Tagged(items, scope));
    }

    public static List<(DhanNewsItem Item, string Tag)> Tagged(IEnumerable<DhanNewsItem> items, DhanStockScope scope) =>
        items.Select(i => (Item: i, Tag: DhanNewsRelevance.Tag(i, scope)))
            .Where(x => x.Tag is not null)
            .Select(x => (x.Item, x.Tag!))
            .ToList();
}

// ---------------------------------------------------------------- movers

/// <summary>Which expiry a movers query names.</summary>
public enum DhanMoverExpiry
{
    /// <summary>None: a cash query.</summary>
    None,

    /// <summary>The nearest NSE stock future.</summary>
    StockFuture,

    /// <summary>The nearest NSE stock option (the monthly).</summary>
    StockOption,

    /// <summary>The nearest NIFTY option (the weekly).</summary>
    IndexOption,
}

/// <summary>One movers query of a snapshot.</summary>
public sealed record DhanMoverQuery(string Name, string Segment, string Instrument, string Category, DhanMoverExpiry Expiry, string? Universe = null);

/// <summary>What one snapshot did: the rows stored, and each query that failed with why.</summary>
public sealed record DhanMoversReport(int Rows, IReadOnlyList<string> Failures);

/// <summary>The snapshot's queries, and the reading of Dhan's answer. Pure, so pinned by tests.</summary>
public static class DhanMoverQueries
{
    /// <summary>
    /// Price gainers and losers among the F&amp;O stocks; OI gainers, OI losers and
    /// top volume in stock futures; OI gainers in stock options; highest OI and
    /// top volume in index options, which carry the PCR. Eight calls a snapshot.
    /// </summary>
    public static readonly IReadOnlyList<DhanMoverQuery> Default =
    [
        new("EQUITY PRICE_GAINERS", "NSE_EQ", "EQUITY", "PRICE_GAINERS", DhanMoverExpiry.None, "FNO_STOCKS"),
        new("EQUITY PRICE_LOSERS", "NSE_EQ", "EQUITY", "PRICE_LOSERS", DhanMoverExpiry.None, "FNO_STOCKS"),
        new("FUTSTK OI_GAINERS", "NSE_FNO", "FUTSTK", "OI_GAINERS", DhanMoverExpiry.StockFuture),
        new("FUTSTK OI_LOSERS", "NSE_FNO", "FUTSTK", "OI_LOSERS", DhanMoverExpiry.StockFuture),
        new("FUTSTK TOP_VOLUME", "NSE_FNO", "FUTSTK", "TOP_VOLUME", DhanMoverExpiry.StockFuture),
        new("OPTSTK OI_GAINERS", "NSE_FNO", "OPTSTK", "OI_GAINERS", DhanMoverExpiry.StockOption),
        new("OPTIDX HIGHEST_OI", "NSE_FNO", "OPTIDX", "HIGHEST_OI", DhanMoverExpiry.IndexOption),
        new("OPTIDX TOP_VOLUME", "NSE_FNO", "OPTIDX", "TOP_VOLUME", DhanMoverExpiry.IndexOption),
    ];

    /// <summary>The request body, with Dhan's exact field names.</summary>
    public static Dictionary<string, object> Request(DhanMoverQuery query, DateOnly? expiry, int limit)
    {
        var body = new Dictionary<string, object>
        {
            ["exchangeSegment"] = query.Segment,
            ["instrument"] = new[] { query.Instrument },
            ["category"] = query.Category,
            ["limit"] = Math.Clamp(limit, 1, 100),
        };
        if (expiry is { } e) body["expiry"] = e.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (query.Universe is { } u) body["universe"] = u;
        return body;
    }

    /// <summary>The rows of <c>data</c>, ranked from 1 in Dhan's order.</summary>
    public static List<DhanMarketMover> Rows(JsonElement root, DhanMoverQuery query, DateOnly? expiry, DateTime snapshotUtc, DateTime fetchedUtc)
    {
        var rows = new List<DhanMarketMover>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return rows;

        int rank = 0;
        foreach (var e in data.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            rows.Add(new DhanMarketMover
            {
                SnapshotUtc = snapshotUtc,
                FetchedUtc = fetchedUtc,
                Query = query.Name,
                Category = query.Category,
                RequestExpiry = expiry,
                Rank = ++rank,
                SecurityId = Cut(Text(e, "securityId"), 20),
                ExchangeSegment = Cut(Text(e, "exchangeSegment"), 16),
                TradingSymbol = Cut(Text(e, "tradingSymbol"), 64),
                DisplayName = Cut(Text(e, "displayName"), 160),
                Instrument = Cut(Text(e, "instrument"), 16),
                Expiry = DateOnly.TryParseExact(Text(e, "expiry"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var x) ? x : null,
                StrikePrice = Number(e, "strikePrice"),
                TickSize = Number(e, "tickSize"),
                LotSize = Number(e, "lotSize") is decimal lot ? (int)lot : null,
                Ltp = Number(e, "ltp"),
                Change = Number(e, "change"),
                ChangePercent = Number(e, "changePercent"),
                Volume = Number(e, "volume") is decimal v ? (long)v : null,
                TradedValue = Number(e, "tradedValue"),
                UnderlyingSecurityId = Cut(Text(e, "underlyingSecurityId"), 20),
                UnderlyingLtp = Number(e, "underlyingLtp"),
                PremiumDiscount = Number(e, "premiumDiscount"),
                PremiumDiscountPercent = Number(e, "premiumDiscountPercent"),
                OpenInterest = Number(e, "openInterest") is decimal oi ? (long)oi : null,
                OpenInterestChange = Number(e, "openInterestChange") is decimal oic ? (long)oic : null,
                OpenInterestChangePercent = Number(e, "openInterestChangePercent"),
                PutCallRatio = Number(e, "putCallRatio"),
            });
        }

        return rows;
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? string.Empty,
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty,
        } : string.Empty;

    private static decimal? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out decimal d) ? d : null;

    private static string Cut(string text, int max) => text.Length > max ? text[..max] : text;
}

/// <summary>
/// Takes one movers snapshot: every query of <see cref="DhanMoverQueries.Default"/>,
/// one call each through the rate gate. A query that fails costs only its own rows;
/// one that names a futures or options expiry the instrument table does not list is
/// skipped and said.
/// </summary>
public sealed class DhanMoversRecorder
{
    private readonly DhanApiClient _api;
    private readonly TradingDbContext _db;
    private readonly ILogger<DhanMoversRecorder> _logger;

    public DhanMoversRecorder(DhanApiClient api, TradingDbContext db, ILogger<DhanMoversRecorder> logger)
    {
        _api = api;
        _db = db;
        _logger = logger;
    }

    /// <summary>Whether a slot was already taken (an API restart inside it).</summary>
    public Task<bool> TakenAsync(DateTime snapshotUtc, CancellationToken cancellationToken = default) =>
        _db.DhanMarketMovers.AsNoTracking().AnyAsync(m => m.SnapshotUtc == snapshotUtc, cancellationToken);

    public async Task<DhanMoversReport> RecordAsync(DateTime snapshotUtc, int limit, CancellationToken cancellationToken = default)
    {
        var today = IstTime.DateOf(snapshotUtc);
        var expiries = new Dictionary<DhanMoverExpiry, DateOnly?>
        {
            [DhanMoverExpiry.None] = null,
            [DhanMoverExpiry.StockFuture] = await NearestAsync(i => i.InstrumentType == "FUT" && !Indices.Contains(i.Underlying), today, cancellationToken),
            [DhanMoverExpiry.StockOption] = await NearestAsync(i => (i.OptionType == "CE" || i.OptionType == "PE") && !Indices.Contains(i.Underlying), today, cancellationToken),
            [DhanMoverExpiry.IndexOption] = await NearestAsync(i => (i.OptionType == "CE" || i.OptionType == "PE") && i.Underlying == "NIFTY", today, cancellationToken),
        };

        var rows = new List<DhanMarketMover>();
        var failures = new List<string>();
        foreach (var query in DhanMoverQueries.Default)
        {
            var expiry = expiries[query.Expiry];
            if (query.Expiry != DhanMoverExpiry.None && expiry is null)
            {
                failures.Add($"{query.Name}: no {query.Expiry} expiry in the instrument table");
                continue;
            }

            try
            {
                using var answer = await _api.PostAsync("/data/marketmovers", DhanMoverQueries.Request(query, expiry, limit), DhanRateClass.Data, cancellationToken);
                rows.AddRange(DhanMoverQueries.Rows(answer.RootElement, query, expiry, snapshotUtc, DateTime.UtcNow));
            }
            catch (DhanApiException ex) when (ex.StopsEverything)
            {
                throw;
            }
            catch (Exception ex) when (ex is DhanApiException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{query.Name}: {ex.Message}");
            }
        }

        if (rows.Count > 0)
        {
            _db.DhanMarketMovers.AddRange(rows);
            await _db.SaveChangesAsync(cancellationToken);
            _db.ChangeTracker.Clear();
        }

        _logger.LogDebug("Dhan movers {Slot:HH:mm} IST: {Rows} rows, {Failed} query(ies) failed.", IstTime.ToIst(snapshotUtc), rows.Count, failures.Count);
        return new DhanMoversReport(rows.Count, failures);
    }

    private static readonly List<string> Indices = UnderlyingCatalog.IndexUnderlyings.ToList();

    private async Task<DateOnly?> NearestAsync(System.Linq.Expressions.Expression<Func<Instrument, bool>> filter, DateOnly today, CancellationToken cancellationToken) =>
        await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.ExpiryDate != null && i.ExpiryDate >= today)
            .Where(filter)
            .Select(i => i.ExpiryDate)
            .OrderBy(d => d)
            .FirstOrDefaultAsync(cancellationToken);
}

/// <summary>The movers summary Ira gets: compact, a line per ranking.</summary>
public static partial class DhanMoversText
{
    public const int Top = 5;

    /// <summary>
    /// <code>
    /// &lt;b&gt;Movers&lt;/b&gt; · 11:00 IST (Dhan)
    /// Gainers: TATAMOTORS +4.20%, …
    /// Losers: …
    /// OI up, stock futures: … · OI down: …
    /// Most traded futures: …
    /// Index options: PCR 1.12; most OI: …
    /// </code>
    /// </summary>
    public static string Summary(DateTime slotUtc, bool close, IReadOnlyList<DhanMarketMover> rows)
    {
        var by = rows.GroupBy(r => r.Query).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Rank).ToList(), StringComparer.Ordinal);
        List<DhanMarketMover> Of(string query) => by.TryGetValue(query, out var list) ? list : [];

        var text = new StringBuilder($"<b>{(close ? "Movers at the close" : "Movers")}</b> · {IstTime.ToIst(slotUtc):HH:mm} IST (Dhan)");
        Line("Gainers", Of("EQUITY PRICE_GAINERS"), r => $"{Name(r)} {Percent(r.ChangePercent)}");
        Line("Losers", Of("EQUITY PRICE_LOSERS"), r => $"{Name(r)} {Percent(r.ChangePercent)}");
        Line("OI up, stock futures", Of("FUTSTK OI_GAINERS"), r => $"{Name(r)} {Percent(r.OpenInterestChangePercent)}");
        Line("OI down, stock futures", Of("FUTSTK OI_LOSERS"), r => $"{Name(r)} {Percent(r.OpenInterestChangePercent)}");
        Line("Most traded futures", Of("FUTSTK TOP_VOLUME"), r => $"{Name(r)} {Percent(r.ChangePercent)}");
        Line("OI up, stock options", Of("OPTSTK OI_GAINERS"), r => $"{Html(Label(r))} {Percent(r.OpenInterestChangePercent)}");

        var indexOi = Of("OPTIDX HIGHEST_OI");
        if (indexOi.Count > 0)
        {
            string pcr = indexOi.Select(r => r.PutCallRatio).FirstOrDefault(p => p is not null) is decimal p
                ? $"PCR {p.ToString("0.00", CultureInfo.InvariantCulture)}; "
                : string.Empty;
            text.Append($"\nIndex options: {pcr}most OI: {string.Join(", ", indexOi.Take(3).Select(r => Html(Label(r))))}");
        }

        if (rows.Count == 0) text.Append("\nNo rows came back from Dhan for this snapshot.");
        return text.ToString();

        void Line(string title, List<DhanMarketMover> list, Func<DhanMarketMover, string> item)
        {
            if (list.Count > 0) text.Append($"\n{title}: {string.Join(", ", list.Take(Top).Select(item))}");
        }
    }

    /// <summary>
    /// The stock a row is about: its trading symbol, with a future's month and "FUT" dropped
    /// ("BAJAJ-AUTO-Dec2026-FUT" is BAJAJ-AUTO; a share's own dash stays).
    /// </summary>
    private static string Name(DhanMarketMover r)
    {
        string s = r.TradingSymbol.Length > 0 ? r.TradingSymbol : r.DisplayName;
        return Html(FutureSuffix().Replace(s, string.Empty));
    }

    [GeneratedRegex(@"-[A-Za-z]{3}\d{4}-FUT$", RegexOptions.CultureInvariant)]
    private static partial Regex FutureSuffix();

    private static string Label(DhanMarketMover r) => r.DisplayName.Length > 0 ? r.DisplayName : r.TradingSymbol;

    private static string Percent(decimal? value) => value is decimal v
        ? (v > 0 ? "+" : string.Empty) + Math.Round(v, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture) + "%"
        : "n/a";

    private static string Html(string text) => WebUtility.HtmlEncode(text);
}

// -------------------------------------------------------------- schedule

/// <summary>
/// When news is polled and posted, and which movers slot is due. Pure, so every
/// timing rule is a test.
/// </summary>
public static class DhanAnalyticsSchedule
{
    /// <summary>A trading day's news window, IST: the pre-open morning to a little after the close.</summary>
    public static readonly TimeSpan DayFrom = new(8, 0, 0);

    public static readonly TimeSpan DayUntil = new(16, 0, 0);

    /// <summary>Movers snapshots are on the quarter hours.</summary>
    public static readonly TimeSpan SlotEvery = TimeSpan.FromMinutes(15);

    /// <summary>A slot missed by more than this (the API down) is not taken late: the movers have moved on.</summary>
    public static readonly TimeSpan SlotLate = TimeSpan.FromMinutes(10);

    /// <summary>Rounds start a whole interval apart, give or take the timer's seconds.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    /// <summary>08:00–16:00 IST on an NSE trading day.</summary>
    public static bool InDayWindow(DateTime nowUtc, bool isTradingDay)
    {
        var time = IstTime.ToIst(nowUtc).TimeOfDay;
        return isTradingDay && time >= DayFrom && time < DayUntil;
    }

    /// <summary>The news cadence now: every few minutes in the day window, slower outside it.</summary>
    public static TimeSpan NewsEvery(DhanNewsSettings settings, bool inDayWindow) =>
        TimeSpan.FromMinutes(Math.Max(1, inDayWindow ? settings.SessionEveryMinutes : settings.OffHoursEveryMinutes));

    public static bool NewsDue(DateTime nowUtc, DateTime? lastPollUtc, TimeSpan every) =>
        lastPollUtc is null || nowUtc - lastPollUtc.Value >= every - Slack;

    /// <summary>
    /// The movers slot due now: the latest quarter hour at or before now, from
    /// fifteen minutes after the open to the derivatives close, if it is less than
    /// <see cref="SlotLate"/> old. Null outside the session.
    /// </summary>
    public static DateTime? MoversSlot(DateTime nowUtc, DateTime openUtc, DateTime closeUtc)
    {
        var slot = Floor(nowUtc);
        if (slot < openUtc + SlotEvery || slot > closeUtc) return null;
        return nowUtc - slot < SlotLate ? slot : null;
    }

    /// <summary>The day's last slot: the close itself, on a quarter hour.</summary>
    public static DateTime LastSlot(DateTime closeUtc) => Floor(closeUtc);

    /// <summary>Ira hears the movers on the hour from 10:00 IST, and once at the close: at most hourly, never every slot.</summary>
    public static bool MoversToIra(DateTime slotUtc, DateTime closeUtc)
    {
        if (slotUtc == LastSlot(closeUtc)) return true;
        var ist = IstTime.ToIst(slotUtc);
        return ist.Minute == 0 && ist.Hour >= 10;
    }

    private static DateTime Floor(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % SlotEvery.Ticks, DateTimeKind.Utc);
}

/// <summary>
/// Where Ira's news posts stand: the last item posted and the IST day of that post,
/// stored as "1234 on 2026-12-07" (<see cref="Key"/>). The first post of a day is
/// the overnight block.
/// </summary>
public sealed record DhanNewsMark(long ThroughId, DateOnly Day)
{
    public const string Key = "dhan.news.ira.through";

    public string Stored => $"{ThroughId.ToString(CultureInfo.InvariantCulture)} on {Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    public static DhanNewsMark? FromStored(string? stored)
    {
        var parts = (stored ?? string.Empty).Split(" on ", 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2
               && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id)
               && DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? new DhanNewsMark(id, day)
            : null;
    }
}
