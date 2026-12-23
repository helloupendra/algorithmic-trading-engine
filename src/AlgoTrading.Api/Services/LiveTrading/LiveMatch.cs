using AlgoTrading.Domain.Entities;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>One thing the match of broker and desk found.</summary>
/// <param name="Contract">The desk's symbol, or the broker's name for a contract the desk has no record of.</param>
/// <param name="Text">What was found, with its numbers: the same text on two looks is the same finding.</param>
/// <param name="Wrong">False for a position the owner holds by hand: noted, and left alone.</param>
/// <param name="Tags">The desk's orders behind it, when the desk has no record of the position.</param>
/// <param name="Todo">What the owner does about it.</param>
public sealed record MatchNote(string Contract, string Text, bool Wrong, IReadOnlyList<string> Tags, string Todo);

/// <summary>
/// The broker account against the live ledger, contract by contract. The desk's
/// orders carry a tag, so units the desk bought and lost track of are told from
/// units the owner bought by hand.
/// </summary>
public static class LiveMatch
{
    private const string Check = "Check the positions and the order book at Upstox.";

    /// <param name="ledger">The live positions that are open or are from today, closed ones too.</param>
    public static IEnumerable<MatchNote> Compare(IEnumerable<BrokerContract> account, IReadOnlyCollection<LivePosition> ledger, DateOnly today)
    {
        foreach (var c in account)
        {
            var rows = ledger.Where(x => x.Symbol == c.Name).ToList();
            decimal desk = rows.Where(x => x.Status == "Open").Sum(x => x.Quantity);

            // "(SELL NAME, …" is read back by the router: no exit is sent beside a sell that is still open.
            if (c.OpenDeskOrder is { } open)
                yield return new MatchNote(c.Name, $"an order of the desk is open at Upstox and no script is working it ({open})", true, c.DeskTags,
                    "Cancel it at Upstox, then clear the stop.");

            if (c.Net == desk) continue;

            if (c.Net < desk)
            {
                if (rows.Count == 0 && c.DeskNet >= 0)
                    yield return ByHand(c, c.Net);
                else
                    yield return new MatchNote(c.Name, $"{c.Name}: Upstox holds {c.Net:0}, the desk {desk:0}", true, c.DeskTags, Check);
                continue;
            }

            decimal extra = c.Net - desk;
            decimal recorded = rows.Where(x => x.TradingDay == today).Sum(x => x.BoughtQuantity - x.SoldQuantity);
            decimal lost = Math.Clamp(c.DeskNet - recorded, 0m, extra);
            if (lost > 0)
            {
                yield return new MatchNote(c.Name,
                    $"{c.Name}: Upstox holds {c.Net:0}, the desk {desk:0}; {lost:0} were bought by a desk order that has no record here", true, c.DeskTags,
                    "No script will sell them: close them at Upstox by hand, then clear the stop.");
            }

            if (extra > lost) yield return ByHand(c, extra - lost);
        }
    }

    private static MatchNote ByHand(BrokerContract c, decimal units) =>
        new(c.Name, $"{c.Name}: {units:0} units at Upstox were not traded by the desk (by hand); it leaves them alone", false, [], string.Empty);
}
