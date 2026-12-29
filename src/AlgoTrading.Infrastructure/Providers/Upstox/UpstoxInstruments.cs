using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>One index option as Upstox lists it, with what an order needs.</summary>
/// <param name="InstrumentKey">What Upstox orders name: "NSE_FO|36708".</param>
/// <param name="TickSize">In rupees (Upstox lists it in paise).</param>
public sealed record UpstoxInstrument(
    string InstrumentKey,
    string TradingSymbol,
    string Segment,
    string Underlying,
    DateOnly Expiry,
    decimal Strike,
    string OptionType,
    int LotSize,
    decimal TickSize,
    int? FreezeQuantity,
    bool Weekly);

/// <summary>
/// Upstox's instrument list, kept for the day: the index options of NSE_FO and
/// BSE_FO, so a desk symbol ("NSE:NIFTY25DEC26000CE") can be turned into the
/// instrument key an Upstox order names.
/// </summary>
/// <remarks>
/// <para>From Upstox's documentation, read on 2026-12-21: the lists are gzipped
/// JSON at assets.upstox.com, refreshed about 06:00 IST, with no expired
/// contracts in them; <c>instrument_key</c> is the identifier to use
/// (<c>exchange_token</c> is reused after expiry); <c>expiry</c> is a 13-digit
/// number, read here as epoch milliseconds (the documented sample decodes to
/// 23:59:59 IST on its symbol's expiry day).</para>
/// <para>Only options on the index underlyings below are kept: the desk buys
/// index options and nothing else, so a stock option can never be resolved.</para>
/// </remarks>
public sealed class UpstoxInstruments
{
    /// <summary>The HTTP client for the lists: public files, no token, so plain.</summary>
    public const string HttpClientName = "upstox-instruments";

    /// <summary>
    /// The name every request for the lists carries. assets.upstox.com answers
    /// HTTP 403 to a request with no User-Agent, and .NET sends none by itself.
    /// </summary>
    public const string UserAgent = "trading-desk/1.0";

    /// <summary>The underlyings whose options are kept.</summary>
    public static readonly IReadOnlySet<string> IndexUnderlyings =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NIFTY", "BANKNIFTY", "FINNIFTY", "MIDCPNIFTY", "SENSEX", "BANKEX" };

    private static readonly TimeZoneInfo Ist = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    /// <summary>Upstox's lists are rebuilt about 06:00 IST; one read after 06:30 is the day's.</summary>
    private static readonly TimeSpan FreshFrom = new(6, 30, 0);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<UpstoxSettings> _settings;
    private readonly ILogger<UpstoxInstruments> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Lookup? _lookup;

    public UpstoxInstruments(IHttpClientFactory httpClientFactory, IOptionsMonitor<UpstoxSettings> settings, ILogger<UpstoxInstruments> logger, TimeProvider? time = null)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>When the list in memory was read, and how many options it holds; null before the first read.</summary>
    public (DateTime ReadUtc, int Count)? Loaded => _lookup is { } l ? (l.ReadUtc, l.Count) : null;

    /// <summary>The Upstox instrument for a desk option symbol, or null when Upstox lists no such contract.</summary>
    /// <exception cref="UpstoxApiException">The list could not be read.</exception>
    public async Task<UpstoxInstrument?> ResolveAsync(string symbol, CancellationToken cancellationToken)
    {
        var lookup = await EnsureAsync(cancellationToken);
        return lookup.Resolve(symbol);
    }

