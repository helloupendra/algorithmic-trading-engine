using System.Globalization;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>
/// Where the Dhan services live. Bound from the "Dhan" configuration section;
/// the client id and access token are read through the credentials provider,
/// not from here.
/// </summary>
public class DhanSettings
{
    /// <summary>Data and trading REST APIs (v2).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.dhan.co/v2";

    /// <summary>Token generation (PIN + TOTP, API key consent).</summary>
    public string AuthBaseUrl { get; set; } = "https://auth.dhan.co";

    /// <summary>
    /// The detailed instrument master: one row per tradable instrument with its
    /// security id, lot size, expiry, strike and freeze quantity. About 35 MB.
    /// </summary>
    public string InstrumentMasterUrl { get; set; } = "https://images.dhan.co/api-data/api-scrip-master-detailed.csv";

    /// <summary>Live market feed (binary websocket), used by the Python engine.</summary>
    public string FeedUrl { get; set; } = "wss://api-feed.dhan.co";

    /// <summary>
    /// Registered with the Dhan API key. It must match what was entered in Dhan's
    /// console character for character.
    /// </summary>
    public string RedirectUri { get; set; } = "https://openfno.com/api/dhan/callback";

    /// <summary>
    /// The API key ("app id") generated in Dhan's console, valid 12 months. Sent
    /// as the app_id header on the consent calls. Its secret is the connector's
    /// secret credential.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// A token pasted from Dhan's console, used only while no signed-in session
    /// exists. Lasts 24 hours.
    /// </summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// The account's Dhan PIN. With <see cref="TotpSecret"/> it lets the platform
    /// take the day's token itself (<see cref="DhanLoginFlow.SignInWithTotpAsync"/>)
    /// instead of waiting for someone to press Connect.
    /// </summary>
    /// <remarks>
    /// Set on the server only. Two hosts holding it would each sign the same
    /// account in on their own schedule, and whichever came second would hand
    /// the other a token it had not asked for.
    /// </remarks>
    public string Pin { get; set; } = string.Empty;

    /// <summary>
    /// The base32 secret Dhan shows once when TOTP is set up for the account
    /// (web.dhan.co → DhanHQ Trading APIs → Setup TOTP).
    /// </summary>
    public string TotpSecret { get; set; } = string.Empty;

    /// <summary>When the automatic sign-in may run.</summary>
    public DhanAutoSignInSettings AutoSignIn { get; set; } = new();

    /// <summary>Everything the automatic sign-in needs besides the client id.</summary>
    public bool HasAutoSignInSecrets => !string.IsNullOrWhiteSpace(Pin) && !string.IsNullOrWhiteSpace(TotpSecret);

    /// <summary>Recording Dhan's option chain into the platform's chain history.</summary>
    public DhanChainPollerSettings ChainPoller { get; set; } = new();

    /// <summary>What the live feed streams beyond the watchlist.</summary>
    public DhanUniverseSettings Universe { get; set; } = new();

    /// <summary>Recording NSE's closing auction from Dhan's CAS feed (₹999 plan).</summary>
    public DhanCasSettings Cas { get; set; } = new();

    /// <summary>Recording one instrument's 200-level market depth all session (₹999 plan).</summary>
    public DhanDepth200Settings Depth200 { get; set; } = new();

    /// <summary>Recording every trade-bearing packet of the same contract all session, for the footprint (₹999 plan).</summary>
    public DhanTradesSettings Trades { get; set; } = new();

    /// <summary>The US stocks (Global Stocks Live Feed) recorder, at night; off unless switched on.</summary>
    public DhanGlobalSettings Global { get; set; } = new();

    /// <summary>Recording Dhan's news headlines (₹999 plan).</summary>
    public DhanNewsSettings News { get; set; } = new();

    /// <summary>Recording Dhan's market movers (₹999 plan).</summary>
    public DhanMoversSettings Movers { get; set; } = new();

    /// <summary>Recording the F&amp;O stocks' option chains, and their contracts' minute bars after the close.</summary>
    public DhanStockChainSettings StockChains { get; set; } = new();

    /// <summary>Dhan's Technical Data (₹999 plan): the read endpoint's budget and the daily cross-check.</summary>
    public DhanTechnicalSettings Technical { get; set; } = new();

    /// <summary>The weekly snapshot of Dhan's Company Info for the F&amp;O stocks.</summary>
    public DhanCompanyInfoSettings CompanyInfo { get; set; } = new();

    /// <summary>The evening's import of the day's index option minutes into option_history_bars.</summary>
    public DhanOptionHistoryDailySettings OptionHistoryDaily { get; set; } = new();

