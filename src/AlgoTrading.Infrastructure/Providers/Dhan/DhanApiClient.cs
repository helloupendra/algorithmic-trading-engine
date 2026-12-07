using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>Dhan's published request limits, as the classes a call belongs to.</summary>
public enum DhanRateClass
{
    /// <summary>Data APIs (history): 5 requests a second.</summary>
    Data,

    /// <summary>Market quote: 1 request a second.</summary>
    Quote,

    /// <summary>Option chain and its expiry list: one request every 3 seconds.</summary>
    OptionChain,
}

/// <summary>
/// Paces calls per <see cref="DhanRateClass"/>, process-wide. A singleton: the
/// limits are per account, so two requests on different scopes still count
/// against the same budget.
/// </summary>
public sealed class DhanRateGate
{
    private static readonly IReadOnlyDictionary<DhanRateClass, TimeSpan> Published = new Dictionary<DhanRateClass, TimeSpan>
    {
        // A little slower than the published limit, so clock jitter on either
        // side never turns a paced call into a refused one.
        [DhanRateClass.Data] = TimeSpan.FromMilliseconds(220),
        [DhanRateClass.Quote] = TimeSpan.FromMilliseconds(1100),
        [DhanRateClass.OptionChain] = TimeSpan.FromMilliseconds(3100),
    };

    /// <summary>The spacing the gate keeps between two option-chain calls.</summary>
    public static TimeSpan ChainSpacing => Published[DhanRateClass.OptionChain];

    private readonly IReadOnlyDictionary<DhanRateClass, TimeSpan> _spacing;
    private readonly TimeProvider _time;
    private readonly DhanRequestCounter _counter;

    public DhanRateGate() : this(Published) { }

    /// <summary>The gate the API runs: Dhan's published spacing, and the chain window from configuration.</summary>
    public DhanRateGate(IOptions<DhanSettings> settings)
        : this(Published,
            chainCallsPerWindow: settings.Value.ChainPoller.ChainCallsPerRound,
            chainWindow: TimeSpan.FromSeconds(settings.Value.ChainPoller.ChainWindowSeconds))
    {
    }

    /// <summary>
    /// The same gate at another pace, for tests that prove calls share it
    /// without waiting three real seconds a chain.
    /// </summary>
    internal DhanRateGate(
        IReadOnlyDictionary<DhanRateClass, TimeSpan> spacing,
        TimeProvider? time = null,
        int chainCallsPerWindow = 10,
        TimeSpan? chainWindow = null)
    {
        _spacing = spacing;
        _time = time ?? TimeProvider.System;
        _counter = new DhanRequestCounter(_time);
        ChainCalls = new DhanCallWindow(chainCallsPerWindow, chainWindow ?? TimeSpan.FromSeconds(60), _time);
    }

    /// <summary>
    /// Every option-chain call this process sent, in the window Dhan counts them
    /// in. Only recorded here: the index chains are never held by it, and the
    /// stock chains ask it before each call (<see cref="DhanStockChainRecorder"/>).
    /// </summary>
    public DhanCallWindow ChainCalls { get; }

    /// <summary>Requests sent to Dhan today (IST), by class, since this process started.</summary>
    public DhanRequestCount Today() => _counter.Today();

    private readonly Dictionary<DhanRateClass, SemaphoreSlim> _gates =
        Enum.GetValues<DhanRateClass>().ToDictionary(c => c, _ => new SemaphoreSlim(1, 1));

    private readonly ConcurrentDictionary<DhanRateClass, long> _completed = new();

    // Callers of the normal priority waiting for each class's slot, so a
    // background caller can step aside for them.
    private readonly int[] _waiting = new int[Enum.GetValues<DhanRateClass>().Length];

