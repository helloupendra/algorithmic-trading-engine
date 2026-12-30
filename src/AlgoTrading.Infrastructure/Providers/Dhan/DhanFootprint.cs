using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Services;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>
/// One stored trades-recorder row as the footprint reads it: the columns it
/// needs and nothing else (<see cref="DhanTradePacket"/> has the meaning of each).
/// </summary>
public readonly record struct DhanFootprintRow(
    DateTime ReceivedUtc,
    long Seq,
    string Kind,
    int? PricePaise,
    int? LastQuantity,
    DateTime? TradeTimeUtc,
    long? Volume,
    long? VolumeDelta,
    int? PriorBidPaise,
    int? PriorAskPaise);

/// <summary>Who started a trade, as far as the rows can say.</summary>
public enum DhanAggressor
{
    Unknown,
    Buy,
    Sell,
}

/// <summary>How a packet's side was decided.</summary>
public enum DhanSideRule
{
    /// <summary>At or through the quote the trade met: at or above the prior ask, or at or below the prior bid.</summary>
    Quote,

    /// <summary>Inside the quote, or with no usable quote: against the last different traded price.</summary>
    Tick,

    /// <summary>Traded before the session opened: the pre-open call auction, where nobody crosses a spread.</summary>
    Auction,

    /// <summary>Neither rule could say: no quote, and no earlier different price yet.</summary>
    Undecided,
}

/// <summary>What to build: bars of <see cref="BarMinutes"/> in IST, price rows of <see cref="StepPaise"/>, rows arriving in [<see cref="FromUtc"/>, <see cref="ToUtc"/>).</summary>
/// <param name="OpenUtc">The session's open, when known: a trade before it is the pre-open auction's and has no side.</param>
public sealed record DhanFootprintOptions(int BarMinutes, int StepPaise, DateTime FromUtc, DateTime ToUtc, DateTime? OpenUtc);

/// <summary>One price row of a bar: the volume placed in [<see cref="PricePaise"/>, + step), by side.</summary>
public sealed record DhanFootprintLevel(int PricePaise, long Buy, long Sell, long Unknown)
{
    public long Volume => Buy + Sell + Unknown;
}

/// <summary>
/// One bar: its OHLC from the prices that placed volume, the volume at each
/// price row by side, its point of control and how much of it came merged.
/// </summary>
public sealed record DhanFootprintBar(
    DateTime StartUtc,
    int OpenPaise,
    int HighPaise,
    int LowPaise,
    int ClosePaise,
    long Buy,
    long Sell,
    long Unknown,
    int PocPaise,
    int Packets,
    int MergedPackets,
    long MergedVolume,
    IReadOnlyList<DhanFootprintLevel> Levels)
{
    public long Volume => Buy + Sell + Unknown;

    /// <summary>Buying less selling; volume of unknown side counts in neither.</summary>
    public long Delta => Buy - Sell;
}

/// <summary>
/// The window's figures: what was placed and by which rule its side was
/// decided, what came merged, and what the day's counter shows that no row
/// places at a price.
/// </summary>
/// <param name="ByQuote">Volume whose side the quote rule decided.</param>
/// <param name="ByTick">Volume whose side the tick rule decided.</param>
/// <param name="Auction">Volume traded before the open, left without a side.</param>
/// <param name="Undecided">Volume neither rule could decide.</param>
/// <param name="Unplaced">
/// Volume Dhan's cumulative counter added inside the window that no trade row
/// places: before the session's first packet, across a reconnect, after a
/// restarted count, or in rows that never reached the table.
/// </param>
/// <param name="UnplacedAtStart">The part of <see cref="Unplaced"/> already on the counter at the session's first packet.</param>
/// <param name="DayVolume">Dhan's cumulative volume as of the last row read; a late packet's lower count does not take it back.</param>
/// <param name="TickPaise">The finest step the placed prices move by (their greatest common divisor); null with no prices.</param>
public sealed record DhanFootprintTotals(
    long Buy,
    long Sell,
    long Unknown,
    long ByQuote,
    long ByTick,
    long Auction,
    long Undecided,
    int Packets,
    int MergedPackets,
    long MergedVolume,
    long Unplaced,
    long UnplacedAtStart,
    long? DayVolume,
    int? TickPaise,
    DateTime? FirstUtc,
    DateTime? LastUtc)
{
    public long Placed => Buy + Sell + Unknown;

    public static readonly DhanFootprintTotals Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null);
}

