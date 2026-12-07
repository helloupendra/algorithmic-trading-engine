using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.MutualFunds;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The nightly ranking's peer groups (8 Dec 2026): the canonical fund type, and for an index fund or ETF only the funds of
/// its kind that copy the same index. The names are AMFI's, as stored on 7 Dec 2026.
/// </summary>
public sealed class MutualFundPeersTests
{
    private const string IndexFunds = "Open Ended Schemes(Other Scheme - Index Funds)";
    private const string IndexFundsRenamed = "Open Ended Schemes(Index Funds - Equity Funds)";
    private const string DebtIndexFunds = "Open Ended Schemes(Index Funds - Debt Funds)";
    private const string EquityEtfs = "Open Ended Schemes(Exchange Traded Funds (ETFs) - Equity ETF)";

    [Theory]
    [InlineData("Open Ended Schemes(Debt Scheme - Short Duration Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Short Term Fund)", "short-duration")]
    [InlineData("Open Ended Schemes(Debt Scheme - Liquid Fund)", "Open Ended Schemes(Income/Debt Oriented Schemes - Liquid Fund)", "liquid")]
    [InlineData("Open Ended Schemes(Equity Scheme - Large Cap Fund)", "Open Ended Schemes(Equity Schemes - Large Cap Fund)", "large-cap")]
    public void Both_amfi_names_of_a_type_are_one_peer_group(string old, string renamed, string key)
    {
        var a = FundPeers.Of(old, "Some Fund");
        var b = FundPeers.Of(renamed, "Some Fund");
        Assert.Equal(key, a?.Key);
        Assert.Equal(key, b?.Key);
        Assert.Equal("type", a!.Basis);
        Assert.Equal(FundTypes.Find(key)!.Name, a.Name);
    }

    [Fact]
    public void Index_funds_are_peers_only_of_funds_that_copy_the_same_index()
    {
        string Key(string category, string name, string amc = "Some Mutual Fund") => FundPeers.Of(category, name, amc)!.Key;

        string nifty50 = Key(IndexFunds, "UTI Nifty 50 Index Fund - Direct Plan - Growth Option", "UTI Mutual Fund");
        Assert.Equal("index-fund:nifty 50", nifty50);
        Assert.Equal(nifty50, Key(IndexFundsRenamed, "Axis Nifty 50 Index Fund"));
        Assert.Equal(nifty50, Key(IndexFunds, "HDFC Index Fund-NIFTY 50 Plan"));
        Assert.Equal(nifty50, Key(IndexFunds, "HDFC NIFTY50 Index Fund"));
        Assert.Equal(nifty50, Key(IndexFunds, "Franklin India NSE Nifty 50 Index Fund"));
        Assert.Equal(nifty50, Key(IndexFunds, "SBI Nifty Index Fund"));
        Assert.Equal(nifty50, Key(IndexFunds, "Bandhan Nifty 50 Index Fund (formerly known as IDFC Nifty 50 Index Fund)"));

        Assert.Equal("index-fund:nifty next 50", Key(IndexFunds, "ICICI Prudential Nifty Next 50 Index Fund"));
        Assert.Equal("index-fund:nifty 50 equal weight", Key(IndexFunds, "DSP Nifty 50 Equal Weight Index Fund"));
        Assert.Equal("index-fund:nifty 500", Key(IndexFunds, "Axis Nifty 500 Index Fund"));
        Assert.Equal("index-fund:nifty midcap 150 momentum 50", Key(IndexFunds, "Edelweiss Nifty Midcap150 Momentum 50 Index Fund"));
        Assert.Equal("index-fund:nifty midcap 150 momentum 50", Key(IndexFunds, "Tata Nifty Midcap 150 Momentum 50 Index Fund"));

        // An ETF on the same index is another kind of fund: bought on the exchange, not from the fund house.
        Assert.Equal("etf:nifty 50", Key(EquityEtfs, "Nippon India ETF Nifty 50 BeES"));
        Assert.Equal("etf:nifty 50", Key(EquityEtfs, "Invesco India Nifty 50 Exchange Traded Fund"));
    }

