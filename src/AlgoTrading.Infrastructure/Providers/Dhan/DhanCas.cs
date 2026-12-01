using System.Globalization;
using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>One trading day's recording window: when the socket opens and when it must be closed.</summary>
public sealed record DhanCasWindow(DateOnly Session, DateTime ConnectUtc, DateTime DisconnectUtc);

/// <summary>What the recorder did on one IST day, as far as this API process knows.</summary>
/// <param name="Starts">Processes started today.</param>
/// <param name="Stopped">True once a run ended in a way another start would only repeat (Dhan refused, or the window was used up).</param>
public sealed record DhanCasDay(DateOnly Session, int Starts, DateTime? LastStartUtc, bool Running, bool Stopped)
{
    public static DhanCasDay None(DateOnly session) => new(session, 0, null, false, false);
}

/// <summary>
/// When the closing auction is recorded. Pure, so the window, the holiday skip and
/// the retry rule are pinned by tests.
/// </summary>
/// <remarks>
/// <para>
/// The auction runs 15:30–15:40 IST and closes at a random moment between 15:38
/// and 15:40 (SEBI circular of 15 Oct 2026, para 4.2.1). The socket opens two
/// minutes before the cash close, so it is connected and subscribed before the
/// first packet, and closes twelve minutes after it, two past the latest random
/// close. The times are read from the day's cash close (the session service's
/// CM segment), not written as 15:28 and 15:42, so a special session's close
/// moves them with it.
/// </para>
/// <para>
/// Nothing before <see cref="EquityMarketHours.ClosingAuctionFrom"/>: there is no
/// auction to record, and a socket opened for nothing is one of the account's five.
/// </para>
/// </remarks>
public static class DhanCasSchedule
{
    /// <summary>The socket opens this long before the cash close.</summary>
    public static readonly TimeSpan ConnectBeforeClose = TimeSpan.FromMinutes(2);

    /// <summary>And is closed this long after it: the auction ends by 15:40, plus two minutes for the last packets.</summary>
    public static readonly TimeSpan DisconnectAfterClose = TimeSpan.FromMinutes(12);

    /// <summary>A start later than this before the disconnect would catch at most the random close; none is made.</summary>
    public static readonly TimeSpan LastStartBeforeDisconnect = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Starts allowed in a day: the first, and two more after a process that failed
    /// early (the API's session briefly unreadable, a crash). Bounded, because a
    /// reconnect loop is how the client id got blocked on 16 Sep 2026.
    /// </summary>
    public const int MaxStartsPerDay = 3;

    /// <summary>The least time between two starts on one day.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The window on an IST day, or null when there is none: not an NSE trading
    /// day, or a day before the auction began.
    /// </summary>
    /// <param name="cashCloseUtc">The day's cash close, from the session service (CM).</param>
    public static DhanCasWindow? WindowOn(DateOnly day, bool isTradingDay, DateTime cashCloseUtc)
    {
        if (!isTradingDay || day < EquityMarketHours.ClosingAuctionFrom) return null;
        return new DhanCasWindow(day, cashCloseUtc - ConnectBeforeClose, cashCloseUtc + DisconnectAfterClose);
    }

    /// <summary>Whether to start the recorder now.</summary>
    public static bool Due(DateTime nowUtc, DhanCasWindow? window, DhanCasDay today)
    {
        if (window is null || today.Session != window.Session) return false;
        if (today.Running || today.Stopped || today.Starts >= MaxStartsPerDay) return false;
        if (today.LastStartUtc is { } last && nowUtc - last < RetryAfter) return false;
        return nowUtc >= window.ConnectUtc && nowUtc < window.DisconnectUtc - LastStartBeforeDisconnect;
    }

    /// <summary>
    /// What a process's exit code means. The contract with
    /// <c>market_data/live/dhan_cas.py</c>: change both together.
    /// </summary>
    public static DhanCasExit ReadExit(int? exitCode) => exitCode switch
    {
        0 => DhanCasExit.Recorded,
        3 => DhanCasExit.NothingStreamed,
        4 => DhanCasExit.Refused,
        _ => DhanCasExit.Failed,
    };
}

