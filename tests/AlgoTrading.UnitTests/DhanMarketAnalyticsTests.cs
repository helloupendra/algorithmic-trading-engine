using System.Net;
using System.Text;
using System.Text.Json;
using AlgoTrading.Api.Services.AiVoice;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AlgoTrading.UnitTests;

/// <summary>
/// Dhan's news headlines and market movers (₹999 plan): the reading of Dhan's
/// answers, what is stored, who hears about what, and when.
/// </summary>
/// <remarks>
/// The answers are Dhan's own samples from its API pages (docs.dhanhq.co, read
/// 2 Dec 2026), not captures: no call was made from here.
/// </remarks>
public class DhanMarketAnalyticsTests
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static readonly DateOnly Friday = new(2026, 12, 4);

    private static DateTime Ist(DateOnly day, int h, int mi, int s = 0)
        => new DateTime(day.Year, day.Month, day.Day, h, mi, s, DateTimeKind.Utc).AddMinutes(-330);

    private static TradingDbContext Db() =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase($"dhan-analytics-{Guid.NewGuid():N}").Options);

    // Dhan's sample for POST /data/newsheadline, with a second, market-wide item in nextNews.
    private const string NewsAnswer = """
        {
          "data": {
            "latestNews": [
              {
                "newsObject": { "overallSentiment": "NEUTRAL", "title": "Vodafone Idea board meets on fund raise", "text": "<summary>" },
                "category": "COMPANIES", "subCategory": "Results", "publishDate": "2026-11-13 10:42:00",
                "stockName": "Vodafone Idea", "isinCode": "INE669E01016", "smSymbol": "IDEA",
                "nseScripCode": 14366, "bseScripCode": 532822, "displaySymbol": "IDEA", "tickSize": 0.01, "lotSize": 1
              },
              {
                "newsObject": { "overallSentiment": "NEUTRAL", "title": "Vodafone Idea board meets on fund raise", "text": "<summary>" },
                "category": "COMPANIES", "publishDate": "2026-11-13 10:42:00", "isinCode": "INE669E01016", "nseScripCode": 14366
              },
              { "newsObject": { "overallSentiment": "positive", "title": "" }, "category": "COMPANIES" }
            ],
            "nextNews": [
              {
                "newsObject": { "overallSentiment": "negative", "title": "Nifty slips below 24,000 as banks drag", "text": "Index news." },
                "category": "EQUITY_MARKETS", "publishDate": "2026-11-13 10:40:00"
              }
            ]
          }
        }
        """;

    // ---------- news: reading ----------

    [Fact]
    public void A_news_answer_is_read_item_by_item_with_Dhans_own_sentiment_and_codes()
    {
        var seen = Ist(Monday, 10, 45);
        var items = DhanNewsParse.Items(JsonDocument.Parse(NewsAnswer).RootElement, seen);

        Assert.Equal(2, items.Count);   // the repeat and the untitled item are dropped
        var idea = items[0];
        Assert.Equal(("Vodafone Idea board meets on fund raise", "neutral", "COMPANIES", "Results"), (idea.Title, idea.Sentiment, idea.Category, idea.SubCategory));
        Assert.Equal(("IDEA", "INE669E01016", 14366, 532822), (idea.Symbol, idea.Isin, idea.NseSecurityId!.Value, idea.BseScripCode!.Value));
        Assert.Equal(new DateTime(2026, 11, 13, 5, 12, 0, DateTimeKind.Utc), idea.PublishedUtc);   // 10:42 IST
        Assert.Equal("2026-11-13 10:42:00", idea.PublishedText);
        Assert.Equal(seen, idea.FirstSeenUtc);
        Assert.Equal(64, idea.DedupKey.Length);

        var market = items[1];
        Assert.Equal(("negative", string.Empty, (int?)null), (market.Sentiment, market.Symbol, market.NseSecurityId));
    }

    [Fact]
    public void The_news_request_names_the_client_and_asks_for_Dhans_most()
    {
        string body = JsonSerializer.Serialize(DhanNewsRecorder.Request("1100000001"));
        Assert.Equal("""{"dhanClientId":"1100000001","categories":["ALL"],"limit":50}""", body);
    }

    [Fact]
    public async Task A_headline_is_stored_once_and_keeps_its_first_sighting()
    {
        await using var db = Db();
        var recorder = new DhanNewsRecorder(null!, db, NullLogger<DhanNewsRecorder>.Instance);
        var first = Ist(Monday, 10, 45);

        Assert.Equal(2, await recorder.InsertNewAsync(DhanNewsParse.Items(JsonDocument.Parse(NewsAnswer).RootElement, first)));
        Assert.Equal(0, await recorder.InsertNewAsync(DhanNewsParse.Items(JsonDocument.Parse(NewsAnswer).RootElement, first.AddMinutes(5))));

        Assert.Equal(2, await db.DhanNewsItems.CountAsync());
        Assert.All(db.DhanNewsItems.AsNoTracking(), n => Assert.Equal(first, n.FirstSeenUtc));
    }

    // ---------- news: who hears about it ----------

    private static readonly DhanStockScope Scope = new(
        new HashSet<string> { "IDEA", "RELIANCE" },
        new HashSet<string> { "RELIANCE", "IRCTC" },
        new Dictionary<long, string> { [14366] = "IDEA", [2885] = "RELIANCE" });

    private static DhanNewsItem News(string title, string symbol = "", int? nse = null, string isin = "", string sentiment = "neutral") =>
        new() { Title = title, Symbol = symbol, NseSecurityId = nse, Isin = isin, Sentiment = sentiment };

    [Fact]
    public void A_stock_is_found_by_its_security_id_then_by_its_symbol()
    {
        Assert.Equal(DhanNewsRelevance.Fno, DhanNewsRelevance.Tag(News("x", "VODAFONEIDEA", 14366), Scope));
        Assert.Equal(DhanNewsRelevance.Fno, DhanNewsRelevance.Tag(News("x", "IDEA"), Scope));
        Assert.Equal(DhanNewsRelevance.Watchlist, DhanNewsRelevance.Tag(News("x", "RELIANCE", 2885), Scope));   // the watchlist first
        Assert.Equal(DhanNewsRelevance.Watchlist, DhanNewsRelevance.Tag(News("x", "IRCTC", 13611), Scope));
        Assert.Null(DhanNewsRelevance.Tag(News("Small-cap lists today", "TINYCO", 99999, "INE000000001"), Scope));
    }

    [Theory]
    [InlineData("Nifty slips below 24,000 as banks drag", true)]
    [InlineData("Sensex ends 400 points higher", true)]
    [InlineData("Bank Nifty hits a record", true)]
    [InlineData("India VIX jumps 8%", true)]
    [InlineData("RBI keeps the repo rate unchanged", false)]
    public void Market_wide_news_counts_when_it_names_an_index(string title, bool heard)
    {
        Assert.Equal(heard ? DhanNewsRelevance.Index : null, DhanNewsRelevance.Tag(News(title), Scope));
    }

    [Fact]
    public async Task The_watched_stocks_are_the_FnO_stocks_and_the_watchlists()
    {
        await using var db = Db();
        db.Instruments.Add(new Instrument { Symbol = "NSE:IDEA26DECFUT", Exchange = "NSE", InstrumentType = "FUT", Underlying = "IDEA", ExpiryDate = new DateOnly(2026, 12, 29) });
        db.Instruments.Add(new Instrument { Symbol = "NSE:NIFTY26DECFUT", Exchange = "NSE", InstrumentType = "FUT", Underlying = "NIFTY", ExpiryDate = new DateOnly(2026, 12, 29) });
        db.LiveWatchlistItems.Add(new LiveWatchlistItem { Symbol = "NSE:IRCTC-EQ", IsActive = true });
        db.LiveWatchlistItems.Add(new LiveWatchlistItem { Symbol = "NSE:OLDCO-EQ", IsActive = false });
        db.LiveWatchlistItems.Add(new LiveWatchlistItem { Symbol = "NSE:NIFTY50-INDEX", IsActive = true });
        db.UserWatchlistItems.Add(new UserWatchlistItem { UserId = 1, Symbol = "NSE:TCS-EQ" });
        db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = "NSE:IDEA-EQ", VendorSymbol = "NSE_EQ:14366:EQUITY" });
        db.InstrumentVendorSymbols.Add(new InstrumentVendorSymbol { ProviderKey = DhanProvider.Key, CanonicalSymbol = "NSE:TCS-EQ", VendorSymbol = "NSE_EQ:11536:EQUITY" });
        await db.SaveChangesAsync();

        var scope = await new DhanWatchedStocks(db).BuildAsync(Monday);

        Assert.Equal(["IDEA"], scope.Fno.Order());
        Assert.Equal(["IRCTC", "TCS"], scope.Watchlist.Order());
        Assert.Equal("IDEA", scope.ById[14366]);
        Assert.Equal("TCS", scope.ById[11536]);
    }

    // ---------- news: what Ira gets ----------

    [Fact]
    public void Ira_gets_one_message_a_poll_escaped_and_capped()
    {
        var items = Enumerable.Range(1, 12)
            .Select(i => (Item: new DhanNewsItem
            {
                Title = $"Headline {i} <b>&</b>", Symbol = "RELIANCE", Sentiment = i == 3 ? "negative" : "positive",
                PublishedUtc = Ist(Monday, 10, i),
            }, Tag: DhanNewsRelevance.Fno))
            .ToList();

        string text = DhanNewsText.News(items, overnight: false);

        Assert.StartsWith("<b>News</b> · 12 (Dhan)\n• RELIANCE (F&amp;O) · positive · 10:01\n  Headline 1 &lt;b&gt;&amp;&lt;/b&gt;", text);
        Assert.EndsWith("\n… and 2 more", text);
        Assert.Equal(DhanNewsText.MaxItems, text.Split('\n').Count(l => l.StartsWith("• ", StringComparison.Ordinal)));
        Assert.Equal("warn", DhanNewsText.Severity(items));
        Assert.Equal("info", DhanNewsText.Severity(items.Where(i => i.Item.Sentiment != "negative")));
    }

    [Fact]
    public void The_first_post_of_the_day_is_the_overnight_block_with_each_items_day()
    {
        var item = new DhanNewsItem { Title = "Nifty futures point lower", Sentiment = "negative", PublishedUtc = Ist(Friday, 21, 5) };
        string text = DhanNewsText.News([(item, DhanNewsRelevance.Index)], overnight: true);
        Assert.Equal("<b>Overnight news</b> · 1 (Dhan)\n• Market (index) · negative · Fri 21:05\n  Nifty futures point lower", text);
    }

    [Fact]
    public void The_mark_of_what_Ira_was_told_survives_a_restart()
    {
        var mark = new DhanNewsMark(1234, Monday);
        Assert.Equal("1234 on 2026-12-07", mark.Stored);
        Assert.Equal(mark, DhanNewsMark.FromStored(mark.Stored));
        Assert.Null(DhanNewsMark.FromStored("garbage"));
        Assert.Null(DhanNewsMark.FromStored(null));
    }

    // ---------- news: the morning briefing ----------

    [Fact]
    public async Task The_morning_briefing_counts_the_nights_news_that_matters()
    {
        await using var db = Db();
        var since = Ist(Friday, 15, 30);
        db.DhanNewsItems.AddRange(
            new DhanNewsItem { Title = "a", Symbol = "IDEA", Sentiment = "negative", FirstSeenUtc = Ist(Friday, 18, 0), DedupKey = "1" },
            new DhanNewsItem { Title = "b", Symbol = "RELIANCE", Sentiment = "positive", FirstSeenUtc = Ist(Friday, 19, 0), DedupKey = "2" },
            new DhanNewsItem { Title = "Sensex futures slip", Sentiment = "negative", FirstSeenUtc = Ist(Friday, 20, 0), DedupKey = "3" },
            new DhanNewsItem { Title = "c", Symbol = "TINYCO", Sentiment = "negative", FirstSeenUtc = Ist(Friday, 21, 0), DedupKey = "4" },
            new DhanNewsItem { Title = "d", Symbol = "IDEA", Sentiment = "negative", FirstSeenUtc = Ist(Friday, 12, 0), DedupKey = "5" });   // before the close
        await db.SaveChangesAsync();

        var news = await DhanNewsReader.OvernightAsync(db, Scope, since, Ist(Monday, 9, 10), CancellationToken.None);

        Assert.Equal((3, 2, 1), (news!.Count, news.Negative, news.Positive));
        Assert.Equal(["IDEA"], news.NegativeStocks);   // the index item is counted, not named
        Assert.Equal("Overnight news on F&O stocks and indices (Dhan): 3, 2 negative (IDEA).", IraAlertText.Overnight(news));
        Assert.Equal("No overnight news on F&O stocks or indices (Dhan).", IraAlertText.Overnight(new DhanOvernightNews(0, 0, 0, [])));

        // A recorder that stored nothing says nothing, rather than "no news".
        Assert.Null(await DhanNewsReader.OvernightAsync(db, Scope, Ist(Monday, 9, 0), Ist(Monday, 9, 10), CancellationToken.None));
    }

    [Fact]
    public void The_overnight_sentence_comes_last_so_a_long_briefing_loses_it_first()
    {
        var plain = new IraMorning(new IraMacro("lean bullish", "0.80"), null, null, null);
        var news = plain with { OvernightNews = new DhanOvernightNews(4, 1, 2, ["INFY"]) };

        Assert.Equal(IraAlertText.Morning(plain) + " Overnight news on F&O stocks and indices (Dhan): 4, 1 negative (INFY).", IraAlertText.Morning(news));
        Assert.DoesNotContain("Overnight", IraAlertText.Morning(plain));
    }

    // ---------- movers ----------

    // Dhan's sample for POST /data/marketmovers, and a second row the way an option's would come.
    private const string MoversAnswer = """
        {
          "exchangeSegment": "NSE_EQ", "category": "PRICE_GAINERS",
          "data": [
            { "securityId": "2885", "exchangeSegment": "NSE_EQ", "tradingSymbol": "RELIANCE", "displayName": "Reliance Industries",
              "instrument": "EQUITY", "expiry": null, "strikePrice": 0.0, "tickSize": 0.1, "lotSize": 1, "ltp": 1452.6, "change": 38.4,
              "changePercent": 2.72, "volume": 12456780, "tradedValue": 18094580000.0, "underlyingSecurityId": "", "underlyingLtp": 0.0,
              "premiumDiscount": 0.0, "premiumDiscountPercent": 0.0, "openInterest": 0, "openInterestChange": 0,
              "openInterestChangePercent": 0.0, "putCallRatio": 0.0 },
            { "securityId": "40123", "tradingSymbol": "NIFTY-Dec2026-24500-CE", "displayName": "NIFTY 24500 CE", "instrument": "OPTIDX",
              "expiry": "2026-12-08", "strikePrice": 24500, "openInterest": 9876500, "putCallRatio": 1.12, "volume": null }
          ]
        }
        """;

    [Fact]
    public void A_movers_answer_is_read_row_by_row_in_Dhans_order()
    {
        var query = DhanMoverQueries.Default[0];
        var slot = Ist(Monday, 11, 0);
        var rows = DhanMoverQueries.Rows(JsonDocument.Parse(MoversAnswer).RootElement, query, null, slot, slot.AddSeconds(3));

        Assert.Equal([1, 2], rows.Select(r => r.Rank));
        var r = rows[0];
        Assert.Equal(("EQUITY PRICE_GAINERS", "PRICE_GAINERS", "2885", "RELIANCE", "EQUITY"), (r.Query, r.Category, r.SecurityId, r.TradingSymbol, r.Instrument));
        Assert.Equal((1452.6m, 38.4m, 2.72m, 12456780L, 18094580000.0m, 1), (r.Ltp!.Value, r.Change!.Value, r.ChangePercent!.Value, r.Volume!.Value, r.TradedValue!.Value, r.LotSize!.Value));
        Assert.Null(r.Expiry);
        Assert.Equal(slot, r.SnapshotUtc);

        var option = rows[1];
        Assert.Equal((new DateOnly(2026, 12, 8), 24500m, 9876500L, 1.12m), (option.Expiry!.Value, option.StrikePrice!.Value, option.OpenInterest!.Value, option.PutCallRatio!.Value));
        Assert.Null(option.Volume);
        Assert.Null(option.Ltp);
    }

    [Fact]
    public void A_movers_request_has_Dhans_exact_field_names()
    {
        var futures = DhanMoverQueries.Default.Single(q => q.Name == "FUTSTK OI_GAINERS");
        Assert.Equal("""{"exchangeSegment":"NSE_FNO","instrument":["FUTSTK"],"category":"OI_GAINERS","limit":50,"expiry":"2026-12-29"}""",
            JsonSerializer.Serialize(DhanMoverQueries.Request(futures, new DateOnly(2026, 12, 29), 50)));

        var gainers = DhanMoverQueries.Default.Single(q => q.Name == "EQUITY PRICE_GAINERS");
        Assert.Equal("""{"exchangeSegment":"NSE_EQ","instrument":["EQUITY"],"category":"PRICE_GAINERS","limit":100,"universe":"FNO_STOCKS"}""",
            JsonSerializer.Serialize(DhanMoverQueries.Request(gainers, null, 500)));
    }

    [Fact]
    public void Every_query_asks_a_category_Dhan_allows_for_its_instrument()
    {
        // Dhan's annexure: price categories are for stocks; HIGHEST_OI for options; the rest for options and futures.
        foreach (var q in DhanMoverQueries.Default)
        {
            bool ok = q.Category switch
            {
                "PRICE_GAINERS" or "PRICE_LOSERS" => q.Instrument == "EQUITY",
                "HIGHEST_OI" => q.Instrument.StartsWith("OPT", StringComparison.Ordinal),
                _ => q.Instrument != "EQUITY",
            };
            Assert.True(ok, q.Name);
            Assert.Equal(q.Instrument == "EQUITY", q.Expiry == DhanMoverExpiry.None);
        }

        Assert.Equal(8, DhanMoverQueries.Default.Count);
    }

    [Fact]
    public async Task A_snapshot_asks_each_query_with_its_expiry_and_one_failure_costs_only_its_rows()
    {
        await using var db = Db();
        void Contract(string underlying, string type, string option, DateOnly expiry) => db.Instruments.Add(new Instrument
        {
            Symbol = $"NSE:{underlying}{expiry:yyMMdd}{type}{option}", Exchange = "NSE", InstrumentType = type, OptionType = option,
            Underlying = underlying, ExpiryDate = expiry,
        });
        Contract("RELIANCE", "FUT", "", new DateOnly(2026, 12, 29));
        Contract("RELIANCE", "FUT", "", new DateOnly(2027, 1, 26));
        Contract("RELIANCE", "OPT", "CE", new DateOnly(2026, 12, 29));
        Contract("NIFTY", "OPT", "PE", new DateOnly(2026, 12, 8));
        Contract("NIFTY", "OPT", "PE", new DateOnly(2026, 12, 1));   // expired
        Contract("NIFTY", "FUT", "", new DateOnly(2026, 12, 29));
        await db.SaveChangesAsync();

        var transport = new Transport(body => body.Contains("OI_LOSERS", StringComparison.Ordinal)
            ? (HttpStatusCode.BadRequest, """{"errorType":"Input_Exception","errorCode":"DH-905","errorMessage":"Missing required fields"}""")
            : (HttpStatusCode.OK, MoversAnswer));
        var recorder = new DhanMoversRecorder(Api(transport), db, NullLogger<DhanMoversRecorder>.Instance);
        var slot = Ist(Monday, 11, 0);

        var report = await recorder.RecordAsync(slot, 50);

        Assert.Equal(8, transport.Bodies.Count);
        Assert.Contains(transport.Bodies, b => b.Contains("\"FUTSTK\"", StringComparison.Ordinal) && b.Contains("\"expiry\":\"2026-12-29\"", StringComparison.Ordinal));
        Assert.Contains(transport.Bodies, b => b.Contains("\"OPTSTK\"", StringComparison.Ordinal) && b.Contains("\"expiry\":\"2026-12-29\"", StringComparison.Ordinal));
        Assert.Contains(transport.Bodies, b => b.Contains("\"OPTIDX\"", StringComparison.Ordinal) && b.Contains("\"expiry\":\"2026-12-08\"", StringComparison.Ordinal));
        Assert.All(transport.Bodies.Where(b => b.Contains("\"EQUITY\"", StringComparison.Ordinal)), b => Assert.DoesNotContain("expiry", b, StringComparison.Ordinal));
        Assert.Equal("FUTSTK OI_LOSERS", Assert.Single(report.Failures).Split(':')[0]);
        Assert.Equal(14, report.Rows);
        Assert.Equal(14, await db.DhanMarketMovers.CountAsync(m => m.SnapshotUtc == slot));
        Assert.True(await recorder.TakenAsync(slot));
        Assert.False(await recorder.TakenAsync(slot.AddMinutes(15)));
    }

    [Fact]
    public async Task A_query_whose_expiry_is_unknown_is_skipped_not_asked_without_one()
    {
        await using var db = Db();
        var transport = new Transport(_ => (HttpStatusCode.OK, MoversAnswer));
        var report = await new DhanMoversRecorder(Api(transport), db, NullLogger<DhanMoversRecorder>.Instance).RecordAsync(Ist(Monday, 11, 0), 50);

        Assert.Equal(2, transport.Bodies.Count);   // the two cash queries
        Assert.Equal(6, report.Failures.Count);
        Assert.All(report.Failures, f => Assert.Contains("expiry in the instrument table", f, StringComparison.Ordinal));
    }

    [Fact]
    public void Ira_gets_the_movers_as_one_compact_summary()
    {
        DhanMarketMover Row(string query, int rank, string symbol, decimal? change = null, decimal? oi = null, decimal? pcr = null, string display = "") => new()
        {
            Query = query, Rank = rank, TradingSymbol = symbol, DisplayName = display, ChangePercent = change, OpenInterestChangePercent = oi, PutCallRatio = pcr,
        };

        var rows = new List<DhanMarketMover>
        {
            Row("EQUITY PRICE_GAINERS", 1, "TATAMOTORS", 4.2m), Row("EQUITY PRICE_GAINERS", 2, "M&M", 3.1m),
            Row("EQUITY PRICE_LOSERS", 1, "INFY", -2.456m), Row("EQUITY PRICE_LOSERS", 2, "BAJAJ-AUTO", -1.5m),
            Row("FUTSTK OI_GAINERS", 1, "SBIN-Dec2026-FUT", oi: 12.3m), Row("FUTSTK OI_GAINERS", 2, "BAJAJ-AUTO-Dec2026-FUT", oi: 9m),
            Row("OPTIDX HIGHEST_OI", 1, "NIFTY-Dec2026-24500-CE", pcr: 1.12m, display: "NIFTY 24500 CE"),
        };

        Assert.Equal(
            "<b>Movers</b> · 11:00 IST (Dhan)\nGainers: TATAMOTORS +4.20%, M&amp;M +3.10%\nLosers: INFY -2.46%, BAJAJ-AUTO -1.50%\n"
            + "OI up, stock futures: SBIN +12.30%, BAJAJ-AUTO +9.00%\nIndex options: PCR 1.12; most OI: NIFTY 24500 CE",
            DhanMoversText.Summary(Ist(Monday, 11, 0), close: false, rows));
        Assert.StartsWith("<b>Movers at the close</b> · 15:45 IST", DhanMoversText.Summary(Ist(Monday, 15, 45), close: true, rows));
    }

    // ---------- when ----------

    [Theory]
    [InlineData(7, 59, false)]
    [InlineData(8, 0, true)]
    [InlineData(12, 0, true)]
    [InlineData(15, 59, true)]
    [InlineData(16, 0, false)]
    public void News_is_polled_often_and_told_from_08_00_to_16_00_on_a_trading_day(int h, int mi, bool inDay)
    {
        Assert.Equal(inDay, DhanAnalyticsSchedule.InDayWindow(Ist(Monday, h, mi), isTradingDay: true));
        Assert.False(DhanAnalyticsSchedule.InDayWindow(Ist(Monday, h, mi), isTradingDay: false));

        var settings = new DhanNewsSettings();
        Assert.Equal(TimeSpan.FromMinutes(inDay ? 5 : 30), DhanAnalyticsSchedule.NewsEvery(settings, inDay));
    }

    [Fact]
    public void A_news_poll_is_due_once_its_interval_has_passed()
    {
        var now = Ist(Monday, 10, 0);
        var every = TimeSpan.FromMinutes(5);
        Assert.True(DhanAnalyticsSchedule.NewsDue(now, null, every));
        Assert.False(DhanAnalyticsSchedule.NewsDue(now, now.AddMinutes(-4), every));
        Assert.True(DhanAnalyticsSchedule.NewsDue(now, now.AddSeconds(-297), every));   // a few seconds of timer slack
    }

    [Theory]
    [InlineData(9, 29, null)]           // before the first quarter hour after the open
    [InlineData(9, 30, "09:30")]
    [InlineData(9, 39, "09:30")]
    [InlineData(9, 40, null)]           // ten minutes late: that slot has passed
    [InlineData(13, 47, "13:45")]
    [InlineData(15, 45, "15:45")]       // the derivatives close from 7 Dec
    [InlineData(15, 52, "15:45")]
    [InlineData(16, 0, null)]
    public void Movers_are_taken_on_the_quarter_hours_of_the_session(int h, int mi, string? slot)
    {
        var open = Ist(Monday, 9, 15);
        var close = Ist(Monday, 15, 45);
        var due = DhanAnalyticsSchedule.MoversSlot(Ist(Monday, h, mi), open, close);
        Assert.Equal(slot, due is { } s ? IstTime.ToIst(s).ToString("HH:mm") : null);
    }

    [Theory]
    [InlineData(9, 30, 15, 45, false)]
    [InlineData(10, 0, 15, 45, true)]
    [InlineData(10, 15, 15, 45, false)]
    [InlineData(15, 0, 15, 45, true)]
    [InlineData(15, 30, 15, 45, false)]   // 7 Dec on: 15:30 is not the close any more
    [InlineData(15, 45, 15, 45, true)]    // the close
    [InlineData(15, 30, 15, 30, true)]    // before 7 Dec: 15:30 is
    public void Ira_hears_the_movers_hourly_and_at_the_close_only(int h, int mi, int closeH, int closeMi, bool told)
    {
        Assert.Equal(told, DhanAnalyticsSchedule.MoversToIra(Ist(Monday, h, mi), Ist(Monday, closeH, closeMi)));
    }

    [Fact]
    public void A_trading_day_has_at_most_seven_movers_summaries()
    {
        var open = Ist(Monday, 9, 15);
        var close = Ist(Monday, 15, 45);
        int told = 0;
        for (var t = open; t <= close; t += TimeSpan.FromMinutes(1))
        {
            if (DhanAnalyticsSchedule.MoversSlot(t, open, close) is { } slot && slot == t && DhanAnalyticsSchedule.MoversToIra(slot, close)) told++;
        }

        Assert.Equal(7, told);   // 10:00 to 15:00 on the hour, and 15:45
    }

    // ---------- registration ----------

    [Fact]
    public void The_recorders_resolve_from_the_registrations_and_are_off_by_default()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:TradingDb"] = "Host=localhost;Database=test;Username=test;Password=test",
                ["ConnectionStrings:Redis"] = "localhost:6379",
                ["DHAN_NEWS_ENABLED"] = "true",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();   // the API host adds it; the credentials provider behind DhanApiClient needs it
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        T Get<T>() where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

        Assert.NotNull(Get<DhanNewsRecorder>());
        Assert.NotNull(Get<DhanMoversRecorder>());
        Assert.NotNull(Get<DhanWatchedStocks>());
        Assert.NotNull(Get<DhanCasStore>());
        Assert.NotNull(Get<DhanCasUniverseBuilder>());
        Assert.Same(Get<DhanCasState>(), Get<DhanCasState>());

        var dhan = Get<IOptions<DhanSettings>>().Value;
        Assert.True(dhan.News.Enabled);                // DHAN_NEWS_ENABLED, the .env fallback
        Assert.False(dhan.Movers.Enabled);
        Assert.False(dhan.Cas.Enabled);
        Assert.True(dhan.Cas.SubscribeIndices);
        Assert.Equal((5, 30, 50), (dhan.News.SessionEveryMinutes, dhan.News.OffHoursEveryMinutes, dhan.Movers.Limit));
    }

    // ---------- plumbing ----------

    private static DhanApiClient Api(HttpMessageHandler transport) => new(
        Options.Create(new DhanSettings { AccessToken = "test-token" }), new Credentials(),
        RecapClockTests.Inert<IBrokerSessionStore>.Create(), new Factory(transport),
        new DhanRateGate(Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => TimeSpan.Zero)), NullLogger<DhanApiClient>.Instance);

    private sealed class Credentials : IBrokerCredentialsProvider
    {
        public Task<BrokerCredentials> GetAsync(string providerKey, long? brokerAccountId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new BrokerCredentials("1100000001", string.Empty, string.Empty, null, "test", null, null));

        public Task SaveAsync(string providerKey, string clientId, string secretKey, string redirectUri, string updatedBy,
            string? tradingPin = null, long? brokerAccountId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Transport(Func<string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            var (status, text) = answer(body);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
