using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/option-chain</c>: an index's or an F&amp;O stock's option chain as recorded at a moment (now, or
/// the last capture at or before <c>at</c>): the strikes around the money with LTP, OI, OI change, IV and delta each
/// side, and the whole chain's PCR, max pain, call and put walls and OI totals.
/// </summary>
/// <remarks>
/// <para>
/// <c>option_chain_snapshots</c> holds some 70 million rows, so every read here is a probe of its (underlying,
/// expiry, time) index and nothing else: the expiry is found a day at a time
/// (<see cref="OptionChainService.NearestRecordedExpiryAsync"/>), the moment by one backward probe bounded to
/// <see cref="LookBackDays"/>, and the chain is that one capture's rows (a few hundred). The integration tests check
/// the plan.
/// </para>
/// <para>
/// The figures are the Option chain page's (<see cref="OptionChainService.GetChainAsync"/>): max pain, the PCR and the
/// walls over every recorded strike, OI change against the previous day's close.
/// </para>
/// </remarks>
public sealed class GatewayOptionChain(TradingDbContext db, OptionChainService chains, DataGatewaySymbols symbols)
{
    public const int DefaultStrikes = 10, MaxStrikes = 25, LookBackDays = 7;

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("underlying", "expiry", "at", "strikes");
        string key = await symbols.UnderlyingAsync(query.Required("underlying", 32, "NIFTY"), "underlying", cancellationToken);
        DateOnly? expiry = query.Date("expiry");
        DateTime at = query.Instant("at") ?? query.NowUtc;
        if (at > query.NowUtc) throw DataGatewayRefusal.BadRequest("at is in the future.");
        int strikes = query.Int("strikes", 1, MaxStrikes) ?? DefaultStrikes;

        var expiryToRead = expiry
            ?? await NearestExpiryAsync(key, at, cancellationToken)
            ?? throw DataGatewayRefusal.NotFound($"No {key} option chain was recorded in the {LookBackDays} days to {Ist(at)} IST.");

        var since = at.AddDays(-LookBackDays);
        var moment = await db.OptionChainSnapshots.AsNoTracking()
            .Where(x => x.Underlying == key && x.ExpiryDate == expiryToRead && x.CapturedUtc <= at && x.CapturedUtc >= since)
            .OrderByDescending(x => x.CapturedUtc)
            .Select(x => new { x.CapturedUtc, x.SourceKey })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw DataGatewayRefusal.NotFound($"No {key} chain for the {Date(expiryToRead)} expiry was recorded in the {LookBackDays} days to {Ist(at)} IST.");

        var chain = await chains.GetChainAsync(key, expiryToRead, moment.CapturedUtc, cancellationToken);
        var ordered = chain.Strikes.OrderBy(s => s.StrikePrice).ToList();
        if (ordered.Count == 0) throw DataGatewayRefusal.NotFound($"The {key} capture at {Ist(moment.CapturedUtc)} IST holds no strikes.");

        decimal atm = chain.AtTheMoneyStrike ?? ordered.MinBy(s => Math.Abs(s.StrikePrice - chain.SpotPrice))!.StrikePrice;
        int centre = ordered.FindIndex(s => s.StrikePrice == atm);
        if (centre < 0) centre = ordered.IndexOf(ordered.MinBy(s => Math.Abs(s.StrikePrice - atm))!);
        int first = Math.Max(0, centre - strikes);
        var window = ordered.Skip(first).Take(Math.Min(ordered.Count - first, centre - first + strikes + 1)).ToList();

        var atmRow = ordered[centre];
        decimal?[] atmIvs = [atmRow.Call?.ImpliedVolatility, atmRow.Put?.ImpliedVolatility];
        var known = atmIvs.Where(v => v is > 0).Select(v => v!.Value).ToList();

        var summary = new
        {
            underlying = key,
            expiry = Date(chain.ExpiryDate),
            daysToExpiry = chain.ExpiryDate.DayNumber - IstTime.DateOf(moment.CapturedUtc).DayNumber,
            spot = Money(chain.SpotPrice),
            atmStrike = Money(atm),
            atmIvPercent = known.Count > 0 ? Iv(known.Average()) : null,
            putCallRatio = Ratio(chain.PutCallRatio),
            putCallRatioOfChange = chain.TotalCallOpenInterestChange > 0
                ? Ratio((decimal)chain.TotalPutOpenInterestChange / chain.TotalCallOpenInterestChange)
                : null,
            maxPain = Money(chain.MaxPainStrike),
            callWall = Money(chain.HeaviestCallStrike),
            putWall = Money(chain.HeaviestPutStrike),
            totalCallOi = chain.TotalCallOpenInterest,
            totalPutOi = chain.TotalPutOpenInterest,
            callOiChange = chain.TotalCallOpenInterestChange,
            putOiChange = chain.TotalPutOpenInterestChange,
            strikesRecorded = ordered.Count,
            openInterestUnavailable = chain.OpenInterestUnavailable ? true : (bool?)null,
        };

        var items = window.Select(s => new
        {
            strike = Money(s.StrikePrice),
            atm = s.StrikePrice == atm ? true : (bool?)null,
            callLtp = Money(s.Call?.LastTradedPrice),
            callOi = s.Call?.OpenInterest,
            callOiChange = s.Call?.OpenInterestChange,
            callIvPercent = Iv(s.Call?.ImpliedVolatility),
            callDelta = Ratio(s.Call?.Delta),
            putLtp = Money(s.Put?.LastTradedPrice),
            putOi = s.Put?.OpenInterest,
            putOiChange = s.Put?.OpenInterestChange,
            putIvPercent = Iv(s.Put?.ImpliedVolatility),
            putDelta = Ratio(s.Put?.Delta),
            pcr = Ratio(s.PutCallRatio),
        }).ToList();

        return new DataGatewayAnswer
        {
            Dataset = "option-chain",
            AsOfIst = Ist(moment.CapturedUtc),
            Source = $"{SourceName(moment.SourceKey)}, recorded by the desk's option-chain recorder (option_chain_snapshots)",
            Query = new { underlying = key, expiry = Date(expiryToRead), at = Ist(at), strikes, strikesAre = "each side of the ATM strike" },
            Rows = items.Count,
            Truncated = items.Count < ordered.Count,
            Note = "OI change is against the previous day's close. putCallRatio, maxPain and the walls are over every recorded strike, not only the rows sent. IV in percent.",
            Summary = summary,
            Items = items,
        };
    }

    /// <summary>
    /// The nearest expiry recorded on the day of <paramref name="at"/> by then, else on each day before it, for
    /// <see cref="LookBackDays"/> days (a weekend, a holiday, the morning before the first capture).
    /// </summary>
    private async Task<DateOnly?> NearestExpiryAsync(string key, DateTime at, CancellationToken cancellationToken)
    {
        var day = IstTime.DateOf(at);
        for (int back = 0; back < LookBackDays; back++)
        {
            var d = day.AddDays(-back);
            var until = back == 0 ? at : IstTime.StartOfDayUtc(d.AddDays(1)).AddTicks(-1);
            if (await chains.NearestRecordedExpiryAsync(key, d, until, cancellationToken) is DateOnly expiry) return expiry;
        }

        return null;
    }

    private static decimal? Iv(decimal? percent) => percent is decimal v ? Math.Round(v, 1, MidpointRounding.AwayFromZero) : null;

    private static string SourceName(string? key) => key switch
    {
        "dhan" => "Dhan's option chain API",
        "fyers" => "FYERS's option chain",
        OptionChainService.HistorySourceKey => "the stored option history",
        null or "" => "the option-chain recorder",
        _ => key,
    };
}
