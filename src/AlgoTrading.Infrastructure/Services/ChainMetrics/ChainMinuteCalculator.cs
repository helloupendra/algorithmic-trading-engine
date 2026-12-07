using AlgoTrading.Domain.Entities;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Turns one capture of one expiry's chain into its <see cref="OptionChainMinute"/>:
/// the forward, our IV and greeks per strike, the ATM straddle and the chain-wide
/// numbers. Pure, so it is pinned by tables of prices rather than a database.
/// </summary>
public static class ChainMinuteCalculator
{
    /// <summary>
    /// The rate the pricing discounts at: none. The forward comes from the
    /// undiscounted <c>call - put</c>, so a price discounted at any other rate
    /// would put the two on different footings; on the options recorded (a month
    /// at most) the discount factor is within 0.5% of one.
    /// </summary>
    public const double DiscountRate = 0.0;

    /// <summary>Strikes further than this from the forward are counted in the totals but not stored per strike.</summary>
    public const decimal StrikeWindow = 0.06m;

    /// <summary>The delta the skew reads each side at.</summary>
    public const double SkewDelta = 0.25;

    /// <summary>A side whose nearest delta is further than this from <see cref="SkewDelta"/> has no reading.</summary>
    public const double SkewDeltaReach = 0.1;

    /// <summary>One side of one strike in a capture.</summary>
    public readonly record struct Leg(
        decimal Strike,
        bool IsCall,
        decimal? LastTradedPrice,
        decimal? BidPrice,
        decimal? AskPrice,
        long? OpenInterest,
        long? OpenInterestBaseline,
        long? Volume,
        decimal? VendorIvPercent);

    /// <summary>
    /// One capture: every leg recorded at one moment for one expiry.
    /// <paramref name="WholeChain"/> is false for a window around the money (the
    /// option history), which leaves the chain-wide totals unanswered.
    /// </summary>
    public sealed record Capture(
        string Underlying,
        DateOnly ExpiryDate,
        DateTime CapturedUtc,
        decimal SpotPrice,
        string Source,
        IReadOnlyList<Leg> Legs,
        bool WholeChain = true);