    /// <summary>How long a background call waits before asking again after stepping aside.</summary>
    internal static readonly TimeSpan BackgroundRetry = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Holds the class's slot through the HTTP exchange, then spaces the next
    /// call from its completion. Preparing a request or scheduling its send
    /// can take arbitrarily long; reserving a timestamp before that allowed
    /// the next request to arrive too soon. Failures also consume a slot.
    /// </summary>
    /// <param name="background">
    /// Work that can wait (the five-year backfill): it takes the slot only when
    /// no other caller is waiting for it, so the desk's own calls never queue
    /// behind it for more than the one exchange already in flight.
    /// </param>
    public async Task<T> SendAsync<T>(DhanRateClass rateClass, Func<Task<T>> send, CancellationToken cancellationToken, bool background = false)
    {
        var gate = _gates[rateClass];
        if (background)
        {
            while (true)
            {
                await gate.WaitAsync(cancellationToken);
                if (Volatile.Read(ref _waiting[(int)rateClass]) == 0) break;
                gate.Release();
                await Task.Delay(BackgroundRetry, _time, cancellationToken);
            }
        }
        else
        {
            Interlocked.Increment(ref _waiting[(int)rateClass]);
            try
            {
                await gate.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting[(int)rateClass]);
            }
        }

        bool attempted = false;
        try
        {
            // Wall-clock corrections must not shorten the broker's interval.
            while (_completed.TryGetValue(rateClass, out long completed))
            {
                var wait = _spacing[rateClass] - _time.GetElapsedTime(completed);
                if (wait <= TimeSpan.Zero) break;
                await Task.Delay(wait, _time, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            attempted = true;
            _counter.Record(rateClass);
            if (rateClass == DhanRateClass.OptionChain) ChainCalls.Record();
            return await send();
        }
        finally
        {
            if (attempted) _completed[rateClass] = _time.GetTimestamp();
            gate.Release();
        }
    }
}

/// <summary>
/// "At most <see cref="Limit"/> calls in any <see cref="Span"/>": the send times
/// of the last <see cref="Limit"/> calls, and how long one more would have to
/// wait. Monotonic time, like the gate, so a wall-clock correction cannot open
/// it early. Thread-safe.
/// </summary>
public sealed class DhanCallWindow
{
    private readonly object _lock = new();
    private readonly Queue<long> _sent = new();
    private readonly TimeProvider _time;

    public DhanCallWindow(int limit, TimeSpan span, TimeProvider? time = null)
    {
        Limit = Math.Max(1, limit);
        Span = span > TimeSpan.Zero ? span : TimeSpan.FromSeconds(1);
        _time = time ?? TimeProvider.System;
    }

    public int Limit { get; }

    public TimeSpan Span { get; }

    /// <summary>Records a call sent now.</summary>
    public void Record()
    {
        lock (_lock)
        {
            _sent.Enqueue(_time.GetTimestamp());
            while (_sent.Count > Limit) _sent.Dequeue();
        }
    }

    /// <summary>
    /// How long one more call must wait for the window to have room; zero when it
    /// may go now. It may go once the <see cref="Limit"/>-th most recent call is a
    /// whole <see cref="Span"/> old.
    /// </summary>
    public TimeSpan WaitBeforeNext()
    {
        lock (_lock)
        {
            if (_sent.Count < Limit) return TimeSpan.Zero;
            var age = _time.GetElapsedTime(_sent.Peek());
            return age >= Span ? TimeSpan.Zero : Span - age;
        }
    }

    /// <summary>Calls sent within the last <see cref="Span"/>.</summary>
    public int InSpan()
    {
        lock (_lock)
        {
            long now = _time.GetTimestamp();
            return _sent.Count(sent => _time.GetElapsedTime(sent, now) < Span);
        }
    }
}

/// <summary>Requests sent to Dhan on one IST day, by rate class, as one process counts them.</summary>
public sealed record DhanRequestCount(DateOnly Day, long Data, long Quote, long OptionChain)
{
    public long Total => Data + Quote + OptionChain;
}

/// <summary>
/// Counts every request the gate lets through against the IST day it was sent
/// on: Dhan's quota of 100,000 data requests a day is per account. In memory,
/// so a restart starts the day's count again; a second host on the same
/// account is not seen.
/// </summary>
internal sealed class DhanRequestCounter(TimeProvider time)
{
    private readonly object _lock = new();
    private DateOnly _day;
    private long _data, _quote, _chain;

