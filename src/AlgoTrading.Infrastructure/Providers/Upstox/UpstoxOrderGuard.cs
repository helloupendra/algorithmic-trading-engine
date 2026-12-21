namespace AlgoTrading.Infrastructure.Providers.Upstox;

/// <summary>An order the desk asks Upstox to take. Always a limit order, in lots.</summary>
/// <param name="Symbol">The desk's option symbol: "NSE:NIFTY25DEC26000CE".</param>
/// <param name="Side">"BUY" or "SELL".</param>
public sealed record UpstoxOrderRequest(string Symbol, string Side, int Lots, decimal LimitPrice);

/// <summary>An order refused by the desk's own rules. Nothing was sent to Upstox.</summary>
public sealed class UpstoxOrderRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// The rules an Upstox order passes before it is sent: the owner's trading rules,
/// checked in one place so no caller can skip one.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Orders are switched on (<see cref="UpstoxOrderSettings.Enabled"/>).</item>
/// <item>An index option the day's Upstox list holds: never a future, never a stock.</item>
/// <item>A limit order at a positive price on the contract's tick.</item>
/// <item>Whole lots, from one to <see cref="UpstoxOrderSettings.MaxLots"/>, and under the freeze quantity.</item>
/// <item>A SELL only closes what the account holds long in that contract, never more:
/// the owner buys options and never sells them short.</item>
/// <item>At most <see cref="UpstoxOrderSettings.MaxOrdersPerDay"/> orders in an IST day.</item>
/// </list>
/// </remarks>
public static class UpstoxOrderGuard
{
    /// <summary>Checks what can be checked without the account; returns the quantity in units (lots × lot size).</summary>
    /// <exception cref="UpstoxOrderRefusedException">A rule is broken.</exception>
    public static int Check(UpstoxOrderRequest request, UpstoxInstrument? instrument, UpstoxOrderSettings settings, int placedToday)
    {
        if (!settings.Enabled)
            Refuse("Upstox orders are switched off (UPSTOX_ORDERS_ENABLED). Nothing was sent.");

        string side = (request.Side ?? string.Empty).Trim().ToUpperInvariant();
        if (side is not ("BUY" or "SELL")) Refuse($"An order is a BUY or a SELL, not \"{request.Side}\".");

        if (instrument is null)
            Refuse($"Upstox lists no index option for {request.Symbol} today. Only NIFTY, BANKNIFTY, FINNIFTY, MIDCPNIFTY, SENSEX and BANKEX options can be ordered.");

        if (request.Lots < 1 || request.Lots > settings.MaxLots)
            Refuse($"An order carries 1 to {settings.MaxLots} lots, not {request.Lots}.");

        int quantity = checked(request.Lots * instrument!.LotSize);
        if (instrument.FreezeQuantity is { } freeze && quantity > freeze)
            Refuse($"{quantity} units is over the exchange's freeze quantity of {freeze} for this contract.");

        if (request.LimitPrice <= 0) Refuse("A limit order needs a price above zero.");
        if (instrument.TickSize > 0 && request.LimitPrice % instrument.TickSize != 0)
            Refuse($"₹{request.LimitPrice} is not on the contract's tick of ₹{instrument.TickSize}.");

        if (placedToday >= settings.MaxOrdersPerDay)
            Refuse($"{placedToday} Upstox orders were placed today, the most allowed ({settings.MaxOrdersPerDay}). Nothing was sent.");

        return quantity;
    }

    /// <summary>A SELL closes a long and never opens a short.</summary>
    /// <param name="heldLong">The account's net quantity in the contract now, in units.</param>
    /// <exception cref="UpstoxOrderRefusedException">The sell would sell more than is held.</exception>
    public static void CheckSell(int quantity, decimal heldLong, string symbol)
    {
        if (heldLong <= 0)
            Refuse($"The account holds no long {symbol}, so a SELL would open a short. The desk only buys options. Nothing was sent.");
        if (quantity > heldLong)
            Refuse($"Selling {quantity} of {symbol} is more than the {heldLong} held, and the rest would be a short. Nothing was sent.");
    }

    private static void Refuse(string message) => throw new UpstoxOrderRefusedException(message);
}

/// <summary>How many Upstox orders this process has placed today (IST), for <see cref="UpstoxOrderSettings.MaxOrdersPerDay"/>.</summary>
public sealed class UpstoxOrderCounter(TimeProvider? time = null)
{
    private static readonly TimeSpan IstOffset = TimeSpan.FromMinutes(330);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private DateOnly _day;
    private int _count;

    public int Today
    {
        get
        {
            lock (_lock)
            {
                return _day == IstToday() ? _count : 0;
            }
        }
    }

    /// <summary>Counts one order, before it is sent: one that reached Upstox must be counted even if its answer never arrives.</summary>
    public void Add()
    {
        lock (_lock)
        {
            var today = IstToday();
            if (_day != today) (_day, _count) = (today, 0);
            _count++;
        }
    }

    private DateOnly IstToday() => DateOnly.FromDateTime((_time.GetUtcNow() + IstOffset).UtcDateTime);
}
