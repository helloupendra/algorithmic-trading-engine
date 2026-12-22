using AlgoTrading.Application.Providers;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>
/// The Upstox connector's identity card: its key, and an honest statement of
/// what it delivers today.
/// </summary>
/// <remarks>
/// Added 2026-12-21 as the first part of trading live through Upstox. This part
/// is the daily sign-in and a read-only view of the account (profile, funds,
/// positions, holdings), so an operator can see the account the desk would trade
/// in before anything is sent to it. It registers as
/// <see cref="ProviderKind.Execution"/> because Upstox is here as a broker, not
/// as a data vendor, but <c>Orders</c> stays false until the order path exists:
/// a connector that claims orders it cannot place is worse than one that does not.
///
/// <para>It is not an <c>IBrokerProvider</c>. That registry's single-broker
/// resolution is what the FYERS sign-in depends on, so the Connect button reaches
/// Upstox through <see cref="IProviderLoginFlow"/>, the way Dhan's does.</para>
///
/// <para>From Upstox's documentation, read on 2026-12-21: a browser sign-in
/// (authorization code) whose token lasts until 03:30 IST the next morning, no
/// refresh token, and 50 requests a second on the standard APIs.</para>
/// </remarks>
public static class UpstoxProvider
{
    /// <summary>
    /// Stable key. It names this connector's row in broker_sessions and
    /// broker_configs, so it must never change.
    /// </summary>
    public const string Key = "upstox";

    public static readonly ProviderDescriptor Descriptor = new(
        Key,
        "Upstox",
        ProviderKind.Execution,
        // Connect sends the operator to Upstox's login page; the callback turns
        // the code it returns into the day's token.
        ProviderAuthKind.OAuthDaily,
        new ProviderCapabilities
        {
            // A broker, but no provider binding routes orders here: strategy
            // orders reach Upstox only through Trade → Live (part 3), script by
            // script, as the owner switches them. See the remarks.
            Orders = false,

            // Upstox sells market data too, but none of it is wired in: no
            // binding may route prices here.
            History = false,
            LiveTicks = false,
            Quotes = false,
            OptionChain = false,

            // Upstox names an instrument by an instrument key ("NSE_FO|36708"),
            // translated at this adapter's boundary when orders arrive.
            UsesCanonicalSymbols = false,

            // Standard APIs: 50 a second, 500 a minute, 2,000 in 30 minutes. The
            // minute figure is the one a polling page could reach.
            RequestsPerMinute = 500,

            Segments = new[] { "CM", "FO" },
        })
    {
        // Behind every data vendor: it serves no data, so it must never win a
        // routing tie-break.
        FallbackRank = 800,
        ClientIdLabel = "API key",
        SecretLabel = "API secret",
        CallbackPath = "/api/upstox/callback",
    };
}
