using System.Collections.Concurrent;
using System.Globalization;
using AlgoTrading.Api.Configuration;
using AlgoTrading.Api.Services.LiveTrading;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.LiveData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Upstox;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.SparePrices;

/// <summary>
/// The price of an open position while the feed is silent, read from Upstox.
/// </summary>
/// <remarks>
/// A script's stop, trail and time exit are decided on the index's ticks, and a
/// live exit needs an option quote at most 15 s old. When the whole feed stopped
/// (1 Dec 2026: 53 minutes) neither came, and only the SL order at the broker,
/// 50% under the entry, was left. The owner, 24 Dec: once the feed has sent
/// nothing for 30 s, the index and the open position's contract, and nothing
/// else, come from Upstox, for exits only, until the feed is back.
///
/// Every 2 s, only while an index option is held:
///
///   - A symbol is silent when its last stored quote from any other source is
///     older than 30 s. One quote from the feed ends it.
///   - Upstox does not say how old a price is (<see cref="UpstoxQuote"/>), so its
///     answer is believed only while something in it has changed within the last
///     20 s: a halted exchange's last price must not be published as this moment's.
///   - The price is published as a tick marked <c>isSpare</c>. Scripts exit on it
///     and open nothing, and nothing that watches the feed takes it for the feed.
///
/// Without an Upstox sign-in nothing is published and an alert says so.
/// Upstox allows 2,000 calls in 30 minutes; one every 2 s is 900.
/// </remarks>
public sealed class SparePriceService : BackgroundService
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);

    /// <summary>The longest gap in NIFTY's ticks on an ordinary day of December 2026 was 23.5 s.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(30);

    /// <summary>Prices of an exchange that have all stood still this long are not believed.</summary>
    public static readonly TimeSpan StillAfter = TimeSpan.FromSeconds(20);

    /// <summary>An index is without any price once the backup has given none for this long.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(20);

    /// <summary>After a failed read. Short enough that one failure does not age a quote past the 15 s a live exit accepts.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Between two attempts at a contract's key: the first of the day downloads Upstox's list.</summary>
    public static readonly TimeSpan LearnAgainAfter = TimeSpan.FromSeconds(30);

    /// <summary>Between two alerts, so a feed that comes and goes does not send one each time.</summary>
    public static readonly TimeSpan SayAgainAfter = TimeSpan.FromMinutes(1);

    private static readonly TimeZoneInfo Ist = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    private readonly IOptionsMonitor<SparePriceOptions> _options;
    private readonly IMarketSessionService _sessions;
    private readonly ISparePriceSource _source;
    private readonly ISparePriceSink _sink;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SparePriceService> _logger;
    private readonly TimeProvider _time;

    private readonly Dictionary<string, Watch> _watch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _closedUtc = new(StringComparer.Ordinal);
    private DateTime? _startedUtc;

    // Contract symbol -> Upstox key, learned beside the loop.
    private readonly ConcurrentDictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _notListed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refusedKeys = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _learnAgainUtc;

    // The last answer, to see whether the next one moved.
    private readonly Dictionary<string, UpstoxQuote> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _movedUtc = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _readUtc;
    private DateTime _askAgainUtc;
    private string _whyNot = string.Empty;
    private bool _notSignedIn;

    private DateTime? _silentSeenUtc;
    private DateTime? _spareUtc;
    private State _said = State.Feed;
    private DateTime _saidUtc;
    private string _saidOf = string.Empty;
    private IReadOnlyList<string> _saidSymbols = [];

    public SparePriceService(
        IOptionsMonitor<SparePriceOptions> options,
        IMarketSessionService sessions,
        ISparePriceSource source,
        ISparePriceSink sink,
        IServiceScopeFactory scopes,
        ILogger<SparePriceService> logger,
        TimeProvider? time = null)
    {
        _options = options;
        _sessions = sessions;
        _source = source;
        _sink = sink;
        _scopes = scopes;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Where an open position's index gets its price.</summary>
    private enum State { Feed, Spare, Nowhere }

    /// <summary>A symbol an open position needs a price for.</summary>
    private sealed class Watch(string symbol, UpstoxIndex index, DateTime firstSeenUtc)
    {
        public string Symbol { get; } = symbol;
        public UpstoxIndex Index { get; } = index;
        public bool IsIndex { get; } = symbol == index.DeskSymbol;
        public string Exchange { get; } = symbol[..symbol.IndexOf(':')];
        public DateTime FirstSeenUtc { get; } = firstSeenUtc;
        public LiveQuoteLatest? Row { get; set; }

        /// <summary>The last quote that did not come from here, and whose it was.</summary>
        public DateTime? FeedUtc { get; set; }
        public string FeedKey { get; set; } = string.Empty;
    }

    /// <summary>The alerts sent so far; completed when none is on its way. They never hold up the prices.</summary>
    internal Task AlertsSent { get; private set; } = Task.CompletedTask;

    /// <summary>The contract keys being looked up; completed when none are.</summary>
    internal Task KeysLearned { get; private set; } = Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SPARE PRICE: {State}", _options.CurrentValue.Enabled
            ? $"on: with a position open and the feed silent for {SilentAfter.TotalSeconds:0} s, its index and contract come from Upstox every {CheckEvery.TotalSeconds:0} s, for exits only."
            : "switched off (SparePrice:Enabled=false).");

        using var timer = new PeriodicTimer(CheckEvery, _time);
        try
        {
            do
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "SPARE PRICE: a check did not complete; the next one runs in {Every:0} s.", CheckEvery.TotalSeconds);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>One check. Public so the rules can be driven check by check under a fake clock.</summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (!_options.CurrentValue.Enabled) return;

        var now = _time.GetUtcNow().UtcDateTime;
        _startedUtc ??= now;
        await FollowAsync(now, cancellationToken);
        LearnKeys(now, cancellationToken);

        var silent = _watch.Values.Where(w => IsOpen(w.Symbol, now) && now - SilentSince(w) > SilentAfter).ToList();
        if (silent.Count == 0)
        {
            ForgetReadings();
        }
        else if (now >= _askAgainUtc)
        {
            var ticks = await ReadAsync(silent, now, cancellationToken);
            if (ticks.Count > 0 && await PublishAsync(ticks, now, cancellationToken)
                && silent.Any(w => w.IsIndex && ticks.Any(t => t.Symbol == w.Symbol))) _spareUtc = now;
        }

        Report(silent.Where(w => w.IsIndex).ToList(), now);
    }

    // ------------------------------------------------------------------ what is needed

    /// <summary>The index options held in the paper books and through the live router, each with its index.</summary>
    private async Task FollowAsync(DateTime now, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();

        var paper = await HeldOnPaper(db).ToListAsync(cancellationToken);
        var live = await HeldLive(db, DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, Ist))).ToListAsync(cancellationToken);

        var needed = new Dictionary<string, UpstoxIndex>(StringComparer.Ordinal);
        foreach (string symbol in paper.Union(live))
        {
            if (!symbol.Contains(':') || UpstoxIndices.ByUnderlying(UnderlyingCatalog.ParseOptionSymbol(symbol)?.Underlying) is not { } index) continue;
            needed[symbol] = index;
            needed[index.DeskSymbol] = index;
        }

        foreach (string gone in _watch.Keys.Where(s => !needed.ContainsKey(s)).ToList()) _watch.Remove(gone);
        if (needed.Count == 0) return;
        foreach (var (symbol, index) in needed) _watch.TryAdd(symbol, new Watch(symbol, index, now));

        var symbols = needed.Keys.ToList();
        var rows = await db.LiveQuotesLatest.AsNoTracking().Where(q => symbols.Contains(q.Symbol)).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var watch = _watch[row.Symbol];
            watch.Row = row;
            if (string.Equals(row.SourceKey, UpstoxProvider.Key, StringComparison.OrdinalIgnoreCase)) continue;
            watch.FeedUtc = Utc(row.UpdatedUtc);
            watch.FeedKey = row.SourceKey;
        }
    }

    internal static IQueryable<string> HeldOnPaper(TradingDbContext db) =>
        from p in db.PaperPositions.AsNoTracking()
        join r in db.SimulationRuns on p.SimulationRunId equals r.Id
        where p.Status == "Open" && r.Mode == StrategyRunControl.LivePaperMode
        group p by p.Symbol into held
        select held.Key;

    /// <summary>As the router watches them: a shadow position is only ever the day's.</summary>
    internal static IQueryable<string> HeldLive(TradingDbContext db, DateOnly today) => db.LivePositions.AsNoTracking()
        .Where(p => p.Status == "Open" && p.Quantity > 0 && (p.Mode == UpstoxVenue.ModeName || p.TradingDay == today))
        .Select(p => p.Symbol).Distinct();

    /// <summary>
    /// The feed's last quote, but never before this service started or saw the market closed:
    /// at the open, and after a restart, the feed gets its 30 s first.
    /// </summary>
    private DateTime SilentSince(Watch watch)
    {
        var since = watch.FeedUtc ?? watch.FirstSeenUtc;
        if (_startedUtc is { } started && started > since) since = started;
        return _closedUtc.TryGetValue(MarketOf(watch.Symbol), out var closed) && closed > since ? closed : since;
    }

    /// <summary>The market's own hours: from 7 Dec 2026 the options trade to 15:45 and the index stops at 15:30.</summary>
    private bool IsOpen(string symbol, DateTime now)
    {
        bool open = _sessions.IsMarketOpen(now, symbol[..symbol.IndexOf(':')], EquityMarketHours.SegmentOf(symbol));
        if (!open) _closedUtc[MarketOf(symbol)] = now;
        return open;
    }

    private static string MarketOf(string symbol) => $"{symbol[..symbol.IndexOf(':')]} {EquityMarketHours.SegmentOf(symbol)}";

    // ------------------------------------------------------------------ reading Upstox

    private void LearnKeys(DateTime now, CancellationToken cancellationToken)
    {
        if (now < _learnAgainUtc || !KeysLearned.IsCompleted) return;
        var unknown = _watch.Values.Where(w => !w.IsIndex && !_keys.ContainsKey(w.Symbol)).Select(w => w.Symbol).ToList();
        if (unknown.Count == 0) return;

        // Beside the loop, and as soon as the position is there: the day's first look-up downloads a list.
        _learnAgainUtc = now + LearnAgainAfter;
        KeysLearned = Task.Run(async () =>
        {
            try
            {
                foreach (string symbol in unknown)
                {
                    if (await _source.ContractKeyAsync(symbol, cancellationToken) is { } key) _keys[symbol] = key;
                    else if (_notListed.TryAdd(symbol, true))
                        _logger.LogWarning("SPARE PRICE: Upstox lists no contract for {Symbol}; it would have no backup price.", symbol);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("SPARE PRICE: the Upstox contract could not be looked up: {Why}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        }, CancellationToken.None);
    }

    /// <summary>The silent symbols' prices, as ticks. The index is always asked too: it moves every second while its exchange trades.</summary>
    private async Task<IReadOnlyList<UpsertLiveTickRequest>> ReadAsync(List<Watch> silent, DateTime now, CancellationToken cancellationToken)
    {
        var exchanges = silent.Select(w => w.Exchange).ToHashSet(StringComparer.Ordinal);
        var asked = _watch.Values.Where(w => silent.Contains(w) || (w.IsIndex && exchanges.Contains(w.Exchange)))
            .Select(w => (Watch: w, Key: KeyOf(w)))
            .Where(x => x.Key is not null && !_refusedKeys.Contains(x.Key))
            .ToList();
        if (asked.Count == 0) return [];

        IReadOnlyDictionary<string, UpstoxQuote> quotes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            quotes = await QuotesAsync(asked.Select(x => x.Key!).Distinct().ToList(), timeout.Token);
            _notSignedIn = false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Failed(ex switch
            {
                UpstoxApiException => ex.Message,
                OperationCanceledException => $"Upstox did not answer within {ReadTimeout.TotalSeconds:0} s.",
                _ => $"its answer could not be read ({ex.GetType().Name}).",
            }, ex is UpstoxApiException { IsAuthFailure: true }, now);
            return [];
        }

        // What an answer from before a long gap says about movement is out of date.
        if (now - _readUtc > StillAfter) ForgetReadings();
        _readUtc = now;
        foreach (var (watch, key) in asked)
        {
            if (!quotes.TryGetValue(key!, out var quote)) continue;
            if (_last.TryGetValue(key!, out var before) && before != quote) _movedUtc[watch.Exchange] = now;
            _last[key!] = quote;
        }

        var ticks = new List<UpsertLiveTickRequest>();
        foreach (var (watch, key) in asked.Where(x => silent.Contains(x.Watch)))
        {
            if (!quotes.TryGetValue(key!, out var quote))
                _whyNot = $"Upstox sent no price for {watch.Symbol}.";
            else if (!_movedUtc.TryGetValue(watch.Exchange, out var moved) || now - moved > StillAfter)
                _whyNot = $"Upstox's {watch.Exchange} prices are not moving, so they may be old.";
            else
                ticks.Add(Tick(watch, quote));
        }

        return ticks;
    }

    private async Task<bool> PublishAsync(IReadOnlyList<UpsertLiveTickRequest> ticks, DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            await _sink.PublishAsync(ticks, now, cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _whyNot = $"the price came, and the desk could not store it ({ex.GetType().Name}).";
            _logger.LogWarning(ex, "SPARE PRICE: {Count} price(s) from Upstox could not be published.", ticks.Count);
            return false;
        }
    }

    /// <summary>All in one call; key by key when Upstox does not know one of them, and that one is not asked again.</summary>
    private async Task<IReadOnlyDictionary<string, UpstoxQuote>> QuotesAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        try
        {
            return await _source.QuotesAsync(keys, cancellationToken);
        }
        catch (UpstoxApiException ex) when (ex.ErrorCode == UpstoxApiClient.InvalidInstrumentCode)
        {
            var quotes = new Dictionary<string, UpstoxQuote>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in keys)
            {
                try
                {
                    foreach (var (k, quote) in await _source.QuotesAsync([key], cancellationToken)) quotes[k] = quote;
                }
                catch (UpstoxApiException one) when (one.ErrorCode == UpstoxApiClient.InvalidInstrumentCode)
                {
                    _refusedKeys.Add(key);
                    _whyNot = $"Upstox does not know the instrument {key}.";
                    _logger.LogWarning("SPARE PRICE: Upstox does not know {Key}; it is not asked again.", key);
                }
            }

            return quotes;
        }
    }

    private string? KeyOf(Watch watch) => watch.IsIndex ? watch.Index.InstrumentKey : _keys.GetValueOrDefault(watch.Symbol);

    private void Failed(string why, bool notSignedIn, DateTime now)
    {
        if (why != _whyNot) _logger.LogWarning("SPARE PRICE: no price from Upstox: {Why}", why);
        _whyNot = why;
        _notSignedIn = notSignedIn;
        _askAgainUtc = now + RetryAfter;
    }

    private void ForgetReadings()
    {
        _last.Clear();
        _movedUtc.Clear();
    }

    /// <summary>
    /// The day's figures stay the feed's: Upstox may count volume in other units, and a jump
    /// between the two would be booked as one minute's volume. Without an exchange time, so
    /// that the feed's next tick is never refused as older than this one.
    /// </summary>
    private static UpsertLiveTickRequest Tick(Watch watch, UpstoxQuote quote) => new()
    {
        Symbol = watch.Symbol,
        DataType = watch.Row?.DataType ?? "symbolUpdate",
        LastTradedPrice = quote.LastPrice,
        BidPrice = quote.Bid,
        BidSize = quote.BidSize,
        AskPrice = quote.Ask,
        AskSize = quote.AskSize,
        Open = watch.Row?.Open,
        High = watch.Row?.High is { } high ? Math.Max(high, quote.LastPrice) : null,
        Low = watch.Row?.Low is { } low ? Math.Min(low, quote.LastPrice) : null,
        PrevClose = watch.Row?.Close,
        Volume = watch.Row?.Volume,
        OpenInterest = watch.Row?.OpenInterest,
        SourceKey = UpstoxProvider.Key,
    };

    // ------------------------------------------------------------------ saying so

    /// <summary>
    /// One alert when an index's price moves to the backup, back to the feed, or is nowhere to be had. A contract
    /// quiet on its own (a far strike nobody trades) is not worth one.
    /// </summary>
    private void Report(List<Watch> silentIndices, DateTime now)
    {
        State state;
        if (silentIndices.Count == 0)
        {
            state = State.Feed;
            _silentSeenUtc = _spareUtc = null;
            _notSignedIn = false;
        }
        else
        {
            _silentSeenUtc ??= now;
            if (_spareUtc == now) state = State.Spare;
            else if (_notSignedIn || now - (_spareUtc ?? _silentSeenUtc.Value) >= StuckAfter) state = State.Nowhere;
            else return;
        }

        if (state == _said || now - _saidUtc < SayAgainAfter) return;
        bool wasSpare = _said == State.Spare;
        _said = state;
        _saidUtc = now;

        if (state == State.Feed)
        {
            bool back = _saidSymbols.Any(s => _watch.ContainsKey(s) && IsOpen(s, now));
            Say(back ? NotificationSeverity.Success : NotificationSeverity.Info,
                back ? $"The feed is back: {_saidOf}" : $"{_saidOf}: no backup price needed any more",
                (back ? $"{_saidOf} comes from the feed again and scripts may open positions." : "No position is open in a market that is open.")
                + (wasSpare ? " The backup price from Upstox has stopped." : string.Empty));
            return;
        }

        _saidSymbols = silentIndices.Select(w => w.Symbol).ToList();
        _saidOf = string.Join(", ", silentIndices.Select(w => w.Index.Underlying).Order(StringComparer.Ordinal));
        var first = silentIndices.MinBy(SilentSince)!;
        string feed = first.FeedKey.Length > 0 ? $"The feed ({first.FeedKey})" : "The feed";
        string silence = $"{feed} has sent no {_saidOf} price since {IstClock(SilentSince(first))} IST and a position is open.";
        if (state == State.Spare)
        {
            Say(NotificationSeverity.Warning, $"Backup price on: {_saidOf} from Upstox",
                $"{silence} Until the feed is back, {_saidOf} and the open position's contract are read from Upstox every {CheckEvery.TotalSeconds:0} s. "
                + "Exits work on these prices; scripts open nothing. See Data → Feeds.");
        }
        else
        {
            Say(NotificationSeverity.Error, $"No {_saidOf} price: the feed is silent and Upstox cannot help",
                $"{silence} Upstox: {_whyNot}\n"
                + "A script's stop, trail and time exit cannot run without a price; for a live position the SL order at Upstox stays. See Data → Feeds.");
        }
    }

    private void Say(NotificationSeverity severity, string title, string message)
    {
        _logger.LogWarning("SPARE PRICE: {Title}. {Message}", title, message);
        AlertsSent = SendAsync(AlertsSent, severity, FeedFailoverService.Clean(title, 200), FeedFailoverService.Clean(message, 900));
    }

    private async Task SendAsync(Task before, NotificationSeverity severity, string title, string message)
    {
        // Off the loop: a slow Telegram must not hold up the next price.
        await Task.Yield();
        await before;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISystemNotifier>()
                .NotifyAsync(NotificationCategory.Connector, severity, title, message, cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SPARE PRICE: could not send the notification '{Title}'.", title);
        }
    }

    private static string IstClock(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Ist).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
}
