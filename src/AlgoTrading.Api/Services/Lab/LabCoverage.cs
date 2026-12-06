// src/AlgoTrading.Api/Services/Lab/LabCoverage.cs
using System.Globalization;
using AlgoTrading.Contracts.Lab;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.OptionHistory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>
/// Which days the Lab can backtest an index on: its 1-minute bars in <c>candles</c>, its option minute bars in
/// <c>option_history_bars</c>, and how many sessions both cover.
/// </summary>
/// <remarks>
/// The first and last option bar of an index take several seconds over the table's tens of millions of rows,
/// so an answer is kept for ten minutes. New history arrives by nightly import, never by the minute, so a
/// ten-minute-old answer is a true one. The day of a bar is its IST calendar day, read the way
/// <see cref="BacktestDataService"/> reads coverage.
/// </remarks>
public sealed class LabCoverage
{
    /// <summary>The indices the Lab trades, each with its spot symbol in <c>candles</c>.</summary>
    public static readonly IReadOnlyDictionary<string, string> Indices = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["NIFTY"] = "NSE:NIFTY50-INDEX",
        ["BANKNIFTY"] = "NSE:NIFTYBANK-INDEX",
        ["SENSEX"] = "BSE:SENSEX-INDEX",
    };

    /// <summary>How long an answer is reused.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    /// <summary>The index candles' resolution: 1 minute, in the canonical spelling candles holds.</summary>
    public const string IndexResolution = "1";

    private readonly TradingDbContext _db;
    private readonly IMemoryCache _cache;

    public LabCoverage(TradingDbContext db, IMemoryCache cache)
    {
        _db = db;
        _cache = cache;
    }

    /// <summary>"NIFTY" for any spelling of a Lab index; null for anything else.</summary>
    public static string? Normalize(string? underlying)
    {
        var key = (underlying ?? string.Empty).Trim().ToUpperInvariant();
        return Indices.ContainsKey(key) ? key : null;
    }

    internal static string CacheKey(string underlying) => $"lab:coverage:{underlying}";

    /// <summary>The coverage of one Lab index (<see cref="Normalize"/>d), from the cache when it is fresh.</summary>
    public async Task<LabCoverageResponse> GetAsync(string underlying, CancellationToken cancellationToken)
    {
        var key = Normalize(underlying) ?? throw new ArgumentException($"'{underlying}' is not an index the Lab trades.", nameof(underlying));

        if (_cache.TryGetValue(CacheKey(key), out LabCoverageResponse? cached) && cached is not null)
            return cached;

        var fresh = await ReadAsync(key, cancellationToken);
        _cache.Set(CacheKey(key), fresh, CacheFor);
        return fresh;
    }

    private async Task<LabCoverageResponse> ReadAsync(string underlying, CancellationToken cancellationToken)
    {
        var spot = Indices[underlying];

        var index = _db.Candles.AsNoTracking()
            .Where(c => c.Symbol == spot && c.Resolution == IndexResolution)
            .Select(c => (DateTime?)c.TimeStampUtc);
        var indexFirst = await index.MinAsync(cancellationToken);
        var indexLast = await index.MaxAsync(cancellationToken);

        var options = _db.OptionHistoryBars.AsNoTracking()
            .Where(b => b.Underlying == underlying && b.Resolution == IndexOptionHistory.MinuteResolution)
            .Select(b => (DateTime?)b.BarStartUtc);
        var optionsFirst = await options.MinAsync(cancellationToken);
        var optionsLast = await options.MaxAsync(cancellationToken);

        var response = new LabCoverageResponse
        {
            Underlying = underlying,
            IndexFrom = DayOf(indexFirst),
            IndexTo = DayOf(indexLast),
            OptionsFrom = DayOf(optionsFirst),
            OptionsTo = DayOf(optionsLast),
            ReadUtc = DateTime.UtcNow,
        };

        var (from, to) = Runnable(response);
        if (from is { } f && to is { } t && f <= t)
            response.Sessions = await CountSessionsAsync(spot, IstTime.StartOfDayUtc(f), IstTime.EndOfDayUtc(t), cancellationToken);

        return response;
    }

    /// <summary>
    /// The days a run may cover: where both the index and the options have bars, or whichever of the two is
    /// known when only one is; null at an end nothing is known about.
    /// </summary>
    public static (DateOnly? From, DateOnly? To) Runnable(LabCoverageResponse coverage)
    {
        static DateOnly? Later(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : (a > b ? a : b);
        static DateOnly? Earlier(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : (a < b ? a : b);

        return (Later(coverage.IndexFrom, coverage.OptionsFrom), Earlier(coverage.IndexTo, coverage.OptionsTo));
    }

    private static DateOnly? DayOf(DateTime? utc)
        => utc is { } value ? IstTime.DateOf(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;

    // The IST calendar day of a UTC timestamp, as BacktestDataService counts sessions.
    private const string IstDaySql = "((\"TimeStampUtc\" AT TIME ZONE 'UTC') + INTERVAL '330 minutes')::date";

    private async Task<int> CountSessionsAsync(string spot, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            var sql = string.Format(CultureInfo.InvariantCulture,
                """
                SELECT COUNT(DISTINCT {0})::int AS "Value"
                FROM candles
                WHERE "Symbol" = {{0}} AND "Resolution" = {{1}} AND "TimeStampUtc" >= {{2}} AND "TimeStampUtc" <= {{3}}
                """, IstDaySql);
            return await _db.Database.SqlQueryRaw<int>(sql, spot, IndexResolution, fromUtc, toUtc).SingleAsync(cancellationToken);
        }

        // The in-memory provider the unit tests use: the same count, without SQL.
        var stamps = await _db.Candles.AsNoTracking()
            .Where(c => c.Symbol == spot && c.Resolution == IndexResolution && c.TimeStampUtc >= fromUtc && c.TimeStampUtc <= toUtc)
            .Select(c => c.TimeStampUtc)
            .ToListAsync(cancellationToken);
        return stamps.Select(s => IstTime.DateOf(DateTime.SpecifyKind(s, DateTimeKind.Utc))).Distinct().Count();
    }
}
