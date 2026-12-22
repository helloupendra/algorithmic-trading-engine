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
        string tag = "shadow-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var quote = await market.QuoteAsync(symbol, cancellationToken);
        lock (_filledAtPlace) _filledAtPlace[tag] = quote is not null && LivePricing.Crosses(side, limit, quote);
        return new VenueOrder(tag, [], symbol, side, quantity, limit);
    }

    public async Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
    {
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

    private static VenueState Filled(VenueOrder order, string why) =>
        new(order.Quantity, order.Limit, Final: true, Rejected: false, "complete (shadow)", why);
}
