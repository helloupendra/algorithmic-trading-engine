using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AlgoTrading.Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>An order Upstox accepted for processing (not yet a fill).</summary>
/// <param name="Tag">The desk's tag on it: the way to find it again if the answer was lost.</param>
/// <param name="OrderIds">Upstox's order ids: one, unless Upstox sliced it.</param>
/// <param name="Quantity">In units (lots × lot size).</param>
public sealed record UpstoxPlacedOrder(string Tag, IReadOnlyList<string> OrderIds, string InstrumentKey, string TradingSymbol, string Side, int Quantity, decimal LimitPrice);

/// <summary>One order as Upstox reports it.</summary>
/// <param name="Status">Upstox's words: "open", "complete", "rejected", "cancelled", "open pending", "validation pending", "put order req received"…</param>
public sealed record UpstoxOrder(
    string OrderId,
    string ExchangeOrderId,
    string InstrumentToken,
    string TradingSymbol,
    string TransactionType,
    string OrderType,
    string Product,
    decimal Quantity,
    decimal? Price,
    decimal? AveragePrice,
    decimal? FilledQuantity,
    decimal? PendingQuantity,
    string Status,
    string StatusMessage,
    string Tag,
    string OrderTimestamp)
{
    /// <summary>Finished: nothing more can happen to it.</summary>
    public bool IsFinal => Status is "complete" or "rejected" or "cancelled";

    /// <summary>At the exchange as a plain limit order: for a stop-loss order, that it was triggered ("trigger pending" before).</summary>
    public bool IsWorking => Status == "open";
}

/// <summary>One fill.</summary>
public sealed record UpstoxTrade(
    string TradeId,
    string OrderId,
    string InstrumentToken,
    string TradingSymbol,
    string TransactionType,
    decimal Quantity,
    decimal? AveragePrice,
    string ExchangeTimestamp);

/// <summary>
/// An order whose outcome is not known: the request left, and no answer came
/// back or the answer does not say what became of it. Never retried.
/// </summary>
public sealed class UpstoxOrderUnknownException(string message, string tag) : Exception(message)
{
    /// <summary>The tag the order carries, if it reached Upstox: look it up before placing again.</summary>
    public string Tag { get; } = tag;
}

/// <summary>
/// Upstox orders: limit and stop-loss limit orders placed, cancelled, and read back. Every order
/// passes <see cref="UpstoxOrderGuard"/> first; nothing here retries a placement.
/// </summary>
/// <remarks>
/// <para>From Upstox's documentation, read on 2026-12-21: orders are written on
/// api-hft.upstox.com, v3 (<c>POST /v3/order/place</c>, which answers
/// <c>data.order_ids</c>; <c>DELETE /v3/order/cancel?order_id=</c>), and read on
/// api.upstox.com, v2 (order details, order history by tag, the day's order
/// book and trades). Order writes are limited to 10 a second, 500 a minute and
/// 2,000 in 30 minutes. Placing is open 05:30–24:00 IST. A call from an IP
/// other than the app's registered static IP is refused (UDAPI1154).</para>
/// <para>Quantity is in units for F&amp;O. Product, validity, order type,
/// trigger and disclosed quantity are always sent: Upstox's table marks them
/// required. Market protection is left out: it applies to market and SL-M
/// orders only, and the desk sends neither.</para>
/// </remarks>
public sealed class UpstoxOrderClient
{
    public const string PlacePath = "/v3/order/place";
    public const string CancelPath = "/v3/order/cancel";
    public const string DetailsPath = "/v2/order/details";
    public const string HistoryPath = "/v2/order/history";
    public const string OrderBookPath = "/v2/order/retrieve-all";
    public const string TradesPath = "/v2/order/trades/get-trades-for-day";

