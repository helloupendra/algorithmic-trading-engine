namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// How much time an option has left: to the minute its contract stops trading
/// on expiry day, in years of 365 calendar days.
/// </summary>
/// <remarks>
/// The clock matters as much as the model. A day from expiry, a quarter of a
/// day's disagreement about the time left moves an ATM IV by about two points
/// (the 25,750 call on 7 Dec 2026 implied 18.8% with one full day left and
/// 15.3% with a day and a half). An index option stops at 15:30 IST on its
/// expiry day, every day, including after the derivatives close moved to 15:45
/// on 7 Dec 2026 (SEBI's circular of 15 Oct 2026, para 4.2.4; NSE's
/// surveillance circular of 4 Dec 2026 says the same of time to expiry). A
/// stock option trades to the segment's close on its expiry day too.
/// <see cref="EquityMarketHours.ContractCloseOn"/> holds both rules.
/// </remarks>
public static class ExpiryClock
{
    private const double DaysPerYear = 365.0;

    /// <summary>When the contract stops trading on its expiry day, in UTC.</summary>
    public static DateTime ExpiryUtc(DateOnly expiry, bool indexOption)
    {
        var close = EquityMarketHours.ContractCloseOn(expiry, indexOption);
        return DateTime.SpecifyKind(IstTime.FromIst(expiry.ToDateTime(close)), DateTimeKind.Utc);
    }

    /// <summary>Years from <paramref name="atUtc"/> to expiry; zero or less once it has stopped.</summary>
    public static double YearsToExpiry(DateOnly expiry, bool indexOption, DateTime atUtc)
        => (ExpiryUtc(expiry, indexOption) - DateTime.SpecifyKind(atUtc, DateTimeKind.Utc)).TotalDays / DaysPerYear;
}
