namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// The owner's price rule: a limit that fills at once. A BUY at the ask, a
/// SELL at the bid. Upstox takes no market order from an API app, so this is
/// as near to one as a limit gets.
/// </summary>
public static class LivePricing
{
    /// <summary>
    /// The limit for a side, on the contract's tick, and where it came from; or
    /// null when the quote holds no price at all.
    /// </summary>
    /// <remarks>
    /// With no ask (or bid) the last trade is used, one tick through it, so the
    /// order still crosses a market that has not moved. A BUY rounds up and a
    /// SELL rounds down: rounding the other way would rest the order behind
    /// the touch.
    /// </remarks>
    public static (decimal Limit, string From)? Limit(string side, LiveQuote quote, decimal tick)
    {
        if (tick <= 0) tick = 0.05m;
        bool buy = string.Equals(side, "BUY", StringComparison.OrdinalIgnoreCase);

        if (buy && quote.Ask is > 0) return (Up(quote.Ask.Value, tick), "the ask");
        if (!buy && quote.Bid is > 0) return (Down(quote.Bid.Value, tick), "the bid");

        if (quote.Ltp is > 0)
        {
            decimal through = buy ? Up(quote.Ltp.Value, tick) + tick : Down(quote.Ltp.Value, tick) - tick;
            if (through > 0) return (through, buy ? "the last trade + 1 tick (no ask)" : "the last trade − 1 tick (no bid)");
        }

        return null;
    }

    /// <summary>
    /// The SL order at the broker for a long bought at <paramref name="entry"/>:
    /// its trigger and its limit, on the tick, or null when the premium leaves no room.
    /// </summary>
    public static (decimal Trigger, decimal Limit)? Sl(decimal entry, decimal percent, decimal gapPercent, decimal tick)
    {
        if (tick <= 0) tick = 0.05m;
        decimal trigger = Down(entry * (1 - Math.Clamp(percent, 5m, 95m) / 100m), tick);
        decimal limit = Math.Min(Down(trigger * (1 - Math.Clamp(gapPercent, 1m, 40m) / 100m), tick), trigger - tick);
        return limit > 0 ? (trigger, limit) : null;
    }

    /// <summary>
    /// Whether a resting limit would fill against this quote: a BUY when the
    /// ask (or, with no ask, the last trade) is at or under it; a SELL when the
    /// bid (or the last trade) is at or over it.
    /// </summary>
    public static bool Crosses(string side, decimal limit, LiveQuote quote)
    {
        bool buy = string.Equals(side, "BUY", StringComparison.OrdinalIgnoreCase);
        if (buy)
        {
            if (quote.Ask is > 0) return quote.Ask.Value <= limit;
            return quote.Ltp is > 0 && quote.Ltp.Value <= limit;
        }

        if (quote.Bid is > 0) return quote.Bid.Value >= limit;
        return quote.Ltp is > 0 && quote.Ltp.Value >= limit;
    }

    public static decimal Up(decimal price, decimal tick) => Math.Ceiling(price / tick) * tick;

    public static decimal Down(decimal price, decimal tick) => Math.Floor(price / tick) * tick;
}
