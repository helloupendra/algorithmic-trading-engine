namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// The read-only data gateway's switches and limits (<c>DataGateway</c> in appsettings). See
/// docs/modules/ira_data_gateway.md.
/// </summary>
/// <remarks>
/// The limits are sized so the gateway can never compete with the live desk for the database: a token gets
/// <see cref="RequestsPerMinute"/> calls a minute and <see cref="ConcurrentPerToken"/> at once, every token together
/// <see cref="ConcurrentTotal"/> at once, and each call's SQL is stopped by PostgreSQL after
/// <see cref="StatementTimeoutMs"/>. The rate limits are read when the API starts; the rest on every call.
/// </remarks>
public sealed class DataGatewayOptions
{
    public const string SectionName = "DataGateway";

    /// <summary>The off switch: false refuses every token (401) and the making of new ones.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Working tokens the desk holds at most, across every admin.</summary>
    public int MaxTokens { get; set; } = 5;

    /// <summary>Calls one token may make in any minute (a sliding window).</summary>
    public int RequestsPerMinute { get; set; } = 30;

    /// <summary>Calls one token may have in flight at once.</summary>
    public int ConcurrentPerToken { get; set; } = 2;

    /// <summary>Calls every token together may have in flight at once.</summary>
    public int ConcurrentTotal { get; set; } = 4;

    /// <summary>PostgreSQL's statement_timeout for every query a call makes, in its read-only transaction.</summary>
    public int StatementTimeoutMs { get; set; } = 3000;

    /// <summary>How long the catalog's coverage figures are reused before they are read again.</summary>
    public int CatalogCacheMinutes { get; set; } = 10;
}
