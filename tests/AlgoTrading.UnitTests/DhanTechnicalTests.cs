using System.Globalization;
using System.Net;
using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure;
using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AlgoTrading.UnitTests.DhanTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Dhan's Technical Data (₹999 plan): reading Dhan's answer, the symbol and interval a
/// caller names, the cache and its daily ceiling, and the daily cross-check of the desk's
/// own indicators against Dhan's, from its tolerances to the one alert.
/// </summary>
/// <remarks>
/// <see cref="RelianceDaily"/> is Dhan's answer as it came, read live on 3 Dec 2026; the
/// page's own sample is only a placeholder (<see cref="PageSample"/>).
/// </remarks>
public class DhanTechnicalTests
{
    private static readonly DateOnly Friday = new(2026, 12, 4);

    private const string RelianceDaily = """
        {"securityId":"2885","timeframe":"D","data":{
          "SMA":[{"period":5,"value":1381.04,"action":"Bearish"},{"period":10,"value":1373.93,"action":"Bearish"},{"period":20,"value":1349.98,"action":"Bullish"},
                 {"period":50,"value":1260.038,"action":"Bullish"},{"period":100,"value":1278.754,"action":"Bullish"},{"period":200,"value":1320.8215,"action":"Bullish"}],
          "EMA":[{"period":5,"value":1376.1664,"action":"Bearish"},{"period":10,"value":1367.979,"action":"Bullish"},{"period":20,"value":1341.2128,"action":"Bullish"},
                 {"period":50,"value":1298.2362,"action":"Bullish"},{"period":100,"value":1295.2529,"action":"Bullish"},{"period":200,"value":1336.6458,"action":"Bullish"}],
          "RSI":{"value":62.453743,"action":"Neutral"},"MACD_HIST":{"value":-0.8294268,"action":"Bearish"},"STOCH":{"value":64.97638,"action":"Neutral"},
          "STOCHRSI":{"value":17.121881,"action":"Oversold"},"ATR":{"value":28.691662,"action":"Less Volatile"},"ADX":{"value":38.33809,"action":"Strong Trend"},
          "UO":{"value":52.522785,"action":"Bearish"},"ROC":{"value":2.1945212,"action":"Uptrend And Accelerating"},"WILLR":{"value":-41.95624,"action":"Neutral"},
          "PIVOT":{"Classic":{"PP":1374.9333,"R2":1395.2334,"S3":1341.5665,"R3":1402.4667,"S1":1361.8666,"R1":1382.1666,"S2":1354.6333},
                   "Fibonacci":{"PP":1374.9333,"R2":1387.4788,"S3":1354.6333,"R3":1395.2334,"S1":1367.1787,"R1":1382.688,"S2":1362.388},
                   "Camarilla":{"PP":1374.9333,"R2":1372.8217,"S3":1363.5175,"R3":1374.6825,"S1":1367.2391,"R1":1370.9608,"S2":1365.3783}}}}
        """;

    // The sample on Dhan's API page: "the fields inside each entry are not documented yet".
    private const string PageSample = """{"securityId":"14366","timeframe":"D","data":{"SMA_20":{"value":12.84},"RSI_14":{"value":58.6}}}""";

    // ---------- reading Dhan ----------

    [Fact]
    public void Dhans_answer_is_read_under_the_identifiers_it_is_asked_by()
    {
        var fetched = Ist(Friday, 16, 30);
        var answer = DhanTechnicalParse.Answer(JsonDocument.Parse(RelianceDaily).RootElement, fetched);

        Assert.Equal(21, answer.Values.Count);   // 6 SMAs, 6 EMAs and 9 oscillators
        Assert.Equal(new DhanTechnicalValue("SMA_20", 1349.98, "Bullish"), answer.Values.Single(v => v.Id == "SMA_20"));
        Assert.Equal(1336.6458, answer.ValueOf("EMA_200"));
        Assert.Equal(new DhanTechnicalValue("RSI_14", 62.453743, "Neutral"), answer.Values.Single(v => v.Id == "RSI_14"));
        Assert.Equal(("STOCHRSI_14", "Oversold"), answer.Values.Where(v => v.Id == "STOCHRSI_14").Select(v => (v.Id, v.Reading)).Single());
        Assert.Equal(-0.8294268, answer.ValueOf("MACD_HIST"));
        Assert.Equal(28.691662, answer.ValueOf("ATR_14"));
        Assert.Equal(38.33809, answer.ValueOf("ADX_14"));
        Assert.All(DhanTechnicalCatalog.All.Where(id => !id.StartsWith("PIVOT_", StringComparison.Ordinal)), id => Assert.NotNull(answer.ValueOf(id)));

        Assert.Equal(["PIVOT_CLASSIC", "PIVOT_FIBONACCI", "PIVOT_CAMARILLA"], answer.Pivots.Select(p => p.Id));
        var classic = answer.Pivots[0].Levels;
        Assert.Equal((1374.9333, 1382.1666, 1341.5665), (classic["PP"], classic["R1"], classic["S3"]));
        Assert.Equal(fetched, answer.FetchedUtc);
    }