    private static readonly Regex OrderIdPattern = new("^[A-Za-z0-9-]{1,64}$", RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBrokerSessionStore _sessions;
    private readonly IOptionsMonitor<UpstoxSettings> _settings;
    private readonly UpstoxApiClient _account;
    private readonly UpstoxInstruments _instruments;
    private readonly UpstoxOrderCounter _counter;
    private readonly ILogger<UpstoxOrderClient> _logger;

    public UpstoxOrderClient(
        IHttpClientFactory httpClientFactory,
        IBrokerSessionStore sessions,
        IOptionsMonitor<UpstoxSettings> settings,
        UpstoxApiClient account,
        UpstoxInstruments instruments,
        UpstoxOrderCounter counter,
        ILogger<UpstoxOrderClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _sessions = sessions;
        _settings = settings;
        _account = account;
        _instruments = instruments;
        _counter = counter;
        _logger = logger;
    }

    public int PlacedToday => _counter.Today;

    /// <summary>Places one limit order, after every rule in <see cref="UpstoxOrderGuard"/>.</summary>
    /// <exception cref="UpstoxOrderRefusedException">A desk rule refused it; nothing was sent.</exception>
    /// <exception cref="UpstoxApiException">Upstox refused it, or the sign-in is gone.</exception>
    /// <exception cref="UpstoxOrderUnknownException">It was sent, and no answer came back or the answer does not settle it (a server error, or one that cannot be read).</exception>
    public Task<UpstoxPlacedOrder> PlaceLimitAsync(UpstoxOrderRequest request, CancellationToken cancellationToken) =>
        request.Trigger is null ? PlaceAsync(request, NewTag(), cancellationToken)
            : throw new UpstoxOrderRefusedException("A stop-loss order is placed by PlaceStopLossAsync. Nothing was sent.");

    /// <summary>
    /// Places one stop-loss limit SELL. NSE and BSE take no stop-loss market
    /// order in options, so it carries a limit; NSE checks that limit against
    /// its price range when the order is triggered, not when it is placed.
    /// </summary>
    /// <param name="tag">From <see cref="NewTag"/>, noted by the caller first: how the order is found when its answer is lost.</param>
    /// <inheritdoc cref="PlaceLimitAsync" path="/exception"/>
    public Task<UpstoxPlacedOrder> PlaceStopLossAsync(UpstoxOrderRequest request, string tag, CancellationToken cancellationToken) =>
        request.Trigger is null ? throw new UpstoxOrderRefusedException("A stop-loss order needs a trigger. Nothing was sent.")
            : PlaceAsync(request, tag, cancellationToken);

    private async Task<UpstoxPlacedOrder> PlaceAsync(UpstoxOrderRequest request, string tag, CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue.Orders;
        // The switch first, so an order with orders off costs no call at all.
        if (!settings.Enabled) UpstoxOrderGuard.Check(request, null, settings, _counter.Today);

        var instrument = await _instruments.ResolveAsync(request.Symbol, cancellationToken);
        int quantity = UpstoxOrderGuard.Check(request, instrument, settings, _counter.Today);
        string side = request.Side.Trim().ToUpperInvariant();

        if (side == "SELL")
        {
            // The orders first, then the positions: a SELL that fills in between counts as held no more, never as neither.
            var orders = await GetOrderBookAsync(cancellationToken);
            decimal openSells = orders
                .Where(o => !o.IsFinal && o.InstrumentToken == instrument!.InstrumentKey && string.Equals(o.TransactionType, "SELL", StringComparison.OrdinalIgnoreCase))
                .Sum(o => Math.Max(0, o.Quantity - (o.FilledQuantity ?? 0)));
            var positions = await _account.PositionsAsync(cancellationToken);
            decimal held = positions.Where(p => p.InstrumentToken == instrument!.InstrumentKey).Sum(p => p.Quantity);
            UpstoxOrderGuard.CheckSell(quantity, held, request.Symbol, openSells);
        }

        var (token, _) = await _account.ResolveTokenAsync(cancellationToken);
        var body = new Dictionary<string, object>
        {
            ["quantity"] = quantity,
            ["product"] = settings.Product.Trim().ToUpperInvariant(),
            ["validity"] = "DAY",
            ["price"] = request.LimitPrice,
            ["tag"] = tag,
            ["instrument_token"] = instrument!.InstrumentKey,
            ["order_type"] = request.Trigger is null ? "LIMIT" : "SL",
            ["transaction_type"] = side,
            ["disclosed_quantity"] = 0,
            ["trigger_price"] = request.Trigger ?? 0,
            ["is_amo"] = false,
            ["slice"] = false,
        };

        _counter.Add();
        _logger.LogInformation("Upstox order {Tag}: {Side} {Quantity} {Symbol} at {Price} (limit), trigger {Trigger}.", tag, side, quantity, instrument.TradingSymbol, request.LimitPrice, request.Trigger);

        using var doc = await SendAsync(HttpMethod.Post, _settings.CurrentValue.OrderApiBaseUrl, PlacePath, body, token, "the order", tag, cancellationToken);
        var data = UpstoxApiClient.Data(doc.RootElement);
        var ids = new List<string>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("order_ids", out var list) && list.ValueKind == JsonValueKind.Array)
            ids.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
        string single = UpstoxApiClient.Str(data, "order_id");
        if (single.Length > 0 && !ids.Contains(single)) ids.Add(single);

        return new UpstoxPlacedOrder(tag, ids, instrument.InstrumentKey, instrument.TradingSymbol, side, quantity, request.LimitPrice);
    }

