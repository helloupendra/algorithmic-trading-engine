using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using Leg = AlgoTrading.Infrastructure.Services.ChainMetrics.ChainMinuteCalculator.Leg;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The pricing under the chain metrics: Black-76 against published values and
/// its own identities, the forward read by put-call parity, the expiry clock,
/// and one real minute of NIFTY's chain where the vendor's call and put IVs
/// disagree and ours must not.
/// </summary>
public class ChainMetricsMathTests
{
    // ------------------------------------------------------------- the normal distribution

    [Theory]
    [InlineData(0.0, 0.5)]
    [InlineData(1.96, 0.9750021048517795)]
    [InlineData(-1.0, 0.15865525393145707)]
    [InlineData(3.0, 0.9986501019683699)]
    [InlineData(-6.0, 9.865876450376946e-10)]
    public void The_normal_distribution_matches_its_tables_to_many_places(double x, double expected)
    {
        Assert.Equal(expected, Black76.NormalCdf(x), 12);
    }

    // ------------------------------------------------------------- Black-76

    [Fact]
    public void Black76_prices_Haugs_worked_example()
    {
        // Haug, The Complete Guide to Option Pricing Formulas, Black-76: a future
        // at 19, strike 19, nine months, 10% rate, 28% volatility: 1.7011 each side.
        Assert.Equal(1.7011, Black76.Price(true, 19, 19, 0.75, 0.28, 0.10), 4);
        Assert.Equal(1.7011, Black76.Price(false, 19, 19, 0.75, 0.28, 0.10), 4);
    }

    [Theory]
    [InlineData(25_779.4, 25_800.0, 1.1 / 365, 0.0)]
    [InlineData(25_779.4, 25_000.0, 8.0 / 365, 0.065)]
    [InlineData(100.0, 120.0, 0.5, 0.05)]
    public void A_call_minus_a_put_is_the_discounted_forward_minus_the_strike(double f, double k, double t, double r)
    {
        double call = Black76.Price(true, f, k, t, 0.17, r);
        double put = Black76.Price(false, f, k, t, 0.17, r);

        Assert.Equal(Math.Exp(-r * t) * (f - k), call - put, 8);
    }

    [Theory]
    [InlineData(true, 25_779.4, 25_800.0, 1.1 / 365, 0.164)]
    [InlineData(false, 25_779.4, 25_800.0, 1.1 / 365, 0.164)]
    [InlineData(true, 25_830.7, 26_500.0, 8.1 / 365, 0.13)]
    [InlineData(false, 25_830.7, 24_500.0, 8.1 / 365, 0.21)]
    [InlineData(true, 25_894.2, 25_900.0, 22.1 / 365, 0.138)]
    [InlineData(false, 59_000.0, 58_000.0, 0.2 / 365, 0.25)]
    public void The_solver_returns_the_volatility_a_price_was_made_with(bool isCall, double f, double k, double t, double sigma)
    {
        double price = Black76.Price(isCall, f, k, t, sigma);

        var solved = Black76.ImpliedVolatility(isCall, price, f, k, t);

        Assert.NotNull(solved);
        Assert.Equal(sigma, solved!.Value, 9);
    }

    [Fact]
    public void A_price_with_no_time_value_has_no_implied_volatility()
    {
        // The 25,000 call with the forward at 25,779.40 is worth 779.40 on
        // intrinsic value alone; a trade at 779 says nothing about volatility.
        Assert.Null(Black76.ImpliedVolatility(true, 779.0, 25_779.4, 25_000, 1.0 / 365));
        Assert.Null(Black76.ImpliedVolatility(true, 0.0, 25_779.4, 26_000, 1.0 / 365));
        Assert.Null(Black76.ImpliedVolatility(true, 50.0, 25_779.4, 25_800, 0.0));
        // Above anything it could ever be worth.
        Assert.Null(Black76.ImpliedVolatility(true, 26_000.0, 25_779.4, 25_800, 1.0 / 365));
    }

    [Fact]
    public void The_greeks_are_the_slopes_of_the_price()
    {
        double f = 25_830.73, k = 25_800, t = 8.1 / 365, sigma = 0.1466;
        var g = Black76.Evaluate(true, f, k, t, sigma)!.Value;

        double h = 0.5;
        double delta = (Black76.Price(true, f + h, k, t, sigma) - Black76.Price(true, f - h, k, t, sigma)) / (2 * h);
        double gamma = (Black76.Price(true, f + h, k, t, sigma) - 2 * g.Price + Black76.Price(true, f - h, k, t, sigma)) / (h * h);
        double vega = Black76.Price(true, f, k, t, sigma + 0.005) - Black76.Price(true, f, k, t, sigma - 0.005);
        double oneDay = 1.0 / 365;
        // Central, as the others: a thousandth of a day either side, scaled to a day.
        double theta = (Black76.Price(true, f, k, t - oneDay / 1000, sigma) - Black76.Price(true, f, k, t + oneDay / 1000, sigma)) * 500;

        Assert.Equal(delta, g.Delta, 6);
        Assert.Equal(gamma, g.Gamma, 7);
        Assert.Equal(vega, g.VegaPerVolPoint, 4);
        Assert.Equal(theta, g.ThetaPerDay, 3);
    }

