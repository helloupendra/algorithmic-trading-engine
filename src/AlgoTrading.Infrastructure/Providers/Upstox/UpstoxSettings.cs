namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>
/// Where the Upstox services live. Bound from the "Upstox" configuration
/// section. The API key and secret are the connector's two credentials and are
/// read through the credentials provider (console first, then .env), not from here.
/// </summary>
public sealed class UpstoxSettings
{
    /// <summary>The REST API: the sign-in dialog, the token exchange and the account reads.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.upstox.com";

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
}
