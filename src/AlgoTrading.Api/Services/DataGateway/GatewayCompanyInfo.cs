using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/company-info</c>: an F&amp;O stock's latest weekly fundamentals from Dhan's Company Info, and what
/// changed against the snapshot <c>weeks</c> earlier: the promoter, FII, DII and public holding in percentage points,
/// the PE, and the market cap in percent.
/// </summary>
/// <remarks>
/// Two reads of the (Symbol, WeekOf) index. Dhan's whole answer (the jsonb with the industry averages) stays out: it
/// is long and the key figures are columns.
/// </remarks>
public sealed class GatewayCompanyInfo(TradingDbContext db, DataGatewaySymbols symbols)
{
    public const int DefaultWeeks = 13, MaxWeeks = 260;

    public const string Source = "Dhan Company Info (POST /v2/data/companyinfo), a snapshot of every F&O stock each Saturday";

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("symbol", "weeks");
        var symbol = await symbols.ResolveAsync(query.Required("symbol", 40, "RELIANCE"), "symbol", cancellationToken);
        if (!symbol.IsStock) throw DataGatewayRefusal.BadRequest($"Company Info is for NSE shares; {symbol.Name} is not one. Use symbol=RELIANCE.");
        int weeks = query.Int("weeks", 1, MaxWeeks) ?? DefaultWeeks;

        var history = db.DhanCompanyInfo.AsNoTracking().Where(c => c.Symbol == symbol.Name);
        var latest = await history.OrderByDescending(c => c.WeekOf).FirstOrDefaultAsync(cancellationToken)
            ?? throw DataGatewayRefusal.NotFound($"No Company Info is stored for {symbol.Name}. It is recorded each Saturday, for the F&O stocks only.");

        var compareTo = latest.WeekOf.AddDays(-7 * weeks);
        var then = await history.Where(c => c.WeekOf <= compareTo).OrderByDescending(c => c.WeekOf).FirstOrDefaultAsync(cancellationToken);
        string? note = null;
        if (then is null)
        {
            then = await history.Where(c => c.WeekOf < latest.WeekOf).OrderBy(c => c.WeekOf).FirstOrDefaultAsync(cancellationToken);
            note = then is null
                ? $"Only one snapshot is stored for {symbol.Name} (week of {Date(latest.WeekOf)}): there is nothing to compare it with yet."
                : $"The oldest snapshot is from the week of {Date(then.WeekOf)}, less than {weeks} weeks back: the change is against it.";
        }

        var data = new
        {
            symbol = symbol.Name,
            weekOf = Date(latest.WeekOf),
            sector = Blank(latest.Sector),
            industry = Blank(latest.Industry),
            marketCapCr = Money(latest.MarketCapCr),
            pe = Ratio(latest.PeRatio),
            peToSectorPe = Ratio(latest.PeToSectorPe),
            pb = Ratio(latest.PbRatio),
            roePercent = Percent(latest.Roe),
            rocePercent = Percent(latest.Roce),
            debtToEquity = Ratio(latest.DebtToEquity),
            dividendYieldPercent = Percent(latest.DividendYield),
            eps = Money(latest.Eps),
            bookValue = Money(latest.BookValue),
            high52Week = Money(latest.High52Week),
            low52Week = Money(latest.Low52Week),
            holding = Holding(latest),
            holdingChangeLastQuarter = new
            {
                fiiPoints = Percent(latest.FiiHoldingChange),
                diiPoints = Percent(latest.DiiHoldingChange),
            },
            comparedWith = then is null ? null : new
            {
                weekOf = Date(then.WeekOf),
                weeksBefore = (latest.WeekOf.DayNumber - then.WeekOf.DayNumber) / 7,
                holding = Holding(then),
                pe = Ratio(then.PeRatio),
                marketCapCr = Money(then.MarketCapCr),
            },
            change = then is null ? null : new
            {
                promoterPoints = Points(then.PromoterHolding, latest.PromoterHolding),
                fiiPoints = Points(then.FiiHolding, latest.FiiHolding),
                diiPoints = Points(then.DiiHolding, latest.DiiHolding),
                publicPoints = Points(then.PublicHolding, latest.PublicHolding),
                pe = Ratio(latest.PeRatio - then.PeRatio),
                marketCapPercent = Change(then.MarketCapCr, latest.MarketCapCr),
            },
        };

        return new DataGatewayAnswer
        {
            Dataset = "company-info",
            AsOfIst = Ist(latest.TakenUtc),
            Source = Source,
            Query = new { symbol = symbol.Name, weeks },
            Rows = then is null ? 1 : 2,
            Note = note ?? "Units: marketCapCr in ₹ crore; eps, bookValue and the 52-week range in ₹; *Percent in percent; *Points in percentage points.",
            Data = data,
        };
    }

    private static object Holding(DhanCompanyInfoSnapshot s) => new
    {
        quarter = Blank(s.ReportingPeriod),
        promoterPercent = Percent(s.PromoterHolding),
        fiiPercent = Percent(s.FiiHolding),
        diiPercent = Percent(s.DiiHolding),
        publicPercent = Percent(s.PublicHolding),
    };

    private static decimal? Points(decimal? then, decimal? now) => then is decimal a && now is decimal b ? Percent(b - a) : null;

    private static string? Blank(string value) => value.Length > 0 ? value : null;
}