    [Fact]
    public void Greeks_on_the_forward_match_the_values_the_research_report_quotes()
    {
        // The 15 Dec 25,800 call at 12:56 IST on 7 Dec 2026: forward 25,830.73,
        // our IV 14.66%, 8.1 days. The report quotes theta -13.86 a day and
        // gamma about 0.0007 on the forward.
        double t = (new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc) - new DateTime(2026, 12, 7, 7, 25, 54, DateTimeKind.Utc)).TotalDays / 365;
        var g = Black76.Evaluate(true, 25_830.73, 25_800, t, 0.1466)!.Value;

        Assert.Equal(-13.86, g.ThetaPerDay, 1);
        Assert.Equal(0.0007, g.Gamma, 4);
        Assert.InRange(g.Delta, 0.52, 0.54);
    }

    // ------------------------------------------------------------- the forward

    [Fact]
    public void The_forward_is_the_median_of_strike_plus_call_minus_put_near_the_money()
    {
        var reading = ChainForward.Read(
            [
                new(25_650m, 175.275m, 45.95m, 175.05m, 46.05m),
                new(25_700m, 140.175m, 60.75m, 140m, 60.65m),
                new(25_750m, 109.10m, 79.65m, 109.15m, 79.85m),
                new(25_800m, 82.75m, 103.425m, 82.85m, 103.30m),
                new(25_850m, 61.05m, 131.875m, 61.10m, 132.0m),
                new(25_900m, 44.175m, 164.75m, 44.30m, 164.45m),
                // Far from the money: not read, however it is priced.
                new(24_000m, 1_900m, 1m, 1_900m, 1m),
            ],
            25_766.10m);

        Assert.Equal(ChainForward.ParityMid, reading.Basis);
        Assert.Equal(6, reading.Strikes);
        Assert.Equal(25_779.375m, reading.Forward);
    }

    [Fact]
    public void Without_quotes_the_forward_comes_from_last_trades_and_without_pairs_it_is_the_spot()
    {
        var lastOnly = ChainForward.Read(
            [new(25_750m, null, null, 109.15m, 79.85m), new(25_800m, null, null, 82.85m, 103.30m)],
            25_766.10m);
        Assert.Equal(ChainForward.ParityLastTrade, lastOnly.Basis);
        Assert.Equal((25_779.30m + 25_779.55m) / 2m, lastOnly.Forward);

        var none = ChainForward.Read([new(25_750m, 109m, null, 109m, null)], 25_766.10m);
        Assert.Equal(ChainForward.Spot, none.Basis);
        Assert.Equal(25_766.10m, none.Forward);
    }

    [Fact]
    public void A_pair_that_puts_the_forward_far_from_the_spot_is_a_stale_print_and_is_left_out()
    {
        var reading = ChainForward.Read(
            [
                new(25_750m, 109.10m, 79.65m, null, null),
                new(25_800m, 82.75m, 103.425m, null, null),
                new(25_850m, 2_000m, 1m, null, null),
            ],
            25_766.10m);

        Assert.Equal(2, reading.Strikes);
        Assert.Equal((25_779.45m + 25_779.325m) / 2m, reading.Forward);
    }

    // ------------------------------------------------------------- the clock

    [Fact]
    public void An_index_option_runs_to_1530_IST_on_its_expiry_day_even_after_the_derivatives_close_moved_to_1545()
    {
        Assert.Equal(new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc), ExpiryClock.ExpiryUtc(new DateOnly(2026, 12, 8), indexOption: true));
        // A stock option trades to the segment's close on its expiry day.
        Assert.Equal(new DateTime(2026, 12, 29, 10, 15, 0, DateTimeKind.Utc), ExpiryClock.ExpiryUtc(new DateOnly(2026, 12, 29), indexOption: false));
        Assert.Equal(new DateTime(2026, 11, 24, 10, 0, 0, DateTimeKind.Utc), ExpiryClock.ExpiryUtc(new DateOnly(2026, 11, 24), indexOption: false));

        double days = ExpiryClock.YearsToExpiry(new DateOnly(2026, 12, 8), true, new DateTime(2026, 12, 7, 7, 29, 29, DateTimeKind.Utc)) * 365;
        Assert.Equal(1.1045, days, 4);
    }

    // ------------------------------------------------------------- one real minute

    private static readonly DateTime NiftyCapture = new(2026, 12, 7, 7, 29, 29, DateTimeKind.Utc);

    /// <summary>
    /// NIFTY's 8 Dec 2026 expiry as the recorder captured it at 12:59:29 IST on
    /// 7 Dec (option_chain_snapshots): LTP, bid, ask, OI, OI at the previous
    /// close and Dhan's IV, for the strikes 25,600 to 26,000.
    /// </summary>
    internal static List<Leg> NiftyLegs() =>
    [
        L(25_600, true, 214.25m, 213.55m, 214.15m, 3_148_795, 16.661864m),
        L(25_600, false, 34.65m, 34.6m, 34.65m, 14_758_120, 15.883148m),
        L(25_650, true, 175.05m, 175.05m, 175.5m, 2_400_840, 16.318979m),
        L(25_650, false, 46.05m, 45.9m, 46.0m, 9_438_975, 15.355258m),
        L(25_700, true, 140.0m, 140.0m, 140.35m, 12_410_320, 15.865036m),
        L(25_700, false, 60.65m, 60.65m, 60.85m, 22_334_780, 14.944336m),
        L(25_750, true, 109.15m, 108.95m, 109.25m, 14_291_355, 15.534976m),
        L(25_750, false, 79.85m, 79.55m, 79.75m, 14_970_995, 14.664221m),
        L(25_800, true, 82.85m, 82.65m, 82.85m, 24_843_845, 15.275779m),
        L(25_800, false, 103.3m, 103.3m, 103.55m, 12_993_305, 14.407908m),
        L(25_850, true, 61.1m, 60.95m, 61.15m, 10_182_640, 15.009211m),
        L(25_850, false, 132.0m, 131.7m, 132.05m, 2_677_805, 14.416856m),
        L(25_900, true, 44.3m, 44.1m, 44.25m, 14_466_075, 15.086947m),
        L(25_900, false, 164.45m, 164.55m, 164.95m, 3_251_300, 13.987351m),
        L(25_950, true, 31.2m, 31.2m, 31.3m, 6_800_040, 14.972839m),
        L(25_950, false, 201.8m, 201.85m, 202.35m, 773_630, 14.231167m),
        L(26_000, true, 22.0m, 22.0m, 22.05m, 23_962_380, 15.230597m),
        L(26_000, false, 242.25m, 242.25m, 242.9m, 2_579_330, 13.830412m),
    ];

    private static Leg L(decimal strike, bool call, decimal ltp, decimal bid, decimal ask, long oi, decimal vendorIv)
        => new(strike, call, ltp, bid, ask, oi, oi - 1_000_000, 100_000, vendorIv);

    [Fact]
    public void On_the_forward_the_call_and_the_put_at_one_strike_agree_where_the_vendors_do_not()
    {
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, "dhan", NiftyLegs()));

        Assert.Equal(ChainForward.ParityMid, row.ForwardBasis);
        Assert.InRange(row.Forward, 25_779.3m, 25_779.5m);

        // The research report's Table 2: Black-76 on the parity forward, mids.
        AssertIv(row, 25_700, 16.86f, 16.86f);
        AssertIv(row, 25_750, 16.56f, 16.56f);
        AssertIv(row, 25_800, 16.37f, 16.39f);
        AssertIv(row, 25_850, 16.25f, 16.30f);

        // The vendor's pair at 25,800 is 0.87 apart; ours under 0.05.
        int at = Array.IndexOf(row.Strikes, 25_800d);
        Assert.True(Math.Abs(row.CallVendorIv[at]!.Value - row.PutVendorIv[at]!.Value) > 0.8f);
        Assert.True(Math.Abs(row.CallIv[at]!.Value - row.PutIv[at]!.Value) < 0.05f);
    }

    private static void AssertIv(OptionChainMinute row, double strike, float call, float put)
    {
        int i = Array.IndexOf(row.Strikes, strike);
        Assert.InRange(row.CallIv[i]!.Value, call - 0.03f, call + 0.03f);
        Assert.InRange(row.PutIv[i]!.Value, put - 0.03f, put + 0.03f);
    }

    [Fact]
    public void The_minute_reads_the_money_off_the_forward_and_the_band_straddle_off_the_spot()
    {
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, "dhan", NiftyLegs()));

        Assert.Equal(new DateTime(2026, 12, 7, 7, 29, 0, DateTimeKind.Utc), row.MinuteUtc);
        // The forward (25,779.4) is nearest 25,800; the spot (25,766.1) nearest 25,750.
        Assert.Equal(25_800m, row.AtmStrike);
        Assert.Equal(25_750m, row.SpotAtmStrike);
        Assert.Equal((82.65m + 82.85m) / 2m + (103.3m + 103.55m) / 2m, row.StraddlePrice);
        Assert.Equal("mid", row.StraddleBasis);
        Assert.Equal(109.15m + 79.85m, row.SpotStraddleLtp);
        Assert.InRange(row.AtmIv!.Value, 16.36f, 16.40f);
        Assert.Equal((15.275779f + 14.407908f) / 2f, row.VendorAtmIv!.Value, 4);
        Assert.Equal(1.1045, row.YearsToExpiry * 365, 4);
    }

    [Fact]
    public void The_greeks_of_both_sides_come_from_the_strikes_one_iv()
    {
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, "dhan", NiftyLegs()));

        int i = Array.IndexOf(row.Strikes, 25_700d);
        // Below the forward the put is out of the money: its IV is the strike's.
        Assert.Equal(row.PutIv[i], row.Iv[i]);
        Assert.Equal(row.CallDelta[i]!.Value - 1f, row.PutDelta[i]!.Value, 5);
        Assert.True(row.Gamma[i] > 0 && row.Vega[i] > 0 && row.Theta[i] < 0);

        int j = Array.IndexOf(row.Strikes, 25_900d);
        Assert.Equal(row.CallIv[j], row.Iv[j]);
    }

    [Fact]
    public void Totals_and_ratios_cover_the_whole_capture()
    {
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, "dhan", NiftyLegs()));

        long calls = NiftyLegs().Where(l => l.IsCall).Sum(l => l.OpenInterest!.Value);
        long puts = NiftyLegs().Where(l => !l.IsCall).Sum(l => l.OpenInterest!.Value);
        Assert.Equal(calls, row.TotalCallOi);
        Assert.Equal(puts, row.TotalPutOi);
        Assert.Equal(9 * 1_000_000L, row.TotalCallOiChange);
        Assert.Equal((float)puts / calls, row.Pcr!.Value, 5);
        // Heaviest call at or above the spot, heaviest put at or below it.
        Assert.Equal(25_800m, row.CallWall);
        Assert.Equal(24_843_845L, row.CallWallOi);
        Assert.Equal(25_700m, row.PutWall);
        Assert.Equal(9, row.StrikeCount);
        Assert.Equal(9, row.PricedStrikeCount);
    }

    [Fact]
    public void A_minute_from_the_option_history_leaves_the_chain_wide_numbers_unanswered()
    {
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture(
            "NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, OptionChainMinute.HistorySource,
            NiftyLegs().Select(l => l with { BidPrice = null, AskPrice = null }).ToList(), WholeChain: false));

        Assert.Equal(ChainForward.ParityLastTrade, row.ForwardBasis);
        Assert.Null(row.TotalCallOi);
        Assert.Null(row.Pcr);
        Assert.Null(row.MaxPain);
        Assert.Null(row.CallWall);
        Assert.Equal("ltp", row.StraddleBasis);
        Assert.NotNull(row.AtmIv);
    }

    [Fact]
    public void After_the_contract_stops_nothing_is_priced_but_the_open_interest_is_kept()
    {
        var after = new DateTime(2026, 12, 8, 10, 5, 0, DateTimeKind.Utc);
        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), after, 25_766.10m, "dhan", NiftyLegs()));

        Assert.True(row.YearsToExpiry < 0);
        Assert.Null(row.AtmIv);
        Assert.All(row.CallIv, iv => Assert.Null(iv));
        Assert.Equal(0, row.PricedStrikeCount);
        Assert.NotNull(row.TotalCallOi);
    }

    [Fact]
    public void Strikes_far_from_the_forward_are_counted_but_not_kept_per_strike()
    {
        var legs = NiftyLegs();
        legs.Add(new Leg(18_550m, true, 7_200m, null, null, 5_000, 5_000, 0, null));
        legs.Add(new Leg(31_400m, false, 5_600m, null, null, 7_000, 7_000, 0, null));

        var row = ChainMinuteCalculator.Compute(new ChainMinuteCalculator.Capture("NIFTY", new DateOnly(2026, 12, 8), NiftyCapture, 25_766.10m, "dhan", legs));

        Assert.Equal(11, row.StrikeCount);
        Assert.DoesNotContain(18_550d, row.Strikes);
        Assert.DoesNotContain(31_400d, row.Strikes);
        Assert.Equal(NiftyLegs().Where(l => l.IsCall).Sum(l => l.OpenInterest!.Value) + 5_000, row.TotalCallOi);
    }
}
