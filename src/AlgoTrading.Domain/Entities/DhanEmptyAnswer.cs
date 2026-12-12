namespace AlgoTrading.Domain.Entities;

/// <summary>
/// A Dhan history request that was answered with no bars: "the evening's bar pull
/// asked for NSE:ABB26DEC4000CE on 11 Dec and got none".
/// </summary>
/// <remarks>
/// A request that answered bars is known from the bars it stored. One that answered
/// none left no trace, so after every restart it was asked again, out of the
/// account's daily request quota: about 1,800 stock-option contracts a trading day.
/// <see cref="AskedUtc"/> lets each job apply its own rule for when a day's answer
/// is final; an answer given before that is asked again.
/// </remarks>
public class DhanEmptyAnswer
{
    /// <summary>The job that asked: "stock-option-bars" (the evening pull) or "stock-backfill" (the five-year backfill).</summary>
    public string Job { get; set; } = string.Empty;

    /// <summary>The IST trading day the request was for.</summary>
    public DateOnly Day { get; set; }

    /// <summary>What was asked, in the job's terms: a contract symbol ("NSE:ABB26DEC4000CE"), or a stock and its expiry code ("TCS:1").</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>When it was asked; the latest time, if it was asked more than once.</summary>
    public DateTime AskedUtc { get; set; }
}
