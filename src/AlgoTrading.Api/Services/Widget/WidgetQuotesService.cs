using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.Widget;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.MarketFactors;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.Widget;

/// <summary>
/// Builds the price widgets' answer: the three indices from the market pulse and
/// the stored one-minute candles, GIFT Nifty from the global cues, and the market's
/// state from the session calendar.
/// </summary>
/// <remarks>
/// A widget polls every three seconds while the market is open, so the whole answer
/// is kept for a second, the daily closes for five minutes and the day's line for a
/// minute — a handful of devices never turn into a stream of database reads. GIFT
/// Nifty is only asked for when the widgets show it (before and after the session),
/// and never holds an answer up: a slow fetch is left to finish in the background
/// while the last known quote is served.
/// </remarks>
public sealed class WidgetQuotesService
{
    private static readonly (string Key, string Name, string Exchange, string Symbol)[] Indices =
    [
        ("NIFTY", "NIFTY 50", "NSE", "NSE:NIFTY50-INDEX"),
        ("BANKNIFTY", "BANK NIFTY", "NSE", "NSE:NIFTYBANK-INDEX"),
        ("SENSEX", "SENSEX", "BSE", "BSE:SENSEX-INDEX"),
    ];

    private static readonly TimeSpan AnswerFor = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ClosesFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LiveLineFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StillLineFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LiveQuoteAge = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LiveGiftAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GiftWait = TimeSpan.FromSeconds(4);
    private const int CloseHistoryDays = 16;

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly GlobalCuesService _cues;
    private readonly ILogger<WidgetQuotesService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private WidgetQuotesResponse? _answer;
    private DateTime _answerAt;
    private Dictionary<string, List<(DateOnly Date, decimal Close)>>? _closes;
    private DateTime _closesAt;
    private (DateOnly Date, Dictionary<string, List<decimal>> Lines)? _intraday;
    private DateTime _intradayAt;
    private WidgetGiftQuote? _gift;

    public WidgetQuotesService(
        IServiceScopeFactory scopes, IMarketSessionService sessions, GlobalCuesService cues, ILogger<WidgetQuotesService> logger)
    {
        _scopes = scopes;
        _sessions = sessions;
        _cues = cues;
        _logger = logger;
    }

    public async Task<WidgetQuotesResponse> GetAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (_answer is not null && now - _answerAt < AnswerFor) return _answer;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            now = DateTime.UtcNow;
            if (_answer is not null && now - _answerAt < AnswerFor) return _answer;
            _answer = await BuildAsync(now, cancellationToken);
            _answerAt = now;
            return _answer;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<WidgetQuotesResponse> BuildAsync(DateTime now, CancellationToken cancellationToken)
    {
        var session = _sessions.GetSessionInfo(now, "NSE", "CM");
        var openIst = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(session.SessionOpenUtc, IstTime.Zone));
        var state = WidgetQuotes.StateOf(session, openIst);
        var today = DateOnly.FromDateTime(session.LocalNow);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var pulse = await scope.ServiceProvider.GetRequiredService<IMarketPulseService>().GetAsync(cancellationToken);
        var quotes = pulse.Groups.SelectMany(g => g.Items).GroupBy(i => i.Symbol).ToDictionary(g => g.Key, g => g.First());

        var closes = await ClosesAsync(db, now, cancellationToken);
        var nifty = closes.GetValueOrDefault(Indices[0].Symbol) ?? [];
        var sessionDate = state == WidgetState.Open
            ? today
            : nifty.Where(c => c.Date <= today).Select(c => (DateOnly?)c.Date).LastOrDefault() ?? today;
        var lines = await IntradayAsync(db, sessionDate, state, now, cancellationToken);

        var indices = new List<WidgetIndexQuote>();
        foreach (var (key, name, exchange, symbol) in Indices)
        {
            var quote = quotes.GetValueOrDefault(symbol);
            var history = closes.GetValueOrDefault(symbol) ?? [];
            var line = lines.GetValueOrDefault(symbol) ?? [];
            var closeOnSession = history.Where(c => c.Date == sessionDate).Select(c => (decimal?)c.Close).FirstOrDefault();

            // While the market is open the feed's last price is the price; after it,
            // the session's own close is, so a stale tick can never outlive the day.
            var price = state == WidgetState.Open
                ? quote?.LastTradedPrice ?? (line.Count > 0 ? line[^1] : closeOnSession)
                : closeOnSession ?? quote?.LastTradedPrice;
            var previous = WidgetQuotes.CloseBefore(history, sessionDate) ?? quote?.PreviousClose;
            var change = price - previous;
            var weekBase = WidgetQuotes.WeekBase(history, sessionDate);
            var weekChange = weekBase is { } b ? price - b.Close : null;

            indices.Add(new WidgetIndexQuote
            {
                Key = key,
                Name = name,
                Exchange = exchange,
                Price = price,
                Change = change,
                ChangePercent = WidgetQuotes.Percent(change, previous),
                PreviousClose = previous,
                WeekChange = weekChange,
                WeekChangePercent = WidgetQuotes.Percent(weekChange, weekBase?.Close),
                UpdatedUtc = quote?.UpdatedUtc,
                Live = state == WidgetState.Open && quote?.UpdatedUtc is { } at && now - at < LiveQuoteAge,
                Intraday = line,
                Week = history
                    .Where(c => weekBase is { } wb && c.Date >= wb.Date && c.Date <= sessionDate)
                    .Select(c => new WidgetDailyClose { Date = c.Date.ToString("yyyy-MM-dd"), Close = c.Close })
                    .ToList(),
            });
        }