    [Theory]
    [InlineData("HDFC Index Fund-S&P BSE SENSEX Plan", "bse sensex")]
    [InlineData("Axis BSE Sensex Index Fund", "bse sensex")]
    [InlineData("Some Sensex Index Fund", "bse sensex")]
    [InlineData("Motilal Oswal S&P 500 Index Fund", "s and p 500")]
    [InlineData("Navi NiftyIT Index Fund", "nifty it")]
    [InlineData("Axis Nifty IT Index Fund", "nifty it")]
    [InlineData("Edelweiss NIFTY Large Midcap 250 Index Fund", "nifty largemidcap 250")]
    [InlineData("HDFC NIFTY LargeMidcap 250 Index Fund", "nifty largemidcap 250")]
    [InlineData("Motilal Oswal Nifty Capital Market Index Fund", "nifty capital market")]
    [InlineData("Kotak Nifty Capital Markets Index Fund", "nifty capital market")]
    [InlineData("Aditya Birla Sun Life Crisil IBX Gilt April 2033 Index Fund", "crisil ibx gilt apr 2033")]
    [InlineData("Mirae Asset CRISIL IBX Gilt Index - April 2033 Index Fund", "crisil ibx gilt apr 2033")]
    [InlineData("PGIM India CRISIL IBX Gilt Index - Apr 2028 Fund", "crisil ibx gilt apr 2028")]
    [InlineData("Nippon India Nifty G-Sec Jun 2036 Maturity Index Fund", "nifty g sec jun 2036")]
    [InlineData("HDFC Nifty G-Sec Jun 2036 Index Fund", "nifty g sec jun 2036")]
    [InlineData("Aditya Birla Sun Life Crisil-IBX Financial Services 3 to 6 months Debt Index Fund", "crisil ibx financial services 3 6 months debt")]
    [InlineData("Axis CRISIL-IBX Financial Services 3-6 Months Debt Index Fund", "crisil ibx financial services 3 6 months debt")]
    [InlineData("Motilal Oswal Nifty500 Growth 50 ETF", "nifty 500 growth 50")]
    [InlineData("ANGEL ONE NIFTY 1D RATE LIQUID ETF - GROWTH", "nifty 1 d rate liquid")]
    [InlineData("ICICI Prudential Nifty 50 Index Fund - Direct Plan Cumulative Option", "nifty 50")]
    [InlineData("Sundaram Nifty 100 Equal Weight Fund (Formerly Known as Principal Nifty 100 Equal Weight Fund)", "nifty 100 equal weight")]
    public void The_index_is_read_from_the_name_however_the_fund_house_spells_it(string name, string index) =>
        Assert.Equal(index, FundPeers.TrackedIndex(name, "Some Mutual Fund"));

    [Fact]
    public void A_name_without_a_known_index_provider_is_read_after_the_fund_house_s_own_words() =>
        Assert.Equal("cpse", FundPeers.TrackedIndex("Nippon India CPSE ETF", "Nippon India Mutual Fund"));

    [Theory]
    [InlineData("nifty 50", "Nifty 50")]
    [InlineData("bse sensex", "BSE Sensex")]
    [InlineData("s and p 500", "S&P 500")]
    [InlineData("nifty 500 multicap 50 25 25", "Nifty 500 Multicap 50:25:25")]
    [InlineData("nifty sdl plus g sec jun 2028 30 70", "Nifty SDL Plus G-Sec Jun 2028 30:70")]
    [InlineData("nifty 200 momentum 30 plus 8 13 yr g sec 75 25", "Nifty 200 Momentum 30 Plus 8-13 yr G-Sec 75:25")]
    [InlineData("crisil ibx financial services 3 6 months debt", "CRISIL IBX Financial Services 3-6 Months Debt")]
    [InlineData("nifty 1 d rate liquid", "Nifty 1D Rate Liquid")]
    [InlineData("nifty reits and realty", "Nifty REITs & Realty")]
    public void The_index_is_named_as_it_is_written(string index, string title) =>
        Assert.Equal(title, FundPeers.IndexTitle(index));

