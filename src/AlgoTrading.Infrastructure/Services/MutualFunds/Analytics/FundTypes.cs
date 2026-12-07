namespace AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;

/// <summary>A fund type: one SEBI category however AMFI happens to spell it, or a part of one (the index funds).</summary>
/// <param name="Id">"liquid", "short-duration", "index-nifty-50": the key the API and the console use.</param>
/// <param name="Name">SEBI's name for it, as the console shows it beside the plain one.</param>
/// <param name="Family">"debt", "hybrid", "equity" or "other" (index funds, ETFs, funds of funds, solution-oriented,
/// close-ended).</param>
/// <param name="ForBeginners">False for life-cycle funds and for close-ended and interval schemes, which cannot be
/// bought or sold on any day; Start here and the fund-type figures leave them out.</param>
public sealed record FundType(string Id, string Name, string Family, bool ForBeginners = true);

/// <summary>
/// The one canonical category every beginner-facing figure uses: the "Start here" plan, its fund lists and the fund-type
/// figures of the nightly ranking.
/// </summary>
/// <remarks>
/// <para>
/// AMFI's scheme master carries the same SEBI category under its 2017 name and under the names AMFI's sections took in
/// 2026, often for the same fund house in the same file: "Debt Scheme - Liquid Fund" and "Income/Debt Oriented Schemes -
/// Liquid Fund", "Debt Scheme - Short Duration Fund" and "... - Short Term Fund", "Floater Fund" and "Floating Interest
/// Rates Fund", "Medium Duration" and "Medium Term", "Dynamic Bond" and "Dynamic Term", "Long Duration" and "Long Term",
/// "Low Duration" and "Ultra Short to Short Term". Read apart, a category looks a third of its size (short duration had
/// 3 direct growth funds, 25 together; measured on 7 Dec 2026). Each pair is one type here. The renamed sections
/// replaced the old ones fund by fund: on 7 Dec 2026 no active scheme was left under Low Duration, Floater, Long
/// Duration or Medium to Long Duration, and their renamed sections held 236, 100, 64 and 91.
/// </para>
/// <para>
/// Index funds are split three ways by the scheme's name: the Nifty 50 (<see cref="TracksNifty50"/>), other share
/// indices, and bond indices (<see cref="BondIndexName"/>; AMFI lists target-maturity gilt and SDL index funds under
/// "Other Scheme - Index Funds" with the share-index funds).
/// </para>
/// <para>
/// The nightly ranking's peer groups are these types too (<see cref="FundPeers"/>), with index funds and ETFs narrowed
/// to the index each tracks; <see cref="MutualFundCategories"/> remains AMFI's own reading, for the explorer's old
/// category filter and for the schemes outside the types (close-ended, interval, life cycle).
/// </para>
/// </remarks>
public static class FundTypes
{
    public const string Nifty50Index = "index-nifty-50";

