namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>
/// Where the Upstox services live. Bound from the "Upstox" configuration
/// section. The API key and secret are the connector's two credentials and are
/// read through the credentials provider (console first, then .env), not from here.
/// </summary>
public sealed class UpstoxSettings
{
    /// <summary>The REST API: the sign-in dialog, the token exchange and every read.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.upstox.com";

    /// <summary>Where orders are placed, changed and cancelled (Upstox's order host).</summary>
    public string OrderApiBaseUrl { get; set; } = "https://api-hft.upstox.com";

    /// <summary>The day's instrument list for NSE (index options are in NSE_FO), gzipped JSON, refreshed by Upstox about 06:00 IST.</summary>
    public string NseInstrumentsUrl { get; set; } = "https://assets.upstox.com/market-quote/instruments/exchange/NSE.json.gz";

    /// <summary>The same for BSE (SENSEX and BANKEX options in BSE_FO).</summary>
    public string BseInstrumentsUrl { get; set; } = "https://assets.upstox.com/market-quote/instruments/exchange/BSE.json.gz";

    /// <summary>
    /// The redirect URL registered on the Upstox app. It must match what was
    /// entered in Upstox's developer console character for character.
    /// </summary>
    public string RedirectUri { get; set; } = "https://openfno.com/api/upstox/callback";

    /// <summary>
    /// The Upstox user id (UCC) the connector is for. When set, a sign-in to any
    /// other account is refused and nothing is saved. Empty accepts the account
    /// that signed in: the sign-in is already bound to the administrator's
    /// browser that pressed Connect.
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>What may be sent to Upstox as an order. Off unless switched on.</summary>
    public UpstoxOrderSettings Orders { get; set; } = new();
}

/// <summary>
/// The rules every Upstox order passes before it is sent (<see cref="UpstoxOrderGuard"/>).
/// They are the owner's trading rules: options bought, never sold short; two lots;
/// limit orders only.
/// </summary>
public sealed class UpstoxOrderSettings
{
    /// <summary>
    /// Nothing is sent to Upstox while this is false: a placed order is refused
    /// before any call is made. Cancelling is always allowed, because it only
    /// takes risk away.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Upstox's product: "I" (intraday, which Upstox squares off itself near the
    /// close if the desk has not) or "D" (carried forward). The desk's
    /// strategies are intraday, so "I" is the safety net by default.
    /// </summary>
    public string Product { get; set; } = "I";

    /// <summary>
    /// The most lots one order may carry (UPSTOX_ORDER_MAX_LOTS). Kept small
    /// here; the desk sets it high, as the owner chooses the size on Trade → Live.
    /// The exchange's freeze quantity is checked on its own whatever this is.
    /// </summary>
    public int MaxLots { get; set; } = 2;

    /// <summary>
    /// The most orders the desk may place on Upstox in one IST day, counted
    /// in this process (UPSTOX_ORDERS_PER_DAY). A runaway loop stops here
    /// instead of at Upstox's rate limit.
    /// </summary>
    public int MaxOrdersPerDay { get; set; } = 40;

    /// <summary>
    /// Sent as the X-Algo-Name header when set. Upstox wants it only for an
    /// exchange-approved algo, and refuses a name its app settings do not list
    /// (UDAPI1156), so it stays empty for a regular retail algo.
    /// </summary>
    public string AlgoName { get; set; } = string.Empty;
}