    [Fact]
    public void The_report_names_the_group()
    {
        Assert.Equal("Index funds that track Nifty 50", FundPeers.Of(IndexFunds, "UTI Nifty 50 Index Fund")!.Name);
        Assert.Equal("ETFs that track BSE Sensex", FundPeers.Of(EquityEtfs, "SBI BSE Sensex ETF")!.Name);
        Assert.Equal("Index funds that track CRISIL IBX Gilt Apr 2028", FundPeers.Of(DebtIndexFunds, "BANDHAN CRISIL IBX GILT APRIL 2028 INDEX FUND")!.Name);
    }

    [Fact]
    public void Gold_and_silver_etfs_are_peers_by_their_type_and_schemes_outside_the_types_keep_amfi_s_category()
    {
        Assert.Equal("etf-gold", FundPeers.Of("Open Ended Schemes(Exchange Traded Funds (ETFs) - Gold ETF)", "SBI Gold ETF")!.Key);
        Assert.Equal("etf-silver", FundPeers.Of("Open Ended Schemes(Other Scheme - Other ETFs)", "Bandhan Silver ETF")!.Key);

        var closed = FundPeers.Of("Close Ended Schemes(Income/Debt Oriented Schemes - Fixed Term Plan)", "Some FMP Series 1")!;
        Assert.Equal(MutualFundCategories.Parse("Close Ended Schemes(Income/Debt Oriented Schemes - Fixed Term Plan)").PeerKey, closed.Key);
        Assert.Equal("category", closed.Basis);

        Assert.Null(FundPeers.Of("Open Ended Schemes(Income)", "Some Income Fund"));
    }

    [Fact]
    public async Task The_ranking_places_an_index_fund_among_funds_that_copy_the_same_index_only()
    {
        await using var db = MutualFundReportJobsTests.Db();
        var asOf = new DateOnly(2026, 10, 30);
        var yearAgo = new DateOnly(2025, 10, 30);
        void Scheme(int code, string name, string category, decimal then)
        {
            db.MutualFundSchemes.Add(new MutualFundScheme
            {
                SchemeCode = code, SchemeName = name, Amc = "Some Mutual Fund", Plan = "direct", Option = "growth", Category = category,
                FirstNavDate = new DateOnly(2020, 1, 1), LastNavDate = asOf, IsActive = true,
            });
            db.MutualFundNavs.Add(new MutualFundNav { SchemeCode = code, Date = yearAgo, Nav = then });
            db.MutualFundNavs.Add(new MutualFundNav { SchemeCode = code, Date = asOf, Nav = 100m });
        }

        Scheme(1, "UTI Nifty 50 Index Fund - Direct Plan", IndexFunds, 90m);
        Scheme(2, "Axis Nifty 50 Index Fund - Direct Plan", IndexFundsRenamed, 91m);
        Scheme(3, "Motilal Oswal Nifty Smallcap 250 Index Fund - Direct Plan", IndexFunds, 60m);   // a faster index: not a peer
        Scheme(4, "ICICI Prudential Nifty Next 50 Index Fund - Direct Plan", IndexFunds, 80m);
        Scheme(5, "Some Short Duration Fund - Direct Plan", "Open Ended Schemes(Debt Scheme - Short Duration Fund)", 93m);
        Scheme(6, "Other Short Term Fund - Direct Plan", "Open Ended Schemes(Income/Debt Oriented Schemes - Short Term Fund)", 92m);
        await db.SaveChangesAsync();

        var rows = await new MutualFundStatsJob(db, NullLogger<MutualFundStatsJob>.Instance).ComputeAsync(asOf, DateTime.UtcNow, default);
        (int?, int?) Place(int code) => rows.Single(r => r.SchemeCode == code) is var r ? (r.Rank1y, r.Peers1y) : default;

        Assert.Equal((1, 2), Place(1));
        Assert.Equal((2, 2), Place(2));
        Assert.Equal((1, 1), Place(3));
        Assert.Equal((1, 1), Place(4));
        Assert.Equal("index-fund:nifty 50", rows.Single(r => r.SchemeCode == 1).PeerKey);
        // Both of AMFI's names for short duration rank as one type.
        Assert.Equal((2, 2), Place(5));
        Assert.Equal((1, 2), Place(6));
        Assert.Equal("short-duration", rows.Single(r => r.SchemeCode == 5).PeerKey);
    }
}
