using System.Globalization;
using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.OptionHistory;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// The request and response rules of the five-year stock backfill, free of HTTP
// and the database so each is pinned by a test. Checked against the live API on
// 7 Dec 2026:
//
//  * POST /charts/rollingoption with exchangeSegment NSE_FNO, instrument OPTSTK,
//    securityId the stock's NSE_EQ id, expiryFlag MONTH. expiryCode 1 is the
//    nearest monthly expiry (on its own expiry day still that contract), 2 the
//    next, 3 the one after (thin: 18 of 750 bars with OI for RELIANCE).
//  * ATM-3 to ATM+3 answer; ATM+4, ATM+5, ATM+10 and ATM-6 answer 200 with empty
//    arrays, on an ordinary day and in expiry week alike.
//  * A request covers at most two calendar days, and toDate is inclusive:
//    3 Nov to 4 Nov 2025 answered 750 one-minute bars, both days; 3 Nov to 5 Nov,
//    7 Nov to 10 Nov, and a calendar month were refused with DH-905. The same
//    holds for index options (OPTIDX NIFTY, 17 to 18 Sep 2026: 770 bars).
//  * Five years back from today: on 7 Dec 2026, 9 Dec 2021 answered whole days
//    (TCS, HDFCBANK, SBIN) and 7 Dec 2021 nothing.
//  * A stock whose shares were split or given a bonus inside the five years is
//    served badly before the event: RELIANCE (1:1 bonus, Oct 2024) answers
//    strikes near the old price against a spot near the adjusted one, and most
//    days not at all. The bars are stored as Dhan answers them.
//  * Bars are the contract's own: TCS ATM CE on 7 Dec 2026 matched the Dec 2660
//    CE contract's /charts/intraday bars in OI at all 167 shared minutes, and in
//    close at 153 of them (the rest by 0.05 to 0.45).

/// <summary>An F&amp;O stock and its NSE cash security id at Dhan.</summary>
public sealed record DhanBackfillStock(string Name, DhanInstrument Equity);

/// <summary>The rules of Dhan's expired stock options and of the stocks' own minutes.</summary>
public static class DhanStockOptionHistory
{
    /// <summary>Strikes Dhan serves each side of the money for stock options.</summary>
    public const int MaxStrikeOffset = 3;

    /// <summary>Stored in option_contract_bars and candles.</summary>
    public const string OptionResolution = "1m";

    public const string CandleResolution = "1";

    /// <summary>The cash session the stocks' candles keep: 09:15 to the last bar before 15:30 IST.</summary>
    public static readonly TimeSpan CandleSessionOpen = new(9, 15, 0);

    public static readonly TimeSpan CandleSessionClose = new(15, 30, 0);

    /// <summary>NSE's monthly contracts expire on the last Tuesday from September 2025, the last Thursday before.</summary>
    public static readonly DateOnly TuesdayExpiriesFrom = new(2025, 9, 1);

    /// <summary>
    /// The trading days paired into requests of at most two calendar days: a day
    /// and the next when both trade (Mon+Tue, Wed+Thu), else the day alone.
    /// </summary>
    public static IReadOnlyList<(DateOnly From, DateOnly To)> Windows(IEnumerable<DateOnly> tradingDays)
    {
        var days = tradingDays.Distinct().Order().ToList();
        var windows = new List<(DateOnly, DateOnly)>();
        for (int i = 0; i < days.Count; i++)
        {
            if (i + 1 < days.Count && days[i + 1] == days[i].AddDays(1))
            {
                windows.Add((days[i], days[i + 1]));
                i++;
            }
            else
            {
                windows.Add((days[i], days[i]));
            }
        }

        return windows;
    }

