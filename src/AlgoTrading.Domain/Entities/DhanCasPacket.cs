namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One packet of Dhan's Closing Auction Session (CAS) feed, as the CAS recorder
/// received it: the parsed fields, and the packet's own bytes.
/// </summary>
/// <remarks>
/// <para>
/// NSE's cash market runs a closing auction from 15:30 to 15:40 IST from
/// 7 Dec 2026 (SEBI circular of 15 Oct 2026, para 4.2.1). Dhan streams it on
/// its market-feed socket in two packets: an instrument packet (128 bytes: the
/// indicative equilibrium price, the quantities at it, five levels of depth,
/// the imbalance and the reference price) and an index packet (33 bytes: the
/// indicative close of an index).
/// </para>
/// <para>
/// The layouts come from Dhan's documentation only; no auction had run when the
/// recorder was written. So every row keeps <see cref="Raw"/>, the bytes it was
/// parsed from, and a packet the parser could not place is stored as
/// <see cref="DhanCasPacketKinds.Unknown"/> with its bytes and nothing else. If
/// Dhan's real layout differs, the day can be parsed again from this table.
/// </para>
/// </remarks>
public class DhanCasPacket
{
    public long Id { get; set; }

    /// <summary>When the frame carrying the packet arrived. The hypertable's time column.</summary>
    public DateTime ReceivedUtc { get; set; }

    /// <summary>The IST trading day the auction belongs to.</summary>
    public DateOnly SessionDate { get; set; }

    /// <summary>One of <see cref="DhanCasPacketKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The feed response code: header byte 0, or byte 2 of an index packet.</summary>
    public short? ResponseCode { get; set; }

    /// <summary>Dhan's segment name ("NSE_EQ", "IDX_I"), from the packet's segment byte.</summary>
    public string? ExchangeSegment { get; set; }

    public long? SecurityId { get; set; }

    /// <summary>The platform's symbol the recorder subscribed under ("NSE:RELIANCE-EQ"); null when the packet names nothing it asked for.</summary>
    public string? Symbol { get; set; }

    /// <summary>An index packet's own name for the index, as Dhan sends it.</summary>
    public string? IndexName { get; set; }

    /// <summary>Indicative equilibrium price.</summary>
    public decimal? Iep { get; set; }

    /// <summary>Total buy quantity at the IEP.</summary>
    public long? BuyQuantity { get; set; }

    /// <summary>Total sell quantity at the IEP.</summary>
    public long? SellQuantity { get; set; }

    /// <summary>Indicative imbalance quantity at the IEP.</summary>
    public long? ImbalanceQuantity { get; set; }

    /// <summary>The auction's reference price (NSE transcode 7338).</summary>
    public decimal? ReferencePrice { get; set; }

    /// <summary>An index packet's indicative close.</summary>
    public decimal? IndicativeClose { get; set; }

    /// <summary>
    /// The five depth levels as JSON, best first:
    /// <c>[[bidQty, askQty, bidOrders, askOrders, bidPrice, askPrice], …]</c>.
    /// Null for anything but an instrument packet.
    /// </summary>
    public string? DepthJson { get; set; }

    /// <summary>
    /// A disconnect packet's reason code (805: too many sockets on the client id,
    /// 807: token expired, …).
    /// </summary>
    public int? ReasonCode { get; set; }

    /// <summary>The packet's bytes as received, header included.</summary>
    public byte[] Raw { get; set; } = [];
}

/// <summary>What a <see cref="DhanCasPacket"/> row holds.</summary>
public static class DhanCasPacketKinds
{
    /// <summary>The 128-byte instrument packet.</summary>
    public const string Instrument = "instrument";

    /// <summary>The 33-byte indicative index close.</summary>
    public const string Index = "index";

    /// <summary>Dhan closing the socket, with its reason code.</summary>
    public const string Disconnect = "disconnect";

    /// <summary>Anything else: a known market-feed packet, or bytes the parser could not place.</summary>
    public const string Unknown = "unknown";

    public static readonly IReadOnlyList<string> All = [Instrument, Index, Disconnect, Unknown];
}
