// src/AlgoTrading.Application/Interfaces/IPaperTradingService.cs
using AlgoTrading.Contracts.Backtest;
using AlgoTrading.Contracts.Simulator;

namespace AlgoTrading.Application.Interfaces;

/// <summary>
/// Service interface managing the simulated broker layer. Handles signals, orders, positions, and PnL calculation.
/// </summary>
public interface IPaperTradingService
{
    /// <summary>
    /// Processes a new trading signal (e.g., ENTRY, EXIT) and converts it into paper orders.
    /// </summary>
    Task<SimulationSignalResponse> CreateSignalAsync(
        CreateSimulationSignalRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Persists the caller's receipt inside the fill transaction, before events are published.</summary>
    Task<SimulationSignalResponse> CreateSignalWithReceiptAsync(
        CreateSimulationSignalRequest request,
        Func<SimulationSignalResponse, CancellationToken, Task> saveReceipt,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This paper service does not support atomic receipts.");

    /// <summary>
    /// What a live order for <paramref name="symbol"/> would fill at right now, by the rules
    /// <see cref="CreateSignalAsync"/> fills a live strategy's leg by, booking nothing: the far side of the book (the
    /// ask for a BUY, the bid for a SELL), else the last trade across half the spread; refused on a quote older than
    /// the paper-fill limit while the contract's market is open, or with no quote at all.
    /// </summary>
    Task<LiveFillQuote> QuoteLiveFillAsync(
        string symbol,
        string side,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves all raw signals generated during a specific simulation run.
    /// </summary>
    Task<IReadOnlyList<SimulationSignalResponse>> GetSignalsAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves all paper orders executed during a specific simulation run.
    /// </summary>
    Task<IReadOnlyList<PaperOrderResponse>> GetPaperOrdersAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the current open and closed positions for a specific simulation run.
    /// </summary>
    Task<IReadOnlyList<PaperPositionResponse>> GetPaperPositionsAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates a summary of the portfolio performance (Initial Capital, Equity, Drawdown) for the run.
    /// </summary>
    Task<SimulationPortfolioResponse> GetPortfolioSummaryAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);


    Task<SimulationPortfolioResponse> RefreshPortfolioMarkToMarketAsync(
            long simulationRunId,
            CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SimulationEquitySnapshotResponse>> GetEquityCurveAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);

    Task<PerformanceMetricsResponse> GetPerformanceMetricsAsync(
        long simulationRunId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Squares off every open position of every run (global kill switch).
    /// Delegates to <see cref="FlattenRunAsync"/> per run. A run that fails never
    /// keeps the others open: every run is tried, then the failures are thrown
    /// together as an <see cref="AggregateException"/>.
    /// </summary>
    Task FlattenAllPositionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Squares off every open position of one run at the latest live quote
    /// (falling back to the last mark price, then the entry price), recording a
    /// CLOSE_GROUP signal per group whose metadata carries <paramref name="reason"/>.
    /// Returns the number of positions closed. When a position cannot be closed the
    /// others still are, and then the first failure is thrown.
    /// </summary>
    Task<int> FlattenRunAsync(
        long simulationRunId,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Squares off a chosen subset of the run's open positions (by position id)
    /// on the same fill path as <see cref="FlattenRunAsync"/>: one CLOSE_GROUP
    /// signal per group carrying { reason, by }, reduce-only closing legs at
    /// the latest live quote (falling back to the last mark, then the entry).
    /// Ids that are unknown or already closed are skipped. Returns the number
    /// of positions closed.
    /// </summary>
    Task<int> ClosePositionsAsync(
        long simulationRunId,
        IEnumerable<long> positionIds,
        string reason,
        string by,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes one open position of an EXPIRED contract at its settlement price
    /// (an option's intrinsic value, a future's last price) without booking an
    /// order: the exchange settles an expiry, nobody trades it, and a fill row
    /// would be charged brokerage for a trade that never happened. Records a
    /// CLOSE_GROUP signal carrying <paramref name="metadataJson"/> (its reason
    /// is what the activity feed shows) and stamps the close at
    /// <paramref name="atUtc"/>. Returns false, writing nothing, when the
    /// position is unknown or no longer open, so a second pass is harmless.
    /// </summary>
    Task<bool> SettleExpiredPositionAsync(
        long simulationRunId,
        long positionId,
        decimal settlementPrice,
        string metadataJson,
        DateTime atUtc,
        CancellationToken cancellationToken = default);

    // ---- Carry forward (intraday vs held overnight) ----

    /// <summary>
    /// Sets or clears one OPEN position's carry-forward tick under the run's
    /// gate, stamping when it changed and recording a CARRY_FORWARD signal
    /// that carries <paramref name="metadataJson"/> (its reason is what the
    /// activity feed shows). Writes nothing unless the value actually changes,
    /// the position is open and the run is still running.
    /// </summary>
    Task<CarryForwardUpdate> SetCarryForwardAsync(
        long simulationRunId,
        long positionId,
        bool carryForward,
        string metadataJson,
        DateTime atUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Switches a running run's "carry every position" setting
    /// (<c>carry_forward_all</c> in its parameters) and sets every OPEN
    /// position of the run to the same tick, under the run's gate — the gate a
    /// fill also holds while it reads the setting, so no position opens between
    /// the two unticked. Records one CARRY_FORWARD signal whose metadata is
    /// <paramref name="metadataJson"/> of the number of positions changed.
    /// Writes nothing when the setting and every open position already agree.
    /// </summary>
    Task<RunCarryForwardUpdate> SetRunCarryForwardAsync(
        long simulationRunId,
        bool carryForward,
        Func<int, string> metadataJson,
        DateTime atUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Squares off, like <see cref="ClosePositionsAsync"/>, those of the given
    /// positions that are still open AND still intraday (carry forward not
    /// ticked) — checked under the run's gate, so a tick that lands while the
    /// close sweep is running is honoured rather than squared off.
    /// </summary>
    Task<int> CloseIntradayPositionsAsync(
        long simulationRunId,
        IEnumerable<long> positionIds,
        string reason,
        string by,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves one OPEN, carry-forward-ticked position of
    /// <paramref name="fromRunId"/> into <paramref name="toRunId"/> (the
    /// owner's manual book) at its own entry, without an order: the source row
    /// becomes "Carried" (it keeps the quantity that left and whatever it had
    /// realized; nothing more is realized in the run), and the destination
    /// gets an open row with the same symbol, side, quantity and average price,
    /// ticked to carry, pointing back at the source. A CARRY_OUT signal is
    /// recorded in the run and a CARRY_IN in the book, all in one save. Returns
    /// the new row, or null — writing nothing — when the position is no longer
    /// open or no longer ticked.
    /// </summary>
    Task<PaperPositionResponse?> CarryPositionAsync(
        long fromRunId,
        long positionId,
        long toRunId,
        string toGroupId,
        string fromMetadataJson,
        string toMetadataJson,
        DateTime atUtc,
        CancellationToken cancellationToken = default);

    // ---- OfflineReplay (backtest runner) hooks ----

    /// <summary>
    /// Bulk-inserts equity snapshots with the GIVEN historical SnapshotUtc.
    /// OfflineReplay runs only. Returns the number inserted.
    /// </summary>
    Task<int> AddEquitySnapshotsAsync(
        long simulationRunId,
        IReadOnlyList<EquitySnapshotBatchItem> items,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets LastMarkPrice and recomputes UnrealizedPnl (lots x lotSize) for the
    /// run's open positions from bar-close prices, stamping UpdatedUtc = atUtc.
    /// Only active OfflineReplay runs accept these marks, within their replay window.
    /// Returns the number of positions updated.
    /// </summary>
    Task<int> ApplyMarksAsync(
        long simulationRunId,
        RunMarksRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes an OfflineReplay run from the runner: Status (Completed | Failed),
    /// CompletedUtc, LastError and a BACKTEST_SUMMARY signal carrying the
    /// runner's summary object. A run already marked Stopped keeps that status.
    /// </summary>
    Task CompleteRunAsync(
        long simulationRunId,
        CompleteRunRequest request,
        CancellationToken cancellationToken = default);
}