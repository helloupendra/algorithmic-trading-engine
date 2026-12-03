using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>What a US listing is to the desk.</summary>
public static class DhanGlobalRoles
{
    /// <summary>An Indian company's American depositary shares, compared with its NSE shares.</summary>
    public const string Adr = "adr";

    /// <summary>A US fund that holds Indian shares, compared with the NSE index it follows.</summary>
    public const string IndiaFund = "india-fund";

    /// <summary>A large US stock or fund, for the night's context.</summary>
    public const string UsContext = "us";
}

/// <summary>
/// One US listing the desk wants recorded, and what it is compared with on NSE.
/// </summary>
/// <param name="Ticker">The US ticker, as Dhan's US instrument list spells it ("INFY", "SPY").</param>
/// <param name="Name">How the briefing names it.</param>
/// <param name="NseSymbol">The NSE share (an ADR) or index (an India fund) it is compared with; null for US context.</param>
/// <param name="NseSharesPerUnit">For an ADR: NSE shares one ADS stands for, to convert its price into rupees a share.</param>
/// <param name="InBriefing">Whether the morning line names it; the rest are recorded for research.</param>
public sealed record DhanGlobalPick(string Ticker, string Role, string Name, string? NseSymbol = null, decimal? NseSharesPerUnit = null, bool InBriefing = false);

/// <summary>A pick with the security id Dhan's US instrument list gives it.</summary>
public sealed record DhanGlobalInstrument(DhanGlobalPick Pick, long SecurityId, string Exchange, string DhanName);

/// <summary>Tonight's instruments, and the picks Dhan does not list (named, never guessed).</summary>
public sealed record DhanGlobalUniverse(IReadOnlyList<DhanGlobalInstrument> Instruments, IReadOnlyList<DhanGlobalPick> NotListed, DateTime? MasterReadUtc, string? Problem);

/// <summary>
/// The US listings the night recorder subscribes, and the NSE instrument each is
/// held against.
/// </summary>
/// <remarks>
/// <para>
/// <b>The ADRs.</b> Infosys (INFY), Wipro (WIT), HDFC Bank (HDB), ICICI Bank (IBN) and
/// Dr Reddy's (RDY). On 4 Dec 2026 Dhan's US instrument list (11,822 rows) carries
/// none of them: Dhan lists what its customers may buy from India, and no Indian
/// company's ADR is among them. They stay in the list so that the night Dhan adds
/// one it is recorded without a code change; until then the status endpoint and
/// the recorder's first line name them as not listed. Shares per ADS, from the
/// companies' SEC filings: Infosys 1, Wipro 1, HDFC Bank 3 (kept at 3 through the
/// 1:1 bonus of Aug 2025, which doubled the ADSs), ICICI Bank 2, Dr Reddy's 1 (kept
/// at 1 through the 5-for-1 split of Oct 2024).
/// </para>
/// <para>
/// <b>India in the US session.</b> What Dhan does list: iShares India 50 (INDY),
/// which holds the NIFTY 50, so its night is set against NIFTY's close; iShares
/// MSCI India (INDA), the largest India fund, recorded for research.
/// </para>
/// <para>
/// <b>US context.</b> SPY and QQQ (in the briefing), DIA and IWM; eight large
/// stocks; and Accenture and Cognizant, the US-listed peers of Indian IT, whose
/// nights the NSE IT names often follow.
/// </para>
/// </remarks>
public static class DhanGlobalCatalogue
{
    public const string Nifty50 = "NSE:NIFTY50-INDEX";

    public static readonly IReadOnlyList<DhanGlobalPick> Picks =
    [
        new("INFY", DhanGlobalRoles.Adr, "Infosys ADR", "NSE:INFY-EQ", 1m, InBriefing: true),
        new("WIT", DhanGlobalRoles.Adr, "Wipro ADR", "NSE:WIPRO-EQ", 1m, InBriefing: true),
        new("HDB", DhanGlobalRoles.Adr, "HDFC Bank ADR", "NSE:HDFCBANK-EQ", 3m, InBriefing: true),
        new("IBN", DhanGlobalRoles.Adr, "ICICI Bank ADR", "NSE:ICICIBANK-EQ", 2m, InBriefing: true),
        new("RDY", DhanGlobalRoles.Adr, "Dr Reddy's ADR", "NSE:DRREDDY-EQ", 1m, InBriefing: true),

        new("INDY", DhanGlobalRoles.IndiaFund, "India 50 ETF (INDY)", Nifty50, InBriefing: true),
        new("INDA", DhanGlobalRoles.IndiaFund, "MSCI India ETF (INDA)", Nifty50),

        new("SPY", DhanGlobalRoles.UsContext, "S&P 500 (SPY)", InBriefing: true),
        new("QQQ", DhanGlobalRoles.UsContext, "Nasdaq 100 (QQQ)", InBriefing: true),
        new("DIA", DhanGlobalRoles.UsContext, "Dow (DIA)"),
        new("IWM", DhanGlobalRoles.UsContext, "Russell 2000 (IWM)"),
        new("AAPL", DhanGlobalRoles.UsContext, "Apple"),
        new("MSFT", DhanGlobalRoles.UsContext, "Microsoft"),
        new("NVDA", DhanGlobalRoles.UsContext, "Nvidia"),
        new("AMZN", DhanGlobalRoles.UsContext, "Amazon"),
        new("GOOGL", DhanGlobalRoles.UsContext, "Alphabet"),
        new("META", DhanGlobalRoles.UsContext, "Meta"),
        new("TSLA", DhanGlobalRoles.UsContext, "Tesla"),
        new("JPM", DhanGlobalRoles.UsContext, "JPMorgan"),
        new("ACN", DhanGlobalRoles.UsContext, "Accenture"),
        new("CTSH", DhanGlobalRoles.UsContext, "Cognizant"),
    ];

