using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>The account as Upstox describes it. No name or email: the console has no use for them.</summary>
/// <param name="UserId">Masked (<see cref="UpstoxLoginFlow.Mask"/>).</param>
public sealed record UpstoxProfile(
    string UserId,
    string UserType,
    bool IsActive,
    bool Poa,
    IReadOnlyList<string> Exchanges,
    IReadOnlyList<string> Products,
    IReadOnlyList<string> OrderTypes);

/// <summary>
/// The account's profile in full, for the Test API section: the name and a
/// masked email let the operator see it is the right account.
/// </summary>
/// <param name="UserId">Masked ("••••34").</param>
/// <param name="Email">Masked ("so•••@example.com").</param>
/// <param name="Ddpi">Null when Upstox did not say.</param>
public sealed record UpstoxProfileCard(
    string UserId,
    string UserName,
    string Email,
    string Broker,
    string UserType,
    bool IsActive,
    bool Poa,
    bool? Ddpi,
    IReadOnlyList<string> Exchanges,
    IReadOnlyList<string> Products,
    IReadOnlyList<string> OrderTypes);

/// <summary>A token Upstox accepted, and whose it is.</summary>
/// <param name="UserId">The real user id, for the account pin: kept on the server, never answered.</param>
/// <param name="Milliseconds">How long Upstox took to answer.</param>
public sealed record UpstoxTokenCheck(UpstoxProfileCard Profile, string UserId, long Milliseconds);

/// <summary>The account's money (Upstox's <c>equity</c> block, which carries every segment since 19 Jul 2025).</summary>
public sealed record UpstoxFunds(
    decimal? AvailableMargin,
    decimal? UsedMargin,
    decimal? PayinAmount,
    decimal? SpanMargin,
    decimal? ExposureMargin,
    decimal? AdhocMargin,
    decimal? NotionalCash);

/// <summary>One open or closed-today position.</summary>
/// <param name="Quantity">Net: positive long, negative short, zero closed during the day.</param>
public sealed record UpstoxPosition(
    string InstrumentToken,
    string TradingSymbol,
    string Exchange,
    string Product,
    decimal Quantity,
    decimal? Multiplier,
    decimal? AveragePrice,
    decimal? LastPrice,
    decimal? Pnl,
    decimal? Realised,
    decimal? Unrealised,
    decimal? DayBuyQuantity,
    decimal? DaySellQuantity);

/// <summary>One delivery holding.</summary>
public sealed record UpstoxHolding(
    string InstrumentToken,
    string TradingSymbol,
    string Exchange,
    string Isin,
    string Product,
    decimal Quantity,
    decimal? AveragePrice,
    decimal? LastPrice,
    decimal? ClosePrice,
    decimal? Pnl);

/// <summary>One instrument's price now. A side with nobody on it is null, and an index has neither side.</summary>
/// <remarks>
/// Without a time on purpose. Upstox's documentation (read 2026-12-24) contradicts itself on <c>timestamp</c>, and
/// does not say what either time field holds for an index, so nothing here may be taken for the age of the price.
/// </remarks>
public sealed record UpstoxQuote(
    string InstrumentKey,
    decimal LastPrice,
    decimal? Bid,
    long? BidSize,
    decimal? Ask,
    long? AskSize,
    long? Volume);

/// <summary>Everything one read of the account returned.</summary>
/// <param name="FundsNote">Why <see cref="Funds"/> is null, when Upstox gave no funds (it serves none 00:00–05:30 IST).</param>
public sealed record UpstoxAccount(
    UpstoxProfile Profile,
    UpstoxFunds? Funds,
    string? FundsNote,
    IReadOnlyList<UpstoxPosition> Positions,
    IReadOnlyList<UpstoxHolding> Holdings,
    DateTime ReadUtc);

/// <summary>An error from Upstox's <c>errors[]</c>: its code and its words.</summary>
public sealed record UpstoxError(string Code, string Message)
{
    public string Describe() => Code.Length == 0 ? Message : Message.Length == 0 ? Code : $"{Code} {Message}";
}