/// <summary>A footprint: its bars, oldest first, and the window's figures.</summary>
public sealed record DhanFootprintResult(IReadOnlyList<DhanFootprintBar> Bars, DhanFootprintTotals Totals);

/// <summary>
/// Builds a footprint chart from the trades recorder's rows: for each bar, the
/// volume traded at each price row, split by the side that started it.
/// </summary>
/// <remarks>
/// <para>
/// The reading is the one docs/modules/dhan_connector.md gives ("How a footprint
/// reads it"). A <c>trade</c> row places its <see cref="DhanFootprintRow.VolumeDelta"/>
/// at its price; a snapshot, a restarted count or an empty delta places nothing.
/// Where a packet carried several trades (the delta more than the last trade's
/// quantity) the whole delta goes to the last trade's price and side: the feed
/// does not say what the others were. Such packets are counted as merged.
/// </para>
/// <para>
/// The side: at or above the ask the packet before showed, a buy; at or below
/// its bid, a sell. Otherwise (inside the spread, a locked or crossed quote, or
/// no quote) the tick rule: above the last different traded price a buy, below
/// it a sell, and unknown before there is one. A trade before the session's open
/// is the pre-open call auction's and has no side.
/// </para>
/// <para>
/// Bars are IST clock buckets (09:15, 09:20 … for five minutes) by
/// <see cref="DhanFootprintRow.ReceivedUtc"/>: Dhan's trade time has whole
/// seconds only. Rows before the window still move the tick rule and the
/// counter, so a window gives each bar exactly what the whole day gives it.
/// </para>
/// </remarks>
public static class DhanFootprint
{
    /// <summary>The bar sizes the chart offers, in minutes.</summary>
    public static readonly IReadOnlyList<int> BarSizes = [1, 3, 5, 15];

    /// <summary>The coarsest price row, in paise (₹100).</summary>
    public const int MaxStepPaise = 10_000;

    /// <summary>The price row a bar size starts with: about twenty rows in a typical NIFTY future bar.</summary>
    public static int DefaultStepPaise(int barMinutes) => barMinutes switch
    {
        <= 1 => 50,
        <= 5 => 100,
        _ => 200,
    };

    /// <summary>The start of the IST bar of <paramref name="barMinutes"/> an instant falls in, as UTC.</summary>
    public static DateTime BarStartUtc(DateTime utc, int barMinutes)
    {
        var size = TimeSpan.FromMinutes(barMinutes).Ticks;
        var ist = utc.Ticks + IstTime.Offset.Ticks;
        return new DateTime(ist - ist % size - IstTime.Offset.Ticks, DateTimeKind.Utc);
    }

    /// <summary>The price row a price falls in: the row's lowest price.</summary>
    public static int LevelOf(int pricePaise, int stepPaise) => pricePaise - pricePaise % stepPaise;

    /// <summary>
    /// The quote rule: a buy at or above the prior ask, a sell at or below the
    /// prior bid, null when the quote cannot say (inside it, a side missing, or
    /// a locked or crossed quote, which no continuous market rests on).
    /// </summary>
    public static DhanAggressor? QuoteSide(int pricePaise, int? priorBidPaise, int? priorAskPaise)
    {
        if (priorBidPaise is { } bid && priorAskPaise is { } ask && bid >= ask) return null;
        if (priorAskPaise is { } a && pricePaise >= a) return DhanAggressor.Buy;
        if (priorBidPaise is { } b && pricePaise <= b) return DhanAggressor.Sell;
        return null;
    }

    /// <summary>
    /// The tick rule's memory: the last traded price and the one before it that
    /// differed. A price equal to the last is compared with the one before (a
    /// zero tick takes the last move's side).
    /// </summary>
    public struct TickRule
    {
        private int? _last;
        private int? _before;

        /// <summary>The side the tick rule gives a trade at <paramref name="pricePaise"/>, before it is seen.</summary>
        public readonly DhanAggressor Side(int pricePaise)
        {
            var reference = _last is { } last && last != pricePaise ? last : _before;
            if (reference is not { } r || r == pricePaise) return DhanAggressor.Unknown;
            return pricePaise > r ? DhanAggressor.Buy : DhanAggressor.Sell;
        }

