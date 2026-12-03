using System.Globalization;
using AlgoTrading.Domain.Entities;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>An NSE instrument's close on a day, and the close of the trading day before it.</summary>
public sealed record DhanNseClose(string Symbol, DateOnly Day, decimal Close, decimal? PreviousClose);

/// <summary>
/// One US listing's night, set against its NSE counterpart.
/// </summary>
/// <param name="ChangePercent">The US close against the US previous close.</param>
/// <param name="NseChangePercent">The counterpart's last NSE session: its close against the close before.</param>
/// <param name="ImpliedInr">For an ADR with a USD/INR rate: the ADR's close in rupees for one NSE share.</param>
/// <param name="ImpliedVsNsePercent">That price against the NSE close; it holds the ADR's usual premium as well as the night.</param>
public sealed record DhanGlobalMove(
    string Ticker,
    string Name,
    string Role,
    decimal Close,
    decimal PrevClose,
    decimal ChangePercent,
    DhanNseClose? Nse = null,
    decimal? NseChangePercent = null,
    decimal? UsdInr = null,
    decimal? ImpliedInr = null,
    decimal? ImpliedVsNsePercent = null);

/// <summary>The latest US session's moves for the morning, the line that says them, and the same in brief for Ira.</summary>
public sealed record DhanGlobalOvernightView(DateOnly Session, DateTime SessionCloseUtc, IReadOnlyList<DhanGlobalMove> Moves, string? Text, string? Brief);

/// <summary>
/// The overnight move of each recorded US listing against its NSE close, and the
/// one line the morning briefing says. Pure, so the arithmetic is pinned by tests.
/// </summary>
/// <remarks>
/// <para>
/// <b>The move</b> is the US close against the US previous close, both from Dhan
/// (<see cref="DhanGlobalSession.Close"/>, the last regular-session trade, and
/// <see cref="DhanGlobalSession.PrevClose"/>, Dhan's previous-close packet). It is
/// how an ADR's night is usually quoted ("Infosys ADR up 1.8% overnight").
/// </para>
/// <para>
/// <b>Against the NSE close.</b> The US session opens about four and a half hours
/// after NSE's close, so its move already holds that NSE day; set beside the
/// counterpart's own last NSE move, the difference is roughly what the night
/// added. For an ADR, when a USD/INR rate is known, its close is also turned into
/// rupees for one NSE share (price × USD/INR ÷ shares per ADS) and set against the
/// NSE close. That figure carries the ADR's standing premium or discount (HDFC
/// Bank's has been 10–20%), so it is shown, never read as a gap. Nothing here is a
/// signal; the research question "ADR move → NSE open gap" starts from these rows.
/// </para>
/// </remarks>
public static class DhanGlobalOvernight
{
    /// <summary>A listing's move, or null when its session has no close or no previous close.</summary>
    public static DhanGlobalMove? Move(DhanGlobalSession row, DhanNseClose? nse, decimal? usdInr)
    {
        if (row.Close is not { } close || row.PrevClose is not { } previous || close <= 0 || previous <= 0) return null;

        var pick = DhanGlobalCatalogue.ByTicker(row.Ticker);
        decimal? nseChange = nse is { PreviousClose: > 0 } n ? Percent(n.Close, n.PreviousClose!.Value) : null;
        decimal? implied = null, impliedVsNse = null;
        if (row.Role == DhanGlobalRoles.Adr && row.NseSharesPerUnit is > 0 && usdInr is > 0 && nse is { Close: > 0 })
        {
            implied = Math.Round(close * usdInr.Value / row.NseSharesPerUnit.Value, 2, MidpointRounding.AwayFromZero);
            impliedVsNse = Percent(implied.Value, nse.Close);
        }

        return new DhanGlobalMove(row.Ticker, pick?.Name ?? row.Ticker, row.Role, close, previous, Percent(close, previous),
            nse, nseChange, implied is null ? null : usdInr, implied, impliedVsNse);
    }

