namespace AlgoTrading.Api.Configuration;

/// <summary>
/// The backup price from Upstox while the feed is silent and a position is open
/// (<see cref="AlgoTrading.Api.Services.SparePrices.SparePriceService"/>), bound from the
/// "SparePrice" section and re-read at every check.
/// </summary>
public class SparePriceOptions
{
    public const string SectionName = "SparePrice";

    /// <summary>False: nothing is read from Upstox and nothing is published.</summary>
    public bool Enabled { get; set; } = true;
}
