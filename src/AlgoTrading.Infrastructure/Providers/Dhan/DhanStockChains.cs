using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// The F&O stocks' option chains: every NSE stock with options listed, its
// near-month chain, the strikes around the money, into option_chain_snapshots
// beside the index chains. Greeks and IV come from nowhere else (the live feed
// carries neither), so what is not recorded on the day is lost.
//
// Dhan answers about ten chain calls a minute per account (see
// DhanChainPollerSettings.ChainWindowSeconds for what was measured), and the
// index chains already use eight to ten of them every minute. So the stock
// chains are not a loop of their own: they are the last part of the index
// recorder's round, in the chain calls that round leaves, and never before or
// between the index calls. A stock that does not fit waits for the next round.

/// <summary>One F&amp;O stock as its chain is asked for: the cash instrument Dhan chains it on, and its near-month expiry.</summary>
/// <param name="Name">"RELIANCE", "M&amp;M": the instruments table's underlying, which the chain rows are stored under.</param>
/// <param name="Instrument">Its NSE_EQ instrument. Dhan chains a stock on the stock itself (verified 3 Dec 2026: UnderlyingSeg "NSE_EQ" with RELIANCE's id 2885).</param>
public sealed record DhanStockUnderlying(string Name, DhanInstrument Instrument, DateOnly Expiry);

/// <summary>The stocks one day's rounds cover, and the ones left out, with why.</summary>
public sealed record DhanStockUniverse(DateOnly Day, IReadOnlyList<DhanStockUnderlying> Stocks, IReadOnlyList<string> Warnings)
{
    /// <summary>When it was built; it is built again after <see cref="DhanStockChainSchedule.UniverseRefresh"/>.</summary>
    public DateTime BuiltUtc { get; init; }
}

/// <summary>What a round's index chains left for the stocks.</summary>
/// <param name="Budget">Chain calls left of the round's <see cref="DhanChainPollerSettings.ChainCallsPerRound"/>.</param>
/// <param name="LatestStartUtc">No stock chain is asked for after this (<see cref="DhanStockChainSchedule.LatestStart"/>).</param>
/// <param name="DeadlineUtc">A stock chain Dhan is still answering at this time is cut short.</param>
/// <param name="IndexRateLimited">An index chain was refused this round as too many requests.</param>
public sealed record DhanStockRoundPlan(int Budget, DateTime LatestStartUtc, DateTime DeadlineUtc, bool IndexRateLimited = false);

/// <summary>What one round did for the stocks.</summary>
/// <param name="Skipped">Why no stock was asked for, when none was.</param>
/// <param name="PassCompleted">The pass that this round finished, when it finished one.</param>
public sealed record DhanStockRound(
    IReadOnlyList<DhanChainOutcome> Outcomes,
    string? Skipped,
    DhanStockSweep Sweep,
    DhanRequestCount Requests,
    DhanStockPass? PassCompleted = null);

/// <summary>Where today's sweep is.</summary>
/// <param name="Pass">The pass under way, from 1: a pass ends when every stock has been asked for once.</param>
/// <param name="Reached">Stocks asked for in this pass so far.</param>
public sealed record DhanStockSweep(
    DateOnly Day,
    int Pass,
    int Reached,
    int Stocks,
    int Asked,
    int Recorded,
    int Rows,
    int Failed,
    int RateLimited,
    DateTime? PausedUntilUtc,
    string? PauseReason);

/// <summary>One finished pass over every stock.</summary>
public sealed record DhanStockPass(int Number, DateTime StartedUtc, DateTime FinishedUtc, int Stocks, int Recorded, int Failed);

/// <summary>
/// When stock chains may be asked for, how many, and which. Pure, so the
/// fairness to the index chains is pinned by tests.
/// </summary>
public static class DhanStockChainSchedule
{
    /// <summary>
    /// How far past the round's last chain slot a stock chain may still be
    /// sent. Calls run a little behind their slots (each waits on Dhan's answer
    /// before the next three seconds start), and this absorbs that drift.
    /// </summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(2.5);

    /// <summary>The pause after a first refusal; it doubles with each one in a row.</summary>
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(5);

    /// <summary>The longest pause.</summary>
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(40);

    /// <summary>How long the day's list of stocks is kept before it is read again.</summary>
    public static readonly TimeSpan UniverseRefresh = TimeSpan.FromMinutes(30);