    /// <summary>The five-year backfill of F&amp;O stock minutes and their expired options.</summary>
    public DhanStockBackfillSettings StockBackfill { get; set; } = new();

    /// <summary>
    /// Dhan's data-API quota per account per day (requests). Work that can wait,
    /// the evening's bar pull, stops at 90% of it as this process counts it.
    /// </summary>
    public int DataRequestsPerDay { get; set; } = 100_000;
}

/// <summary>"Dhan:StockChains" in configuration.</summary>
public class DhanStockChainSettings
{
    /// <summary>
    /// Off unless configured (DHAN_STOCK_CHAINS_ENABLED=true in .env on the
    /// server). It takes the chain calls the index chains leave in each round,
    /// and the evening's bar pull is about ten thousand data calls: only the one
    /// host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Strikes kept on each side of the at-the-money one: ATM±10 is 21 strikes, 42 rows a stock.</summary>
    public int StrikesEachSide { get; set; } = 10;

    /// <summary>After the close, pull the day's 1-minute bars with OI for every stock-option contract recorded that day.</summary>
    public bool PullBars { get; set; } = true;

    /// <summary>Minutes after the derivatives close before the bar pull starts, so Dhan's last minutes are in.</summary>
    public int BarsAfterCloseMinutes { get; set; } = 20;

    /// <summary>
    /// Trading days the bar pull looks back over, newest first: a day the API was
    /// down for in the evening is pulled on a later one while its contracts are
    /// still listed.
    /// </summary>
    public int BarsCatchUpDays { get; set; } = 5;
}

/// <summary>"Dhan:Technical" in configuration.</summary>
public class DhanTechnicalSettings
{
    /// <summary>
    /// The daily cross-check of the desk's indicators against Dhan's, off unless configured
    /// (DHAN_TECHNICAL_ENABLED=true in .env on the server), on the one host that records.
    /// The read endpoint (<c>GET /api/Dhan/technical</c>) does not need it: it works
    /// whenever Dhan is signed in.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// When the cross-check runs on an NSE trading day, IST: after the 15:45 derivatives
    /// close, so neither side's last candle is still forming and the live desk's own Dhan
    /// calls have stopped, and before the owner's day ends, so an alert is read that day.
    /// </summary>
    public TimeSpan CrossCheckAtIst { get; set; } = new(16, 30, 0);

    /// <summary>
    /// The symbols checked, comma-separated platform symbols: NIFTY 50, NIFTY BANK and five
    /// of the most traded F&amp;O stocks. Each costs two Technical Data calls a day (daily
    /// and 5-minute candles).
    /// </summary>
    public string CrossCheckSymbols { get; set; } =
        "NSE:NIFTY50-INDEX,NSE:NIFTYBANK-INDEX,NSE:RELIANCE-EQ,NSE:HDFCBANK-EQ,NSE:ICICIBANK-EQ,NSE:INFY-EQ,NSE:SBIN-EQ";

    public IReadOnlyList<string> CrossCheckSymbolList => DhanSettingsLists.Split(CrossCheckSymbols);

    /// <summary>Send the one alert when a day's check finds a value outside its tolerance (Telegram's system channel and Ira's System section).</summary>
    public bool Alert { get; set; } = true;

    /// <summary>
    /// The most Technical Data calls this process makes in an IST day, the read endpoint's
    /// and the cross-check's together; past it the endpoint answers 429 until midnight.
    /// The data-API quota (100,000 a day) is shared with the live desk's history and chain
    /// calls, and a caller in a loop must not spend it: 2,000 is 2% of it.
    /// </summary>
    public int MaxCallsPerDay { get; set; } = 2000;
}

/// <summary>"Dhan:CompanyInfo" in configuration.</summary>
public class DhanCompanyInfoSettings
{
    /// <summary>Off unless configured (DHAN_COMPANY_INFO_ENABLED=true in .env on the server), on the one host that records.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// When the weekly snapshot starts on its day (Saturday, or Sunday when Saturday
    /// trades), IST. After the overnight jobs and the 06:00 backup.
    /// </summary>
    public TimeSpan RunAtIst { get; set; } = new(8, 0, 0);
}

/// <summary>"Dhan:OptionHistoryDaily" in configuration.</summary>
public class DhanOptionHistoryDailySettings
{
    /// <summary>
    /// Off unless configured (DHAN_OPTION_HISTORY_DAILY_ENABLED=true in .env on the
    /// server). Its calls count against the account's data-API budget, which every
    /// host signed in to it shares: only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Comma-separated index underlyings, as the Strategy Lab and the backfill of 6 Dec 2026 hold them.</summary>
    public string Underlyings { get; set; } = "NIFTY,BANKNIFTY,SENSEX";