    [Fact]
    public void The_placeholder_on_Dhans_page_reads_the_same_way_and_an_empty_answer_reads_as_nothing()
    {
        var sample = DhanTechnicalParse.Answer(JsonDocument.Parse(PageSample).RootElement, DateTime.UtcNow);
        Assert.Equal((12.84, 58.6), (sample.ValueOf("SMA_20")!.Value, sample.ValueOf("RSI_14")!.Value));

        foreach (var empty in new[] { "null", "{}", """{"data":null}""", """{"data":{"RSI":{"value":null}}}""" })
        {
            var answer = DhanTechnicalParse.Answer(JsonDocument.Parse(empty).RootElement, DateTime.UtcNow);
            Assert.Empty(answer.Values);
            Assert.Empty(answer.Pivots);
        }
    }

    [Fact]
    public void The_request_names_the_instrument_and_every_documented_indicator()
    {
        var stock = JsonSerializer.Serialize(DhanTechnicalParse.Request(new DhanInstrument("NSE_EQ", 2885, "EQUITY"), "5", ["RSI_14", "EMA_20"]));
        Assert.Equal("""{"securityId":"2885","exchangeSegment":"NSE_EQ","instrument":"EQUITY","timeframe":"5","indicators":["RSI_14","EMA_20"]}""", stock);

        var index = JsonSerializer.Serialize(DhanTechnicalParse.Request(DhanInstruments.Indices["NSE:NIFTY50-INDEX"], "D", ["SMA_20"]));
        Assert.Equal("""{"securityId":"13","exchangeSegment":"IDX_I","instrument":"INDEX","timeframe":"D","indicators":["SMA_20"]}""", index);

        Assert.Equal(24, DhanTechnicalCatalog.All.Distinct().Count());
        Assert.Equal(("Exponential moving average", "50 candles", "price"),
            (DhanTechnicalCatalog.Info("EMA_50").Name, DhanTechnicalCatalog.Info("EMA_50").Parameters, DhanTechnicalCatalog.Info("EMA_50").Scale));
        Assert.Equal("0 to 100", DhanTechnicalCatalog.Info("RSI_14").Scale);
    }

    [Theory]
    [InlineData(null, "D")]
    [InlineData("D", "D")]
    [InlineData("1D", "D")]
    [InlineData("daily", "D")]
    [InlineData("1", "1")]
    [InlineData("5m", "5")]
    [InlineData("15min", "15")]
    public void An_interval_is_one_of_Dhans_four(string? text, string timeframe)
    {
        Assert.Equal(timeframe, DhanTechnicalTimeframe.Parse(text));
    }

    [Theory]
    [InlineData("25")]
    [InlineData("60")]
    [InlineData("1W")]
    public void Any_other_interval_is_refused(string text)
    {
        Assert.Throws<ArgumentException>(() => DhanTechnicalTimeframe.Parse(text));
    }

    [Theory]
    [InlineData("RELIANCE", "NSE:RELIANCE-EQ")]
    [InlineData(" m&m ", "NSE:M&M-EQ")]
    [InlineData("nifty", "NSE:NIFTY50-INDEX")]
    [InlineData("Nifty 50", "NSE:NIFTY50-INDEX")]
    [InlineData("BANKNIFTY", "NSE:NIFTYBANK-INDEX")]
    [InlineData("sensex", "BSE:SENSEX-INDEX")]
    [InlineData("nse:infy-eq", "NSE:INFY-EQ")]
    public void A_symbol_can_be_named_the_way_a_person_says_it(string text, string symbol)
    {
        Assert.Equal(symbol, DhanTechnicalSymbols.Canonical(text));
    }

    [Fact]
    public async Task A_share_is_found_through_the_instrument_import_and_anything_else_is_refused()
    {
        var reader = Reader(new Transport(_ => (HttpStatusCode.OK, "{}")), new Mapper(new()
        {
            ["NSE:RELIANCE-EQ"] = "NSE_EQ:2885:EQUITY",
            ["NSE:IDEA-EQ"] = "NSE_FNO:99999:FUTSTK",   // a wrong row is not trusted
        }));

        var reliance = await reader.ResolveAsync("reliance");
        Assert.Equal(("NSE:RELIANCE-EQ", "RELIANCE", new DhanInstrument("NSE_EQ", 2885, "EQUITY")), (reliance.Symbol, reliance.Name, reliance.Instrument));

        var nifty = await reader.ResolveAsync("NIFTY");
        Assert.Equal(("NSE:NIFTY50-INDEX", "NIFTY 50", 13L), (nifty.Symbol, nifty.Name, nifty.Instrument.SecurityId));

        Assert.True((await Assert.ThrowsAsync<DhanTechnicalSymbolException>(() => reader.ResolveAsync("TINYCO"))).NotFound);
        Assert.True((await Assert.ThrowsAsync<DhanTechnicalSymbolException>(() => reader.ResolveAsync("IDEA"))).NotFound);
        Assert.False((await Assert.ThrowsAsync<DhanTechnicalSymbolException>(() => reader.ResolveAsync("NSE:NIFTY26DEC26000CE"))).NotFound);
        Assert.False((await Assert.ThrowsAsync<DhanTechnicalSymbolException>(() => reader.ResolveAsync(" "))).NotFound);
    }