    /// <summary>The chain calls a round leaves for the stocks after its index calls.</summary>
    /// <param name="indexCalls">
    /// The round's index chains, nearest and later. Every one that was not idle
    /// counts, even one that failed before asking: over-counting costs a stock
    /// its turn, under-counting earns an 805.
    /// </param>
    public static int Budget(int chainCallsPerRound, int indexCalls) =>
        Math.Max(0, chainCallsPerRound - Math.Max(0, indexCalls));

    /// <summary>
    /// The latest a stock chain may be asked for in a round that started at
    /// <paramref name="roundStartedUtc"/>: one slot before the round's last, so
    /// that the gate, which sends it a slot later, sends it no later than the
    /// round's last slot plus <see cref="Slack"/>.
    /// </summary>
    /// <remarks>
    /// Dhan counts chain calls over a span longer than 31 s and no longer than a
    /// minute. A round whose calls all keep to their three-second slots from its
    /// start is the pattern it has answered every minute since 31 Oct 2026: the
    /// next round's n-th call comes a whole interval after this round's n-th,
    /// so it never finds more than the limit before it. A stock chain sent late
    /// in the minute would break that, and the next round's index chains would
    /// be the ones refused.
    /// </remarks>
    public static DateTime LatestStart(DateTime roundStartedUtc, int chainCallsPerRound, TimeSpan spacing) =>
        roundStartedUtc + spacing * Math.Max(0, chainCallsPerRound - 2) + Slack;

    /// <summary>
    /// The next <paramref name="count"/> stocks: those not asked for yet first,
    /// then the longest since they were, ties by name. Every stock is reached
    /// before any is asked for twice.
    /// </summary>
    public static IReadOnlyList<DhanStockUnderlying> Pick(
        IEnumerable<DhanStockUnderlying> stocks, IReadOnlyDictionary<string, DateTime> lastAsked, int count) =>
        stocks
            .OrderBy(s => lastAsked.TryGetValue(s.Name, out var at) ? at : DateTime.MinValue)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .Take(Math.Max(0, count))
            .ToList();

    /// <summary>The pause after the <paramref name="refusalsInARow"/>-th refusal in a row: 5, 10, 20, then 40 minutes.</summary>
    public static TimeSpan PauseAfter(int refusalsInARow)
    {
        double minutes = FirstPause.TotalMinutes * Math.Pow(2, Math.Clamp(refusalsInARow, 1, 16) - 1);
        return TimeSpan.FromMinutes(Math.Min(minutes, LongestPause.TotalMinutes));
    }
}

/// <summary>
/// The stocks a day's sweep covers: every NSE stock with a future listed (the
/// F&amp;O stocks, about 215), with its Dhan id from the morning's instrument
/// import and its nearest option expiry from the instruments table. Nothing is
/// asked of Dhan to build it: an expiry list per stock would cost 215 chain-class
/// calls.
/// </summary>
public static class DhanStockUniverseBuilder
{
    public static async Task<DhanStockUniverse> BuildAsync(TradingDbContext db, DateOnly today, CancellationToken cancellationToken = default)
    {
        var names = (await DhanFnoStocks.NamesAsync(db, today, cancellationToken)).Order(StringComparer.Ordinal).ToList();
        var equity = names.Select(DhanFnoStocks.EquitySymbol).ToList();

        var ids = new Dictionary<string, DhanInstrument>(StringComparer.Ordinal);
        foreach (var row in await db.InstrumentVendorSymbols.AsNoTracking()
                     .Where(v => v.ProviderKey == DhanProvider.Key && equity.Contains(v.CanonicalSymbol))
                     .Select(v => new { v.CanonicalSymbol, v.VendorSymbol })
                     .ToListAsync(cancellationToken))
        {
            if (DhanFnoStocks.NameOf(row.CanonicalSymbol) is { } name &&
                DhanInstrument.Parse(row.VendorSymbol) is { Segment: DhanInstruments.NseEquity } dhan)
            {
                ids.TryAdd(name, dhan);
            }
        }

        // The near month: on its own expiry day that is today's, as for the indices.
        var expiries = (await db.Instruments.AsNoTracking()
                .Where(i => i.Exchange == "NSE" && (i.OptionType == "CE" || i.OptionType == "PE")
                            && i.ExpiryDate != null && i.ExpiryDate >= today && names.Contains(i.Underlying))
                .GroupBy(i => i.Underlying)
                .Select(g => new { Underlying = g.Key, Expiry = g.Min(i => i.ExpiryDate) })
                .ToListAsync(cancellationToken))
            .Where(x => x.Expiry is not null)
            .ToDictionary(x => x.Underlying.Trim().ToUpperInvariant(), x => x.Expiry!.Value, StringComparer.Ordinal);

        var stocks = new List<DhanStockUnderlying>();
        var noId = new List<string>();
        var noExpiry = new List<string>();
        foreach (var name in names)
        {
            if (!ids.TryGetValue(name, out var dhan)) noId.Add(name);
            else if (!expiries.TryGetValue(name, out var expiry)) noExpiry.Add(name);
            else stocks.Add(new DhanStockUnderlying(name, dhan, expiry));
        }

        var warnings = new List<string>();
        if (names.Count == 0)
            warnings.Add("No NSE stock future is listed in the instrument table, so the F&O stocks are unknown. Has the morning's instrument refresh run?");
        if (noId.Count > 0)
            warnings.Add($"{noId.Count} F&O stock(s) have no Dhan id and are left out: {Sample(noId)}.");
        if (noExpiry.Count > 0)
            warnings.Add($"{noExpiry.Count} F&O stock(s) have no option expiry listed and are left out: {Sample(noExpiry)}.");

        return new DhanStockUniverse(today, stocks, warnings);
    }