    /// <summary>Strikes on each side of the money: 10, Dhan's most, is ATM−10 to ATM+10, 42 series an underlying.</summary>
    public int StrikesEachSide { get; set; } = 10;

    /// <summary>Minutes after the derivatives close before the import starts, so Dhan's last minutes are in.</summary>
    public int AfterCloseMinutes { get; set; } = 30;

    /// <summary>
    /// Trading days each evening's import covers, newest first. Days already
    /// stored cost no request, so a day missed (the API down, Dhan signed out)
    /// is filled on a later evening.
    /// </summary>
    public int CatchUpDays { get; set; } = 10;

    public IReadOnlyList<string> UnderlyingList => DhanSettingsLists.Split(Underlyings);
}

/// <summary>"Dhan:StockBackfill" in configuration.</summary>
public class DhanStockBackfillSettings
{
    /// <summary>
    /// Off unless configured (DHAN_STOCK_BACKFILL_ENABLED=true in .env on the
    /// server). Read on every check, and paused or resumed from the console
    /// without a restart (POST /api/Dhan/stock-backfill/pause and /resume).
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// How far back: Dhan keeps five years of minute history, counted back from
    /// today, so the oldest day it serves moves forward a day every day.
    /// </summary>
    public int Years { get; set; } = 5;

    /// <summary>Comma-separated expiry codes: 1 is the nearest monthly expiry, 2 the next.</summary>
    public string ExpiryCodes { get; set; } = "1,2";

    /// <summary>Strikes each side of the money; Dhan serves ATM-3 to ATM+3 for stock options.</summary>
    public int StrikesEachSide { get; set; } = DhanStockOptionHistory.MaxStrikeOffset;

    /// <summary>Also the stocks' own 1-minute candles into <c>candles</c>, before the options.</summary>
    public bool Candles { get; set; } = true;

    /// <summary>
    /// The backfill's own Dhan data requests per IST day, at most. The account's
    /// quota is 100,000 a day and the desk needs the rest: the morning warm-ups,
    /// the session's history calls, the evening bar pull (about 10,000) and the
    /// index option import.
    /// </summary>
    public int RequestsPerDay { get; set; } = 60_000;

    /// <summary>
    /// On a trading day no request from this time (IST) until <see cref="QuietUntilIst"/>,
    /// nor from 45 minutes before a session opens until 15 minutes after it closes.
    /// </summary>
    public TimeSpan QuietFromIst { get; set; } = new(8, 30, 0);

    public TimeSpan QuietUntilIst { get; set; } = new(16, 0, 0);

    /// <summary>
    /// Every day, no request from this time (IST) until <see cref="ArchiveQuietUntilIst"/>:
    /// the Drive archive (06:00) and the database backup after it read the days
    /// as they stay.
    /// </summary>
    public TimeSpan ArchiveQuietFromIst { get; set; } = new(5, 45, 0);

    public TimeSpan ArchiveQuietUntilIst { get; set; } = new(7, 30, 0);

    /// <summary>Units fetched side by side. Every request still waits its turn at the rate gate, behind the desk's own.</summary>
    public int Lanes { get; set; } = 2;

    public IReadOnlyList<int> ExpiryCodeList =>
        DhanSettingsLists.Split(ExpiryCodes)
            .Select(c => int.TryParse(c, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0)
            .Where(n => n is >= 1 and <= 3)
            .Distinct()
            .Order()
            .ToList();
}

/// <summary>"Dhan:News" in configuration.</summary>
public class DhanNewsSettings
{
    /// <summary>
    /// Off unless configured (DHAN_NEWS_ENABLED=true in .env on the server). The
    /// calls count against the account's data-API budget, which every host
    /// signed in to it shares: only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Minutes between polls from 08:00 to 16:00 IST on an NSE trading day.</summary>
    public int SessionEveryMinutes { get; set; } = 5;

    /// <summary>
    /// Minutes between polls at every other time: evenings, nights, weekends and
    /// holidays, so the morning's overnight block has the night's news. Each poll
    /// asks for the latest 50, Dhan's most.
    /// </summary>
    public int OffHoursEveryMinutes { get; set; } = 30;

    /// <summary>Post the news about indices, F&amp;O stocks and the watchlist to Ira's "News" section, 08:00–16:00 IST on trading days.</summary>
    public bool ToIra { get; set; } = true;
}

/// <summary>"Dhan:Movers" in configuration.</summary>
public class DhanMoversSettings
{
    /// <summary>Off unless configured (DHAN_MOVERS_ENABLED=true in .env on the server), for the reason given for news.</summary>
    public bool Enabled { get; set; }

