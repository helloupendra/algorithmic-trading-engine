using AlgoTrading.Infrastructure.Providers.Dhan;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Dhan's Technical Data as the desk answers it: <c>GET api/Dhan/technical</c> and the data gateway's
/// <c>GET api/data/technical</c> send the same object, so the two cannot drift.
/// </summary>
public static class DhanTechnicalView
{
    /// <summary>The answer: written for a reader who has never seen Dhan's API, Ira included.</summary>
    public static object Build(DhanTechnicalLookup lookup)
    {
        var order = DhanTechnicalCatalog.All.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        string[] levelOrder = ["PP", "R1", "R2", "R3", "S1", "S2", "S3"];
        var instrument = lookup.Symbol.Instrument;
        bool index = instrument.Segment == DhanInstruments.IndexSegment;
        return new
        {
            symbol = lookup.Symbol.Symbol,
            name = lookup.Symbol.Name,
            kind = index ? "index" : "stock",
            interval = lookup.Timeframe,
            candles = DhanTechnicalTimeframe.Describe(lookup.Timeframe),
            asOf = "Dhan's latest closed candle; Dhan does not say which. Daily values can be a session behind until Dhan publishes the day.",
            priceUnit = index ? "index points" : "rupees",
            source = "Dhan Technical Data (POST /v2/data/technical)",
            fetchedUtc = lookup.Answer.FetchedUtc,
            cached = lookup.Cached,
            dhan = new { exchangeSegment = instrument.Segment, securityId = instrument.SecurityId },
            indicators = lookup.Answer.Values
                .OrderBy(v => order.GetValueOrDefault(v.Id, int.MaxValue)).ThenBy(v => v.Id, StringComparer.Ordinal)
                .Select(v =>
                {
                    var info = DhanTechnicalCatalog.Info(v.Id);
                    return new { id = v.Id, name = info.Name, parameters = info.Parameters, scale = info.Scale, value = v.Value, reading = v.Reading };
                }),
            pivots = lookup.Answer.Pivots
                .OrderBy(p => order.GetValueOrDefault(p.Id, int.MaxValue))
                .Select(p =>
                {
                    var info = DhanTechnicalCatalog.Info(p.Id);
                    var levels = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var key in levelOrder.Where(p.Levels.ContainsKey).Concat(p.Levels.Keys.Where(k => !levelOrder.Contains(k)).Order(StringComparer.Ordinal)))
                        levels[key] = p.Levels[key];
                    return new { id = p.Id, name = info.Name, basis = info.Parameters, levels };
                }),
        };
    }
}
