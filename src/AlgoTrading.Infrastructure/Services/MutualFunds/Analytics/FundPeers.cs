namespace AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;

/// <summary>Who a scheme is ranked against in the nightly ranking.</summary>
/// <param name="Key">Stored as <c>mf_scheme_stats.PeerKey</c>: a fund type's id ("short-duration"); "index-fund:nifty 50"
/// or "etf:nifty 50" for a fund that copies an index; AMFI's category key for a scheme outside the types
/// ("close ended|debt scheme - ...").</param>
/// <param name="Name">The group as the report names it: "Short Duration Fund", "Index funds that track Nifty 50".</param>
/// <param name="Basis">"type", "index" or "category".</param>
public sealed record PeerGroup(string Key, string Name, string Basis);

/// <summary>
/// The nightly ranking's peer groups. A scheme is ranked within its fund type (<see cref="FundTypes"/>), so both of
/// AMFI's names for one SEBI category rank as one group ("Debt Scheme - Short Duration Fund" and "Income/Debt Oriented
/// Schemes - Short Term Fund"). An index fund or an ETF is ranked only against funds of its kind that copy the same
/// index, read from the scheme's name (<see cref="TrackedIndex"/>): ranked among every index fund, a Nifty 50 fund's place
/// described the Nifty 50 against the other indices (UTI Nifty 50 Index Fund was 189th of 245 on 7 Dec 2026), not how
/// closely the fund follows its index. Close-ended, interval and life-cycle schemes keep AMFI's category and scheme type,
/// and the pre-2017 sections ("Income", "Growth") have no group, as before.
/// </summary>
public static class FundPeers
{
    private static readonly HashSet<string> IndexFundTypes = new(StringComparer.Ordinal)
    {
        FundTypes.Nifty50Index, "index-equity", "index-debt", "index-hybrid",
    };

    // Gold and silver ETFs all follow the metal's price, so their type is already the same "index".
    private static readonly HashSet<string> EtfTypes = new(StringComparer.Ordinal) { "etf-equity", "etf-debt", "etf-overseas", "etf-hybrid" };

    public static PeerGroup? Of(string? category, string? schemeName, string? amc = null)
    {
        var parsed = MutualFundCategories.Parse(category);
        if (parsed.PeerKey is null) return null;

        var type = FundTypes.Of(category, schemeName);
        if (type is null || !type.ForBeginners) return new PeerGroup(parsed.PeerKey, parsed.PeerName, "category");

        bool indexFund = IndexFundTypes.Contains(type.Id);
        if (!indexFund && !EtfTypes.Contains(type.Id)) return new PeerGroup(type.Id, type.Name, "type");

        string kind = indexFund ? "index-fund" : "etf";
        string plural = indexFund ? "Index funds" : "ETFs";
        return TrackedIndex(schemeName, amc) is { } index
            ? new PeerGroup($"{kind}:{index}", $"{plural} that track {IndexTitle(index)}", "index")
            : new PeerGroup($"{kind}:name:{MutualFundNames.Key(schemeName)}", "This fund alone: its name does not say which index it copies", "index");
    }

    // The words an index's name starts with: NSE's Nifty, BSE's (and the Sensex), CRISIL's, MSCI's, FTSE's, Nasdaq,
    // NYSE and Hang Seng; S&P is read separately ("s and p" once the mark goes).
    private static readonly HashSet<string> Providers = new(StringComparer.Ordinal)
    {
        "nifty", "bse", "sensex", "crisil", "msci", "ftse", "nasdaq", "nyse", "hang",
    };

    // The wrapper's words, never the index's: "Index Fund", "ETF", "BeES", "Exchange Traded Fund", "Maturity".
    private static readonly HashSet<string> Wrapper = new(StringComparer.Ordinal)
    {
        "index", "etf", "fund", "fof", "bees", "exchange", "traded", "tri", "scheme", "maturity",
    };

    // The plan's and option's words. "Growth" only after the wrapper: "Motilal Oswal Nifty500 Growth 50 ETF" copies an index
    // named Growth.
    private static readonly HashSet<string> PlanWords = new(StringComparer.Ordinal) { "plan", "direct", "regular", "option", "idcw", "cumulative" };

    // What a former name follows: "Sundaram Nifty 100 Equal Weight Fund (Formerly Known as Principal Nifty 100 Equal Weight Fund)".
    private static readonly HashSet<string> Former = new(StringComparer.Ordinal) { "formerly", "erstwhile", "earlier" };

    // One word for one thing, however a fund house spells it: "April 2033" and "Apr 2033", "Capital Markets" and "Capital Market".
    private static readonly Dictionary<string, string> Spelling = new(StringComparer.Ordinal)
    {
        ["january"] = "jan", ["february"] = "feb", ["march"] = "mar", ["april"] = "apr", ["june"] = "jun", ["july"] = "jul",
        ["august"] = "aug", ["september"] = "sep", ["sept"] = "sep", ["october"] = "oct", ["november"] = "nov", ["december"] = "dec",
        ["markets"] = "market",
    };

