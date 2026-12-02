using System.Net;
using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static AlgoTrading.UnitTests.DhanTestKit;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Dhan's Company Info: reading the answer in both the shape Dhan sends and the one its
/// annexure documents, the weekly snapshot of the F&amp;O stocks, and when it is taken.
/// </summary>
public class DhanCompanyInfoTests
{
    private static readonly DateOnly WeekOf = new(2026, 11, 30);   // Monday
    private static readonly DateOnly Saturday = new(2026, 12, 5);

    // RELIANCE, as Dhan answered on 3 Dec 2026: numbers, not the annexure's strings, and nulls.
    private const string RelianceLive = """
        {"securityId":"2885","data":{
          "CO":{"MARKET_CAP":1825674.79898502,"INDUSTRY":"Petroleum Products","SECTOR":"Energy","DIVIDEND_YIELD":0.44,"EPS":59.69,"EBITDA":207911,
                "BOOK_VALUE":697.88,"FIFTY_TWO_WEEK_HIGH":1611.8,"FIFTY_TWO_WEEK_LOW":1152.2},
          "RATIOS":{"PE_RATIO":19.4,"PB_RATIO":1.96,"DEBT_TO_EQUITY":0.44,"PE_TO_SECTOR_PE":1.4652567975830815,"ROE":null,"ROCE":9.18,"INDUSTRY_EPS":56.96,
                    "INDUSTRY_DEBT_TO_EQUITY":0.48,"INDUSTRY_PB_RATIO":1.16,"INDUSTRY_CURRENT_RATIO":1.73,"INDUSTRY_DIVIDEND_YIELD":2.44,"INDUSTRY_OPERATING_MARGIN":10.13},
          "SHP":{"REPORTING_PERIOD":null,"PROMOTER_HOLDING":50.44,"DII_HOLDING":21.72,"CHANGE_IN_DII_HOLDING":0.5299999999999976,"FII_HOLDING":16.67,
                 "CHANGE_IN_FII_HOLDING":-0.5299999999999976,"PUBLIC_HOLDING":8.67}}}
        """;

    // The annexure's documented values, every one a string.
    private const string AnnexureSample = """
        {"securityId":"14366","data":{
          "CO":{"MARKET_CAP":"36318.4","INDUSTRY":"Cement","SECTOR":"Construction","DIVIDEND_YIELD":"0.21","EPS":"60.7","EBITDA":"3278","BOOK_VALUE":"958.52",
                "FIFTY_TWO_WEEK_HIGH":"1245","FIFTY_TWO_WEEK_LOW":"865.5"},
          "RATIOS":{"PE_RATIO":"31.2","PB_RATIO":"2.01","DEBT_TO_EQUITY":"0.65","PE_TO_SECTOR_PE":"0.82","ROE":"3.99","ROCE":"4.86"},
          "SHP":{"REPORTING_PERIOD":"202603","PROMOTER_HOLDING":"55.84","DII_HOLDING":"20.25","CHANGE_IN_DII_HOLDING":"1.26","FII_HOLDING":"7.15",
                 "CHANGE_IN_FII_HOLDING":"-0.77","PUBLIC_HOLDING":"8.06"}}}
        """;

    // ---------- reading Dhan ----------

    [Fact]
    public void Dhans_live_answer_is_read_numbers_and_nulls_alike()
    {
        var taken = Ist(Saturday, 8, 0);
        var row = DhanCompanyInfoParse.Snapshot(JsonDocument.Parse(RelianceLive).RootElement, "RELIANCE", 2885, WeekOf, taken)!;

        Assert.Equal(("RELIANCE", 2885L, WeekOf, taken), (row.Symbol, row.SecurityId, row.WeekOf, row.TakenUtc));
        Assert.Equal((1825674.799m, "Energy", "Petroleum Products"), (row.MarketCapCr!.Value, row.Sector, row.Industry));
        Assert.Equal((19.4m, 1.96m, 0.44m, 1.4653m, 9.18m), (row.PeRatio!.Value, row.PbRatio!.Value, row.DebtToEquity!.Value, row.PeToSectorPe!.Value, row.Roce!.Value));
        Assert.Null(row.Roe);                        // Dhan sent null: not known, not zero
        Assert.Equal(string.Empty, row.ReportingPeriod);
        Assert.Equal((50.44m, 16.67m, -0.53m, 21.72m, 0.53m, 8.67m),
            (row.PromoterHolding!.Value, row.FiiHolding!.Value, row.FiiHoldingChange!.Value, row.DiiHolding!.Value, row.DiiHoldingChange!.Value, row.PublicHolding!.Value));
        Assert.Equal((207911m, 697.88m, 1611.8m, 1152.2m), (row.EbitdaCr!.Value, row.BookValue!.Value, row.High52Week!.Value, row.Low52Week!.Value));

        using var raw = JsonDocument.Parse(row.RawJson);   // the industry averages live only here
        Assert.Equal(1.16, raw.RootElement.GetProperty("RATIOS").GetProperty("INDUSTRY_PB_RATIO").GetDouble());
    }

