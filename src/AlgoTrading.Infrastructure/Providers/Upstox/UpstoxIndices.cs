namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>One index: the desk's symbol for its price, the name its options go by, and Upstox's key for it.</summary>
public sealed record UpstoxIndex(string DeskSymbol, string Underlying, string InstrumentKey);

/// <summary>
/// The indices whose options the desk trades, as Upstox names them. Upstox's
/// documentation does not list the keys; these are from its public instrument
/// files (NSE.json.gz and BSE.json.gz, segments NSE_INDEX and BSE_INDEX), where
/// each option's <c>underlying_key</c> names the same one. Read on 2026-12-24.
/// </summary>
public static class UpstoxIndices
{
    public static readonly IReadOnlyList<UpstoxIndex> All =
    [
        new("NSE:NIFTY50-INDEX", "NIFTY", "NSE_INDEX|Nifty 50"),
        new("NSE:NIFTYBANK-INDEX", "BANKNIFTY", "NSE_INDEX|Nifty Bank"),
        new("NSE:FINNIFTY-INDEX", "FINNIFTY", "NSE_INDEX|Nifty Fin Service"),
        new("NSE:MIDCPNIFTY-INDEX", "MIDCPNIFTY", "NSE_INDEX|NIFTY MID SELECT"),
        new("BSE:SENSEX-INDEX", "SENSEX", "BSE_INDEX|SENSEX"),
        new("BSE:BANKEX-INDEX", "BANKEX", "BSE_INDEX|BANKEX"),
    ];

    public static UpstoxIndex? ByDeskSymbol(string? symbol) =>
        All.FirstOrDefault(i => string.Equals(i.DeskSymbol, symbol?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static UpstoxIndex? ByUnderlying(string? underlying) =>
        All.FirstOrDefault(i => string.Equals(i.Underlying, underlying?.Trim(), StringComparison.OrdinalIgnoreCase));
}