/// <summary>How one recorder process ended.</summary>
public enum DhanCasExit
{
    /// <summary>Exit 0: it stayed to the end of the window and stored auction packets.</summary>
    Recorded,

    /// <summary>Exit 3: it stayed to the end and Dhan sent no auction packet at all.</summary>
    NothingStreamed,

    /// <summary>Exit 4: Dhan refused it (the token, the data plan, or 805 for too many sockets), or another recorder held the lock. Not tried again today.</summary>
    Refused,

    /// <summary>Anything else: it may be started again while the window and the day's starts allow.</summary>
    Failed,
}

/// <summary>
/// The recorder's day, shared by the scheduler that starts it and the status
/// endpoint that reports it. A singleton; an API restart starts the day afresh,
/// which allows at most <see cref="DhanCasSchedule.MaxStartsPerDay"/> more starts.
/// </summary>
public sealed class DhanCasState
{
    private readonly object _gate = new();
    private DhanCasDay? _day;

    /// <summary>The last process's outcome, in a line; null before the first.</summary>
    public string? LastOutcome { get; private set; }

    public DateTime? LastEndedUtc { get; private set; }

    public DhanCasDay Today(DateOnly session)
    {
        lock (_gate)
        {
            return _day is { } day && day.Session == session ? day : DhanCasDay.None(session);
        }
    }

    public void Started(DateOnly session, DateTime atUtc)
    {
        lock (_gate)
        {
            var day = Today(session);
            _day = day with { Starts = day.Starts + 1, LastStartUtc = atUtc, Running = true };
        }
    }

    public void Ended(DateOnly session, DateTime atUtc, DhanCasExit exit, string outcome)
    {
        lock (_gate)
        {
            var day = Today(session);
            // Recorded and NothingStreamed both ran to the end of the window.
            _day = day with { Running = false, Stopped = day.Stopped || exit != DhanCasExit.Failed };
            LastOutcome = outcome;
            LastEndedUtc = atUtc;
        }
    }
}

/// <summary>One instrument the recorder subscribes in CAS mode.</summary>
/// <param name="Symbol">The platform's symbol ("NSE:RELIANCE-EQ", "NSE:NIFTY50-INDEX").</param>
/// <param name="Segment">Dhan's segment name ("NSE_EQ", "IDX_I").</param>
/// <param name="Kind"><c>stock</c> or <c>index</c>.</param>
public sealed record DhanCasInstrument(string Symbol, string Segment, long SecurityId, string Kind);

public sealed record DhanCasUniverse(IReadOnlyList<DhanCasInstrument> Instruments, IReadOnlyList<string> Warnings)
{
    public int Stocks => Instruments.Count(i => i.Kind == DhanCasUniverseBuilder.StockKind);
    public int Indices => Instruments.Count(i => i.Kind == DhanCasUniverseBuilder.IndexKind);
}

/// <summary>
/// What the recorder subscribes: every NSE stock with a future still listed (the
/// F&amp;O stocks, about 210), as its NSE_EQ instrument, and the NSE indices.
/// </summary>
/// <remarks>
/// The stocks come from the instrument table and their Dhan ids from the morning's
/// Dhan instrument import, the same two tables the live feed's universe reads. A
/// stock without a Dhan id is left out and named in the warnings, never guessed.
/// BSE's indices are not asked for: the auction is NSE's cash market.
/// </remarks>
public sealed class DhanCasUniverseBuilder
{
    public const string StockKind = "stock";
    public const string IndexKind = "index";

    /// <summary>The NSE indices, by the platform's symbols; their Dhan ids are the fixed ones in <see cref="DhanInstruments.Indices"/>.</summary>
    public static readonly IReadOnlyList<string> NseIndices =
    [
        "NSE:NIFTY50-INDEX", "NSE:NIFTYBANK-INDEX", "NSE:FINNIFTY-INDEX", "NSE:MIDCPNIFTY-INDEX", "NSE:NIFTYNXT50-INDEX",
    ];

    private readonly TradingDbContext _db;
    private readonly DhanCasSettings _settings;

