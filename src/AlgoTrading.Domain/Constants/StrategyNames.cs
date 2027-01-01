namespace AlgoTrading.Domain.Constants;

/// <summary>
/// The names a person reads for a strategy. A strategy's id (its class name: what runs, backtests, the morning plan,
/// the AI Trader's grants and docs/strategies key on) never changes; only what a message shows does.
/// 28 Nov 2026, the owner's names for the trend family: TrendRider is Opener, TrendRiderV2 Breaker, TrendRiderV2BE
/// Guard, TrendRiderV2OB Sniper. 1 Jan 2027: SparkITM is Spark ITM. The same list is in web/src/lib/strategyNames.ts and scripts/telegram_notifier.py.
/// </summary>
/// <remarks>
/// 12 Dec 2026: the owner asked Ira what "opener" did today. The desk's assistant answered that no strategy named
/// opener was running, and Ira's own read of the runs (strategy=opener) found none: only the console and Telegram knew
/// the names. The desk's AI now reads <see cref="OwnerNamesRule"/>, and the tools match a strategy through
/// <see cref="Matches"/>.
/// </remarks>
public static class StrategyNames
{
    private static readonly IReadOnlyDictionary<string, string> Owner = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TrendRider"] = "Opener",
        ["TrendRiderV2"] = "Breaker",
        ["TrendRiderV2BE"] = "Guard",
        ["TrendRiderV2OB"] = "Sniper",
        ["SparkITM"] = "Spark ITM",
    };

    /// <summary>
    /// The line every chat of the desk's AI reads, so it takes the owner's word for the id the tools show and answers
    /// in his words. A test holds it to the map above.
    /// </summary>
    public const string OwnerNamesRule =
        "- The owner calls five strategies by his own names: Opener is TrendRider, Breaker is TrendRiderV2, Guard is " +
        "TrendRiderV2BE, Sniper is TrendRiderV2OB and Spark ITM is SparkITM. The tools show the ids. Read his name as that one id (\"Opener\" " +
        "is TrendRider alone, not every TrendRider), and answer with his name, the id in brackets the first time: " +
        "Opener (TrendRider).";

    /// <summary>Every strategy that has an owner's name: (id, name).</summary>
    public static IEnumerable<(string Id, string Name)> All => Owner.Select(p => (p.Key, p.Value));

    /// <summary>The owner's name for <paramref name="id"/>, or null when it has none.</summary>
    public static string? OwnName(string? id) => id is not null && Owner.TryGetValue(id.Trim(), out var name) ? name : null;

    /// <summary>The owner's name when the strategy has one, else the id unchanged.</summary>
    public static string Display(string? id) => OwnName(id) ?? id ?? string.Empty;

    /// <summary>
    /// The one strategy id <paramref name="text"/> names: an owner's name ("opener") or one of those strategies' own
    /// ids ("TrendRider"), in any case; null for anything else.
    /// </summary>
    public static string? IdFor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string asked = text.Trim();
        foreach (var (id, name) in Owner)
        {
            if (string.Equals(asked, name, StringComparison.OrdinalIgnoreCase) || string.Equals(asked, id, StringComparison.OrdinalIgnoreCase))
                return id;
        }
        return null;
    }

    /// <summary>
    /// Whether the strategy <paramref name="strategyId"/> is the one a person's filter asks for. A name or id that
    /// <see cref="IdFor"/> knows matches that strategy alone, so "TrendRider" is not also Breaker, Guard and Sniper;
    /// any other text matches an id or an owner's name that contains it ("ghost", "snip").
    /// </summary>
    public static bool Matches(string? strategyId, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        if (string.IsNullOrEmpty(strategyId)) return false;
        if (IdFor(filter) is { } id) return string.Equals(strategyId, id, StringComparison.Ordinal);
        string asked = filter.Trim();
        return strategyId.Contains(asked, StringComparison.OrdinalIgnoreCase)
               || (OwnName(strategyId)?.Contains(asked, StringComparison.OrdinalIgnoreCase) ?? false);
    }
}