    public static OptionChainMinute Compute(Capture capture)
    {
        var capturedUtc = DateTime.SpecifyKind(capture.CapturedUtc, DateTimeKind.Utc);
        bool index = UnderlyingCatalog.IsIndex(capture.Underlying);
        double years = ExpiryClock.YearsToExpiry(capture.ExpiryDate, index, capturedUtc);

        var strikes = capture.Legs
            .GroupBy(l => l.Strike)
            .OrderBy(g => g.Key)
            .Select(g => new StrikeLegs(g.Key, g.FirstOrDefault(l => l.IsCall), g.FirstOrDefault(l => !l.IsCall)))
            .ToList();

        decimal spot = capture.SpotPrice;
        var forward = ChainForward.Read(
            strikes.Select(s => new ChainForward.StrikePrices(
                s.Strike,
                Mid(s.Call), Mid(s.Put),
                Positive(s.Call?.LastTradedPrice), Positive(s.Put?.LastTradedPrice))).ToList(),
            spot);

        var row = new OptionChainMinute
        {
            Underlying = capture.Underlying.Trim().ToUpperInvariant(),
            ExpiryDate = capture.ExpiryDate,
            MinuteUtc = MinuteOf(capturedUtc),
            CapturedUtc = capturedUtc,
            Source = capture.Source,
            SpotPrice = spot,
            Forward = forward.Forward,
            ForwardBasis = forward.Basis,
            ForwardStrikes = (short)forward.Strikes,
            YearsToExpiry = years,
            StrikeCount = (short)Math.Min(short.MaxValue, strikes.Count),
        };

        // Per strike, near the forward.
        double f = (double)forward.Forward;
        decimal low = forward.Forward * (1m - StrikeWindow), high = forward.Forward * (1m + StrikeWindow);
        var near = strikes.Where(s => s.Strike >= low && s.Strike <= high).ToList();
        int n = near.Count;
        row.Strikes = new double[n];
        row.CallPrice = new float?[n]; row.PutPrice = new float?[n];
        row.CallIv = new float?[n]; row.PutIv = new float?[n]; row.Iv = new float?[n];
        row.CallDelta = new float?[n]; row.PutDelta = new float?[n];
        row.Gamma = new float?[n]; row.Vega = new float?[n]; row.Theta = new float?[n];
        row.CallVendorIv = new float?[n]; row.PutVendorIv = new float?[n];
        row.CallOi = new long?[n]; row.PutOi = new long?[n];
        row.CallOiChange = new long?[n]; row.PutOiChange = new long?[n];

        short priced = 0;
        for (int i = 0; i < n; i++)
        {
            var s = near[i];
            double k = (double)s.Strike;
            row.Strikes[i] = k;

            decimal? callPrice = Price(s.Call), putPrice = Price(s.Put);
            row.CallPrice[i] = (float?)callPrice;
            row.PutPrice[i] = (float?)putPrice;
            double? callIv = callPrice is { } cp ? Black76.ImpliedVolatility(true, (double)cp, f, k, years, DiscountRate) : null;
            double? putIv = putPrice is { } pp ? Black76.ImpliedVolatility(false, (double)pp, f, k, years, DiscountRate) : null;
            row.CallIv[i] = Percent(callIv);
            row.PutIv[i] = Percent(putIv);

            // The out-of-the-money side is the one whose price is all time
            // value, and the tighter quote; the in-the-money side's IV rides on
            // a premium mostly made of intrinsic value.
            double? strikeIv = k < f ? putIv ?? callIv : callIv ?? putIv;
            row.Iv[i] = Percent(strikeIv);
            if (strikeIv is { } sigma && Black76.Evaluate(true, f, k, years, sigma, DiscountRate) is { } g)
            {
                priced++;
                row.CallDelta[i] = (float)g.Delta;
                row.PutDelta[i] = (float)(g.Delta - Math.Exp(-DiscountRate * years));
                row.Gamma[i] = (float)g.Gamma;
                row.Vega[i] = (float)g.VegaPerVolPoint;
                row.Theta[i] = (float)g.ThetaPerDay;
            }

            row.CallVendorIv[i] = (float?)s.Call?.VendorIvPercent;
            row.PutVendorIv[i] = (float?)s.Put?.VendorIvPercent;
            row.CallOi[i] = s.Call?.OpenInterest;
            row.PutOi[i] = s.Put?.OpenInterest;
            row.CallOiChange[i] = Change(s.Call);
            row.PutOiChange[i] = Change(s.Put);
        }
        row.PricedStrikeCount = priced;

        // The money: the strike nearest the forward, the lower on a tie.
        var allStrikes = strikes.Select(s => s.Strike).ToList();
        row.AtmStrike = OptionChainAnalytics.AtTheMoney(allStrikes, forward.Forward);
        if (row.AtmStrike is { } atm)
        {
            var at = strikes.First(s => s.Strike == atm);
            int idx = Array.IndexOf(row.Strikes, (double)atm);
            float? callAtm = idx >= 0 ? row.CallIv[idx] : null;
            float? putAtm = idx >= 0 ? row.PutIv[idx] : null;
            row.AtmCallIv = callAtm;
            row.AtmPutIv = putAtm;
            row.AtmIv = MeanOfPresent(callAtm, putAtm);
            row.VendorAtmIv = MeanOfPresent((float?)at.Call?.VendorIvPercent, (float?)at.Put?.VendorIvPercent);

            var (callPrice, callBasis) = at.Call is { } c ? AtmStraddle.LegPrice(c.LastTradedPrice, c.BidPrice, c.AskPrice) : (null, null);
            var (putPrice, putBasis) = at.Put is { } p ? AtmStraddle.LegPrice(p.LastTradedPrice, p.BidPrice, p.AskPrice) : (null, null);
            if (callPrice is not null && putPrice is not null)
            {
                row.StraddlePrice = callPrice + putPrice;
                row.StraddleBasis = callBasis == putBasis ? callBasis : "mixed";
            }
        }

        row.SpotAtmStrike = spot > 0 ? OptionChainAnalytics.AtTheMoney(allStrikes, spot) : null;
        if (row.SpotAtmStrike is { } spotAtm)
        {
            var at = strikes.First(s => s.Strike == spotAtm);
            if (Positive(at.Call?.LastTradedPrice) is { } c && Positive(at.Put?.LastTradedPrice) is { } p)
                row.SpotStraddleLtp = c + p;
        }

        row.Skew25 = Skew(row);

        if (capture.WholeChain) Summarise(row, strikes, spot);
        return row;
    }