    public void Record(DhanRateClass rateClass)
    {
        lock (_lock)
        {
            Roll();
            switch (rateClass)
            {
                case DhanRateClass.Data: _data++; break;
                case DhanRateClass.Quote: _quote++; break;
                case DhanRateClass.OptionChain: _chain++; break;
            }
        }
    }

    public DhanRequestCount Today()
    {
        lock (_lock)
        {
            Roll();
            return new DhanRequestCount(_day, _data, _quote, _chain);
        }
    }

    private void Roll()
    {
        var today = IstTime.DateOf(time.GetUtcNow().UtcDateTime);
        if (today == _day) return;
        _day = today;
        _data = _quote = _chain = 0;
    }
}

/// <summary>A refusal from Dhan, with its error code when it sent one.</summary>
public sealed class DhanApiException : InvalidOperationException
{
    public DhanApiException(int httpStatus, string? code, string message) : base(message)
    {
        HttpStatus = httpStatus;
        Code = code;
    }

    /// <summary>The HTTP status; 0 when the request was never sent.</summary>
    public int HttpStatus { get; }

    /// <summary>Dhan's code, e.g. "DH-901", or the numeric key of a failed data answer, e.g. "814".</summary>
    public string? Code { get; }

    /// <summary>
    /// The token is missing, expired or revoked, or the client id is wrong:
    /// nothing else will work until it is replaced. DH-901 on the trading APIs;
    /// 807 (expired), 808 (authentication failed), 809 (invalid token) and 810
    /// (invalid client id) on the data APIs. Never a lapsed data plan, even when
    /// Dhan sends that with a 401 (14 Oct: "806: Data APIs not Subscribed" was
    /// read as a dead token, and the advice was to make a new one).
    /// </summary>
    public bool IsAuthFailure =>
        !IsNotSubscribed && (HttpStatus == 401 || Code is "DH-901" or "807" or "808" or "809" or "810");

    /// <summary>
    /// The account has no active data plan (DH-902 / 806). Distinct from an auth
    /// failure: a fresh token will not fix it, a subscription will.
    /// </summary>
    public bool IsNotSubscribed => Code is "DH-902" or "806";

    /// <summary>
    /// Dhan said "too many requests": HTTP 429, 805 on the data APIs, DH-904 on
    /// the trading APIs, RL001 on its rate-limit page. On 3 Dec 2026 an option
    /// chain over the limit came back as 429 with {"data":{"805":…}}.
    /// </summary>
    public bool IsRateLimited => HttpStatus == 429 || Code is "805" or "DH-904" or "RL001";

    /// <summary>
    /// Nothing more will work on this account until a person acts: a dead
    /// credential or a lapsed data plan. A caller that stops on this does not
    /// repeat the refusal for every symbol or underlying.
    /// </summary>
    public bool StopsEverything => IsAuthFailure || IsNotSubscribed;
}

/// <summary>
/// Every call to Dhan's REST API goes through here: the client id and access
/// token as headers, pacing, and one reading of both of Dhan's error shapes.
/// </summary>
public sealed class DhanApiClient
{
    private readonly DhanSettings _settings;
    private readonly IBrokerCredentialsProvider _credentials;
    private readonly IBrokerSessionStore _sessions;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DhanRateGate _gate;
    private readonly ILogger<DhanApiClient> _logger;

    // Dhan's request fields are case-sensitive and not uniform ("securityId" on
    // history, "UnderlyingScrip" on the option chain), so bodies are written
    // with the exact names and serialised without a naming policy.
    private static readonly JsonSerializerOptions BodyJson = new();

    public DhanApiClient(
        IOptions<DhanSettings> settings,
        IBrokerCredentialsProvider credentials,
        IBrokerSessionStore sessions,
        IHttpClientFactory httpClientFactory,
        DhanRateGate gate,
        ILogger<DhanApiClient> logger)
    {
        _settings = settings.Value;
        _credentials = credentials;
        _sessions = sessions;
        _httpClientFactory = httpClientFactory;
        _gate = gate;
        _logger = logger;
    }

    public Task<JsonDocument> PostAsync(string path, object body, DhanRateClass rateClass, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, path, body, rateClass, cancellationToken);