    /// <summary>
    /// The index a fund's name says it copies, as words: "nifty 50", "nifty midcap 150", "bse sensex", "crisil ibx gilt apr
    /// 2028"; null when nothing of the name is left. The run starts at the index's provider (or, for a name without one,
    /// after the fund house's own words) and drops the wrapper's and the plan's words and any former name. "S&amp;P BSE
    /// Sensex" is the BSE Sensex since BSE dropped S&amp;P in 2023; a plain "Sensex" is the BSE's; "Nifty" alone (SBI Nifty
    /// Index Fund, Nippon India ETF Nifty BeES) is the Nifty 50.
    /// </summary>
    public static string? TrackedIndex(string? schemeName, string? amc = null)
    {
        var words = Normalise(MutualFundNames.Words(schemeName));
        int former = words.FindIndex(Former.Contains);
        if (former >= 0) words = words[..former];

        int start = -1;
        for (int i = 0; i < words.Count && start < 0; i++)
        {
            if (Providers.Contains(words[i]) || SAndP(words, i)) start = i;
        }

        if (start < 0)
        {
            var house = MutualFundNames.Words(amc).Where(w => w is not ("mutual" or "fund")).ToHashSet(StringComparer.Ordinal);
            start = 0;
            while (start < words.Count && house.Contains(words[start])) start++;
        }

        var run = new List<string>();
        bool wrapped = false;
        for (int i = start; i < words.Count; i++)
        {
            string w = words[i];
            if (Wrapper.Contains(w))
            {
                wrapped = true;
                continue;
            }

            if (PlanWords.Contains(w) || (wrapped && w == "growth")) continue;
            // "3 to 6 Months" is "3-6 Months".
            if (w == "to" && i > start && Number(words[i - 1]) && i + 1 < words.Count && Number(words[i + 1])) continue;
            run.Add(w);
        }

        if (run is ["s", "and", "p", "bse", ..]) run.RemoveRange(0, 3);
        if (run is ["sensex", ..]) run.Insert(0, "bse");
        if (run is ["nifty"]) run.Add("50");
        return run.Count == 0 ? null : string.Join(' ', run);
    }

    private static List<string> Normalise(IReadOnlyList<string> words)
    {
        var result = new List<string>(words.Count + 2);
        for (int i = 0; i < words.Count; i++)
        {
            string w = words[i];
            // "Navi NiftyIT Index Fund": the provider run together with the index.
            if (w.Length > 5 && w.StartsWith("nifty", StringComparison.Ordinal) && !char.IsDigit(w[5]))
            {
                result.Add("nifty");
                w = w[5..];
            }

            // "Nifty Large Midcap 250" and "Nifty LargeMidcap 250" are one index.
            if (w == "large" && i + 1 < words.Count && words[i + 1] == "midcap")
            {
                result.Add("largemidcap");
                i++;
                continue;
            }

            result.Add(Spelling.GetValueOrDefault(w, w));
        }

        return result;
    }

    private static bool SAndP(List<string> words, int i) =>
        words[i] == "s" && i + 2 < words.Count && words[i + 1] == "and" && words[i + 2] == "p";

    private static bool Number(string word) => word.Length > 0 && word.All(char.IsAsciiDigit);

    // How the index's words are written in its name.
    private static readonly Dictionary<string, string> Cased = new(StringComparer.Ordinal)
    {
        ["bse"] = "BSE", ["crisil"] = "CRISIL", ["ibx"] = "IBX", ["sdl"] = "SDL", ["aaa"] = "AAA", ["psu"] = "PSU", ["cpse"] = "CPSE",
        ["nbfc"] = "NBFC", ["hfc"] = "HFC", ["msci"] = "MSCI", ["ftse"] = "FTSE", ["nasdaq"] = "NASDAQ", ["nyse"] = "NYSE",
        ["it"] = "IT", ["ev"] = "EV", ["reits"] = "REITs", ["largemidcap"] = "LargeMidcap", ["midsmallcap"] = "MidSmallcap",
        ["midsmall"] = "MidSmall", ["fang"] = "FANG+", ["and"] = "&", ["ex"] = "ex", ["yr"] = "yr", ["us"] = "US",
    };

    /// <summary>
    /// An index's words as its name is written: "nifty 500 multicap 50 25 25" is "Nifty 500 Multicap 50:25:25" (numbers
    /// that add up to 100 are a mix), "crisil ibx financial services 3 6 months debt" is "CRISIL IBX Financial Services 3-6
    /// Months Debt", "s and p 500" is "S&amp;P 500", "nifty 1 d rate liquid" is "Nifty 1D Rate Liquid".
    /// </summary>
    public static string IndexTitle(string index)
    {
        var words = index.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>(words.Length);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (w == "s" && i + 2 < words.Length && words[i + 1] == "and" && words[i + 2] == "p")
            {
                parts.Add("S&P");
                i += 2;
            }
            else if (w == "g" && i + 1 < words.Length && words[i + 1] == "sec")
            {
                parts.Add("G-Sec");
                i++;
            }
            else if (w == "d" && parts.Count > 0 && Number(parts[^1]))
            {
                parts[^1] += "D";
            }
            else if (Number(w))
            {
                int end = i;
                while (end + 1 < words.Length && Number(words[end + 1])) end++;
                parts.AddRange(Numbers(words[i..(end + 1)]));
                i = end;
            }
            else
            {
                parts.Add(Cased.TryGetValue(w, out var cased) ? cased : char.ToUpperInvariant(w[0]) + w[1..]);
            }
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// Numbers in a row: the last two or three that add up to 100 are a mix ("2028 30 70" is "2028 30:70"); two others,
    /// the smaller first, a range ("8 13" is "8-13"); the rest stand alone.
    /// </summary>
    private static IEnumerable<string> Numbers(string[] numbers)
    {
        var values = numbers.Select(n => long.TryParse(n, out long v) ? v : -1).ToArray();
        for (int from = Math.Max(0, numbers.Length - 3); from <= numbers.Length - 2; from++)
        {
            if (values[from..].Sum() != 100) continue;
            return numbers[..from].Append(string.Join(':', numbers[from..]));
        }

        if (numbers.Length == 2 && values[0] >= 0 && values[0] < values[1]) return [$"{numbers[0]}-{numbers[1]}"];
        return numbers;
    }
}
