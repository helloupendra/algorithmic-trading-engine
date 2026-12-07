using AlgoTrading.Contracts.MutualFunds;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Infrastructure.Services.MutualFunds;

/// <summary>
/// The fund types for people new to funds (GET api/MutualFunds/types and types/{id}/funds): each type's past figures
/// from the nightly ranking (<c>mf_type_stats</c>), and a type's funds by one fixed rule, <see cref="Rule"/>.
/// </summary>
/// <remarks>
/// The rule is the same for every type and every reader, and it is written above the list wherever the list is shown:
/// a list of funds that match stated facts, never a choice made for the reader. Nothing is computed per request but a
/// filter and a sort over the active schemes and the ranking's rows.
/// </remarks>
public sealed class MutualFundTypesService
{
    public const string Rule = "Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first";
    public const int MinAgeYears = 5;
    public const int MaxTake = 5;

    private readonly TradingDbContext _db;

    public MutualFundTypesService(TradingDbContext db) => _db = db;

    /// <summary>A fund the rule looks at; <paramref name="LockInYears"/> from <see cref="FundTypes.LockInYears"/>.</summary>
    public sealed record Candidate(int SchemeCode, string SchemeName, string Amc, string Plan, string Option, DateOnly? FirstNavDate,
        double? TerPct, DateOnly? TerDate, double? Return5y, int? LockInYears = null);

    /// <summary>
    /// <see cref="Rule"/>: direct plan, growth option, a first NAV at least <see cref="MinAgeYears"/> years before
    /// <paramref name="asOf"/>, and no lock-in (an ELSS index fund is typed by its index, but its money is held for 3
    /// years, so a list for money that may be needed sooner leaves it out); the lowest TER first (a fund without one after every fund with one), then by name; at most
    /// <paramref name="take"/>, never more than <see cref="MaxTake"/>.
    /// </summary>
    public static List<Candidate> Apply(IEnumerable<Candidate> candidates, DateOnly asOf, int take)
    {
        var oldest = asOf.AddYears(-MinAgeYears);
        return Matching(candidates, oldest).Take(Math.Clamp(take, 1, MaxTake)).ToList();
    }

    private static IOrderedEnumerable<Candidate> Matching(IEnumerable<Candidate> candidates, DateOnly oldest) =>
        candidates
            .Where(c => c.Plan == "direct" && c.Option == "growth" && c.FirstNavDate is { } first && first <= oldest && c.LockInYears is null)
            .OrderBy(c => c.TerPct is null)
            .ThenBy(c => c.TerPct)
            .ThenBy(c => c.SchemeName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.SchemeCode);

    /// <summary>Whole years from <paramref name="first"/> to <paramref name="asOf"/>.</summary>
    public static int AgeYears(DateOnly first, DateOnly asOf)
    {
        int years = asOf.Year - first.Year;
        return first.AddYears(years) > asOf ? years - 1 : years;
    }

    public async Task<MutualFundTypesResponse> TypesAsync(CancellationToken ct)
    {
        var rows = await _db.MutualFundTypeStats.AsNoTracking().ToListAsync(ct);
        var byId = rows.ToDictionary(r => r.TypeId, StringComparer.Ordinal);
        var typicalCodes = rows.Where(r => r.TypicalFallScheme is not null).Select(r => r.TypicalFallScheme!.Value).Distinct().ToList();
        var names = await _db.MutualFundSchemes.AsNoTracking()
            .Where(s => typicalCodes.Contains(s.SchemeCode))
            .ToDictionaryAsync(s => s.SchemeCode, s => s.SchemeName, ct);
        var first = rows.FirstOrDefault();
        return new MutualFundTypesResponse
        {
            AsOf = first?.AsOfDate,
            ComputedUtc = first?.ComputedUtc,
            Types = FundTypes.All.Select(t => new MutualFundTypeDto
            {
                Id = t.Id,
                Name = t.Name,
                Family = t.Family,
                ForBeginners = t.ForBeginners,
                Stats = byId.TryGetValue(t.Id, out var s) ? Stats(s, names) : null,
            }).ToList(),
            Notes =
            [
                "Each figure is the median fund's: the type's direct-plan, growth-option funds with a NAV on the day, half above it and half below.",
                "Average yearly growth is the compound yearly rate (CAGR) over the period, from AMFI's NAVs; costs are already out of the NAV.",
                $"The worst fall is each fund's largest drop from a high since {FundAnalytics.Day(FundTypeFigures.WorstFallFrom)}, the median of the funds that existed before {FundAnalytics.Day(FundTypeFigures.WorstFallAliveBefore)}, so each one went through the crash of March 2020.",
                $"The worst year is each fund's worst 12 months in a row since {FundAnalytics.Day(FundTypeFigures.WorstFallFrom)} (from a day's NAV to the NAV a year later), the median of the same funds.",
                "Past figures say what happened, not what will.",
            ],
        };
    }