        var holiday = state == WidgetState.Holiday ? WidgetQuotes.ShortHolidayName(session.HolidayName) : null;
        return new WidgetQuotesResponse
        {
            ServerUtc = now,
            State = WidgetQuotes.Name(state),
            Chip = WidgetQuotes.Chip(state, sessionDate, today, holiday),
            HolidayName = holiday,
            NextOpenUtc = session.NextMarketOpenUtc,
            SessionDate = sessionDate.ToString("yyyy-MM-dd"),
            Indices = indices,
            Gift = state is WidgetState.Evening or WidgetState.Preopen ? await GiftAsync(now) : null,
        };
    }

    /// <summary>Each index's session closes over the last couple of weeks, date order.</summary>
    private async Task<Dictionary<string, List<(DateOnly Date, decimal Close)>>> ClosesAsync(
        TradingDbContext db, DateTime now, CancellationToken cancellationToken)
    {
        if (_closes is not null && now - _closesAt < ClosesFor) return _closes;

        var symbols = Indices.Select(i => i.Symbol).ToArray();
        var since = now.AddDays(-CloseHistoryDays);
        var rows = await db.Candles.AsNoTracking()
            .Where(c => symbols.Contains(c.Symbol) && c.Resolution == "1" && c.TimeStampUtc >= since)
            .Select(c => new { c.Symbol, c.TimeStampUtc, c.Close })
            .ToListAsync(cancellationToken);

        _closes = rows
            .GroupBy(r => r.Symbol)
            .ToDictionary(g => g.Key, g => WidgetQuotes.DailyCloses(g.Select(r => (ToIst(r.TimeStampUtc), r.Close))));
        _closesAt = now;
        return _closes;
    }

    /// <summary>The session's line for each index: a close every five minutes.</summary>
    private async Task<Dictionary<string, List<decimal>>> IntradayAsync(
        TradingDbContext db, DateOnly sessionDate, WidgetState state, DateTime now, CancellationToken cancellationToken)
    {
        var keep = state == WidgetState.Open ? LiveLineFor : StillLineFor;
        if (_intraday is { } cached && cached.Date == sessionDate && now - _intradayAt < keep) return cached.Lines;

        var symbols = Indices.Select(i => i.Symbol).ToArray();
        var from = TimeZoneInfo.ConvertTimeToUtc(sessionDate.ToDateTime(WidgetQuotes.SessionStart), IstTime.Zone);
        var to = from.AddMinutes(375);
        var rows = await db.Candles.AsNoTracking()
            .Where(c => symbols.Contains(c.Symbol) && c.Resolution == "1" && c.TimeStampUtc >= from && c.TimeStampUtc < to)
            .Select(c => new { c.Symbol, c.TimeStampUtc, c.Close })
            .ToListAsync(cancellationToken);

        var lines = rows
            .GroupBy(r => r.Symbol)
            .ToDictionary(g => g.Key, g => WidgetQuotes.FiveMinuteCloses(g.Select(r => (ToIst(r.TimeStampUtc), r.Close))));
        _intraday = (sessionDate, lines);
        _intradayAt = now;
        return lines;
    }

    /// <summary>GIFT Nifty, without ever holding the answer up for the outside fetch behind it.</summary>
    private async Task<WidgetGiftQuote?> GiftAsync(DateTime now)
    {
        // Not the request's token: a widget that hangs up must not cancel the shared
        // fetch every other viewer is waiting on.
        var fetch = _cues.GetAsync(false, CancellationToken.None);
        if (await Task.WhenAny(fetch, Task.Delay(GiftWait)) != fetch)
            return _gift is null ? null : Aged(_gift, now);

        try
        {
            var gift = (await fetch).Gift;
            if (gift.LastPrice is not > 0) return _gift is null ? null : Aged(_gift, now);
            _gift = new WidgetGiftQuote
            {
                Price = gift.LastPrice,
                Change = gift.Change,
                ChangePercent = gift.ChangePercent is { } p ? Math.Round(p, 2) : null,
                UpdatedUtc = gift.AsOfUtc,
            };
            return Aged(_gift, now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GIFT Nifty for the widgets could not be read; serving the last known quote.");
            return _gift is null ? null : Aged(_gift, now);
        }
    }

    private static WidgetGiftQuote Aged(WidgetGiftQuote gift, DateTime now) => new()
    {
        Price = gift.Price,
        Change = gift.Change,
        ChangePercent = gift.ChangePercent,
        UpdatedUtc = gift.UpdatedUtc,
        Live = gift.UpdatedUtc is { } at && now - at < LiveGiftAge,
    };

    private static DateTime ToIst(DateTime utc)
        => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), IstTime.Zone);
}
