namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// How the live router works an order. Bound from "LiveTrading". The owner's
/// decisions of 22 Dec 2026 are the defaults: a limit at the touch, 10 s to
/// fill, three tries, everything closed at 15:10 IST.
/// </summary>
public sealed class LiveTradingOptions
{
    /// <summary>How long an order is given to fill before it is cancelled and tried again.</summary>
    public int FillWaitSeconds { get; set; } = 10;

    /// <summary>How often the order is read while it is given that time.</summary>
    public int PollSeconds { get; set; } = 2;

    /// <summary>Tries in one round, each at a fresh price. An entry gets one round; an exit gets rounds until it is closed.</summary>
    public int Attempts { get; set; } = 3;

    /// <summary>When every routed position is closed, IST ("HH:mm"). No new entry after it.</summary>
    public string SquareOffIst { get; set; } = "15:10";

    /// <summary>When the day's summary line is written, IST ("HH:mm").</summary>
    public string DayEndIst { get; set; } = "15:40";

    /// <summary>How often broker positions are matched against the live ledger.</summary>
    public int ReconcileMinutes { get; set; } = 2;

    /// <summary>A quote older than this, while the market is open, is no price: no order on it.</summary>
    public int MaxQuoteAgeSeconds { get; set; } = 15;

    /// <summary>The price step when the broker does not say (NSE and BSE index options: 0.05).</summary>
    public decimal DefaultTickSize { get; set; } = 0.05m;

    /// <summary>Send alerts for shadow trouble too, marked SHADOW, so the alert path is proven before live.</summary>
    public bool AlertsInShadow { get; set; } = true;

    /// <summary>Place an SL order at the broker after every entry, for when the desk itself is down.</summary>
    public bool BrokerSl { get; set; } = true;

    /// <summary>
    /// How far under the entry it is triggered, in percent of the premium. Far on purpose: the script's own exits
    /// come first. In the 60 days to 23 Dec 2026 no paper exit of a routed script was more than 38% under its entry.
    /// </summary>
    public decimal BrokerSlPercent { get; set; } = 50m;

    /// <summary>
    /// How far its limit is under its trigger, in percent of the trigger: room to fill in a fast fall. NSE refuses a
    /// limit outside its price range at the time of the trigger, so it cannot be any size.
    /// </summary>
    public decimal BrokerSlGapPercent { get; set; } = 20m;

    public TimeOnly SquareOff => Parse(SquareOffIst, new TimeOnly(15, 10));

    public TimeOnly DayEnd => Parse(DayEndIst, new TimeOnly(15, 40));

    /// <summary>When a Live script without a broker sign-in is said for the first time, before the 09:15 open (IST).</summary>
    public string SignInReminderIst { get; set; } = "08:45";

    public TimeOnly SignInReminder => Parse(SignInReminderIst, new TimeOnly(8, 45));

    private static TimeOnly Parse(string? text, TimeOnly fallback) =>
        TimeOnly.TryParseExact(text?.Trim(), "HH:mm", out var t) ? t : fallback;
}

/// <summary>A contract's latest quote, as the feed left it.</summary>
public sealed record LiveQuote(decimal? Ltp, decimal? Bid, decimal? Ask, DateTime UpdatedUtc)
{
    public double AgeSeconds(DateTime nowUtc) => Math.Max(0d, (nowUtc - UpdatedUtc).TotalSeconds);
}

/// <summary>What the router reads from the desk: quotes, lot sizes, the session, the kill switch.</summary>
public interface ILiveMarket
{
    Task<LiveQuote?> QuoteAsync(string symbol, CancellationToken cancellationToken);

    Task<int> LotSizeAsync(string symbol, CancellationToken cancellationToken);

    /// <summary>Why the contract cannot trade now, or null while it can.</summary>
    string? WhyClosed(string symbol, DateTime utcNow);

    Task<bool> KillSwitchOnAsync(CancellationToken cancellationToken);

    /// <summary>The paper run's open lots in a contract now (after the fill being routed): long positive, short negative.</summary>
    Task<int> PaperOpenLotsAsync(long runId, string symbol, CancellationToken cancellationToken);
}

/// <summary>What the router asks the broker account, apart from orders.</summary>
public interface ILiveBrokerAccount
{
    /// <summary>Why a live order cannot go now (not signed in today, orders switched off), or null when it can.</summary>
    Task<string?> WhyNotReadyAsync(CancellationToken cancellationToken);