/// <summary>An Upstox call that failed, in words an operator can act on. Never carries the token.</summary>
public sealed class UpstoxApiException(string message, string? errorCode = null, bool isAuthFailure = false) : Exception(message)
{
    /// <summary>Upstox's error code (UDAPI…), when it sent one.</summary>
    public string? ErrorCode { get; } = errorCode;

    /// <summary>Not signed in, or Upstox no longer accepts the token: Connect again.</summary>
    public bool IsAuthFailure { get; } = isAuthFailure;
}

/// <summary>
/// The platform's Upstox account, read only: profile, funds, positions,
/// holdings and prices, with the token the daily sign-in saved. Plain HTTP against
/// Upstox API v2, no SDK, so every call is visible here and testable without a
/// network.
/// </summary>
/// <remarks>
/// Read only: the five paths below are the only ones this class calls, all with
/// GET (<c>UpstoxConnectorTests</c> checks the source). Orders live in
/// <see cref="UpstoxOrderClient"/>, a file of their own.
/// </remarks>
public sealed class UpstoxApiClient
{
    /// <summary>
    /// The HTTP client for every Upstox call. Registered without request logging:
    /// the token travels in a header and the secret in the sign-in's body.
    /// </summary>
    public const string HttpClientName = "upstox";

    public const string ProfilePath = "/v2/user/profile";
    public const string FundsPath = "/v2/user/get-funds-and-margin";
    public const string PositionsPath = "/v2/portfolio/short-term-positions";
    public const string HoldingsPath = "/v2/portfolio/long-term-holdings";
    public const string QuotesPath = "/v2/market-quote/quotes";

    /// <summary>Upstox takes this many instruments in one price call, and counts it as one request.</summary>
    public const int MaxQuoteKeys = 500;

    /// <summary>Upstox's code for a price call that names an instrument it does not know.</summary>
    public const string InvalidInstrumentCode = "UDAPI1087";

    /// <summary>Upstox's "invalid token" code; HTTP 401 says the same.</summary>
    public const string InvalidTokenCode = "UDAPI100050";

    /// <summary>Funds are not served 00:00–05:30 IST (Upstox's daily maintenance).</summary>
    public const string FundsServiceWindowCode = "UDAPI100072";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBrokerSessionStore _sessions;
    private readonly IOptionsMonitor<UpstoxSettings> _settings;
    private readonly ILogger<UpstoxApiClient> _logger;
    private readonly TimeProvider _time;