    public static readonly IReadOnlyList<FundType> All =
    [
        // Debt
        new("overnight", "Overnight Fund", "debt"),
        new("liquid", "Liquid Fund", "debt"),
        new("money-market", "Money Market Fund", "debt"),
        new("ultra-short", "Ultra Short Duration Fund", "debt"),
        new("low-duration", "Low Duration Fund", "debt"),
        new("short-duration", "Short Duration Fund", "debt"),
        new("medium-duration", "Medium Duration Fund", "debt"),
        new("medium-long-duration", "Medium to Long Duration Fund", "debt"),
        new("long-duration", "Long Duration Fund", "debt"),
        new("dynamic-bond", "Dynamic Bond Fund", "debt"),
        new("corporate-bond", "Corporate Bond Fund", "debt"),
        new("credit-risk", "Credit Risk Fund", "debt"),
        new("banking-psu", "Banking and PSU Fund", "debt"),
        new("gilt", "Gilt Fund", "debt"),
        new("gilt-10y", "Gilt Fund with 10-year Constant Duration", "debt"),
        new("floater", "Floater Fund", "debt"),
        new("debt-sectoral", "Sectoral Debt Fund", "debt"),
        new("debt-older", "Debt fund under a pre-2017 category", "debt", ForBeginners: false),

        // Hybrid
        new("conservative-hybrid", "Conservative Hybrid Fund", "hybrid"),
        new("balanced-hybrid", "Balanced Hybrid Fund", "hybrid"),
        new("aggressive-hybrid", "Aggressive Hybrid Fund", "hybrid"),
        new("balanced-advantage", "Balanced Advantage / Dynamic Asset Allocation Fund", "hybrid"),
        new("multi-asset", "Multi Asset Allocation Fund", "hybrid"),
        new("equity-savings", "Equity Savings Fund", "hybrid"),
        new("arbitrage", "Arbitrage Fund", "hybrid"),
        new("hybrid-older", "Balanced fund under a pre-2017 category", "hybrid", ForBeginners: false),

        // Equity
        new("large-cap", "Large Cap Fund", "equity"),
        new("large-mid-cap", "Large & Mid Cap Fund", "equity"),
        new("mid-cap", "Mid Cap Fund", "equity"),
        new("small-cap", "Small Cap Fund", "equity"),
        new("multi-cap", "Multi Cap Fund", "equity"),
        new("flexi-cap", "Flexi Cap Fund", "equity"),
        new("focused", "Focused Fund", "equity"),
        new("value", "Value Fund", "equity"),
        new("contra", "Contra Fund", "equity"),
        new("dividend-yield", "Dividend Yield Fund", "equity"),
        new("elss", "ELSS (Tax Saver) Fund", "equity"),
        new("sectoral-thematic", "Sectoral / Thematic Fund", "equity"),
        new("equity-older", "Equity fund under a pre-2017 category", "equity", ForBeginners: false),

        // Index funds, ETFs, funds of funds and the rest
        new(Nifty50Index, "Index Fund: Nifty 50", "other"),
        new("index-equity", "Index Fund: other share indices", "other"),
        new("index-debt", "Index Fund: bond indices", "other"),
        new("index-hybrid", "Index Fund: hybrid indices", "other"),
        new("etf-equity", "ETF: share indices", "other"),
        new("etf-debt", "ETF: bonds", "other"),
        new("etf-gold", "ETF: gold", "other"),
        new("etf-silver", "ETF: silver", "other"),
        new("etf-overseas", "ETF: overseas shares", "other"),
        new("etf-hybrid", "ETF: hybrid", "other"),
        new("fof-domestic", "Fund of Funds (India)", "other"),
        new("fof-overseas", "Fund of Funds (overseas)", "other"),
        new("children", "Children's Fund", "other"),
        new("retirement", "Retirement Fund", "other"),
        new("life-cycle", "Life Cycle Fund", "other", ForBeginners: false),
        new("close-ended", "Close-ended scheme (fixed term)", "other", ForBeginners: false),
        new("interval", "Interval scheme", "other", ForBeginners: false),
    ];

    private static readonly Dictionary<string, FundType> ById = All.ToDictionary(t => t.Id, StringComparer.Ordinal);