    /// <summary>Money free for a new buy, or null when the broker does not say.</summary>
    Task<decimal?> AvailableMarginAsync(CancellationToken cancellationToken);

    /// <summary>The broker's price step for the contract, or null.</summary>
    Task<decimal?> TickSizeAsync(string symbol, CancellationToken cancellationToken);

    /// <summary>Net units the broker account holds per desk symbol. A contract the desk cannot name there is left out.</summary>
    Task<IReadOnlyDictionary<string, decimal>> NetPositionsAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken);

    /// <summary>
    /// Every contract the account holds or the desk traded in today, and each of
    /// <paramref name="symbols"/> (one the desk cannot name there is left out).
    /// </summary>
    /// <param name="known">Tags of the SL orders in the ledger: open on purpose, so not reported as left open.</param>
    Task<IReadOnlyList<BrokerContract>> ContractsAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> known, CancellationToken cancellationToken);

    /// <summary>Cancels every desk order still open at the broker, except those tagged <paramref name="keep"/>; returns how many.</summary>
    Task<int> CancelOpenDeskOrdersAsync(IReadOnlySet<string> keep, CancellationToken cancellationToken);
}

/// <summary>One contract as the broker account shows it.</summary>
/// <param name="Name">The desk's symbol when it was asked for, else the broker's own name.</param>
/// <param name="Net">Units held now, whoever traded them.</param>
/// <param name="DeskNet">What the desk's own orders (by their tag) bought less sold today.</param>
/// <param name="DeskTags">The tags of those orders.</param>
/// <param name="OpenDeskOrder">A desk order still open that is no known SL order, as "SELL NAME, 65 units at ₹120.00, tag …"; or null.</param>
public sealed record BrokerContract(string Name, decimal Net, decimal DeskNet, IReadOnlyList<string> DeskTags, string? OpenDeskOrder);

/// <summary>One order as the router tracks it.</summary>
/// <param name="Quantity">Units.</param>
/// <param name="Trigger">For an SL order: the price that sends it to the market.</param>
public sealed record VenueOrder(string Tag, IReadOnlyList<string> OrderIds, string Symbol, string Side, int Quantity, decimal Limit, decimal? Trigger = null);

/// <summary>Where an order stands.</summary>
/// <param name="FilledQuantity">Units filled so far.</param>
/// <param name="Final">Nothing more can happen to it (filled, cancelled or rejected).</param>
/// <param name="Rejected">The broker refused it.</param>
/// <param name="Found">False when the broker was asked and knows no such order.</param>
/// <param name="Triggered">It rests as a plain limit order: an SL order that is past its trigger.</param>
public sealed record VenueState(
    int FilledQuantity, decimal? AveragePrice, bool Final, bool Rejected, string Status, string? Message = null, bool Found = true, bool Triggered = false);

/// <summary>
/// Where an order goes: the broker in live, the quote in shadow. The router's
/// loop is the same for both, so shadow proves the loop that live will run.
/// </summary>
public interface ILiveVenue
{
    /// <summary>"SHADOW" or "LIVE".</summary>
    string Mode { get; }

    /// <exception cref="LiveOrderRefusedException">Refused; nothing is working at the broker.</exception>
    /// <exception cref="LiveOrderUnknownException">Sent, and its outcome is not known.</exception>
    Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken);

    /// <summary>An SL order with its tag, not sent yet: the tag is noted first.</summary>
    VenueOrder PrepareSl(string symbol, int quantity, decimal trigger, decimal limit);

    /// <summary>Sends a prepared SL order.</summary>
    /// <inheritdoc cref="PlaceAsync" path="/exception"/>
    Task<VenueOrder> PlaceSlAsync(VenueOrder sl, int lots, CancellationToken cancellationToken);

    Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken);

    /// <summary>Cancels what is left and reads it back until it is final, or as far as it got.</summary>
    Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken);
}

/// <summary>An order refused before anything was left working: by the desk's guard or by the broker.</summary>
public sealed class LiveOrderRefusedException(string message, bool byDesk) : Exception(message)
{
    public bool ByDesk { get; } = byDesk;
}

/// <summary>An order whose outcome is not known. Never sent again: the script stops until the owner looks.</summary>
public sealed class LiveOrderUnknownException(string message, string tag) : Exception(message)
{
    public string Tag { get; } = tag;
}

/// <summary>Makes the venue for a mode.</summary>
public interface ILiveVenues
{
    ILiveVenue For(string mode);
}