    public UpstoxApiClient(
        IHttpClientFactory httpClientFactory,
        IBrokerSessionStore sessions,
        IOptionsMonitor<UpstoxSettings> settings,
        ILogger<UpstoxApiClient> logger,
        TimeProvider? time = null)
    {
        _httpClientFactory = httpClientFactory;
        _sessions = sessions;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The day's token and when it ends.</summary>
    /// <exception cref="UpstoxApiException">Not signed in today (an auth failure).</exception>
    public async Task<(string Token, DateTime? ExpiresUtc)> ResolveTokenAsync(CancellationToken cancellationToken)
    {
        var session = await _sessions.GetForProviderAsync(UpstoxProvider.Key, cancellationToken);
        if (session is null || !session.IsAuthenticatedAt(_time.GetUtcNow().UtcDateTime))
        {
            throw new UpstoxApiException(
                "Upstox is not signed in today (its token ends at 03:30 IST). Press Connect.", isAuthFailure: true);
        }

        return (session.AccessToken, session.ExpiresAtUtc);
    }

    public async Task<UpstoxProfile> ProfileAsync(CancellationToken cancellationToken)
    {
        var (token, _) = await ResolveTokenAsync(cancellationToken);
        using var doc = await GetAsync(ProfilePath, token, "the profile", cancellationToken);
        return Profile(Data(doc.RootElement));
    }

    /// <summary>The profile in full, read with the saved token: the Test API section.</summary>
    public async Task<UpstoxTokenCheck> TestProfileAsync(CancellationToken cancellationToken)
    {
        var (token, _) = await ResolveTokenAsync(cancellationToken);
        return await ProfileCheckAsync(token, savedToken: true, cancellationToken);
    }

    /// <summary>
    /// Asks Upstox whose <paramref name="token"/> is, without saving it and without
    /// touching the saved session, even when Upstox refuses it.
    /// </summary>
    public Task<UpstoxTokenCheck> CheckTokenAsync(string token, CancellationToken cancellationToken) =>
        ProfileCheckAsync(token, savedToken: false, cancellationToken);

    private async Task<UpstoxTokenCheck> ProfileCheckAsync(string token, bool savedToken, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        using var doc = await GetAsync(ProfilePath, token, "the profile", cancellationToken, savedToken);
        long ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var data = Data(doc.RootElement);
        string userId = Str(data, "user_id");
        if (userId.Length == 0) throw new UpstoxApiException("Upstox's profile named no account.");
        return new UpstoxTokenCheck(ProfileCard(data), userId, ms);
    }

    /// <summary>The day's positions alone: what a SELL is checked against.</summary>
    public async Task<IReadOnlyList<UpstoxPosition>> PositionsAsync(CancellationToken cancellationToken)
    {
        var (token, _) = await ResolveTokenAsync(cancellationToken);
        using var doc = await GetAsync(PositionsPath, token, "the positions", cancellationToken);
        return Positions(Data(doc.RootElement));
    }

    /// <summary>
    /// The prices of up to <see cref="MaxQuoteKeys"/> instruments in one call, by instrument key. An instrument Upstox
    /// sends no price for is left out. Upstox allows 50 calls a second, 500 a minute and 2,000 in 30 minutes.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, UpstoxQuote>> QuotesAsync(IReadOnlyCollection<string> instrumentKeys, CancellationToken cancellationToken)
    {
        if (instrumentKeys.Count is 0 or > MaxQuoteKeys)
            throw new ArgumentOutOfRangeException(nameof(instrumentKeys), $"Between 1 and {MaxQuoteKeys} instruments in one call.");
        var (token, _) = await ResolveTokenAsync(cancellationToken);
        string keys = string.Join(",", instrumentKeys.Select(Uri.EscapeDataString));
        using var doc = await GetAsync($"{QuotesPath}?instrument_key={keys}", token, "the prices", cancellationToken);
        return Quotes(Data(doc.RootElement));
    }

    /// <summary>Profile, funds, positions and holdings, read now. Funds may be missing (<see cref="UpstoxAccount.FundsNote"/>).</summary>
    public async Task<UpstoxAccount> ReadAccountAsync(CancellationToken cancellationToken)
    {
        var (token, _) = await ResolveTokenAsync(cancellationToken);

        using var profile = await GetAsync(ProfilePath, token, "the profile", cancellationToken);
        using var positions = await GetAsync(PositionsPath, token, "the positions", cancellationToken);
        using var holdings = await GetAsync(HoldingsPath, token, "the holdings", cancellationToken);

        UpstoxFunds? funds = null;
        string? fundsNote = null;
        try
        {
            using var fundsDoc = await GetAsync(FundsPath, token, "the funds", cancellationToken);
            funds = Funds(Data(fundsDoc.RootElement));
            if (funds is null) fundsNote = "Upstox sent no funds.";
        }
        catch (UpstoxApiException ex) when (!ex.IsAuthFailure)
        {
            // Funds alone being down (its night window, or a busy minute) must not
            // hide the positions, which are what matters during the session.
            fundsNote = ex.ErrorCode == FundsServiceWindowCode
                ? "Upstox does not serve funds between 00:00 and 05:30 IST."
                : ex.Message;
        }

        return new UpstoxAccount(
            Profile(Data(profile.RootElement)),
            funds,
            fundsNote,
            Positions(Data(positions.RootElement)),
            Holdings(Data(holdings.RootElement)),
            _time.GetUtcNow().UtcDateTime);
    }

    // ---------------------------------------------------------------- parsing

    /// <summary>The <c>data</c> of a <c>{"status":"success","data":…}</c> answer.</summary>
    public static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : default;

    public static UpstoxProfile Profile(JsonElement data)
    {
        string userId = Str(data, "user_id");
        if (userId.Length == 0) throw new UpstoxApiException("Upstox's profile named no account.");
        return new UpstoxProfile(
            UpstoxLoginFlow.Mask(userId),
            Str(data, "user_type"),
            Bool(data, "is_active"),
            Bool(data, "poa"),
            Strings(data, "exchanges"),
            Strings(data, "products"),
            Strings(data, "order_types"));
    }

    public static UpstoxProfileCard ProfileCard(JsonElement data) => new(
        UpstoxLoginFlow.Mask(Str(data, "user_id")),
        Str(data, "user_name"),
        MaskEmail(Str(data, "email")),
        Str(data, "broker"),
        Str(data, "user_type"),
        Bool(data, "is_active"),
        Bool(data, "poa"),
        BoolOrNull(data, "ddpi"),
        Strings(data, "exchanges"),
        Strings(data, "products"),
        Strings(data, "order_types"));

    /// <summary>"someone@example.com" → "so•••@example.com": enough to recognise, too little to copy.</summary>
    public static string MaskEmail(string? email)
    {
        string e = (email ?? string.Empty).Trim();
        if (e.Length == 0) return string.Empty;
        int at = e.IndexOf('@');
        return at < 1 ? "•••" : e[..Math.Min(2, at)] + "•••" + e[at..];
    }

    /// <summary>The <c>equity</c> block; null when Upstox sent none.</summary>
    public static UpstoxFunds? Funds(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("equity", out var e) || e.ValueKind != JsonValueKind.Object) return null;
        return new UpstoxFunds(
            Dec(e, "available_margin"),
            Dec(e, "used_margin"),
            Dec(e, "payin_amount"),
            Dec(e, "span_margin"),
            Dec(e, "exposure_margin"),
            Dec(e, "adhoc_margin"),
            Dec(e, "notional_cash"));
    }