    // An open-ended scheme's category as MutualFundCategories.Parse names it (lower case, "Equity Schemes" read as
    // "Equity Scheme", the ELSS, sectoral and balanced-advantage spellings already folded) to its type. "index" and
    // "etf-other" are split by the scheme's name.
    private static readonly Dictionary<string, string> ByCategory = new(StringComparer.Ordinal)
    {
        ["debt scheme - overnight fund"] = "overnight",
        ["income/debt oriented schemes - overnight fund"] = "overnight",
        ["debt scheme - liquid fund"] = "liquid",
        ["income/debt oriented schemes - liquid fund"] = "liquid",
        ["liquid"] = "liquid",
        ["debt scheme - money market fund"] = "money-market",
        ["income/debt oriented schemes - money market fund"] = "money-market",
        ["money market"] = "money-market",
        ["debt scheme - ultra short duration fund"] = "ultra-short",
        ["income/debt oriented schemes - ultra short term fund"] = "ultra-short",
        ["debt scheme - low duration fund"] = "low-duration",
        ["income/debt oriented schemes - ultra short to short term fund"] = "low-duration",
        ["debt scheme - short duration fund"] = "short-duration",
        ["income/debt oriented schemes - short term fund"] = "short-duration",
        ["debt scheme - medium duration fund"] = "medium-duration",
        ["income/debt oriented schemes - medium term fund"] = "medium-duration",
        ["debt scheme - medium to long duration fund"] = "medium-long-duration",
        ["income/debt oriented schemes - medium to long term fund"] = "medium-long-duration",
        ["debt scheme - long duration fund"] = "long-duration",
        ["income/debt oriented schemes - long term fund"] = "long-duration",
        ["debt scheme - dynamic bond"] = "dynamic-bond",
        ["income/debt oriented schemes - dynamic term fund"] = "dynamic-bond",
        ["debt scheme - corporate bond fund"] = "corporate-bond",
        ["income/debt oriented schemes - corporate bond fund"] = "corporate-bond",
        ["debt scheme - credit risk fund"] = "credit-risk",
        ["income/debt oriented schemes - credit risk fund"] = "credit-risk",
        ["debt scheme - banking and psu fund"] = "banking-psu",
        ["income/debt oriented schemes - banking and psu debt fund"] = "banking-psu",
        ["debt scheme - gilt fund"] = "gilt",
        ["income/debt oriented schemes - gilt fund"] = "gilt",
        ["gilt"] = "gilt",
        ["debt scheme - gilt fund with 10 year constant duration"] = "gilt-10y",
        ["income/debt oriented schemes - 10-year constant maturity gilt fund"] = "gilt-10y",
        ["debt scheme - floater fund"] = "floater",
        ["income/debt oriented schemes - floating interest rates fund"] = "floater",
        ["floating rate"] = "floater",
        ["income/debt oriented schemes - sectoral fund"] = "debt-sectoral",
        ["income"] = "debt-older",

        ["hybrid scheme - conservative hybrid fund"] = "conservative-hybrid",
        ["hybrid scheme - balanced hybrid fund"] = "balanced-hybrid",
        ["hybrid scheme - aggressive hybrid fund"] = "aggressive-hybrid",
        ["hybrid scheme - balanced advantage/dynamic asset allocation"] = "balanced-advantage",
        ["hybrid scheme - multi asset allocation"] = "multi-asset",
        ["hybrid scheme - equity savings"] = "equity-savings",
        ["hybrid scheme - arbitrage fund"] = "arbitrage",
        ["balanced"] = "hybrid-older",

        ["equity scheme - large cap fund"] = "large-cap",
        ["equity scheme - large & mid cap fund"] = "large-mid-cap",
        ["equity scheme - mid cap fund"] = "mid-cap",
        ["equity scheme - small cap fund"] = "small-cap",
        ["equity scheme - multi cap fund"] = "multi-cap",
        ["equity scheme - flexi cap fund"] = "flexi-cap",
        ["equity scheme - focused fund"] = "focused",
        ["equity scheme - value fund"] = "value",
        ["equity scheme - contra fund"] = "contra",
        ["equity scheme - dividend yield fund"] = "dividend-yield",
        ["equity scheme - elss"] = "elss",
        ["elss"] = "elss",
        ["equity scheme - sectoral/thematic"] = "sectoral-thematic",
        ["growth"] = "equity-older",

        ["other scheme - index funds"] = "index",
        ["index funds - equity funds"] = "index",
        ["index funds - debt funds"] = "index-debt",
        ["index funds - hybrid fund"] = "index-hybrid",
        ["exchange traded funds (etfs) - equity etf"] = "etf-equity",
        ["exchange traded funds (etfs) - debt etf"] = "etf-debt",
        ["exchange traded funds (etfs) - gold etf"] = "etf-gold",
        ["other scheme - gold etf"] = "etf-gold",
        ["gold etfs"] = "etf-gold",
        ["exchange traded funds (etfs) - silver etf"] = "etf-silver",
        ["exchange traded funds (etfs) - etfs investing overseas"] = "etf-overseas",
        ["exchange traded funds (etfs) - hybrid etf"] = "etf-hybrid",
        ["exchange traded funds (etfs) - other etf"] = "etf-other",
        ["other scheme - other etfs"] = "etf-other",
        ["other etfs"] = "etf-other",
        ["fund of funds scheme (domestic) - fund of funds scheme(domestic)"] = "fof-domestic",
        ["other scheme - fof domestic"] = "fof-domestic",
        ["fund of funds - domestic"] = "fof-domestic",
        ["other scheme - fof overseas"] = "fof-overseas",
        ["overseas fund of funds - fund of funds investing overseas"] = "fof-overseas",
        ["fund of funds - overseas"] = "fof-overseas",
        ["solution oriented scheme - children's fund"] = "children",
        ["children's fund - childrens' fund"] = "children",
        ["solution oriented scheme - retirement fund"] = "retirement",
    };

    public static FundType? Find(string? id) => id is not null && ById.TryGetValue(id, out var type) ? type : null;