    /// <summary>
    /// The monthly expiry of a month: its last Tuesday (from September 2025) or
    /// Thursday, moved back to the trading day before when the exchange is shut.
    /// </summary>
    /// <remarks>
    /// Checked against NIFTY's month-end expiries in SeedData/index_option_expiries.json
    /// (from the bhavcopies) for December 2021 to August 2026: 56 of 57 months equal.
    /// The 57th, April 2025, is the calendar's artefact: its last April expiry is
    /// 30 Apr, the weekly moved forward from the 1 May holiday; the monthly was 24 Apr.
    /// </remarks>
    public static DateOnly MonthlyExpiry(int year, int month, Func<DateOnly, bool> isTradingDay)
    {
        var first = new DateOnly(year, month, 1);
        var weekday = first >= TuesdayExpiriesFrom ? DayOfWeek.Tuesday : DayOfWeek.Thursday;
        var day = first.AddMonths(1).AddDays(-1);
        while (day.DayOfWeek != weekday) day = day.AddDays(-1);
        for (int guard = 0; guard < 10 && !isTradingDay(day); guard++) day = day.AddDays(-1);
        return day;
    }

    /// <summary>
    /// The expiry <paramref name="expiryCode"/> names on <paramref name="day"/>: the
    /// code-th monthly expiry on or after it (code 1 on an expiry day is that day's).
    /// </summary>
    public static DateOnly ExpiryOn(DateOnly day, int expiryCode, Func<int, int, DateOnly> monthlyExpiry)
    {
        var month = new DateOnly(day.Year, day.Month, 1);
        var expiry = monthlyExpiry(month.Year, month.Month);
        if (expiry < day)
        {
            month = month.AddMonths(1);
            expiry = monthlyExpiry(month.Year, month.Month);
        }

        for (int n = 1; n < Math.Max(1, expiryCode); n++)
        {
            month = month.AddMonths(1);
            expiry = monthlyExpiry(month.Year, month.Month);
        }

        return expiry;
    }

    /// <summary>"ATM", "ATM+3", "ATM-2" for a stock.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Beyond ±3, which Dhan answers with empty arrays for stocks.</exception>
    public static string StrikeArgument(int offset) =>
        offset is < -MaxStrikeOffset or > MaxStrikeOffset
            ? throw new ArgumentOutOfRangeException(nameof(offset), offset, $"Dhan serves stock option strikes ATM-{MaxStrikeOffset} to ATM+{MaxStrikeOffset}.")
            : DhanRollingOptions.StrikeArgument(offset);

    /// <summary>One series of one stock over a window of at most two calendar days, toDate inclusive.</summary>
    public static object Request(DhanInstrument equity, int expiryCode, int offset, string optionType, DateOnly from, DateOnly to)
    {
        if (to < from || to.DayNumber - from.DayNumber > 1)
            throw new ArgumentException("Dhan answers expired options for at most two calendar days a request.", nameof(to));

