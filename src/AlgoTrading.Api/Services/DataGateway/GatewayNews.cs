using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Persistence.Configurations;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/news</c>: Dhan's headlines the desk recorded, newest first, searched by words (PostgreSQL full-text
/// search over the headline and its summary), by stock, by Dhan's sentiment and by the days they were first seen.
/// </summary>
/// <remarks>
/// The days are the days the desk first saw a headline, not Dhan's publish date: Dhan sends only the date, so the
/// first sighting is the only time of day there is. The range is bounded (92 days) and so is the answer (50 rows);
/// the search uses the GIN index <c>IX_dhan_news_items_search</c>, the dates the <c>FirstSeenUtc</c> index.
/// </remarks>
public sealed class GatewayNews(TradingDbContext db, DataGatewaySymbols symbols)
{
    public const int DefaultLimit = 20, MaxLimit = 50, DefaultDays = 7, MaxDays = 92, MaxSearchChars = 100;

    public const string Source = "Dhan news headlines (POST /v2/data/newsheadline), recorded every 5 minutes 08:00–16:00 IST on trading days and every 30 minutes otherwise";

    public async Task<DataGatewayAnswer> SearchAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("q", "symbol", "sentiment", "from", "to", "limit");
        string? words = query.Text("q", MaxSearchChars);
        string? symbolText = query.Text("symbol", 40);
        string? sentiment = query.OneOf("sentiment", "positive", "negative", "neutral");
        var (from, to) = query.Range("from", "to", DefaultDays, MaxDays);
        int limit = query.Int("limit", 1, MaxLimit) ?? DefaultLimit;

        DataGatewaySymbol? stock = null;
        if (symbolText is not null)
        {
            stock = await symbols.ResolveAsync(symbolText, "symbol", cancellationToken);
            if (!stock.IsStock)
                throw DataGatewayRefusal.BadRequest($"News is filed by company, and {stock.Name} is not an NSE share. For news about an index, search for it: q={stock.Name}.");
        }

        var fromUtc = IstTime.StartOfDayUtc(from);
        var toUtc = IstTime.StartOfDayUtc(to.AddDays(1));
        var rows = db.DhanNewsItems.AsNoTracking().Where(n => n.FirstSeenUtc >= fromUtc && n.FirstSeenUtc < toUtc);
        if (stock is not null) rows = rows.Where(n => n.Symbol == stock.Name);
        if (sentiment is not null) rows = rows.Where(n => n.Sentiment == sentiment);
        if (words is not null) rows = Matching(rows, words);

        var page = await rows
            .OrderByDescending(n => n.FirstSeenUtc).ThenByDescending(n => n.Id)
            .Take(limit + 1)
            .Select(n => new { n.Id, n.FirstSeenUtc, n.PublishedUtc, n.Title, n.Summary, n.Sentiment, n.Category, n.Symbol, n.StockName })
            .ToListAsync(cancellationToken);
        bool truncated = page.Count > limit;
        if (truncated) page.RemoveAt(page.Count - 1);

        var items = page.Select(n => new
        {
            id = n.Id,
            seenIst = Ist(n.FirstSeenUtc),
            publishedOn = n.PublishedUtc is DateTime p ? Date(IstTime.DateOf(p)) : null,
            title = Text(n.Title, 300),
            summary = Text(n.Summary, 400),
            sentiment = n.Sentiment.Length > 0 ? n.Sentiment : null,
            category = n.Category.Length > 0 ? n.Category : null,
            symbol = n.Symbol.Length > 0 ? n.Symbol : null,
            company = n.StockName.Length > 0 ? n.StockName : null,
        }).ToList();

        return new DataGatewayAnswer
        {
            Dataset = "news",
            AsOfIst = page.Count > 0 ? Ist(page[0].FirstSeenUtc) : null,
            Source = Source,
            Query = new { q = words, symbol = stock?.Name, sentiment, from = Date(from), to = Date(to), limit, order = "newest first" },
            Rows = items.Count,
            Truncated = truncated,
            Note = items.Count == 0
                ? "No headline matched. Widen the dates (from, to), drop a filter, or try other words."
                : "seenIst is when the desk first saw the headline; Dhan gives only the publish date (publishedOn).",
            Items = items,
        };
    }

    /// <summary>
    /// The headlines whose title and summary match <paramref name="words"/> as a web search would (quoted phrases,
    /// <c>or</c>, <c>-word</c>), with English stemming. On PostgreSQL the expression is the GIN index's own, so the
    /// index serves it (the PostgreSQL integration tests plan this query); EF's in-memory store (unit tests only) has
    /// no full-text search, and matches every word instead.
    /// </summary>
    public IQueryable<DhanNewsItem> Matching(IQueryable<DhanNewsItem> rows, string words)
    {
        if (db.Database.IsNpgsql())
        {
            return rows.Where(n => EF.Functions.ToTsVector(DhanNewsItemConfiguration.SearchConfiguration, n.Title + " " + n.Summary)
                .Matches(EF.Functions.WebSearchToTsQuery(DhanNewsItemConfiguration.SearchConfiguration, words)));
        }

        foreach (string word in words.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            rows = rows.Where(n => n.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || n.Summary.Contains(word, StringComparison.OrdinalIgnoreCase));
        }

        return rows;
    }
}
