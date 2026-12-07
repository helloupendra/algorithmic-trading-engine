// src/AlgoTrading.Api/Controllers/ManualOrdersController.cs

using AlgoTrading.Api.Security;
using AlgoTrading.Api.Services.LiveFeed;
using AlgoTrading.Api.Services;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.UseCases.LiveData;
using AlgoTrading.Contracts.LiveData;
using AlgoTrading.Contracts.Simulator;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Controllers;

/// <summary>
/// Orders placed by hand, in any segment, into a paper book of their own.
/// </summary>
/// <remarks>
/// Everything the platform books until now comes from a strategy. This is the
/// other half: an order the operator decides on — an MCX future, an equity, an
/// option — priced and sized by the rules of ITS OWN segment rather than by one
/// set of assumptions borrowed from index options.
///
/// Two of those rules are per-instrument and are read from the master rather
/// than guessed:
///   - tick size: MCX crude trades in 1.00 on the future and 0.10 on its
///     options, a BANKNIFTY option in 0.05, an NSE share in 0.10. A price that
///     is not a multiple of it is not a price the exchange would take.
///   - lot size: derivatives trade in lots, equity in shares. The resolver
///     returns 1 for a share, which makes "quantity" mean shares there and
///     lots everywhere else without the caller having to know the difference.
///
/// The fills are paper, and deliberately taken from the BOOK, not the last
/// trade: a buy pays the ask and a sell hits the bid. The last trade can be
/// minutes old and on the wrong side of a wide spread, and on an illiquid
/// strike that is the difference between a fill you could have had and one you
/// could not. The bid and ask arrive on every tick and were being dropped by
/// the API until this feature needed them.
///
/// Manual trades live in their own run — one book per user — so they never mix
/// into a strategy's P&amp;L, and so every tool that already understands a run
/// works on them unchanged: the position rows, the live P&amp;L, and the
/// per-position square-off.
///
/// Each order is intraday or carry forward, like a broker's MIS and NRML
/// (27 Sep: "if I want to carry forward, there should be a tick there and
/// ticking it is enough"). Unticked, the default, it is squared off at its
/// exchange's close; ticked, it is held overnight until closed or expired. The
/// tick can be changed on the open position afterwards.
/// </remarks>
[RequireModule(PlatformModules.Strategies)]
[ApiController]
[Route("api/[controller]")]
public class ManualOrdersController : ControllerBase
{
    /// <summary>The StrategyName a manual book carries, so it is recognisable everywhere.</summary>
    public const string BookStrategyName = "Manual";

    private readonly TradingDbContext _dbContext;
    private readonly IPaperTradingService _paperTrading;
    private readonly ILotSizeResolver _lotSizeResolver;
    private readonly UpsertWatchlistItemUseCase _upsertWatchlistItem;
    private readonly ILogger<ManualOrdersController> _logger;
    private readonly ManualOrderService _orders;

    /// <param name="deskEvents">Tells the console what changed; null where nobody is watching (tests).</param>
    public ManualOrdersController(
        TradingDbContext dbContext,
        IPaperTradingService paperTrading,
        ILotSizeResolver lotSizeResolver,
        UpsertWatchlistItemUseCase upsertWatchlistItem,
        ILogger<ManualOrdersController> logger,
        IDeskEventPublisher? deskEvents = null)
    {
        _dbContext = dbContext;
        _paperTrading = paperTrading;
        _lotSizeResolver = lotSizeResolver;
        _upsertWatchlistItem = upsertWatchlistItem;
        _logger = logger;
        // Placing is shared with the AI Trader, which books its paper buys in its own manual book the same way.
        _orders = new ManualOrderService(dbContext, paperTrading, lotSizeResolver, logger, deskEvents);
    }

    // ----------------------------------------------------------- instrument --