        return new
        {
            exchangeSegment = DhanInstruments.NseFno,
            interval = "1",
            securityId = equity.SecurityId,
            instrument = "OPTSTK",
            expiryFlag = "MONTH",
            expiryCode,
            strike = StrikeArgument(offset),
            drvOptionType = optionType == "PE" ? "PUT" : "CALL",
            requiredData = new[] { "open", "high", "low", "close", "iv", "volume", "strike", "oi", "spot" },
            fromDate = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            toDate = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Dhan's answer into contract bars: each bar's strike and its day's expiry
    /// name the contract ("NSE:TCS26DEC2660CE"), so a contract followed across
    /// offsets as the stock moves is one series.
    /// </summary>
    /// <param name="expiryOn">The expiry the request's code named on a day.</param>
    public static List<OptionContractBar> Parse(
        JsonElement root, string stock, int expiryCode, int offset, string optionType, DateOnly from, DateOnly to, Func<DateOnly, DateOnly> expiryOn)
    {
        var series = new DhanRollingSeries(stock, "MONTH", expiryCode, offset, optionType, "1");
        return DhanRollingOptions.Parse(root, series, from, to)
            .Select(b =>
            {
                var expiry = expiryOn(IstTime.DateOf(b.BarStartUtc));
                return new OptionContractBar
                {
                    Symbol = IndexOptionSymbols.Format(stock, expiry, b.Strike, optionType, monthly: true),
                    Underlying = stock,
                    ExpiryDate = expiry,
                    Strike = b.Strike,
                    OptionType = optionType,
                    Resolution = OptionResolution,
                    BarStartUtc = DateTime.SpecifyKind(b.BarStartUtc, DateTimeKind.Utc),
                    Open = b.Open,
                    High = b.High,
                    Low = b.Low,
                    Close = b.Close,
                    Volume = b.Volume ?? 0,
                    OpenInterest = b.OpenInterest,
                    SourceKey = DhanProvider.Key,
                };
            })
            .ToList();
    }

    /// <summary>
    /// The series of one stock's window in the order they are asked: ATM call and
    /// put first, which tell whether the stock had options at all, then the wings.
    /// </summary>
    public static IReadOnlyList<(int Offset, string OptionType)> Series(int strikesEachSide)
    {
        int each = Math.Clamp(strikesEachSide, 0, MaxStrikeOffset);
        var list = new List<(int, string)> { (0, "CE"), (0, "PE") };
        for (int k = 1; k <= each; k++)
        {
            list.Add((k, "CE"));
            list.Add((-k, "CE"));
            list.Add((k, "PE"));
            list.Add((-k, "PE"));
        }

        return list;
    }

    /// <summary>
    /// The stock's cash minutes inside its session, as the platform stores them:
    /// Dhan's intraday history also answers the pre-open (from 09:07) and the
    /// closing session (to 15:59), which are not minutes of trading.
    /// </summary>
    public static bool InCandleSession(DateTime barStartUtc)
    {
        var time = IstTime.ToIst(barStartUtc).TimeOfDay;
        return time >= CandleSessionOpen && time < CandleSessionClose;
    }
}

/// <summary>One stock, one window, one expiry code: what the backfill fetches and stores as one piece.</summary>
public sealed record DhanStockOptionUnit(DhanBackfillStock Stock, int ExpiryCode, DateOnly From, DateOnly To);

/// <summary>Which units a window still needs. Pure, so the resume rule is pinned by tests.</summary>
public static class DhanStockBackfillPlan
{
    /// <summary>
    /// The option windows still to ask: the trading days after <paramref name="doneThrough"/>,
    /// paired afresh. Pairing the whole range and keeping the windows that start after
    /// the cursor drops a day once the backfill is current: on Tuesday it asks Monday
    /// alone, and on Wednesday the range pairs Monday with Tuesday, a window that
    /// starts on a day already done, so Tuesday was never asked.
    /// </summary>
    public static IReadOnlyList<(DateOnly From, DateOnly To)> WindowsAfter(IEnumerable<DateOnly> tradingDays, DateOnly? doneThrough) =>
        DhanStockOptionHistory.Windows(doneThrough is { } done ? tradingDays.Where(d => d > done) : tradingDays);

    /// <summary>
    /// The units of a window that are not done yet. A unit is done when, on every
    /// trading day of the window, the stock has bars for the expiry its code named
    /// that day, or Dhan answered that stock and code with none. A unit's rows are
    /// written in one statement, so a unit is stored whole or not at all.
    /// </summary>
    /// <param name="present">(stock, expiry, day) triples option_contract_bars holds for the window's days.</param>
    /// <param name="empty">(<see cref="DhanEmptyAnswerLog.BackfillKey"/>, day) pairs Dhan answered with no bars, once the day was over.</param>
    public static IReadOnlyList<DhanStockOptionUnit> Units(
        (DateOnly From, DateOnly To) window,
        IReadOnlyCollection<DateOnly> tradingDays,
        IReadOnlyList<int> expiryCodes,
        IReadOnlyList<DhanBackfillStock> stocks,
        Func<DateOnly, int, DateOnly> expiryOn,
        IReadOnlySet<(string Stock, DateOnly Expiry, DateOnly Day)> present,
        IReadOnlySet<(string Key, DateOnly Day)> empty)
    {
        var days = tradingDays.Where(d => d >= window.From && d <= window.To).Order().ToList();
        var units = new List<DhanStockOptionUnit>();
        if (days.Count == 0) return units;

        // Code by code: the nearest expiry of every stock before the next month's.
        foreach (int code in expiryCodes)
        {
            foreach (var stock in stocks)
            {
                string key = DhanEmptyAnswerLog.BackfillKey(stock.Name, code);
                if (days.All(d => present.Contains((stock.Name, expiryOn(d, code), d)) || empty.Contains((key, d)))) continue;
                units.Add(new DhanStockOptionUnit(stock, code, window.From, window.To));
            }
        }

        return units;
    }