    /// <summary>Cancels an open order. Allowed with orders switched off: it only takes risk away.</summary>
    public async Task<string> CancelAsync(string orderId, CancellationToken cancellationToken)
    {
        CheckOrderId(orderId);
        var (token, _) = await _account.ResolveTokenAsync(cancellationToken);
        using var doc = await SendAsync(HttpMethod.Delete, _settings.CurrentValue.OrderApiBaseUrl, $"{CancelPath}?order_id={Uri.EscapeDataString(orderId)}", null, token, "the cancel", null, cancellationToken);
        string id = UpstoxApiClient.Str(UpstoxApiClient.Data(doc.RootElement), "order_id");
        return id.Length > 0 ? id : orderId;
    }

    public async Task<UpstoxOrder?> GetOrderAsync(string orderId, CancellationToken cancellationToken)
    {
        CheckOrderId(orderId);
        using var doc = await GetAsync($"{DetailsPath}?order_id={Uri.EscapeDataString(orderId)}", "the order", cancellationToken);
        var data = UpstoxApiClient.Data(doc.RootElement);
        return data.ValueKind == JsonValueKind.Object ? Order(data) : null;
    }

    /// <summary>The orders carrying the desk's tag: how an order whose answer was lost is found.</summary>
    public async Task<IReadOnlyList<UpstoxOrder>> FindByTagAsync(string tag, CancellationToken cancellationToken)
    {
        using var doc = await GetAsync($"{HistoryPath}?tag={Uri.EscapeDataString(tag)}", "the order history", cancellationToken);
        // History lists every state an order went through; the last per order is where it is now.
        return Orders(UpstoxApiClient.Data(doc.RootElement))
            .GroupBy(o => o.OrderId)
            .Select(g => g.Last())
            .ToList();
    }

    public async Task<IReadOnlyList<UpstoxOrder>> GetOrderBookAsync(CancellationToken cancellationToken)
    {
        using var doc = await GetAsync(OrderBookPath, "the order book", cancellationToken);
        // Documented both as a bare array and as "data": read either.
        var root = doc.RootElement;
        return Orders(root.ValueKind == JsonValueKind.Array ? root : UpstoxApiClient.Data(root));
    }

    public async Task<IReadOnlyList<UpstoxTrade>> GetTradesAsync(CancellationToken cancellationToken)
    {
        using var doc = await GetAsync(TradesPath, "the trades", cancellationToken);
        var data = UpstoxApiClient.Data(doc.RootElement);
        return data.ValueKind != JsonValueKind.Array
            ? []
            : data.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(t => new UpstoxTrade(
                UpstoxApiClient.Str(t, "trade_id"),
                UpstoxApiClient.Str(t, "order_id"),
                UpstoxApiClient.Str(t, "instrument_token"),
                Symbol(t),
                UpstoxApiClient.Str(t, "transaction_type"),
                Num(t, "quantity") ?? 0,
                Num(t, "average_price"),
                UpstoxApiClient.Str(t, "exchange_timestamp"))).ToList();
    }

    // ---------------------------------------------------------------- parsing

    public static IReadOnlyList<UpstoxOrder> Orders(JsonElement array) =>
        array.ValueKind != JsonValueKind.Array
            ? []
            : array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(Order).ToList();

    public static UpstoxOrder Order(JsonElement o) => new(
        UpstoxApiClient.Str(o, "order_id"),
        UpstoxApiClient.Str(o, "exchange_order_id"),
        UpstoxApiClient.Str(o, "instrument_token"),
        Symbol(o),
        UpstoxApiClient.Str(o, "transaction_type"),
        UpstoxApiClient.Str(o, "order_type"),
        UpstoxApiClient.Str(o, "product"),
        Num(o, "quantity") ?? 0,
        Num(o, "price"),
        Num(o, "average_price"),
        Num(o, "filled_quantity"),
        Num(o, "pending_quantity"),
        UpstoxApiClient.Str(o, "status").ToLowerInvariant(),
        UpstoxApiClient.Str(o, "status_message"),
        UpstoxApiClient.Str(o, "tag"),
        UpstoxApiClient.Str(o, "order_timestamp"));

    /// <summary>"ofno-" and 12 random hex characters: unique, and well under Upstox's 40.</summary>
    public static string NewTag() => "ofno-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static string Symbol(JsonElement e)
    {
        string s = UpstoxApiClient.Str(e, "trading_symbol");
        return s.Length > 0 ? s : UpstoxApiClient.Str(e, "tradingsymbol");
    }