    /// <summary>
    /// "US overnight (Dhan, Thu 3 Dec close): Infosys ADR +1.8% overnight vs NSE close -0.4% (₹1,628.60 a share at
    /// ₹84.20/$, +2.9% vs the NSE close); India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%;
    /// S&amp;P 500 (SPY) 0.0%, Nasdaq 100 (QQQ) +0.9%." Only the listings the catalogue puts in the briefing, ADRs
    /// first. Null when none of them has a move: the briefing then says nothing.
    /// </summary>
    public static string? Text(DateOnly session, IReadOnlyList<DhanGlobalMove> moves)
    {
        var shown = Shown(moves);
        if (shown.Count == 0) return null;

        var india = shown.Where(m => m.Role != DhanGlobalRoles.UsContext).Select(India).ToList();
        var us = shown.Where(m => m.Role == DhanGlobalRoles.UsContext).Select(m => $"{m.Name} {Signed(m.ChangePercent)}").ToList();
        var parts = new List<string>();
        if (india.Count > 0) parts.Add(string.Join("; ", india));
        if (us.Count > 0) parts.Add(string.Join(", ", us));
        string day = session.ToString("ddd d MMM", CultureInfo.InvariantCulture);
        return $"US overnight (Dhan, {day} close): {string.Join("; ", parts)}.";
    }

    /// <summary>
    /// The same in a few words, for Ira's spoken briefing, which has room for about 350 characters in all: "US
    /// overnight: INFY ADR +1.8% vs NSE -0.4%, INDY -0.5% vs NIFTY 50 -0.3%, SPY +0.1%, QQQ +0.9%." Null as for
    /// <see cref="Text"/>.
    /// </summary>
    public static string? Brief(IReadOnlyList<DhanGlobalMove> moves)
    {
        var shown = Shown(moves);
        if (shown.Count == 0) return null;
        var parts = shown.Select(m =>
        {
            string name = m.Role == DhanGlobalRoles.Adr ? $"{m.Ticker} ADR" : m.Ticker;
            string text = $"{name} {Signed(m.ChangePercent)}";
            if (m.NseChangePercent is { } nse)
                text += $" vs {(m.Role == DhanGlobalRoles.Adr ? "NSE" : NseName(m.Nse!.Symbol))} {Signed(nse)}";
            return text;
        });
        return $"US overnight: {string.Join(", ", parts)}.";
    }

    private static List<DhanGlobalMove> Shown(IReadOnlyList<DhanGlobalMove> moves) => moves
        .Where(m => DhanGlobalCatalogue.ByTicker(m.Ticker) is { InBriefing: true })
        .OrderBy(m => Rank(m.Role))
        .ThenBy(m => IndexOf(m.Ticker))
        .ToList();

    /// <summary>The percentage change from <paramref name="from"/> to <paramref name="to"/>, to two decimals.</summary>
    public static decimal Percent(decimal to, decimal from) => Math.Round((to / from - 1m) * 100m, 2, MidpointRounding.AwayFromZero);

    /// <summary>"+1.8%", "-0.4%", "0.0%": one decimal, as a briefing reads.</summary>
    public static string Signed(decimal percent)
    {
        decimal rounded = Math.Round(percent, 1, MidpointRounding.AwayFromZero);
        string sign = rounded > 0 ? "+" : rounded < 0 ? "-" : string.Empty;
        return sign + Math.Abs(rounded).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    private static string India(DhanGlobalMove m)
    {
        string text = $"{m.Name} {Signed(m.ChangePercent)} overnight";
        if (m.NseChangePercent is { } nse)
        {
            string what = m.Role == DhanGlobalRoles.Adr ? "NSE close" : $"{NseName(m.Nse!.Symbol)} at the NSE close";
            text += $" vs {what} {Signed(nse)}";
        }

        if (m.ImpliedInr is { } implied && m.UsdInr is { } rate && m.ImpliedVsNsePercent is { } vs)
        {
            text += string.Create(CultureInfo.InvariantCulture,
                $" (₹{implied:#,##0.00} a share at ₹{rate:0.00}/$, {Signed(vs)} vs the NSE close)");
        }

        return text;
    }

    private static string NseName(string symbol) => symbol switch
    {
        DhanGlobalCatalogue.Nifty50 => "NIFTY 50",
        _ => symbol.Replace("NSE:", string.Empty, StringComparison.Ordinal).Replace("-INDEX", string.Empty, StringComparison.Ordinal),
    };

    private static int Rank(string role) => role switch
    {
        DhanGlobalRoles.Adr => 0,
        DhanGlobalRoles.IndiaFund => 1,
        _ => 2,
    };

    private static int IndexOf(string ticker)
    {
        for (int i = 0; i < DhanGlobalCatalogue.Picks.Count; i++)
        {
            if (string.Equals(DhanGlobalCatalogue.Picks[i].Ticker, ticker, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return int.MaxValue;
    }
}