    /// <summary>Rows asked for per query; Dhan's most is 100.</summary>
    public int Limit { get; set; } = 50;

    /// <summary>One summary to Ira's "Movers" section on the hour (10:00–15:00 IST) and one at the close.</summary>
    public bool ToIra { get; set; } = true;
}

/// <summary>"Dhan:Cas" in configuration.</summary>
public class DhanCasSettings
{
    /// <summary>
    /// Off unless configured (DHAN_CAS_ENABLED=true in .env on the server). The
    /// recorder opens a socket of its own on the account's client id, and Dhan
    /// allows five: only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Subscribe the NSE indices in CAS mode as well as the F&amp;O stocks. Dhan's
    /// page shows a stock being subscribed, and says the indicative index close
    /// comes "along with" the instrument packets, so whether an index may be
    /// named is not settled. The indices go last, in their own message; a socket
    /// dropped right after it is reconnected without them. False leaves them out.
    /// </summary>
    public bool SubscribeIndices { get; set; } = true;
}

/// <summary>"Dhan:Global" in configuration: the US stocks feed, recorded at night.</summary>
public class DhanGlobalSettings
{
    /// <summary>
    /// Off unless configured (DHAN_GLOBAL_ENABLED=true in .env on the server). The
    /// recorder holds one of the client id's five Dhan sockets through the US
    /// session, which is the Indian night: only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Dhan's US instrument list, read for the security ids (no sign-in needed).</summary>
    public string ScripMasterUrl { get; set; } = "https://api-global-stocks.dhan.co/api-data/us-stock-scrip-master.csv";
}

/// <summary>"Dhan:Depth200" in configuration.</summary>
public class DhanDepth200Settings
{
    /// <summary>
    /// Off unless configured (DHAN_DEPTH200_ENABLED=true in .env on the server).
    /// The recorder holds one of the client id's five Dhan sockets all session:
    /// only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The index whose near-month NSE future is recorded. One instrument: Dhan
    /// streams 200-level depth for one instrument per socket, and the recorder
    /// holds one socket.
    /// </summary>
    public string Underlying { get; set; } = "NIFTY";

    /// <summary>Seconds between two snapshots of a side; the changes in between are rebuilt from the last one.</summary>
    public int SnapshotEverySeconds { get; set; } = 60;

    /// <summary>
    /// At most one stored row a side per this many milliseconds; 0 stores every
    /// packet that changed the book. A row is the net change since the last
    /// stored one, so the book at every stored moment stays exact; only the
    /// states in between are skipped. The knob for a feed busier than the disk
    /// should take (docs/modules/dhan_connector.md, "200-level depth").
    /// </summary>
    public int MinIntervalMs { get; set; }
}

/// <summary>"Dhan:Trades" in configuration.</summary>
public class DhanTradesSettings
{
    /// <summary>
    /// Off unless configured (DHAN_TRADES_ENABLED=true in .env on the server).
    /// The recorder holds one of the client id's five Dhan sockets all session:
    /// only the one host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The index whose near-month NSE future is recorded: the same contract as the
    /// depth recorder's by default, so a footprint has the trades and the book of
    /// one instrument. One instrument on one socket.
    /// </summary>
    public string Underlying { get; set; } = "NIFTY";
}

/// <summary>"Dhan:ChainPoller" in configuration.</summary>
public class DhanChainPollerSettings
{
    /// <summary>
    /// Off unless configured. Dhan's one-chain-every-three-seconds limit is per
    /// account, so a developer's API and the server polling at once would starve
    /// each other; only the host that records turns it on.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds between the starts of two rounds.</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Comma-separated index names ("NIFTY", "SENSEX") or MCX commodities
    /// ("CRUDEOIL"). Each is polled only while its own exchange is open.
    /// </summary>
    /// <remarks>
    /// A string, not a list: the configuration binder appends to a list that
    /// already holds defaults, so "Underlyings": ["NIFTY"] would have meant all
    /// eight plus NIFTY again.
    /// </remarks>
    public string Underlyings { get; set; } = "NIFTY,BANKNIFTY,FINNIFTY,MIDCPNIFTY,SENSEX,BANKEX,CRUDEOIL,NATURALGAS";

    public IReadOnlyList<string> UnderlyingList => DhanSettingsLists.Split(Underlyings);