    /// <summary>Totals, ratios, max pain and the walls, over every strike of the capture.</summary>
    private static void Summarise(OptionChainMinute row, IReadOnlyList<StrikeLegs> strikes, decimal spot)
    {
        long callOi = 0, putOi = 0, callChange = 0, putChange = 0, callVolume = 0, putVolume = 0;
        foreach (var s in strikes)
        {
            callOi += s.Call?.OpenInterest ?? 0;
            putOi += s.Put?.OpenInterest ?? 0;
            callChange += Change(s.Call) ?? 0;
            putChange += Change(s.Put) ?? 0;
            callVolume += s.Call?.Volume ?? 0;
            putVolume += s.Put?.Volume ?? 0;
        }

        row.TotalCallOi = callOi;
        row.TotalPutOi = putOi;
        row.TotalCallOiChange = callChange;
        row.TotalPutOiChange = putChange;
        row.TotalCallVolume = callVolume;
        row.TotalPutVolume = putVolume;
        row.Pcr = (float?)OptionChainAnalytics.PutCallRatio(putOi, callOi);
        row.PcrVolume = callVolume > 0 ? (float)putVolume / callVolume : null;

        var interests = strikes
            .Select(s => new OptionChainAnalytics.StrikeInterest(s.Strike, s.Call?.OpenInterest ?? 0, s.Put?.OpenInterest ?? 0))
            .ToList();
        row.MaxPain = OptionChainAnalytics.MaxPain(interests);
        if (spot > 0)
        {
            row.CallWall = OptionChainAnalytics.HeaviestStrike(interests, "CE", spot);
            row.PutWall = OptionChainAnalytics.HeaviestStrike(interests, "PE", spot);
            row.CallWallOi = row.CallWall is { } cw ? interests.First(x => x.Strike == cw).CallOpenInterest : null;
            row.PutWallOi = row.PutWall is { } pw ? interests.First(x => x.Strike == pw).PutOpenInterest : null;
        }
    }

    /// <summary>
    /// IV of the put whose delta is nearest -0.25 minus IV of the call nearest
    /// +0.25: how much dearer the downside is than the upside, in vol points.
    /// </summary>
    private static float? Skew(OptionChainMinute row)
    {
        int put = -1, call = -1;
        double bestPut = double.MaxValue, bestCall = double.MaxValue;
        for (int i = 0; i < row.Strikes.Length; i++)
        {
            if (row.Iv[i] is null) continue;
            if (row.PutDelta[i] is { } pd && Math.Abs(pd + SkewDelta) < bestPut) { bestPut = Math.Abs(pd + SkewDelta); put = i; }
            if (row.CallDelta[i] is { } cd && Math.Abs(cd - SkewDelta) < bestCall) { bestCall = Math.Abs(cd - SkewDelta); call = i; }
        }
        if (put < 0 || call < 0 || bestPut > SkewDeltaReach || bestCall > SkewDeltaReach) return null;
        return row.Iv[put] - row.Iv[call];
    }

    private sealed record StrikeLegs(decimal Strike, Leg? Call, Leg? Put);

    /// <summary>The price an IV is solved from: the mid when quoted and not crossed, else the last trade.</summary>
    private static decimal? Price(Leg? leg) => leg is { } l ? AtmStraddle.LegPrice(l.LastTradedPrice, l.BidPrice, l.AskPrice).Price : null;

    private static decimal? Mid(Leg? leg)
        => leg is { BidPrice: > 0m, AskPrice: > 0m } l && l.AskPrice >= l.BidPrice ? (l.BidPrice!.Value + l.AskPrice!.Value) / 2m : null;

    private static decimal? Positive(decimal? value) => value is > 0m ? value : null;

    private static long? Change(Leg? leg)
        => leg is { OpenInterest: { } oi, OpenInterestBaseline: { } baseline } ? oi - baseline : null;

    private static float? Percent(double? fraction) => fraction is { } v ? (float)(v * 100.0) : null;

    private static float? MeanOfPresent(float? a, float? b)
        => a is { } x && b is { } y ? (x + y) / 2f : a ?? b;

    public static DateTime MinuteOf(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
}