    // ---------- the cache ----------

    [Fact]
    public async Task An_answer_is_kept_about_a_candles_share_of_time()
    {
        var clock = new Clock(Ist(Friday, 11, 0));
        var cache = new DhanTechnicalCache(clock);
        int calls = 0;
        Task<DhanTechnicalAnswer> Fetch(CancellationToken _) => Task.FromResult(new DhanTechnicalAnswer([new("RSI_14", ++calls, "")], [], clock.UtcNow));

        Assert.False((await cache.GetAsync("13:5", "5", 100, Fetch, default)).Cached);
        clock.UtcNow += TimeSpan.FromSeconds(59);
        var (kept, cached) = await cache.GetAsync("13:5", "5", 100, Fetch, default);
        Assert.True(cached);
        Assert.Equal(1, kept.ValueOf("RSI_14"));

        clock.UtcNow += TimeSpan.FromSeconds(1);   // a 5-minute answer lasts one minute
        Assert.Equal(2, (await cache.GetAsync("13:5", "5", 100, Fetch, default)).Answer.ValueOf("RSI_14"));

        Assert.False((await cache.GetAsync("13:D", "D", 100, Fetch, default)).Cached);   // another key
        clock.UtcNow += TimeSpan.FromMinutes(9);
        Assert.True((await cache.GetAsync("13:D", "D", 100, Fetch, default)).Cached);    // daily: ten minutes

        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)],
            new[] { "1", "5", "15", "D" }.Select(DhanTechnicalCache.TimeToLive));
        Assert.Equal(3, cache.CallsToday);
    }

    [Fact]
    public async Task A_failed_call_is_not_kept()
    {
        var clock = new Clock(Ist(Friday, 11, 0));
        var cache = new DhanTechnicalCache(clock);
        bool fail = true;
        Task<DhanTechnicalAnswer> Fetch(CancellationToken _) => fail
            ? throw new DhanApiException(400, "DH-905", "Missing required fields")
            : Task.FromResult(new DhanTechnicalAnswer([], [], clock.UtcNow));

        await Assert.ThrowsAsync<DhanApiException>(() => cache.GetAsync("k", "D", 100, Fetch, default));
        fail = false;
        Assert.False((await cache.GetAsync("k", "D", 100, Fetch, default)).Cached);
    }

    [Fact]
    public async Task The_daily_ceiling_refuses_the_call_past_it_until_midnight_IST()
    {
        var clock = new Clock(Ist(Friday, 23, 50));
        var cache = new DhanTechnicalCache(clock);
        Task<DhanTechnicalAnswer> Fetch(CancellationToken _) => Task.FromResult(new DhanTechnicalAnswer([], [], clock.UtcNow));

        await cache.GetAsync("a", "1", 2, Fetch, default);
        await cache.GetAsync("b", "1", 2, Fetch, default);
        Assert.True((await cache.GetAsync("a", "1", 2, Fetch, default)).Cached);   // a kept answer costs nothing
        await Assert.ThrowsAsync<DhanTechnicalBudgetException>(() => cache.GetAsync("c", "1", 2, Fetch, default));

        clock.UtcNow = Ist(Friday.AddDays(1), 0, 0);
        Assert.False((await cache.GetAsync("c", "1", 2, Fetch, default)).Cached);
        Assert.Equal(1, cache.CallsToday);
    }

    [Fact]
    public async Task The_reader_asks_Dhan_for_every_indicator_once_and_then_answers_from_the_cache()
    {
        var transport = new Transport(_ => (HttpStatusCode.OK, RelianceDaily));
        var reader = Reader(transport, new Mapper(new() { ["NSE:RELIANCE-EQ"] = "NSE_EQ:2885:EQUITY" }));
        var reliance = await reader.ResolveAsync("RELIANCE");

        var first = await reader.GetAsync(reliance, "D");
        var second = await reader.GetAsync(reliance, "D");

        Assert.Equal((false, true), (first.Cached, second.Cached));
        var (path, body) = Assert.Single(transport.Requests);
        Assert.Equal("/v2/data/technical", path);
        using var request = JsonDocument.Parse(body);
        Assert.Equal(("2885", "NSE_EQ", "EQUITY", "D", 24),
            (request.RootElement.GetProperty("securityId").GetString(), request.RootElement.GetProperty("exchangeSegment").GetString(),
             request.RootElement.GetProperty("instrument").GetString(), request.RootElement.GetProperty("timeframe").GetString(),
             request.RootElement.GetProperty("indicators").GetArrayLength()));
        Assert.Equal(62.453743, second.Answer.ValueOf("RSI_14"));
    }

    // ---------- the tolerances ----------

    [Fact]
    public void The_tolerances_scale_with_the_price_except_RSIs()
    {
        Assert.Equal(12.8, DhanTechnicalTolerance.For("SMA_20", "D", 25600), 9);
        Assert.Equal(12.8, DhanTechnicalTolerance.For("EMA_50", "5", 25600), 9);
        Assert.Equal(5.12, DhanTechnicalTolerance.For("MACD_HIST", "5", 25600), 9);
        Assert.Equal(1.0, DhanTechnicalTolerance.For("RSI_14", "D", 25600));
        Assert.Equal(3.0, DhanTechnicalTolerance.For("RSI_14", "5", 25600));
    }

    [Theory]
    // NIFTY 50, 5-minute, 2 Dec 2026 15:25: the desk's live bars against Dhan's values.
    [InlineData("SMA_20", "5", 25670.0, 25609.0575, 25608.455)]
    [InlineData("EMA_20", "5", 25670.0, 25611.8532, 25611.207)]
    [InlineData("EMA_50", "5", 25670.0, 25625.0861, 25624.053)]
    [InlineData("RSI_14", "5", 25670.0, 67.4179, 68.40095)]
    [InlineData("MACD_HIST", "5", 25670.0, 2.9652, 3.2086992)]
    // RELIANCE, daily, to 1 Dec 2026: Dhan's own candles, the desk's formulas.
    [InlineData("EMA_50", "D", 1369.1, 1298.2255, 1298.2362)]
    [InlineData("RSI_14", "D", 1369.1, 62.453744, 62.453743)]
    [InlineData("MACD_HIST", "D", 1369.1, -0.82942686, -0.8294268)]
    public void What_was_seen_live_on_3_Dec_2026_is_inside_the_tolerances(string indicator, string timeframe, double price, double ours, double dhan)
    {
        var row = new DhanIndicatorComparison(indicator, ours, dhan, DhanTechnicalTolerance.For(indicator, timeframe, price));
        Assert.True(row.Within, $"{indicator} {timeframe}: {row.Difference} against {row.Tolerance}");
        // And with room: the worst of them used under half its tolerance.
        Assert.True(Math.Abs(row.Difference!.Value) < row.Tolerance!.Value / 2);
    }

    // ---------- the comparison ----------

    [Fact]
    public void Values_that_agree_on_the_last_candle_are_ok()
    {
        var candles = Candles(300, Ist(Friday, 9, 15), TimeSpan.FromMinutes(5));
        var result = DhanTechnicalComparison.Compare(candles, DhanAt(candles, candles.Count - 1), "5");

        Assert.Equal((DhanTechnicalComparison.Ok, 0, candles[^1].StartUtc), (result.Status, result.Lag!.Value, result.CandleUtc!.Value));
        Assert.All(result.Indicators, r => Assert.Equal(0, r.Difference!.Value, 9));
        Assert.Equal(DhanTechnicalTolerance.Indicators, result.Indicators.Select(r => r.Indicator));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Dhan_a_candle_or_two_behind_is_matched_to_that_candle(int behind)
    {
        var candles = Candles(300, new DateTime(2025, 1, 1, 18, 30, 0, DateTimeKind.Utc), TimeSpan.FromDays(1));
        var result = DhanTechnicalComparison.Compare(candles, DhanAt(candles, candles.Count - 1 - behind), "D");

        Assert.Equal((DhanTechnicalComparison.Ok, behind), (result.Status, result.Lag!.Value));
        Assert.Equal(candles[^(1 + behind)].StartUtc, result.CandleUtc);
        Assert.Contains("behind", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void An_RSI_outside_its_tolerance_is_a_mismatch_on_daily_candles_and_not_on_intraday_ones()
    {
        var candles = Candles(300, Ist(Friday, 9, 15), TimeSpan.FromMinutes(5));
        var dhan = DhanAt(candles, candles.Count - 1);
        dhan["RSI_14"] += 1.5;

        var daily = DhanTechnicalComparison.Compare(candles, dhan, "D");
        Assert.Equal((DhanTechnicalComparison.Mismatch, 0), (daily.Status, daily.Lag!.Value));
        Assert.Equal(["RSI_14"], daily.Indicators.Where(r => r.Within == false).Select(r => r.Indicator));

        Assert.Equal(DhanTechnicalComparison.Ok, DhanTechnicalComparison.Compare(candles, dhan, "5").Status);
    }

    [Fact]
    public void When_the_SMA_disagrees_on_every_candle_tried_the_candles_differ()
    {
        var candles = Candles(300, Ist(Friday, 9, 15), TimeSpan.FromMinutes(5));
        var dhan = DhanAt(candles, candles.Count - 1);
        foreach (var id in new[] { "SMA_20", "EMA_20", "EMA_50" }) dhan[id] *= 1.01;   // Dhan's prices 1% up: a split, a wrong instrument

        var result = DhanTechnicalComparison.Compare(candles, dhan, "5");
        Assert.Equal(DhanTechnicalComparison.Candles, result.Status);
        Assert.Contains("candles are not the same", result.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Too_few_candles_or_nothing_from_Dhan_is_skipped_not_judged()
    {
        var few = Candles(DhanTechnicalTolerance.MinCandles - 1, Ist(Friday, 9, 15), TimeSpan.FromMinutes(5));
        var skipped = DhanTechnicalComparison.Compare(few, DhanAt(few, few.Count - 1), "5");
        Assert.Equal(DhanTechnicalComparison.Skipped, skipped.Status);
        Assert.All(skipped.Indicators, r => Assert.Null(r.Within));
        Assert.All(skipped.Indicators, r => Assert.NotNull(r.Dhan));   // Dhan's values are kept for the record

        var enough = Candles(300, Ist(Friday, 9, 15), TimeSpan.FromMinutes(5));
        Assert.Equal(DhanTechnicalComparison.Skipped, DhanTechnicalComparison.Compare(enough, new Dictionary<string, double> { ["ADX_14"] = 20 }, "5").Status);
    }

    // ---------- the desk's candles ----------

    [Fact]
    public async Task The_days_5_minute_candles_come_from_the_live_bars_until_the_archive_has_them()
    {
        await using var db = Db();
        StoreSessions(db, "NSE:NIFTY50-INDEX", Friday.AddDays(-25), Friday.AddDays(-1), "live");
        AddLiveDay(db, "NSE:NIFTY50-INDEX", Friday);
        await db.SaveChangesAsync();
        var history = new History();

        var loaded = await new DhanTechnicalCandles(db, history, Sessions(), NullLogger<DhanTechnicalCandles>.Instance)
            .LoadAsync("NSE:NIFTY50-INDEX", "5", Friday, Ist(Friday, 16, 30));

        Assert.Null(loaded.Problem);
        Assert.Empty(history.Syncs);
        Assert.Equal("live+live-bars", loaded.Source);
        Assert.Equal(Ist(Friday, 15, 25), loaded.Candles[^1].StartUtc);
        Assert.Equal(75, loaded.Candles.Count(c => IstTime.DateOf(c.StartUtc) == Friday));
        Assert.True(loaded.Candles.Zip(loaded.Candles.Skip(1)).All(p => p.First.StartUtc < p.Second.StartUtc));
    }

    [Fact]
    public async Task A_trading_day_missing_from_the_store_is_filled_by_the_history_sync_first()
    {
        await using var db = Db();
        StoreSessions(db, "NSE:RELIANCE-EQ", Friday.AddDays(-25), Friday, "live", skip: Friday.AddDays(-3));   // Tuesday missing
        await db.SaveChangesAsync();
        var history = new History(request =>
        {
            StoreSessions(db, request.Symbol, Friday.AddDays(-3), Friday.AddDays(-3), "dhan");
            db.SaveChanges();
        });

        var loaded = await new DhanTechnicalCandles(db, history, Sessions(), NullLogger<DhanTechnicalCandles>.Instance)
            .LoadAsync("NSE:RELIANCE-EQ", "5", Friday, Ist(Friday, 16, 30));

        var sync = Assert.Single(history.Syncs);
        Assert.Equal(("NSE:RELIANCE-EQ", "5", Friday.AddDays(-DhanTechnicalCandles.IntradayLookbackDays), Friday), (sync.Symbol, sync.Resolution, sync.FromDate, sync.ToDate));
        Assert.Null(loaded.Problem);
        Assert.Equal("dhan+live", loaded.Source);
        Assert.Equal(75, loaded.Candles.Count(c => IstTime.DateOf(c.StartUtc) == Friday.AddDays(-3)));
    }

    [Fact]
    public async Task A_day_without_its_last_candle_anywhere_is_skipped_with_why()
    {
        await using var db = Db();
        StoreSessions(db, "NSE:SBIN-EQ", Friday.AddDays(-25), Friday.AddDays(-1), "live");
        await db.SaveChangesAsync();
        var history = new History();

        var loaded = await new DhanTechnicalCandles(db, history, Sessions(), NullLogger<DhanTechnicalCandles>.Instance)
            .LoadAsync("NSE:SBIN-EQ", "5", Friday, Ist(Friday, 16, 30));

        Assert.Single(history.Syncs);   // asked, and the vendor did not have the day either
        Assert.Contains("15:25 IST on 4 Dec", loaded.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Daily_candles_are_synced_when_the_store_lacks_the_day_and_read_back_from_it()
    {
        await using var db = Db();
        StoreDays(db, "NSE:NIFTY50-INDEX", 280, Friday.AddDays(-1));
        await db.SaveChangesAsync();
        var history = new History(_ => { StoreDays(db, "NSE:NIFTY50-INDEX", 1, Friday, source: "dhan"); db.SaveChanges(); });

        var loaded = await new DhanTechnicalCandles(db, history, Sessions(), NullLogger<DhanTechnicalCandles>.Instance)
            .LoadAsync("NSE:NIFTY50-INDEX", "D", Friday, Ist(Friday, 16, 30));

        var sync = Assert.Single(history.Syncs);
        Assert.Equal(("D", Friday.AddDays(-DhanTechnicalCandles.DailyLookbackDays), Friday), (sync.Resolution, sync.FromDate, sync.ToDate));
        Assert.Equal(IstTime.StartOfDayUtc(Friday), loaded.Candles[^1].StartUtc);
        Assert.Equal("dhan+fyers", loaded.Source);
    }

    [Fact]
    public void A_sessions_last_5_minute_candle_starts_at_15_25()
    {
        var window = new SessionWindow(Ist(Friday, 9, 15), Ist(Friday, 15, 30));
        Assert.Equal(Ist(Friday, 15, 25), DhanTechnicalCandles.LastCandleStart(window, 5));
        Assert.Equal(Ist(Friday, 15, 15), DhanTechnicalCandles.LastCandleStart(window, 15));
        Assert.Equal(Ist(Friday, 15, 29), DhanTechnicalCandles.LastCandleStart(window, 1));
    }

    // ---------- the day's run ----------

    [Fact]
    public async Task A_day_is_checked_stored_once_per_comparison_and_alerted_once()
    {
        await using var db = Db();
        foreach (var symbol in new[] { "NSE:NIFTY50-INDEX", "NSE:RELIANCE-EQ" })
        {
            StoreDays(db, symbol, 280, Friday);
            StoreSessions(db, symbol, Friday.AddDays(-25), Friday, "live");
        }

        await db.SaveChangesAsync();
        var closes = Closes(db);

        // Dhan agrees on everything but RELIANCE's 5-minute RSI, 10 points away.
        var transport = new Transport(body =>
        {
            using var request = JsonDocument.Parse(body);
            string id = request.RootElement.GetProperty("securityId").GetString()!;
            string tf = request.RootElement.GetProperty("timeframe").GetString()!;
            var candles = closes[(id == "13" ? "NSE:NIFTY50-INDEX" : "NSE:RELIANCE-EQ", tf == "D" ? "D" : "5")];
            var values = DhanAt(candles, candles.Count - 1);
            if (id == "2885" && tf == "5") values["RSI_14"] += 10;
            return (HttpStatusCode.OK, AnswerJson(id, tf, values));
        });

        var settings = new DhanSettings();
        settings.Technical.CrossCheckSymbols = "NSE:NIFTY50-INDEX, NSE:RELIANCE-EQ, NSE:NOSUCH-EQ";
        var check = new DhanTechnicalCrossCheck(
            Reader(transport, new Mapper(new() { ["NSE:RELIANCE-EQ"] = "NSE_EQ:2885:EQUITY" }), settings),
            new DhanTechnicalCandles(db, new History(), Sessions(), NullLogger<DhanTechnicalCandles>.Instance),
            db, new SettingsMonitor(settings));

        Assert.False(await check.DoneAsync(Friday));
        var report = await check.RunAsync(Friday, Ist(Friday, 16, 30));

        Assert.Equal(4, transport.Requests.Count);   // two symbols, two candle lengths; the unknown one is never asked
        Assert.Equal(3 * 2 * 5, await db.DhanTechnicalChecks.CountAsync(c => c.CheckDay == Friday));
        Assert.Equal((3, 1, 2), (report.Count(DhanTechnicalComparison.Ok), report.Count(DhanTechnicalComparison.Mismatch), report.Count(DhanTechnicalComparison.Skipped)));

        var rsi = await db.DhanTechnicalChecks.SingleAsync(c => c.Symbol == "NSE:RELIANCE-EQ" && c.Timeframe == "5" && c.Indicator == "RSI_14");
        Assert.Equal((false, "mismatch", 0, Ist(Friday, 15, 25), "live"), (rsi.Within!.Value, rsi.Status, rsi.Lag!.Value, rsi.CandleUtc!.Value, rsi.CandleSource));
        Assert.Equal(-10, rsi.Difference!.Value, 6);

        string alert = report.AlertText!;
        Assert.StartsWith("<b>Indicator cross-check</b> · Fri 4 Dec (Dhan)\n1 of 6 outside tolerance:\n• RELIANCE, 5-minute: RSI 14 ours ", alert);
        Assert.Contains("(tolerance 3.00)", alert, StringComparison.Ordinal);
        Assert.Contains("\n2 not compared.", alert, StringComparison.Ordinal);
        Assert.True(await check.DoneAsync(Friday));

        // A second run of the day replaces it rather than adding to it.
        await check.RunAsync(Friday, Ist(Friday, 17, 0));
        Assert.Equal(30, await db.DhanTechnicalChecks.CountAsync());
    }

    [Fact]
    public void Nothing_outside_tolerance_sends_no_alert()
    {
        DhanTechnicalCheck Row(string status, bool? within) => new()
        {
            CheckDay = Friday, Symbol = "NSE:NIFTY50-INDEX", Timeframe = "D", Indicator = "RSI_14", Status = status, Within = within,
        };

        Assert.Null(new DhanTechnicalCheckReport(Friday, [Row("ok", true)]).AlertText);
        Assert.Null(new DhanTechnicalCheckReport(Friday, [Row("skipped", null)]).AlertText);
        Assert.Null(new DhanTechnicalCheckReport(Friday, []).AlertText);
    }

    [Fact]
    public void Candles_that_differ_are_said_as_such_with_the_SMA()
    {
        var rows = DhanTechnicalTolerance.Indicators.Select(id => new DhanTechnicalCheck
        {
            CheckDay = Friday, Symbol = "NSE:NIFTYBANK-INDEX", Timeframe = "D", Indicator = id, Status = "candles",
            Ours = id == "SMA_20" ? 61282.81 : 1, Dhan = id == "SMA_20" ? 61900.5 : 1, Within = id != "SMA_20",
        }).ToList();

        Assert.Equal(
            "<b>Indicator cross-check</b> · Fri 4 Dec (Dhan)\n1 of 1 outside tolerance:\n• NIFTY BANK, daily: the candles differ, SMA 20 ours 61282.81, Dhan 61900.50\n"
            + "Every value: GET /api/Dhan/technical/cross-check",
            new DhanTechnicalCheckReport(Friday, rows).AlertText);
    }

    // ---------- when ----------

    [Theory]
    [InlineData(16, 14, false)]
    [InlineData(16, 30, true)]
    [InlineData(23, 59, true)]
    public void The_check_runs_from_16_30_on_a_trading_day(int h, int mi, bool due)
    {
        var monday = new DateOnly(2026, 12, 7);
        var close = Ist(monday, 15, 45);
        Assert.Equal(due, DhanTechnicalSchedule.Due(Ist(monday, h, mi), new TimeSpan(16, 30, 0), isTradingDay: true, close));
        Assert.False(DhanTechnicalSchedule.Due(Ist(monday, h, mi), new TimeSpan(16, 30, 0), isTradingDay: false, close));
    }

    [Fact]
    public void An_evening_session_moves_the_check_past_it()
    {
        var muhurat = new DateOnly(2026, 11, 8);
        var close = Ist(muhurat, 19, 15);
        Assert.False(DhanTechnicalSchedule.Due(Ist(muhurat, 16, 30), new TimeSpan(16, 30, 0), true, close));
        Assert.True(DhanTechnicalSchedule.Due(Ist(muhurat, 19, 45), new TimeSpan(16, 30, 0), true, close));
    }

    [Fact]
    public void A_run_by_hand_checks_the_last_session_that_is_over_and_never_one_still_moving()
    {
        var monday = new DateOnly(2026, 12, 7);
        static bool Weekday(DateOnly d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        var open = Ist(monday, 9, 15);
        var close = Ist(monday, 15, 45);

        Assert.Equal(Friday, DhanTechnicalSchedule.LastClosedDay(Ist(monday, 8, 0), Weekday, close));
        Assert.Equal(monday, DhanTechnicalSchedule.LastClosedDay(Ist(monday, 16, 15), Weekday, close));
        Assert.Equal(Friday, DhanTechnicalSchedule.LastClosedDay(Ist(Friday.AddDays(2), 12, 0), Weekday, Ist(Friday.AddDays(2), 15, 30)));

        Assert.False(DhanTechnicalSchedule.InSession(Ist(monday, 9, 14), true, open, close));
        Assert.True(DhanTechnicalSchedule.InSession(Ist(monday, 12, 0), true, open, close));
        Assert.True(DhanTechnicalSchedule.InSession(Ist(monday, 16, 14), true, open, close));
        Assert.False(DhanTechnicalSchedule.InSession(Ist(monday, 16, 15), true, open, close));
        Assert.False(DhanTechnicalSchedule.InSession(Ist(monday, 12, 0), false, open, close));
    }

    // ---------- registration ----------

    [Fact]
    public void The_technical_and_company_info_parts_resolve_and_are_off_by_default()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:TradingDb"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["ConnectionStrings:Redis"] = "localhost:6379",
                ["DHAN_COMPANY_INFO_ENABLED"] = "true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new Env());
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        T Get<T>() where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

        Assert.NotNull(Get<DhanTechnicalReader>());
        Assert.NotNull(Get<DhanTechnicalCrossCheck>());
        Assert.NotNull(Get<DhanCompanyInfoRecorder>());
        Assert.Same(Get<DhanTechnicalCache>(), provider.GetRequiredService<DhanTechnicalCache>());

        var dhan = Get<IOptions<DhanSettings>>().Value;
        Assert.False(dhan.Technical.Enabled);
        Assert.True(dhan.CompanyInfo.Enabled);   // DHAN_COMPANY_INFO_ENABLED, the .env fallback
        Assert.Equal((new TimeSpan(16, 30, 0), 2000, true), (dhan.Technical.CrossCheckAtIst, dhan.Technical.MaxCallsPerDay, dhan.Technical.Alert));
        Assert.Equal(7, dhan.Technical.CrossCheckSymbolList.Count);
        Assert.Equal(new TimeSpan(8, 0, 0), dhan.CompanyInfo.RunAtIst);
    }

    // ---------- plumbing ----------

    private static DhanTechnicalReader Reader(Transport transport, Mapper mapper, DhanSettings? settings = null) =>
        new(ApiOver(transport), mapper, new DhanTechnicalCache(), new SettingsMonitor(settings ?? new DhanSettings()));

    /// <summary>A price that wanders up and down and drifts, so no indicator sits at its limit.</summary>
    private static double Price(int i) => Math.Round(1000 + 50 * Math.Sin(i / 15.0) + 10 * Math.Sin(i / 3.7) + i * 0.05, 2);

    private static List<DhanCheckCandle> Candles(int count, DateTime firstUtc, TimeSpan every) =>
        Enumerable.Range(0, count).Select(i => new DhanCheckCandle(firstUtc + every * i, Price(i))).ToList();

    /// <summary>The values the desk's own formulas give on candle <paramref name="index"/>: what an agreeing Dhan sends.</summary>
    private static Dictionary<string, double> DhanAt(IReadOnlyList<DhanCheckCandle> candles, int index)
    {
        var closes = candles.Take(index + 1).Select(c => c.Close).ToList();
        return new Dictionary<string, double>
        {
            ["SMA_20"] = IndicatorMath.Sma(closes, 20)[^1]!.Value,
            ["EMA_20"] = IndicatorMath.Ema(closes, 20)[^1]!.Value,
            ["EMA_50"] = IndicatorMath.Ema(closes, 50)[^1]!.Value,
            ["RSI_14"] = IndicatorMath.Rsi(closes, 14)[^1]!.Value,
            ["MACD_HIST"] = IndicatorMath.MacdHistogram(closes)[^1]!.Value,
        };
    }

    /// <summary>Dhan's answer in the shape it really has.</summary>
    private static string AnswerJson(string securityId, string timeframe, Dictionary<string, double> v) => JsonSerializer.Serialize(new
    {
        securityId,
        timeframe,
        data = new Dictionary<string, object>
        {
            ["SMA"] = new[] { new { period = 20, value = v["SMA_20"], action = "Bullish" } },
            ["EMA"] = new[] { new { period = 20, value = v["EMA_20"], action = "Bullish" }, new { period = 50, value = v["EMA_50"], action = "Bullish" } },
            ["RSI"] = new { value = v["RSI_14"], action = "Neutral" },
            ["MACD_HIST"] = new { value = v["MACD_HIST"], action = "Bullish" },
        },
    });

    /// <summary>Every weekday's 75 five-minute candles in [from, to], into the candle store.</summary>
    private static void StoreSessions(TradingDbContext db, string symbol, DateOnly from, DateOnly to, string source, DateOnly? skip = null)
    {
        int i = 0;
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || d == skip) continue;
            for (int k = 0; k < 75; k++, i++)
            {
                db.Candles.Add(Candle(symbol, "5", Ist(d, 9, 15).AddMinutes(5 * k), Price(i + d.DayNumber * 75), source));
            }
        }
    }

    /// <summary><paramref name="count"/> weekdays' daily candles ending on <paramref name="last"/>, stamped 00:00 IST.</summary>
    private static void StoreDays(TradingDbContext db, string symbol, int count, DateOnly last, string source = "fyers")
    {
        var d = last;
        for (int n = 0; n < count; d = d.AddDays(-1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            db.Candles.Add(Candle(symbol, "D", IstTime.StartOfDayUtc(d), Price(d.DayNumber), source));
            n++;
        }
    }

    /// <summary>The day's live 1-minute bars, 09:15 to 15:29.</summary>
    private static void AddLiveDay(TradingDbContext db, string symbol, DateOnly day)
    {
        for (int m = 0; m < 375; m++)
        {
            decimal close = (decimal)Price(day.DayNumber * 75 + m / 5);
            db.LiveBars.Add(new LiveBar { Symbol = symbol, Resolution = "1m", BarStartUtc = Ist(day, 9, 15).AddMinutes(m), Open = close, High = close, Low = close, Close = close });
        }
    }

    private static Candle Candle(string symbol, string resolution, DateTime startUtc, double close, string source) => new()
    {
        Symbol = symbol, Resolution = resolution, TimeStampUtc = startUtc, SourceKey = source,
        Open = (decimal)close, High = (decimal)close, Low = (decimal)close, Close = (decimal)close,
    };

    /// <summary>The store's closes by symbol and resolution, as the cross-check will read them.</summary>
    private static Dictionary<(string, string), List<DhanCheckCandle>> Closes(TradingDbContext db) =>
        db.Candles.AsNoTracking().AsEnumerable()
            .GroupBy(c => (c.Symbol, c.Resolution))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.TimeStampUtc).Select(c => new DhanCheckCandle(c.TimeStampUtc, (double)c.Close)).ToList());
}