    [Fact]
    public void The_annexures_strings_read_the_same_way()
    {
        var row = DhanCompanyInfoParse.Snapshot(JsonDocument.Parse(AnnexureSample).RootElement, "IDEA", 14366, WeekOf, DateTime.UtcNow)!;
        Assert.Equal((36318.4m, 31.2m, 3.99m, "202603", -0.77m), (row.MarketCapCr!.Value, row.PeRatio!.Value, row.Roe!.Value, row.ReportingPeriod, row.FiiHoldingChange!.Value));
    }

    [Theory]
    [InlineData("""{"securityId":"1","data":{}}""")]
    [InlineData("""{"securityId":"1"}""")]
    [InlineData("null")]
    public void An_answer_with_no_section_is_no_row(string json)
    {
        Assert.Null(DhanCompanyInfoParse.Snapshot(JsonDocument.Parse(json).RootElement, "X", 1, WeekOf, DateTime.UtcNow));
    }

    [Fact]
    public void The_request_asks_for_all_three_sections_of_an_NSE_share()
    {
        Assert.Equal("""{"securityId":"2885","exchangeSegment":"NSE_EQ","instrument":"EQUITY","metrics":["CO","RATIOS","SHP"]}""",
            JsonSerializer.Serialize(DhanCompanyInfoParse.Request(2885)));
    }

    // ---------- the weekly snapshot ----------

    [Fact]
    public async Task A_week_records_each_F_and_O_stock_once_and_a_refusal_costs_only_its_row()
    {
        await using var db = Db();
        FnoStocks(db, "RELIANCE", "INFY", "TCS");
        await db.SaveChangesAsync();
        var transport = new Transport(body => body.Contains("\"1594\"", StringComparison.Ordinal)
            ? (HttpStatusCode.BadRequest, """{"errorType":"Input_Exception","errorCode":"DH-905","errorMessage":"Missing required fields"}""")
            : (HttpStatusCode.OK, RelianceLive));
        var recorder = Recorder(db, transport);

        var first = await recorder.RecordWeekAsync(WeekOf, Ist(Saturday, 8, 0));

        Assert.Equal((3, 1, 0), (first.Stocks, first.Stored, first.AlreadyStored));
        Assert.Equal(["TCS"], first.Unmapped);                       // no Dhan id: never asked
        Assert.StartsWith("INFY: ", Assert.Single(first.Failures), StringComparison.Ordinal);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Equal("/v2/data/companyinfo", r.Path));

        // Later that weekend only the missing one is asked again.
        var again = await recorder.RecordWeekAsync(WeekOf, Ist(Saturday.AddDays(1), 9, 0));
        Assert.Equal((0, 1), (again.Stored, again.AlreadyStored));
        Assert.Equal(3, transport.Requests.Count);
        Assert.Contains("\"1594\"", transport.Requests[^1].Body, StringComparison.Ordinal);

