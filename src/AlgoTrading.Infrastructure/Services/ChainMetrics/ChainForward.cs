namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The forward an expiry's options are priced on, read from the options
/// themselves by put-call parity.
/// </summary>
/// <remarks>
/// <para>
/// For a European option, <c>call - put = e^(-rT) (F - K)</c> at every strike, so
/// <c>F = K + call - put</c> up to the discount factor. Read at the strikes
/// nearest the money, where both sides trade, this is the price the market is
/// actually using: it carries the interest and the dividends to expiry without
/// anyone having to guess either. At 12:59 IST on 7 Dec 2026 it was 13 points
/// above NIFTY for the next day's expiry and 127 points above for the monthly.
/// </para>
/// <para>
/// From 7 Dec 2026 it is also what keeps an IV honest from 15:30 to 15:45: the
/// index stops at the cash close and then jumps to the closing auction's prices,
/// while the options trade on. A spot-based IV followed that jump (the vendor's
/// IV for the 25,800 call fell from 17.6% to 6.9% in one minute); the parity
/// forward stayed within a few points.
/// </para>
/// <para>
/// The discount factor is left out (r = 0 here and in the pricing, see
/// <see cref="ChainMinuteCalculator.DiscountRate"/>), so the forward and the
/// price are on one undiscounted footing. Over a month at 6.5% that moves an
/// IV by under half a percent of itself.
/// </para>
/// </remarks>
public static class ChainForward
{
    /// <summary>"parity": from the mids of the strikes nearest the money.</summary>
    public const string ParityMid = "parity";

    /// <summary>"parity-ltp": from their last trades, when too few strikes are quoted on both sides.</summary>
    public const string ParityLastTrade = "parity-ltp";

    /// <summary>"spot": no usable pair at all; the spot stands in, and every IV on it says so.</summary>
    public const string Spot = "spot";

    /// <summary>The strikes nearest the spot read for parity.</summary>
    public const int ParityStrikes = 6;

    /// <summary>The fewest of them that must agree to call it a forward.</summary>
    public const int MinParityStrikes = 2;

    /// <summary>A parity forward further than this from the spot is a stale print, not a forward.</summary>
    public const decimal MaxDistanceFromSpot = 0.05m;

    /// <summary>One strike's two prices, as the parity reads them.</summary>
    public readonly record struct StrikePrices(decimal Strike, decimal? CallMid, decimal? PutMid, decimal? CallLast, decimal? PutLast);

    /// <summary>A forward, how it was read, and how many strikes it came from.</summary>
    public readonly record struct Reading(decimal Forward, string Basis, int Strikes);

    /// <summary>
    /// The median of <c>K + call - put</c> over the <see cref="ParityStrikes"/>
    /// strikes nearest the spot: from mids when at least
    /// <see cref="MinParityStrikes"/> are quoted on both sides, else from last
    /// trades, else the spot itself. The median, so one stale quote among six
    /// does not move it.
    /// </summary>
    public static Reading Read(IReadOnlyCollection<StrikePrices> strikes, decimal spot)
    {
        var nearest = strikes
            .OrderBy(s => Math.Abs(s.Strike - spot))
            .ThenBy(s => s.Strike)
            .Take(ParityStrikes)
            .ToList();

        var fromMids = Implied(nearest, s => s.CallMid, s => s.PutMid, spot);
        if (fromMids.Count >= MinParityStrikes) return new Reading(Median(fromMids), ParityMid, fromMids.Count);

        var fromLast = Implied(nearest, s => s.CallLast, s => s.PutLast, spot);
        if (fromLast.Count >= MinParityStrikes) return new Reading(Median(fromLast), ParityLastTrade, fromLast.Count);

        return new Reading(spot, Spot, 0);
    }

    private static List<decimal> Implied(
        IEnumerable<StrikePrices> strikes,
        Func<StrikePrices, decimal?> call,
        Func<StrikePrices, decimal?> put,
        decimal spot)
    {
        var values = new List<decimal>();
        foreach (var s in strikes)
        {
            if (call(s) is not > 0m || put(s) is not > 0m) continue;
            decimal forward = s.Strike + call(s)!.Value - put(s)!.Value;
            if (spot > 0 && Math.Abs(forward - spot) > spot * MaxDistanceFromSpot) continue;
            values.Add(forward);
        }
        return values;
    }

    /// <summary>The middle value; the mean of the middle two for an even count.</summary>
    public static decimal Median(IReadOnlyList<decimal> values)
    {
        var sorted = values.Order().ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2m;
    }
}
