// src/AlgoTrading.Contracts/Strategies/RunnerMissedEntryRequest.cs

namespace AlgoTrading.Contracts.Strategies;

/// <summary>
/// A signal that came before the run was started, which the run does not enter.
/// </summary>
/// <remarks>
/// The owner's rule of 31 Dec 2026: a script started late takes no entry on an
/// old signal, it only logs it and sends an alert. The strategy decides that and
/// writes the words; the server names the run and the account.
/// </remarks>
public class RunnerMissedEntryRequest
{
    /// <summary>What was seen and when, in one or two sentences.</summary>
    public string? Message { get; set; }
}