        // The next week is a snapshot of its own; the last one stays.
        await recorder.RecordWeekAsync(WeekOf.AddDays(7), Ist(Saturday.AddDays(7), 8, 0));
        Assert.Equal([WeekOf, WeekOf.AddDays(7)], await db.DhanCompanyInfo.Where(c => c.Symbol == "RELIANCE").OrderBy(c => c.WeekOf).Select(c => c.WeekOf).ToListAsync());
    }

    [Fact]
    public async Task A_dead_token_stops_the_run_and_keeps_what_was_fetched()
    {
        await using var db = Db();
        FnoStocks(db, "INFY", "RELIANCE");
        await db.SaveChangesAsync();
        // INFY (1594) comes first and is answered; RELIANCE's call meets a token Dhan no longer takes.
        var transport = new Transport(body => body.Contains("\"2885\"", StringComparison.Ordinal)
            ? (HttpStatusCode.Unauthorized, """{"errorType":"Invalid_Authentication","errorCode":"DH-901","errorMessage":"Client ID or user generated access token is invalid or expired."}""")
            : (HttpStatusCode.OK, RelianceLive));

        var ex = await Assert.ThrowsAsync<DhanApiException>(() => Recorder(db, transport).RecordWeekAsync(WeekOf, Ist(Saturday, 8, 0)));

        Assert.True(ex.StopsEverything);
        Assert.Equal(["INFY"], await db.DhanCompanyInfo.Select(c => c.Symbol).ToListAsync());
    }

    // ---------- when ----------

    [Theory]
    [InlineData("2026-12-02", "2026-11-30")]
    [InlineData("2026-12-06", "2026-11-30")]
    [InlineData("2026-12-07", "2026-12-07")]
    public void A_week_runs_Monday_to_Sunday(string day, string monday)
    {
        Assert.Equal(DateOnly.Parse(monday), DhanCompanyInfoSchedule.WeekOf(DateOnly.Parse(day)));
    }

    private static bool Weekdays(DateOnly d) => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    [Theory]
    [InlineData("2026-12-04", 20, 0, false)]   // Friday evening: the week is not over
    [InlineData("2026-12-05", 7, 59, false)]
    [InlineData("2026-12-05", 8, 0, true)]     // Saturday 08:00
    [InlineData("2026-12-06", 3, 0, true)]     // Sunday: a missed Saturday is caught up
    [InlineData("2026-12-07", 8, 0, false)]    // Monday trades: the week is gone
    public void The_snapshot_is_due_from_Saturday_08_00_to_the_end_of_Sunday(string day, int h, int mi, bool due)
    {
        var at = Ist(DateOnly.Parse(day), h, mi);
        var week = DhanCompanyInfoSchedule.Due(at, new TimeSpan(8, 0, 0), Weekdays);
        Assert.Equal(due ? DhanCompanyInfoSchedule.WeekOf(DateOnly.Parse(day)) : null, week);
    }

    [Fact]
    public void A_Saturday_session_moves_it_to_Sunday_and_a_weekday_holiday_does_not_move_it()
    {
        bool SaturdayTrades(DateOnly d) => Weekdays(d) || d == Saturday;
        Assert.Null(DhanCompanyInfoSchedule.Due(Ist(Saturday, 10, 0), new TimeSpan(8, 0, 0), SaturdayTrades));
        Assert.Null(DhanCompanyInfoSchedule.Due(Ist(Saturday.AddDays(1), 7, 0), new TimeSpan(8, 0, 0), SaturdayTrades));
        Assert.Equal(WeekOf, DhanCompanyInfoSchedule.Due(Ist(Saturday.AddDays(1), 8, 0), new TimeSpan(8, 0, 0), SaturdayTrades));

        var wednesday = new DateOnly(2026, 12, 2);
        bool WednesdayHoliday(DateOnly d) => Weekdays(d) && d != wednesday;
        Assert.Null(DhanCompanyInfoSchedule.Due(Ist(wednesday, 10, 0), new TimeSpan(8, 0, 0), WednesdayHoliday));
        Assert.Equal(Saturday, DhanCompanyInfoSchedule.SnapshotDay(WeekOf, WednesdayHoliday));

        Assert.Null(DhanCompanyInfoSchedule.SnapshotDay(WeekOf, _ => true));   // both weekend days trading: no snapshot that week
    }

    // ---------- plumbing ----------

    /// <summary>A stock future still listed for each name, and a Dhan id for each but TCS; NIFTY's future is not a stock.</summary>
    private static void FnoStocks(TradingDbContext db, params string[] names)
    {
        foreach (var name in names.Append("NIFTY"))
        {
            db.Instruments.Add(new Instrument
            {
                Symbol = $"NSE:{name}26DECFUT", Exchange = "NSE", InstrumentType = "FUT", Underlying = name, ExpiryDate = new DateOnly(2026, 12, 29),
            });
        }
    }

    private static readonly Dictionary<string, string> DhanIds = new()
    {
        ["NSE:RELIANCE-EQ"] = "NSE_EQ:2885:EQUITY",
        ["NSE:INFY-EQ"] = "NSE_EQ:1594:EQUITY",
    };

    private static DhanCompanyInfoRecorder Recorder(TradingDbContext db, Transport transport) =>
        new(ApiOver(transport), db, new Mapper(DhanIds), NullLogger<DhanCompanyInfoRecorder>.Instance);
}