    public static DhanGlobalPick? ByTicker(string ticker) =>
        Picks.FirstOrDefault(p => string.Equals(p.Ticker, ticker, StringComparison.OrdinalIgnoreCase));
}

/// <summary>One row of Dhan's US instrument list that matters here.</summary>
public sealed record DhanUsListing(string Ticker, long SecurityId, string Exchange, string Name);

/// <summary>
/// Reads Dhan's US instrument list (<c>us-stock-scrip-master.csv</c>): one row a
/// listing, <c>SCRIP_CODE</c> the security id the feed takes, <c>SYMBOL</c> the
/// ticker. Only equity rows of the <c>INX</c> exchange are kept.
/// </summary>
public static class DhanUsScripMaster
{
    public static IReadOnlyDictionary<string, DhanUsListing> Parse(TextReader csv)
    {
        var byTicker = new Dictionary<string, DhanUsListing>(StringComparer.OrdinalIgnoreCase);
        var header = csv.ReadLine();
        if (header is null) return byTicker;
        var columns = header.Split(',').Select(c => c.Trim()).ToList();
        int exchange = columns.IndexOf("EXCHANGE"), segment = columns.IndexOf("SEGMENT"), code = columns.IndexOf("SCRIP_CODE"),
            symbol = columns.IndexOf("SYMBOL"), name = columns.IndexOf("SYMBOL_NAME"), venue = columns.IndexOf("CUSTOM_EXCH");
        if (code < 0 || symbol < 0) throw new FormatException("Dhan's US instrument list has no SCRIP_CODE or SYMBOL column.");

        for (var line = csv.ReadLine(); line is not null; line = csv.ReadLine())
        {
            // Sixteen names hold a comma inside quotes ("TWEEDY, BROWNE ..."); a row
            // that still splits short is skipped rather than read into the wrong columns.
            var cells = Cells(line);
            if (cells.Count < columns.Count) continue;
            if (exchange >= 0 && !string.Equals(cells[exchange].Trim(), "INX", StringComparison.OrdinalIgnoreCase)) continue;
            if (segment >= 0 && !string.Equals(cells[segment].Trim(), "E", StringComparison.OrdinalIgnoreCase)) continue;
            if (!long.TryParse(cells[code].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0) continue;
            string ticker = cells[symbol].Trim();
            if (ticker.Length == 0) continue;
            byTicker.TryAdd(ticker, new DhanUsListing(ticker, id, venue >= 0 ? cells[venue].Trim() : string.Empty,
                name >= 0 ? cells[name].Trim() : string.Empty));
        }

        return byTicker;
    }

    /// <summary>One CSV line's cells: a quoted cell may hold commas, and "" inside quotes is one quote.</summary>
    public static List<string> Cells(string line)
    {
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(c);
        }

        cells.Add(cell.ToString());
        return cells;
    }

    /// <summary>The picks matched to the list by ticker; those it lacks are named.</summary>
    public static (List<DhanGlobalInstrument> Found, List<DhanGlobalPick> Missing) Match(
        IEnumerable<DhanGlobalPick> picks, IReadOnlyDictionary<string, DhanUsListing> listings)
    {
        var found = new List<DhanGlobalInstrument>();
        var missing = new List<DhanGlobalPick>();
        foreach (var pick in picks)
        {
            if (listings.TryGetValue(pick.Ticker, out var listing))
                found.Add(new DhanGlobalInstrument(pick, listing.SecurityId, listing.Exchange, listing.Name));
            else
                missing.Add(pick);
        }

        return (found, missing);
    }
}

/// <summary>
/// Tonight's universe: <see cref="DhanGlobalCatalogue.Picks"/> matched to Dhan's US
/// instrument list, which is fetched at most once every six hours (it is about 2 MB
/// and Dhan updates it about weekly). A singleton; a failed fetch keeps the last list.
/// </summary>
public sealed class DhanGlobalUniverseSource
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromHours(6);

    private readonly IHttpClientFactory _http;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanGlobalUniverseSource> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, DhanUsListing>? _listings;
    private DateTime? _readUtc;

    public DhanGlobalUniverseSource(IHttpClientFactory http, IOptionsMonitor<DhanSettings> settings, ILogger<DhanGlobalUniverseSource> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    public async Task<DhanGlobalUniverse> BuildAsync(CancellationToken cancellationToken = default)
    {
        string? problem = null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_listings is null || _readUtc is null || DateTime.UtcNow - _readUtc > KeepFor)
            {
                try
                {
                    var client = _http.CreateClient(DhanProvider.Key);
                    using var response = await client.GetAsync(_settings.CurrentValue.Global.ScripMasterUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    using var reader = new StreamReader(stream);
                    var listings = DhanUsScripMaster.Parse(reader);
                    if (listings.Count == 0) throw new FormatException("Dhan's US instrument list has no rows.");
                    _listings = listings;
                    _readUtc = DateTime.UtcNow;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    problem = $"Dhan's US instrument list could not be read ({ex.GetType().Name}: {ex.Message})"
                              + (_listings is null ? "." : $"; the copy read at {_readUtc:yyyy-MM-dd HH:mm} UTC is used.");
                    _logger.LogWarning("{Problem}", problem);
                }
            }

            if (_listings is null) return new DhanGlobalUniverse([], [], null, problem);
            var (found, missing) = DhanUsScripMaster.Match(DhanGlobalCatalogue.Picks, _listings);
            return new DhanGlobalUniverse(found, missing, _readUtc, problem);
        }
        finally
        {
            _gate.Release();
        }
    }
}
