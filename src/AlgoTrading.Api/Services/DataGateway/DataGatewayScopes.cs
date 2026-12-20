namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// What a data token may read: <c>market</c> (news, movers, company info, indicators, the option chain, prices),
/// <c>desk</c> (the desk today, the live runs, their open positions, incidents, risk, and the runs' history) and
/// <c>server</c> (the desk server's health). The catalog is open to every token and lists only what its scopes open.
/// </summary>
/// <remarks>
/// <para>
/// A token's scopes are stored with it as a comma-separated list (<c>desk,market</c>). A token made without scopes gets
/// all three, written out, and the tokens made before scopes existed were given all three by the migration that added
/// them, so they read as they did. An empty or unreadable list opens nothing but the catalog: a scope is never assumed.
/// </para>
/// <para>
/// An endpoint is opened by the scope <see cref="Endpoints"/> names for it; one it does not name opens to no token at
/// all, so a new endpoint is closed until it is given a scope (a test walks the controller's actions to keep the list
/// whole).
/// </para>
/// </remarks>
public static class DataGatewayScopes
{
    public const string Market = "market";
    public const string Desk = "desk";
    public const string Server = "server";

    /// <summary>The endpoint every token opens, whatever its scopes.</summary>
    public const string Catalog = "catalog";

    /// <summary>Every scope, in the order they are written.</summary>
    public static readonly IReadOnlyList<string> All = [Desk, Market, Server];

    /// <summary>Each endpoint (the path after <c>/api/data/</c>) and the scope that opens it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Endpoints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["news"] = Market,
        ["movers"] = Market,
        ["company-info"] = Market,
        ["technical"] = Market,
        ["option-chain"] = Market,
        ["price-history"] = Market,
        ["desk"] = Desk,
        ["live-runs"] = Desk,
        ["positions"] = Desk,
        ["incidents"] = Desk,
        ["risk"] = Desk,
        ["runs"] = Desk,
        ["server"] = Server,
    };

    /// <summary>
    /// The scopes an admin asked for, checked and in <see cref="All"/>'s order; all of them when none were sent (null).
    /// An empty list, or a scope the gateway does not know, is refused with what is accepted.
    /// </summary>
    public static (IReadOnlyList<string>? Scopes, string? Error) Parse(IEnumerable<string?>? asked)
    {
        if (asked is null) return (All, null);

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? scope in asked)
        {
            string name = (scope ?? string.Empty).Trim().ToLowerInvariant();
            if (!All.Contains(name)) return (null, $"\"{Cut(scope)}\" is not a scope. A token's scopes are one or more of: {string.Join(", ", All)}.");
            wanted.Add(name);
        }

        if (wanted.Count == 0) return (null, $"Give a token at least one scope ({string.Join(", ", All)}), or leave scopes out for all of them.");
        return (All.Where(wanted.Contains).ToList(), null);
    }

    /// <summary>How the scopes are stored: <c>desk,market</c>.</summary>
    public static string Write(IEnumerable<string> scopes) => string.Join(',', All.Where(scopes.Contains));

    /// <summary>A stored list read back, keeping only the scopes the gateway knows; empty when there are none.</summary>
    public static IReadOnlyList<string> Read(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return [];
        var named = stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return All.Where(s => named.Contains(s, StringComparer.Ordinal)).ToList();
    }

    /// <summary>Whether a token with <paramref name="scopes"/> opens <paramref name="endpoint"/>; false for one no scope names.</summary>
    public static bool Opens(IReadOnlyCollection<string> scopes, string endpoint) =>
        string.Equals(endpoint, Catalog, StringComparison.OrdinalIgnoreCase)
        || (Endpoints.TryGetValue(endpoint, out string? scope) && scopes.Contains(scope));

    private static string Cut(string? text) => text is null ? string.Empty : text.Length <= 20 ? text : text[..20] + "…";
}