    /// <summary>
    /// The scheme's type from AMFI's category line and the scheme's name; null for a category this map does not know
    /// (a new AMFI name: the fund-type tests list every one stored).
    /// </summary>
    public static FundType? Of(string? category, string? schemeName)
    {
        var parsed = MutualFundCategories.Parse(category);
        string type = parsed.Type.ToLowerInvariant();
        if (type.StartsWith("close", StringComparison.Ordinal)) return ById["close-ended"];
        if (type.StartsWith("interval", StringComparison.Ordinal)) return ById["interval"];

        string name = parsed.Name.ToLowerInvariant();
        if (name.StartsWith("life cycle funds", StringComparison.Ordinal)) return ById["life-cycle"];
        if (!ByCategory.TryGetValue(name, out var id)) return null;

        id = id switch
        {
            "index" when BondIndexName(schemeName) => "index-debt",
            "index" when TracksNifty50(schemeName) => Nifty50Index,
            "index" => "index-equity",
            "etf-other" when BondIndexName(schemeName) => "etf-debt",
            // AMFI files some silver and gold ETFs under "Other ETFs" ("Bandhan Silver ETF", "SBI Silver ETF").
            "etf-other" when MutualFundNames.Words(schemeName).Contains("silver") => "etf-silver",
            "etf-other" when MutualFundNames.Words(schemeName).Contains("gold") => "etf-gold",
            "etf-other" => "etf-equity",
            _ => id,
        };
        return ById[id];
    }

    /// <summary>The lock-in of an ELSS (tax saver) scheme, in years: money put in cannot be taken out before it ends.</summary>
    public const int ElssLockInYears = 3;

    /// <summary>
    /// The scheme's lock-in in years: <see cref="ElssLockInYears"/> for an ELSS (tax saver) scheme, null for any other.
    /// AMFI files ELSS index funds under Index Funds ("360 ONE ELSS Tax Saver Nifty 50 Index Fund" is typed a Nifty 50
    /// index fund), so the name counts as well as the category: "ELSS", "Tax Saver" or "Tax Saving".
    /// </summary>
    public static int? LockInYears(string? category, string? schemeName)
    {
        if (Of(category, schemeName)?.Id == "elss") return ElssLockInYears;
        var words = MutualFundNames.Words(schemeName);
        if (words.Contains("elss") || words.Contains("taxsaver")) return ElssLockInYears;
        for (int i = 0; i + 1 < words.Count; i++)
        {
            if (words[i] == "tax" && words[i + 1] is "saver" or "saving" or "savings") return ElssLockInYears;
        }

        return null;
    }

    // What a Nifty 50 fund's name may not carry: each makes it another index or another kind of fund.
    private static readonly HashSet<string> NotPlainNifty50 = new(StringComparer.Ordinal)
    {
        "next", "equal", "value", "quality", "alpha", "low", "momentum", "enhanced", "shariah", "arbitrage",
    };

    /// <summary>
    /// Whether the scheme's name says it tracks the Nifty 50 itself: "nifty 50" (or "Nifty50") in the name, and none of
    /// next, equal (weight), value, quality, alpha, low (volatility), momentum, enhanced, shariah or arbitrage. "Nifty
    /// 500" is another index ("500" is not "50").
    /// </summary>
    public static bool TracksNifty50(string? schemeName)
    {
        var words = MutualFundNames.Words(schemeName);
        if (words.Any(NotPlainNifty50.Contains)) return false;
        for (int i = 0; i + 1 < words.Count; i++)
        {
            if (words[i] == "nifty" && words[i + 1] == "50") return true;
        }

        return false;
    }

    // Words only a bond index's name carries (target-maturity gilt and state-loan index funds, Bharat Bond, liquid ETFs).
    private static readonly HashSet<string> BondWords = new(StringComparer.Ordinal)
    {
        "sdl", "gilt", "gsec", "crisil", "ibx", "bond", "bonds", "aaa", "tbill", "treasury", "debt", "liquid", "overnight", "money",
    };

    /// <summary>Whether an index fund's or ETF's name names a bond index: SDL, G-Sec, gilt, CRISIL IBX, bond, AAA, T-bill, liquid.</summary>
    public static bool BondIndexName(string? schemeName)
    {
        var words = MutualFundNames.Words(schemeName);
        if (words.Any(BondWords.Contains)) return true;
        for (int i = 0; i + 1 < words.Count; i++)
        {
            // "G-Sec" and "T-Bill" are two words once the mark goes.
            if ((words[i] == "g" && words[i + 1] == "sec") || (words[i] == "t" && words[i + 1] == "bill")) return true;
        }

        return false;
    }
}