    public static IReadOnlyList<UpstoxPosition> Positions(JsonElement data) =>
        Objects(data)
            .Select(p => new UpstoxPosition(
                Str(p, "instrument_token"),
                Symbol(p),
                Str(p, "exchange"),
                Str(p, "product"),
                Dec(p, "quantity") ?? 0,
                Dec(p, "multiplier"),
                Dec(p, "average_price"),
                Dec(p, "last_price"),
                Dec(p, "pnl"),
                Dec(p, "realised"),
                Dec(p, "unrealised"),
                Dec(p, "day_buy_quantity"),
                Dec(p, "day_sell_quantity")))
            .Where(p => p.TradingSymbol.Length > 0 || p.InstrumentToken.Length > 0)
            .ToList();

    public static IReadOnlyList<UpstoxHolding> Holdings(JsonElement data) =>
        Objects(data)
            .Select(h => new UpstoxHolding(
                Str(h, "instrument_token"),
                Symbol(h),
                Str(h, "exchange"),
                Str(h, "isin").ToUpperInvariant(),
                Str(h, "product"),
                Dec(h, "quantity") ?? 0,
                Dec(h, "average_price"),
                Dec(h, "last_price"),
                Dec(h, "close_price"),
                Dec(h, "pnl")))
            .Where(h => h.TradingSymbol.Length > 0 || h.InstrumentToken.Length > 0)
            .ToList();

    /// <summary>
    /// Prices by instrument key. The answer itself is keyed "NSE_FO:SYMBOL"; the key that was asked for comes back in
    /// <c>instrument_token</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, UpstoxQuote> Quotes(JsonElement data)
    {
        var quotes = new Dictionary<string, UpstoxQuote>(StringComparer.OrdinalIgnoreCase);
        if (data.ValueKind != JsonValueKind.Object) return quotes;
        foreach (var entry in data.EnumerateObject())
        {
            var q = entry.Value;
            if (q.ValueKind != JsonValueKind.Object) continue;
            string key = Str(q, "instrument_token");
            if (key.Length == 0 || Dec(q, "last_price") is not { } last || last <= 0) continue;

            var depth = q.TryGetProperty("depth", out var d) ? d : default;
            var (bid, bidSize) = Touch(depth, "buy");
            var (ask, askSize) = Touch(depth, "sell");
            quotes[key] = new UpstoxQuote(key, last, bid, bidSize, ask, askSize, (long?)Dec(q, "volume"));
        }

        return quotes;
    }

