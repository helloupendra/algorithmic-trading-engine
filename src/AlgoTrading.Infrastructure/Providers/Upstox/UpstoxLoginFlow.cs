using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>What a completed Upstox sign-in produced. <see cref="UserId"/> is masked.</summary>
public sealed record UpstoxSignIn(string UserId, DateTime ExpiresUtc);

/// <summary>Whether the Upstox app is set up for Connect. Never carries the key or the secret.</summary>
/// <param name="Source">Where the credentials come from: "database" (the console), "config" (.env), or "none".</param>
public sealed record UpstoxAppStatus(bool HasApiKey, bool HasApiSecret, string RedirectUri, string Source);

/// <summary>
/// Upstox's daily sign-in, saved as the connector's session:
/// Connect → Upstox's login dialog with the API key, the registered redirect URL
/// and a state → the operator signs in on Upstox's site → Upstox redirects to the
/// callback with a code and the same state → the code is exchanged for the
/// day's access token.
/// </summary>
/// <remarks>
/// <para>From Upstox's documentation, read on 2026-12-21: the dialog is
/// <c>GET /v2/login/authorization/dialog</c>; the exchange is a form post to
/// <c>/v2/login/authorization/token</c> with the code, the API key and secret,
/// the same redirect URL and <c>grant_type=authorization_code</c>; its answer is
/// a top-level object (not wrapped in <c>data</c>) carrying <c>access_token</c>
/// and <c>user_id</c>. A code is good for one exchange. There is no refresh
/// token: the token ends at 03:30 IST the next morning and the operator connects
/// again (<see cref="BrokerSession.TokenExpiryUtc"/>).</para>
///
/// <para>The state is issued and checked by the API's broker sign-in binding,
/// not here: the callback refuses a redirect that does not bring back a state
/// this administrator's browser started, before any code is exchanged.</para>
/// </remarks>
public sealed class UpstoxLoginFlow : IStatefulProviderLoginFlow
{
    public const string DialogPath = "/v2/login/authorization/dialog";
    public const string TokenPath = "/v2/login/authorization/token";

    private readonly IOptionsMonitor<UpstoxSettings> _settings;
    private readonly IBrokerCredentialsProvider _credentials;
    private readonly IBrokerSessionStore _sessions;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UpstoxLoginFlow> _logger;
    private readonly TimeProvider _time;

    public UpstoxLoginFlow(
        IOptionsMonitor<UpstoxSettings> settings,
        IBrokerCredentialsProvider credentials,
        IBrokerSessionStore sessions,
        IHttpClientFactory httpClientFactory,
        ILogger<UpstoxLoginFlow> logger,
        TimeProvider? time = null)
    {
        _settings = settings;
        _credentials = credentials;
        _sessions = sessions;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public string ProviderKey => UpstoxProvider.Key;

    /// <summary>Never used: Upstox returns a state, so Connect always asks for the stateful URL.</summary>
    public Task<string> GetLoginUrlAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("The Upstox sign-in needs a state. Press Connect on the Upstox connector page.");

    public async Task<string> GetLoginUrlAsync(string state, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(state)) throw new InvalidOperationException("The Upstox sign-in needs a state.");
        var app = await AppAsync(cancellationToken);
        return DialogUrl(_settings.CurrentValue.ApiBaseUrl, app.ApiKey, app.RedirectUri, state);
    }

    /// <summary>Upstox's login dialog for this app, carrying <paramref name="state"/> back to the callback.</summary>
    public static string DialogUrl(string apiBaseUrl, string apiKey, string redirectUri, string state) =>
        $"{apiBaseUrl.TrimEnd('/')}{DialogPath}" +
        "?response_type=code" +
        $"&client_id={Uri.EscapeDataString(apiKey)}" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
        $"&state={Uri.EscapeDataString(state)}";

    /// <summary>
    /// Exchanges the code from Upstox's redirect for the day's token and saves it
    /// as the connector's session. Call only after the state has been checked.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not set up, refused, not reached, or another account.</exception>
    public async Task<UpstoxSignIn> CompleteAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Upstox redirected back without a code. Press Connect again.");