        /// <summary>Remembers a traded price.</summary>
        public void See(int pricePaise)
        {
            if (_last == pricePaise) return;
            _before = _last;
            _last = pricePaise;
        }
    }

    /// <summary>NSE's pre-open for futures: order entry from 09:00, the auction's trade before the 09:15 open.</summary>
    public static readonly TimeSpan PreOpen = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A packet from before the auction has matched: the feed repeats the day
    /// before's last price, with a count that goes up and down as orders come and
    /// go. That is what would match, not what traded, and it carries no trade time
    /// of the day. Read as trades (until 30 Dec 2026) these set false day highs and
    /// lows at the previous close: 26,016.20 on 16 Dec, 25,802 on 21 Dec.
    /// </summary>
    public static bool Indicative(in DhanFootprintRow row, DateTime? openUtc) =>
        openUtc is { } open && row.ReceivedUtc < open && row.TradeTimeUtc is null;

    /// <summary>
    /// Whether a count below the one before it is Dhan's counter starting again,
    /// not a packet that came late. A late packet is a few lots behind (at most 585
    /// units, under 0.5% of the count, from 7 to 30 Dec 2026) and the next one makes
    /// it up; a restarted counter begins from nothing. Until 31 Dec 2026 every fall
    /// was read as a restart, and each late packet added the whole day's volume to
    /// what has no price: 48 million on 30 Dec, a day of 5 million.
    /// </summary>
    public static bool Restarted(long volume, long before) => volume < before / 2;

    /// <summary>
    /// The side of one trade and the rule that gave it. A trade is the pre-open
    /// auction's when its packet came before the open, or its trade time falls in
    /// the pre-open though the packet came after (a trade time hours away is a
    /// misread stamp, not the auction, and is not taken as one).
    /// </summary>
    public static (DhanAggressor Side, DhanSideRule Rule) Classify(in DhanFootprintRow row, int pricePaise, in TickRule tick, DateTime? openUtc)
    {
        if (openUtc is { } open && (row.ReceivedUtc < open || (row.TradeTimeUtc >= open - PreOpen && row.TradeTimeUtc < open)))
            return (DhanAggressor.Unknown, DhanSideRule.Auction);
        if (QuoteSide(pricePaise, row.PriorBidPaise, row.PriorAskPaise) is { } quoted) return (quoted, DhanSideRule.Quote);
        var side = tick.Side(pricePaise);
        return side == DhanAggressor.Unknown ? (side, DhanSideRule.Undecided) : (side, DhanSideRule.Tick);
    }