    private static string Sample(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(10)) + (names.Count > 10 ? ", …" : string.Empty);
}

/// <summary>
/// The sweep's memory, shared by the rounds and the status endpoint (a
/// singleton): the day's universe, when each stock was last asked for, its last
/// outcome, the day's counts, and the pause after a refusal.
/// </summary>
/// <remarks>
/// The switch is read from configuration on every round
/// (<see cref="DhanStockChainSettings.Enabled"/>), so turning it on in
/// appsettings.Local.json needs no restart.
/// </remarks>
public sealed class DhanStockChainState
{
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    private readonly Dictionary<string, DateTime> _lastAsked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DhanChainOutcome> _outcomes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reachedThisPass = new(StringComparer.Ordinal);
    private DhanStockUniverse? _universe;
    private DateOnly _day;
    private int _pass, _asked, _recorded, _rows, _failed, _rateLimited;
    private int _passRecorded, _passFailed;
    private DateTime _passStartedUtc;
    private int _refusalsInARow;
    private DateTime? _pausedUntilUtc;
    private string? _pauseReason;

    public DhanStockChainState(IOptionsMonitor<DhanSettings> settings, TimeProvider? time = null)
    {
        _settings = settings;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Dhan:StockChains:Enabled, read now.</summary>
    public bool Enabled => _settings.CurrentValue.StockChains.Enabled;

    public DhanStockChainSettings Settings => _settings.CurrentValue.StockChains;

    /// <summary>Why the last round asked for no stock, when it asked for none; null after one that did.</summary>
    public string? LastSkip { get; private set; }

    /// <summary>The day's universe, when it has been built today.</summary>
    public DhanStockUniverse? Universe
    {
        get
        {
            lock (_lock) return _universe is { } u && u.Day == Today ? u : null;
        }
    }

    /// <summary>Keeps the day's universe and, the first time on a day, when each stock was last recorded today (after a restart, the sweep goes on where it was).</summary>
    public void SetUniverse(DhanStockUniverse universe, IReadOnlyDictionary<string, DateTime> recordedToday)
    {
        lock (_lock)
        {
            RollDay();
            _universe = universe;
            foreach (var (name, at) in recordedToday)
            {
                if (!_lastAsked.TryGetValue(name, out var asked) || asked < at) _lastAsked[name] = at;
            }
        }
    }

    public IReadOnlyDictionary<string, DateTime> LastAsked()
    {
        lock (_lock) return new Dictionary<string, DateTime>(_lastAsked, StringComparer.Ordinal);
    }

    /// <summary>Marked before the call, so a stock whose call fails or is cut short still waits its turn.</summary>
    public void MarkAsked(string name, DateTime atUtc)
    {
        lock (_lock)
        {
            RollDay();
            _lastAsked[name] = atUtc;
            _asked++;
        }
    }

    /// <summary>Records one stock's outcome; returns the pass it finished, when it finished one.</summary>
    public DhanStockPass? Record(DhanChainOutcome outcome, int universeSize)
    {
        lock (_lock)
        {
            RollDay();
            _outcomes[outcome.Underlying] = outcome;
            if (_reachedThisPass.Count == 0) _passStartedUtc = outcome.AttemptUtc;
            _reachedThisPass.Add(outcome.Underlying);

            switch (outcome.State)
            {
                case "recorded":
                    _recorded++;
                    _passRecorded++;
                    _rows += outcome.Rows;
                    _refusalsInARow = 0;
                    break;
                case "rate-limited":
                    _rateLimited++;
                    _passFailed++;
                    break;
                default:
                    _failed++;
                    _passFailed++;
                    break;
            }

            if (universeSize <= 0 || _reachedThisPass.Count < universeSize) return null;

            var finished = new DhanStockPass(_pass, _passStartedUtc, _time.GetUtcNow().UtcDateTime, _reachedThisPass.Count, _passRecorded, _passFailed);
            _pass++;
            _reachedThisPass.Clear();
            _passRecorded = _passFailed = 0;
            return finished;
        }
    }

    /// <summary>
    /// Dhan said too many requests: no stock chain until the pause is over. It
    /// doubles with each refusal in a row (<see cref="DhanStockChainSchedule.PauseAfter"/>),
    /// and a recorded stock chain resets it.
    /// </summary>
    public TimeSpan Refused(DateTime nowUtc, string reason)
    {
        lock (_lock)
        {
            _refusalsInARow++;
            var pause = DhanStockChainSchedule.PauseAfter(_refusalsInARow);
            _pausedUntilUtc = nowUtc + pause;
            _pauseReason = reason;
            return pause;
        }
    }

    /// <summary>The end of the pause, while one is on.</summary>
    public DateTime? PausedUntil(DateTime nowUtc)
    {
        lock (_lock) return _pausedUntilUtc is { } until && until > nowUtc ? until : null;
    }

    public void Skipped(string? reason) => LastSkip = reason;

    /// <summary>The newest outcome of every stock asked for today, newest first.</summary>
    public IReadOnlyList<DhanChainOutcome> Outcomes()
    {
        lock (_lock)
        {
            return _outcomes.Values
                .Where(o => IstTime.DateOf(o.AttemptUtc) == Today)
                .OrderByDescending(o => o.AttemptUtc)
                .ToList();
        }
    }

    public DhanStockSweep Sweep()
    {
        lock (_lock)
        {
            RollDay();
            var now = _time.GetUtcNow().UtcDateTime;
            bool paused = _pausedUntilUtc is { } until && until > now;
            return new DhanStockSweep(
                _day,
                _pass,
                _reachedThisPass.Count,
                _universe is { } u && u.Day == _day ? u.Stocks.Count : 0,
                _asked,
                _recorded,
                _rows,
                _failed,
                _rateLimited,
                paused ? _pausedUntilUtc : null,
                paused ? _pauseReason : null);
        }
    }

    private DateOnly Today => IstTime.DateOf(_time.GetUtcNow().UtcDateTime);

    /// <summary>A new IST day starts the counts, the pass and the order again; a pause runs out on its own.</summary>
    private void RollDay()
    {
        var today = Today;
        if (_day == today) return;
        _day = today;
        _lastAsked.Clear();
        _reachedThisPass.Clear();
        _pass = 1;
        _asked = _recorded = _rows = _failed = _rateLimited = 0;
        _passRecorded = _passFailed = 0;
        _refusalsInARow = 0;
    }
}

/// <summary>
/// The stock part of one chain round: which stocks, in the calls the index
/// chains left, each one's chain stored through <see cref="DhanChainRecorder"/>.
/// </summary>
public sealed class DhanStockChainRecorder
{
    private readonly DhanChainRecorder _chains;
    private readonly TradingDbContext _db;
    private readonly IMarketSessionService _sessions;
    private readonly DhanStockChainState _state;
    private readonly DhanRateGate _gate;
    private readonly TimeProvider _time;

