namespace AlgoTrading.Domain.Constants;

/// <summary>One thing a trader can be allowed to do.</summary>
/// <param name="Key">Stable id stored in <c>user_module_grants</c>; never change it.</param>
/// <param name="AdminOnly">
/// The console has no trader screens for it yet, only admin ones. The grant is
/// accepted and enforced like any other — the endpoints are real — but the
/// Users page does not offer it, because a tick that opens nothing a trader
/// can reach would be a lie.
/// </param>
public sealed record PlatformModule(string Key, string Name, string Description, bool AdminOnly = false);

/// <summary>
/// The grantable modules, as the server knows them.
/// </summary>
/// <remarks>
/// This list is the authority, not the console's navigation. Hiding a menu entry
/// is not access control — a trader can type the URL — so every endpoint a module
/// covers carries <c>[RequireModule]</c> and is checked here.
/// <para>
/// Admins are not granted modules; they have all of them by definition.
/// </para>
/// </remarks>
public static class PlatformModules
{
    /// <summary>Deploy, monitor and stop their own strategy runs.</summary>
    public const string Strategies = "strategies";

    /// <summary>Run and read backtests.</summary>
    public const string Backtesting = "backtesting";

    /// <summary>Charts, option chain, watchlist, movers and news — read-only market views.</summary>
    public const string MarketData = "market-data";

    /// <summary>Research notebooks (cells that run Python on past candles) and whiteboards, an infinite canvas for notes.</summary>
    public const string Notebook = "notebook";

    /// <summary>Analysis: the desk's forecasts, each scored against a baseline, and the scoreboard.</summary>
    public const string Analysis = "analysis";

    public static readonly IReadOnlyList<PlatformModule> All = new[]
    {
        new PlatformModule(
            Strategies,
            "Strategies",
            "Deploy, monitor and stop their own live runs. Without it a trader can sign in but cannot trade."),
        new PlatformModule(
            Backtesting,
            "Backtesting",
            "Run backtests over stored history and read the results."),
        new PlatformModule(
            MarketData,
            "Market data",
            "Charts, option chain, watchlist, movers and news. Read-only."),
        new PlatformModule(
            Notebook,
            "Notebook",
            "Research notebooks that run Python on past candles, and whiteboards: an infinite canvas for notes, with cards that link back into the console.",
            AdminOnly: true),
        // Admin-only until the page has a trader view. The endpoints already
        // check the grant, so offering it later is a flag here, not a change
        // to any controller.
        new PlatformModule(
            Analysis,
            "Analysis",
            "The desk's forecasts of range, trend days and direction, each written before the open, scored after the close and measured against a baseline. Read-only.",
            AdminOnly: true),
    };

    /// <summary>
    /// The modules a view-only account (<see cref="UserRoles.Viewer"/>) reads by its
    /// role: every module a trader can be offered, plus the desk's forecasts. Never the
    /// Notebook, whose boards are a person's own notes. Reads only: the API refuses a
    /// Viewer's writes whatever the module.
    /// </summary>
    public static readonly IReadOnlyList<string> ViewerReads = new[] { Strategies, Backtesting, MarketData, Analysis };

    public static bool IsKnown(string? key)
        => key is not null && All.Any(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase));
}
