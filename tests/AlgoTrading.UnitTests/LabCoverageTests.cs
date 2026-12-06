using AlgoTrading.Api.Services.Lab;
using AlgoTrading.Contracts.Lab;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Which days the Lab can run an index on, and that the answer, slow to read on the real table, is read once per
/// ten minutes.
/// </summary>
public class LabCoverageTests
{
    private readonly string _database = $"lab-coverage-{Guid.NewGuid():N}";

    private TradingDbContext Db() => new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(_database).Options);

    /// <summary>A UTC instant from an IST wall-clock time.</summary>
    private static DateTime Ist(int y, int m, int d, int hh, int mm) => new DateTime(y, m, d, hh, mm, 0, DateTimeKind.Utc).AddMinutes(-330);

    private void SeedIndexBar(string symbol, DateTime utc, string resolution = "1")
    {
        using var db = Db();
        db.Candles.Add(new Candle { Symbol = symbol, Resolution = resolution, TimeStampUtc = utc, Open = 1, High = 1, Low = 1, Close = 1, SourceKey = "test" });
        db.SaveChanges();
    }

    private void SeedOptionBar(string underlying, DateTime utc, string resolution = "1m")
    {
        using var db = Db();
        db.OptionHistoryBars.Add(new OptionHistoryBar
        {
            Underlying = underlying, ExpiryFlag = "WEEK", ExpiryCode = 1, StrikeOffset = 0, Strike = 26000, OptionType = "CE",
            Resolution = resolution, BarStartUtc = utc, Open = 1, High = 1, Low = 1, Close = 1, SourceKey = "test",
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Coverage_reads_index_and_option_minute_bars_by_their_ist_day_and_counts_the_shared_sessions()
    {
        // Index: 3 Mar to 6 Mar (the 09:15 bar of 3 Mar is 03:45 UTC: still 3 Mar in IST).
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 3, 9, 15));
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 4, 9, 15));
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 4, 15, 29));
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 5, 9, 15));
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 6, 15, 29));
        // Not the Lab's: another resolution, another index.
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 1, 1, 9, 15), resolution: "5");
        SeedIndexBar("NSE:NIFTYBANK-INDEX", Ist(2024, 1, 1, 9, 15));
        // Options: 4 Mar to 7 Mar.
        SeedOptionBar("NIFTY", Ist(2025, 3, 4, 9, 16));
        SeedOptionBar("NIFTY", Ist(2025, 3, 7, 15, 29));
        SeedOptionBar("NIFTY", Ist(2024, 6, 1, 9, 15), resolution: "5m");
        SeedOptionBar("BANKNIFTY", Ist(2023, 1, 1, 9, 15));

        await using var db = Db();
        var coverage = await new LabCoverage(db, new MemoryCache(new MemoryCacheOptions())).GetAsync(" nifty ", CancellationToken.None);

        Assert.Equal("NIFTY", coverage.Underlying);
        Assert.Equal(new DateOnly(2025, 3, 3), coverage.IndexFrom);
        Assert.Equal(new DateOnly(2025, 3, 6), coverage.IndexTo);
        Assert.Equal(new DateOnly(2025, 3, 4), coverage.OptionsFrom);
        Assert.Equal(new DateOnly(2025, 3, 7), coverage.OptionsTo);
        Assert.Equal(3, coverage.Sessions);                           // 4, 5 and 6 Mar: index days inside the options' span
    }

    [Fact]
    public async Task An_index_with_nothing_stored_says_so_rather_than_inventing_dates()
    {
        await using var db = Db();
        var coverage = await new LabCoverage(db, new MemoryCache(new MemoryCacheOptions())).GetAsync("SENSEX", CancellationToken.None);

        Assert.Equal("SENSEX", coverage.Underlying);
        Assert.Null(coverage.IndexFrom);
        Assert.Null(coverage.OptionsTo);
        Assert.Equal(0, coverage.Sessions);
    }

    [Fact]
    public async Task Coverage_is_read_once_and_kept_for_ten_minutes()
    {
        SeedIndexBar("NSE:NIFTYBANK-INDEX", Ist(2025, 3, 3, 9, 15));
        SeedOptionBar("BANKNIFTY", Ist(2025, 3, 3, 9, 15));
        var cache = new RecordingCache();

        LabCoverageResponse first;
        await using (var db = Db())
        {
            first = await new LabCoverage(db, cache).GetAsync("BANKNIFTY", CancellationToken.None);
        }

        // A day of history lands; the next ask within ten minutes is the kept answer.
        SeedIndexBar("NSE:NIFTYBANK-INDEX", Ist(2025, 3, 4, 9, 15));
        SeedOptionBar("BANKNIFTY", Ist(2025, 3, 4, 9, 15));

        await using (var db = Db())
        {
            var second = await new LabCoverage(db, cache).GetAsync("BANKNIFTY", CancellationToken.None);
            Assert.Same(first, second);
            Assert.Equal(new DateOnly(2025, 3, 3), second.IndexTo);
        }

        var entry = Assert.Single(cache.Entries);
        Assert.Equal("lab:coverage:BANKNIFTY", entry.Key);
        Assert.Equal(TimeSpan.FromMinutes(10), entry.AbsoluteExpirationRelativeToNow);

        // Once it has gone, the next ask reads the table again.
        cache.Remove("lab:coverage:BANKNIFTY");
        await using (var db = Db())
        {
            var third = await new LabCoverage(db, cache).GetAsync("BANKNIFTY", CancellationToken.None);
            Assert.Equal(new DateOnly(2025, 3, 4), third.IndexTo);
            Assert.Equal(2, third.Sessions);
        }
    }

    [Fact]
    public async Task Each_index_is_kept_apart()
    {
        SeedIndexBar("NSE:NIFTY50-INDEX", Ist(2025, 3, 3, 9, 15));
        SeedIndexBar("BSE:SENSEX-INDEX", Ist(2024, 3, 3, 9, 15));
        var cache = new MemoryCache(new MemoryCacheOptions());

        await using var db = Db();
        var coverage = new LabCoverage(db, cache);
        Assert.Equal(new DateOnly(2025, 3, 3), (await coverage.GetAsync("NIFTY", CancellationToken.None)).IndexFrom);
        Assert.Equal(new DateOnly(2024, 3, 3), (await coverage.GetAsync("SENSEX", CancellationToken.None)).IndexFrom);
    }

    [Theory]
    [InlineData("nifty", "NIFTY")]
    [InlineData(" BankNifty ", "BANKNIFTY")]
    [InlineData("SENSEX", "SENSEX")]
    [InlineData("FINNIFTY", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_the_three_lab_indices_are_known(string? given, string? expected)
        => Assert.Equal(expected, LabCoverage.Normalize(given));

    [Fact]
    public async Task An_index_the_lab_does_not_trade_is_refused()
    {
        await using var db = Db();
        await Assert.ThrowsAsync<ArgumentException>(() => new LabCoverage(db, new MemoryCache(new MemoryCacheOptions())).GetAsync("RELIANCE", CancellationToken.None));
    }

    /// <summary>A real memory cache that also keeps what each entry was stored with.</summary>
    private sealed class RecordingCache : IMemoryCache
    {
        private readonly MemoryCache _inner = new(new MemoryCacheOptions());

        public List<ICacheEntry> Entries { get; } = new();

        public ICacheEntry CreateEntry(object key)
        {
            var entry = new Recorded(_inner.CreateEntry(key));
            Entries.Add(entry);
            return entry;
        }

        public void Dispose() => _inner.Dispose();

        public void Remove(object key) => _inner.Remove(key);

        public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);

        private sealed class Recorded(ICacheEntry inner) : ICacheEntry
        {
            public object Key => inner.Key;
            public object? Value { get => inner.Value; set => inner.Value = value; }
            public DateTimeOffset? AbsoluteExpiration { get => inner.AbsoluteExpiration; set => inner.AbsoluteExpiration = value; }
            public TimeSpan? AbsoluteExpirationRelativeToNow { get => inner.AbsoluteExpirationRelativeToNow; set => inner.AbsoluteExpirationRelativeToNow = value; }
            public TimeSpan? SlidingExpiration { get => inner.SlidingExpiration; set => inner.SlidingExpiration = value; }
            public IList<IChangeToken> ExpirationTokens => inner.ExpirationTokens;
            public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => inner.PostEvictionCallbacks;
            public CacheItemPriority Priority { get => inner.Priority; set => inner.Priority = value; }
            public long? Size { get => inner.Size; set => inner.Size = value; }
            public void Dispose() => inner.Dispose();
        }
    }
}