    /// <summary>
    /// What it costs to trade one instrument right now, and the rules its
    /// segment imposes: tick size, lot size, and what a unit of quantity means.
    /// </summary>
    [HttpGet("instrument")]
    [ViewerRefused("Adds a symbol with no quote yet to the live feed's recording list, so the broker socket subscribes it.")]
    public async Task<IActionResult> GetInstrument(
        [FromQuery] string symbol,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return BadRequest(new { message = "symbol is required." });

        symbol = symbol.Trim();

        var instrument = await _dbContext.Instruments
            .AsNoTracking()
            .Where(x => x.Symbol == symbol && x.IsEnabled)
            .Select(x => new
            {
                x.Symbol,
                x.Exchange,
                x.Segment,
                x.InstrumentType,
                x.Underlying,
                x.StrikePrice,
                x.ExpiryDate,
                x.TickSize
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (instrument is null)
            return NotFound(new { message = $"{symbol} is not in the instrument master." });

        var quote = await _dbContext.LiveQuotesLatest
            .AsNoTracking()
            .Where(x => x.Symbol == symbol)
            .Select(x => new
            {
                x.LastTradedPrice,
                x.BidPrice,
                x.AskPrice,
                x.BidSize,
                x.AskSize,
                x.Open,
                x.High,
                x.Low,
                x.Close,
                x.Volume,
                x.UpdatedUtc
            })
            .FirstOrDefaultAsync(cancellationToken);

        // Nothing quotes an instrument nobody asked for. The feed carries only
        // what is on the watchlist - about twenty symbols - so picking anything
        // else showed a ticket with three empty prices and no explanation. Put
        // it on the feed the moment it is looked at, exactly as the strategy
        // runner does for the contracts it resolves, and the first tick lands
        // within seconds.
        var todayIst = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        bool expired = instrument.ExpiryDate is { } expiry && expiry < todayIst;

        // A trader's lookup goes on at the lowest priority and within a daily
        // allowance, and a symbol already carried is left as it is (24 Nov 2026
        // review: this GET let a trader fill FYERS's 100-symbol socket).
        bool subscribing = false;
        string? feedNote = null;
        if (quote is null && !expired)
        {
            try
            {
                var outcome = await PersonFeedRequests.RequestAsync(_dbContext, User, symbol,
                    priority => _upsertWatchlistItem.ExecuteAsync(new UpsertWatchlistItemRequest
                    {
                        Symbol = symbol,
                        DataType = "symbolUpdate",
                        IsActive = true,
                        Priority = priority
                    }, cancellationToken), cancellationToken);
                subscribing = outcome != FeedRequestOutcome.OverDailyLimit;
                if (outcome == FeedRequestOutcome.OverDailyLimit)
                {
                    feedNote = $"Not added to the live feed: {PersonFeedRequests.PerTraderPerDay} new symbols a day is the limit.";
                    _logger.LogWarning("Manual ticket for {Symbol} not subscribed: user {UserId} reached the daily limit.",
                        symbol, User.GetUserId());
                }
                else if (outcome == FeedRequestOutcome.Added)
                {
                    _logger.LogInformation("Manual ticket subscribed {Symbol} to the live feed for user {UserId}.",
                        symbol, User.GetUserId());
                }
            }
            catch (Exception ex)
            {
                // Worth reporting, not worth failing the lookup: the rest of
                // the ticket (segment, tick, lot size) is still correct.
                _logger.LogWarning(ex, "Could not subscribe {Symbol} for the manual ticket.", symbol);
            }
        }

        // The day's move, worked out here so the ticket shows one number rather
        // than making the reader subtract two. Close is the PREVIOUS close in
        // this feed, which is what a change is measured from.
        decimal? change = quote?.LastTradedPrice is { } ltpNow && quote.Close is { } prevClose && prevClose != 0
            ? ltpNow - prevClose
            : null;
        decimal? changePercent = change is { } move && quote?.Close is { } basis && basis != 0
            ? move / basis * 100m
            : null;

        var lot = await _lotSizeResolver.ResolveAsync(symbol, cancellationToken);
        bool derivative = IsDerivative(instrument.InstrumentType);

        // What a market order would fill at now, by the rules Place books it by
        // (2 Nov): the touch, else the last trade across half the spread, and
        // nothing on a quote too old while the market is open. The ticket's
        // "Buy at" is then the price the order gets, and a frozen quote shows as
        // not tradable instead of as a price.
        var buy = await _paperTrading.QuoteLiveFillAsync(symbol, "BUY", cancellationToken);
        var sell = await _paperTrading.QuoteLiveFillAsync(symbol, "SELL", cancellationToken);

        return Ok(new
        {
            supportsIdempotency = true,
            symbol = instrument.Symbol,
            exchange = instrument.Exchange,
            segment = instrument.Segment,
            segmentLabel = SegmentLabel(instrument.Exchange, instrument.Segment, instrument.InstrumentType),
            instrumentType = instrument.InstrumentType,
            underlying = instrument.Underlying,
            strikePrice = instrument.StrikePrice,
            expiryDate = instrument.ExpiryDate,

            // The two segment rules the ticket has to obey.
            tickSize = instrument.TickSize,
            lotSize = lot.LotSize,
            lotSizeSource = lot.Source,
            // Derivatives are ordered in lots; a share is ordered in shares.
            // The resolver returns 1 for a share, so the arithmetic is the same
            // either way and only the WORD changes.
            quantityUnit = derivative ? "lots" : "shares",

            // Null rather than a stale number: an index is not quoted, and an
            // untraded strike has an empty book.
            ltp = quote?.LastTradedPrice,
            bid = quote?.BidPrice,
            ask = quote?.AskPrice,
            bidSize = quote?.BidSize,
            askSize = quote?.AskSize,
            open = quote?.Open,
            high = quote?.High,
            low = quote?.Low,
            prevClose = quote?.Close,
            volume = quote?.Volume,
            change,
            changePercent,
            quoteUpdatedUtc = quote?.UpdatedUtc,
            // True when the symbol is on the feed and its first tick is awaited:
            // the ticket says "waiting for the first tick" instead of showing blanks.
            subscribing,
            // Why it is not on the feed, when a trader's daily allowance is used.
            feedNote,
            // A contract the calendar has already retired. It will never quote
            // again, so the ticket says so plainly instead of waiting.
            expired,

            // What a market order would actually pay right now; null when it
            // would be refused, and why.
            buyAt = expired ? null : buy.Price,
            sellAt = expired ? null : sell.Price,
            tradable = !expired && (buy.Price is > 0 || sell.Price is > 0),
            untradableReason = expired || quote is null ? null : buy.Refusal ?? sell.Refusal
        });
    }

    // ---------------------------------------------------------------- book --

    /// <summary>The caller's manual book, or null when they have never placed one.</summary>
    [HttpGet("book")]
    public async Task<IActionResult> GetBook(CancellationToken cancellationToken)
    {
        long userId = User.GetRequiredUserId();
        var book = await ManualBook.FindAsync(_dbContext, userId, cancellationToken);

        if (book is null)
            return Ok(new { runId = (long?)null, message = "No manual trades placed yet." });

        return Ok(new { runId = book.Id, status = book.Status, startedUtc = book.StartedUtc });
    }

    // --------------------------------------------------------------- place --

    /// <param name="Symbol">Exact broker symbol, e.g. "MCX:CRUDEOIL26SEPFUT".</param>
    /// <param name="Side">BUY or SELL.</param>
    /// <param name="Quantity">Lots for a derivative, shares for equity.</param>
    /// <param name="LimitPrice">
    /// Optional. Omitted, the order fills at the far side of the book (a buy at
    /// the ask, a sell at the bid), which is what a market order would get.
    /// </param>
    /// <param name="StopLossPrice">Optional. A price level for THIS position only.</param>
    /// <param name="TargetPrice">Optional. A price level for THIS position only.</param>
    /// <param name="CarryForward">
    /// Hold the position overnight (a broker's carry-forward product). False,
    /// the default, is intraday: squared off at its exchange's close — NSE and
    /// BSE at 15:30 IST (an option or future at 15:45 from 7 Dec 2026, but on its index's expiry day),
    /// MCX at its own close (<see cref="ManualIntradaySquareOff"/>).
    /// </param>
    public sealed record PlaceManualOrderRequest(
        string Symbol,
        string Side,
        int Quantity,
        decimal? LimitPrice,
        decimal? StopLossPrice = null,
        decimal? TargetPrice = null,
        bool CarryForward = false,
        Guid? ClientOrderId = null);

    /// <summary>Books one paper order into the caller's manual book (<see cref="ManualOrderService"/>).</summary>
    [HttpPost]
    [HttpPost("keyed")]
    public async Task<IActionResult> Place(
        [FromBody] PlaceManualOrderRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Symbol))
            return BadRequest(new { message = "symbol is required." });

        if (request.ClientOrderId is null || request.ClientOrderId == Guid.Empty)
            return BadRequest(new { message = "clientOrderId is required and must be a non-empty UUID. Refresh the order page before placing an order." });

        var outcome = await _orders.PlaceAsync(new ManualOrderCommand(
            User.GetRequiredUserId(),
            User.GetUserName() ?? "unknown",
            request.Symbol,
            request.Side,
            request.Quantity,
            request.LimitPrice,
            request.StopLossPrice,
            request.TargetPrice,
            request.CarryForward, ClientOrderId: request.ClientOrderId), cancellationToken);

        if (outcome.Fill is not { } fill) return StatusCode(outcome.StatusCode, outcome.Refusal);

        return FillResponse(fill);
    }