    /// <summary>
    /// A call from work that can wait: it gives its turn at the rate gate to any
    /// other caller waiting (<see cref="DhanRateGate.SendAsync{T}"/>).
    /// </summary>
    public Task<JsonDocument> PostInBackgroundAsync(string path, object body, DhanRateClass rateClass, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, path, body, rateClass, cancellationToken, background: true);

    public Task<JsonDocument> GetAsync(string path, DhanRateClass rateClass, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, path, null, rateClass, cancellationToken);

    private async Task<JsonDocument> SendAsync(
        HttpMethod method, string path, object? body, DhanRateClass rateClass, CancellationToken cancellationToken, bool background = false)
    {
        var (clientId, token) = await ResolveTokenAsync(cancellationToken);
        var (status, text, succeeded) = await ExchangeAsync(method, path, body, rateClass, clientId, token.Value, background, cancellationToken);

        if (!succeeded)
        {
            var failure = Describe(status, text);
            _logger.LogWarning("Dhan {Method} {Path} failed: {Message}", method, path, failure.Message);
            await NoteIfTokenRefusedAsync(failure, clientId, token, cancellationToken);
            throw failure;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "null" : text);
        }
        catch (JsonException)
        {
            throw new DhanApiException(status, null, $"Dhan answered {path} with something that is not JSON: {Trim(text)}");
        }

        // A 200 can still carry {"status":"failed"}: the data APIs report a bad
        // request that way as well as with a 400.
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String &&
            string.Equals(s.GetString(), "failed", StringComparison.OrdinalIgnoreCase))
        {
            document.Dispose();
            var failure = Describe(status, text);
            await NoteIfTokenRefusedAsync(failure, clientId, token, cancellationToken);
            throw failure;
        }