    /// <summary>
    /// Underlyings whose later expiries are recorded too: the expiry after the
    /// nearest, and the nearest monthly when it is neither of those. Empty
    /// records the nearest expiry only, as before 30 Oct 2026.
    /// </summary>
    /// <remarks>
    /// Each one is only ever asked for after its nearest expiry was recorded in
    /// the same round, in the time left before the next round, so it can never
    /// delay or crowd out the minute capture the strategies read.
    /// </remarks>
    public string LaterExpiryUnderlyings { get; set; } = "NIFTY,BANKNIFTY,SENSEX";

    public IReadOnlyList<string> LaterExpiryUnderlyingList => DhanSettingsLists.Split(LaterExpiryUnderlyings);

    /// <summary>
    /// Seconds between two captures of the same later expiry. Never more often
    /// than <see cref="IntervalSeconds"/>: a later expiry is a reference for
    /// the page, not something a strategy trades on, and every extra chain is a
    /// three-second slot of Dhan's budget and a few hundred rows.
    /// </summary>
    public int LaterExpiryIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// The most option-chain calls one round may make, the nearest expiries'
    /// included; later expiries get only what the nearest ones leave.
    /// </summary>
    /// <remarks>
    /// Dhan counts more than the three-second spacing the rate gate keeps. On
    /// 30 Oct 2026 every round that asked for an eleventh chain had it refused
    /// (805, "Too many requests. Further requests may result in the user being
    /// blocked"), 75 rounds out of 75, while every round of ten was answered.
    /// A later expiry that does not fit stays due and goes first next round.
    /// F&amp;O stock chains (<see cref="DhanSettings.StockChains"/>) take only what
    /// both leave, last.
    /// </remarks>
    public int ChainCallsPerRound { get; set; } = 10;

    /// <summary>
    /// The span in which Dhan answers at most <see cref="ChainCallsPerRound"/>
    /// chain calls. A stock chain is asked for only while the calls of the last
    /// this many seconds leave room for it.
    /// </summary>
    /// <remarks>
    /// Dhan's page says ten unique scrips in any 8 seconds. What it enforces is
    /// stricter. On 30 Oct 2026 the eleventh call of every round was refused
    /// with 805, 31 s after the first. On 3 Dec 2026 ten stock chains in 8.1 s
    /// were answered and the eleventh, at 9.0 s, was refused (HTTP 429, 805).
    /// Rounds of ten a minute have been answered every day since 31 Oct, so the
    /// span is longer than 31 s and no longer than a minute. A minute is what
    /// is known to be safe.
    /// </remarks>
    public int ChainWindowSeconds { get; set; } = 60;
}

/// <summary>"Dhan:AutoSignIn" in configuration.</summary>
public class DhanAutoSignInSettings
{
    /// <summary>On whenever the PIN and TOTP secret are set; this turns it off without removing them.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The morning window, IST: the day's token is taken inside it, before the
    /// 08:45 job starts the feeds.
    /// </summary>
    /// <remarks>
    /// The earliest the worker signs in on any day, even with no token at all;
    /// later when the last token ends after it (see <see cref="DhanAutoSignInPolicy"/>).
    /// </remarks>
    public TimeSpan MorningFromIst { get; set; } = new(8, 0, 0);

    /// <summary>
    /// The latest the no-token alert waits for a sign-in that could only start
    /// late: five minutes for a person to press Connect before the 08:45 job.
    /// </summary>
    public TimeSpan MorningUntilIst { get; set; } = new(8, 40, 0);

    /// <summary>
    /// With no valid token at this time on a trading day, one alert says the
    /// automatic sign-in failed and to press Connect (see <see cref="DhanAutoSignInPolicy.NoTokenAlertUtc"/>).
    /// </summary>
    public TimeSpan NoTokenAlertIst { get; set; } = new(8, 10, 0);
}

/// <summary>"Dhan:Universe" in configuration.</summary>
public class DhanUniverseSettings
{
    /// <summary>Strikes streamed on each side of the at-the-money strike.</summary>
    public int StrikesEachSide { get; set; } = 5;

    /// <summary>Futures streamed per underlying, nearest expiry first.</summary>
    public int FuturesPerUnderlying { get; set; } = 2;

    /// <summary>Comma-separated, like every list here (see <see cref="DhanChainPollerSettings.Underlyings"/>).</summary>
    public string IndexUnderlyings { get; set; } = "NIFTY,BANKNIFTY,FINNIFTY,MIDCPNIFTY,SENSEX,BANKEX";

    public string McxFutureUnderlyings { get; set; } = "CRUDEOIL,CRUDEOILM,NATURALGAS,GOLD,GOLDM,SILVER,SILVERM";

    public string McxOptionUnderlyings { get; set; } = "CRUDEOIL,NATURALGAS";
}

internal static class DhanSettingsLists
{
    public static IReadOnlyList<string> Split(string? value) =>
        (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