    private async Task<Lookup> EnsureAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_lookup is { } current && !IsStale(current.ReadUtc, now)) return current;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_lookup is { } again && !IsStale(again.ReadUtc, now)) return again;

            var settings = _settings.CurrentValue;
            var all = new List<UpstoxInstrument>();
            all.AddRange(await ReadAsync(settings.NseInstrumentsUrl, cancellationToken));
            all.AddRange(await ReadAsync(settings.BseInstrumentsUrl, cancellationToken));
            _lookup = new Lookup(all, now);
            _logger.LogInformation("Upstox instruments read: {Count} index options.", all.Count);
            return _lookup;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A list read before today's 06:30 IST is yesterday's (or older), and its contracts may have expired.</summary>
    public static bool IsStale(DateTime readUtc, DateTime nowUtc)
    {
        var now = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, Ist);
        var freshFrom = now.TimeOfDay >= FreshFrom ? now.Date + FreshFrom : now.Date.AddDays(-1) + FreshFrom;
        return TimeZoneInfo.ConvertTimeFromUtc(readUtc, Ist) < freshFrom;
    }

    private async Task<IReadOnlyList<UpstoxInstrument>> ReadAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            var http = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new UpstoxApiException($"Upstox's instrument list could not be read (HTTP {(int)response.StatusCode}).");
            await using var raw = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var unzipped = new GZipStream(raw, CompressionMode.Decompress);
            return await ParseAsync(unzipped, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException
                                       || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new UpstoxApiException($"Upstox's instrument list could not be read ({ex.GetType().Name}).");
        }
    }

    /// <summary>The index options in one list (a JSON array of instruments), read as it streams.</summary>
    public static async Task<IReadOnlyList<UpstoxInstrument>> ParseAsync(Stream json, CancellationToken cancellationToken)
    {
        var kept = new List<UpstoxInstrument>();
        await foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<Row>(json, RowOptions, cancellationToken))
        {
            if (row?.ToInstrument() is { } instrument) kept.Add(instrument);
        }
        return kept;
    }

    private static readonly JsonSerializerOptions RowOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private sealed class Row
    {
        [JsonPropertyName("segment")] public string? Segment { get; set; }
        [JsonPropertyName("instrument_type")] public string? InstrumentType { get; set; }
        [JsonPropertyName("underlying_symbol")] public string? UnderlyingSymbol { get; set; }
        [JsonPropertyName("instrument_key")] public string? InstrumentKey { get; set; }
        [JsonPropertyName("trading_symbol")] public string? TradingSymbol { get; set; }
        [JsonPropertyName("expiry")] public long? Expiry { get; set; }
        [JsonPropertyName("strike_price")] public decimal? StrikePrice { get; set; }
        [JsonPropertyName("lot_size")] public decimal? LotSize { get; set; }
        [JsonPropertyName("tick_size")] public decimal? TickSize { get; set; }
        [JsonPropertyName("freeze_quantity")] public decimal? FreezeQuantity { get; set; }
        [JsonPropertyName("weekly")] public bool? Weekly { get; set; }

        public UpstoxInstrument? ToInstrument()
        {
            if (Segment is not ("NSE_FO" or "BSE_FO") || InstrumentType is not ("CE" or "PE")) return null;
            if (string.IsNullOrWhiteSpace(UnderlyingSymbol) || !IndexUnderlyings.Contains(UnderlyingSymbol)) return null;
            if (string.IsNullOrWhiteSpace(InstrumentKey) || Expiry is not { } ms || StrikePrice is not { } strike || LotSize is not { } lot || lot <= 0) return null;

            var expiry = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, Ist));
            // Upstox lists the tick in paise (5.0 for an index option); a value
            // under one rupee is taken as rupees already.
            decimal tick = TickSize is { } t && t > 0 ? (t >= 1 ? t / 100m : t) : 0.05m;
            return new UpstoxInstrument(
                InstrumentKey.Trim(),
                TradingSymbol?.Trim() ?? string.Empty,
                Segment,
                UnderlyingSymbol.Trim().ToUpperInvariant(),
                expiry,
                strike,
                InstrumentType,
                (int)lot,
                tick,
                FreezeQuantity is { } f && f > 0 ? (int)f : null,
                Weekly ?? false);
        }
    }

    /// <summary>The day's options, indexed the way a desk symbol is resolved.</summary>
    public sealed class Lookup
    {
        private readonly Dictionary<(string Segment, string Underlying, string Type, decimal Strike), List<UpstoxInstrument>> _byContract = new();

        public Lookup(IEnumerable<UpstoxInstrument> instruments, DateTime readUtc)
        {
            ReadUtc = readUtc;
            foreach (var i in instruments)
            {
                var key = (i.Segment, i.Underlying, i.OptionType, i.Strike);
                if (!_byContract.TryGetValue(key, out var list)) _byContract[key] = list = [];
                list.Add(i);
                Count++;
            }
        }

        public DateTime ReadUtc { get; }

        public int Count { get; }

        /// <summary>
        /// A FYERS-grammar option symbol to its Upstox instrument. A weekly symbol
        /// names its expiry day; a monthly one names only its month, so the
        /// month's last listed expiry is the one.
        /// </summary>
        public UpstoxInstrument? Resolve(string? symbol)
        {
            var parsed = UnderlyingCatalog.ParseOptionSymbol(symbol);
            if (parsed?.Expiry is not { } expiry) return null;

            string exchange = symbol!.Contains(':') ? symbol[..symbol.IndexOf(':')].Trim().ToUpperInvariant() : "NSE";
            string segment = exchange == "BSE" ? "BSE_FO" : "NSE_FO";
            if (!_byContract.TryGetValue((segment, parsed.Underlying, parsed.OptionType, parsed.Strike), out var candidates)) return null;

            return parsed.IsWeekly
                ? candidates.FirstOrDefault(i => i.Expiry == expiry)
                : candidates.Where(i => i.Expiry.Year == expiry.Year && i.Expiry.Month == expiry.Month)
                    .OrderByDescending(i => i.Expiry)
                    .FirstOrDefault();
        }
    }
}