    /// <summary>The best level of one side; an empty level is all zeros.</summary>
    private static (decimal? Price, long? Size) Touch(JsonElement depth, string side)
    {
        if (depth.ValueKind != JsonValueKind.Object || !depth.TryGetProperty(side, out var levels)) return (null, null);
        var best = Objects(levels).FirstOrDefault();
        return Positive(best, "price") is { } price ? (price, (long?)Dec(best, "quantity")) : (null, null);
    }

    private static decimal? Positive(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && Dec(obj, name) is > 0 and var value ? value : null;

    /// <summary>The first entry of <c>errors[]</c>, or a top-level <c>message</c>; null when there is neither.</summary>
    public static UpstoxError? ErrorOf(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            var first = errors.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.Object);
            if (first.ValueKind == JsonValueKind.Object)
            {
                string code = Str(first, "error_code");
                if (code.Length == 0) code = Str(first, "errorCode");
                return new UpstoxError(code, Clip(Str(first, "message")));
            }
        }

        string message = Str(root, "message");
        return message.Length > 0 ? new UpstoxError(string.Empty, Clip(message)) : null;
    }

    // Upstox has sent the symbol as both "trading_symbol" and "tradingsymbol".
    private static string Symbol(JsonElement e)
    {
        string s = Str(e, "trading_symbol");
        return s.Length > 0 ? s : Str(e, "tradingsymbol");
    }

    // --------------------------------------------------------------- plumbing

    /// <param name="savedToken">
    /// The token is the saved session's: a refusal blanks the session. False for a
    /// token being checked before it is saved, which leaves the session alone.
    /// </param>
    private async Task<JsonDocument> GetAsync(string path, string token, string what, CancellationToken cancellationToken, bool savedToken = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_settings.CurrentValue.ApiBaseUrl.TrimEnd('/')}{path}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        int status;
        string body;
        try
        {
            var http = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, cancellationToken);
            status = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            throw new UpstoxApiException($"Upstox could not be reached for {what} ({ex.GetType().Name}). Try again in a minute.");
        }

        var doc = Parse(body);
        bool success = doc is not null && string.Equals(Str(doc.RootElement, "status"), "success", StringComparison.OrdinalIgnoreCase);
        if (status is >= 200 and < 300 && success) return doc!;

        var error = doc is null ? null : ErrorOf(doc.RootElement);
        doc?.Dispose();

        if ((status == 401 || error?.Code == InvalidTokenCode) && !savedToken)
        {
            throw new UpstoxApiException(
                "Upstox does not accept this token. It may be cut short, from another app, or past 03:30 IST, when every Upstox token ends.",
                error?.Code, isAuthFailure: true);
        }

        if (status == 401 || error?.Code == InvalidTokenCode)
        {
            // Upstox ended the token before its time (a sign-in elsewhere, a
            // logout, a static-IP change). Blanked so every page says "Connect".
            try
            {
                await _sessions.MarkTokenRefusedAsync(UpstoxProvider.Key, token, cancellationToken);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning("Upstox refused its token, and the session could not be marked: {Type}.", ex.GetType().Name);
            }

            throw new UpstoxApiException("Upstox no longer accepts this sign-in. Press Connect.", error?.Code, isAuthFailure: true);
        }

        string reason = error is null ? $"HTTP {status}" : $"{status}: {error.Describe()}";
        throw new UpstoxApiException($"Upstox refused {what} ({reason}).", error?.Code);
    }

    /// <summary>The body as JSON, or null when it is not JSON (an HTML error page, a gateway's plain text).</summary>
    public static JsonDocument? Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Str(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty,
        };
    }

    private static decimal? Dec(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out decimal d) ? d : null,
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal s) ? s : null,
            _ => null,
        };
    }

    private static bool Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool? BoolOrNull(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.ValueKind == JsonValueKind.True
            : null;

    private static IReadOnlyList<string> Strings(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return [];
        return v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim()).Where(s => s.Length > 0).ToList();
    }

    private static IEnumerable<JsonElement> Objects(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList() : [];

    private static string Clip(string text, int max = 160) => text.Length <= max ? text : text[..max] + "…";
}
