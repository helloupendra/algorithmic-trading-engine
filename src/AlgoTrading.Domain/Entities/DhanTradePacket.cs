namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One packet of Dhan's live market feed that changed an instrument's last
/// trade, kept as Dhan sent it with no conflation, as the trades recorder
/// (<c>market_data/live/dhan_trades.py</c>) wrote it: the trade half of a
/// footprint chart, beside the 200-level book in <see cref="DhanDepth200Update"/>.
/// </summary>
/// <remarks>
/// <para>
/// The live feed keeps about one tick a second per contract in <c>live_ticks</c>,
/// so trades at different prices inside a second collapse into one. Here every
/// packet that changed the last price, the last traded quantity, the last trade
/// time or the day's cumulative volume is a row; a packet that moved only the
/// book is not (the depth recorder keeps the book).
/// </para>
/// <para>
/// Only facts are stored. Which side started a trade is a reading made from
/// them later (the quote rule against <see cref="PriorBidPaise"/> and
/// <see cref="PriorAskPaise"/>, the tick rule as the fallback), never a column.
/// Dhan's feed is not the exchange's tick-by-tick trade feed: several trades
/// between two packets arrive as one <see cref="VolumeDelta"/> at the packet's
/// price, so a footprint built from these rows is an approximation
/// (docs/modules/dhan_connector.md, "NIFTY future trades for the footprint").
/// </para>
/// <para>
/// Prices are paise, as integers: NSE prices are whole multiples of the tick.
/// </para>
/// </remarks>
public class DhanTradePacket
{
    /// <summary>When the frame carrying the packet reached the recorder (UTC, microseconds). The hypertable's time column.</summary>
    public DateTime ReceivedUtc { get; set; }

    /// <summary>The IST trading day.</summary>
    public DateOnly SessionDate { get; set; }

    /// <summary>Dhan's security id of the instrument.</summary>
    public long SecurityId { get; set; }

    /// <summary>Dhan's segment ("NSE_FNO").</summary>
    public string ExchangeSegment { get; set; } = string.Empty;

    /// <summary>The platform's symbol the recorder subscribed ("NSE:NIFTY26DECFUT").</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>One of <see cref="DhanTradePacketKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>
    /// The process's stored rows in order, from 1; rows from one frame share
    /// <see cref="ReceivedUtc"/>, and this orders them. A hole means a row went to
    /// the recorder's file instead of the table, never a packet it did not see.
    /// </summary>
    public long Seq { get; set; }

    /// <summary>Which connect of the recorder process the packet came on (1, 2, …).</summary>
    public short Connection { get; set; }

    /// <summary>The feed response code: 8 for a Full packet, 4 for a Quote packet, 50 for a disconnect.</summary>
    public short? ResponseCode { get; set; }

    /// <summary>The last traded price, in paise.</summary>
    public int? LastPricePaise { get; set; }

    /// <summary>The last trade's quantity, in units (not lots). Dhan sends it as 16 bits.</summary>
    public int? LastQuantity { get; set; }

    /// <summary>Dhan's last trade time as it sent it, epoch seconds; whether it meant UTC or IST is read into <see cref="TradeTimeUtc"/>.</summary>
    public long? TradeTimeRaw { get; set; }

    /// <summary>
    /// The last trade time read as UTC (whole seconds); null while no fresh stamp
    /// has shown whether Dhan writes UTC or IST.
    /// </summary>
    public DateTime? TradeTimeUtc { get; set; }

    /// <summary>The day's cumulative traded volume after this packet, in units.</summary>
    public long? Volume { get; set; }

    /// <summary>
    /// <see cref="Volume"/> less the packet before it on the same connection
    /// (stored or not): the volume this packet moved, all of it at
    /// <see cref="LastPricePaise"/> as far as the feed says. Null on a
    /// <see cref="DhanTradePacketKinds.Snapshot"/> (the volume before it is not
    /// this socket's) and where the volume fell (a late packet, or a restarted count).
    /// </summary>
    public long? VolumeDelta { get; set; }

    /// <summary>The day's average traded price, in paise.</summary>
    public int? AvgPricePaise { get; set; }

    /// <summary>The quantity on the bid side of the whole book (Dhan's total buy quantity).</summary>
    public long? TotalBuyQuantity { get; set; }

    /// <summary>The quantity on the ask side of the whole book (Dhan's total sell quantity).</summary>
    public long? TotalSellQuantity { get; set; }

    /// <summary>The best bid after this packet, in paise; null in a Quote packet or with the side empty.</summary>
    public int? BidPricePaise { get; set; }

    public int? BidQuantity { get; set; }

    /// <summary>The best ask after this packet, in paise; null in a Quote packet or with the side empty.</summary>
    public int? AskPricePaise { get; set; }

    public int? AskQuantity { get; set; }

    /// <summary>
    /// The best bid the packet before this one on the connection showed (stored
    /// or not): the quote the trades in this packet met, which the quote rule
    /// classifies against. Null on a snapshot.
    /// </summary>
    public int? PriorBidPaise { get; set; }

    /// <summary>The best ask the packet before this one on the connection showed. Null on a snapshot.</summary>
    public int? PriorAskPaise { get; set; }

    /// <summary>
    /// The packet's own bytes, kept only where they are worth it: the first packet
    /// of each connection, a disconnect, and bytes the parser could not place (at
    /// most 50 a process).
    /// </summary>
    public byte[]? Raw { get; set; }

    /// <summary>A disconnect's reason (805: too many sockets on the client id, 807: token expired, …).</summary>
    public int? ReasonCode { get; set; }

    /// <summary>Why the row is out of the ordinary, in a few words.</summary>
    public string? Note { get; set; }
}

/// <summary>What a <see cref="DhanTradePacket"/> row holds.</summary>
public static class DhanTradePacketKinds
{
    /// <summary>The first trade-bearing packet of a connection: the state Dhan sends on subscribe. Its volume is not placed.</summary>
    public const string Snapshot = "snapshot";

    /// <summary>A later packet that changed the last price, quantity, trade time or the cumulative volume.</summary>
    public const string Trade = "trade";

    /// <summary>Dhan closing the socket, with its reason code.</summary>
    public const string Disconnect = "disconnect";

    /// <summary>Bytes the parser could not place, or another instrument's packet.</summary>
    public const string Unknown = "unknown";

    public static readonly IReadOnlyList<string> All = [Snapshot, Trade, Disconnect, Unknown];
}