    /// <summary>
    /// When a day's expired options are due at Dhan: once the day is over (the
    /// backfill's range ends yesterday). An empty answer given before it is not final.
    /// </summary>
    public static DateTime DueUtc(DateOnly day) => IstTime.StartOfDayUtc(day.AddDays(1));

    /// <summary>
    /// The days of a unit's window its rows have none of: every one, for a stock
    /// with no options listed. A window's days are all trading days (<see cref="DhanStockOptionHistory.Windows"/>).
    /// </summary>
    public static IReadOnlyList<DateOnly> EmptyDays(DhanStockOptionUnit unit, IReadOnlyCollection<OptionContractBar> rows)
    {
        var withBars = rows.Select(r => IstTime.DateOf(r.BarStartUtc)).ToHashSet();
        var days = new List<DateOnly>();
        for (var d = unit.From; d <= unit.To; d = d.AddDays(1))
            if (!withBars.Contains(d)) days.Add(d);
        return days;
    }

    /// <summary>The trading days of [from, to] a stock's candles lack.</summary>
    public static bool CandleWindowComplete(IReadOnlyCollection<DateOnly> tradingDays, IReadOnlySet<DateOnly> stored, DateOnly from, DateOnly to) =>
        tradingDays.Where(d => d >= from && d <= to).All(stored.Contains);
}

/// <summary>When the backfill may send requests. Pure, so the market-hours pause is pinned by tests.</summary>
public static class DhanStockBackfillClock
{
    /// <summary>No request from this long before a session opens.</summary>
    public static readonly TimeSpan BeforeOpen = TimeSpan.FromMinutes(45);

    /// <summary>Nor until this long after it closes.</summary>
    public static readonly TimeSpan AfterClose = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Null when the backfill may run now; otherwise when it may next run (UTC).
    /// On a trading day it rests from <paramref name="quietFromIst"/> (or 45 minutes
    /// before the open, if earlier) until <paramref name="quietUntilIst"/> (or 15
    /// minutes after the close, if later); weekends and holidays are free.
    /// </summary>
    public static DateTime? QuietUntil(DateTime nowUtc, Func<DateOnly, DhanSessionDay> session, TimeSpan quietFromIst, TimeSpan quietUntilIst)
    {
        foreach (var day in new[] { IstTime.DateOf(nowUtc).AddDays(-1), IstTime.DateOf(nowUtc) })
        {
            var s = session(day);
            if (!s.IsTradingDay) continue;
            var start = Min(IstTime.StartOfDayUtc(day) + quietFromIst, s.OpenUtc - BeforeOpen);
            var end = Max(IstTime.StartOfDayUtc(day) + quietUntilIst, s.CloseUtc + AfterClose);
            if (nowUtc >= start && nowUtc < end) return end;
        }

        return null;
    }

    /// <summary>
    /// Null outside the morning's archive window; inside it, its end (UTC). Every
    /// day from <paramref name="fromIst"/> to <paramref name="untilIst"/> the backfill
    /// writes nothing, so the 06:00 Drive archive and the database backup after it
    /// see each day's rows as they stay: a day that grew after its archive would
    /// keep it, and every later day, in the backup.
    /// </summary>
    public static DateTime? ArchiveQuietUntil(DateTime nowUtc, TimeSpan fromIst, TimeSpan untilIst)
    {
        if (fromIst >= untilIst) return null;
        var day = IstTime.StartOfDayUtc(IstTime.DateOf(nowUtc));
        return nowUtc >= day + fromIst && nowUtc < day + untilIst ? day + untilIst : null;
    }

    /// <summary>
    /// Whether one more request fits today: the backfill's own count under its
    /// daily share, and the process's whole count under 85% of the account's quota.
    /// </summary>
    public static bool WithinBudget(long backfillToday, int requestsPerDay, long processToday, int quotaPerDay) =>
        backfillToday < requestsPerDay && processToday < (long)(quotaPerDay * 0.85);

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
