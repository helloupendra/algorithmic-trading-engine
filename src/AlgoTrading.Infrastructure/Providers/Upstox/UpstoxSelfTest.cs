namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>One check of the Test API section: what was checked, whether it passed, and what to do if not.</summary>
public sealed record UpstoxTestStep(string Step, bool Ok, string Detail);

/// <summary>What the Test API section shows. <see cref="Profile"/> is there only when Upstox answered.</summary>
public sealed record UpstoxTestReport(
    bool Ok,
    IReadOnlyList<UpstoxTestStep> Steps,
    UpstoxProfileCard? Profile,
    DateTime? ExpiresUtc,
    long? Milliseconds,
    DateTime CheckedUtc);

/// <summary>
/// The connector's Test API: is the app set up, is there a token for today, and
/// does Upstox answer with the account's profile and with a price. Reads only;
/// changes nothing, and a refused token is handled as everywhere else (the
/// session is blanked).
/// </summary>
public static class UpstoxSelfTest
{
    public const string AppStep = "App key and secret";
    public const string TokenStep = "Today's token";
    public const string ProfileStep = "Profile from Upstox";
    public const string PriceStep = "NIFTY price from Upstox";

    public static async Task<UpstoxTestReport> RunAsync(
        UpstoxLoginFlow login, UpstoxApiClient api, TimeProvider time, CancellationToken cancellationToken)
    {
        var steps = new List<UpstoxTestStep>();
        DateTime Now() => time.GetUtcNow().UtcDateTime;

        // 1. The app. Not needed for a pasted token, so a gap here does not stop the test.
        var app = await login.AppStatusAsync(cancellationToken);
        steps.Add(app.HasApiKey && app.HasApiSecret
            ? new UpstoxTestStep(AppStep, true,
                $"Saved ({(app.Source == "config" ? "from the server's .env" : "on this page")}). Connect sends Upstox back to {app.RedirectUri}; the Upstox app must have exactly this redirect URL.")
            : new UpstoxTestStep(AppStep, false,
                $"Missing the API {(app.HasApiKey ? "secret" : app.HasApiSecret ? "key" : "key and secret")}. Save both on this page to use Connect. A pasted token works without them."));

        // 2. A token for today.
        DateTime? expires;
        try
        {
            (_, expires) = await api.ResolveTokenAsync(cancellationToken);
            steps.Add(new UpstoxTestStep(TokenStep, true, "A token is saved for today. Every Upstox token ends at 03:30 IST."));
        }
        catch (UpstoxApiException)
        {
            steps.Add(new UpstoxTestStep(TokenStep, false,
                "No token for today. Press Connect and sign in on Upstox, or paste today's access token below."));
            return new UpstoxTestReport(false, steps, null, null, null, Now());
        }

        // 3. Upstox's own answer: the proof the token works.
        try
        {
            var check = await api.TestProfileAsync(cancellationToken);
            steps.Add(new UpstoxTestStep(ProfileStep, true, $"Upstox answered in {check.Milliseconds} ms."));
            steps.Add(await PriceAsync(api, cancellationToken));
            return new UpstoxTestReport(true, steps, check.Profile, expires, check.Milliseconds, Now());
        }
        catch (UpstoxApiException ex)
        {
            steps.Add(new UpstoxTestStep(ProfileStep, false, ex.Message));
            return new UpstoxTestReport(false, steps, null, expires, null, Now());
        }
    }

    /// <summary>
    /// 4. A price: what the desk falls back on when its feed goes silent with a position open. Orders do not need it,
    /// so a gap here does not fail the test.
    /// </summary>
    private static async Task<UpstoxTestStep> PriceAsync(UpstoxApiClient api, CancellationToken cancellationToken)
    {
        string key = UpstoxIndices.All[0].InstrumentKey;
        try
        {
            var quotes = await api.QuotesAsync([key], cancellationToken);
            return quotes.TryGetValue(key, out var nifty)
                ? new UpstoxTestStep(PriceStep, true, $"NIFTY {nifty.LastPrice:0.00}. The desk reads prices here if its feed goes silent while a position is open.")
                : new UpstoxTestStep(PriceStep, false, "Upstox answered without a NIFTY price, so there is no backup price if the feed goes silent.");
        }
        catch (UpstoxApiException ex)
        {
            return new UpstoxTestStep(PriceStep, false, $"No backup price if the feed goes silent: {ex.Message}");
        }
    }
}
