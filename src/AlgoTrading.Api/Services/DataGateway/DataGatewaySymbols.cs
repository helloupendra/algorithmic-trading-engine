using System.Text.RegularExpressions;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>A symbol the gateway accepted: the platform's spelling, the name a reader knows it by, and its kind.</summary>
/// <param name="Symbol">"NSE:RELIANCE-EQ", "NSE:NIFTY50-INDEX".</param>
/// <param name="Name">"RELIANCE" for a share, "NIFTY 50" for an index.</param>
/// <param name="Kind">"stock", "index" or "other" (a future, an MCX contract).</param>
public sealed record DataGatewaySymbol(string Symbol, string Name, string Kind)
{
    public bool IsStock => Kind == "stock";
}

/// <summary>
/// Reads the symbols a caller names (RELIANCE, NIFTY, NSE:RELIANCE-EQ) into the platform's, and refuses any the
/// instrument master does not hold, before a query runs on it.
/// </summary>
/// <remarks>Each check is one probe of a unique index (instruments' Symbol, or its Underlying index).</remarks>
public sealed partial class DataGatewaySymbols(TradingDbContext db)
{
    public const string Examples = "an NSE share (RELIANCE), an index (NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, INDIAVIX) or a full symbol (NSE:RELIANCE-EQ)";

    /// <summary>The chain names of the indices, under the names a reader uses for them.</summary>
    private static readonly Dictionary<string, string> UnderlyingAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NIFTY 50"] = "NIFTY",
        ["NIFTY50"] = "NIFTY",
        ["NSE:NIFTY50-INDEX"] = "NIFTY",
        ["NIFTY BANK"] = "BANKNIFTY",
        ["NIFTYBANK"] = "BANKNIFTY",
        ["NSE:NIFTYBANK-INDEX"] = "BANKNIFTY",
        ["NSE:FINNIFTY-INDEX"] = "FINNIFTY",
        ["NSE:MIDCPNIFTY-INDEX"] = "MIDCPNIFTY",
        ["BSE:SENSEX-INDEX"] = "SENSEX",
        ["BSE:BANKEX-INDEX"] = "BANKEX",
    };

    /// <summary>A symbol in the platform's spelling, held by the instrument master; refused (400) otherwise.</summary>
    public async Task<DataGatewaySymbol> ResolveAsync(string text, string parameter, CancellationToken cancellationToken)
    {
        string canonical;
        try
        {
            canonical = DhanTechnicalSymbols.Canonical(text);
        }
        catch (DhanTechnicalSymbolException)
        {
            throw DataGatewayRefusal.BadRequest($"{parameter} is required: {Examples}.");
        }

        if (canonical.Length > 64 || !SymbolShape().IsMatch(canonical))
            throw DataGatewayRefusal.BadRequest($"{parameter}={text} is not a symbol. Use {Examples}.");

        bool known = await db.Instruments.AsNoTracking().AnyAsync(i => i.Symbol == canonical, cancellationToken);
        if (!known)
            throw DataGatewayRefusal.BadRequest($"{text} ({canonical}) is not in the instrument master. Use {Examples}.");

        if (canonical.EndsWith("-INDEX", StringComparison.Ordinal))
            return new DataGatewaySymbol(canonical, DhanTechnicalSymbols.Display(canonical), "index");
        return DhanFnoStocks.NameOf(canonical) is string stock
            ? new DataGatewaySymbol(canonical, stock, "stock")
            : new DataGatewaySymbol(canonical, canonical, "other");
    }

    /// <summary>
    /// An option chain's underlying as the chain recorder names it (NIFTY, BANKNIFTY, RELIANCE, CRUDEOIL), held as an
    /// underlying by the instrument master; refused (400) otherwise.
    /// </summary>
    public async Task<string> UnderlyingAsync(string text, string parameter, CancellationToken cancellationToken)
    {
        string key = text.Trim().ToUpperInvariant();
        key = UnderlyingAliases.GetValueOrDefault(key) ?? DhanFnoStocks.NameOf(key) ?? key;
        if (key.Length > 32 || !SymbolShape().IsMatch(key) || key.Contains(':'))
            throw DataGatewayRefusal.BadRequest($"{parameter}={text} is not an underlying. Use NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, CRUDEOIL or an F&O stock (RELIANCE).");

        bool known = await db.Instruments.AsNoTracking().AnyAsync(i => i.Underlying == key, cancellationToken);
        return known
            ? key
            : throw DataGatewayRefusal.BadRequest($"{text} is not an underlying in the instrument master. Use NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX, BANKEX, CRUDEOIL or an F&O stock (RELIANCE).");
    }

    [GeneratedRegex(@"^[A-Z0-9:&_.\- ]+$")]
    private static partial Regex SymbolShape();
}
