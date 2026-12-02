namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One stored update of one side of an instrument's 200-level order book, from
/// Dhan's Full Market Depth feed (₹999 plan), as the depth recorder
/// (<c>market_data/live/dhan_depth.py</c>) wrote it.
/// </summary>
/// <remarks>
/// <para>
/// Dhan sends each side's whole visible book, 200 levels, in every packet. Most
/// of it is the same as the packet before, so a side is stored as a
/// <see cref="DhanDepth200Kinds.Snapshot"/> (the whole book) on the first packet
/// of every connection and about once a minute after, and in between as a
/// <see cref="DhanDepth200Kinds.Change"/> per packet: only the price levels whose
/// quantity or order count moved, a level that left the book with quantity 0.
/// The book at any moment is the last snapshot before it with the changes after
/// that applied in <see cref="Seq"/> order (<c>DhanDepth200Book</c>).
/// </para>
/// <para>
/// Every row also carries its side's book after it in summary (best price and
/// quantity, the edge of the visible book, levels, total quantity and orders):
/// top of book and depth totals read without unpacking a level, and a rebuild
/// checks each step against them.
/// </para>
/// <para>
/// Prices are paise, as integers: NSE prices are whole multiples of the tick.
/// No Dhan depth packet carries an exchange time, so <see cref="ReceivedUtc"/> is
/// when the frame reached the recorder.
/// </para>
/// </remarks>
public class DhanDepth200Update
{
    /// <summary>When the frame carrying the packet reached the recorder (UTC). The hypertable's time column.</summary>
    public DateTime ReceivedUtc { get; set; }

    /// <summary>The IST trading day.</summary>
    public DateOnly SessionDate { get; set; }

    /// <summary>Dhan's security id of the instrument.</summary>
    public long SecurityId { get; set; }

    /// <summary>Dhan's segment ("NSE_FNO", "NSE_EQ").</summary>
    public string ExchangeSegment { get; set; } = string.Empty;

    /// <summary>The platform's symbol the recorder subscribed ("NSE:NIFTY26DECFUT").</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary><c>bid</c> or <c>ask</c>; empty for a disconnect or an unknown packet.</summary>
    public string Side { get; set; } = string.Empty;

    /// <summary>One of <see cref="DhanDepth200Kinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>
    /// The side's stored rows in order, counted by one recorder process from 1.
    /// A change whose Seq is not its predecessor's plus one follows a lost row.
    /// </summary>
    public long Seq { get; set; }

    /// <summary>Which connect of the recorder process the packet came on (1, 2, …).</summary>
    public short Connection { get; set; }

    /// <summary>The row's price levels in paise, best first: the whole book for a snapshot, the moved levels for a change.</summary>
    public int[] PricesPaise { get; set; } = [];

    /// <summary>The quantity at each of <see cref="PricesPaise"/>; 0 in a change means the level left the book.</summary>
    public int[] Quantities { get; set; } = [];

    /// <summary>The order count at each of <see cref="PricesPaise"/>.</summary>
    public int[] Orders { get; set; } = [];

    /// <summary>The side's best price after this row, in paise; null when the side is empty.</summary>
    public int? BestPricePaise { get; set; }

    /// <summary>The quantity at the best price after this row.</summary>
    public int? BestQuantity { get; set; }

    /// <summary>The far edge of the visible book after this row (its 200th level when full), in paise.</summary>
    public int? EdgePricePaise { get; set; }

    /// <summary>Price levels in the side's visible book after this row.</summary>
    public short Levels { get; set; }

    /// <summary>The quantity summed over the side's visible book after this row.</summary>
    public long TotalQuantity { get; set; }

    /// <summary>The orders summed over the side's visible book after this row.</summary>
    public long TotalOrders { get; set; }

    /// <summary>
    /// The packet's own bytes, kept only where they are worth it: the first packet
    /// of each side on each connection, a packet that read oddly, a disconnect, and
    /// bytes the parser could not place.
    /// </summary>
    public byte[]? Raw { get; set; }

    /// <summary>The feed response code of an unknown or disconnect packet.</summary>
    public short? ResponseCode { get; set; }

    /// <summary>A disconnect's reason (805: too many sockets on the client id, 807: token expired, …).</summary>
    public int? ReasonCode { get; set; }

    /// <summary>Why the row keeps its bytes, in a few words.</summary>
    public string? Note { get; set; }
}

/// <summary>What a <see cref="DhanDepth200Update"/> row holds.</summary>
public static class DhanDepth200Kinds
{
    /// <summary>The side's whole visible book.</summary>
    public const string Snapshot = "snapshot";

    /// <summary>The levels that moved since the side's previous row.</summary>
    public const string Change = "change";

    /// <summary>Dhan closing the socket, with its reason code.</summary>
    public const string Disconnect = "disconnect";

    /// <summary>Bytes the parser could not place, or another instrument's book.</summary>
    public const string Unknown = "unknown";

    public static readonly IReadOnlyList<string> All = [Snapshot, Change, Disconnect, Unknown];
}

/// <summary>The two sides of a book, as <see cref="DhanDepth200Update.Side"/> names them.</summary>
public static class DhanDepth200Sides
{
    public const string Bid = "bid";
    public const string Ask = "ask";

    public static readonly IReadOnlyList<string> All = [Bid, Ask];
}