        var app = await AppAsync(cancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_settings.CurrentValue.ApiBaseUrl.TrimEnd('/')}{TokenPath}")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = app.ApiKey,
                ["client_secret"] = app.ApiSecret,
                ["redirect_uri"] = app.RedirectUri,
                ["grant_type"] = "authorization_code",
            }),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        int status;
        string body;
        try
        {
            var http = _httpClientFactory.CreateClient(UpstoxApiClient.HttpClientName);
            using var response = await http.SendAsync(request, cancellationToken);
            status = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            // Only the type: the exception's own text can carry the request, and the request carries the secret.
            throw new InvalidOperationException($"Upstox's sign-in service could not be reached ({ex.GetType().Name}). Press Connect again in a minute.");
        }

        string token = string.Empty, userId = string.Empty;
        UpstoxError? error = null;
        using (var doc = UpstoxApiClient.Parse(body))
        {
            if (doc is not null)
            {
                // Documented as a top-level object; read from "data" as well, in
                // case Upstox ever wraps it like its other answers.
                var root = doc.RootElement;
                var data = UpstoxApiClient.Data(root);
                var answer = UpstoxApiClient.Str(root, "access_token").Length == 0 && data.ValueKind == System.Text.Json.JsonValueKind.Object ? data : root;
                token = UpstoxApiClient.Str(answer, "access_token");
                userId = UpstoxApiClient.Str(answer, "user_id");
                error = UpstoxApiClient.ErrorOf(root);
            }
        }

        if (status is < 200 or >= 300 || token.Length == 0)
        {
            // Upstox's own code and words, never the body: the request carried the
            // secret, and an error could one day echo a field of it.
            string reason = error is null ? string.Empty : Scrub(error.Describe(), code, app.ApiSecret);
            throw new InvalidOperationException(
                $"Upstox did not accept the sign-in ({status}{(reason.Length > 0 ? $": {reason}" : string.Empty)}). " +
                "Press Connect again; if it keeps failing, check the API key, the API secret and that the redirect URL matches the one on the Upstox app.");
        }

        return await SaveAsync(token, userId, "signed in", cancellationToken);
    }

    /// <summary>The longest text taken as a token. Upstox's are JWTs of a few hundred characters.</summary>
    public const int MaxTokenLength = 4096;

    /// <summary>
    /// A pasted token, cleaned: trimmed, with a leading "Bearer " dropped. Null
    /// when the text cannot be a token (too short or long, or holding spaces or
    /// characters a token never has).
    /// </summary>
    public static string? CleanToken(string? pasted)
    {
        string t = (pasted ?? string.Empty).Trim();
        if (t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) t = t[7..].Trim();
        if (t.Length is < 20 or > MaxTokenLength) return null;
        foreach (char c in t)
        {
            if (c is <= ' ' or > '~') return null;
        }
        return t;
    }

    /// <summary>
    /// Saves a token made outside Connect, pasted on the connector's page, as the
    /// day's session. Call only after Upstox accepted it
    /// (<see cref="UpstoxApiClient.CheckTokenAsync"/>) and said whose it is. The
    /// same account pin applies as for Connect.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another account than the one pinned.</exception>
    public Task<UpstoxSignIn> SaveCheckedTokenAsync(string token, string userId, CancellationToken cancellationToken = default)
    {
        string? clean = CleanToken(token);
        if (clean is null) throw new InvalidOperationException("That is not an Upstox access token. Nothing was saved.");
        if (string.IsNullOrWhiteSpace(userId)) throw new InvalidOperationException("Upstox did not say whose the token is. Nothing was saved.");
        return SaveAsync(clean, userId.Trim(), "connected with a pasted token", cancellationToken);
    }

    /// <summary>Whether the app's API key and secret are saved, and the redirect URL Connect will use.</summary>
    public async Task<UpstoxAppStatus> AppStatusAsync(CancellationToken cancellationToken = default)
    {
        var creds = await _credentials.GetAsync(UpstoxProvider.Key, cancellationToken: cancellationToken);
        string redirect = string.IsNullOrWhiteSpace(creds.RedirectUri) ? _settings.CurrentValue.RedirectUri : creds.RedirectUri;
        return new UpstoxAppStatus(
            !string.IsNullOrWhiteSpace(creds.ClientId),
            !string.IsNullOrWhiteSpace(creds.SecretKey),
            (redirect ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(creds.Source) ? "none" : creds.Source);
    }

    private async Task<UpstoxSignIn> SaveAsync(string token, string userId, string how, CancellationToken cancellationToken)
    {
        string pinned = _settings.CurrentValue.UserId.Trim();
        if (pinned.Length > 0 && !string.Equals(userId, pinned, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"This is Upstox account {Mask(userId)}, but this connector is set up for {Mask(pinned)}. Nothing was saved.");
        }

        await _sessions.SaveAsync(new BrokerSession
        {
            ProviderKey = UpstoxProvider.Key,
            BrokerName = "UPSTOX",
            AccessToken = token,
            RefreshToken = string.Empty,
        }, cancellationToken);

        var expires = BrokerSession.TokenExpiryUtc(UpstoxProvider.Key, null, _time.GetUtcNow().UtcDateTime)!.Value;
        _logger.LogInformation("Upstox {How} for user {User}; token valid until {Expires:u}.", how, Mask(userId), expires);
        return new UpstoxSignIn(Mask(userId), expires);
    }

    /// <summary>"AB1234" → "••••34": enough to tell accounts apart, too little to be the id.</summary>
    public static string Mask(string? userId)
    {
        string id = (userId ?? string.Empty).Trim();
        return id.Length < 6 ? "••••" : "••••" + id[^2..];
    }

    private static string Scrub(string text, params string[] values)
    {
        foreach (string value in values)
        {
            if (value.Length >= 4) text = text.Replace(value, "…", StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    private sealed record App(string ApiKey, string ApiSecret, string RedirectUri);

    private async Task<App> AppAsync(CancellationToken cancellationToken)
    {
        var creds = await _credentials.GetAsync(UpstoxProvider.Key, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(creds.ClientId) || string.IsNullOrWhiteSpace(creds.SecretKey))
        {
            throw new InvalidOperationException(
                "The Upstox sign-in needs the app's API key and API secret: save them on this page, or set UPSTOX_API_KEY and UPSTOX_API_SECRET in the server's .env.");
        }

        string redirect = string.IsNullOrWhiteSpace(creds.RedirectUri) ? _settings.CurrentValue.RedirectUri : creds.RedirectUri;
        return new App(creds.ClientId.Trim(), creds.SecretKey.Trim(), redirect.Trim());
    }
}