    public DhanCasUniverseBuilder(TradingDbContext db, IOptions<DhanSettings> settings)
    {
        _db = db;
        _settings = settings.Value.Cas;
    }

    public async Task<DhanCasUniverse> BuildAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();

        var underlyings = await _db.Instruments.AsNoTracking()
            .Where(i => i.Exchange == "NSE" && i.InstrumentType == "FUT" && i.ExpiryDate != null && i.ExpiryDate >= today)
            .Select(i => i.Underlying)
            .Distinct()
            .ToListAsync(cancellationToken);

        var wanted = underlyings
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim().ToUpperInvariant())
            .Where(u => !UnderlyingCatalog.IsIndex(u))
            .Distinct(StringComparer.Ordinal)
            .Select(u => $"NSE:{u}-EQ")
            .ToList();

        var mapped = (await _db.InstrumentVendorSymbols.AsNoTracking()
                .Where(v => v.ProviderKey == DhanProvider.Key && wanted.Contains(v.CanonicalSymbol))
                .Select(v => new { v.CanonicalSymbol, v.VendorSymbol })
                .ToListAsync(cancellationToken))
            .GroupBy(v => v.CanonicalSymbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().VendorSymbol, StringComparer.OrdinalIgnoreCase);

        var instruments = new List<DhanCasInstrument>();
        var missing = new List<string>();
        foreach (var symbol in wanted.Order(StringComparer.Ordinal))
        {
            if (mapped.TryGetValue(symbol, out var vendor) &&
                DhanInstrument.Parse(vendor) is { Segment: DhanInstruments.NseEquity } dhan)
            {
                instruments.Add(new DhanCasInstrument(symbol, dhan.Segment, dhan.SecurityId, StockKind));
            }
            else
            {
                missing.Add(symbol);
            }
        }

        if (wanted.Count == 0)
            warnings.Add("No NSE stock future is listed in the instrument table: the F&O stocks are unknown, so none is subscribed. Has the morning's instrument refresh run?");
        if (missing.Count > 0)
            warnings.Add($"{missing.Count} F&O stock(s) have no Dhan id and are left out: {string.Join(", ", missing.Take(10))}{(missing.Count > 10 ? ", …" : string.Empty)}.");

        if (_settings.SubscribeIndices)
        {
            instruments.AddRange(NseIndices.Select(s =>
            {
                var dhan = DhanInstruments.Indices[s];
                return new DhanCasInstrument(s, dhan.Segment, dhan.SecurityId, IndexKind);
            }));
        }

        return new DhanCasUniverse(instruments, warnings);
    }
}

/// <summary>A packet as the recorder posts it (<c>POST /api/Dhan/cas/packets</c>).</summary>
/// <param name="Raw">The packet's bytes, base64.</param>
/// <param name="Depth">Five rows of [bidQty, askQty, bidOrders, askOrders, bidPrice, askPrice], best first.</param>
public sealed record DhanCasPacketIn(
    DateTime ReceivedUtc,
    string Kind,
    string Raw,
    int? Code = null,
    string? Segment = null,
    long? SecurityId = null,
    string? Symbol = null,
    string? IndexName = null,
    decimal? Iep = null,
    long? BuyQuantity = null,
    long? SellQuantity = null,
    long? ImbalanceQuantity = null,
    decimal? ReferencePrice = null,
    decimal? IndicativeClose = null,
    IReadOnlyList<IReadOnlyList<decimal?>>? Depth = null,
    int? Reason = null);

public sealed record DhanCasBatch(DateOnly Session, IReadOnlyList<DhanCasPacketIn>? Packets);

/// <summary>A batch refused as a whole, with why.</summary>
public sealed class DhanCasBatchException(string message) : ArgumentException(message);

/// <summary>Writes the recorder's packets, every one as it came: no packet is merged, dropped or rewritten.</summary>
public sealed class DhanCasStore
{
    /// <summary>The most packets one post may carry. The recorder sends about two seconds' worth at a time.</summary>
    public const int MaxBatch = 5000;

    /// <summary>The longest packet kept. Dhan's are 128 and 33 bytes; a frame the parser could not split is kept whole, up to this.</summary>
    public const int MaxRawBytes = 16 * 1024;

