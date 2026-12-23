using System.Security.Cryptography;
using AlgoTrading.Infrastructure.Services;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// The shadow venue: nothing is sent anywhere. An order "fills" when the
/// quote crosses its limit, at the limit, either when it is placed or when it
/// is read; otherwise it rests and is cancelled like a live one. That is the
/// estimate the log calls "would fill".
/// </summary>
public sealed class ShadowVenue(ILiveMarket market, TimeProvider time) : ILiveVenue
{
    public const string ModeName = "SHADOW";

    private readonly Dictionary<string, bool> _filledAtPlace = new(StringComparer.Ordinal);

    public string Mode => ModeName;

    public async Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken)
    {
        string tag = NewTag();
        var quote = await market.QuoteAsync(symbol, cancellationToken);
        lock (_filledAtPlace) _filledAtPlace[tag] = quote is not null && LivePricing.Crosses(side, limit, quote);
        return new VenueOrder(tag, [], symbol, side, quantity, limit);
    }

    public VenueOrder PrepareSl(string symbol, int quantity, decimal trigger, decimal limit) =>
        new(NewTag(), [], symbol, "SELL", quantity, limit, trigger);

    public Task<VenueOrder> PlaceSlAsync(VenueOrder sl, int lots, CancellationToken cancellationToken) => Task.FromResult(sl);

    public async Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        if (order.Trigger is { } trigger)
        {
            // Nothing is kept for an SL order, so a restart loses none: it would have gone off when the quote says so.
            var now = await market.QuoteAsync(order.Symbol, cancellationToken);
            if (now is null || (now.Ltp ?? now.Bid) is not { } last || last > trigger)
                return new VenueState(0, null, Final: false, Rejected: false, "trigger pending (shadow)");
            if (!LivePricing.Crosses("SELL", order.Limit, now))
                return new VenueState(0, null, Final: false, Rejected: false, "open (shadow)", Triggered: true);
            return Filled(order with { Limit = Math.Max(order.Limit, now.Bid is > 0 ? now.Bid.Value : last) }, "would sell: the trigger was reached");
        }

        // A filled order is final: the router reads it no more, so its entry goes.
        bool atPlace;
        lock (_filledAtPlace) atPlace = _filledAtPlace.TryGetValue(order.Tag, out bool f) && f && _filledAtPlace.Remove(order.Tag);
        if (atPlace) return Filled(order, "would fill at once: the limit met the quote when placed");

        var quote = await market.QuoteAsync(order.Symbol, cancellationToken);
        if (quote is not null && LivePricing.Crosses(order.Side, order.Limit, quote))
        {
            lock (_filledAtPlace) _filledAtPlace.Remove(order.Tag);
            return Filled(order, $"would fill: the quote reached the limit at {IstTime.ToIst(time.GetUtcNow().UtcDateTime):HH:mm:ss}");
        }

        return new VenueState(0, null, Final: false, Rejected: false, "open (shadow)");
    }

    public Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        bool filled;
        lock (_filledAtPlace) filled = _filledAtPlace.Remove(order.Tag, out bool f) && f;
        return Task.FromResult(filled
            ? Filled(order, "filled before the cancel")
            : new VenueState(0, null, Final: true, Rejected: false, "cancelled (shadow)"));
    }

    private static string NewTag() => "shadow-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static VenueState Filled(VenueOrder order, string why) =>
        new(order.Quantity, order.Limit, Final: true, Rejected: false, "complete (shadow)", why);
}