    private static double? Pct(double? fraction) => fraction is { } f ? f * 100 : null;

    private static MutualFundTypeStatsDto Stats(MutualFundTypeStats s, IReadOnlyDictionary<int, string> names) => new()
    {
        Quartile1_10yPct = Pct(s.Quartile1_10y),
        Quartile3_10yPct = Pct(s.Quartile3_10y),
        WorstYearPct = Pct(s.WorstYear),
        WorstYearFunds = s.WorstYearFunds,
        WorstYearStart = s.WorstYear is null ? null : s.WorstYearStart,
        WorstYearEnd = s.WorstYear is null ? null : s.WorstYearEnd,
        WorstYearCommonMonth = s.WorstYear is null ? null : s.WorstYearCommonMonth,
        WorstYearCommonFunds = s.WorstYear is null ? 0 : s.WorstYearCommonFunds,
        TypicalFall = s is { TypicalFallScheme: { } code, TypicalFall: { } fall, TypicalFallPeak: { } peak, TypicalFallTrough: { } trough }
            ? new MutualFundTypicalFallDto
            {
                SchemeCode = code,
                SchemeName = names.GetValueOrDefault(code, string.Empty),
                FallPct = fall * 100,
                Peak = peak,
                Trough = trough,
                Recovered = s.TypicalFallRecovered,
            }
            : null,
        Funds = s.Funds,
        Median1yPct = Pct(s.Median1y),
        Funds1y = s.Funds1y,
        Median3yPct = Pct(s.Median3y),
        Funds3y = s.Funds3y,
        Median5yPct = Pct(s.Median5y),
        Funds5y = s.Funds5y,
        Median10yPct = Pct(s.Median10y),
        Funds10y = s.Funds10y,
        Quartile1_5yPct = Pct(s.Quartile1_5y),
        Quartile3_5yPct = Pct(s.Quartile3_5y),
        MedianVolatilityPct = Pct(s.MedianVolatility),
        WorstFallPct = Pct(s.WorstFall),
        WorstFallFunds = s.WorstFallFunds,
        WorstFallFrom = s.WorstFallFrom,
        WorstFallAliveBefore = s.WorstFallAliveBefore,
    };

    /// <summary>The type's funds by <see cref="Rule"/>; null for a type that does not exist.</summary>
    public async Task<MutualFundTypeFundsResponse?> FundsAsync(string typeId, int take, CancellationToken ct)
    {
        if (FundTypes.Find(typeId) is not { } type) return null;
        var response = new MutualFundTypeFundsResponse { TypeId = type.Id, Rule = Rule };

        var stats = await _db.MutualFundSchemeStats.AsNoTracking()
            .Where(s => s.Plan == "direct")
            .Select(s => new { s.SchemeCode, s.AsOfDate, s.TerPct, s.TerDate, s.Return5y })
            .ToListAsync(ct);
        if (stats.Count == 0) return response;
        var asOf = stats.Max(s => s.AsOfDate);
        var byCode = stats.ToDictionary(s => s.SchemeCode);

        // The ranking's direct growth funds (a NAV on its day) whose category and name make them this type.
        var schemes = await _db.MutualFundSchemes.AsNoTracking()
            .Where(s => s.IsActive && s.Plan == "direct" && s.Option == "growth")
            .Select(s => new { s.SchemeCode, s.SchemeName, s.Amc, s.Plan, s.Option, s.Category, s.FirstNavDate })
            .ToListAsync(ct);
        var candidates = schemes
            .Where(s => byCode.ContainsKey(s.SchemeCode) && FundTypes.Of(s.Category, s.SchemeName)?.Id == type.Id)
            .Select(s =>
            {
                var st = byCode[s.SchemeCode];
                return new Candidate(s.SchemeCode, s.SchemeName, s.Amc, s.Plan, s.Option, s.FirstNavDate, st.TerPct, st.TerDate, st.Return5y,
                    FundTypes.LockInYears(s.Category, s.SchemeName));
            })
            .ToList();

        response.AsOf = asOf;
        response.Funds = candidates.Count;
        response.Matching = Matching(candidates, asOf.AddYears(-MinAgeYears)).Count();
        response.Rows = Apply(candidates, asOf, take)
            .Select(c => new MutualFundTypeFundDto
            {
                SchemeCode = c.SchemeCode,
                SchemeName = c.SchemeName,
                Amc = c.Amc,
                TerPct = c.TerPct,
                TerDate = c.TerDate,
                Return5yPct = Pct(c.Return5y),
                FirstNavDate = c.FirstNavDate!.Value,
                AgeYears = AgeYears(c.FirstNavDate!.Value, asOf),
            })
            .ToList();
        return response;
    }
}