    private static decimal? Num(JsonElement e, string name)
    {
        string text = UpstoxApiClient.Str(e, name);
        return decimal.TryParse(text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal d) ? d : null;
    }

    private static void CheckOrderId(string orderId)
    {
        if (string.IsNullOrWhiteSpace(orderId) || !OrderIdPattern.IsMatch(orderId))
            throw new UpstoxOrderRefusedException("An Upstox order id is letters, digits and '-' only.");
    }

    // --------------------------------------------------------------- plumbing

    private async Task<JsonDocument> GetAsync(string pathAndQuery, string what, CancellationToken cancellationToken)
    {
        var (token, _) = await _account.ResolveTokenAsync(cancellationToken);
        return await SendAsync(HttpMethod.Get, _settings.CurrentValue.ApiBaseUrl, pathAndQuery, null, token, what, null, cancellationToken);
    }

    /// <param name="tag">Set on a placement only: a lost or unclear answer then becomes <see cref="UpstoxOrderUnknownException"/>.</param>
    private async Task<JsonDocument> SendAsync(HttpMethod method, string baseUrl, string pathAndQuery, object? body, string token, string what, string? tag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"{baseUrl.TrimEnd('/')}{pathAndQuery}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        string algo = _settings.CurrentValue.Orders.AlgoName.Trim();
        if (algo.Length > 0 && method != HttpMethod.Get) request.Headers.TryAddWithoutValidation("X-Algo-Name", algo);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        int status;
        string text;
        try
        {
            var http = _httpClientFactory.CreateClient(UpstoxApiClient.HttpClientName);
            using var response = await http.SendAsync(request, cancellationToken);
            status = (int)response.StatusCode;
            text = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException) && !cancellationToken.IsCancellationRequested)
        {
            if (tag is not null)
            {
                _logger.LogError("Upstox order {Tag}: no answer ({Type}). It may have been placed.", tag, ex.GetType().Name);
                throw new UpstoxOrderUnknownException(
                    $"Upstox did not answer the order ({ex.GetType().Name}). It may have been placed: look for tag {tag} in the order book before placing again.", tag);
            }
            throw new UpstoxApiException($"Upstox could not be reached for {what} ({ex.GetType().Name}). Try again in a minute.");
        }

        var doc = UpstoxApiClient.Parse(text);
        bool success = doc is not null
                       && (doc.RootElement.ValueKind == JsonValueKind.Array
                           || string.Equals(UpstoxApiClient.Str(doc.RootElement, "status"), "success", StringComparison.OrdinalIgnoreCase));
        if (status is >= 200 and < 300 && success) return doc!;

        var error = doc is null || doc.RootElement.ValueKind != JsonValueKind.Object ? null : UpstoxApiClient.ErrorOf(doc.RootElement);
        doc?.Dispose();

        if (status == 401 || error?.Code == UpstoxApiClient.InvalidTokenCode)
        {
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

        // A refusal is Upstox saying no. A server or gateway error, or an answer that
        // cannot be read, says nothing about the order: it may be at the exchange.
        if (tag is not null && LeavesOrderUnknown(status, error is not null))
        {
            _logger.LogError("Upstox order {Tag}: the answer (HTTP {Status}) does not say what became of it. It may have been placed.", tag, status);
            throw new UpstoxOrderUnknownException(
                $"Upstox answered HTTP {status}, which does not say what became of the order. It may have been placed: look for tag {tag} in the order book before placing again.", tag);
        }

        string hint = error?.Code switch
        {
            "UDAPI1154" => " The call came from an IP the Upstox app does not have as its static IP.",
            "UDAPI1156" => " The X-Algo-Name is not one the Upstox app lists; leave UPSTOX_ALGO_NAME empty unless the exchange approved the algo.",
            "UDAPI100074" => " Upstox takes orders only between 05:30 and 24:00 IST.",
            "UDAPI10005" => " Upstox's rate limit was reached.",
            _ => string.Empty,
        };
        string reason = error is null ? $"HTTP {status}" : $"{status}: {error.Describe()}";
        if (tag is not null) _logger.LogWarning("Upstox refused order {Tag} ({Reason}).", tag, reason);
        throw new UpstoxApiException($"Upstox refused {what} ({reason}).{hint}", error?.Code);
    }

    /// <summary>
    /// Whether a failed answer to a placement leaves the order's fate open: any
    /// 5xx (even with an error body), a request timeout, or a 2xx that is
    /// neither a success nor a stated error.
    /// </summary>
    private static bool LeavesOrderUnknown(int status, bool saysWhy) =>
        status >= 500 || status == 408 || (status is >= 200 and < 300 && !saysWhy);
}
