using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/movers</c>: Dhan's market movers from one quarter-hour snapshot (the latest, or the last one at or
/// before a time): price gainers and losers, OI gainers and losers, volume, highest OI and the strikes' put-call
/// ratios, in the F&amp;O segment or the cash market.
/// </summary>
/// <remarks>
/// A snapshot is eight rankings of up to 50 rows (<c>DhanMoverQueries.Default</c>). Finding it is one probe of the
/// (SnapshotUtc, Query, Rank) index; reading it, at most 400 rows of that index.
/// </remarks>
public sealed class GatewayMovers(TradingDbContext db)
{
    public const int DefaultLimitOne = 20, DefaultLimitEach = 5, MaxLimit = 50;

    public const string Source = "Dhan market movers (POST /v2/data/marketmovers), a snapshot every quarter hour from 09:30 IST to the derivatives close on trading days";

    /// <summary>The gateway's name for each ranking, the snapshot query it reads, its segment, and what it ranks.</summary>
    public static readonly IReadOnlyList<(string Category, string Query, string Segment, string Ranks)> Rankings =
    [
        ("price-gainers", "EQUITY PRICE_GAINERS", "cash", "F&O stocks in the cash market, by price rise (%)"),
        ("price-losers", "EQUITY PRICE_LOSERS", "cash", "F&O stocks in the cash market, by price fall (%)"),
        ("oi-gainers", "FUTSTK OI_GAINERS", "fno", "stock futures (nearest expiry), by open-interest rise"),
        ("oi-losers", "FUTSTK OI_LOSERS", "fno", "stock futures (nearest expiry), by open-interest fall"),
        ("volume", "FUTSTK TOP_VOLUME", "fno", "stock futures (nearest expiry), by volume"),
        ("option-oi-gainers", "OPTSTK OI_GAINERS", "fno", "stock options (nearest monthly expiry), by open-interest rise"),
        ("index-option-oi", "OPTIDX HIGHEST_OI", "fno", "index options (NIFTY's nearest expiry), by open interest"),
        ("index-option-volume", "OPTIDX TOP_VOLUME", "fno", "index options (NIFTY's nearest expiry), by volume"),
        ("pcr", "OPTIDX HIGHEST_OI|OPTIDX TOP_VOLUME", "fno", "the index-option strikes of the two rankings above, by the put-call ratio Dhan sends on each strike's row, highest first; the index's own PCR is option-chain's"),
    ];

    public static readonly string[] Categories = Rankings.Select(r => r.Category).ToArray();

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("category", "segment", "at", "limit");
        string? category = query.OneOf("category", Categories);
        string? segment = query.OneOf("segment", "fno", "cash");
        DateTime? at = query.Instant("at");
        if (at > query.NowUtc) throw DataGatewayRefusal.BadRequest("at is in the future.");
        int limit = query.Int("limit", 1, MaxLimit) ?? (category is null ? DefaultLimitEach : DefaultLimitOne);

        var wanted = Rankings
            .Where(r => (category is null || r.Category == category) && (segment is null || r.Segment == segment))
            .ToList();
        if (wanted.Count == 0)
        {
            var inSegment = Rankings.Where(r => r.Segment == segment).Select(r => r.Category);
            throw DataGatewayRefusal.BadRequest($"{category} is not a {segment} ranking. The {segment} rankings are: {string.Join(", ", inSegment)}.");
        }

        var snapshots = db.DhanMarketMovers.AsNoTracking();
        if (at is DateTime moment) snapshots = snapshots.Where(m => m.SnapshotUtc <= moment);
        var snapshotUtc = await snapshots.MaxAsync(m => (DateTime?)m.SnapshotUtc, cancellationToken)
            ?? throw DataGatewayRefusal.NotFound(at is null
                ? "No movers snapshot is recorded yet: they are taken every quarter hour of the session once DHAN_MOVERS_ENABLED is on."
                : $"No movers snapshot was recorded at or before {Ist(at)} IST.");

        string[] queries = wanted.SelectMany(r => r.Query.Split('|')).Distinct().ToArray();
        var rows = await db.DhanMarketMovers.AsNoTracking()
            .Where(m => m.SnapshotUtc == snapshotUtc && queries.Contains(m.Query))
            .OrderBy(m => m.Query).ThenBy(m => m.Rank)
            .ToListAsync(cancellationToken);

        bool truncated = false;
        var rankings = wanted.Select(r =>
        {
            var ranked = r.Category == "pcr"
                ? rows.Where(m => m.Query.StartsWith("OPTIDX", StringComparison.Ordinal) && m.PutCallRatio is > 0)
                    .GroupBy(m => m.TradingSymbol).Select(g => g.First())
                    .OrderByDescending(m => m.PutCallRatio).ThenBy(m => m.TradingSymbol, StringComparer.Ordinal)
                    .ToList()
                : rows.Where(m => m.Query == r.Query).OrderBy(m => m.Rank).ToList();
            truncated |= ranked.Count > limit;
            return new
            {
                category = r.Category,
                ranks = r.Ranks,
                segment = r.Segment,
                rows = ranked.Take(limit).Select((m, i) => Row(m, r.Category == "pcr" ? i + 1 : m.Rank)).ToList(),
            };
        }).ToList();

        int count = rankings.Sum(r => r.rows.Count);
        return new DataGatewayAnswer
        {
            Dataset = "movers",
            AsOfIst = Ist(snapshotUtc),
            Source = Source,
            Query = new { category = category ?? "all", segment = segment ?? "all", at = at is null ? "latest" : Ist(at), limit, limitIs = category is null ? "rows per ranking" : "rows" },
            Rows = count,
            Truncated = truncated,
            Note = count == 0 ? "The snapshot holds no rows for these rankings: Dhan may have refused that query." : null,
            Items = rankings,
        };
    }

    private static object Row(DhanMarketMover m, int rank)
    {
        bool option = m.Instrument.StartsWith("OPT", StringComparison.Ordinal);
        bool derivative = option || m.Instrument.StartsWith("FUT", StringComparison.Ordinal);
        return new
        {
            rank,
            symbol = m.TradingSymbol,
            name = m.DisplayName.Length > 0 ? m.DisplayName : null,
            expiry = derivative && m.Expiry is DateOnly e ? Date(e) : null,
            strike = option ? Money(m.StrikePrice) : null,
            lastPrice = Money(m.Ltp),
            changePercent = Percent(m.ChangePercent),
            volume = m.Volume,
            openInterest = derivative ? m.OpenInterest : null,
            oiChange = derivative ? m.OpenInterestChange : null,
            oiChangePercent = derivative ? Percent(m.OpenInterestChangePercent) : null,
            putCallRatio = option && m.PutCallRatio is > 0 ? Ratio(m.PutCallRatio) : null,
            underlyingPrice = derivative ? Money(m.UnderlyingLtp) : null,
        };
    }
}
