using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>A share's last price and the close its day's change is measured from.</summary>
public sealed record DhanDayQuote(decimal Last, decimal PreviousClose);

/// <summary>
/// The day's move of many shares in one Market Quote call, for the index movers
/// while NSE's cash market is open. After the close Dhan resets net_change to
/// zero, which would read as a flat day, so there is no answer then and the
/// caller keeps its public quotes.
/// </summary>
public sealed class DhanDayQuotes(
    DhanApiClient api,
    ISymbolMapper mapper,
    IMarketSessionService sessions,
    ILogger<DhanDayQuotes> logger,
    TimeProvider? time = null)
{
    /// <summary>
    /// The quotes by the symbols asked for, or null when Dhan cannot stand in
    /// for the public quotes: the market is closed, the call failed, or fewer
    /// than nine in ten shares came back (a ranking of half an index is wrong
    /// without saying so).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DhanDayQuote>?> ReadAsync(
        IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (symbols.Count == 0 || !sessions.IsMarketOpen(now, "NSE", "CM")) return null;

        try
        {
            var asked = symbols.ToDictionary(s => s, QuotedAs);
            var mapped = await mapper.ToVendorManyAsync(asked.Values.Distinct().ToList(), DhanProvider.Key, cancellationToken);
            var instruments = new Dictionary<string, DhanInstrument>();
            foreach (var (symbol, quoted) in asked)
            {
                if (mapped.TryGetValue(quoted, out var value) && DhanInstrument.Parse(value) is { } instrument)
                    instruments[symbol] = instrument;
            }
            if (!Enough(instruments.Count, symbols.Count)) return null;

            var body = instruments.Values.GroupBy(x => x.Segment)
                .ToDictionary(g => g.Key, g => g.Select(x => x.SecurityId).Distinct().ToArray());
            using var response = await api.PostAsync("/marketfeed/quote", body, DhanRateClass.Quote, cancellationToken);
            if (!response.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;

            var quotes = new Dictionary<string, DhanDayQuote>();
            foreach (var (symbol, instrument) in instruments)
            {
                if (data.TryGetProperty(instrument.Segment, out var segment) && segment.ValueKind == JsonValueKind.Object
                    && segment.TryGetProperty(instrument.SecurityId.ToString(CultureInfo.InvariantCulture), out var quote)
                    && DhanReferencePrices.ReadPreviousClose(quote) is { } close)
                {
                    quotes[symbol] = new DhanDayQuote(quote.GetProperty("last_price").GetDecimal(), close);
                }
            }
            return Enough(quotes.Count, symbols.Count) ? quotes : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Dhan gave no quotes for the index movers; the public quotes stand in.");
            return null;
        }
    }

    /// <summary>
    /// The listing whose price is read. The desk maps NSE's shares to Dhan and
    /// not BSE's, so a Sensex member is quoted on NSE: BSE:RELIANCE as NSE:RELIANCE-EQ.
    /// </summary>
    public static string QuotedAs(string symbol)
        => symbol.StartsWith("BSE:", StringComparison.OrdinalIgnoreCase) ? $"NSE:{symbol[4..]}-EQ" : symbol;

    private static bool Enough(int have, int wanted) => have * 10 >= wanted * 9;
}