    private static readonly JsonSerializerOptions DepthJson = new();

    private readonly TradingDbContext _db;

    public DhanCasStore(TradingDbContext db) => _db = db;

    /// <summary>Validates the whole batch first, then stores it in one save; returns the rows written.</summary>
    /// <exception cref="DhanCasBatchException">The batch is refused as a whole; nothing was stored.</exception>
    public async Task<int> StoreAsync(DhanCasBatch batch, CancellationToken cancellationToken = default)
    {
        var rows = ToRows(batch);
        if (rows.Count == 0) return 0;
        _db.DhanCasPackets.AddRange(rows);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ChangeTracker.Clear();
        return rows.Count;
    }

    /// <summary>The rows a batch becomes. Public for tests.</summary>
    public static List<DhanCasPacket> ToRows(DhanCasBatch batch)
    {
        var packets = batch.Packets ?? [];
        if (packets.Count > MaxBatch) throw new DhanCasBatchException($"At most {MaxBatch} packets per post; this one has {packets.Count}.");

        var rows = new List<DhanCasPacket>(packets.Count);
        for (int i = 0; i < packets.Count; i++)
        {
            var p = packets[i];
            if (!DhanCasPacketKinds.All.Contains(p.Kind))
                throw new DhanCasBatchException($"Packet {i}: kind \"{p.Kind}\" is not one of {string.Join(", ", DhanCasPacketKinds.All)}.");

            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(p.Raw ?? string.Empty);
            }
            catch (FormatException)
            {
                throw new DhanCasBatchException($"Packet {i}: raw is not base64.");
            }

            if (raw.Length == 0 || raw.Length > MaxRawBytes)
                throw new DhanCasBatchException($"Packet {i}: raw holds {raw.Length} bytes; 1 to {MaxRawBytes} are kept.");
            if (p.Depth is { } depth && (depth.Count > 5 || depth.Any(level => level.Count != 6)))
                throw new DhanCasBatchException($"Packet {i}: depth must be at most five rows of six numbers.");

            rows.Add(new DhanCasPacket
            {
                ReceivedUtc = DateTime.SpecifyKind(p.ReceivedUtc.ToUniversalTime(), DateTimeKind.Utc),
                SessionDate = batch.Session,
                Kind = p.Kind,
                ResponseCode = p.Code is { } code ? (short)Math.Clamp(code, short.MinValue, short.MaxValue) : null,
                ExchangeSegment = Cut(p.Segment, 16),
                SecurityId = p.SecurityId,
                Symbol = Cut(p.Symbol, 64),
                IndexName = Cut(p.IndexName, 32),
                Iep = p.Iep,
                BuyQuantity = p.BuyQuantity,
                SellQuantity = p.SellQuantity,
                ImbalanceQuantity = p.ImbalanceQuantity,
                ReferencePrice = p.ReferencePrice,
                IndicativeClose = p.IndicativeClose,
                DepthJson = p.Depth is null ? null : JsonSerializer.Serialize(p.Depth, DepthJson),
                ReasonCode = p.Reason,
                Raw = raw,
            });
        }

        return rows;
    }

    /// <summary>How many packets of each kind a session has stored.</summary>
    public async Task<IReadOnlyDictionary<string, int>> CountsAsync(DateOnly session, CancellationToken cancellationToken = default)
    {
        var counts = await _db.DhanCasPackets.AsNoTracking()
            .Where(p => p.SessionDate == session)
            .GroupBy(p => p.Kind)
            .Select(g => new { Kind = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return counts.ToDictionary(c => c.Kind, c => c.Count, StringComparer.Ordinal);
    }

    private static string? Cut(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length > max ? text[..max] : text;
}

/// <summary>The recorder's command line: the contract with <c>market_data/live/dhan_cas.py</c>.</summary>
public static class DhanCasCommand
{
    public const string Module = "market_data.live.dhan_cas";

    public static IReadOnlyList<string> Arguments(DhanCasWindow window) =>
    [
        "-m", Module,
        "--session", window.Session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "--until", window.DisconnectUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
    ];
}