    public DhanStockChainRecorder(
        DhanChainRecorder chains,
        TradingDbContext db,
        IMarketSessionService sessions,
        DhanStockChainState state,
        DhanRateGate gate,
        TimeProvider? time = null)
    {
        _chains = chains;
        _db = db;
        _sessions = sessions;
        _state = state;
        _gate = gate;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Asks for at most <see cref="DhanStockRoundPlan.Budget"/> stock chains, one
    /// after another through the chain gate, stopping at the round's latest start,
    /// when the chain window has no room, or at the first refusal.
    /// </summary>
    public async Task<DhanStockRound> RecordRoundAsync(DhanStockRoundPlan plan, CancellationToken cancellationToken)
    {
        var now = UtcNow;
        var outcomes = new List<DhanChainOutcome>();
        DhanStockPass? finished = null;

        string? skipped = await WhyNotAsync(plan, now, cancellationToken);
        if (skipped is null)
        {
            var universe = _state.Universe!;
            var settings = _state.Settings;
            foreach (var stock in DhanStockChainSchedule.Pick(universe.Stocks, _state.LastAsked(), plan.Budget))
            {
                var at = UtcNow;
                if (at > plan.LatestStartUtc || _gate.ChainCalls.WaitBeforeNext() > TimeSpan.Zero) break;
                cancellationToken.ThrowIfCancellationRequested();

                _state.MarkAsked(stock.Name, at);
                var outcome = await _chains.RecordStockAsync(stock, settings.StrikesEachSide, plan.DeadlineUtc, cancellationToken);
                finished = _state.Record(outcome, universe.Stocks.Count) ?? finished;
                outcomes.Add(outcome);

                if (outcome.State == "rate-limited")
                {
                    _state.Refused(UtcNow, $"{stock.Name} was refused as too many requests ({outcome.Detail})");
                    break;
                }

                // Nothing will work until a person acts, or Dhan is hanging: no more this round.
                if (outcome.State is "auth-failed" or "not-subscribed" or "cut-short") break;
            }

            if (outcomes.Count == 0) skipped = "no room left in the round by the time the index chains were done";
        }

        _state.Skipped(skipped);
        return new DhanStockRound(outcomes, skipped, _state.Sweep(), _gate.Today(), finished);
    }

    /// <summary>Why no stock chain is asked for this round, or null when some may be.</summary>
    private async Task<string?> WhyNotAsync(DhanStockRoundPlan plan, DateTime now, CancellationToken cancellationToken)
    {
        if (!_state.Enabled) return "off (Dhan:StockChains:Enabled=false)";
        if (!_sessions.IsMarketOpen(now, "NSE", "FO")) return "NSE F&O is closed";

        // The stocks may be what pushed an index chain over: they stand back first.
        if (plan.IndexRateLimited && _state.PausedUntil(now) is null)
            _state.Refused(now, "an index chain was refused as too many requests");
        if (_state.PausedUntil(now) is { } until)
            return $"paused until {IstTime.ToIst(until):HH:mm:ss} IST after a refusal";
        if (plan.Budget <= 0) return "the index chains used the round's chain calls";

        // Built at the day's first stock round and again every half hour, so a
        // morning instrument import that finished late is picked up the same day.
        var known = _state.Universe;
        if (known is null || now - known.BuiltUtc >= DhanStockChainSchedule.UniverseRefresh)
        {
            var today = IstTime.DateOf(now);
            var universe = await DhanStockUniverseBuilder.BuildAsync(_db, today, cancellationToken) with { BuiltUtc = now };
            _state.SetUniverse(universe, known is null
                ? await RecordedTodayAsync(universe, today, cancellationToken)
                : new Dictionary<string, DateTime>());
        }

        return _state.Universe!.Stocks.Count == 0
            ? $"no F&O stock to chain. {string.Join(" ", _state.Universe.Warnings)}"
            : null;
    }

    /// <summary>When each stock's chain was last stored today, so a restart in the session does not start the sweep from A again.</summary>
    private async Task<IReadOnlyDictionary<string, DateTime>> RecordedTodayAsync(DhanStockUniverse universe, DateOnly today, CancellationToken cancellationToken)
    {
        var names = universe.Stocks.Select(s => s.Name).ToList();
        var from = IstTime.StartOfDayUtc(today);
        var rows = await _db.OptionChainSnapshots.AsNoTracking()
            .Where(s => s.SourceKey == DhanProvider.Key && s.CapturedUtc >= from && names.Contains(s.Underlying))
            .GroupBy(s => s.Underlying)
            .Select(g => new { Underlying = g.Key, Last = g.Max(s => s.CapturedUtc) })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Underlying, r => r.Last, StringComparer.Ordinal);
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;
}