    /// <summary>
    /// The footprint of <paramref name="rows"/> (one instrument, in
    /// <c>ReceivedUtc</c>, <c>Seq</c> order, from the session's start so the
    /// rules have what came before the window).
    /// </summary>
    public static DhanFootprintResult Build(IEnumerable<DhanFootprintRow> rows, DhanFootprintOptions options)
    {
        if (!BarSizes.Contains(options.BarMinutes)) throw new ArgumentOutOfRangeException(nameof(options), $"Bars of {options.BarMinutes} minutes are not offered.");
        if (options.StepPaise is < 1 or > MaxStepPaise) throw new ArgumentOutOfRangeException(nameof(options), $"A price row of {options.StepPaise} paise is out of range.");

        var tick = new TickRule();
        long? counter = null;
        var bars = new List<BarBuilder>();
        BarBuilder? bar = null;
        long buy = 0, sell = 0, unknown = 0, byQuote = 0, byTick = 0, auction = 0, undecided = 0, unplaced = 0, unplacedAtStart = 0, mergedVolume = 0;
        int packets = 0, mergedPackets = 0, tickPaise = 0;
        DateTime? first = null, last = null;

        foreach (var row in rows)
        {
            if (row.ReceivedUtc >= options.ToUtc) break;
            bool trade = row.Kind == DhanTradePacketKinds.Trade;
            if (!trade && row.Kind != DhanTradePacketKinds.Snapshot) continue;

            if (Indicative(row, options.OpenUtc))
            {
                if (row.PricePaise is { } previousClose) tick.See(previousClose);
                continue;
            }

            bool inside = row.ReceivedUtc >= options.FromUtc;
            long? delta = trade ? row.VolumeDelta : null;
            // The auction's own trade: its delta was taken from the count of what
            // would match (often zero), and the day's counter is all of it.
            if (trade && counter is null && row.ReceivedUtc < options.OpenUtc) delta = row.Volume;

            if (inside)
            {
                first ??= row.ReceivedUtc;
                last = row.ReceivedUtc;

                // What the counter added that this row does not place: everything
                // before the first packet, a jump across a reconnect (a snapshot),
                // the count since a restart, and rows that never reached the table.
                // A late packet's count is behind the counter and adds nothing.
                if (row.Volume is { } volume)
                {
                    if (counter is not { } before)
                    {
                        var start = volume - (delta ?? 0);
                        unplaced += start;
                        unplacedAtStart += start;
                    }
                    else if (delta is { } d)
                    {
                        unplaced += Math.Max(0, volume - before - d);
                    }
                    else
                    {
                        unplaced += Restarted(volume, before) ? volume : Math.Max(0, volume - before);
                    }
                }

                if (delta is > 0 && row.PricePaise is { } price)
                {
                    var (side, rule) = Classify(row, price, tick, options.OpenUtc);
                    var amount = delta.Value;
                    bool merged = row.LastQuantity is { } quantity && amount > quantity;

                    var start = BarStartUtc(row.ReceivedUtc, options.BarMinutes);
                    if (bar is null || bar.StartUtc != start)
                    {
                        bar = new BarBuilder(start, price);
                        bars.Add(bar);
                    }
                    bar.Add(price, LevelOf(price, options.StepPaise), side, amount, merged);

                    switch (side)
                    {
                        case DhanAggressor.Buy: buy += amount; break;
                        case DhanAggressor.Sell: sell += amount; break;
                        default: unknown += amount; break;
                    }
                    switch (rule)
                    {
                        case DhanSideRule.Quote: byQuote += amount; break;
                        case DhanSideRule.Tick: byTick += amount; break;
                        case DhanSideRule.Auction: auction += amount; break;
                        default: undecided += amount; break;
                    }
                    packets++;
                    if (merged)
                    {
                        mergedPackets++;
                        mergedVolume += amount;
                    }
                    tickPaise = Gcd(tickPaise, price);
                }
            }

            if (row.Volume is { } seen) counter = counter is { } known && !Restarted(seen, known) ? Math.Max(known, seen) : seen;
            if (row.PricePaise is { } traded) tick.See(traded);
        }

        var totals = new DhanFootprintTotals(
            buy, sell, unknown, byQuote, byTick, auction, undecided, packets, mergedPackets, mergedVolume,
            unplaced, unplacedAtStart, counter, tickPaise > 0 ? tickPaise : null, first, last);
        return new DhanFootprintResult(bars.Select(b => b.Build()).ToList(), totals);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    private sealed class BarBuilder(DateTime startUtc, int openPaise)
    {
        private readonly SortedDictionary<int, (long Buy, long Sell, long Unknown)> _levels = new();
        private readonly int _open = openPaise;
        private int _high = openPaise, _low = openPaise, _close = openPaise, _packets, _mergedPackets;
        private long _buy, _sell, _unknown, _mergedVolume;

        public DateTime StartUtc { get; } = startUtc;

        public void Add(int pricePaise, int levelPaise, DhanAggressor side, long amount, bool merged)
        {
            _high = Math.Max(_high, pricePaise);
            _low = Math.Min(_low, pricePaise);
            _close = pricePaise;
            _packets++;
            if (merged)
            {
                _mergedPackets++;
                _mergedVolume += amount;
            }

            var level = _levels.GetValueOrDefault(levelPaise);
            switch (side)
            {
                case DhanAggressor.Buy: level.Buy += amount; _buy += amount; break;
                case DhanAggressor.Sell: level.Sell += amount; _sell += amount; break;
                default: level.Unknown += amount; _unknown += amount; break;
            }
            _levels[levelPaise] = level;
        }

        public DhanFootprintBar Build()
        {
            var levels = _levels.Select(l => new DhanFootprintLevel(l.Key, l.Value.Buy, l.Value.Sell, l.Value.Unknown)).ToList();
            // The point of control: the row with the most volume; the lowest of a tie.
            var poc = levels[0];
            foreach (var level in levels)
                if (level.Volume > poc.Volume) poc = level;
            return new DhanFootprintBar(StartUtc, _open, _high, _low, _close, _buy, _sell, _unknown, poc.PricePaise,
                _packets, _mergedPackets, _mergedVolume, levels);
        }
    }
}