        return document;
    }

    private async Task<(int Status, string Text, bool Succeeded)> ExchangeAsync(
        HttpMethod method, string path, object? body, DhanRateClass rateClass, string clientId, string token, bool background, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"{_settings.ApiBaseUrl.TrimEnd('/')}{path}");
        request.Headers.TryAddWithoutValidation("access-token", token);
        request.Headers.TryAddWithoutValidation("client-id", clientId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, BodyJson), Encoding.UTF8, "application/json");
        }

        var http = _httpClientFactory.CreateClient(DhanProvider.Key);
        using var response = await _gate.SendAsync(rateClass, () => http.SendAsync(request, cancellationToken), cancellationToken, background);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        return ((int)response.StatusCode, text, response.IsSuccessStatusCode);
    }

    /// <summary>
    /// Records a sign-in token Dhan ended before its 24 hours, so it reads as not
    /// signed in instead of "authenticated" until the clock runs out, and the
    /// no-token alarm can fire. Ended early by a token made on web.dhan.co, a
    /// renewal, or a revocation.
    /// </summary>
    /// <remarks>
    /// One refusal is not the verdict, because blanking a live token would cut off
    /// the feed's next reconnect. Dhan's profile is asked about the same token, and
    /// only a second refusal counts. Never hides the refusal it was called for: a
    /// failure in here is only logged.
    /// </remarks>
    private async Task NoteIfTokenRefusedAsync(DhanApiException failure, string clientId, DhanToken token, CancellationToken cancellationToken)
    {
        if (!failure.IsAuthFailure || token.Source != SignInTokenSource) return;

        try
        {
            var (status, text, _) = await ExchangeAsync(HttpMethod.Get, "/profile", null, DhanRateClass.Data, clientId, token.Value, background: false, cancellationToken);
            if (!Describe(status, text).IsAuthFailure)
            {
                _logger.LogWarning("Dhan refused one call ({Message}), but its profile did not refuse the same token; the session is left as it is.", failure.Message);
                return;
            }

            if (await _sessions.MarkTokenRefusedAsync(DhanProvider.Key, token.Value, cancellationToken))
            {
                _logger.LogWarning("Dhan refused the sign-in token that was due to last until {Ends:u}; the session now reads as not signed in.", token.ExpiresUtc);
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("Could not confirm or record that Dhan refused the token ({Type}: {Message}).", ex.GetType().Name, ex.Message);
        }
    }

    private const string SignInTokenSource = "sign-in";

    /// <summary>Where the token in use came from, and until when it is good.</summary>
    public sealed record DhanToken(string Value, string Source, DateTime? ExpiresUtc);

    /// <summary>
    /// The client id and the token to call Dhan with: the session from the daily
    /// sign-in while it is valid, otherwise a token pasted into configuration.
    /// </summary>
    public async Task<(string ClientId, DhanToken Token)> ResolveTokenAsync(CancellationToken cancellationToken = default)
    {
        var creds = await _credentials.GetAsync(DhanProvider.Key, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(creds.ClientId))
        {
            throw new DhanApiException(0, null,
                "Dhan has no client id. Add it to the Dhan section of appsettings.Local.json (ClientId) or on the Connectors page.");
        }

        var session = await _sessions.GetForProviderAsync(DhanProvider.Key, cancellationToken);
        if (session is { IsAuthenticated: true } && !string.IsNullOrWhiteSpace(session.AccessToken))
        {
            return (creds.ClientId.Trim(), new DhanToken(session.AccessToken, SignInTokenSource, session.ExpiresAtUtc));
        }

        string configured = _settings.AccessToken.Trim();
        string expiredNote = string.Empty;
        if (configured.Length > 0)
        {
            // A pasted token is a JWT with its own end. Past it, Dhan still
            // accepts the feed's socket and then drops it without a reason, so a
            // dead one served here looked like a flaky feed: on 16 Sep the feed
            // reconnected on it 238 times, until Dhan blocked the client id.
            var ends = DhanJwt.ExpiresUtc(configured);
            if (ends is not { } end || end > DateTime.UtcNow.AddSeconds(60))
                return (creds.ClientId.Trim(), new DhanToken(configured, "configuration", ends));

            expiredNote = $" The token in the configuration (DHAN_ACCESS_TOKEN) expired on {end.AddMinutes(330):dd MMM HH:mm} IST.";
        }

        throw new DhanApiException(401, null,
            "Dhan is not signed in. Press Connect on the Dhan connector page (once a day), or set Dhan:AccessToken." + expiredNote);
    }

    /// <summary>
    /// Reads either of Dhan's error shapes: {"errorType","errorCode","errorMessage"},
    /// or {"data":{"814":"Invalid Request"},"status":"failed"}.
    /// </summary>
    internal static DhanApiException Describe(int status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errorCode", out var code))
            {
                string c = code.ToString();
                string type = root.TryGetProperty("errorType", out var t) ? t.ToString() : string.Empty;
                string message = root.TryGetProperty("errorMessage", out var m) ? m.ToString() : string.Empty;
                return Build(status, c, $"{c} {type}: {message}".Trim());
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in data.EnumerateObject())
                {
                    return Build(status, property.Name, $"{property.Name}: {property.Value}");
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON; the body itself is the message.
        }

        return Build(status, null, $"Dhan request failed ({status}): {Trim(body)}");
    }

    private static DhanApiException Build(int status, string? code, string message)
    {
        var failure = new DhanApiException(status, code, message);
        // Before the token: Dhan can answer a lapsed plan with a 401.
        if (failure.IsNotSubscribed)
        {
            return new DhanApiException(status, code,
                $"Dhan's Data API subscription is not active ({message}). Renew Data APIs in your Dhan account; a new token will not help.");
        }

        if (failure.IsAuthFailure)
        {
            return new DhanApiException(status, code,
                $"Dhan rejected the access token or client id ({message}). A console token lasts 24 hours; generate a new one.");
        }

        return failure;
    }

    private static string Trim(string body) =>
        string.IsNullOrWhiteSpace(body) ? "no message" : (body.Length > 200 ? body[..200] : body);
}

/// <summary>The end of a Dhan token, read from the token itself.</summary>
internal static class DhanJwt
{
    /// <summary>
    /// The <c>exp</c> claim of a JWT, or null when the text is not one. The
    /// signature is not checked: this only decides whether sending the token is
    /// worth a call, and Dhan is still the judge of whether it is valid.
    /// </summary>
    public static DateTime? ExpiresUtc(string token) => JwtExpiry.ExpiresUtc(token);
}