    [HttpGet("receipts/{clientOrderId:guid}")]
    public async Task<IActionResult> Receipt(Guid clientOrderId, CancellationToken cancellationToken)
    {
        var outcome = await _orders.ReadReceiptAsync(User.GetRequiredUserId(), clientOrderId, null, cancellationToken);
        return outcome?.Fill is { } fill ? FillResponse(fill) : NotFound(new { message = "No committed order with this clientOrderId." });
    }

    private IActionResult FillResponse(ManualOrderFill fill)
    {

        return Ok(new
        {
            message = fill.Message,
            runId = fill.RunId,
            groupId = fill.GroupId,
            symbol = fill.Symbol,
            side = fill.Side,
            quantity = fill.Quantity,
            lotSize = fill.LotSize,
            filledQuantity = fill.FilledQuantity,
            price = (decimal?)fill.Price,
            priceBasis = fill.PriceBasis,
            stopLossPrice = fill.StopLossPrice,
            targetPrice = fill.TargetPrice,
            carryForward = fill.CarryForward,
            signalId = fill.SignalId
        });
    }

    // -------------------------------------------------------------- helpers --

    private static bool IsDerivative(string? instrumentType) =>
        instrumentType is "CE" or "PE" or "FUT";

    /// <summary>"MCX commodity option", "NSE equity", ... — for the ticket's header.</summary>
    private static string SegmentLabel(string? exchange, string? segment, string? instrumentType)
    {
        string kind = instrumentType switch
        {
            "CE" or "PE" => "option",
            "FUT" => "future",
            _ => segment == "CM" ? "equity" : "instrument"
        };

        string family = segment switch
        {
            "COM" => "commodity",
            "FO" => "F&O",
            "CM" => string.Empty,
            _ => segment ?? string.Empty
        };

        return string.Join(' ', new[] { exchange, family, kind }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }
}
